using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// The setup pages: after a new install's first account connects, and before the tour, a few short steps over the
// whole window, as Windows' own setup: how Message Link looks, notifications, Tailscale on a PC that uses a server
// (signing in and turning key expiry off, which a PC otherwise comes back to only once Tailscale signs it out),
// whether it starts with Windows (SetupChoices says what each holds and why so few), and last the optional Ko-fi
// donation Settings' About offers. Every choice is a setting Settings already has, written the way Settings writes it
// (SetupWrites). Each step is a picture of what it sets beside its choices (SetupView). Skip setup or Esc keeps
// whatever is set. Shown only in the run of the first new sign-in or pairing, never on an install that already had an
// account saved (FirstUse.SetupAtLaunch). Recorded as shown as they open, so a quit or a crash with them open does not
// bring them back.
public sealed partial class MainWindow
{
    private DispatcherQueueTimer? setupWait;
    private Action? stopWatchingConnections;
    private bool setupOffered;
    private bool setupArmed;
    private string setupVia = "first_run";
    private int setupQuiet;
    private SetupView? setupView;
    // The pages hold the dialog lease from the moment they show until EndSetupAsync, whatever ends them.
    private DialogGate.Lease? setupLease;
    private SetupChoices? setupBefore;

    // Due, not in a probe, the preview or the sample, and armed or about to be: the pages go up first, so the tour waits.
    private bool SetupWaiting => FirstUse.TourHeldForSetup(setupOffered, AppPreferences.SetupDue, setupArmed, AnyServiceConnected(),
        ProtocolMode.IsLocal && !ProtocolMode.Current.OwnServer);

    private void InitializeSetup()
    {
        // Open as the window closes for good: whatever they set stays, and the log says how they ended.
        Closed += (_, _) =>
        {
            StopSetupWait();
            if (setupView is null) return;
            setupView = null;
            AppLog.Write(SetupChoices.DoneLine("closed", setupBefore is null ? 0 : SetupChoices.Differences(setupBefore, ReadSetupChoices()), restart: false));
        };
        var probe = ProbeRun.Active;
#if DEBUG
        probe |= ShellNavigationProbe.Enabled;
        // tools\Run-DevBuild.ps1 -Preview -Setup: the pages over the preview's invented inbox, to look at them without a sign-in. Only there:
        // they change what they show, and a development copy may hold real sessions or be a client of the real server.
        if (ShellNavigationProbe.Preview && Environment.GetCommandLineArgs().Contains("--setup-preview")) { ArmSetup("preview"); return; }
#endif
        setupOffered = FirstUse.SetupOffered(AppPreferences.SetupDue, probe, SampleMode.Active);
        if (setupOffered) WatchForFirstConnection();
    }

    // Each service's own signal, rather than a hook in every sign-in flow: Google's account list, Voice's account changes, Messenger's
    // and Instagram's chat changes. A server's accounts arrive through the same signals.
    private void WatchForFirstConnection()
    {
        var voice = VoiceService;
        var messenger = MessengerService;
        var instagram = InstagramService;
        void Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(CheckFirstConnection);
        void AccountsChanged(object? sender, NotifyCollectionChangedEventArgs args) => DispatcherQueue.TryEnqueue(CheckFirstConnection);
        Connection.Accounts.CollectionChanged += AccountsChanged;
        voice.Changed += Changed; messenger.Changed += Changed; instagram.Changed += Changed;
        stopWatchingConnections = () =>
        {
            Connection.Accounts.CollectionChanged -= AccountsChanged;
            voice.Changed -= Changed; messenger.Changed -= Changed; instagram.Changed -= Changed;
        };
    }

    private bool AnyServiceConnected() => Connection.Accounts.Count > 0 || MessengerService.State.Connected || InstagramService.State.Connected ||
        VoiceService.Accounts.Any(account => account.Connected);

    // Also from the tour's wait, which holds back for the pages: a connection made before the signals were heard still arms them.
    private void CheckFirstConnection()
    {
        if (closed || setupArmed || !setupOffered || !AppPreferences.SetupDue || !AnyServiceConnected()) return;
        ArmSetup("first_run");
    }

    private void ArmSetup(string via)
    {
        setupArmed = true;
        setupVia = via;
        stopWatchingConnections?.Invoke(); stopWatchingConnections = null;
        AppLog.Write($"setup wizard armed via={via}");
        setupWait = DispatcherQueue.CreateTimer();
        setupWait.Interval = FirstUse.OfferTick;
        setupWait.IsRepeating = true;
        setupWait.Tick += SetupWait_Tick;
        setupWait.Start();
    }

    // Waits for the sign-in to finish: no dialog or connect still running, the welcome gone, and a window someone can
    // see, for OfferQuietTicks in a row.
    private void SetupWait_Tick(DispatcherQueueTimer sender, object args)
    {
        if (closed) { StopSetupWait(); return; }
        var shown = AppWindow.IsVisible && !HeldForLaunch && Root.XamlRoot is not null &&
            AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
        var dialog = dialogOpen || ContentDialogShowing() || TourActive;
        var signingIn = Connection.IsBusy || startingChat;
        setupQuiet = FirstUse.SetupBlocker(shown, dialog, signingIn, WelcomeShown) is null ? setupQuiet + 1 : 0;
        if (setupQuiet < FirstUse.OfferQuietTicks) return;
        StopSetupWait();
        ShowSetup(setupVia);
    }

