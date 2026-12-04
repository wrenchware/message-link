using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.App.Services.Move;
using MessageLink.App.Services.Tailnet;

namespace MessageLink.App.Views;

/// <summary>What a Settings card that goes somewhere looks like (<see cref="ServerScreen"/> and MainWindow's cards share it).</summary>
internal static class SettingsCards
{
    /// <summary>To another screen of Settings, and out to a page in the browser.</summary>
    public const string ToScreen = "", ToBrowser = "";

    /// <summary>
    /// The button that lies over a card's first line, out to the card's edges, with <paramref name="glyph"/> at its right: all of the card lights up and takes the click, as a row
    /// that goes somewhere does in Windows' own Settings. Made once per line; the text beside it leaves room for the mark, so a column of them still reads down the page.
    /// </summary>
    public static Button LinkOver(Grid line, ResourceDictionary styles, string glyph, RoutedEventHandler open)
    {
        if (line.Children.OfType<Button>().FirstOrDefault() is { } made) return made;
        var link = new Button { Style = (Style)styles["SettingsCardLink"], Content = new FontIcon { Glyph = glyph, FontSize = glyph == ToScreen ? 12 : 14 } };
        Grid.SetColumnSpan(link, 3);
        Grid.SetRowSpan(link, 2);
        link.Click += open;
        line.Children.Add(link);
        return link;
    }
}

/// <summary>What <see cref="ServerScreen"/> asks of the window, which holds the server's stores.</summary>
/// <param name="Connect">Pairs and checks the server (address, fingerprint, pairing code), as <see cref="ServerSetup.ConnectAsync"/> does.</param>
/// <param name="Join">Asks to join (address; the code to show is handed to the callback once known, and the finish code is asked for once approved), as <see cref="ServerSetup.JoinAsync"/> does.</param>
/// <param name="ChangeAddress">Tries a new address for the saved server, as <see cref="ServerSetup.ChangeAddressAsync"/> does.</param>
/// <param name="PairAgain">A new pairing code for the saved server.</param>
/// <param name="Connected">A server was joined or connected to from here: the next state follows.</param>
internal sealed record ServerScreenActions(
    Func<string, string, string, CancellationToken, Task<ConnectResult>> Connect,
    Func<string, Action<string>, Func<bool, CancellationToken, Task<string?>>, CancellationToken, Task<JoinResult>> Join,
    Func<string, Task<AddressOutcome>> ChangeAddress,
    Func<string, CancellationToken, Task<ConnectResult>> PairAgain,
    Action Connected, Action OpenPage, Action Restart, Action Forget, Action AddressChanged, Action<string> OpenJoinPage)
{
    /// <summary>The Tailscale card, when this PC may run Tailscale for this server; none for a server the environment names.</summary>
    public TailnetScreenActions? Tailnet { get; init; }

    /// <summary>A line or link was pasted into the address (what it filled in), or the address no longer is the pasted one (null).</summary>
    public Action<PastedServer?>? Pasted { get; init; }

    /// <summary>
    /// Whether the waiting request to join went through this PC's own Tailscale node: the browser has no way through it, so the server's page is not opened here
    /// and the person approves on it from wherever they reach it.
    /// </summary>
    public Func<bool>? JoinedThroughTailscale { get; init; }
}

/// <summary>What the Tailscale card asks of the window.</summary>
/// <param name="Read">The card as it stands now.</param>
/// <param name="Open">Opens a page in the browser (the sign-in page, the admin console).</param>
/// <param name="Copy">Copies the Tailnet Lock command; false when the clipboard refused it.</param>
/// <param name="SignOut">Asks first, then signs this PC out of Tailscale.</param>
internal sealed record TailnetScreenActions(Func<TailnetCard> Read, Action SignIn, Action<Uri> Open, Func<string, bool> Copy, Action UseAnother, Action SignOut, Action FindAgain);

