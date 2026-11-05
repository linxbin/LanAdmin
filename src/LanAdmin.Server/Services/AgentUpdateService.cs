using System.Security.Cryptography;
using System.Text.Json;
using LanAdmin.Contracts;

namespace LanAdmin.Server.Services;

public sealed class AgentUpdateService
{
    private const long MaxPackageBytes = 500L * 1024 * 1024;
    private readonly string _storageDirectory = Path.Combine(AppContext.BaseDirectory, "agent-updates");
    private readonly string _statePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AgentUpdateState? _state;

    public AgentUpdateService()
    {
        _statePath = Path.Combine(_storageDirectory, "state.json");
    }

    public async Task<AgentUpdateReleaseDto> PublishAsync(
        Stream source,
        string version,
        CancellationToken cancellationToken)
    {
        if (!Version.TryParse(version, out var parsedVersion) || parsedVersion.Major < 0)
        {
            throw new InvalidOperationException("A valid agent version is required.");
        }

        var normalizedVersion = parsedVersion.ToString();

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_storageDirectory);
            var tempPath = Path.Combine(_storageDirectory, $"upload-{Guid.NewGuid():N}.tmp");
            var packagePath = Path.Combine(_storageDirectory, $"LanAgentSetup-{normalizedVersion}.exe");

