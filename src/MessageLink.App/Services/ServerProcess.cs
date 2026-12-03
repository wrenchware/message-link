using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MessageLink.App.Services;

/// <summary>
/// Starts <c>MessageLinkServer.exe</c> outside any job this process is in (who starts it). A window launched by an installer, a shell or a
/// tool that keeps its children in a kill-on-close job would otherwise take the server with it when it ends, which defeats the server outliving a window that
/// crashed for its own grace period. <c>CREATE_BREAKAWAY_FROM_JOB</c> is refused with access denied when the job does not allow breakaway; the start is then
/// made the ordinary way and says so. <c>CreateProcess</c> rather than <see cref="System.Diagnostics.Process"/>: it passes <c>bInheritHandles = FALSE</c>, so the
/// server holds nothing of this process's (the pipe, the stores, a log file) beyond what it opens itself.
/// </summary>
internal static class ServerProcess
{
    /// <param name="Breakaway">The flag was accepted: the server is outside this process's job, if it is in one.</param>
    /// <param name="Terminate">Ends the process this start made, and only it; true when it is ended or already gone.</param>
    internal sealed record Started(int Id, Task<int> Exited, bool Breakaway, Func<bool> Terminate);

    private const uint CreateNoWindow = 0x08000000, CreateBreakawayFromJob = 0x01000000, StillActive = 259;
    private const int AccessDenied = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory, ref StartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Starts <paramref name="executable"/> with no window, the environment of this process and no inherited handle, outside this process's job when
    /// <paramref name="allowBreakaway"/> is true and the job permits it. Packaged runs pass false so the server stays in Windows' package job for clean
    /// uninstall teardown. Throws <see cref="Win32Exception"/> when it cannot be started.
    /// </summary>
    public static Started Spawn(string executable, IReadOnlyList<string> arguments, string? workingDirectory, bool allowBreakaway = true)
    {
        var line = CommandLine(executable, arguments);
        if (allowBreakaway)
        {
            if (TryCreate(executable, line, workingDirectory, CreateNoWindow | CreateBreakawayFromJob, out var broken, out var breakError))
                return Watch(broken, breakaway: true);
            // Only a job that forbids breakaway answers access denied to the flag; any other failure is the same one the plain start would meet.
            if (breakError != AccessDenied) throw new Win32Exception(breakError);
        }
        if (!TryCreate(executable, line, workingDirectory, CreateNoWindow, out var information, out var error)) throw new Win32Exception(error);
        return Watch(information, breakaway: false);
    }

    private static bool TryCreate(string executable, string line, string? workingDirectory, uint flags, out ProcessInformation information, out int error)
    {
        var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>() };
        // CreateProcess may write into its command line, so it is given a buffer of its own each time.
        var ok = CreateProcess(executable, new StringBuilder(line), IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero,
            string.IsNullOrEmpty(workingDirectory) ? null : workingDirectory, ref startup, out information);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    private static Started Watch(ProcessInformation information, bool breakaway)
    {
        CloseHandle(information.Thread);
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The one handle CreateProcess gave, for the wait and for Terminate, closed once the process has ended (or with this process). While it is open Windows
        // keeps the process's id from being given to another program, so Terminate can only ever end this one; found by its id instead, a server that exited
        // in between could be another program by then.
        var process = new SafeProcessHandle(information.Process, ownsHandle: true);
        var wait = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(information.Process, ownsHandle: false) };
        ThreadPool.RegisterWaitForSingleObject(wait, (_, _) =>
        {
            var code = GetExitCodeProcess(process, out var value) ? unchecked((int)value) : -1;
            wait.Dispose();
            process.Dispose();
            exited.TrySetResult(code);
        }, null, Timeout.Infinite, executeOnlyOnce: true);
        return new((int)information.ProcessId, exited.Task, breakaway, () => Terminate(process, exited.Task));
    }

    private static bool Terminate(SafeProcessHandle process, Task<int> exited)
    {
        if (exited.IsCompleted) return true;
        try
        {
            if (TerminateProcess(process, 1)) return true;
            // Refused for a process already on its way out; otherwise it was not this process's to end.
            return GetExitCodeProcess(process, out var code) && code != StillActive;
        }
        // Closed by the wait above: the process has ended.
        catch (ObjectDisposedException) { return true; }
    }

    // The Windows rules for one argument (backslashes before a quote double, the quote is escaped): the arguments are words and numbers, but the path is not.
    internal static string CommandLine(string executable, IReadOnlyList<string> arguments)
    {
        var line = new StringBuilder(Quote(executable));
        foreach (var argument in arguments) line.Append(' ').Append(Quote(argument));
        return line.ToString();
    }

    private static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"']) < 0) return argument;
        var quoted = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') quoted.Append('\\', slashes * 2 + 1).Append('"');
            else quoted.Append('\\', slashes).Append(c);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }
}
