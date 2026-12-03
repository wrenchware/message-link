using System.Runtime.InteropServices;

namespace MessageLink.App.Services;

// One place for the window messages Windows sends the main window that WinUI does not surface: the session ending, a
// global hotkey, power and lock changes. Each feature adds the messages it wants here instead of subclassing the window
// again. A third comctl32 subclass beside WindowBackground's (id 1) and WindowCommands' (id 2). Handles, not WinUI
// windows, so the contract harness can drive it with a plain window of its own.
//
// Several handlers may share a message: they are asked in the order they were added, the first to return a value
// answers Windows, and a handler that returns null passes the message on. A handler that throws is logged by the
// exception's type and passes it on too. Call everything on the window's own thread.
internal sealed class WindowMessages : IDisposable
{
    private const nuint SubclassId = 3;
    private const uint NonClientDestroy = 0x0082;
    private readonly nint handle;
    // Kept alive for as long as the subclass is installed: comctl32 holds only the function pointer.
    private readonly SubclassProc proc;
    private readonly Dictionary<uint, List<Func<nint, nint, nint?>>> handlers = [];
    private bool installed;

    private WindowMessages(nint handle)
    {
        this.handle = handle;
        proc = Handle;
    }

    // Null when Windows refuses the subclass; callers carry on without it.
    public static WindowMessages? Install(nint hwnd)
    {
        if (hwnd == 0) return null;
        var messages = new WindowMessages(hwnd);
        if (!SetWindowSubclass(hwnd, messages.proc, SubclassId, 0)) return null;
        messages.installed = true;
        return messages;
    }

    // (wParam, lParam) -> the result to return to Windows, or null to pass the message on.
    public void Add(uint message, Func<nint, nint, nint?> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (!handlers.TryGetValue(message, out var list)) handlers[message] = list = [];
        list.Add(handler);
    }

    // Every handler of that message.
    public void Remove(uint message) => handlers.Remove(message);

    public void Dispose()
    {
        if (!installed) return;
        installed = false;
        RemoveWindowSubclass(handle, proc, SubclassId);
        handlers.Clear();
    }

    private nint Handle(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (handlers.TryGetValue(message, out var list) && list.Count > 0)
        {
            // A copy, so a handler may add or remove handlers while it runs.
            foreach (var handler in list.ToArray())
            {
                nint? result;
                try { result = handler(wParam, lParam); }
                catch (Exception error)
                {
                    AppLog.Write($"window message handler failed message=0x{message:X4} error={error.GetType().Name}");
                    continue;
                }
                if (result is { } answer) return answer;
            }
        }
        // The window is going away: take the subclass off with it, as comctl32 asks.
        if (message == NonClientDestroy && installed)
        {
            installed = false;
            RemoveWindowSubclass(window, proc, SubclassId);
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private delegate nint SubclassProc(nint handle, uint message, nint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint handle, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint handle, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint handle, uint message, nint wParam, nint lParam);
}
