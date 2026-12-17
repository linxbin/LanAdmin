using System.ComponentModel;
using System.Diagnostics.Eventing.Reader;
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
    private static readonly TimeSpan CompletionEventGracePeriod = TimeSpan.FromSeconds(15);

    private readonly ILogger<PrintAuditMonitor> _logger;
    private readonly PrintAuditOutbox _outbox;
    private readonly string _agentId = AgentIdentityStore.GetOrCreateAgentId();
    private readonly object _captureLock = new();
    private readonly Dictionary<QueueJobKey, TrackedPrintJob> _observedJobs = [];
    private readonly Dictionary<string, string?> _queueErrors = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _printers = [];
    private DateTimeOffset _nextPrinterRefreshAt;

    public PrintAuditMonitor(ILogger<PrintAuditMonitor> logger, PrintAuditOutbox outbox)
    {
        _logger = logger;
        _outbox = outbox;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Print audit monitoring started.");
        await Task.WhenAll(
            Task.Run(() => MonitorQueuesAsync(stoppingToken), stoppingToken),
            MonitorCompletionEventsAsync(stoppingToken),
            MonitorQueueCompletionsAsync(stoppingToken),
            new SessionPrintMonitor(_logger).MonitorAsync(ReceiveSessionSnapshot, EndSession, stoppingToken));
    }

    private async Task MonitorQueuesAsync(CancellationToken stoppingToken)
    {
        var scanFailed = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                ScanPrintQueues(stoppingToken);
                scanFailed = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!scanFailed)
                {
                    _logger.LogWarning(ex, "Print audit scan failed.");
                    scanFailed = true;
                }
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private void ScanPrintQueues(CancellationToken stoppingToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (now >= _nextPrinterRefreshAt)
        {
            _nextPrinterRefreshAt = now.Add(PrinterRefreshInterval);
            var printers = PrintSpoolerNative.GetPrinterNames();
            lock (_captureLock)
            {
                foreach (var removed in _printers.Except(printers, StringComparer.OrdinalIgnoreCase))
                {
                    RemoveQueueSource(0, NormalizeQueueName(removed), now);
                }
            }

            _printers = printers;
            foreach (var name in _queueErrors.Keys.Except(_printers, StringComparer.OrdinalIgnoreCase).ToArray())
            {
                _queueErrors.Remove(name);
            }
        }

        foreach (var queueName in _printers)
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (!PrintSpoolerNative.TryGetJobs(queueName, out var jobs, out var error))
            {
                if (!_queueErrors.TryGetValue(queueName, out var previousError) || previousError != error)
                {
                    _logger.LogWarning("Could not scan print queue {PrinterName}: {ErrorMessage}", queueName, error);
                    _queueErrors[queueName] = error;
                }

                continue;
            }

            _queueErrors.Remove(queueName);
            lock (_captureLock)
            {
                UpdateQueue(queueName, jobs, DateTimeOffset.UtcNow, source: 0);
            }
        }
    }

    private void ReceiveSessionSnapshot(uint sessionId, SessionQueueSnapshot snapshot)
    {
        lock (_captureLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (snapshot.Removed)
            {
                RemoveQueueSource(sessionId, NormalizeQueueName(snapshot.QueueName!), now);
            }
            else
            {
                UpdateQueue(snapshot.QueueName!, snapshot.Jobs, now, sessionId);
            }
        }
    }

    private void EndSession(uint sessionId)
    {
        lock (_captureLock)
        {
            RemoveQueueSource(sessionId, null, DateTimeOffset.UtcNow);
        }
    }

    private void RemoveQueueSource(uint source, string? queueKey, DateTimeOffset now)
    {
        foreach (var (key, tracked) in _observedJobs.ToArray())
        {
            if ((queueKey is null || key.Queue == queueKey) && tracked.VisibleTo.Remove(source) &&
                tracked.VisibleTo.Count == 0 && (tracked.Job.Status & PrintSpoolerNative.JobStatusPrinted) != 0)
            {
                _observedJobs[key] = tracked with { MissingSince = tracked.MissingSince ?? now };
            }
        }
    }

    private async Task MonitorQueueCompletionsAsync(CancellationToken stoppingToken)
    {
        var failed = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(PollInterval, stoppingToken);
            try
            {
                lock (_captureLock)
                {
                    FinalizeQueueJobs(DateTimeOffset.UtcNow);
                }

                failed = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!failed)
                {
                    _logger.LogWarning(ex, "Could not save completed print jobs. The Agent will retry.");
                    failed = true;
                }
            }
        }
    }

    private void UpdateQueue(string queueName, IReadOnlyList<ObservedPrintJob> jobs, DateTimeOffset now, uint source)
    {
        var queueKey = NormalizeQueueName(queueName);
        var active = new HashSet<QueueJobKey>();
        var recent = _outbox.CaptureState().RecentJobs;
        foreach (var job in jobs)
        {
            var key = new QueueJobKey(queueKey, job.JobId, job.SubmittedAt);
            active.Add(key);
            var reported = _observedJobs.TryGetValue(key, out var previous)
                ? previous.Reported
                : recent.Any(item => item.FromEvent &&
                    job.Matches(item.JobId, item.PrinterName, item.CompletedAt) &&
                    (item.SubmittedAt is null || item.SubmittedAt == job.SubmittedAt) &&
                    now - item.CompletedAt <= TimeSpan.FromMinutes(10));

            var visibleTo = previous?.VisibleTo ?? [];
            visibleTo.Add(source);
            var latest = previous is null ? job : MergeJobDetails(previous.Job, job);
            _observedJobs[key] = new TrackedPrintJob(latest, now, null, reported, visibleTo);
        }

        foreach (var entry in _observedJobs.ToArray())
        {
            if (entry.Key.Queue == queueKey && !active.Contains(entry.Key) &&
                entry.Value.VisibleTo.Remove(source) && entry.Value.VisibleTo.Count == 0)
            {
                _observedJobs[entry.Key] = entry.Value with { MissingSince = entry.Value.MissingSince ?? now };
            }
        }
    }

    private static ObservedPrintJob MergeJobDetails(ObservedPrintJob previous, ObservedPrintJob current) =>
        current with
        {
            TotalPages = Math.Max(previous.TotalPages, current.TotalPages),
            PagesPrinted = Math.Max(previous.PagesPrinted, current.PagesPrinted),
            DocumentName = string.IsNullOrWhiteSpace(current.DocumentName) ? previous.DocumentName : current.DocumentName,
            UserName = string.IsNullOrWhiteSpace(current.UserName) ? previous.UserName : current.UserName,
            Copies = Math.Max(previous.Copies, current.Copies),
            ColorMode = current.ColorMode == PrintColorMode.Unknown ? previous.ColorMode : current.ColorMode,
            DuplexMode = current.DuplexMode == "Unknown" ? previous.DuplexMode : current.DuplexMode,
            Status = current.Status | (previous.Status & PrintSpoolerNative.JobStatusPrinted)
        };

    private void FinalizeQueueJobs(DateTimeOffset now)
    {
            foreach (var (key, tracked) in _observedJobs.ToArray())
        {
            var stale = tracked.MissingSince is null && now - tracked.LastSeen >= StaleJobTimeout;
            if (!stale && (tracked.MissingSince is not DateTimeOffset missing || now - missing < CompletionEventGracePeriod))
            {
                continue;
            }

            if (!tracked.Reported)
            {
                var job = tracked.Job;
                var completedAt = tracked.MissingSince ?? now;
                var status = ClassifyStatus(job.Status, stale);
                var audit = BuildAuditRecord(
                    $"queue|{key.Queue}|{key.JobId}|{key.SubmittedAt:O}",
                    job.JobId, job.PrinterName, job.UserName, job.DocumentName, job,
                    job.SubmittedAt ?? tracked.LastSeen, completedAt, job.TotalPages, job.PagesPrinted, status);
                _outbox.CommitCapture(audit, null, new CapturedPrintJob(
                    job.JobId, job.QueueName, job.PrinterName, job.SubmittedAt, completedAt, false));
                LogCapture(audit);
            }

            _observedJobs.Remove(key);
        }
    }

    private async Task MonitorCompletionEventsAsync(CancellationToken stoppingToken)
    {
        var initialCursor = new PrintEventCursor(null, DateTimeOffset.UtcNow);
        var nextChannelCheck = DateTimeOffset.MinValue;
        var enabled = false;
        var tryEnable = true;
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (now >= nextChannelCheck)
                {
                    nextChannelCheck = now.Add(PrinterRefreshInterval);
                    var firstCheck = tryEnable;
                    tryEnable = false;
                    var wasEnabled = enabled;
                    enabled = PrintCompletionLog.CheckEnabled(firstCheck);
                    if (!enabled && (firstCheck || wasEnabled))
                    {
                        _logger.LogWarning("PrintService Operational log is disabled. Print audit will use queue scans.");
                    }
                    else if (enabled && !wasEnabled)
                    {
                        _logger.LogInformation("Reading PrintService Operational event 307 for print audit.");
                    }
                }

                if (enabled)
                {
                    var cursor = _outbox.CaptureState().Cursor;
                    if (cursor is null)
                    {
                        _outbox.CommitCapture(null, initialCursor, null);
                        cursor = initialCursor;
                    }

                    foreach (var (next, completion) in PrintCompletionLog.Read(cursor, stoppingToken))
                    {
                        lock (_captureLock)
                        {
                            CaptureCompletion(next, completion);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or IOException)
            {
                _logger.LogWarning(ex, "Could not read PrintService completion events. Print audit will continue scanning queues.");
                enabled = false;
                nextChannelCheck = DateTimeOffset.UtcNow.Add(PrinterRefreshInterval);
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private void CaptureCompletion(PrintEventCursor cursor, PrintCompletion? completion)
    {
        if (completion is null)
        {
            _logger.LogWarning("PrintService event 307 record {RecordId} did not contain a valid job and printer.", cursor.RecordId);
            _outbox.CommitCapture(null, cursor, null);
            return;
        }

        var match = _observedJobs
            .Where(entry => !entry.Value.Reported &&
                entry.Value.Job.Matches(completion.JobId, completion.PrinterName, cursor.EventAt))
            .OrderByDescending(entry => entry.Value.Job.SubmittedAt)
            .FirstOrDefault();
        var job = match.Value?.Job;
        var recent = _outbox.CaptureState().RecentJobs;
        var alreadyCaptured = recent.Any(item =>
            !item.FromEvent && item.JobId == completion.JobId &&
            (SamePrinter(item.PrinterName, completion.PrinterName) || SamePrinter(item.QueueName, completion.PrinterName)) &&
            (job is null || item.SubmittedAt == job.SubmittedAt) &&
            (item.SubmittedAt is null || item.SubmittedAt <= cursor.EventAt.AddSeconds(1)) &&
            (item.CompletedAt - cursor.EventAt).Duration() <= TimeSpan.FromMinutes(2));
        if (alreadyCaptured)
        {
            _outbox.CommitCapture(null, cursor, null);
            return;
        }

        var pages = Math.Max(0, completion.Pages);
        var documentName = string.IsNullOrWhiteSpace(job?.DocumentName) ? completion.DocumentName : job.DocumentName;
        var audit = BuildAuditRecord(
            $"event307|{cursor.RecordId}|{cursor.EventAt:O}",
            completion.JobId, completion.PrinterName, completion.UserName, documentName, job,
            job?.SubmittedAt ?? cursor.EventAt, cursor.EventAt, job?.TotalPages ?? pages,
            pages > 0 ? pages : job?.PagesPrinted ?? 0, PrintAuditStatus.Completed);
        _outbox.CommitCapture(audit, cursor, new CapturedPrintJob(
            audit.JobId, job?.QueueName ?? completion.PrinterName, completion.PrinterName,
            job?.SubmittedAt, audit.CompletedAt, true));
        if (match.Value is not null)
        {
            _observedJobs[match.Key] = match.Value with { Reported = true };
        }

        LogCapture(audit);
    }

    private PrintAuditRecordDto BuildAuditRecord(
        string sourceId, int jobId, string printerName, string userName, string documentName, ObservedPrintJob? job,
        DateTimeOffset submittedAt, DateTimeOffset completedAt, int totalPages, int pagesPrinted, PrintAuditStatus status)
    {
        var pages = Math.Max(0, pagesPrinted > 0 ? pagesPrinted : totalPages);
        var successfulPages = status == PrintAuditStatus.Completed ? pages : 0;
        var auditId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{_agentId}|{sourceId}"))).ToLowerInvariant();
        var colorMode = job?.ColorMode ?? PrintColorMode.Unknown;
        var device = DeviceSnapshot.Capture();
        return new PrintAuditRecordDto(
            auditId, _agentId, jobId,
            printerName.Length <= 512 ? printerName : printerName[..512],
            userName.Length <= 256 ? userName : userName[..256],
            documentName.Length <= 1024 ? documentName : documentName[..1024],
            submittedAt, completedAt, Math.Max(0, totalPages), Math.Max(0, pagesPrinted),
            Math.Clamp(job?.Copies ?? 1, 1, 999), job?.DuplexMode ?? "Unknown", colorMode,
            colorMode == PrintColorMode.Color ? successfulPages : 0,
            colorMode == PrintColorMode.Monochrome ? successfulPages : 0,
            colorMode == PrintColorMode.Unknown ? successfulPages : 0, status)
        {
            HostName = device.HostName,
            IpAddress = device.IpAddress
        };
    }

    private void LogCapture(PrintAuditRecordDto audit)
    {
        _logger.LogInformation(
            "Captured print audit {AuditId}: printer={PrinterName}, user={UserName}, pages={Pages}, color={ColorMode}, status={Status}.",
            audit.AuditId, audit.PrinterName, audit.UserName, audit.PagesPrinted, audit.ColorMode, audit.Status);
    }

    private static PrintAuditStatus ClassifyStatus(uint status, bool stale)
    {
        if ((status & PrintSpoolerNative.JobStatusPrinted) != 0)
        {
            return PrintAuditStatus.Completed;
        }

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

    private static readonly string LocalPrinterPrefix = $@"\\{Environment.MachineName}\";

    internal static bool SamePrinter(string left, string right) =>
        NormalizeQueueName(left) == NormalizeQueueName(right);

    private static string NormalizeQueueName(string name) =>
        (name.StartsWith(LocalPrinterPrefix, StringComparison.OrdinalIgnoreCase)
            ? name[LocalPrinterPrefix.Length..]
            : name).ToUpperInvariant();

    private readonly record struct QueueJobKey(string Queue, int JobId, DateTimeOffset? SubmittedAt);

    private sealed record TrackedPrintJob(
        ObservedPrintJob Job, DateTimeOffset LastSeen, DateTimeOffset? MissingSince, bool Reported, HashSet<uint> VisibleTo);
}

internal sealed record ObservedPrintJob(
    int JobId,
    string QueueName,
    string PrinterName,
    string UserName,
    string DocumentName,
    DateTimeOffset? SubmittedAt,
    int TotalPages,
    int PagesPrinted,
    int Copies,
    string DuplexMode,
    PrintColorMode ColorMode,
    uint Status)
{
    public bool Matches(int jobId, string printerName, DateTimeOffset eventAt) =>
        JobId == jobId &&
        (PrintAuditMonitor.SamePrinter(PrinterName, printerName) || PrintAuditMonitor.SamePrinter(QueueName, printerName)) &&
        (SubmittedAt is null || SubmittedAt <= eventAt.AddSeconds(1));
}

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
    public const uint JobStatusPrinted = 0x00000080;
    public const uint JobStatusDeleted = 0x00000100;
    public const uint JobStatusBlockedDevQ = 0x00000200;
    public const uint JobStatusUserIntervention = 0x00000400;

    public static IReadOnlyList<string> GetPrinterNames()
    {
        var firstResult = EnumPrinters(
            PrinterEnumLocal | PrinterEnumConnections,
            null,
            4,
            IntPtr.Zero,
            0,
            out var needed,
            out _);

        var firstError = Marshal.GetLastWin32Error();
        if (!firstResult && (firstError != ErrorInsufficientBuffer || needed == 0))
        {
            throw new Win32Exception(firstError, "Failed to enumerate printers.");
        }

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
            if (firstResult && needed == 0)
            {
                return true;
            }

            if (!firstResult && (firstError != ErrorInsufficientBuffer || needed == 0))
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
                    var printer = Marshal.PtrToStringUni(info.PrinterName);
                    var user = Marshal.PtrToStringUni(info.UserName) ?? "";
                    var document = Marshal.PtrToStringUni(info.Document) ?? "";
                    var (copies, duplex, color) = ReadDevMode(info.DevMode);

                    result.Add(new ObservedPrintJob(
                        (int)info.JobId,
                        printerName,
                        string.IsNullOrWhiteSpace(printer) ? printerName : printer,
                        user,
                        document.Length <= 1024 ? document : document[..1024],
                        ConvertSubmittedTime(info.Submitted),
                        (int)info.TotalPages,
                        (int)info.PagesPrinted,
                        copies,
                        duplex,
                        color,
                        info.Status));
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

    private static DateTimeOffset? ConvertSubmittedTime(SystemTime value)
    {
        try
        {
            return new DateTimeOffset(
                value.Year,
                value.Month,
                value.Day,
                value.Hour,
                value.Minute,
                value.Second,
                value.Milliseconds,
                TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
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