/// <summary>
/// Settings → Connections › Server (<see cref="ServerWords"/> has every sentence), a screen rather than a dialog. With no server named: its address and Ask to
/// join, which waits here for the server's owner to approve this PC, showing the code to match; or, behind a link, the fingerprint and a pairing code. With one named: its
/// address, which can change at any time; a new pairing code, for a PC the server removed; and its page. Everything that can go wrong is said in place.
/// </summary>
internal sealed class ServerScreen
{
    private readonly ResourceDictionary styles;
    private readonly ServerScreenActions actions;
    private readonly CancellationTokenSource leaving = new();
    // How this PC stands with the server, beside its address; only on a screen that has one.
    private StackPanel? stateRow;
    private Ellipse? stateDot;
    private TextBlock? stateWord;
    // Pair this PC again: only for a PC the server no longer lets in, so it stays out of the way while the server answers.
    private Border? pairCard;

    public StackPanel Content { get; } = new() { Spacing = 8 };

    public ServerScreen(ServerView view, ResourceDictionary styles, ServerScreenActions actions, bool newCopy, bool elsewhere = false)
    {
        this.styles = styles;
        this.actions = actions;
        switch (view.Page)
        {
            // A new copy already runs its own server (ServerSetup.ForNewCopy), where its accounts are most likely to go: that comes first, with its page one click away, and
            // joining a server elsewhere waits behind an expander with the Tailscale card it needs.
            case ServerPage.NotSetUp when newCopy:
                Content.Children.Add(Card(OwnServerFirst()));
                Content.Children.Add(Elsewhere(elsewhere));
                break;
            case ServerPage.NotSetUp:
                Content.Children.Add(Card(NotSetUp(newCopy)));
                if (actions.Tailnet is not null) Content.Children.Add(Card(TailscaleCard()));
                break;
            case ServerPage.Connected or ServerPage.Joined:
                Content.Children.Add(Card(AddressCard(view.Server ?? "", view.FromEnvironment)));
                if (!view.FromEnvironment && actions.Tailnet is not null) Content.Children.Add(Card(TailscaleCard()));
                if (!view.FromEnvironment) Content.Children.Add(pairCard = Card(PairCard()));
                Content.Children.Add(PageLink());
                if (view.Page == ServerPage.Connected && !view.FromEnvironment) Content.Children.Add(Card(ForgetCard()));
                break;
            case ServerPage.OwnServer:
                Content.Children.Add(Card(Body(ServerWords.RowOwnServer(view.Server))));
                Content.Children.Add(PageLink(here: true));
                break;
        }
    }

    /// <summary>The person left the screen: a request still waiting is withdrawn, and a pairing under way stops.</summary>
    public void Leave() => leaving.Cancel();

    /// <summary>
    /// Where this PC's connection to the server stands, in the words and colours of an account's row, and by which route (<c>home</c> or <c>tailnet</c>, when
    /// there was a choice); null when it isn't a client of one.
    /// </summary>
    public void ShowState(MessageLink.Protocol.ServerConnectionState? state, string? route = null)
    {
        if (pairCard is not null) pairCard.Visibility = state is { IsConnected: true } ? Visibility.Collapsed : Visibility.Visible;
        if (stateRow is null || stateWord is null || stateDot is null) return;
        stateRow.Visibility = state is null ? Visibility.Collapsed : Visibility.Visible;
        if (state is null) return;
        var now = state.IsConnected;
        stateWord.Text = Services.Tailnet.TailnetCard.StateWords(state, route);
        stateDot.Visibility = now ? Visibility.Collapsed : Visibility.Visible;
        if (now) stateWord.ClearValue(TextBlock.ForegroundProperty);
        else
        {
            var caution = ThemeResources.Brush("SystemFillColorCautionBrush");
            stateDot.Fill = caution;
            stateWord.Foreground = caution;
        }
    }

    // ---- A server is named ----

