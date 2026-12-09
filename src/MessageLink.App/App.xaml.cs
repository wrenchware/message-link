using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace MessageLink.App;

public partial class App : Application
{
    private ServiceProvider? services;
    // The client composition the container's client parts come from (ClientPortRegistrations.AddClient): disposed before the container (RunShutdownAsync).
    private WindowClient? client;
#if DEBUG
    internal void SetSyntheticServices(ServiceProvider provider) => services = provider;
#endif
    private MainWindow? window;
    private WindowsNotifications? notifications;
    private UiDispatcher? dispatcher;
    private int pendingActions;
    // Read from the thread a redirected launch arrives on as well as this one.
    private volatile bool shuttingDown;
    // Stops the snoozed-conversation reminder loop when the app exits.
    private readonly CancellationTokenSource snoozeLifetime = new();
    private bool receivedActivation;
    // What the windows and their views draw from (WindowPorts), over this run's container whichever it is now: the probes swap theirs in (SetSyntheticServices),
    // and shutdown takes it away.
    internal static WindowPorts Ports { get; private set; } = null!;
    // This run's application, typed: what the application itself does (its lifecycle, its own server, the Store's updates).
    internal static new App Current => (App)Application.Current;
    private ConversationWindows? OpenConversations => services?.GetService<ConversationWindows>();
    // The theme this run started with (AppPreferences.AppTheme): a different choice waits for a restart.
    internal static string ThemeAtStart { get; private set; } = "system";
    public App()
    {
        Ports = new(() => services, () => window);
        Services.AppPreferences.Apply();
        // The preview starts on an empty data folder and cannot restart itself, so its theme is chosen at launch
        // (tools\Run-DevBuild.ps1 -Preview -Theme light).
        if (SampleConversations.DevelopmentPreview && Environment.GetEnvironmentVariable("MESSAGELINK_PREVIEW_THEME") is "light" or "dark")
            Services.AppPreferences.AppTheme = Environment.GetEnvironmentVariable("MESSAGELINK_PREVIEW_THEME")!;
        ThemeAtStart = Services.AppPreferences.AppTheme;
        if (ThemeAtStart != "system") RequestedTheme = ThemeAtStart == "light" ? ApplicationTheme.Light : ApplicationTheme.Dark;
        InitializeComponent();
#if DEBUG
        // A LayoutCycleException is raised inside XAML, so app.log's crash line has no frames. With tracing on,
        // XAML writes the elements that kept asking for layout to the debug output, which a debugger or DebugView shows.
        DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.High;
#endif
        // The run ends in Shutdown's Exit(), never when the main window closes. By default WinUI quits the message loop
        // as the last XAML window closes, and every continuation of Shutdown, which starts from that window's Closed,
        // would be dropped: no helper waited for, the run marker left behind, and "shutdown done" never logged. The
        // tray icon is a plain Win32 window and does not count; a notification-only process has no window at all.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        WatchForCrashes();
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
#if DEBUG
        if (RunCrashProbe()) return;
#endif
        // Before any window: the dark surfaces are the chosen background from the first frame. Application.Resources is
        // not reachable yet in the constructor.
        ThemeSurfaces.Start();
        // What Program.Main settled about hosting (the lease, or a server that holds it), now that the log can say so.
        LogProtocolChoice();
        var collection = new ServiceCollection();
        collection.AddSingleton<IStateProtector, MessageLink.WindowsPlatform.WindowsStateProtector>();
        // Add to contacts through the phone (protocol 29): the server this PC uses hands requests to a phone with Save contacts from your PC on. Nothing without a server.
        collection.AddSingleton(sp => new MessageLink.App.Services.PhoneContacts(() => services?.GetService<MessageLink.App.Services.ProtocolSeams>() is { } seams ? (seams.Client, seams.State) : null, AppLog.Write));
        // No provider, router or helper is ever registered here: a client of the server registers their ports as proxies (App.Protocol.cs), and any
        // other run is the sample, whose ports are invented (SampleConversations.Configure, below). Either registers the client composition over its
        // ports (ClientPortRegistrations.AddClient): the private state, the stores over it, the outbox and the conversation list's reader.
        client = AddProtocolLocal(collection);
        collection.AddSingleton<ServerDiagnosticsReader>();
        // Saved messages' original photos, in a store of their own that the media cache's eviction and Clear pictures never
        // reach. The media reader is asked for lazily: it prefers these copies itself, so neither is made for the other.
        collection.AddSingleton<ISavedPhotoStore>(sp => new MessageLink.Storage.SavedPhotoStore(
            MessageLink.App.Services.AppPaths.Combine("saved-photos.db"), sp.GetRequiredService<IStateProtector>()));
        collection.AddSingleton(sp => new SavedPhotos(sp.GetRequiredService<ISavedPhotoStore>(),
            () => sp.GetService<IMediaReader>(), MessageLink.App.Services.AppLog.Write));
        collection.AddSingleton<LocalAvatarStore>();
        collection.AddSingleton<IGifCatalog>(_ => new GiphyCatalog(new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) }));
        collection.AddSingleton(sp => new MessageLink.Storage.MediaDiskCache(
            MessageLink.App.Services.AppPaths.Combine("media.db"), sp.GetRequiredService<IStateProtector>()));
        // A search result further back than a conversation holds is shown in a window of history around it.
        collection.AddSingleton<IHistoryWindowReader>(sp => new MergedHistoryWindows(PortSet(sp).HistoryWindows,
            sp.GetRequiredService<MergedConversations>(), MessageLink.App.Services.AppLog.Write));
        // Every network reports its changes into the same stream, so one sync loop updates the shared list. Media news
        // hears each event before connection health raises Connected, so a picture asked again on a connection is judged
        // by the new session.
        collection.AddSingleton<IRealtimeFeed>(sp => new ConnectionHealthFeed(Ports.MediaNews.Watching(new SearchObservingRealtimeFeed(new NotificationRealtimeFeed(
            PortSet(sp).Events, sp.GetRequiredService<NotificationObserver>()) { Log = MessageLink.App.Services.AppLog.Write },
            sp.GetRequiredService<LocalSearchCatalog>())), Ports.ConnectionHealth));
        collection.AddSingleton<MessageLink.Presentation.Services.ComposerActivity>();
        // Private reading: every read marker and typing start the app sends passes PrivateReadingGate, which keeps them from
        // a service the user chose to read privately. The routers behind it refuse one that arrives any other way.
        collection.AddSingleton(_ =>
        {
            // A client of a server shares the choice with its other devices (SharedPrivateReading), which decides it from the server's
            // rows once it knows them. Until then every service is private: the choice saved on this PC is not what the other devices hold, and a read
            // receipt cannot be taken back. The sample, which tells no service anything, keeps the saved choice.
            var reading = new PrivateReading(LocalRequested ? PrivateReading.All : MessageLink.App.Services.AppPreferences.PrivateReading,
                MessageLink.App.Services.AppLog.Write, services => MessageLink.App.Services.AppPreferences.PrivateReading = [.. services]);
            if (!LocalRequested) reading.LogState("launch");
            // A backup restore can fill the choice in; what is running follows the saved choice.
            MessageLink.App.Services.AppPreferences.Changed += () =>
            {
                // Held elsewhere: the saved choice is what runs only while the server keeps no shared one (SharedPrivateReading.LocalChanged).
                if (reading.Followed) return;
                var saved = MessageLink.App.Services.AppPreferences.PrivateReading;
                foreach (var service in PrivateReading.All) reading.Set(service, saved.Contains(service));
            };
            return reading;
        });
        collection.AddSingleton(sp => new PrivateReadingGate(PortSet(sp).ReadState, PortSet(sp).Typing, sp.GetRequiredService<PrivateReading>()));
        collection.AddSingleton<ITypingService>(sp => sp.GetRequiredService<PrivateReadingGate>());
        // Everything Messenger's helper keeps in its own store, searched on the server through the port set's proxy.
        collection.AddSingleton<IKeptHistorySearch>(sp => PortSet(sp).KeptHistory);
        collection.AddSingleton<ISearchBackend>(sp => new MergedSearchBackend(new UniversalSearchBackend(
            PortSet(sp).ArchiveSearch, sp.GetRequiredService<LocalSearchCatalog>(),
            sp.GetRequiredService<IAccessTokenStore>(), sp.GetRequiredService<MergedConversations>(),
            sp.GetRequiredService<IKeptHistorySearch>()),
            sp.GetRequiredService<IChatReader>(), sp.GetRequiredService<MergedConversations>()));
        collection.AddSingleton<IReadStateWriter>(sp => sp.GetRequiredService<PrivateReadingGate>());
        // One dialog at a time across every window (DialogGate): the actions hold it as the main window and the conversations do.
        collection.AddSingleton<DialogGate>();
        collection.AddSingleton<MessageActionsViewModel>();
        collection.AddSingleton<AttachmentTransfers>();
        collection.AddSingleton<ProtectedNotificationStore>();
        collection.AddSingleton<INotificationStore>(sp => sp.GetRequiredService<ProtectedNotificationStore>());
        collection.AddSingleton<WindowsNotifications>();
        collection.AddSingleton<INotificationPresenter>(sp => sp.GetRequiredService<WindowsNotifications>());
        var notificationPreferences = new NotificationPreferences { RequireUnreadSnapshot = false, AwayReason = UserPresence.AwayReason, WindowsBannerState = UserPresence.WindowsState };
        // What the server is told of this PC's banners (client.state's active): off, or paused, and a phone keeps its sound.
        UserPresence.Banners = () => notificationPreferences.Enabled && !(notificationPreferences.PausedUntil() is { } until && until > DateTimeOffset.UtcNow);
        collection.AddSingleton(notificationPreferences);
        collection.AddSingleton<NotificationSettings>();
        collection.AddSingleton<INotificationAccountScope>(sp => new NotificationAccountScope(sp.GetRequiredService<IChatReader>(), Ports.SavedMessageScopeAsync,
            sp.GetRequiredService<LocalSearchCatalog>().Chat));
        // A notification's Mark read is asked for by name, so it tells the service even with private reading on; its
        // button is offered by what the service itself says it can do.
        collection.AddSingleton(sp => ActivatorUtilities.CreateInstance<NotificationObserver>(sp, sp.GetRequiredService<PrivateReadingGate>().Explicit));
        collection.AddSingleton(sp => ActivatorUtilities.CreateInstance<NotificationActionRouter>(sp, sp.GetRequiredService<PrivateReadingGate>().Explicit));
        // What it hands Windows is built from this PC's own copy of each conversation, never a service read (see the class).
        collection.AddSingleton(sp => new NotificationSnoozeService(sp.GetRequiredService<IChatSnoozes>(), sp.GetRequiredService<IChatReader>(),
            sp.GetRequiredService<NotificationObserver>(), sp.GetRequiredService<IAccessTokenStore>(), sp.GetRequiredService<MergedConversations>(),
            sp.GetService<ReminderSchedule>(), localChat: LocalChat(sp.GetRequiredService<LocalSearchCatalog>(), sp.GetRequiredService<MergedConversations>())));
        collection.AddSingleton<NotificationRepeatService>();
        collection.AddSingleton<IUiDispatcher, UiDispatcher>();
        // A still made from a video a server on the network sent (ClientVideoStills).
        collection.AddSingleton<IVideoFrameExtractor, MessageLink.WindowsPlatform.WindowsVideoFrameExtractor>();
        // Made here, on the interface thread, whose queue WebView2 needs.
        collection.AddSingleton<IGoogleBrowser>(new WebViewGoogleBrowser(new DispatcherStaQueue()));
        collection.AddSingleton<ComposerViewModel>();
        collection.AddSingleton<SyncViewModel>();
        collection.AddSingleton<ConnectionViewModel>();
        collection.AddSingleton<InboxState>();
        collection.AddSingleton<ChatListViewModel>();
        // What a window drew last when it has no thread copies to draw from (the sample conversations); a server's client draws
        // from its thread copies (ClientPortRegistrations.AddLocal).
        collection.AddSingleton(sp => new ConversationCache(sp.GetService<MergedConversations>()));
        collection.AddSingleton<ConversationViewModel>();
        collection.AddSingleton<ConversationWindows>();
        collection.AddSingleton<MainWindow>();
        // Launch stalls about 280 ms before the first avatar loads while the responsiveness counters for the list,
        // history, avatars and sync all read zero, so each launch phase logs how long it took.
        // Everything before this point: Windows starting the process, the runtime and WinUI loading, and the App
        // constructor. The log only begins here, so this is the part no step below can name.
        MessageLink.App.Services.AppLog.Write($"launch step=process ms={(long)MessageLink.Presentation.Services.ProgressIndicator.SinceLaunch.TotalMilliseconds}");
        MessageLink.App.Services.Helpers.HelperConnection.Trace = MessageLink.App.Services.AppLog.Write;
        // Which data folder this run uses and how Program.Main chose it (AppPaths.Settle): already, new or isolated.
        if (MessageLink.App.Services.AppPaths.Settled is { } dataFolder) MessageLink.App.Services.AppLog.Write(dataFolder.LogLine);
        _ = LogLaunchEvidenceAsync();
        var phase = System.Diagnostics.Stopwatch.StartNew();
        void Took(string what) { MessageLink.App.Services.AppLog.Write($"launch step={what} ms={phase.ElapsedMilliseconds}"); phase.Restart(); }
        // Extension points; see their declarations below. The native probes build synthetic providers without these
        // registrations, so a Start implementer resolves with GetService and skips what is null.
        AddActivityServices(collection);
        AddListRowServices(collection);
        AddConsoleServices(collection);
        AddNotificationOptionServices(collection);
        AddSchedulingServices(collection);
