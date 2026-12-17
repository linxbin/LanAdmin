using LanAdmin.Server.Data;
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

    private readonly IDeviceRepository _repository;
    private readonly AgentConnectionRegistry _connections;
    private static readonly Version MinimumUpdateVersion = new(1, 1);
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProgressTimeout = TimeSpan.FromMinutes(30);

    public AgentUpdateService(IDeviceRepository repository, AgentConnectionRegistry connections)
    {
        _repository = repository;
        _connections = connections;
        _statePath = Path.Combine(_storageDirectory, "state.json");
    }

    public async Task<AgentUpdateReleaseDto> PublishAsync(
        Stream source,
        string? version,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_storageDirectory);
        var tempPath = Path.Combine(_storageDirectory, $"upload-{Guid.NewGuid():N}.exe");
        try
        {
            var (sizeBytes, sha256) = await CopyPackageAsync(source, tempPath, cancellationToken);
            var detected = AgentPackageVersion.Read(tempPath);
            if (!string.IsNullOrWhiteSpace(version) && AgentPackageVersion.Normalize(version) != detected)
            {
                throw new InvalidOperationException($"填写的版本 {version} 与安装包版本 {detected} 不一致。");
            }

            await _gate.WaitAsync(cancellationToken);
            try
            {
                var state = await GetStateCoreAsync(cancellationToken);
                var previous = state.LatestRelease;
                var fileName = $"LanAgentSetup-{detected}.exe";
                var path = Path.Combine(_storageDirectory, $"{sha256}-{fileName}");
                var now = DateTimeOffset.UtcNow;
                var release = new StoredAgentUpdateRelease(detected, fileName, path, sha256, sizeBytes, now);
                File.Move(tempPath, path, overwrite: true);
                state.LatestRelease = release;
                state.PackageError = null;
                if (previous?.Sha256 != sha256 || previous.Version != detected)
                {
                    foreach (var task in state.Assignments.Values.Where(IsActive).ToArray())
                    {
                        state.Assignments[task.AgentId] = Change(task, AgentUpdateStatus.Superseded, now,
                            $"已发布新包 {detected}，请按需重新下发。");
                    }
                }

                await SaveStateCoreAsync(state, cancellationToken);
                if (previous is not null && !string.Equals(previous.PackagePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        File.Delete(previous.PackagePath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // An existing download may still hold the previous file open.
                    }
                }

                return ToDto(release);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    public async Task<AgentUpdateReleaseDto?> GetLatestAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            return state.LatestRelease is null ? null : ToDto(state.LatestRelease) with { PackageError = state.PackageError };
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
            return state.PackageError is null && state.LatestRelease is not null &&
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

    public async Task<(int Count, string Version, List<AgentUpdateCommandMessage> Commands)> RequestUpdatesAsync(
        IReadOnlyList<string> agentIds, CancellationToken cancellationToken)
    {
        var ids = agentIds.Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var devices = await GetDevicesAsync(cancellationToken);
        if (ids.Length == 0 || ids.Any(id => !devices.ContainsKey(id)))
        {
            throw new InvalidOperationException("所选设备不存在，请刷新设备列表。");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            var release = state.LatestRelease ?? throw new InvalidOperationException("请先发布 Agent 升级包。");
            if (state.PackageError is not null || !File.Exists(release.PackagePath))
            {
                throw new InvalidOperationException(state.PackageError ?? "安装包文件缺失，请重新发布。");
            }

            var now = DateTimeOffset.UtcNow;
            var commands = new List<AgentUpdateCommandMessage>();
            foreach (var id in ids)
            {
                var device = devices[id];
                if (!state.Assignments.TryGetValue(id, out var task) || !IsActive(task) ||
                    task.TargetVersion != release.Version)
                {
                    task = new StoredAgentUpdateAssignment(id, Guid.NewGuid().ToString("N"), release.Version,
                        AgentUpdateStatus.Pending, null, now, now);
                }

                task = Evaluate(task, device.AgentVersion, IsOnline(device), now);
                state.Assignments[id] = task;
                if (task.Status == AgentUpdateStatus.Pending)
                {
                    commands.Add(ToCommand(task, release));
                }
            }

            await SaveStateCoreAsync(state, cancellationToken);
            return (ids.Length, release.Version, commands);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsOnline(DeviceDto device) =>
        device.Status == DeviceStatus.Online && _connections.IsConnected(device.AgentId);

    private async Task<Dictionary<string, DeviceDto>> GetDevicesAsync(CancellationToken cancellationToken) =>
        (await _repository.GetDevicesAsync(null, cancellationToken))
            .ToDictionary(device => device.AgentId, StringComparer.OrdinalIgnoreCase);

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            var active = state.Assignments.Values.Where(IsActive).ToArray();
            if (active.Length == 0)
            {
                return;
            }

            var devices = await GetDevicesAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;
            var changed = false;
            foreach (var task in active)
            {
                devices.TryGetValue(task.AgentId, out var device);
                var next = Evaluate(task, device?.AgentVersion, device is not null && IsOnline(device), now);
                if (next != task)
                {
                    state.Assignments[task.AgentId] = next;
                    changed = true;
                }
            }

            if (changed)
            {
                await SaveStateCoreAsync(state, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentUpdateCommandMessage?> GetPendingCommandAsync(
        string agentId, string? agentVersion, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            if (state.LatestRelease is null || state.PackageError is not null ||
                !state.Assignments.TryGetValue(agentId, out var task) ||
                task.TargetVersion != state.LatestRelease.Version)
            {
                return null;
            }

            var next = Evaluate(task, agentVersion, true, DateTimeOffset.UtcNow);
            if (next != task)
            {
                state.Assignments[agentId] = next;
                await SaveStateCoreAsync(state, cancellationToken);
            }

            return next.Status == AgentUpdateStatus.Pending ? ToCommand(next, state.LatestRelease) : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsActive(StoredAgentUpdateAssignment task) =>
        task.Status is AgentUpdateStatus.WaitingForOnline or AgentUpdateStatus.Pending or
            AgentUpdateStatus.Downloading or AgentUpdateStatus.Verifying or AgentUpdateStatus.Installing;

    private static StoredAgentUpdateAssignment Change(
        StoredAgentUpdateAssignment task, AgentUpdateStatus status, DateTimeOffset now, string? error = null) =>
        task with { Status = status, ErrorMessage = error, UpdatedAt = now };

    private static StoredAgentUpdateAssignment Evaluate(
        StoredAgentUpdateAssignment task, string? agentVersion, bool online, DateTimeOffset now)
    {
        if (!IsActive(task) && task.Status is not (AgentUpdateStatus.TimedOut or AgentUpdateStatus.Failed))
        {
            return task;
        }

        var waiting = task.Status is AgentUpdateStatus.Pending or AgentUpdateStatus.WaitingForOnline;
        if (waiting && !online)
        {
            return task.Status == AgentUpdateStatus.WaitingForOnline ? task :
                Change(task, AgentUpdateStatus.WaitingForOnline, now, "设备离线，上线后自动检查版本。");
        }

        if (online && Version.TryParse(agentVersion, out var current) &&
            Version.TryParse(task.TargetVersion, out var target))
        {
            var installed = new Version(current.Major, current.Minor, Math.Max(0, current.Build), Math.Max(0, current.Revision));
            if (installed >= target)
            {
                return Change(task, waiting ? AgentUpdateStatus.UpToDate : AgentUpdateStatus.Succeeded, now);
            }

            if (waiting && current < MinimumUpdateVersion)
            {
                return Change(task, AgentUpdateStatus.Unsupported, now,
                    $"Agent {agentVersion} 不支持远程升级，请手动安装一次新版。");
            }
        }

        if (task.Status == AgentUpdateStatus.WaitingForOnline)
        {
            return Change(task, AgentUpdateStatus.Pending, now);
        }

        if (IsActive(task) && now - task.UpdatedAt >= (waiting ? ResponseTimeout : ProgressTimeout))
        {
            return Change(task, AgentUpdateStatus.TimedOut, now, waiting
                ? "在线 5 分钟未响应，请检查 Agent 服务后重新推送。"
                : "30 分钟未收到进度，请检查安装日志后重新推送。");
        }

        return task;
    }

    public async Task ReportStatusAsync(AgentUpdateStatusMessage message, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await GetStateCoreAsync(cancellationToken);
            if (!state.Assignments.TryGetValue(message.AgentId, out var task) ||
                !string.Equals(task.CommandId, message.CommandId, StringComparison.OrdinalIgnoreCase) ||
                task.TargetVersion != message.Version ||
                message.Status is < AgentUpdateStatus.Downloading or > AgentUpdateStatus.UpToDate ||
                (!IsActive(task) && task.Status != AgentUpdateStatus.TimedOut) ||
                (task.Status == AgentUpdateStatus.TimedOut && message.Status < AgentUpdateStatus.Succeeded) ||
                (task.Status is AgentUpdateStatus.Downloading or AgentUpdateStatus.Verifying or AgentUpdateStatus.Installing &&
                    message.Status <= task.Status))
            {
                return;
            }

            state.Assignments[message.AgentId] = Change(task, message.Status, DateTimeOffset.UtcNow,
                string.IsNullOrWhiteSpace(message.ErrorMessage) ? null : message.ErrorMessage.Trim());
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
        if (_state is not null && (_state.PackageError is not null || _state.LatestRelease is not { } cached ||
            File.Exists(cached.PackagePath)))
        {
            return _state;
        }

        Directory.CreateDirectory(_storageDirectory);
        if (!File.Exists(_statePath))
        {
            _state = new AgentUpdateState();
            return _state;
        }

        await using (var stream = File.OpenRead(_statePath))
        {
            _state = await JsonSerializer.DeserializeAsync<AgentUpdateState>(stream, JsonDefaults.Options, cancellationToken)
                     ?? new AgentUpdateState();
        }
        _state.Assignments = new Dictionary<string, StoredAgentUpdateAssignment>(
            _state.Assignments,
            StringComparer.OrdinalIgnoreCase);
        if (_state.LatestRelease is { } release)
        {
            try
            {
                if (new FileInfo(release.PackagePath).Length != release.SizeBytes)
                {
                    throw new InvalidOperationException("升级包大小不匹配。");
                }
                var detected = AgentPackageVersion.Read(release.PackagePath);
                if (detected != AgentPackageVersion.Normalize(release.Version))
                {
                    _state.PackageError = $"已发布版本 {release.Version} 与安装包 {detected} 不符，请重新发布。";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _state.PackageError = $"升级包不可用，请重新发布。{ex.Message}";
            }
        }

        var invalid = _state.Assignments.Values.Where(task => IsActive(task) &&
            (task.TargetVersion != _state.LatestRelease?.Version || _state.PackageError is not null)).ToArray();
        foreach (var task in invalid)
        {
            _state.Assignments[task.AgentId] = Change(task, AgentUpdateStatus.Superseded, DateTimeOffset.UtcNow,
                _state.PackageError ?? "目标版本已失效，请重新推送。");
        }

        if (invalid.Length > 0)
        {
            await SaveStateCoreAsync(_state, cancellationToken);
        }

        return _state;
    }

    private async Task SaveStateCoreAsync(AgentUpdateState state, CancellationToken cancellationToken)
    {
        // Reload the last committed file if writing or replacing it fails.
        _state = null;
        Directory.CreateDirectory(_storageDirectory);
        var tempPath = _statePath + ".tmp";
        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, state, JsonDefaults.Options, cancellationToken);
        }

        File.Move(tempPath, _statePath, overwrite: true);
        _state = state;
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
        [System.Text.Json.Serialization.JsonIgnore]
        public string? PackageError { get; set; }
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
