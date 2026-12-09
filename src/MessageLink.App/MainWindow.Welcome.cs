using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Services.Move;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// The welcome: the window's first screen while nothing is set up, in place of the conversation
// list as Settings is. It says what Message Link is and offers three ways in: sign in on this PC (Settings → Connections),
// connect to a Message Link Server (the server dialog), or try sample conversations (MainWindow.Sample). Opening Settings
// by itself instead would hide the list and with it the bar New chat's refusal goes to, and with no account the tray's
// Open, New chat and Settings would seem to do nothing (Store policy 10.1.2.10).
//
// It ends for good once an account connects or a server is joined (FirstUse.WelcomeDoneAtLaunch): a copy whose every service was
// later signed out shows the list's own "Add an account" instead. Until then every way into the window lands on something that says
// what to do next (FirstUse.WhileWelcome, NoticeGoes).
public sealed partial class MainWindow
{
    // Decided from the constructor, before the window is first shown, so a first run's first frame is the welcome rather than an
    // empty list replaced a moment later; ended by the first account or server (EndWelcome).
    private bool welcomeDue;
    private Action? stopWatchingForWelcome;

    private bool WelcomeShown => WelcomeHost is { Visibility: Visibility.Visible };
    private bool SettingsShown => SettingsHost.Visibility == Visibility.Visible;

