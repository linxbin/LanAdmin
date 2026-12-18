using System.IO;
using System.Text.Json;

namespace LanAdmin.Console;

internal sealed record AuditDateRange(string Kind = "Month30", DateTime? Start = null, DateTime? End = null)
{
    private static readonly string SettingsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LanAdmin", "Console", "audit-range.json");

    public (DateTime? Start, DateTime? End) Resolve(DateTime today) => Kind switch
    {
        "Today" => (today, today),
        "Week" => (today.AddDays(-6), today),
        "Month30" => (today.AddDays(-29), today),
        "ThisMonth" => (new DateTime(today.Year, today.Month, 1), today),
        "All" => (null, null),
        "Custom" => (Start, End),
        _ => throw new InvalidOperationException("未知的打印审计日期范围")
    };

    public static AuditDateRange Load()
    {
        try
        {
            if (!File.Exists(SettingsFile)) return new();
            var range = JsonSerializer.Deserialize<AuditDateRange>(File.ReadAllText(SettingsFile));
            return range switch
            {
                { Kind: "Today" or "Week" or "Month30" or "ThisMonth" or "All" } => new(range.Kind),
                { Kind: "Custom", Start: DateTime start, End: DateTime end }
                    when start.Date > DateTime.MinValue && end.Date < DateTime.MaxValue.Date && start <= end
                    => new("Custom", start.Date, end.Date),
                _ => new()
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public bool Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
            File.WriteAllText(SettingsFile, JsonSerializer.Serialize(this));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
