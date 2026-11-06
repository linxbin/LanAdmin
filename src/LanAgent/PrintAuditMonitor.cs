using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LanAdmin.Contracts;

namespace LanAgent;

public sealed class PrintAuditMonitor : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PrinterRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleJobTimeout = TimeSpan.FromHours(1);

    private readonly ILogger<PrintAuditMonitor> _logger;
    private readonly PrintAuditOutbox _outbox;
    private readonly string _agentId = AgentIdentityStore.GetOrCreateAgentId();
    private readonly Dictionary<string, ObservedPrintJob> _observedJobs = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _printers = [];
    private DateTimeOffset _nextPrinterRefreshAt = DateTimeOffset.MinValue;

    public PrintAuditMonitor(ILogger<PrintAuditMonitor> logger, PrintAuditOutbox outbox)
    {
        _logger = logger;
        _outbox = outbox;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Print audit monitoring started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                ScanPrintQueues();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Print audit scan failed.");
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private void ScanPrintQueues()
    {
        var now = DateTimeOffset.UtcNow;
        if (now >= _nextPrinterRefreshAt)
        {
            _printers = PrintSpoolerNative.GetPrinterNames();
            _nextPrinterRefreshAt = now.Add(PrinterRefreshInterval);
        }

        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var successfullyScannedPrinters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var printerName in _printers)
        {
            if (!PrintSpoolerNative.TryGetJobs(printerName, out var jobs, out var errorMessage))
            {
                _logger.LogDebug("Could not scan print queue {PrinterName}: {ErrorMessage}", printerName, errorMessage);
                continue;
            }

            successfullyScannedPrinters.Add(printerName);
            foreach (var job in jobs)
            {
                var key = BuildJobKey(printerName, job.JobId);
                activeKeys.Add(key);
                _observedJobs[key] = job with { LastObservedAt = now };
            }
        }

        foreach (var entry in _observedJobs.ToList())
        {
            var disappearedAfterSuccessfulScan =
                successfullyScannedPrinters.Contains(entry.Value.PrinterName) &&
                !activeKeys.Contains(entry.Key);
            var stale = now - entry.Value.LastObservedAt >= StaleJobTimeout;
            if (!disappearedAfterSuccessfulScan && !stale)
            {
                continue;
            }

            var audit = BuildAuditRecord(entry.Value, stale);
            _outbox.Add(audit);
            _observedJobs.Remove(entry.Key);
            _logger.LogInformation(
                "Captured print audit {AuditId}: printer={PrinterName}, user={UserName}, pages={Pages}, color={ColorMode}, status={Status}.",
                audit.AuditId,
                audit.PrinterName,
                audit.UserName,
                audit.PagesPrinted,
                audit.ColorMode,
                audit.Status);
        }
    }

    private PrintAuditRecordDto BuildAuditRecord(ObservedPrintJob job, bool stale)
    {
        var status = ClassifyStatus(job.Status, stale);
        var pages = Math.Max(0, job.PagesPrinted > 0 ? job.PagesPrinted : job.TotalPages);
        var successfulPages = status == PrintAuditStatus.Completed ? pages : 0;
        var auditId = BuildAuditId(job);
        var deviceSnapshot = DeviceSnapshot.Capture();

        return new PrintAuditRecordDto(
            auditId,
            _agentId,
            job.JobId,
            job.PrinterName,
            job.UserName,
            job.DocumentName,
            job.SubmittedAt,
            DateTimeOffset.UtcNow,
            Math.Max(0, job.TotalPages),
            Math.Max(0, job.PagesPrinted),
            Math.Max(1, job.Copies),
            job.DuplexMode,
            job.ColorMode,
            job.ColorMode == PrintColorMode.Color ? successfulPages : 0,
            job.ColorMode == PrintColorMode.Monochrome ? successfulPages : 0,
            job.ColorMode == PrintColorMode.Unknown ? successfulPages : 0,
            status)
        {
            HostName = deviceSnapshot.HostName,
            IpAddress = deviceSnapshot.IpAddress
        };
    }

    private string BuildAuditId(ObservedPrintJob job)
    {
        var value = $"{_agentId}|{job.PrinterName}|{job.JobId}|{job.SubmittedAt:O}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private static PrintAuditStatus ClassifyStatus(uint status, bool stale)
    {
        if ((status & (PrintSpoolerNative.JobStatusDeleting | PrintSpoolerNative.JobStatusDeleted)) != 0)
        {
            return PrintAuditStatus.Canceled;
        }

        if (stale ||
            (status & (PrintSpoolerNative.JobStatusError |
                       PrintSpoolerNative.JobStatusBlockedDevQ |
                       PrintSpoolerNative.JobStatusUserIntervention)) != 0)
        {
            return PrintAuditStatus.Failed;
        }

        return PrintAuditStatus.Completed;
    }

    private static string BuildJobKey(string printerName, int jobId) => $"{printerName}\0{jobId}";
}

