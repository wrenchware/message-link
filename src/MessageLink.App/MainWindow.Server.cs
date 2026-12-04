using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Services.Move;
using MessageLink.Core.Services;

namespace MessageLink.App;

// Settings → Connections → Server: pointing this PC at a Message Link Server, without environment variables or a command line.
// ServerSetup and ServerStanding hold the decisions and are checked on their own; this is the window around them, which draws what ServerStanding
// reports and forwards clicks to it.
public sealed partial class MainWindow
{
    private FrameworkElement? ServerRow => settingsView?.FindName("ServerRow") as FrameworkElement;
    private TextBlock? ServerStatus => settingsView?.FindName("ServerStatus") as TextBlock;
    private TextBlock? ServerDescription => settingsView?.FindName("ServerDescription") as TextBlock;
    private FrameworkElement? ServerLine => settingsView?.FindName("ServerLine") as FrameworkElement;
    private Grid? ServerHeader => settingsView?.FindName("ServerHeader") as Grid;

    private static IStateProtector ServerProtector => App.Ports.Protector
        ?? new MessageLink.WindowsPlatform.WindowsStateProtector();

    // How this PC stands with its server: this PC's, or the preview's sample data (MainWindow.ServerPreview).
    private ServerStanding? serverStanding;
    private ServerStanding Standing => serverStanding ??= NewServerStanding();

    private ServerStanding NewServerStanding()
    {
        var standing = new ServerStanding(ServerPlace(new ServerPlaceHooks
        {
            Protector = () => ServerProtector,
            ClientConnection = () => (UsesRemoteServer ? App.Ports.Seams : null)?.Client.Connection,
            Launch = async page => await Windows.System.Launcher.LaunchUriAsync(page),
            OpenServerPage = () => _ = App.Current.OpenServerPageAsync(),
            Restart = () => _ = StartAgainAsync("", "server address changed"),
            AppVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "dev",
        }), AppLog.Write);
        standing.TailnetMoved += TailnetChanged;
        return standing;
    }

    // Where this PC's connection to the server it uses stands, in the words and colours of an account's row: drawn again each time the client says it moved
    // (ProtocolClient.ConnectionChanged, FollowServerConnection), a connection ending included.

    private void ShowServerState()
    {
        if (closed || settingsView is null) return;
        serverScreen?.ShowState(Standing.Connection, Standing.Route);
        ShowTailnetNow();
        ShowServerRowState();
    }

    // The card's state line on Connections, and the row under it that offers Tailscale.
    private void ShowServerRowState()
    {
        if (closed || settingsView?.FindName("ServerStateRow") is not FrameworkElement row || settingsView.FindName("ServerStateLabel") is not TextBlock label
            || settingsView.FindName("ServerStateDot") is not Microsoft.UI.Xaml.Shapes.Ellipse dot) return;
        var state = Standing.Connection;
        row.Visibility = state is null ? Visibility.Collapsed : Visibility.Visible;
        if (state is null)
        {
            ShowAnywhereRow(false);
            return;
        }
        var connected = state.IsConnected;
        label.Text = Standing.RowWords(state);
        // The card's link is made here the first time, and the row squares its corners.
        NameServerCard();
        ShowAnywhereRow(true);
        dot.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        if (connected) label.ClearValue(TextBlock.ForegroundProperty);
        else
        {
            var caution = ThemeResources.Brush("SystemFillColorCautionBrush");
            dot.Fill = caution;
            label.Foreground = caution;
        }
    }

    // "Reach your server from anywhere" under the card of a server elsewhere, while ServerStanding.AnywhereOffered. While it shows, the card's lower corners are
    // square so the two read as one.
    private bool anywhereWired;

    private void ShowAnywhereRow(bool remote)
    {
        if (settingsView?.FindName("ServerAnywhereRow") is not Border anywhere || ServerRow is not Border card || ServerHeader is not { } header) return;
        if (!anywhereWired && settingsView.FindName("ServerAnywhereTitle") is TextBlock title && settingsView.FindName("ServerAnywhereSetUp") is Button setUp
            && settingsView.FindName("ServerAnywhereHide") is Button hide)
        {
            anywhereWired = true;
            title.Text = ServerWords.AnywhereTitle;
            setUp.Content = ServerWords.AnywhereSetUp;
            hide.Content = ServerWords.AnywhereHide;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(setUp, $"{ServerWords.AnywhereSetUp}: {ServerWords.AnywhereTitle}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(hide, $"{ServerWords.AnywhereHide}: {ServerWords.AnywhereTitle}");
            setUp.Click += Server_Click;
            hide.Click += (_, _) =>
            {
                Standing.HideAnywhere();
                ShowServerRowState();
            };
        }
        var offered = Standing.AnywhereOffered(remote, card.Visibility == Visibility.Visible);
        anywhere.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
        card.CornerRadius = offered ? new CornerRadius(8, 8, 0, 0) : new CornerRadius(8);
        if (header.Children.OfType<Button>().FirstOrDefault() is { } link) link.CornerRadius = offered ? new CornerRadius(7, 7, 0, 0) : new CornerRadius(7);
    }

    // What a screen reader hears for the whole card.
    private void NameServerCard()
    {
        if (ServerHeader is not { } header || ServerStatus is not { } line || settingsView?.FindName("ServerStateLabel") is not TextBlock label) return;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Views.SettingsCards.LinkOver(header, SettingsPane.Resources, Views.SettingsCards.ToScreen, Server_Click),
            UsesRemoteServer ? $"Message Link Server: {line.Text}, {label.Text}" : $"Message Link Server: {line.Text}");
    }

