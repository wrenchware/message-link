using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;

// The sample conversations' composition (HostingMode.Sample): the welcome's "Try sample conversations", the development
// previews and the shell navigation probe have no server, and nothing in their container may be a provider, a router or
// a helper. The window is WinUI and cannot be built here, so the sample's own registrations
// (SampleConversations.Ports.cs, plain C# and linked) are built over what the app registers for itself, every service
// in them is resolved, and each port is asked what it answers; the app's files are read for the lines that keep
// AddBackends out of every composition.
internal static class SampleCompositionChecks
{
    public static async Task RunAsync()
    {
        await ContainerAsync();
        await AnswersAsync();
        Sources();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SampleCompositionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MessageLink.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path.Replace('/', Path.DirectorySeparatorChar)));
    private static string Code(string path) => Regex.Replace(Source(path), "//[^\\r\\n]*", "");

    private static (ServiceCollection Collection, string Root) Compose()
    {
        var root = Path.Combine(Path.GetTempPath(), "messagelink-sample-composition-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var collection = new ServiceCollection();
        // What the app registers for itself and the sample's ports and client lean on: the protector, the choice about
        // private reading, the interface thread, and the media cache ProviderAvatarReader keeps pictures in.
        collection.AddSingleton<IStateProtector, ProtocolTransportChecks.ClientProtector>();
        collection.AddSingleton<MessageLink.Presentation.Services.PrivateReading>();
        collection.AddSingleton<MessageLink.Presentation.Services.IUiDispatcher, ProtocolLocalChecks.Dispatcher>();
        collection.AddSingleton(sp => new MessageLink.Storage.MediaDiskCache(Path.Combine(root, "media.db"), sp.GetRequiredService<IStateProtector>()));
        SampleConversations.Configure(collection);
        return (collection, root);
    }

    private static void Remove(string root)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- What is registered, and what it makes ----

    private static async Task ContainerAsync()
    {
        var (collection, root) = Compose();
        try
        {
            var backends = typeof(BackendServices).Assembly;
            // Not by what is asked for but by what is registered and what it makes: nothing comes from the backends'
            // library but the stores a client keeps too.
            foreach (var descriptor in collection)
            {
                Check(descriptor.ServiceType.Assembly != backends || ClientPortRegistrations.ClientOnlyBackendTypes.Contains(descriptor.ServiceType), "registered as a backends type: " + descriptor.ServiceType.Name);
                Check(descriptor.ImplementationType is null || descriptor.ImplementationType.Assembly != backends || ClientPortRegistrations.ClientOnlyBackendTypes.Contains(descriptor.ImplementationType),
                    "implemented by a backends type: " + descriptor.ImplementationType?.Name);
                Check(descriptor.ImplementationInstance is null || descriptor.ImplementationInstance.GetType().Assembly != backends, "an instance from the backends: " + descriptor.ServiceType.Name);
            }
            await using var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            var made = new List<(Type Service, Type Instance)>();
            foreach (var service in collection.Select(descriptor => descriptor.ServiceType).Distinct())
                made.Add((service, provider.GetRequiredService(service).GetType()));
            Check(made.Count >= 30, "the walk found too little: " + made.Count);
            foreach (var (service, instance) in made)
                Check(instance.Assembly != backends || ClientPortRegistrations.ClientOnlyBackendTypes.Contains(instance), $"{service.Name} resolves {instance.Name} from the backends");

            // Every port a client of a server has, the sample has too: both fill the one port set (ClientPorts, whose
            // members are required, so the compiler holds that) and register it by the same routine. Here: what
            // AddLocal adds besides that the window resolves, and the Fixture's reads over the decorators.
            var registered = collection.Select(descriptor => descriptor.ServiceType).ToHashSet();
            foreach (var type in new[] { typeof(ILocalChatPreferences), typeof(ILocalContactNames), typeof(ProviderAvatarReader), typeof(IChatReader), typeof(IReadStateWriter), typeof(ITypingService),
                typeof(IHermesAccount), typeof(MessageLink.Client.ClientPorts) })
                Check(registered.Contains(type), "the sample registers no " + type.Name);
            Check(!registered.Contains(typeof(ProtocolSeams)) && !registered.Contains(typeof(IOperationOutcomes)), "the sample registers a client's seams");
            // The Fixture's own reads, sends and reactions, as the shell navigation probe counts them.
            Check(ReferenceEquals(provider.GetRequiredService<IMessageSender>(), SampleConversations.Backend) && ReferenceEquals(provider.GetRequiredService<IMessageActions>(), SampleConversations.Backend)
                && ReferenceEquals(provider.GetRequiredService<IReadStateWriter>(), SampleConversations.Backend) && ReferenceEquals(provider.GetRequiredService<ITypingService>(), SampleConversations.Backend)
                && ReferenceEquals(provider.GetRequiredService<IAccessTokenStore>(), SampleConversations.Backend), "the Fixture is not what the window sends, reacts, reads and types through");
            Check(HelperConnection.LiveCount == 0, "composing the sample started a helper");
            Console.WriteLine($"PASS The sample's composition registers and resolves {made.Count} services, every port a client of a server has, none a provider, router or helper, and building it started nothing");
        }
        finally { Remove(root); }
    }

    // ---- What each stand-in answers ----

    private static async Task AnswersAsync()
    {
        var (collection, root) = Compose();
        try
        {
            await using var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            var fixture = SampleConversations.Backend;
            var (sends, reads, typing) = (fixture.Sends, fixture.Reads, fixture.Typing);
            var ports = provider.GetRequiredService<MessageLink.Client.ClientPorts>();

            // No account is signed in, and none can be.
            var messenger = provider.GetRequiredService<IMessengerAccount>();
            var instagram = provider.GetRequiredService<IInstagramAccount>();
            var google = provider.GetRequiredService<IGoogleMessagesAccount>();
            var voice = provider.GetRequiredService<IGoogleVoiceAccounts>();
            Check(messenger.State is { Connected: false, Saved: false } && instagram.State is { Connected: false, Saved: false, AccountId: null } && google.KnownConversations.Count == 0
                && voice.Accounts.Count == 0 && voice.KnownAccountKeys.Count == 0 && !await messenger.HasUsableSavedSessionAsync(), "a sample account says it is signed in");
            Check(await Refused(() => messenger.ConnectAsync(null)) == SampleConversations.NoSignIn && await Refused(() => instagram.ConnectAsync(new())) == SampleConversations.NoSignIn
                && await Refused(() => voice.AddAsync(new(), "profile")) == SampleConversations.NoSignIn
                && await Refused(() => google.SignInAsync(new Dictionary<string, string>(), new Progress<string>(), CancellationToken.None)) == SampleConversations.NoSignIn
                && await Refused(() => provider.GetRequiredService<IHermesAccount>().ConfigureAsync("http://hermes.sample:8642", [])) == SampleConversations.NoSignIn, "a sample sign-in is not refused");
            var identity = provider.GetRequiredService<IServerIdentity>();
            Check(!identity.GooglePaired && (await identity.ReadAsync()) is { GooglePaired: false, LocalKey: null, SavedScopes.Count: 0 }, "the sample's identity names an account");
            Check((await provider.GetRequiredService<IServerDiagnostics>().ReadAsync()) is { Helpers.Count: 0, Holdings.Count: 0 }, "the sample reports a helper");
            // Repeats are refused as a server that keeps none refuses them, and the window would not offer them: the
            // sample has no server limits.
            var repeats = ports.Repeats;
            // As NotSupportedException, which a server's not-supported answer becomes (ProtocolError.ToException) and
            // the repeats module sorts as unsupported.
            Check(await Failure(() => repeats.CreateAsync(new("op-1", "hermes:research", "words", 127, 9 * 60))) is NotSupportedException failure
                && await Failure(() => repeats.CancelAsync(new("op-2", "repeat-1"))) is NotSupportedException
                && MessageLink.Client.RepeatServerLink.Sorted(failure).Outcome == MessageLink.Client.RepeatOutcome.Unsupported,
                "a sample repeat is not refused as a server keeping none refuses it");
            // Hermes is the port set's own in every mode (the development preview's two profiles too), so the port set
            // and the window read one account.
            Check(ReferenceEquals(provider.GetRequiredService<IHermesAccount>(), ports.HermesAccount), "the window's Hermes is not the port set's");

            // Below the decorators: the Fixture's rows, nothing connected, nothing arriving, nothing found, nothing
            // told.
            Check((await ports.Reader.GetChatsAsync()).Items.Count == fixture.Rows.Length && !ports.Connections.AnyConnected && !ports.Connections.IsConnected("synthetic:0")
                && !ports.Connections.IsScopeConnected("google-direct:") && !ports.Connections.IsConfigured("messenger:") && !ports.HistoryWindows.CanReadWindow("synthetic:0")
                && !await ports.ReadState.CanMarkReadAsync("synthetic:0") && await ports.Peek.PeekAsync("synthetic:0", "synthetic:0:message:0") is null, "the sample's messaging port says something is there");
            using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(30)))
            {
                var arrived = 0;
                try { await ports.Events.RunAsync((_, _) => { arrived++; return Task.CompletedTask; }, stop.Token); Check(false, "the sample's feed ended by itself"); }
                catch (OperationCanceledException) { }
                Check(arrived == 0, "something arrived in the sample");
            }
            Check((await ports.ArchiveSearch.SearchAsync(new SearchRequest("sample", SearchKind.Messages))).Items.Count == 0
                && (await ports.KeptHistory.SearchAsync(new SearchRequest("sample", SearchKind.Messages), CancellationToken.None)).Count == 0 && ports.KeptHistory.Covers == "Messenger",
                "the sample's searches found something");
            await ports.Typing.SetTypingAsync("synthetic:0", true);
            Check(!ports.Typing.CanSend && !ports.Typing.CanReceive, "the gate's typing says it reaches a service");

            // Every change to a conversation, a message, a group or an attachment is refused, and nothing reached the
            // Fixture's counts.
            Check(await Refused(() => provider.GetRequiredService<IChatSettingsBackend>().SetAsync("synthetic:0", ChatSetting.Archived, true)) is not null
                && await Refused(() => provider.GetRequiredService<IChatDeletion>().DeleteChatAsync("synthetic:0")) is not null
                && await Refused(() => provider.GetRequiredService<IMessageMutations>().EditAsync("synthetic:0", "synthetic:0:message:1", "a", "b")) is not null
                && await Refused(() => provider.GetRequiredService<IGroupManagement>().RenameGroupAsync("synthetic:2", "Renamed")) is not null
                && await Refused(() => provider.GetRequiredService<IAttachmentBackend>().GetPermissionAsync("synthetic:0")) is not null
                && await Refused(() => ports.ReadState.MarkReadAsync("synthetic:0", "synthetic:0:message:0")) is not null
                && await Refused(() => ports.HistoryWindows.ReadWindowAsync("synthetic:0", DateTimeOffset.UtcNow, 5, 5)) is not null, "a sample change is not refused");
            Check(fixture.Sends == sends && fixture.Reads == reads && fixture.Typing == typing, "a refused change counted as the Fixture's send, read or typing");

            // A photo drafted in a composer is read back as any client's media port reads it; with no Store pictures
            // nothing else is.
            var media = provider.GetRequiredService<IMediaReader>();
            var draft = new MessageAttachment("Photo", "img", "image/png", null, false, false, false, "sample-draft",
                SourceUrl: MessageLink.Presentation.Services.DraftMediaStore.Put("sample-draft-" + Guid.NewGuid().ToString("N"), [1, 2, 3], "image/png"));
            Check((await media.ReadImageAsync(draft)).SequenceEqual(new byte[] { 1, 2, 3 }) && provider.GetRequiredService<IAttachmentBackend>().CanSave(draft), "a drafted photo is not read back");
            Check(await Refused(() => media.ReadImageAsync(draft with { SourceUrl = null })) is not null, "the sample read a picture it does not have");
            var prepared = provider.GetRequiredService<IMediaPreparer>();
            Check(await prepared.PrepareImageAsync(draft) is null && !await prepared.PrepareClipAsync(draft, 1024), "the sample warmed a picture");

            // Snoozes are held for the run.
            var snoozes = ports.Snoozes;
            var until = DateTimeOffset.UtcNow.AddHours(1);
            await snoozes.SetAsync("profile", "synthetic:1", until);
            Check(await snoozes.GetAsync("profile", "synthetic:1") == until && (await snoozes.ListAsync()).Single().ChatId == "synthetic:1", "a sample snooze was not kept");
            await snoozes.SetAsync("profile", "synthetic:1", null);
            Check(await snoozes.GetAsync("profile", "synthetic:1") is null && (await snoozes.ListAsync()).Count == 0, "a sample snooze was not cleared");
            Check(HelperConnection.LiveCount == 0, "the sample started a helper");
            Console.WriteLine("PASS The sample's stand-ins answer as a server with nothing signed in: no account and no sign-in, nothing connected, arriving or found, every change refused without reaching the Fixture's counts, drafted photos read back and snoozes held for the run");
        }
        finally { Remove(root); }
    }

    // What a call faulted with, or null when it went through.
    private static async Task<Exception?> Failure(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception failure) { return failure; }
    }

    // The words of a refusal, or null when it went through.
    private static async Task<string?> Refused(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception refusal) { return refusal.Message; }
    }

    // ---- The files the window cannot be built from ----

    private static void Sources()
    {
        var appFolder = Path.Combine(RepositoryRoot(), "src", "MessageLink.App");
        // With the client library the window is built from.
        string[] folders = [appFolder, Path.Combine(RepositoryRoot(), "src", "MessageLink.Client")];
        bool Generated(string path) => path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}");
        // No file of the app registers the providers: a client of a server registers proxies, and anything else is the
        // sample.
        foreach (var path in folders.SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)).Where(path => !Generated(path)))
            Check(!Regex.IsMatch(Regex.Replace(File.ReadAllText(path), "//[^\\r\\n]*", ""), "\\bAddBackends\\b"), Path.GetFileName(path) + " registers the backends");
        var app = Code("src/MessageLink.App/App.xaml.cs");
        var configure = app.IndexOf("if (!LocalRequested) client = SampleConversations.Configure(collection);", StringComparison.Ordinal);
        Check(configure > app.IndexOf("AddProtocolLocal(collection);", StringComparison.Ordinal) && configure < app.IndexOf("collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true", StringComparison.Ordinal),
            "every run that is not a server's client is not given the sample's composition before the container is built");
        Check(Code("src/MessageLink.App/Probes/ShellNavigationProbe.cs").Contains("SampleConversations.Configure(services);", StringComparison.Ordinal), "the shell navigation probe has a composition of its own");
        Check(Code("src/MessageLink.App/App.Protocol.cs").Contains("ClientPortRegistrations.AddLocal(collection, ProtocolSeams.CreateLocal);", StringComparison.Ordinal), "a client of the server is not given the client's ports");
        // What the decorators wrap is the port set's (ClientPorts), which only a server's proxies or the sample's
        // stand-ins fill: the compiler holds that. What the window resolves from the backends' library by type:
        // nothing but the stores a client keeps too. The backup's reach into Messenger's history is the one exception
        // while App.Backup.cs remains (it is being removed with Settings' backup; a server keeps its own backups).
        var backendClasses = typeof(BackendServices).Assembly.GetTypes().Where(type => type.IsClass && !type.IsAbstract && type.Namespace?.StartsWith("MessageLink.App.Services", StringComparison.Ordinal) == true
            && !ClientPortRegistrations.ClientOnlyBackendTypes.Contains(type)).Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in folders.SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)).Where(path => !Generated(path) && !Path.GetFileName(path).Contains("Probe", StringComparison.Ordinal)))
            foreach (Match resolved in Regex.Matches(Regex.Replace(File.ReadAllText(path), "//[^\\r\\n]*", ""), "Get(?:Required)?(?:Keyed)?Service<([A-Za-z0-9_.]+)>"))
                if (backendClasses.Contains(resolved.Groups[1].Value.Split('.')[^1])) found.Add(Path.GetFileName(path) + ":" + resolved.Groups[1].Value.Split('.')[^1]);
        string[] expected = File.Exists(Path.Combine(appFolder, "App.Backup.cs")) ? ["App.Backup.cs:MessengerBackend"] : [];
        Check(found.SequenceEqual(expected), "the window resolves a backend by type: " + string.Join(", ", found.Except(expected)));
        // And the sample's own files name no provider, router or helper.
        var sample = Code("src/MessageLink.App/SampleConversations.cs") + Code("src/MessageLink.App/SampleConversations.Ports.cs");
        foreach (var word in new[] { "MessengerBackend", "InstagramBackend", "GoogleMessagesBackend", "GoogleVoiceBackend", "HermesBackend", "ConversationOwners", "MessagingRouter", "DirectoryRouter",
            "TypingRouter", "MediaRouter", "HelperConnection", "BackendServices" })
            Check(!Regex.IsMatch(sample, "\\b" + word + "\\b"), "the sample names " + word);
        Console.WriteLine("PASS No composition of the app registers the backends: a client of a server's port set is the proxies and every other run's the sample's stand-ins, which the decorators wrap");
    }
}
