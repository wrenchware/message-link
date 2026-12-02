using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Messenger;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.App;

// The client of the server ("There is always a server"): the proxy talks to this PC's own MessageLinkServer.exe over a named pipe, or with
// `remote` to a server on the network, which is never started from here. Which one this run is was chosen in Program.Main (ProtocolMode.Settle). The sample
// conversations have no server: their port set is the sample's own stand-ins (SampleConversations.Ports), and nothing in this process is a provider.
public partial class App
{
    private static bool LocalRequested => ProtocolMode.Current.Mode == HostingMode.Local;

    // What Program.Main settled, written when the log can be: the lease, and a lease that was held, which made this run a client whatever it was asked.
    private static void LogProtocolChoice()
    {
        foreach (var line in ProtocolMode.Current.Lines) AppLog.Write(line);
        RemoveServerStartup();
    }

    private static WindowClient? AddProtocolLocal(ServiceCollection collection)
    {
        if (!LocalRequested) return null;
        AppLog.Write($"protocol transport={(ProtocolMode.Current.Remote ? "remote" : "local")} version={ProtocolVersion.Current}");
        // No AddBackends(): nothing in this process runs a provider, and the ports below are all there is of them. HelperConnection.RefuseStarts was set in Program.Main.
        return ClientPortRegistrations.AddLocal(collection, ProtocolSeams.CreateLocal);
    }

    // `local`, once the services exist: the sends an earlier run left unknown are asked about as soon as they are read, and the link begins trying the server
    // (attach, else start). Neither waits for anything: the window is built from this PC's own copies.
    private static void StartLocalProtocol(IServiceProvider provider)
    {
        if (!LocalRequested) return;
        var seams = provider.GetRequiredService<ProtocolSeams>();
        // Before anything is read: the private reading choice is made private for every service and then decided from the server's rows (SharedPrivateReading).
        provider.GetRequiredService<SharedPrivateReading>();
        // Made now, so the sends an earlier run left unknown are asked about as soon as they are read (the composition's SendLater wires the reconcile).
        provider.GetRequiredService<InterruptedSends>();
        seams.Link!.Begin();
        // A server on the network keeps its logs where only a shell reaches them: the server's owner keeps copies here instead (protocol 18). A local server's are already on this PC.
        if (ProtocolMode.Current.Remote) _ = CopyServerLogsAsync(seams);
        // A device asking to join the server this PC manages (protocol 21) is said here, once each: the server's owner may be looking at Message Link rather than at the server's page.
        // Not for the PC's own server: its devices.* are the network door's, which the pipe does not carry; its page answers requests to join.
        if (ProtocolMode.Current.Remote) _ = WatchJoinRequestsAsync(seams);
    }

    private static readonly TimeSpan JoinWatchInterval = TimeSpan.FromSeconds(10);

