namespace MessageLink.App.Services;

// Whether the main window has a dialog open. The window reports it as it opens and closes one; the Google sign-in keeper waits on it in this
// process, and a server in another one is told it with the rest of the client's state (client.state). No WinUI types, so
// the contract harness links this file.
internal sealed class AppBusy
{
    public static AppBusy Shared { get; } = new();

    private volatile bool busy;

    public bool Busy => busy;

    // Raised with the new answer, only when it changes, on the thread that reported it.
    public event Action<bool>? Changed;

    public void Set(bool value)
    {
        if (busy == value) return;
        busy = value;
        Changed?.Invoke(value);
    }
}
