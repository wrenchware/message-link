using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// The port set in the window's container: a client of a server registers its <see cref="ProtocolSeams"/>' and nothing else of the backends' side, whether the
/// server is this PC's own or one on the network, and the sample conversations register their invented one (SampleConversations.Ports.cs) by the same
/// routine. No backend, router or helper type is named here, and a harness check holds the <c>local</c> composition to that.
/// </summary>
internal static class ClientPortRegistrations
{
    /// <summary>
    /// Every port the window reads or calls, from the one port set <paramref name="ports"/> gives. The ones the window wraps in its own decorators
    /// (<see cref="ClientPorts"/> names them) are not registered here: App.xaml.cs reads them from the port set registered here, and so does what asks
    /// the connection state.
    /// </summary>
    public static void AddPorts(IServiceCollection collection, Func<IServiceProvider, ClientPorts> ports)
    {
        collection.Replace(ServiceDescriptor.Singleton(ports));
        // Messaging, the directory and media.
        collection.Replace(ServiceDescriptor.Singleton<IMessageSender>(sp => Ports(sp).Sender));
        collection.Replace(ServiceDescriptor.Singleton<IChatSettingsBackend>(sp => Ports(sp).ChatSettings));
        collection.Replace(ServiceDescriptor.Singleton<IChatDeletion>(sp => Ports(sp).Deletion));
        collection.Replace(ServiceDescriptor.Singleton<IMessageActions>(sp => Ports(sp).Actions));
        collection.Replace(ServiceDescriptor.Singleton<IMessageMutations>(sp => Ports(sp).Mutations));
        collection.Replace(ServiceDescriptor.Singleton<IMessagePeek>(sp => Ports(sp).Peek));
        collection.Replace(ServiceDescriptor.Singleton<IContactBackend>(sp => Ports(sp).Contacts));
        collection.Replace(ServiceDescriptor.Singleton<IGroupBackend>(sp => Ports(sp).Groups));
        collection.Replace(ServiceDescriptor.Singleton<IGroupManagement>(sp => Ports(sp).GroupManagement));
        collection.Replace(ServiceDescriptor.Singleton<IMediaReader>(sp => Ports(sp).MediaReader));
        collection.Replace(ServiceDescriptor.Singleton<IAttachmentBackend>(sp => Ports(sp).Attachments));
        collection.Replace(ServiceDescriptor.Singleton<IChatBackend>(sp => Ports(sp).Accounts));
        // The account ports.
        collection.Replace(ServiceDescriptor.Singleton<IMessengerAccount>(sp => Ports(sp).MessengerAccount));
        collection.Replace(ServiceDescriptor.Singleton<IInstagramAccount>(sp => Ports(sp).InstagramAccount));
        collection.Replace(ServiceDescriptor.Singleton<IGoogleMessagesAccount>(sp => Ports(sp).GoogleAccount));
        collection.Replace(ServiceDescriptor.Singleton<IGoogleVoiceAccounts>(sp => Ports(sp).VoiceAccounts));
        collection.Replace(ServiceDescriptor.Singleton<IHermesAccount>(sp => Ports(sp).HermesAccount));
        // The host's helpers and cache sizes, which the window, the console and Settings read through ServerDiagnosticsReader.
        collection.Replace(ServiceDescriptor.Singleton<IServerDiagnostics>(sp => Ports(sp).Diagnostics));
        // Who is paired, the local key and the saved-message scopes, and the profile keys the window and the Presentation services file things under.
        collection.Replace(ServiceDescriptor.Singleton<IServerIdentity>(sp => Ports(sp).Identity));
        collection.Replace(ServiceDescriptor.Singleton<IAccessTokenStore>(sp => Ports(sp).AccessTokens));
        // Pictures and clips warmed in the server's cache, cards asked for, and the catch-ups heard. A photo the window will draw is still read through
        // IMediaReader (media.read) and decoded here; these are the parts that only ever touch the host's cache or ask a provider.
        collection.Replace(ServiceDescriptor.Singleton<IMediaPreparer>(sp => Ports(sp).MediaPreparer));
        collection.Replace(ServiceDescriptor.Singleton<IIncomingCards>(sp => Ports(sp).IncomingCards));
        collection.Replace(ServiceDescriptor.Singleton<ICaughtUpFeed>(sp => Ports(sp).CaughtUp));
    }

    private static ClientPorts Ports(IServiceProvider provider) => provider.GetRequiredService<ClientPorts>();