#if DEBUG
        if (ShellNavigationProbe.Enabled) client = ShellNavigationProbe.Configure(collection);
        else
#endif
        // Every run that is not a server's client (HostingMode.Sample: the welcome's sample conversations and the development previews) is the
        // invented inbox, and its ports are all there is: without them the container below refuses to build.
        if (!LocalRequested) client = SampleConversations.Configure(collection);
        services = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Took("services");
#if DEBUG
        // The composition fixture's inventory of this container (App.CompositionInventory.cs): written, and the run ends, before anything below starts.
        if (WriteCompositionInventory(collection, services)) return;
#endif
        dispatcher = (UiDispatcher)services.GetRequiredService<IUiDispatcher>();
        // With `local`, the server is attached to or started from here, in the background; nothing below waits for it.
        StartLocalProtocol(services);
        // Recall the saved inbox and its metadata off the interface thread while the window builds.
        if (LocalRequested && !SampleMode.Active) _ = services.GetRequiredService<InboxState>().WarmSavedAsync();
        // The message text patterns, built off the interface thread while the window is made (MessageText.Warm).
        _ = Task.Run(MessageLink.Presentation.Services.MessageText.Warm);
#if DEBUG
        if (ShellNavigationProbe.Enabled)
        {
            window = services.GetRequiredService<MainWindow>();
            window.Activate();
            if (ColourPickerWindow.Requested) ColourPickerWindow.Open(window);
            return;
        }
