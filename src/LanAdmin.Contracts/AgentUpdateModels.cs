namespace LanAdmin.Contracts;

public enum AgentUpdateStatus
{
    Pending = 0,
    Downloading = 1,
    Verifying = 2,
    Installing = 3,
    Succeeded = 4,
    Failed = 5,
    UpToDate = 6
}

public sealed record AgentUpdateReleaseDto(
    string Version,
    string FileName,
    string DownloadUrl,
    string Sha256,
    long SizeBytes,
    DateTimeOffset PublishedAt);

public sealed record AgentUpdateAssignmentDto(
    string AgentId,
    string CommandId,
    string TargetVersion,
    AgentUpdateStatus Status,
    string? ErrorMessage,
    DateTimeOffset RequestedAt,
    DateTimeOffset UpdatedAt);

public sealed record BatchRequestAgentUpdateRequest(IReadOnlyList<string> AgentIds);

public sealed record BatchRequestAgentUpdateResult(
    int RequestedCount,
    int OnlineNotificationCount,
    string Version);

public sealed record AgentUpdateCommandMessage(
    string AgentId,
    string CommandId,
    AgentUpdateReleaseDto Release);

public sealed record AgentUpdateStatusMessage(
    string AgentId,
    string CommandId,
    string Version,
    AgentUpdateStatus Status,
    string? ErrorMessage,
    DateTimeOffset ReportedAt);
