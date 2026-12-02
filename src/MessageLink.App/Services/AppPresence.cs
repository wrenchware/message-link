using MessageLink.Core.Services;

namespace MessageLink.App.Services;

// Whether anybody could be looking at Message Link: some window of it shown and not minimized, and the session not locked.
// A provider that polls can ask less often while nobody is (Instagram, where every request is made of the user's real
// account). The windows report themselves (WindowPresence); the main window reports the lock. No WinUI types, so the
// contract harness links this file and drives it by hand.
//
// A window is a key, never held past its Closed: it is forgotten there, so nothing here keeps a closed window alive.
internal sealed class AppPresence : IAppPresence
{
    public static AppPresence Shared { get; } = new();

    private readonly object gate = new();
    private readonly Dictionary<object, bool> windows = new(ReferenceEqualityComparer.Instance);
    private bool locked, present;

    // Raised with the new answer, only when it changes, on whichever thread reported the change.
    public event Action<bool>? Changed;

    // Nobody present until a window says it is shown: a launch into the tray starts away, which is what it is.
    public bool Present { get { lock (gate) return present; } }

    public void Window(object window, bool shown)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (gate) windows[window] = shown;
        Update();
    }

    public void Forget(object window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (gate) windows.Remove(window);
        Update();
    }

    public void SessionLocked(bool value)
    {
        lock (gate) locked = value;
        Update();
    }

    private void Update()
    {
        bool now;
        lock (gate)
        {
            now = !locked && windows.Values.Any(shown => shown);
            if (now == present) return;
            present = now;
        }
        Changed?.Invoke(now);
    }
}
