using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LanAgent;

internal static class NotifierProcessManager
{
    private static readonly object SyncRoot = new();
    private static readonly TimeSpan LaunchAttemptInterval = TimeSpan.FromMinutes(5);
    private static DateTimeOffset _lastLaunchAttemptAt = DateTimeOffset.MinValue;
    private static uint _lastSessionId = uint.MaxValue;

    public static void EnsureRunning(ILogger logger)
    {
        var sessionId = NativeMethods.WTSGetActiveConsoleSessionId();
        if (sessionId == uint.MaxValue)
        {
            return;
        }

        lock (SyncRoot)
        {
            if (_lastSessionId == sessionId && DateTimeOffset.UtcNow - _lastLaunchAttemptAt < LaunchAttemptInterval)
            {
                return;
            }

            _lastSessionId = sessionId;
            _lastLaunchAttemptAt = DateTimeOffset.UtcNow;
        }

        try
        {
            using var token = SessionProcessLauncher.GetToken(sessionId);
            using var process = SessionProcessLauncher.Start(token, "--notifier");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to launch notifier for session {SessionId}.", sessionId);
        }
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll")]
        public static extern uint WTSGetActiveConsoleSessionId();
    }
}

internal static class SessionProcessLauncher
{
    public static SafeAccessTokenHandle GetToken(uint sessionId)
    {
        if (!NativeMethods.WTSQueryUserToken(sessionId, out var token))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to query the session user token.");
        }

        return token;
    }

    public static SessionProcess Start(SafeAccessTokenHandle userToken, string arguments)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException("Agent executable path is unavailable.");
        }

        IntPtr environmentBlock = IntPtr.Zero;

        try
        {
            if (!NativeMethods.CreateEnvironmentBlock(out environmentBlock, userToken, false))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create environment block.");
            }

            var startupInfo = new NativeMethods.StartupInfo
            {
                Cb = Marshal.SizeOf<NativeMethods.StartupInfo>(),
                Desktop = @"winsta0\default"
            };

            var commandLine = new StringBuilder($"\"{executable}\" {arguments}");
            var workingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory;

            if (!NativeMethods.CreateProcessAsUser(
                    userToken,
                    executable,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    NativeMethods.CreateUnicodeEnvironment | NativeMethods.CreateNoWindow,
                    environmentBlock,
                    workingDirectory,
                    ref startupInfo,
                    out var processInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create process in the user session.");
            }

            NativeMethods.CloseHandle(processInfo.Thread);
            return new SessionProcess(processInfo.ProcessId, new SafeProcessHandle(processInfo.Process, ownsHandle: true));
        }
        finally
        {
            if (environmentBlock != IntPtr.Zero)
            {
                NativeMethods.DestroyEnvironmentBlock(environmentBlock);
            }
        }
    }

    internal sealed record SessionProcess(int Id, SafeProcessHandle Handle) : IDisposable
    {
        public void Terminate() => NativeMethods.TerminateProcess(Handle, 0);

        public void Dispose() => Handle.Dispose();
    }

    private static class NativeMethods
    {
        public const uint CreateNoWindow = 0x08000000;
        public const uint CreateUnicodeEnvironment = 0x00000400;

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSQueryUserToken(uint sessionId, out SafeAccessTokenHandle token);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyEnvironmentBlock(IntPtr environment);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateProcessAsUser(
            SafeAccessTokenHandle token,
            string? applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct StartupInfo
        {
            public int Cb;
            public string? Reserved;
            public string? Desktop;
            public string? Title;
            public int X;
            public int Y;
            public int XSize;
            public int YSize;
            public int XCountChars;
            public int YCountChars;
            public int FillAttribute;
            public int Flags;
            public short ShowWindow;
            public short Reserved2;
            public IntPtr Reserved2Pointer;
            public IntPtr StdInput;
            public IntPtr StdOutput;
            public IntPtr StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread;
            public int ProcessId;
            public int ThreadId;
        }
    }
}