    private void FollowServerState() => ShowServerState();

    // From the window's start, whether or not Settings is open: the connection notice reads it too. A server elsewhere also has this PC's Tailscale node
    // followed from the start, whose phase the row names while the server is out of reach.
    private void FollowServerConnection()
    {
        if (!UsesRemoteServer || App.Ports.Seams?.Client is not { } client) return;
        void Moved(object? sender, MessageLink.Protocol.ServerConnectionState state) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            ShowServerState();
            UpdateShellNotices();
        });
        client.ConnectionChanged += Moved;
        Closed += (_, _) => client.ConnectionChanged -= Moved;
        FollowTailnet();
        FollowTailscalePath();
    }

    // Whether a connection through this PC's Tailscale node is direct or relayed changes with no event of the node's or the connection's, so while Settings shows
    // one it asks the node again now and then. Only the path: the connection itself is the client's word (FollowServerConnection).
    private DispatcherTimer? tailscalePath;
    private void FollowTailscalePath()
    {
        tailscalePath = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        tailscalePath.Tick += (_, _) =>
        {
            if (!closed && SettingsLoaded && SettingsHost.Visibility == Visibility.Visible && Standing.Connection is { IsConnected: true }
                && Standing.Route == RemoteServer.RouteTailnet) _ = RefreshPathAsync();
        };
        Closed += (_, _) => tailscalePath?.Stop();
        tailscalePath.Start();
    }

    private async void UpdateServerRow()
    {
        if (closed || ServerRow is not { } row || ServerStatus is not { } line || ServerDescription is not { } description || ServerLine is not { } accountLine) return;
        var offered = Standing.IsOffered;
        row.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
        if (!offered) return;
        // A PC that uses a server elsewhere draws this as an account's card; any other has a sentence under the name. Known at once, so the other shape never draws first.
        accountLine.Visibility = UsesRemoteServer ? Visibility.Visible : Visibility.Collapsed;
        description.Visibility = UsesRemoteServer ? Visibility.Collapsed : Visibility.Visible;
        ServerView view;
        try { view = await Standing.ReadAsync(); }
        catch (Exception) { return; }
        if (closed) return;
        line.Text = description.Text = view.Page switch
        {
            ServerPage.Joined => ServerWords.RowJoined(view.Server),
            // The account line beside the row's state names the server; whether it is connected is the state's to say.
            ServerPage.Connected => UsesRemoteServer ? ServerWords.RowJoined(view.Server) : ServerWords.RowConnected(view.Server),
            ServerPage.OwnServer => ServerWords.RowOwnServer(view.Server),
            _ => ServerWords.RowNotSetUp,
        };
        NameServerCard();
        FollowServerState();
    }

    private Views.ServerScreen? serverScreen;

    // ---- Tailscale on this PC (PcTailnet) ----

    // The Server screen's card when it shows, and the path (direct or relayed), which Connections' state line names too.
    private void ShowTailnetNow()
    {
        if (closed) return;
        serverScreen?.ShowTailnet(Standing.TailnetCardNow());
        _ = RefreshPathAsync();
    }

    private async Task RefreshPathAsync()
    {
        if (!await Standing.RefreshPathAsync()) return;
        serverScreen?.ShowTailnet(Standing.TailnetCardNow());
        ShowServerRowState();
    }

    // The node or the finder changed, from whatever thread saw it: drawn on the window's, where the sign-in page asked for opens once (ServerStanding.NoticeTailnet).
    private void TailnetChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (closed) return;
        Standing.NoticeTailnet();
        ShowTailnetNow();
        ShowServerRowState();
        setupView?.ShowTailnet();
    });

    // A static event would otherwise keep this window alive after it closed.
    private void FollowTailnet()
    {
        if (Standing.Follow()) Closed += (_, _) => Standing.Dispose();
    }

    private Views.TailnetScreenActions TailnetActions() => new(
        Standing.TailnetCardNow,
        SignIn: Standing.SignIn,
        Open: Standing.OpenTailnetPage,
        Copy: CodeClipboard.Copy,
        UseAnother: Standing.UseAnother,
        SignOut: () => _ = Standing.SignOutAsync(async () => await AskFromScreenAsync(new ContentDialog
        {
            Title = ServerWords.TailscaleSignOutTitle, Content = new TextBlock { Text = ServerWords.TailscaleSignOutBody, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = ServerWords.TailscaleSignOut, CloseButtonText = ServerWords.Cancel, DefaultButton = ContentDialogButton.Close,
        }) == ContentDialogResult.Primary),
        FindAgain: Standing.FindAgain);

    // A screen that is one card.
    private StackPanel ScreenCard(UIElement child)
    {
        var screen = new StackPanel { Spacing = 8 };
        screen.Children.Add(new Border { Style = (Style)SettingsPane.Resources["SettingsCard"], Child = child });
        return screen;
    }

    // A question a screen asks: one dialog at a time, as any other.
    private async Task<ContentDialogResult> AskFromScreenAsync(ContentDialog dialog)
    {
        if (dialogOpen || closed) return ContentDialogResult.None;
        dialog.XamlRoot = Root.XamlRoot;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return ContentDialogResult.None;
        return await dialog.ShowAsync();
    }

    // Settings → Connections → the server's card, and the welcome's way to a server: Connections › Server, which has a state for each way this PC stands with one.
    internal void Server_Click(object sender, RoutedEventArgs args)
    {
        if (!RefusedInSample("server")) _ = ShowServerScreenAsync();
    }

    // elsewhere: opened from the welcome's "Connect to a Message Link Server", a choice to join a server elsewhere, so a new copy's join form starts open.
    private async Task ShowServerScreenAsync(bool elsewhere = false)
    {
        if (closed || settingsView is null) return;
        try
        {
            var standing = Standing;
            var read = await standing.ReadAsync();
            if (closed || settingsView is null) return;
            var view = ServerSetup.ForNewCopy(read, welcomeDue);
            var screen = new Views.ServerScreen(view, SettingsPane.Resources, new Views.ServerScreenActions(
                standing.ConnectAsync,
                standing.JoinAsync,
                standing.ChangeAddressAsync,
                standing.PairAgainAsync,
                Connected: () => ServerJoined(read.Page == ServerPage.OwnServer),
                OpenPage: standing.OpenServerPage,
                Restart: standing.Restart,
                Forget: ForgetServer,
                AddressChanged: UpdateServerRow,
                OpenJoinPage: standing.OpenJoinPage)
            {
                Tailnet = standing.TailnetOffered(view) ? TailnetActions() : null,
                Pasted = standing.Pasted,
                JoinedThroughTailscale = () => standing.JoinedThroughTailscale,
            }, newCopy: view.Page != read.Page, elsewhere: elsewhere);
            serverScreen = screen;
            FollowTailnet();
            settingsView.ShowScreen(ServerWords.ScreenTitle, screen.Content, () =>
            {
                screen.Leave();
                if (ReferenceEquals(serverScreen, screen)) serverScreen = null;
                UpdateServerRow();
                // Opened from the welcome: a server joined ends it (MainWindow.Welcome).
                CheckWelcomeServer();
            });
            screen.ShowState(standing.Connection, standing.Route);
            ShowTailnetNow();
        }
        catch (Exception failure) { AppLog.Write($"server screen error={failure.GetType().Name}"); }
    }

    private void ServerJoined(bool fromOwnServer)
    {
        UpdateServerRow();
        CheckWelcomeServer();
        _ = fromOwnServer ? UseJoinedServerAsync() : ShowServerScreenAsync();
    }

    private void ForgetServer()
    {
        Standing.Forget();
        UpdateServerRow();
        _ = ShowServerScreenAsync();
    }

    // A new copy joined a server elsewhere: its own server, which holds nothing, stops, and Message Link opens again as the joined server's client (OwnServerSwitch.LeaveFor).
    private async Task UseJoinedServerAsync()
    {
        try
        {
            if (await RemoteServer.SavedStore(ServerProtector).ReadAsync() is not { } joined) throw new InvalidDataException("The joined server was not saved.");
            OwnServerSwitch.LeaveFor(AppPaths.DataRoot, joined.ServerId, DateTimeOffset.UtcNow);
            EndWelcome("server");
            App.Current.StopServerOnQuit = true;
            await StartAgainAsync("", "server joined from new copy");
        }
        catch (Exception failure)
        {
            AppLog.Write($"server joined from new copy error={failure.GetType().Name}");
            ShowActionNotice("Message Link joined the server but couldn't switch to it. Close Message Link and open it again.");
        }
    }

    // A restart the person asked for (sample mode, a theme, the server's address or a joined server) is their own leaving.
    private async Task<bool> ReadyToQuitAsync()
    {
        if (closed) return false;
        return await ReadyToLeaveAsync("Quit Message Link", _ => ShowActionNotice(ServerWords.Busy));
    }
}
