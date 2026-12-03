using MessageLink.Core.Services;

namespace MessageLink.App.Services.Messenger;

internal sealed partial class MessengerBackend
{
    // The app's own close, awaited and bounded by the caller. It deliberately skips the lock DisposeAsync waits on: a
    // connect holds that lock through the whole sign-in, which is exactly the case where the helper most needs closing,
    // and waiting on it would spend the whole shutdown budget without ever closing the pipe. A connect caught in the
    // middle fails with "Helper disconnected", and the slot's closing keeps that from looking like a helper to
    // recover.
    internal async Task ShutdownAsync()
    {
        Helper.BeginClosing();
        var started = Helper.Release();
        if (started is null) return;
        realtime.Writer.TryWrite(new(RealtimeKind.Disconnected));
        await started.DisposeAsync();
    }
}