#endif
        // The sample is a window over the invented inbox and nothing else: none of the services below starts, no notification is
        // registered and no launch is redirected here (its instance key is its folder's). Closing it ends the run, which removes the
        // folder (Program.Main); Leave sample starts Message Link again first (MainWindow.Sample).
        if (SampleMode.Active)
        {
            MessageLink.App.Services.AppLog.Write("sample mode started");
            window = services.GetRequiredService<MainWindow>();
            window.Closed += (_, _) => Shutdown("close");
            window.Activate();
            return;
        }
        if (SampleMode.Swept > 0) MessageLink.App.Services.AppLog.Write($"sample leftovers removed={SampleMode.Swept}");
        StartActivityServices(services);
        StartListRowServices(services);
        StartConsoleServices(services);
        StartNotificationOptionServices(services);
        services.GetRequiredService<Outbox>().Resolved += (_, message) => Ports.ConnectionHealth.Confirmed(message);
        services.GetRequiredService<Outbox>().BatchResolved += (_, batch) =>
        {
            Ports.ConnectionHealth.Confirmed(batch.Messages[^1]);
            // When a photo set settled on screen, and from which network: one line per set, counts and times only.
            MessageLink.App.Services.AppLog.Write($"photo set confirmed provider={MessageLink.Presentation.Services.ProviderMedia.DiagnosticFor(batch.Messages[^1].Attachments.FirstOrDefault()?.Id)} " +
                $"count={batch.Messages.Count} ms={(long)(DateTimeOffset.UtcNow - batch.Outgoing.CreatedAt).TotalMilliseconds}");
        };
        _ = services.GetRequiredService<NotificationSettings>(); // Load notification preference even for silent launches.
        notifications = services.GetRequiredService<WindowsNotifications>();
        notifications.Invoked += NotificationInvoked;
        try { AppInstance.GetCurrent().Activated += Redirected; }
        catch (Exception failure) { MessageLink.App.Services.AppLog.Write($"launch redirects unavailable hresult=0x{failure.HResult:X8}"); }
        if (Program.ActivationFailure is { } unread) MessageLink.App.Services.AppLog.Write($"launch activation unreadable {unread}");
        foreach (var line in Program.ServerRestoreLines) MessageLink.App.Services.AppLog.Write("launch " + line);
        if (Program.ShareSheetLine is { } shareSheet) MessageLink.App.Services.AppLog.Write(shareSheet);
        switch (FirstLaunch)
        {
            case LaunchPlan.Notification when Program.Activation?.Data is AppNotificationActivatedEventArgs notification:
                RegisterNotifications(); NotificationInvoked(this, notification);
                break;
            case LaunchPlan.Notification or LaunchPlan.NotificationServer:
                // The COM payload arrives through NotificationInvoked, and nothing subscribes to that until notifications
                // are registered: without this, the activation this process was started for has no receiver and the
                // process gives up after thirty seconds having done nothing. Still no window.
                RegisterNotifications();
                MessageLink.App.Services.AppLog.Write($"launch kind=notification_com registered={notifications.IsReady}");
                _ = ExitUnusedActivationAsync();
                break;
            case LaunchPlan.Quit or LaunchPlan.QuitFromMenu:
                // Program.Main ends these before the app starts: with nothing running there is nothing to quit.
                MessageLink.App.Services.AppLog.Write("launch kind=quit nothing_running");
                _ = ExitUnusedActivationAsync();
                break;
            case LaunchPlan.Background or LaunchPlan.ManageServer:
            {
                // Started at sign-in: connect, sync and notify, but show nothing until the user asks for the window. It is
                // never shown, activated or brought forward here; the reveal completes Shown without showing it, so
                // notifications still register.
                var main = EnsureWindow(openFirstOnLaunch: false, origin: "background");
                main.StartInBackground();
                // Started again after a Store update whose window was open: shown as it was, without activating it, so
                // nothing is read; or, after the person's own Restart to update, brought forward as the tray brings it.
                // The reveal shows it once it has drawn.
                switch (FirstLaunch)
                {
                    case LaunchPlan.Background { Reveal: BackgroundReveal.Restored }: main.ShowWithoutActivating("restored"); break;
                    case LaunchPlan.Background { Reveal: BackgroundReveal.RestoredFront }: _ = main.OpenFromShellAsync(new("restored")); break;
                    // Manage server in this PC's server's own icon: the page's window alone, the inbox staying in the tray.
                    case LaunchPlan.ManageServer: _ = OpenServerPageAsync(); break;
                }
                Took("window");
                break;
            }
            case LaunchPlan.Share { Request: var share }:
            {
                // A share (the Share sheet, Send to, files dropped on the program) opens no first conversation: the user is about to pick one for it (MainWindow.Share).
                var main = ShowWindow(openFirstOnLaunch: false, origin: "launch");
                Took("window");
                main.RunShare(share, "launch");
                Took("command");
                break;
            }
            case LaunchPlan.Open { Command: var command }:
            {
                var main = ShowWindow(openFirstOnLaunch: command is null, origin: "launch");
                Took("window");
                main.RunLaunchCommand(command);
                Took("command");
                break;
            }
        }
    }

    // This process's own start, as Program.Main read it.
    private static LaunchPlan FirstLaunch => Program.Launch;

    // Send to → Message Link, for the installed package only: never a development copy, the welcome's sample or a probe.
    private static void EnsureSendTo()
    {
        if (!AppPaths.IsPackaged || WindowsStoreUpdates.AliasPath() is not { } alias) return;
        var outcome = SendToShortcut.Ensure(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), SendToShortcut.For(alias, AppContext.BaseDirectory),
            developmentCopy: AppPaths.IsIsolated || Program.NoServer);
        if (outcome is not (SendToShortcut.Outcome.Current or SendToShortcut.Outcome.Skipped))
            MessageLink.App.Services.AppLog.Write($"send_to shortcut {outcome.ToString().ToLowerInvariant()}");
    }

    // Extension points. Each is implemented at most once, in the file named beside it; one with no file has no implementation.
    // Add* run just before the container is built; Start* right after the dispatcher is resolved.
    // Implementers must tolerate synthetic probe providers: resolve with GetService and skip when it is null.
    partial void AddActivityServices(ServiceCollection collection);            // App.Activity.cs
    partial void StartActivityServices(ServiceProvider provider);
    partial void StartDeferredActivityServices(ServiceProvider provider);
    partial void AddListRowServices(ServiceCollection collection);
    partial void StartListRowServices(ServiceProvider provider);
    partial void AddConsoleServices(ServiceCollection collection);
    partial void StartConsoleServices(ServiceProvider provider);
    partial void AddNotificationOptionServices(ServiceCollection collection);  // App.NotificationOptions.cs
    partial void StartNotificationOptionServices(ServiceProvider provider);
    partial void AddSchedulingServices(ServiceCollection collection);          // App.Scheduling.cs
    partial void StartMemoryLog(ServiceProvider provider);                     // App.Memory.cs
    // Called first for every notification activation with a parsed action; set handled to stop the normal routing.
    // Implementers must tolerate synthetic probe providers: resolve with GetService and skip when it is null.
    partial void HandleNotificationActionFirst(string action, string id, ref bool handled);  // App.NotificationOptions.cs
    // After the window is on screen, not before it. Registering with Windows for notifications costs 70–83 ms,
    // measured, and the launch has to return before the window can draw its first frame. Nothing on screen depends on
    // it; a notification wanted sooner registers on the spot (WindowsNotifications). A launch that came from a
    // notification still registers before it is handled, because that one cannot proceed without it.
    // Started with the window, whatever created it, so a session begun by clicking a notification, or by a launch
    // redirected into a notification-only process, still runs its reminders, repeats and backups.
    private async Task RegisterAfterShownAsync(MainWindow main, string origin)
    {
        // Bounded: a window started hidden in the notification area is not shown until it is opened.
        await Task.WhenAny(main.Shown, Task.Delay(TimeSpan.FromSeconds(3)));
        // Long-horizon background loops whose first work waits seconds or minutes: started once the window is on screen.
        if (!shuttingDown && services is not null)
        {
            StartDeferredActivityServices(services);
            StartMemoryLog(services);
        }
        // After the launch's avatars have decoded and faded in (AvatarGate), which also use this thread.
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        if (shuttingDown) return;
        _ = Task.Run(EnsureSendTo);
        // Drafts saved by an older version can hold an empty row for every conversation ever opened. Clear those once,
        // after launch settles: nothing on screen waits for it and the count is only used by Settings.
        _ = main.Composer.TidySavedDraftsAsync();
        var phase = System.Diagnostics.Stopwatch.StartNew();
        RegisterNotifications();
        MessageLink.App.Services.AppLog.Write($"launch step=notifications ms={phase.ElapsedMilliseconds} after_window=True origin={origin}");
        // Reminders for snoozed conversations, including any whose moment passed while the app was closed. Not
        // started for a notification-only activation: that process handles one action and exits.
        _ = services!.GetRequiredService<NotificationSnoozeService>().RunAsync(snoozeLifetime.Token);
        _ = services!.GetRequiredService<NotificationRepeatService>().RunAsync(snoozeLifetime.Token);
        // Send later and message reminders (App.Scheduling).
        StartScheduling();
        StartNotificationPhotoSweeps();
        _ = services!.GetRequiredService<ProtectedNotificationStore>().SweepAsync(MessageLink.App.Services.AppLog.Write, snoozeLifetime.Token);
        // A voice message's temporary file left by a run that ended mid-recording. Nothing is recording this early.
        _ = Task.Run(() =>
        {
            var removed = MessageLink.Presentation.Services.VoiceNoteRules.Sweep(ConversationView.RecordingsFolder);
            if (removed > 0) MessageLink.App.Services.AppLog.Write($"voice note leftovers removed={removed}");
        });
        // The incoming unarchive's watermarks this PC kept while it returned conversations itself: the server does it for every
        // conversation now, and nothing here reads them. Empty after the first launch that finds them.
        _ = Task.Run(async () =>
        {
            try
            {
                var removed = await services!.GetRequiredService<PrivateState>().ForgetCategoryAsync("incoming-unarchive");
                if (removed > 0) MessageLink.App.Services.AppLog.Write($"incoming unarchive watermarks removed={removed}");
            }
            catch (Exception failure) { MessageLink.App.Services.AppLog.Write($"incoming unarchive watermarks error={failure.GetType().Name}"); }
        });
        // Browser profiles an earlier version kept in the temporary folder, which a Store uninstall would never remove.
        _ = Task.Run(MessageLink.App.Services.TempLeftovers.Sweep);
        // The GIF key out of Credential Manager into the data folder, whether or not it is used this run (GiphyKeyStore).
        _ = Task.Run(MessageLink.App.Services.GiphyKeyStore.MoveFromVault);
        // Microsoft Store updates for the Store's package (App.StoreUpdates.cs). Its first check waits minutes past this point.
        StartStoreUpdates();
    }
    // Once, whichever path reaches it first.
    private bool registeredNotifications;
    private void RegisterNotifications()
    {
        if (registeredNotifications) return;
        registeredNotifications = true;
        notifications!.Register();
        // Only when something is wrong. "Windows notifications are ready" is what the switch being on already means,
        // and a card that narrates its own success reads as a card with a problem.
        if (!notifications.IsReady) services!.GetRequiredService<NotificationSettings>().Status = notifications.Status;
    }

    // A second launch (jump list task or chat, Start, a shortcut) was redirected here by Program.Main.
    private void Redirected(object? sender, AppActivationArguments args)
    {
        var arguments = args.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch ? launch.Arguments : null;
        var notification = args.Kind == ExtendedActivationKind.AppNotification ? args.Data as AppNotificationActivatedEventArgs : null;
        // Read here, before this handler returns, while the process Windows started for it still holds it (ShareSheet).
        ShareRequest? shareSheet = null;
        if (args.Kind == ExtendedActivationKind.ShareTarget && args.Data is Windows.ApplicationModel.Activation.IShareTargetActivatedEventArgs sheet)
        {
            (shareSheet, var line) = ShareSheet.Read(sheet.ShareOperation, AppPaths.DataRoot);
            MessageLink.App.Services.AppLog.Write(line);
        }
        switch (LaunchPlan.ForCommandLine(arguments, Program.ProgramFileName, startupTask: args.Kind == ExtendedActivationKind.StartupTask, notification: notification is not null,
            shareSheet: shareSheet))
        {
            // A tool asking this Message Link to quit before a build or an install (tools\Stop-MessageLink.ps1). Never relaunched once
            // this one has closed, as a launch arriving then is. Nothing is shown.
            case LaunchPlan.Quit:
                _ = dispatcher?.InvokeAsync(async () =>
                {
                    if (window is null || shuttingDown) { MessageLink.App.Services.AppLog.Write($"quit command ignored window={window is not null} shutting_down={shuttingDown}"); return; }
                    await window.QuitForCommandAsync();
                });
                return;
            case LaunchPlan.QuitFromMenu:
                _ = dispatcher?.InvokeAsync(() => { if (window is not null && !shuttingDown) window.QuitFromMenu(); return Task.CompletedTask; });
                return;
            // The server's Manage server reaching a copy that runs: its page window, and nothing else brought forward.
            case LaunchPlan.ManageServer:
                if (RelaunchWhenClosed(arguments)) return;
                _ = dispatcher?.InvokeAsync(async () =>
                {
                    if (shuttingDown) return;
                    if (window is null) EnsureWindow(openFirstOnLaunch: false, origin: "background").StartInBackground();
                    await OpenServerPageAsync();
                });
                return;
            // Signing in again while Message Link already runs (or a second Run-key start) asks for nothing to be shown. An
            // update's restart reaching a copy already running asks for nothing more either.
            case LaunchPlan.Background:
                // A primary with no window is the notification-only process, which ends once its action is done and would
                // take the sign-in start with it: it becomes the background run instead.
                _ = dispatcher?.InvokeAsync(() =>
                {
                    if (window is not null || shuttingDown) { MessageLink.App.Services.AppLog.Write("launch redirect background ignored"); return Task.CompletedTask; }
                    EnsureWindow(openFirstOnLaunch: false, origin: "background").StartInBackground();
                    MessageLink.App.Services.AppLog.Write("launch redirect background adopted");
                    return Task.CompletedTask;
                });
                return;
            case LaunchPlan.Notification:
                NotificationInvoked(this, notification!);
                return;
            // Windows' notification server start, passed on: its payload comes through NotificationInvoked once notifications
            // are registered. Nothing is shown, as for a first launch of the same kind.
            case LaunchPlan.NotificationServer:
                _ = dispatcher?.InvokeAsync(() =>
                {
                    if (!shuttingDown) RegisterNotifications();
                    MessageLink.App.Services.AppLog.Write("launch redirect notification_com");
                    return Task.CompletedTask;
                });
                return;
            case LaunchPlan.Share { Request: var share }:
                Bring(new("redirect", Share: share), openFirst: false);
                return;
            case LaunchPlan.Open { Command: var command }:
                Bring(new("redirect", command), openFirst: command is null);
                return;
        }

        void Bring(ShellRequest request, bool openFirst)
        {
            if (RelaunchWhenClosed(arguments)) return;
            _ = dispatcher?.InvokeAsync(() =>
            {
                if (RelaunchWhenClosed(arguments)) return Task.CompletedTask;
                _ = EnsureWindow(openFirstOnLaunch: openFirst, origin: "redirect").OpenFromShellAsync(request);
                return Task.CompletedTask;
            });
        }
    }
    // A launch that arrives while this instance is closing cannot be shown here, and dropping it would make a click
    // on Start or the taskbar do nothing at all. Program starts it again once this instance has closed.
    private bool RelaunchWhenClosed(string? arguments)
    {
        if (!shuttingDown) return false;
        Program.RelaunchArguments = arguments ?? "";
        MessageLink.App.Services.AppLog.Write("launch redirect during_shutdown");
        return true;
    }
    // Creates the main window once, without showing it.
    private MainWindow EnsureWindow(bool openFirstOnLaunch = false, string origin = "notification")
    {
        if (window is null)
        {
            window = services!.GetRequiredService<MainWindow>();
            window.Closed += (_, _) => Shutdown("close");
            if (openFirstOnLaunch) window.EnableStartupConversation();
            _ = RegisterAfterShownAsync(window, origin);
        }
        return window;
    }
    private MainWindow ShowWindow(bool openFirstOnLaunch = false, string origin = "notification")
    {
        var main = EnsureWindow(openFirstOnLaunch, origin);
        // Also shows a window hidden in the notification area.
        main.BringToFront();
        return main;
    }
    private void NotificationInvoked(object? sender, AppNotificationActivatedEventArgs args)
    {
        var invokedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var argument = args.Argument;
        var text = args.UserInput.TryGetValue("reply", out var value) ? value : null;
        _ = dispatcher!.InvokeHighAsync(async () =>
        {
            static long ElapsedMs(long since) => (long)System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalMilliseconds;
            // Its action may be a reply, which cannot be replayed into another process the way a launch can.
            if (shuttingDown) { MessageLink.App.Services.AppLog.Write("notification during_shutdown dropped"); return; }
            var queueMs = ElapsedMs(invokedAt);
            receivedActivation = true; pendingActions++;
            window?.CancelStartupConversation();
            var settings = services!.GetRequiredService<NotificationSettings>();
            settings.IsHandlingAction = true;
            var createdForOpen = false;
            var isOpen = false;
            var failed = false;
            long routeMs = 0, showMs = -1;
            var step = "none";
            var kind = "none";
            void MarkShown(string how)
            {
                step = how;
                if (how != "after_reveal" && showMs < 0) showMs = ElapsedMs(invokedAt);
            }
            try
            {
                var (action, id) = WindowsNotifications.Parse(argument);
                MessageLink.App.Services.AppLog.Write($"notification activation received action={action switch { "open" or "reply" or "read" or "snooze" or "mute" => action, null => "none", _ => "other" }}");
                if (action is null || id is null) return;
                ReleaseNotificationPhoto(id);
                var handled = false;
                HandleNotificationActionFirst(action, id, ref handled);
                if (handled) return;
                var router = services!.GetRequiredService<NotificationActionRouter>();
                if (action == "open")
                {
                    isOpen = true;
                    var broughtEarly = false;
                    // When the main window has already been shown and no pop-out window could claim this notification,
                    // bring it forward while Windows' foreground grant is fresh instead of waiting behind record I/O.
                    if (window is { CanBringToFrontImmediately: true } && OpenConversations?.IsEmpty != false)
                    {
                        window.BringToFrontForNotification();
                        broughtEarly = true;
                        MarkShown("early");
                    }
                    // On a cold start, run the record and account lookup on the thread pool while MainWindow constructs
                    // (~365-400 ms on the UI thread), so neither file/DPAPI nor server-connect I/O waits on XAML. Open
                    // always needs MainWindow when no pop-outs exist, even if the record is out of date or a test.
                    var routeStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    var openingRecord = window is null ? Task.Run(() => router.OpenAsync(id)) : router.OpenAsync(id);
                    if (window is null)
                    {
                        try { EnsureWindow(); createdForOpen = true; }
                        catch
                        {
                            _ = openingRecord.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                            throw;
                        }
                    }
                    var record = await openingRecord;
                    routeMs = ElapsedMs(routeStart);
                    if (shuttingDown) { step = "shutdown"; return; }
                    if (record is null)
                    {
                        kind = "stale";
                        settings.Status = "That notification is out of date.";
                        await EnsureWindow().OpenFromShellAsync(new("notification", AlreadyShown: broughtEarly, OnShown: MarkShown));
                        return;
                    }
                    kind = record.IsTest ? "test" : record.IsReminder ? "reminder" : "chat";
                    // A conversation with its own window comes to the front there rather than in the main window. A message
                    // reminder goes on to its message, which the main window's opening does in either place.
                    if (!record.IsTest && !record.IsReminder && record.ReplyText is null && OpenConversations?.Show(record.ChatId) == true)
                    {
                        MarkShown("popout");
                        return;
                    }
                    var main = EnsureWindow();
                    if (record.IsTest)
                    {
                        settings.Status = "Opened from a notification. Nothing was changed.";
                        await main.OpenFromShellAsync(new("notification", AlreadyShown: broughtEarly, OnShown: MarkShown));
                    }
                    else await main.OpenFromShellAsync(new("notification", Notification: record, AlreadyShown: broughtEarly, OnShown: MarkShown));
                }
                else await router.HandleAsync(id, action, text);
            }
            catch (Exception)
            {
                failed = true;
                settings.Status = "That couldn't be finished from the notification. Check the conversation before sending your reply again: it may already have gone.";
                // If cold-start overlap already created the main window for an open click, show it rather than leaving
                // the process running with a hidden window.
                if (createdForOpen && window is { } created && !shuttingDown)
                    _ = created.OpenFromShellAsync(new("notification"));
            }
            finally
            {
                if (isOpen)
                    MessageLink.App.Services.AppLog.Write($"notification open kind={kind} step={step} failed={(failed ? 1 : 0)} queue_ms={queueMs} route_ms={routeMs} show_ms={showMs} total_ms={ElapsedMs(invokedAt)}");
                pendingActions--; settings.IsHandlingAction = pendingActions > 0;
                if (window is null) _ = ExitWhenIdleAsync();
            }
        });
    }
    private async Task ExitWhenIdleAsync()
    {
        await Task.Delay(1500);
        if (window is null && pendingActions == 0) Shutdown("idle");
    }
    private async Task ExitUnusedActivationAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        if (!receivedActivation && window is null && pendingActions == 0) Shutdown("unused");
    }
}