internal sealed record ObservedPrintJob(
    int JobId,
    string PrinterName,
    string UserName,
    string DocumentName,
    DateTimeOffset SubmittedAt,
    int TotalPages,
    int PagesPrinted,
    int Copies,
    string DuplexMode,
    PrintColorMode ColorMode,
    uint Status,
    DateTimeOffset LastObservedAt);

internal static class PrintSpoolerNative
{
    private const uint PrinterEnumLocal = 0x00000002;
    private const uint PrinterEnumConnections = 0x00000004;
    private const int ErrorInsufficientBuffer = 122;
    private const uint DmCopies = 0x00000100;
    private const uint DmColor = 0x00000800;
    private const uint DmDuplex = 0x00001000;

    public const uint JobStatusError = 0x00000002;
    public const uint JobStatusDeleting = 0x00000004;
    public const uint JobStatusDeleted = 0x00000100;
    public const uint JobStatusBlockedDevQ = 0x00000200;
    public const uint JobStatusUserIntervention = 0x00000400;

    public static IReadOnlyList<string> GetPrinterNames()
    {
        _ = EnumPrinters(
            PrinterEnumLocal | PrinterEnumConnections,
            null,
            4,
            IntPtr.Zero,
            0,
            out var needed,
            out _);

        if (needed == 0)
        {
            return [];
        }

        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!EnumPrinters(
                    PrinterEnumLocal | PrinterEnumConnections,
                    null,
                    4,
                    buffer,
                    needed,
                    out _,
                    out var returned))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to enumerate printers.");
            }

            var result = new List<string>((int)returned);
            var itemSize = Marshal.SizeOf<PrinterInfo4>();
            for (var index = 0; index < returned; index++)
            {
                var info = Marshal.PtrToStructure<PrinterInfo4>(IntPtr.Add(buffer, index * itemSize));
                var name = Marshal.PtrToStringUni(info.PrinterName);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    result.Add(name);
                }
            }

            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static bool TryGetJobs(
        string printerName,
        out IReadOnlyList<ObservedPrintJob> jobs,
        out string? errorMessage)
    {
        jobs = [];
        errorMessage = null;

        if (!OpenPrinter(printerName, out var printerHandle, IntPtr.Zero))
        {
            errorMessage = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        try
        {
            var firstResult = EnumJobs(printerHandle, 0, uint.MaxValue, 2, IntPtr.Zero, 0, out var needed, out var returned);
            var firstError = Marshal.GetLastWin32Error();
            if (firstResult && returned == 0)
            {
                return true;
            }

            if (needed == 0)
            {
                if (firstError == 0)
                {
                    return true;
                }

                errorMessage = new Win32Exception(firstError).Message;
                return false;
            }

            if (!firstResult && firstError != ErrorInsufficientBuffer)
            {
                errorMessage = new Win32Exception(firstError).Message;
                return false;
            }

            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!EnumJobs(printerHandle, 0, uint.MaxValue, 2, buffer, needed, out _, out returned))
                {
                    errorMessage = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                    return false;
                }

                var result = new List<ObservedPrintJob>((int)returned);
                var itemSize = Marshal.SizeOf<JobInfo2>();
                for (var index = 0; index < returned; index++)
                {
                    var info = Marshal.PtrToStructure<JobInfo2>(IntPtr.Add(buffer, index * itemSize));
                    var printer = Marshal.PtrToStringUni(info.PrinterName) ?? printerName;
                    var user = Marshal.PtrToStringUni(info.UserName) ?? "";
                    var document = Marshal.PtrToStringUni(info.Document) ?? "";
                    var (copies, duplex, color) = ReadDevMode(info.DevMode);

                    result.Add(new ObservedPrintJob(
                        (int)info.JobId,
                        printer,
                        user,
                        document.Length <= 1024 ? document : document[..1024],
                        ConvertSubmittedTime(info.Submitted),
                        (int)info.TotalPages,
                        (int)info.PagesPrinted,
                        copies,
                        duplex,
                        color,
                        info.Status,
                        DateTimeOffset.UtcNow));
                }

                jobs = result;
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            ClosePrinter(printerHandle);
        }
    }

    private static (int Copies, string Duplex, PrintColorMode Color) ReadDevMode(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero)
        {
            return (1, "Unknown", PrintColorMode.Unknown);
        }

        try
        {
            var devMode = Marshal.PtrToStructure<DevMode>(pointer);
            var copies = (devMode.Fields & DmCopies) != 0 && devMode.Copies > 0 ? devMode.Copies : (short)1;
            var duplex = (devMode.Fields & DmDuplex) == 0
                ? "Unknown"
                : devMode.Duplex switch
                {
                    1 => "Simplex",
                    2 => "DuplexLongEdge",
                    3 => "DuplexShortEdge",
                    _ => "Unknown"
                };
            var color = (devMode.Fields & DmColor) == 0
                ? PrintColorMode.Unknown
                : devMode.Color switch
                {
                    1 => PrintColorMode.Monochrome,
                    2 => PrintColorMode.Color,
                    _ => PrintColorMode.Unknown
                };

            return (copies, duplex, color);
        }
        catch
        {
            return (1, "Unknown", PrintColorMode.Unknown);
        }
    }

    private static DateTimeOffset ConvertSubmittedTime(SystemTime value)
    {
        try
        {
            var localTime = new DateTime(
                value.Year,
                value.Month,
                value.Day,
                value.Hour,
                value.Minute,
                value.Second,
                DateTimeKind.Local);
            return new DateTimeOffset(localTime).ToUniversalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.UtcNow;
        }
    }

    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumPrinters(
        uint flags,
        string? name,
        uint level,
        IntPtr printerEnum,
        uint bufferSize,
        out uint needed,
        out uint returned);

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool OpenPrinter(string printerName, out IntPtr printerHandle, IntPtr defaults);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr printerHandle);

    [DllImport("winspool.drv", EntryPoint = "EnumJobsW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumJobs(
        IntPtr printerHandle,
        uint firstJob,
        uint numberOfJobs,
        uint level,
        IntPtr jobs,
        uint bufferSize,
        out uint needed,
        out uint returned);

    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo4
    {
        public IntPtr PrinterName;
        public IntPtr ServerName;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobInfo2
    {
        public uint JobId;
        public IntPtr PrinterName;
        public IntPtr MachineName;
        public IntPtr UserName;
        public IntPtr Document;
        public IntPtr NotifyName;
        public IntPtr DataType;
        public IntPtr PrintProcessor;
        public IntPtr Parameters;
        public IntPtr DriverName;
        public IntPtr DevMode;
        public IntPtr StatusText;
        public IntPtr SecurityDescriptor;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint StartTime;
        public uint UntilTime;
        public uint TotalPages;
        public uint Size;
        public SystemTime Submitted;
        public uint Time;
        public uint PagesPrinted;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public ushort SpecVersion;
        public ushort DriverVersion;
        public ushort Size;
        public ushort DriverExtra;
        public uint Fields;
        public short Orientation;
        public short PaperSize;
        public short PaperLength;
        public short PaperWidth;
        public short Scale;
        public short Copies;
        public short DefaultSource;
        public short PrintQuality;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FormName;
    }
}