    // Detached as well as stopped: a timer holds its Tick handler, and so this window, until the handler goes.
    private void StopSetupWait()
    {
        stopWatchingConnections?.Invoke(); stopWatchingConnections = null;
        if (setupWait is null) return;
        setupWait.Stop();
        setupWait.Tick -= SetupWait_Tick;
        setupWait = null;
    }

    // Over the whole window, below the tour (which waits for them), holding the dialog lease so nothing else opens over them and the
    // conversation behind is not counted as read.
    private void ShowSetup(string via)
    {
        if (closed || setupView is not null || Root.XamlRoot is null || (via != "preview" && !AppPreferences.SetupDue)) return;
        if (dialogOpen) { AppLog.Write($"{SetupChoices.ShownLine} refused reason=dialog via={via}"); return; }
        AppPreferences.MarkSetupShown();
        var before = ReadSetupChoices();
        // The startup step only where its choice can be written; the preview shows it to look at, and writes nothing (CanRegister).
        var tailnet = SetupTailnet(via);
        var view = new SetupView(new SetupWrites(this), ReadSetupChoices, before.StartWithWindows is not null || via == "preview", App.ThemeAtStart, tailnet);
        Grid.SetRowSpan(view, Math.Max(1, Root.RowDefinitions.Count));
        Grid.SetColumnSpan(view, Math.Max(1, Root.ColumnDefinitions.Count));
        Canvas.SetZIndex(view, 900);
        view.ThemePicked += PreviewSetupTheme;
        view.Finished += outcome => _ = EndSetupAsync(outcome);
        view.SupportPressed += () => _ = OpenSupportPageAsync("setup");
        // Taken with nothing awaited since the check above, so it is free.
        setupLease = Dialogs.TryTake(this);
        setupView = view;
        setupBefore = before;
        Root.Children.Add(view);
        AppLog.Write($"{SetupChoices.ShownLine} via={via} steps={view.PageCount} tailscale={(view.HasAnywhereStep ? "yes" : "no")}");
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => { if (setupView == view) { view.FocusFirst(); view.AnnouncePage(); } });
#if DEBUG
        // tools\Run-DevBuild.ps1 -Preview -Setup with MESSAGELINK_SETUP_SHOTS naming a folder: every step drawn by the app itself, dark then light, into PNGs there,
        // so the pages can be looked at without capturing the screen (which holds whatever else is open).
        if (via == "preview" && Environment.GetEnvironmentVariable("MESSAGELINK_SETUP_SHOTS") is { Length: > 0 } shots) _ = SetupShotsAsync(view, shots);
#endif
    }

#if DEBUG
    private bool previewSignedIn;

    private async Task SetupShotsAsync(SetupView view, string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            await Task.Delay(1500);
            foreach (var (theme, name) in new[] { (ElementTheme.Dark, "dark"), (ElementTheme.Light, "light") })
            {
                Root.RequestedTheme = theme;
                for (var page = 0; page < view.PageCount; page++)
                {
                    view.ShowPage(page);
                    await Task.Delay(700);
                    var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                    await bitmap.RenderAsync(view);
                    var pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync());
                    using var output = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                    var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, output);
                    encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                        (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
                    await encoder.FlushAsync();
                    using (var file = File.Create(Path.Combine(folder, $"setup-{page + 1}{(previewSignedIn ? "-signed-in" : "")}-{name}.png")))
                        await output.AsStreamForRead().CopyToAsync(file);
                    // The Tailscale step twice: as a first run opens it, then signed in.
                    if (view.Title == Services.Move.ServerWords.AnywhereTitle && !previewSignedIn) { previewSignedIn = true; view.ShowTailnet(); page--; continue; }
                    if (previewSignedIn) { previewSignedIn = false; view.ShowTailnet(); }
                }
            }
            AppLog.Write($"setup shots saved count={view.PageCount * 2}");
        }
        catch (Exception failure) { AppLog.Write($"setup shots error={failure.GetType().Name}"); }
    }
