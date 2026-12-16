using System.Diagnostics.Eventing.Reader;
using System.Globalization;

namespace LanAgent;

internal static class PrintCompletionLog
{
    private const string Channel = "Microsoft-Windows-PrintService/Operational";

    public static bool CheckEnabled(bool enableIfDisabled)
    {
        using var config = new EventLogConfiguration(Channel);
        if (!config.IsEnabled && enableIfDisabled)
        {
            config.IsEnabled = true;
            config.SaveChanges();
        }

        return config.IsEnabled;
    }

    public static IEnumerable<(PrintEventCursor Cursor, PrintCompletion? Completion)> Read(
        PrintEventCursor cursor, CancellationToken stoppingToken)
    {
        // Verify the record still belongs to this log. Record numbers can be reused after clearing it.
        var filter = cursor.RecordId is long id && CursorStillExists(id, cursor.EventAt)
            ? $"EventRecordID > {id.ToString(CultureInfo.InvariantCulture)}"
            : $"TimeCreated[@SystemTime >= '{cursor.EventAt.UtcDateTime:O}']";

        using var reader = OpenReader(filter);
        for (var count = 0; count < 128 && !stoppingToken.IsCancellationRequested; count++)
        {
            using var entry = reader.ReadEvent();
            if (entry is null)
            {
                yield break;
            }

            if (entry.RecordId is not long recordId || entry.TimeCreated is not DateTime created)
            {
                continue;
            }

            var next = new PrintEventCursor(recordId, created.ToUniversalTime());
            if (next == cursor)
            {
                continue;
            }

            yield return (next, ParseCompletion(entry.Properties));
        }
    }

    internal static PrintCompletion? ParseCompletion(IList<EventProperty> fields)
    {
        if (fields.Count < 8 ||
            !int.TryParse(Field(fields[0]), NumberStyles.None, CultureInfo.InvariantCulture, out var jobId) ||
            jobId <= 0)
        {
            return null;
        }

        var printerName = Field(fields[4]);
        if (string.IsNullOrWhiteSpace(printerName))
        {
            return null;
        }

        _ = int.TryParse(Field(fields[7]), NumberStyles.None, CultureInfo.InvariantCulture, out var pages);
        return new PrintCompletion(jobId, printerName, Field(fields[2]), Field(fields[1]), pages);
    }

    private static bool CursorStillExists(long recordId, DateTimeOffset eventAt)
    {
        using var reader = OpenReader($"EventRecordID = {recordId.ToString(CultureInfo.InvariantCulture)}");
        using var entry = reader.ReadEvent();
        return entry?.TimeCreated?.ToUniversalTime() == eventAt.UtcDateTime;
    }

    private static EventLogReader OpenReader(string filter) =>
        new(new EventLogQuery(Channel, PathType.LogName, $"*[System[EventID=307 and ({filter})]]"));

    private static string Field(EventProperty field) =>
        Convert.ToString(field.Value, CultureInfo.InvariantCulture) ?? "";
}

internal sealed record PrintEventCursor(long? RecordId, DateTimeOffset EventAt);

internal sealed record PrintCompletion(
    int JobId, string PrinterName, string UserName, string DocumentName, int Pages);