    /// <summary>
    /// What a window with no backends of its own needs besides the ports (<c>local</c>): the seams from <paramref name="seams"/>, the client as the one that
    /// says what became of a send whose answer was lost, the client composed over a replica of the server's shared state (<see cref="AddClient"/>), and what
    /// only the window adds over it: the private reading choice shared with the other devices. <c>ProviderAvatarReader</c> keeps the pictures it has read; with
    /// this PC's preference and name files it lives in the backends' library for history, holds no provider and starts nothing, which is why these are the only
    /// types from it a client may hold.
    /// </summary>
    public static WindowClient AddLocal(IServiceCollection collection, Func<IServiceProvider, ProtocolSeams> seams)
    {
        collection.AddSingleton(seams);
        collection.AddSingleton<IOperationOutcomes>(sp => sp.GetRequiredService<ProtocolSeams>().Client);
        // The thread copies every conversation is drawn from, saved under the server this client uses (its replica's private
        // state), which exists only once the connection does: given to the copies here rather than when they are made.
        collection.AddSingleton<IThreadCopies>(sp =>
        {
            var copies = sp.GetRequiredService<ProtocolSeams>().Messaging.Copies;
            copies.KeepSaved(new SavedThreadCopies(sp.GetRequiredService<PrivateState>()));
            return copies;
        });
        AddPorts(collection, sp => sp.GetRequiredService<ProtocolSeams>().Ports);
        // The replica of the server's shared state, in a file of its own for each server (ClientLayout.Window), and its scheduled commands, which only a server has.
        var client = AddClient(collection, replica: true, sp =>
        {
            var connection = sp.GetRequiredService<ProtocolSeams>();
            return (new ClientRows.Replica(connection.Client, connection.State, connection.Scheduled), ClientLayout.Window(AppPaths.DataRoot, connection.ServerId));
        });
        // The private reading choice as one setting for every device: rows of the replica from a server that keeps them (protocol version 7), otherwise
        // this PC's saved choice, and private for every service until the replica knows which. Only here: the sample keeps the saved choice, and
        // App.xaml.cs starts its PrivateReading from it. StartLocalProtocol resolves this, so it decides before anything is read.
        collection.AddSingleton(sp =>
        {
            var shared = new SharedPrivateReading(sp.GetRequiredService<ReplicatedStateStore>(), sp.GetRequiredService<MessageLink.Presentation.Services.PrivateReading>(),
                sp.GetRequiredService<IAccessTokenStore>(), () => AppPreferences.PrivateReading, services => AppPreferences.PrivateReading = [.. services], AppLog.Write);
            AppPreferences.Changed += shared.LocalChanged;
            return shared;
        });
        collection.AddSingleton<ProviderAvatarReader>();
        return client;
    }