    private static async Task WatchJoinRequestsAsync(ProtocolSeams seams)
    {
        try
        {
            await seams.Link!.Ready;
            var devices = new PairedDevicesProxy(seams.Client);
            var told = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                await Task.Delay(JoinWatchInterval);
                if (seams.Client.Version is not >= ProtocolVersion.JoinRequests) continue;
                IReadOnlyList<JoinRequest> waiting;
                try { waiting = await devices.JoinRequestsAsync(); }
                // Only the server's owner answers requests: any other PC stops asking for good.
                catch (MessageLink.Core.Backend.BackendException refused) when (refused.Failure == MessageLink.Core.Backend.BackendFailure.Forbidden) { return; }
                catch (Exception) { continue; }
                foreach (var request in waiting.Where(request => told.Add(request.Id)))
                {
                    AppLog.Write("server join noticed");
                    var notice = MessageLink.App.Services.Move.ServerAdminWords.JoinNotice(request.DeviceName, request.Code);
                    if (Ports.Main is { } window) window.DispatcherQueue.TryEnqueue(() => window.ShowJoinNotice(request.Id, notice));
                }
                told.IntersectWith(waiting.Select(request => request.Id));
                string[] still = [.. waiting.Select(request => request.Id)];
                if (Ports.Main is { } shown) shown.DispatcherQueue.TryEnqueue(() => shown.JoinRequestsWaiting(still));
            }
        }
        catch (Exception failure) { AppLog.Write($"server join watch error={failure.GetType().Name}"); }
    }

    private static async Task CopyServerLogsAsync(ProtocolSeams seams)
    {
        try
        {
            var copies = new ServerLogCopies(new ServerLogsProxy(seams.Client), () => seams.Client.Version, AppPaths.Combine(ServerLogCopies.FolderName), AppLog.Write);
            await copies.RunAsync(seams.Link!.Ready, ServerLogCopies.Interval, CancellationToken.None);
        }
        catch (Exception failure) { AppLog.Write($"server logs error={failure.GetType().Name}"); }
    }

    // Quit with `local`: the window's own sends are waited for within the bound the in-process quit gives sends, then the server is asked to stop if
    // this window started it, or left running for the server's owner if not (LocalQuit). Before the connection is let go with the services.
    private async Task StopLocalAsync(ShutdownBudget budget)
    {
        try
        {
            var seams = services?.GetService<ProtocolSeams>();
            // First: a server stopped from here on (by this quit, or by the tray's Quit Message Link and server) is not one the link starts again.
            seams?.Link?.Quitting();
            var outbox = services?.GetService<MessageLink.Presentation.Services.Outbox>();
            // Also what is not the outbox's: a reaction, an edit or an unsend still waiting for its answer (ProtocolClient.MutationsInFlight), whose answer goes with the connection.
            await LocalQuit.RunAsync(() => Math.Max(outbox?.SendingCount ?? 0, seams?.Client.MutationsInFlight ?? 0), seams?.ServerShutdown, seams?.Link?.OwnsServer == true, seams?.Link?.ServerExit,
                budget.Sends, budget.Providers + budget.Sweep, TimeSpan.FromMilliseconds(100), AppLog.Write);
            // The tray's Quit Message Link and server: this PC's own server goes too, once this window's sends are settled.
            if (StopServerOnQuit && ProtocolMode.Current.OwnServer) await StopOwnServerAsync(budget);
        }
        catch (Exception failure) { AppLog.Write($"shutdown server error={failure.GetType().Name}"); }
    }

    // The port set every decorator below wraps (ClientPortRegistrations.AddPorts): the server's proxies, or the sample's stand-ins (HostingMode.Sample), and
    // nothing else: no provider, router or helper is ever in this process.
    private static ClientPorts PortSet(IServiceProvider provider) => provider.GetRequiredService<ClientPorts>();

    // Returning an archived conversation to the inbox when a message arrives. In the sample, where nothing arrives, the plain
    // unarchiver over its refusing settings port. A client of a server leaves group conversations to a server of protocol 4 or later, and the one-to-one
    // conversations outside its merges to one of 5 or later (which reads the merges), which returns them once for every client; it does the rest itself (its
    // merges always), deciding by each arrival's connection (IncomingUnarchiveSplit). Its own asks carry an id made from the arriving event alone
    // (IncomingMessageUnarchiver.ArrivalId), so the server's journal makes every ask for one arrival, two clients' or a client's and its own, one.
    private static IncomingMessageUnarchiver IncomingUnarchiver(IServiceProvider provider)
    {
        var settings = provider.GetRequiredService<IChatSettingsBackend>();
        var messages = provider.GetRequiredService<IMessageSender>();
        var state = provider.GetRequiredService<PrivateState>();
        var merges = provider.GetRequiredService<MergedConversations>();
        if (provider.GetService<ProtocolSeams>() is not { } seams) return new IncomingMessageUnarchiver(settings, messages, state, merges: merges);
        return new IncomingMessageUnarchiver(settings, messages, state, merges: merges)
        {
            // The version read once, so both answers are the same connection's. Groups go by the version; one-to-one conversations by what the server says
            // it does (ServerLimits.UnarchivesChats), since a server that cannot read the merges takes none whatever its version. A conversation this client no
            // longer merges but whose unmerge has not reached the server yet is the client's: the server, reading the merges it holds, still leaves it to the
            // merge (ServerMayHold).
            Takes = chat => seams.Client.Version is var version
                && (IncomingUnarchiveSplit.ClientTakes(ProtocolVersion.ServerUnarchivesAt(version), ProtocolVersion.ServerUnarchivesChatsFor(version, seams.State.Limits), chat)
                    || merges.ServerMayHold(chat.Id)),
            Submit = (chatId, attempt, cancellationToken) => seams.Messaging.UnarchiveAsync(attempt, chatId, cancellationToken),
            Log = AppLog.Write,
        };
    }
}