    private UIElement AddressCard(string current, bool fixedAddress)
    {
        var panel = new StackPanel { Spacing = 10 };
        var heading = new Grid { ColumnSpacing = 12 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.Children.Add(Label(ServerWords.AddressHeader));
        stateRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(stateRow, 1);
        stateDot = new Ellipse { Style = (Style)styles["ServiceStateDot"], Visibility = Visibility.Collapsed };
        stateWord = Description("");
        AutomationProperties.SetLiveSetting(stateWord, AutomationLiveSetting.Polite);
        stateRow.Children.Add(stateDot);
        stateRow.Children.Add(stateWord);
        heading.Children.Add(stateRow);
        panel.Children.Add(heading);

        var box = new TextBox { Text = current, PlaceholderText = ServerWords.AddressHint, IsReadOnly = fixedAddress, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        AutomationProperties.SetName(box, ServerWords.AddressHeader);
        if (fixedAddress)
        {
            panel.Children.Add(box);
            return panel;
        }
        panel.Children.Add(Description(ServerWords.ChangeAddressBody));
        var change = new Button { Content = ServerWords.ChangeAddressButton, IsEnabled = false, VerticalAlignment = VerticalAlignment.Top };
        panel.Children.Add(FieldAndButton(box, change));
        var said = Said();
        panel.Children.Add(said);
        var restart = new Button { Content = ServerWords.RestartNow, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
        restart.Click += (_, _) => actions.Restart();
        panel.Children.Add(restart);

        var saved = current;
        var busy = false;
        void Settle() => change.IsEnabled = !busy && !string.IsNullOrWhiteSpace(box.Text) && !string.Equals(box.Text.Trim(), saved, StringComparison.OrdinalIgnoreCase);
        box.TextChanged += (_, _) => { Settle(); said.Visibility = Visibility.Collapsed; };
        async void Change()
        {
            if (!change.IsEnabled) return;
            busy = true;
            Settle();
            Say(said, ServerWords.Checking);
            try
            {
                var outcome = await actions.ChangeAddress(box.Text);
                Say(said, ServerSetup.AddressSentence(outcome));
                if (outcome != AddressOutcome.Changed) return;
                saved = box.Text.Trim();
                restart.Visibility = Visibility.Visible;
                actions.AddressChanged();
            }
            catch (Exception) { Say(said, ServerSetup.AddressSentence(AddressOutcome.NotReached)); }
            finally { busy = false; Settle(); }
        }
        change.Click += (_, _) => Change();
        OnEnter(box, Change);
        return panel;
    }

    private UIElement PairCard()
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Label(ServerWords.PairAgainTitle));
        panel.Children.Add(Description(ServerWords.PairAgainBody));
        var code = new TextBox { PlaceholderText = ServerWords.PairAgainHeader, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        AutomationProperties.SetName(code, ServerWords.PairAgainHeader);
        var pair = new Button { Content = ServerWords.PairAgainButton, IsEnabled = false, VerticalAlignment = VerticalAlignment.Top };
        panel.Children.Add(FieldAndButton(code, pair));
        var said = Said();
        panel.Children.Add(said);
        var busy = false;
        // TextChanged comes after the change, so the box's own clearing below would arrive after the sentence it was cleared for and hide it at once.
        var clearing = false;
        void Settle() => pair.IsEnabled = !busy && !string.IsNullOrWhiteSpace(code.Text);
        code.TextChanged += (_, _) =>
        {
            Settle();
            if (clearing && code.Text.Length == 0) { clearing = false; return; }
            clearing = false;
            said.Visibility = Visibility.Collapsed;
        };
        async void Pair()
        {
            if (!pair.IsEnabled) return;
            busy = true;
            Settle();
            said.Visibility = Visibility.Collapsed;
            try
            {
                var result = await actions.PairAgain(code.Text, leaving.Token);
                if (result.Connected && code.Text.Length > 0) { clearing = true; code.Text = ""; }
                Say(said, result.Connected ? ServerWords.PairedAgain : result.Sentence);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { Say(said, ServerWords.PairAgainFailed); }
            finally { busy = false; Settle(); }
        }
        pair.Click += (_, _) => Pair();
        OnEnter(code, Pair);
        return panel;
    }

    // The way out to the server's page: a card of its own that goes to the browser, or for this PC's own server to Message Link's window of the page.
    private Border PageLink(bool here = false)
    {
        var line = new Grid { ColumnSpacing = 12 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var words = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 24, 0) };
        words.Children.Add(Label(ServerWords.ManageTitle));
        words.Children.Add(Description(here ? ServerWords.ManageBodyHere : ServerWords.ManageBody));
        line.Children.Add(words);
        var link = SettingsCards.LinkOver(line, styles, SettingsCards.ToBrowser, (_, _) => actions.OpenPage());
        AutomationProperties.SetName(link, here ? ServerWords.OpenServerPageHere : ServerWords.OpenServerPage);
        return Card(line);
    }

    // ---- A new copy, which runs its own server already ----

    private StackPanel OwnServerFirst()
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Label(ServerWords.OwnServerTitle));
        panel.Children.Add(Body(ServerWords.OwnServerBody));
        panel.Children.Add(Act(ServerWords.OpenPageButton, actions.OpenPage, accent: true));
        return panel;
    }

