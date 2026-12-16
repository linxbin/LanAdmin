using System.Text.Json;
using LanAdmin.Contracts;

namespace LanAgent;

public sealed class PrintAuditOutbox
{
    private static readonly string OutboxPath = Path.Combine(
        AgentStoragePaths.AgentDirectory,
        "print-audit-outbox.json");

    private readonly object _sync = new();
    private PrintAuditOutboxState _state;

    public PrintAuditOutbox()
    {
        _state = Load();
    }

    internal PrintAuditOutboxState CaptureState()
    {
        lock (_sync)
        {
            return _state;
        }
    }

    internal void CommitCapture(
        PrintAuditRecordDto? record,
        PrintEventCursor? cursor,
        CapturedPrintJob? completedJob)
    {
        lock (_sync)
        {
            var records = _state.Records;
            if (record is not null && !records.Any(item => item.AuditId == record.AuditId))
            {
                records = [.. records, record];
            }

            var recentJobs = _state.RecentJobs;
            if (completedJob is not null)
            {
                var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
                recentJobs = recentJobs.Where(job => job.CompletedAt >= cutoff)
                    .Append(completedJob)
                    .TakeLast(2048)
                    .ToArray();
            }

            Save(new PrintAuditOutboxState(records, cursor ?? _state.Cursor, recentJobs));
        }
    }

    public IReadOnlyList<PrintAuditRecordDto> GetBatch(int maxCount)
    {
        lock (_sync)
        {
            return _state.Records.Take(Math.Max(1, maxCount)).ToList();
        }
    }

    public void Acknowledge(IEnumerable<string> auditIds)
    {
        var accepted = new HashSet<string>(auditIds, StringComparer.OrdinalIgnoreCase);
        if (accepted.Count == 0)
        {
            return;
        }

        lock (_sync)
        {
            var remaining = _state.Records.Where(item => !accepted.Contains(item.AuditId)).ToArray();
            if (remaining.Length != _state.Records.Count)
            {
                Save(_state with { Records = remaining });
            }
        }
    }

    private static PrintAuditOutboxState Load()
    {
        try
        {
            if (File.Exists(OutboxPath))
            {
                using var stream = File.OpenRead(OutboxPath);
                using var json = JsonDocument.Parse(stream);
                if (json.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var records = json.RootElement.Deserialize<List<PrintAuditRecordDto>>(AgentJson.Options);
                    return new PrintAuditOutboxState(records ?? [], null, []);
                }

                return json.RootElement.Deserialize<PrintAuditOutboxState>(AgentJson.Options)
                    ?? new PrintAuditOutboxState([], null, []);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
        }

        return new PrintAuditOutboxState([], null, []);
    }

    private void Save(PrintAuditOutboxState state)
    {
        Directory.CreateDirectory(AgentStoragePaths.AgentDirectory);
        var tempPath = OutboxPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(state, AgentJson.Options));
        File.Move(tempPath, OutboxPath, overwrite: true);
        _state = state;
    }
}

internal sealed record PrintAuditOutboxState(
    IReadOnlyList<PrintAuditRecordDto> Records,
    PrintEventCursor? Cursor,
    IReadOnlyList<CapturedPrintJob> RecentJobs);

internal sealed record CapturedPrintJob(
    int JobId,
    string QueueName,
    string PrinterName,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset CompletedAt,
    bool FromEvent);
