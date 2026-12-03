using System.Runtime.InteropServices;

namespace MessageLink.App.Services;

// The user's own window commands, seen before Windows acts on them. Only minimize: the window menu and a click on
// the active taskbar button send WM_SYSCOMMAND/SC_MINIMIZE, and a handler that returns true takes the command over, so
// Windows never plays the minimize. Win+D is not SC_MINIMIZE and passes untouched. That WinUI's caption button in the
// extended title bar goes the same way is expected rather than proven; "window hidden to tray reason=minimize" in
// app.log after pressing it is the proof, and its absence means it minimized around this.
// A second comctl32 subclass beside WindowBackground's (id 1). Handles, not WinUI windows, so the contract harness can
// drive it with a plain window of its own.
internal static class WindowCommands
{
    private const uint SystemCommand = 0x0112;
    internal const int Minimize = 0xF020;
    private const nuint SubclassId = 2;
    private static readonly SubclassProc Proc = Handle;
    private static readonly Dictionary<nint, Func<bool>> Minimizers = [];

    // Call on the window's own thread, and Remove before the window is destroyed.
    internal static bool Install(nint handle, Func<bool> minimize)
    {
        if (Minimizers.ContainsKey(handle)) return true;
        Minimizers[handle] = minimize;
        if (SetWindowSubclass(handle, Proc, SubclassId, 0)) return true;
        Minimizers.Remove(handle);
        return false;
    }

    internal static void Remove(nint handle)
    {
        if (Minimizers.Remove(handle)) RemoveWindowSubclass(handle, Proc, SubclassId);
    }

    // Why a minimize the tray could take is left to Windows instead, or null to take it. Each is something a hide would
    // strand: the launch hold, the photo viewer (a real minimize takes it along, a hide leaves it on screen) and a dialog
    // waiting on an answer. The first that applies is the one app.log names.
    internal static string? KeptOnTaskbar(bool heldForLaunch, bool photoOpen, bool dialogOpen) =>
        heldForLaunch ? "launch" : photoOpen ? "photo" : dialogOpen ? "dialog" : null;

    // The low four bits of a system command are Windows' own; the command is the rest.
    private static nint Handle(nint handle, uint message, nint wParam, nint lParam, nuint id, nuint data) =>
        message == SystemCommand && ((int)wParam & 0xFFF0) == Minimize && Minimizers.TryGetValue(handle, out var minimize) && minimize()
            ? 0 : DefSubclassProc(handle, message, wParam, lParam);

    private delegate nint SubclassProc(nint handle, uint message, nint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint handle, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint handle, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint handle, uint message, nint wParam, nint lParam);
}