    // Closed until asked for, unless the welcome's choice to join a server elsewhere opened the screen: the join form, and below it the Tailscale card that
    // reaches a server away from home.
    // Opened again by an approval that arrives while it is closed: the finish code has only minutes.
    private Expander? elsewhereBox;

    private Expander Elsewhere(bool open)
    {
        var inside = new StackPanel { Spacing = 24 };
        inside.Children.Add(NotSetUp(newCopy: true));
        if (actions.Tailnet is not null) inside.Children.Add(TailscaleCard());
        var header = new StackPanel { Spacing = 3, Padding = new Thickness(0, 12, 0, 12) };
        header.Children.Add(Label(ServerWords.ElsewhereTitle));
        header.Children.Add(Description(ServerWords.ElsewhereBody));
        var expander = new Expander
        {
            Header = header, Content = inside, IsExpanded = open,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(expander, ServerWords.ElsewhereTitle);
        elsewhereBox = expander;
        return expander;
    }

    private UIElement ForgetCard()
    {
        var line = new Grid { ColumnSpacing = 12 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var words = new StackPanel { Spacing = 3 };
        words.Children.Add(Label(ServerWords.Forget));
        words.Children.Add(Description(ServerWords.ForgetBody));
        line.Children.Add(words);
        var forget = new Button { Content = ServerWords.ForgetButton, VerticalAlignment = VerticalAlignment.Center };
        forget.Click += (_, _) => actions.Forget();
        Grid.SetColumn(forget, 1);
        line.Children.Add(forget);
        return line;
    }

    // ---- Tailscale on this PC ----

    private StackPanel? tailnetPanel;
    private TailnetCard? tailnetShown;

    // The card, drawn again whenever what it shows changes (ShowTailnet): the node's state, the server's lookup, the connection's route.
    private StackPanel TailscaleCard()
    {
        tailnetPanel = new StackPanel { Spacing = 10 };
        if (actions.Tailnet is { } tailnet) ShowTailnet(tailnet.Read());
        return tailnetPanel;
    }

    /// <summary>Draws the Tailscale card as <paramref name="card"/> says, unless it shows that already.</summary>
    public void ShowTailnet(TailnetCard card)
    {
        if (tailnetPanel is not { } panel || actions.Tailnet is not { } tailnet || card == tailnetShown) return;
        tailnetShown = card;
        panel.Children.Clear();
        panel.Children.Add(Label(ServerWords.TailscaleTitle));
        switch (card.Phase)
        {
            case TailnetPhase.Off:
                panel.Children.Add(Description(ServerWords.TailscaleIntro));
                panel.Children.Add(Act(ServerWords.TailscaleSignIn, tailnet.SignIn, accent: true));
                break;
            case TailnetPhase.CouldNotStart:
                panel.Children.Add(Body(ServerWords.TailscaleCouldNotStart));
                // A state this Windows user cannot read is only ever left by starting anew; a helper that could not run may run next time.
                panel.Children.Add(card.Unreadable ? Act(ServerWords.TailscaleUseAnother, tailnet.UseAnother) : Act(ServerWords.TailscaleSignIn, tailnet.SignIn));
                break;
            case TailnetPhase.Starting:
                panel.Children.Add(Waiting(ServerWords.TailscaleStarting));
                break;
            case TailnetPhase.NeedsLogin when card.Status?.SignInPage is { } signIn:
                panel.Children.Add(Body(ServerWords.TailscaleFinishSignIn));
                panel.Children.Add(Link(ServerWords.TailscaleOpenSignIn, () => tailnet.Open(signIn)));
                break;
            case TailnetPhase.NeedsLogin:
                // Signed out while it ran (its key expired): Tailscale gives a sign-in page only when asked, which Sign in does.
                panel.Children.Add(Description(ServerWords.TailscaleIntro));
                panel.Children.Add(Act(ServerWords.TailscaleSignIn, tailnet.SignIn, accent: true));
                break;
            case TailnetPhase.NeedsApproval:
                panel.Children.Add(Body(ServerWords.TailscaleApprove));
                panel.Children.Add(Link(ServerWords.TailscaleOpenAdmin, () => tailnet.Open(new Uri(ServerWords.TailscaleAdminConsole))));
                break;
            case TailnetPhase.Locked:
                panel.Children.Add(Body(ServerWords.TailscaleLock));
                if (card.LockCommand is { } command)
                {
                    var text = new TextBlock { Text = command, FontFamily = new FontFamily("Consolas"), IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                    var copy = new Button { Content = ServerWords.TailscaleCopy, VerticalAlignment = VerticalAlignment.Top };
                    copy.Click += (_, _) => { if (tailnet.Copy(command)) copy.Content = ServerWords.TailscaleCopied; };
                    var line = new Grid { ColumnSpacing = 8 };
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    line.Children.Add(text);
                    Grid.SetColumn(copy, 1);
                    line.Children.Add(copy);
                    panel.Children.Add(line);
                }
                break;
            default:
                Running(panel, card, tailnet);
                break;
        }
    }

    private void Running(StackPanel panel, TailnetCard card, TailnetScreenActions tailnet)
    {
        var rows = new Grid { ColumnSpacing = 24, RowSpacing = 6 };
        rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Row(string name, string? value, UIElement? below = null)
        {
            if (value is null) return;
            var at = rows.RowDefinitions.Count;
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = Body(name);
            Grid.SetRow(label, at);
            rows.Children.Add(label);
            var said = new StackPanel { Spacing = 2 };
            said.Children.Add(Description(value));
            if (below is not null) said.Children.Add(below);
            Grid.SetRow(said, at);
            Grid.SetColumn(said, 1);
            rows.Children.Add(said);
        }
        Row(ServerWords.TailscaleAccount, card.Status?.User);
        Row(ServerWords.TailscaleThisPc, card.Status?.Name);
        Row(ServerWords.TailscaleConnection, card.Connection);
        Row(ServerWords.TailscaleStaySignedIn, card.StaySignedIn(System.Globalization.CultureInfo.CurrentCulture),
            card.ExpiryDate is not null && card.MachinePage is { } machine ? TurnOffExpiry(() => tailnet.Open(machine)) : null);
        panel.Children.Add(rows);
        if (card.ServerSaved)
        {
            switch (card.Find)
            {
                case TailnetFind.Looking:
                    panel.Children.Add(Waiting(ServerWords.TailscaleLooking));
                    break;
                case TailnetFind.Found when card.FoundName is { } name:
                    panel.Children.Add(Description(ServerWords.TailscaleFound(name)));
                    break;
                case TailnetFind.NotFound:
                    panel.Children.Add(Body(ServerWords.TailscaleNotFound));
                    panel.Children.Add(Link(ServerWords.TailscaleLookAgain, tailnet.FindAgain));
                    break;
                default:
                    panel.Children.Add(Link(ServerWords.TailscaleFindAgain, tailnet.FindAgain));
                    break;
            }
        }
        if (card.OtherAccount is { } other) panel.Children.Add(Body(other));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(Act(ServerWords.TailscaleUseAnother, tailnet.UseAnother));
        buttons.Children.Add(Act(ServerWords.TailscaleSignOut, tailnet.SignOut));
        panel.Children.Add(buttons);
    }

    private static Button Act(string text, Action act, bool accent = false)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        if (accent) button.Style = ThemeResources.Style("AccentButtonStyle");
        button.Click += (_, _) => act();
        return button;
    }

    // The link to this PC in Tailscale's admin console, and what to choose there, drawn as the console draws it.
    private static StackPanel TurnOffExpiry(Action open)
    {
        var both = new StackPanel { Spacing = 6 };
        both.Children.Add(Link(ServerWords.TailscaleOpenMachine, open));
        both.Children.Add(TailscaleConsoleHint.Create(12));
        return both;
    }

    private static HyperlinkButton Link(string text, Action act)
    {
        var link = new HyperlinkButton { Content = text, Padding = new Thickness(0) };
        link.Click += (_, _) => act();
        return link;
    }

    private static StackPanel Waiting(string text)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        line.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16 });
        var words = Body(text);
        words.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Polite);
        line.Children.Add(words);
        return line;
    }

    // ---- No server is named ----

    // Ask to join by default; a pairing code behind a link. Either stays on the screen until it has connected, saying what went wrong in place. While a request waits, the fields
    // give way to the code to match; Cancel, or leaving the screen, stops asking.
    private UIElement NotSetUp(bool newCopy)
    {
        var content = new StackPanel { Spacing = 12 };
        var address = Field(ServerWords.AddressHeader, ServerWords.AddressHint);
        var codeNote = Description(ServerWords.CodeNote);
        var fingerprint = Field(ServerWords.FingerprintHeader, "");
        var code = Field(ServerWords.CodeHeader, "");
        var codeFields = new StackPanel { Spacing = 12, Visibility = Visibility.Collapsed };
        codeFields.Children.Add(codeNote); codeFields.Children.Add(fingerprint); codeFields.Children.Add(code);
        var switcher = new HyperlinkButton { Content = ServerWords.UseCode, Padding = new Thickness(0) };
        var said = Said();
        // In a new copy this is the less likely way, under the expander's own words: no introduction of its own, and Connect isn't the accent button.
        var primary = new Button { Content = ServerWords.AskToJoin, HorizontalAlignment = HorizontalAlignment.Left };
        if (!newCopy) primary.Style = ThemeResources.Style("AccentButtonStyle");
        var fields = new StackPanel { Spacing = 12 };
        if (!newCopy) fields.Children.Add(Body(ServerWords.NotSetUp));
        fields.Children.Add(address); fields.Children.Add(codeFields); fields.Children.Add(switcher); fields.Children.Add(said); fields.Children.Add(primary);
        fields.Children.Add(Description(newCopy ? ServerWords.NotSetUpNewCopyNote : ServerWords.NotSetUpNote));

        // What shows while a request waits: a ring until the code is known, then the code to match.
        var ring = new ProgressRing { IsActive = true, Width = 18, Height = 18 };
        var waitingTitle = new TextBlock { Text = ServerWords.Asking, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        heading.Children.Add(ring); heading.Children.Add(waitingTitle);
        var matchCode = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 30, CharacterSpacing = 150, IsTextSelectionEnabled = true, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetLiveSetting(matchCode, AutomationLiveSetting.Polite);
        var match = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        // The browser opens by itself once the request is on the server; this is for a window closed since.
        var openJoinPage = new HyperlinkButton { Content = ServerWords.OpenJoinPage, Padding = new Thickness(0) };
        openJoinPage.Click += (_, _) => actions.OpenJoinPage(address.Text);
        var waitingBody = Body(ServerWords.WaitingBody);
        match.Children.Add(waitingBody); match.Children.Add(matchCode); match.Children.Add(openJoinPage); match.Children.Add(Description(ServerWords.WaitingNote));
        // Once approved: the finish code the server's owner sees, typed here (protocol 22), with a word when the last one did not match.
        var finishBox = new TextBox
        {
            Header = ServerWords.FinishHeader, MaxLength = 12, CharacterCasing = CharacterCasing.Upper, FontFamily = new FontFamily("Consolas"), FontSize = 20,
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 200, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        };
        var finishWrong = Body(ServerWords.FinishWrong);
        finishWrong.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(finishWrong, AutomationLiveSetting.Assertive);
        var finishButton = new Button { Content = ServerWords.FinishButton, Style = ThemeResources.Style("AccentButtonStyle") };
        var finish = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        finish.Children.Add(Body(ServerWords.FinishBody)); finish.Children.Add(finishBox); finish.Children.Add(finishWrong); finish.Children.Add(finishButton);
        finish.Children.Add(Description(ServerWords.FinishNote));
        var cancel = new Button { Content = ServerWords.Cancel, HorizontalAlignment = HorizontalAlignment.Left };
        var waiting = new StackPanel { Spacing = 12, Visibility = Visibility.Collapsed };
        waiting.Children.Add(heading); waiting.Children.Add(match); waiting.Children.Add(finish); waiting.Children.Add(cancel);
        content.Children.Add(fields); content.Children.Add(waiting);

        var usingCode = false;
        void UseCode(bool on)
        {
            usingCode = on;
            codeFields.Visibility = usingCode ? Visibility.Visible : Visibility.Collapsed;
            switcher.Content = usingCode ? ServerWords.UseJoin : ServerWords.UseCode;
            primary.Content = usingCode ? ServerWords.Connect : ServerWords.AskToJoin;
            said.Visibility = Visibility.Collapsed;
        }
        switcher.Click += (_, _) => UseCode(!usingCode);
        // The line from the server's Add a PC (or a phone's join link) pasted into the address fills in all three, and the screen connects with the code.
        string? pastedAddress = null;
        address.TextChanged += (_, _) =>
        {
            if (ServerSetup.Pasted(address.Text) is not { } pasted)
            {
                // Typed over: what the link said about the server's Tailscale no longer goes with this address.
                if (pastedAddress is not null && !string.Equals(address.Text.Trim(), pastedAddress, StringComparison.OrdinalIgnoreCase))
                {
                    pastedAddress = null;
                    actions.Pasted?.Invoke(null);
                }
                return;
            }
            pastedAddress = pasted.Address;
            actions.Pasted?.Invoke(pasted);
            address.Text = pasted.Address;
            address.SelectionStart = address.Text.Length;
            fingerprint.Text = pasted.Fingerprint;
            code.Text = pasted.Code;
            UseCode(true);
            codeNote.Text = ServerWords.PastedNote;
        };
        CancellationTokenSource? asking = null;
        TaskCompletionSource<string?>? typing = null;
        void Finished() => typing?.TrySetResult(finishBox.Text);
        // A pasted code is whole, so it goes by itself; one being typed waits for Finish, as a slip there costs one of its three tries.
        var pasted = false;
        finishBox.Paste += (_, _) => pasted = true;
        finishBox.TextChanged += (_, _) =>
        {
            if (!pasted) return;
            pasted = false;
            if (ServerSetup.WholeFinishCode(finishBox.Text)) Finished();
        };
        finishButton.Click += (_, _) => Finished();
        OnEnter(finishBox, Finished);
        cancel.Click += (_, _) => asking?.Cancel();
        var queue = content.DispatcherQueue;
        void ShowFields()
        {
            fields.Visibility = Visibility.Visible;
            waiting.Visibility = Visibility.Collapsed;
        }
        async void Go()
        {
            if (!primary.IsEnabled) return;
            primary.IsEnabled = false;
            said.Visibility = Visibility.Collapsed;
            try
            {
                if (usingCode)
                {
                    var result = await actions.Connect(address.Text, fingerprint.Text, code.Text, leaving.Token);
                    if (result.Connected) actions.Connected();
                    else Say(said, result.Sentence);
                    return;
                }
                using var stop = asking = CancellationTokenSource.CreateLinkedTokenSource(leaving.Token);
                fields.Visibility = Visibility.Collapsed;
                waiting.Visibility = Visibility.Visible;
                match.Visibility = Visibility.Collapsed;
                ring.IsActive = true;
                waitingTitle.Text = ServerWords.Asking;
                finish.Visibility = Visibility.Collapsed;
                // Asked from whatever thread the approval came on: shown here, and answered by Finish or Enter.
                Task<string?> AskFinish(bool again, CancellationToken token)
                {
                    var asked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    queue.TryEnqueue(() =>
                    {
                        typing = asked;
                        ring.IsActive = false;
                        waitingTitle.Text = ServerWords.Approved;
                        if (elsewhereBox is { } box) box.IsExpanded = true;
                        match.Visibility = Visibility.Collapsed;
                        finish.Visibility = Visibility.Visible;
                        finishWrong.Visibility = again ? Visibility.Visible : Visibility.Collapsed;
                        finishBox.Text = "";
                        finishBox.Focus(FocusState.Programmatic);
                    });
                    return asked.Task.WaitAsync(token);
                }
                var joined = await actions.Join(address.Text, shown => queue.TryEnqueue(() =>
                {
                    matchCode.Text = shown;
                    waitingTitle.Text = ServerWords.Waiting;
                    match.Visibility = Visibility.Visible;
                    var throughTailscale = actions.JoinedThroughTailscale?.Invoke() == true;
                    waitingBody.Text = throughTailscale ? ServerWords.WaitingBodyTailscale : ServerWords.WaitingBody;
                    openJoinPage.Visibility = throughTailscale ? Visibility.Collapsed : Visibility.Visible;
                    if (!throughTailscale) actions.OpenJoinPage(address.Text);
                }), AskFinish, stop.Token);
                typing = null;
                asking = null;
                if (joined.Connected) { actions.Connected(); return; }
                ShowFields();
                if (joined.Outcome != JoinOutcome.Cancelled) Say(said, joined.Sentence);
            }
            catch (OperationCanceledException) { ShowFields(); }
            catch (Exception)
            {
                ShowFields();
                Say(said, new ConnectResult(ConnectOutcome.NotReached).Sentence);
            }
            finally { primary.IsEnabled = true; }
        }
        primary.Click += (_, _) => Go();
        OnEnter(address, Go);
        OnEnter(code, Go);
        return content;
    }

    // ---- The parts ----

    private Border Card(UIElement child) => new() { Style = (Style)styles["SettingsCard"], Child = child };

    private static Grid FieldAndButton(TextBox box, Button button)
    {
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(box);
        Grid.SetColumn(button, 1);
        line.Children.Add(button);
        return line;
    }

    private static void OnEnter(TextBox box, Action act) =>
        box.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; act(); } };

    private static TextBox Field(string header, string hint) =>
        new() { Header = header, PlaceholderText = hint, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };

    private TextBlock Label(string text) => new() { Text = text, Style = (Style)styles["SettingsLabel"] };

    private TextBlock Description(string text) => new() { Text = text, Style = (Style)styles["SettingsDescription"] };

    private static TextBlock Body(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private TextBlock Said()
    {
        var said = Description("");
        said.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(said, AutomationLiveSetting.Assertive);
        return said;
    }

    private static void Say(TextBlock said, string sentence)
    {
        said.Text = sentence;
        said.Visibility = Visibility.Visible;
    }
}