            try
            {
                var (sizeBytes, sha256) = await CopyPackageAsync(source, tempPath, cancellationToken);
                File.Move(tempPath, packagePath, overwrite: true);

                var state = await GetStateCoreAsync(cancellationToken);
                var previousPath = state.LatestRelease?.PackagePath;
                var release = new StoredAgentUpdateRelease(
                    normalizedVersion,
                    Path.GetFileName(packagePath),
                    packagePath,
                    sha256,
                    sizeBytes,
                    DateTimeOffset.UtcNow);

                state.LatestRelease = release;
                await SaveStateCoreAsync(state, cancellationToken);

                if (!string.IsNullOrWhiteSpace(previousPath) &&
                    !string.Equals(previousPath, packagePath, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(previousPath))
                {
                    File.Delete(previousPath);
                }

                return ToDto(release);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentUpdateReleaseDto?> GetLatestAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            return state.LatestRelease is null ? null : ToDto(state.LatestRelease);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetPackagePathAsync(string version, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            return state.LatestRelease is not null &&
                   string.Equals(state.LatestRelease.Version, version, StringComparison.OrdinalIgnoreCase) &&
                   File.Exists(state.LatestRelease.PackagePath)
                ? state.LatestRelease.PackagePath
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AgentUpdateCommandMessage>> RequestUpdatesAsync(
        IReadOnlyList<string> agentIds,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            if (state.LatestRelease is null)
            {
                throw new InvalidOperationException("Publish an agent update package before requesting an update.");
            }

            var now = DateTimeOffset.UtcNow;
            var commands = new List<AgentUpdateCommandMessage>();
            foreach (var agentId in agentIds
                         .Where(value => !string.IsNullOrWhiteSpace(value))
                         .Select(value => value.Trim())
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var assignment = new StoredAgentUpdateAssignment(
                    agentId,
                    Guid.NewGuid().ToString("N"),
                    state.LatestRelease.Version,
                    AgentUpdateStatus.Pending,
                    null,
                    now,
                    now);
                state.Assignments[agentId] = assignment;
                commands.Add(ToCommand(assignment, state.LatestRelease));
            }

            await SaveStateCoreAsync(state, cancellationToken);
            return commands;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentUpdateCommandMessage?> GetPendingCommandAsync(
        string agentId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            if (state.LatestRelease is null ||
                !state.Assignments.TryGetValue(agentId, out var assignment) ||
                assignment.Status != AgentUpdateStatus.Pending ||
                !string.Equals(assignment.TargetVersion, state.LatestRelease.Version, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return ToCommand(assignment, state.LatestRelease);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReportStatusAsync(AgentUpdateStatusMessage message, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            if (!state.Assignments.TryGetValue(message.AgentId, out var assignment) ||
                !string.Equals(assignment.CommandId, message.CommandId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            state.Assignments[message.AgentId] = assignment with
            {
                Status = message.Status,
                ErrorMessage = string.IsNullOrWhiteSpace(message.ErrorMessage) ? null : message.ErrorMessage.Trim(),
                UpdatedAt = message.ReportedAt
            };
            await SaveStateCoreAsync(state, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AgentUpdateAssignmentDto>> GetAssignmentsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            return state.Assignments.Values
                .OrderByDescending(item => item.UpdatedAt)
                .Select(item => new AgentUpdateAssignmentDto(
                    item.AgentId,
                    item.CommandId,
                    item.TargetVersion,
                    item.Status,
                    item.ErrorMessage,
                    item.RequestedAt,
                    item.UpdatedAt))
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AgentUpdateState> GetStateCoreAsync(CancellationToken cancellationToken)
    {
        if (_state is not null)
        {
            return _state;
        }

        Directory.CreateDirectory(_storageDirectory);
        if (!File.Exists(_statePath))
        {
            _state = new AgentUpdateState();
            return _state;
        }

        await using var stream = File.OpenRead(_statePath);
        _state = await JsonSerializer.DeserializeAsync<AgentUpdateState>(stream, JsonDefaults.Options, cancellationToken)
                 ?? new AgentUpdateState();
        _state.Assignments = new Dictionary<string, StoredAgentUpdateAssignment>(
            _state.Assignments,
            StringComparer.OrdinalIgnoreCase);
        return _state;
    }

    private async Task SaveStateCoreAsync(AgentUpdateState state, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_storageDirectory);
        var tempPath = _statePath + ".tmp";
        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, state, JsonDefaults.Options, cancellationToken);
        }

        File.Move(tempPath, _statePath, overwrite: true);
    }

    private static async Task<(long SizeBytes, string Sha256)> CopyPackageAsync(
        Stream source,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        await using var destination = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        var firstBytes = new List<byte>(2);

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
                throw new IOException($"Agent package exceeds the maximum allowed size of {MaxPackageBytes} bytes.");
            }

            for (var index = 0; index < read && firstBytes.Count < 2; index++)
            {
                firstBytes.Add(buffer[index]);
            }

            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        if (total == 0 || firstBytes.Count < 2 || firstBytes[0] != (byte)'M' || firstBytes[1] != (byte)'Z')
        {
            throw new InvalidOperationException("The uploaded file is not a valid Windows executable.");
        }

        return (total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    private static AgentUpdateReleaseDto ToDto(StoredAgentUpdateRelease release)
    {
        return new AgentUpdateReleaseDto(
            release.Version,
            release.FileName,
            $"/api/agent-updates/package/{Uri.EscapeDataString(release.Version)}",
            release.Sha256,
            release.SizeBytes,
            release.PublishedAt);
    }

    private static AgentUpdateCommandMessage ToCommand(
        StoredAgentUpdateAssignment assignment,
        StoredAgentUpdateRelease release)
    {
        return new AgentUpdateCommandMessage(assignment.AgentId, assignment.CommandId, ToDto(release));
    }

    private sealed class AgentUpdateState
    {
        public StoredAgentUpdateRelease? LatestRelease { get; set; }
        public Dictionary<string, StoredAgentUpdateAssignment> Assignments { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record StoredAgentUpdateRelease(
        string Version,
        string FileName,
        string PackagePath,
        string Sha256,
        long SizeBytes,
        DateTimeOffset PublishedAt);

    private sealed record StoredAgentUpdateAssignment(
        string AgentId,
        string CommandId,
        string TargetVersion,
        AgentUpdateStatus Status,
        string? ErrorMessage,
        DateTimeOffset RequestedAt,
        DateTimeOffset UpdatedAt);
}