    private bool welcomeLoaded;
    private Grid? welcomeFrame;
    private InfoBar? welcomeNotice;
    private void EnsureWelcome()
    {
        if (welcomeLoaded) return;
        welcomeLoaded = true;
        if (Root.Resources["WelcomeTemplate"] is DataTemplate template && template.LoadContent() is Grid frame)
        {
            welcomeFrame = frame;
            WelcomeHost.Content = frame;
            welcomeNotice = frame.FindName("WelcomeNotice") as InfoBar;
            // Collapsed while closed, so the column keeps its spacing without an empty bar in it.
            welcomeNotice?.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => welcomeNotice.Visibility = welcomeNotice.IsOpen ? Visibility.Visible : Visibility.Collapsed);
        }
    }

    private void InitializeWelcome()
    {
        welcomeDue = FirstUse.WelcomeShows(AppPreferences.WelcomeDone, AnySavedAccount(), ProtocolMode.IsLocal, ProtocolMode.Current.OwnServer, SampleMode.Active);
#if DEBUG
        // The layout probes and the development preview look at the list.
        if (ShellNavigationProbe.Enabled || ProbeRun.Active) welcomeDue = false;
#endif
        Closed += (_, _) => StopWatchingForWelcome();
        if (!welcomeDue) return;
        SetTitleBarControls(false);
        EnsureWelcome();
        // Each service's own signal, as the Start with Windows offer hears the first connection (MainWindow.FirstRun); the list's
        // refresh after any sign-in reaches CheckWelcomeDone too (NoticeChanged).
        var voice = VoiceService;
        var messenger = MessengerService;
        var instagram = InstagramService;
        void Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(CheckWelcomeDone);
        void AccountsChanged(object? sender, NotifyCollectionChangedEventArgs args) => DispatcherQueue.TryEnqueue(CheckWelcomeDone);
        Connection.Accounts.CollectionChanged += AccountsChanged;
        voice.Changed += Changed; messenger.Changed += Changed; instagram.Changed += Changed;
        stopWatchingForWelcome = () =>
        {
            Connection.Accounts.CollectionChanged -= AccountsChanged;
            voice.Changed -= Changed; messenger.Changed -= Changed; instagram.Changed -= Changed;
        };
        ShowWelcome("first_run");
    }

    private void StopWatchingForWelcome() { stopWatchingForWelcome?.Invoke(); stopWatchingForWelcome = null; }

    // The list's toggle, Back, Forward and search act on conversations, so with nothing set up, Settings included, the title bar has none of them.
    private void SetTitleBarControls(bool shown)
    {
        ThreadPaneToggle.Visibility = TitleSearchGroup.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    }

    // Ctrl+E, and Ctrl+F with no conversation open: the search box, or while it is hidden with the welcome's controls, what comes first.
    private void FocusHeaderSearch()
    {
        if (!welcomeDue) { OpenTitleSearch(); return; }
        AppLog.Write("welcome request from=shortcut action=search");
        ShowActionNotice(FirstUse.NeedsAccount("search"), needsAccount: true);
    }

    // In place of the list (and of Settings, which ShowSettings(true) puts back over it). Logged once per showing.
    private void ShowWelcome(string reason)
    {
        if (closed || !welcomeDue) return;
        var was = WelcomeShown;
        ShowSettings(false);
        if (!was && WelcomeShown) AppLog.Write($"welcome shown reason={reason}");
    }

    // Any account connected: the welcome is over, for good, and the list takes its place if it is on screen.
    private void CheckWelcomeDone()
    {
        if (closed || !welcomeDue || !AnyServiceConnected()) return;
        EndWelcome("account");
    }

    private void EndWelcome(string reason)
    {
        if (!welcomeDue) return;
        welcomeDue = false;
        StopWatchingForWelcome();
        AppPreferences.MarkWelcomeDone();
        if (welcomeNotice is not null) welcomeNotice.IsOpen = false;
        SetTitleBarControls(true);
        AppLog.Write($"welcome done reason={reason} on_screen={WelcomeShown}");
        if (WelcomeShown) ShowSettings(false);
    }

    // After the server's screen: a server joined ends the welcome as an account does.
    private async void CheckWelcomeServer()
    {
        if (closed || !welcomeDue || !Standing.IsOffered) return;
        try
        {
            var view = await Standing.ReadAsync();
            if (!closed && view.Page is ServerPage.Connected or ServerPage.Joined) EndWelcome("server");
        }
        catch (Exception failure) { AppLog.Write($"welcome server check error={failure.GetType().Name}"); }
    }

    // ---- The three ways in ----

    private void WelcomeAccounts_Click(object sender, RoutedEventArgs args)
    {
        AppLog.Write("welcome choice=accounts");
        if (welcomeNotice is not null) welcomeNotice.IsOpen = false;
        ShowSettings(true, SettingsPage.Accounts);
    }

    private void WelcomeServer_Click(object sender, RoutedEventArgs args)
    {
        AppLog.Write("welcome choice=server");
        if (welcomeNotice is not null) welcomeNotice.IsOpen = false;
        ShowSettings(true, SettingsPage.Accounts);
        if (!RefusedInSample("server")) _ = ShowServerScreenAsync(elsewhere: true);
    }

    private void WelcomeSample_Click(object sender, RoutedEventArgs args)
    {
        AppLog.Write("welcome choice=sample");
        if (welcomeNotice is not null) welcomeNotice.IsOpen = false;
        _ = EnterSampleAsync();
    }

    private async void WelcomeWebsite_Click(object sender, RoutedEventArgs args)
    {
        var opened = false;
        try { opened = await Windows.System.Launcher.LaunchUriAsync(new Uri(FirstUse.Website)); }
        catch (Exception) { }
        AppLog.Write($"welcome website opened={opened}");
        if (!opened && !closed) ShowWelcomeNotice("Couldn't open the website in your browser.");
    }

    // Centred while there is room, scrolled once the window is shorter than the welcome.
    private void WelcomeHost_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (welcomeFrame is not null) welcomeFrame.MinHeight = args.NewSize.Height;
    }

    // ---- What the welcome and Settings say in place of the list's bar ----

    private void ShowWelcomeNotice(string message)
    {
        EnsureWelcome();
        if (welcomeNotice is null) return;
        welcomeNotice.Message = message;
        welcomeNotice.IsOpen = true;
    }

    // Over Settings, as a setting that could not be saved is (MainWindow.PreferenceNotice): Settings has no bar of its own. For want of an
    // account it turns to Accounts, whose cards are the way to connect.
    private InfoBar? settingsNotice;
    private void ShowSettingsNotice(string message, bool needsAccount)
    {
        if (needsAccount && settingsView?.Page != SettingsPage.Accounts) settingsView?.Show(SettingsPage.Accounts);
        if (settingsNotice is null)
        {
            settingsNotice = new InfoBar { Severity = InfoBarSeverity.Informational, IsClosable = true, VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24, 56, 24, 0), MaxWidth = 560 };
            Canvas.SetZIndex(settingsNotice, 20);
            Grid.SetRowSpan(settingsNotice, Root.RowDefinitions.Count);
            Root.Children.Add(settingsNotice);
            // It belongs to Settings: gone with it, so it never stands over the list or the welcome.
            SettingsHost.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => { if (!SettingsShown && settingsNotice is { } notice) notice.IsOpen = false; });
        }
        settingsNotice.Message = message;
        settingsNotice.IsOpen = true;
    }

    // ---- Requests from outside the window while the welcome applies ----

    // The tray, a jump-list task, the global shortcut or a second launch (MainWindow.Shell). True when this answered it: Open shows the
    // welcome, New chat, Search and the rest say an account comes first wherever the person is looking. Settings goes its own way.
    private bool AnswerWhileWelcome(LaunchCommand? command, string origin)
    {
        var action = command?.Action switch
        {
            null => null, LaunchAction.Settings => "settings", LaunchAction.NewChat => "new_chat", LaunchAction.Search => "search",
            LaunchAction.OpenChat => "open_chat", LaunchAction.Unread => "unread", LaunchAction.SignIn => "settings", _ => "other",
        };
        switch (FirstUse.WhileWelcome(welcomeDue, action))
        {
            case WelcomeRequest.ShowWelcome:
                AppLog.Write($"welcome request from={origin} action=open");
                ShowWelcome(origin);
                return true;
            case WelcomeRequest.SayAccountFirst:
                AppLog.Write($"welcome request from={origin} action={action}");
                // A launch that arrives before the welcome is up (a jump-list task starting Message Link) is said on it.
                if (!SettingsShown) ShowWelcome(origin);
                ShowActionNotice(FirstUse.NeedsAccount(action == "search" ? "search" : action == "new_chat" ? "new_chat" : "inbox"), needsAccount: true);
                return true;
            default:
                return false;
        }
    }
}
