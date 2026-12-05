using MessageLink.App.Services.Hermes;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.SampleServer;

/// <summary>
/// Hermes's threads in the sample (<see cref="SampleHermes"/>): every hermes: id goes to the real Hermes backend, and what a server's routers refuse in a Hermes
/// thread (replying, reacting, editing, removing, settings, deleting the conversation) is refused here too, by name.
/// </summary>
internal sealed partial class SampleProvider
{
    internal HermesBackend? Hermes { get; private set; }

    private static bool Herm(string? id) => HermesIds.Owns(id);
    private HermesBackend H => Hermes ?? throw Missing();
    private static BackendException Refused(Sentence what) => new(BackendFailure.Unsupported, $"Hermes in Message Link cannot {what}.");

    /// <summary>Serves Hermes's threads beside the sample's own; its typing (Hermes at work, with what it is doing) joins the sample's.</summary>
    public void Attach(HermesBackend hermes, CancellationToken stop)
    {
        Hermes = hermes;
        _ = Task.Run(async () =>
        {
            try { await foreach (var update in hermes.WatchAsync(stop).ConfigureAwait(false)) typing.Writer.TryWrite(update); }
            catch (OperationCanceledException) { }
        });
    }
}