    /// <summary>
    /// The client composition in the window's container (<see cref="ClientComposition"/>): composed once, the first time any of its parts is asked for, from
    /// the port set registered by <see cref="AddPorts"/>, the rows <paramref name="source"/> names with their layout, and what the window differs on; and each
    /// part registered from it, so the container stays as lazy as the composition and a part only a replica has is registered only over one
    /// (<paramref name="replica"/>). The window's own parts (notifications, the decorators, saved photos) are registered beside these.
    /// The container disposes what these registrations hand out, as it disposes all it made, and the window disposes the composed client after it
    /// (App.Lifecycle.cs).
    /// </summary>
    public static WindowClient AddClient(IServiceCollection collection, bool replica, Func<IServiceProvider, (ClientRows Rows, ClientLayout Layout)> source)
    {
        var client = new WindowClient(sp =>
        {
            var (rows, layout) = source(sp);
            // What was registered for (the parts only a replica has) and what is composed must be the same kind.
            if (rows is ClientRows.Replica != replica) throw new InvalidOperationException("The client's rows are not the kind its parts were registered for.");
            return ClientComposition.Compose(Ports(sp), rows, layout, new ClientHost
            {
                Protector = sp.GetRequiredService<IStateProtector>(),
                Dispatcher = sp.GetRequiredService<MessageLink.Presentation.Services.IUiDispatcher>(),
                Log = AppLog.Write,
                // A client of a server's starts private for every service until SharedPrivateReading decides (App.xaml.cs); the sample's is the saved choice.
                Reading = () => sp.GetRequiredService<MessageLink.Presentation.Services.PrivateReading>(),
                // Asked for as the saved messages are made: the store opens its file then.
                SavedPhotos = () => sp.GetService<MessageLink.Presentation.Services.SavedPhotos>(),
                // The window's list reads ahead, draws the read-here marks and shows drafts, in every mode.
                List = new(ReadsAhead: true, ReadHere: ReadHereRole.Keeps, ShowsDrafts: true),
                // What the window hears of the feed before its list does (App.xaml.cs).
                WatchFeed = sp.GetService<WindowFeedWatch>()?.Over,
                // The container's reader: the composition's, or the one the sample conversations put over it (SampleConversations.Configure).
                ListReader = () => sp.GetRequiredService<IChatReader>(),
                // Which Messenger account a scheduled message's conversation is listed under (App.ScheduledScopeAsync).
                AccountOf = sp.GetService<ScheduledAccountOf>() is { } accounts ? accounts.Of : null,
            });
        });
        // The container disposes what it handed out newest first (App.Lifecycle.cs), so the order it first hands each out in is the order
        // they let go in, last to first. The replica is taken through the container before any part made over it, so it is disposed after them all and before
        // the connection it was made over (ProtocolSeams, which composing takes first).
        ComposedClient Of(IServiceProvider sp)
        {
            if (replica) _ = sp.GetRequiredService<ReplicatedStateStore>();
            return client.Of(sp);
        }
        collection.AddSingleton<IPrivateStateStore>(sp => Of(sp).Store);
        collection.AddSingleton(sp => Of(sp).PrivateState);
        collection.AddSingleton(sp => Of(sp).ChatPreferences);
        collection.AddSingleton(sp => Of(sp).ContactNames);
        // Announces every change, so the reminder Windows holds for a snooze follows it (NotificationSnoozeService).
        collection.AddSingleton<IChatSnoozes>(sp => Of(sp).Snoozes);
        // One chat list from every network, and the user's own labels, in the protected store beside merges.
        collection.AddSingleton(sp => Of(sp).Merges);
        collection.AddSingleton(sp => Of(sp).Labels);
        collection.AddSingleton(sp => Of(sp).ReadHereMarks!);
        collection.AddSingleton(sp => Of(sp).SavedMessages);
        // Drafts, held once for the main composer, every conversation window's composer and the list (App.ListRows.cs).
        collection.AddSingleton(sp => Of(sp).DraftOwners);
        collection.AddSingleton(sp => Of(sp).ComposerDrafts);
        // After the connection as the one that says what became of a lost answer, so the outbox lets go before it does.
        collection.AddSingleton(sp =>
        {
            _ = sp.GetService<IOperationOutcomes>();
            return Of(sp).Outbox;
        });
        // Send later: the window's scheduled sends and the sends that may not have gone, made together by the composition, over a server's link and connection
        // when it has one (SendLater).
        collection.AddSingleton(sp => Of(sp).SendLater.Interrupted);
        collection.AddSingleton(sp => Of(sp).SendLater.Scheduled);
        collection.AddSingleton(sp => Of(sp).SearchCatalog);
        collection.AddSingleton(sp => Of(sp).Reader);
        // The list's state, which clears the shared Mark unread and snooze rows as a read clears them; the private-reading gate; search; and the feed,
        // which SyncViewModel runs with the window's open conversations.
        collection.AddSingleton(sp => Of(sp).Inbox);
        collection.AddSingleton(sp => Of(sp).ReadingGate);
        collection.AddSingleton(sp => Of(sp).Search);
        collection.AddSingleton(sp => Of(sp).Feed);
        if (!replica) return client;
        collection.AddSingleton(sp => client.Of(sp).Replica!);
        collection.AddSingleton(sp => Of(sp).PreferenceSource!);
        collection.AddSingleton(sp => Of(sp).ReplicaChatPreferences!);
        collection.AddSingleton(sp => Of(sp).ReplicaContactNames!);
        collection.AddSingleton(sp => Of(sp).ReplicaChatSnoozes!);
        // Another device's changes, which the window attaches its list to (MainWindow.SharedChanges).
        collection.AddSingleton(sp => Of(sp).Followers!);
        // The server's scheduled sends and its record of sends that may not have gone: the composition hands them to Send later itself (SendLater).
        collection.AddSingleton(sp => Of(sp).Scheduled!);
        // The server's repeats, which the window's conversation view reads and changes (App.RepeatRows).
        collection.AddSingleton(sp => Of(sp).Repeats!);
        // The server's list as this client follows it, which the window's list takes its rows from (InboxState); the sample's list has none.
        collection.AddSingleton<MessageLink.Presentation.Services.IListFollower>(sp => Of(sp).ListFollower!);
        return client;
    }

    /// <summary>The types of the backends' library a client of the server may hold (see <see cref="AddLocal"/>); anything else from there in its container is a provider.</summary>
    public static readonly IReadOnlySet<Type> ClientOnlyBackendTypes = new HashSet<Type> { typeof(LocalChatPreferenceStore), typeof(LocalContactNameStore), typeof(ProviderAvatarReader) };
}

/// <summary>How a conversation names its account for Send later (the window's: App.ScheduledScopeAsync), which the composition's scheduled sends ask
/// (<see cref="ClientHost.AccountOf"/>). Registered by the window; none where no conversation needs it.</summary>
internal sealed record ScheduledAccountOf(Func<string, Task<string?>> Of);

/// <summary>What the window hears of the port set's realtime feed before its list does (<see cref="ClientHost.WatchFeed"/>): notifications, connection
/// health, media news and the search catalog, registered by the window (App.xaml.cs).</summary>
internal sealed record WindowFeedWatch(Func<IRealtimeFeed, IRealtimeFeed> Over);
