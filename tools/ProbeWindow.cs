// The windows a native probe talks to, found by class and owner, and every message a probe posts or sends to one.
// The installed app registers the same tray class as a development copy (TrayIcon.AppWindowClass, "MessageLink.Tray"),
// and the installed server the same as the probe's own (ServerWindowClass), so a lookup by class alone can return the
// real app's window, and a click posted to it opens the real app. A window handle also outlives its window and can be
// reused by another process's, so each message is checked again, right before it goes, against the process the probe
// launched and the class it expects; a window that fails that gets nothing.
//
// Loaded by tools\Probe-Shell.ps1, Probe-Tray.ps1 and Probe-SessionEnd.ps1 (Add-Type -Path) and linked into the harness
// (TrayChecks). Windows PowerShell compiles it as C# 5, so nothing newer belongs here.
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class ProbeWindow
{
    static readonly IntPtr MessageOnly = new IntPtr(-3); // HWND_MESSAGE
    const int InvalidWindowHandle = 1400; // ERROR_INVALID_WINDOW_HANDLE
    const int Restarts = 8;

    delegate bool EnumProc(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, IntPtr title);
    [DllImport("kernel32.dll")] static extern void SetLastError(uint code);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    // The process's tray window of this class: a message-only one first, then a top-level one (TrayIcon makes a hidden
    // top-level window, which also hears "TaskbarCreated"). Zero when the process owns none, and the caller then posts nothing.
    public static IntPtr TrayOf(int pid, string className)
    {
        if (pid <= 0) return IntPtr.Zero;
        var found = MessageOnlyOf(pid, className, OwnerOf);
        return found != IntPtr.Zero ? found : TopLevelOf(pid, className);
    }

    // Message-only windows cannot be enumerated, only walked with FindWindowEx. A window of another process destroyed
    // between two steps of the walk makes the next step fail (ERROR_INVALID_WINDOW_HANDLE) rather than continue, so the
    // walk then starts again from the first window. ownerOf is GetWindowThreadProcessId's process, or the harness's stand-in.
    public static IntPtr MessageOnlyOf(int pid, string className, Func<IntPtr, uint> ownerOf)
    {
        if (pid <= 0) return IntPtr.Zero;
        for (var attempt = 0; attempt <= Restarts; attempt++)
        {
            var window = IntPtr.Zero;
            var restart = false;
            while (true)
            {
                var after = window;
                SetLastError(0);
                window = FindWindowExW(MessageOnly, after, className, IntPtr.Zero);
                if (window == IntPtr.Zero)
                {
                    restart = after != IntPtr.Zero && Marshal.GetLastWin32Error() == InvalidWindowHandle;
                    break;
                }
                if (ownerOf(window) == (uint)pid) return window;
            }
            if (!restart) break;
        }
        return IntPtr.Zero;
    }

    static IntPtr TopLevelOf(int pid, string className)
    {
        var found = IntPtr.Zero;
        EnumWindows((window, data) =>
        {
            if (OwnerOf(window) == (uint)pid && ClassOf(window) == className) { found = window; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // Still a window, of this class, owned by this process: what every post and send below asks first.
    public static bool StillOwnedBy(IntPtr window, int pid, string className)
    {
        return pid > 0 && window != IntPtr.Zero && IsWindow(window) && OwnerOf(window) == (uint)pid && ClassOf(window) == className;
    }

    // False, with nothing posted, when the window is no longer the process's of this class.
    public static bool Post(IntPtr window, int pid, string className, uint message, IntPtr wParam, IntPtr lParam)
    {
        return StillOwnedBy(window, pid, className) && PostMessageW(window, message, wParam, lParam);
    }

    // The answer (SMTO_NORMAL), or null when the window is no longer the process's of this class (nothing sent) or did not
    // answer within the timeout.
    public static long? Send(IntPtr window, int pid, string className, uint message, long wParam, long lParam, uint timeout)
    {
        if (!StillOwnedBy(window, pid, className)) return null;
        IntPtr result;
        if (SendMessageTimeoutW(window, message, new IntPtr(wParam), new IntPtr(lParam), 0, timeout, out result) == IntPtr.Zero) return null;
        return result.ToInt64();
    }

    static uint OwnerOf(IntPtr window)
    {
        uint owner;
        return GetWindowThreadProcessId(window, out owner) == 0 ? 0 : owner;
    }

    static string ClassOf(IntPtr window)
    {
        var name = new StringBuilder(256);
        return GetClassNameW(window, name, name.Capacity) == 0 ? "" : name.ToString();
    }
}
