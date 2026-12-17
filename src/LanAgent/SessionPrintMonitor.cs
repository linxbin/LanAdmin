using System.Buffers.Binary;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace LanAgent;

internal sealed class SessionPrintMonitor(ILogger logger)
{
    private static readonly TimeSpan SessionRefresh = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private const string PipePrefix = "LanAdmin.PrintAudit.";
    private const int MaxMessageBytes = 2 * 1024 * 1024;

    public async Task MonitorAsync(
        Action<uint, SessionQueueSnapshot> onSnapshot, Action<uint> onDisconnect, CancellationToken stoppingToken)
    {
        var monitors = new Dictionary<uint, SessionMonitor>();
        var discoveryFailed = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var active = GetActiveSessions();
                    discoveryFailed = false;
                    foreach (var (sessionId, monitor) in monitors.ToArray())
                    {
                        if (!active.Contains(sessionId))
                        {
                            monitor.Cancel.Cancel();
                        }

                        if (monitor.Task.IsCompleted)
                        {
                            monitor.Cancel.Dispose();
                            monitors.Remove(sessionId);
                        }
                    }

                    foreach (var sessionId in active)
                    {
                        if (!monitors.ContainsKey(sessionId))
                        {
                            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                            var task = Task.Run(() => MonitorSessionAsync(sessionId, onSnapshot, onDisconnect, cancel.Token));
                            monitors.Add(sessionId, new SessionMonitor(cancel, task));
                        }
                    }
                }
                catch (Win32Exception ex)
                {
                    if (!discoveryFailed)
                    {
                        logger.LogWarning(ex, "Could not enumerate Windows sessions for print audit.");
                        discoveryFailed = true;
                    }
                }