#endif

    // The Tailscale step's state and actions: the Server screen's own (TailnetActions), followed as they change (TailnetChanged), on a PC that uses a server elsewhere
    // and has something left to do there. The preview's is a made-up PC signed in with key expiry on, to look at the console picture.
    private Views.TailnetScreenActions? SetupTailnet(string via)
    {
#if DEBUG
        if (via == "preview")
        {
            var status = new Services.Tailnet.TailnetStatus("Running", null, null, null, "100.101.102.103", "off", null, DateTimeOffset.UtcNow.AddDays(150).ToString("O"));
            var card = new Services.Tailnet.TailnetCard(Services.Tailnet.TailnetPhase.Running, status, true, Services.Tailnet.TailnetFind.Idle, null, null, "", false);
            // Signed out, as a first run is; Sign in moves it to signed in with key expiry on.
            return new(() => previewSignedIn ? card : Services.Tailnet.TailnetCard.Off(true), () => { previewSignedIn = true; setupView?.ShowTailnet(); },
                _ => { }, _ => false, () => { }, () => { }, () => { });
        }
#endif
        var node = Services.Tailnet.PcTailnet.Current;
        if (!Services.Tailnet.TailnetCard.SetupStepOffered(UsesRemoteServer && !ServerPreview, Services.Tailnet.PcTailnet.Allowed, RemoteServer.ConnectedRoute, node?.Phase,
            node?.Status?.KeyExpiry)) return null;
        FollowTailnet();
        return TailnetActions();
    }

    private async Task EndSetupAsync(string outcome)
    {
        if (setupView is not { } view) return;
        setupView = null;
        view.IsHitTestVisible = false;
        try
        {
            // The startup switch is written by Done only, and waited for, since a theme restart may follow.
            if (outcome == "done" && view.HasStartupStep && ReadSetupChoices().StartWithWindows is { } start && start != view.StartChosen)
                await new SetupWrites(this).StartWithWindows(view.StartChosen);
        }
        // Said and passed over: this runs from the pages' Finished event, where a throw would go nowhere and keep the lease,
        // and with it every quit and update, for the rest of the run.
        catch (Exception failure) { AppLog.Write($"setup startup write error={failure.GetType().Name}"); }
        finally
        {
            Root.Children.Remove(view);
            setupLease?.Dispose();
            setupLease = null;
        }
        var restart = SetupChoices.RestartsForTheme(AppPreferences.AppTheme, App.ThemeAtStart);
        AppLog.Write(SetupChoices.DoneLine(outcome, setupBefore is null ? 0 : SetupChoices.Differences(setupBefore, ReadSetupChoices()), restart));
        setupBefore = null;
        if (closed) return;
        // Settings may be behind the pages (the sign-in is usually made there); its switches show what they set.
        UpdateSettingsStatus();
        if (!restart) { Root.RequestedTheme = ElementTheme.Default; return; }
#if DEBUG
        // The development preview's window has no shutdown behind its close (App.OnLaunched), so it keeps the preview instead.
        if (ShellNavigationProbe.Preview) { AppLog.Write("setup theme restart skipped=preview"); return; }
#endif
        // A theme takes only as Message Link starts, as the last step says beside Done. Should the restart be refused (a send still going), the preview stays on this window
        // and the rest follows at the next start.
        await StartAgainAsync("", "setup theme restart");
    }

    // The theme picked, shown on this window while the pages are open. Same as Windows previews Windows' own choice where this run started
    // in a theme of its own.
    private void PreviewSetupTheme(string theme)
    {
        Root.RequestedTheme = theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ when App.ThemeAtStart == SetupChoices.ThemeSystem => ElementTheme.Default,
            _ => new Windows.UI.ViewManagement.UISettings().GetColorValue(Windows.UI.ViewManagement.UIColorType.Background) == Microsoft.UI.Colors.Black
                ? ElementTheme.Dark : ElementTheme.Light,
        };
    }

    // What the pages show: each setting as Settings reads it. Start with Windows reads as null where the pages cannot change it: a copy
    // that cannot register, or an entry turned off in Windows' own Startup apps.
    private SetupChoices ReadSetupChoices()
    {
        var options = Notifications.Options;
        bool? start = null;
        if (StartupRegistration.CanRegister && CurrentStartupState() is var state && state != StartupState.DisabledByWindows) start = state == StartupState.On;
        return new(AppPreferences.AppTheme, AppPreferences.ShowServiceBadges, Notifications.Enabled, options.Detail, options.SenderPhoto,
            SetupChoices.SharedSound(options, SetupSoundKeys()), start);
    }

    // The services kept by name, and each Google Voice account connected now (as Settings' Sounds and privacy lists them).
    private IReadOnlyList<string> SetupSoundKeys() => SetupChoices.SoundKeys(NotificationServiceRows().Select(row => row.Key));

    // Each setting's change as Settings makes it: the same property, the same call, and its side effect (the list redrawn, the startup
    // write queued behind Settings' own).
    private sealed class SetupWrites(MainWindow window) : ISetupWrites
    {
        private NotificationSettings Settings => window.Notifications;
        public void Theme(string theme)
        {
            AppPreferences.AppTheme = theme;
            AppLog.Write($"theme chosen={theme}");
        }
        public void ServiceIcons(bool on) => window.SetServiceBadges(on);
        public void Notifications(bool on) => Settings.Enabled = on;
        public void Detail(NotificationDetail detail) => Settings.SetOptions(Settings.Options with { Detail = detail });
        public void SenderPhoto(bool on) => Settings.SetOptions(Settings.Options with { SenderPhoto = on });
        public void Sound(NotificationSound sound) => Settings.SetOptions(SetupChoices.WithSound(Settings.Options, window.SetupSoundKeys(), sound));
        public Task StartWithWindows(bool on) => window.SetStartWithWindowsAsync(on, "setup");
    }
}
