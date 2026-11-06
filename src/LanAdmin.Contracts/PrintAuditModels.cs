namespace LanAdmin.Contracts;

public enum PrintColorMode
{
    Unknown = 0,
    Monochrome = 1,
    Color = 2
}

public enum PrintAuditStatus
{
    Completed = 0,
    Failed = 1,
    Canceled = 2
}

public sealed record PrintAuditRecordDto(
    string AuditId,
    string AgentId,
    int JobId,
    string PrinterName,
    string UserName,
    string? DocumentName,
    DateTimeOffset SubmittedAt,
    DateTimeOffset CompletedAt,
    int TotalPages,
    int PagesPrinted,
    int Copies,
    string DuplexMode,
    PrintColorMode ColorMode,
    int ColorPages,
    int MonochromePages,
    int UnknownColorPages,
    PrintAuditStatus Status)
{
    public string HostName { get; init; } = "";

    public string IpAddress { get; init; } = "";

    public int CountedPages => ColorPages + MonochromePages + UnknownColorPages;

    public int SheetCount => DuplexMode is "DuplexLongEdge" or "DuplexShortEdge"
        ? (CountedPages + 1) / 2
        : CountedPages;
}

public sealed record PrintAuditBatchMessage(
    string BatchId,
    string AgentId,
    IReadOnlyList<PrintAuditRecordDto> Records);

public sealed record PrintAuditAckMessage(
    string BatchId,
    string AgentId,
    IReadOnlyList<string> AcceptedAuditIds);

public sealed record PrintAuditSummaryDto(
    int JobCount,
    long TotalPages,
    long ColorPages,
    long MonochromePages,
    long UnknownColorPages,
    long TotalSheets);

public sealed record PrintAuditPageDto(
    IReadOnlyList<PrintAuditRecordDto> Records,
    int TotalCount,
    int Page,
    int PageSize);
