using System.Text.Json;
using LanAdmin.Contracts;

namespace LanAgent;

public sealed class PrintAuditOutbox
{
    private static readonly string OutboxPath = Path.Combine(
        AgentStoragePaths.AgentDirectory,
        "print-audit-outbox.json");

    private readonly object _sync = new();
    private readonly List<PrintAuditRecordDto> _records;

    public PrintAuditOutbox()
    {
        _records = Load();
    }

    public void Add(PrintAuditRecordDto record)
    {
        lock (_sync)
        {
            if (_records.Any(item => string.Equals(item.AuditId, record.AuditId, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            _records.Add(record);
            SaveCore();
        }
    }

    public IReadOnlyList<PrintAuditRecordDto> GetBatch(int maxCount)
    {
        lock (_sync)
        {
            return _records.Take(Math.Max(1, maxCount)).ToList();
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
            if (_records.RemoveAll(item => accepted.Contains(item.AuditId)) > 0)
            {
                SaveCore();
            }
        }
    }

    private static List<PrintAuditRecordDto> Load()
    {
        try
        {
            if (!File.Exists(OutboxPath))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<PrintAuditRecordDto>>(
                       File.ReadAllText(OutboxPath),
                       AgentJson.Options)
                   ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return [];
        }
    }

    private void SaveCore()
    {
        Directory.CreateDirectory(AgentStoragePaths.AgentDirectory);
        var tempPath = OutboxPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(_records, AgentJson.Options));
        File.Move(tempPath, OutboxPath, overwrite: true);
    }
}
