using System.Runtime.InteropServices;

namespace MessageLink.App.Services;

// Windows' own progress on the Message Link taskbar button (ITaskbarList3.SetProgressState and SetProgressValue), for the
// launch's still-loading indicator (MainWindow.StartupIndicator). A fill the shell draws on its own button, so nothing in
// the window moves for it. Only called while the window has a button: hidden in the tray it has none, and the button
// Windows makes again when the window comes back starts without one, so the caller sets it again then.
//
// A failure is never the launch's problem: the first one turns this off for the run and is kept for the caller's one
// outcome line, by its HRESULT only.
internal sealed class TaskbarProgress(nint window)
{
    private const ulong Total = 1000;
    private const int NoProgress = 0, Normal = 0x2;
    private ITaskbarList3? list;
    private bool stateSet;

    public int Updates { get; private set; }
    // The HRESULT of the call that failed, and which step it was; null while nothing has.
    public string? Failure { get; private set; }

    public void Set(double fraction)
    {
        if (Failure is not null || window == 0) return;
        try
        {
            list ??= Create();
            if (!stateSet) { list.SetProgressState(window, Normal); stateSet = true; }
            list.SetProgressValue(window, (ulong)Math.Round(Math.Clamp(fraction, 0, 1) * Total), Total);
            Updates++;
        }
        catch (Exception failure) { Failed(failure, "set"); }
    }

    // The button Windows makes for a window shown again has no progress on it; the next Set puts it back.
    public void Forget() => stateSet = false;

    public void Clear()
    {
        if (Failure is not null || list is null || window == 0) return;
        try { list.SetProgressState(window, NoProgress); stateSet = false; }
        catch (Exception failure) { Failed(failure, "clear"); }
    }

    private void Failed(Exception failure, string step) => Failure = $"step={step} hresult=0x{failure.HResult:X8}";

    private static ITaskbarList3 Create()
    {
        var created = (ITaskbarList3)new TaskbarList();
        created.HrInit();
        return created;
    }

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")] private class TaskbarList { }

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr window);
        void DeleteTab(IntPtr window);
        void ActivateTab(IntPtr window);
        void SetActiveAlt(IntPtr window);
        void MarkFullscreenWindow(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr window, ulong completed, ulong total);
        void SetProgressState(IntPtr window, int flags);
    }
}
