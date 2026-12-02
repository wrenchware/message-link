using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace MessageLink.App.Services;

// The photo blocks its owner's XAML controls. Give Windows the same relationship so
// a taskbar restore cannot put that disabled surface in front of its usable viewer.
internal sealed class OwnedWindowActivation : IDisposable
{
    private readonly Window owner, child;
    private readonly nint ownerHandle;
    private bool disposed, queued;

    public OwnedWindowActivation(Window owner, Window child)
    {
        this.owner = owner; this.child = child;
        ownerHandle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        Marshal.SetLastPInvokeError(0);
        SetWindowLongPtr(WinRT.Interop.WindowNative.GetWindowHandle(child), -8, ownerHandle); // GWLP_HWNDPARENT (top-level owner)
        if (Marshal.GetLastPInvokeError() != 0) AppLog.Write("photo window ownership could not be assigned");
        owner.Activated += OwnerActivated;
        child.Closed += ChildClosed;
    }

    private void OwnerActivated(object sender, WindowActivatedEventArgs args)
    {
        if (disposed || queued || args.WindowActivationState == WindowActivationState.Deactivated) return;
        queued = true;
        // Let the owner's activation finish first. A delayed callback must not take
        // focus back if the user has already switched to another window again.
        if (!owner.DispatcherQueue.TryEnqueue(() =>
        {
            queued = false;
            if (!disposed && GetForegroundWindow() == ownerHandle) WindowActivation.BringToFront(child);
        })) queued = false;
    }

    private void ChildClosed(object sender, WindowEventArgs args) => Dispose();
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        owner.Activated -= OwnerActivated;
        child.Closed -= ChildClosed;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