                await Task.Delay(SessionRefresh, stoppingToken);
            }
        }
        finally
        {
            foreach (var monitor in monitors.Values)
            {
                monitor.Cancel.Cancel();
            }

            try
            {
                await Task.WhenAll(monitors.Values.Select(monitor => monitor.Task));
            }
            finally
            {
                foreach (var monitor in monitors.Values)
                {
                    monitor.Cancel.Dispose();
                }
            }
        }
    }

    private async Task MonitorSessionAsync(
        uint sessionId, Action<uint, SessionQueueSnapshot> onSnapshot, Action<uint> onDisconnect, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var token = SessionProcessLauncher.GetToken(sessionId);
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                var user = identity.User ?? throw new InvalidOperationException("No user SID for the Windows session.");
                var pipeName = PipePrefix + Guid.NewGuid().ToString("N");
                var security = new PipeSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new PipeAccessRule(
                    user, PipeAccessRights.Write | PipeAccessRights.ReadAttributes, AccessControlType.Allow));

                using var pipe = NamedPipeServerStreamAcl.Create(
                    pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
                using var process = SessionProcessLauncher.Start(token, $"--print-session {pipeName}");
                try
                {
                    using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                    await pipe.WaitForConnectionAsync(connectTimeout.Token);
                    if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientProcessId) || clientProcessId != process.Id)
                    {
                        throw new IOException("Print session collector pipe client did not match the launched process.");
                    }

                    logger.LogInformation("Print audit collector connected in Windows session {SessionId}.", sessionId);
                    var header = new byte[sizeof(int)];
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        readTimeout.CancelAfter(TimeSpan.FromMinutes(2));
                        await pipe.ReadExactlyAsync(header, readTimeout.Token);
                        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                        if (length is <= 0 or > MaxMessageBytes)
                        {
                            throw new IOException("Invalid print session message length.");
                        }

                        var payload = new byte[length];
                        await pipe.ReadExactlyAsync(payload, readTimeout.Token);
                        var snapshot = JsonSerializer.Deserialize<SessionQueueSnapshot>(payload, AgentJson.Options);
                        if (snapshot is null || snapshot.Jobs is null ||
                            snapshot.Jobs.Any(job => job is null || job.JobId <= 0 ||
                                job.UserName is null || job.PrinterName is null || job.DocumentName is null ||
                                job.DuplexMode is null || job.QueueName != snapshot.QueueName))
                        {
                            throw new IOException("Invalid print session queue snapshot.");
                        }

                        if (snapshot.Diagnostic is not null)
                        {
                            logger.LogInformation("Print audit Windows session {SessionId}: {Diagnostic}", sessionId, snapshot.Diagnostic);
                        }

                        if (!string.IsNullOrWhiteSpace(snapshot.QueueName))
                        {
                            onSnapshot(sessionId, snapshot);
                        }
                    }
                }
                finally
                {
                    process.Terminate();
                    onDisconnect(sessionId);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or JsonException or
                                      OperationCanceledException or InvalidOperationException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Print audit collector stopped in Windows session {SessionId}.", sessionId);
            }

            try
            {
                await Task.Delay(RetryDelay, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public static async Task RunCollectorAsync(string pipeName)
    {
        if (!pipeName.StartsWith(PipePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipeName[PipePrefix.Length..], "N", out _))
        {
            return;
        }

        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(10_000);
            await ScanSessionQueuesAsync(pipe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // The service owns the pipe and restarts this collector if the session is still active.
        }
    }

    private static async Task ScanSessionQueuesAsync(NamedPipeClientStream pipe)
    {
        var printers = Array.Empty<string>();
        var errors = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var nextRefresh = DateTimeOffset.MinValue;
        var enumerationFailed = false;
        var firstRefresh = true;
        while (pipe.IsConnected)
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= nextRefresh)
            {
                nextRefresh = now + SessionRefresh;
                try
                {
                    var found = PrintSpoolerNative.GetPrinterNames().ToArray();
                    if (firstRefresh || enumerationFailed || !found.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(printers))
                    {
                        await SendAsync(pipe, new SessionQueueSnapshot(null, [], $"Windows exposed {found.Length} print queue(s)."));
                    }

                    foreach (var removed in printers.Except(found, StringComparer.OrdinalIgnoreCase))
                    {
                        errors.Remove(removed);
                        await SendAsync(pipe, new SessionQueueSnapshot(removed, [], null, Removed: true));
                    }

                    printers = found;
                    enumerationFailed = false;
                    firstRefresh = false;
                }
                catch (Win32Exception ex)
                {
                    if (!enumerationFailed)
                    {
                        await SendAsync(pipe, new SessionQueueSnapshot(null, [], $"Could not enumerate print queues: {ex.Message}"));
                        enumerationFailed = true;
                    }
                }
            }

            // Send a heartbeat even when a session has no printer or every queue failed.
            await SendAsync(pipe, new SessionQueueSnapshot(null, [], null));
            foreach (var queueName in printers)
            {
                if (PrintSpoolerNative.TryGetJobs(queueName, out var jobs, out var error))
                {
                    errors.Remove(queueName);
                    await SendAsync(pipe, new SessionQueueSnapshot(queueName, jobs.ToArray(), null));
                }
                else if (!errors.TryGetValue(queueName, out var prior) || prior != error)
                {
                    errors[queueName] = error;
                    await SendAsync(pipe, new SessionQueueSnapshot(null, [], $"Could not scan print queue {queueName}: {error}"));
                }
            }

            await Task.Delay(400);
        }
    }

    private static async Task SendAsync(NamedPipeClientStream pipe, SessionQueueSnapshot snapshot)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(snapshot, AgentJson.Options);
        if (payload.Length > MaxMessageBytes)
        {
            payload = JsonSerializer.SerializeToUtf8Bytes(
                new SessionQueueSnapshot(null, [], "Print queue snapshot exceeded the message size limit."), AgentJson.Options);
        }

        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await pipe.WriteAsync(header);
        await pipe.WriteAsync(payload);
    }

    private static HashSet<uint> GetActiveSessions()
    {
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var buffer, out var count))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to query Windows sessions.");
        }

        try
        {
            var active = new HashSet<uint>();
            var size = Marshal.SizeOf<SessionInfo>();
            for (var index = 0; index < count; index++)
            {
                var info = Marshal.PtrToStructure<SessionInfo>(IntPtr.Add(buffer, index * size));
                if (info.SessionId != 0 && info.State == SessionState.Active)
                {
                    active.Add(info.SessionId);
                }
            }

            return active;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private sealed record SessionMonitor(CancellationTokenSource Cancel, Task Task);

    private enum SessionState
    {
        Active = 0
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        public uint SessionId;
        public IntPtr StationName;
        public SessionState State;
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

}

internal sealed record SessionQueueSnapshot(string? QueueName, ObservedPrintJob[] Jobs, string? Diagnostic, bool Removed = false);
