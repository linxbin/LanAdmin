using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using LanAdmin.Contracts;

namespace LanAgent;

internal sealed class AgentUpdateManager
{
    private const long MaxPackageBytes = 500L * 1024 * 1024;
    private static readonly string UpdateDirectory = Path.Combine(AgentStoragePaths.AgentDirectory, "updates");
    private static readonly string PendingMarkerPath = Path.Combine(UpdateDirectory, "pending-update.json");
    private readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(15)
    };
    private readonly ILogger _logger;

    public AgentUpdateManager(ILogger logger)
    {
        _logger = logger;
    }

    public AgentUpdateStatusMessage? CreateCompletionReport(string agentId)
    {
        var marker = LoadPendingMarker();
        if (marker is null)
        {
            return null;
        }

        var succeeded = AgentVersionInfo.Compare(AgentVersionInfo.Current, marker.TargetVersion) >= 0;
        return new AgentUpdateStatusMessage(
            agentId,
            marker.CommandId,
            marker.TargetVersion,
            succeeded ? AgentUpdateStatus.Succeeded : AgentUpdateStatus.Failed,
            succeeded ? null : $"Agent restarted at version {AgentVersionInfo.Current} before reaching {marker.TargetVersion}.",
            DateTimeOffset.UtcNow);
    }

    public void MarkCompletionReported()
    {
        try
        {
            if (File.Exists(PendingMarkerPath))
            {
                File.Delete(PendingMarkerPath);
            }

            CleanupDownloadedPackages();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to clean completed agent update files.");
        }
    }

    private static void CleanupDownloadedPackages()
    {
        if (!Directory.Exists(UpdateDirectory))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(UpdateDirectory))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A previous installer may still be exiting. A later successful update retries cleanup.
            }
        }
    }

    public async Task ExecuteAsync(
        AgentUpdateCommandMessage command,
        string serverBaseUrl,
        Func<AgentUpdateStatusMessage, CancellationToken, Task> reportStatusAsync,
        CancellationToken cancellationToken)
    {
        if (AgentVersionInfo.Compare(AgentVersionInfo.Current, command.Release.Version) >= 0)
        {
            await reportStatusAsync(CreateStatus(command, AgentUpdateStatus.UpToDate), cancellationToken);
            return;
        }

        Directory.CreateDirectory(UpdateDirectory);
        var versionDirectory = Path.Combine(UpdateDirectory, command.Release.Version);
        Directory.CreateDirectory(versionDirectory);
        var packagePath = Path.Combine(
            versionDirectory,
            $"LanAgentSetup-{command.CommandId}-{Guid.NewGuid():N}.exe");
        var tempPath = packagePath + ".download";

        try
        {
            await reportStatusAsync(CreateStatus(command, AgentUpdateStatus.Downloading), cancellationToken);
            var downloadUri = BuildDownloadUri(serverBaseUrl, command.Release.DownloadUrl);
            await DownloadAsync(downloadUri, tempPath, command.Release.SizeBytes, cancellationToken);

            await reportStatusAsync(CreateStatus(command, AgentUpdateStatus.Verifying), cancellationToken);
            var actualHash = await ComputeSha256Async(tempPath, cancellationToken);
            if (!string.Equals(actualHash, command.Release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Downloaded agent package SHA-256 does not match the published release.");
            }

            File.Move(tempPath, packagePath);
            SavePendingMarker(new PendingAgentUpdate(command.CommandId, command.Release.Version, DateTimeOffset.UtcNow));

            await reportStatusAsync(CreateStatus(command, AgentUpdateStatus.Installing), cancellationToken);
            StartInstaller(packagePath);
            _logger.LogInformation(
                "Started agent update installer for version {Version} from {PackagePath}.",
                command.Release.Version,
                packagePath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent update to version {Version} failed.", command.Release.Version);
            TryDelete(tempPath);
            await reportStatusAsync(CreateStatus(command, AgentUpdateStatus.Failed, ex.Message), cancellationToken);
        }
    }

    private async Task DownloadAsync(
        Uri downloadUri,
        string destinationPath,
        long expectedSize,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(
            downloadUri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is > MaxPackageBytes)
        {
            throw new InvalidOperationException("Published agent package exceeds the maximum supported size.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long total = 0;

        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > MaxPackageBytes)
            {
                throw new InvalidOperationException("Downloaded agent package exceeds the maximum supported size.");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        if (total == 0 || (expectedSize > 0 && total != expectedSize))
        {
            throw new InvalidOperationException($"Downloaded agent package size {total} does not match expected size {expectedSize}.");
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static Uri BuildDownloadUri(string serverBaseUrl, string downloadUrl)
    {
        if (Uri.TryCreate(downloadUrl, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri;
        }

        return new Uri(new Uri(serverBaseUrl.TrimEnd('/') + "/"), downloadUrl.TrimStart('/'));
    }

    private static void StartInstaller(string packagePath)
    {
        var logPath = Path.Combine(UpdateDirectory, "agent-update-install.log");
        var startInfo = new ProcessStartInfo
        {
            FileName = packagePath,
            Arguments = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=\"{logPath}\"",
            WorkingDirectory = Path.GetDirectoryName(packagePath) ?? UpdateDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Failed to start the agent update installer.");
    }

    private static AgentUpdateStatusMessage CreateStatus(
        AgentUpdateCommandMessage command,
        AgentUpdateStatus status,
        string? errorMessage = null)
    {
        return new AgentUpdateStatusMessage(
            command.AgentId,
            command.CommandId,
            command.Release.Version,
            status,
            errorMessage,
            DateTimeOffset.UtcNow);
    }

    private static void SavePendingMarker(PendingAgentUpdate marker)
    {
        Directory.CreateDirectory(UpdateDirectory);
        var tempPath = PendingMarkerPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(marker, AgentJson.Options));
        File.Move(tempPath, PendingMarkerPath, overwrite: true);
    }

    private static PendingAgentUpdate? LoadPendingMarker()
    {
        try
        {
            return File.Exists(PendingMarkerPath)
                ? JsonSerializer.Deserialize<PendingAgentUpdate>(File.ReadAllText(PendingMarkerPath), AgentJson.Options)
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // The next update attempt overwrites the temporary file.
        }
    }

    private sealed record PendingAgentUpdate(string CommandId, string TargetVersion, DateTimeOffset StartedAt);
}

internal static class AgentVersionInfo
{
    public static string Current { get; } = Normalize(
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0");

    public static int Compare(string left, string right)
    {
        if (!Version.TryParse(left, out var leftVersion) || !Version.TryParse(right, out var rightVersion))
        {
            return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        }

        return leftVersion.CompareTo(rightVersion);
    }

    private static string Normalize(string version)
    {
        return Version.TryParse(version, out var parsed)
            ? new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build)).ToString()
            : version;
    }
}
