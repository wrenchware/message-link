using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;
using Windows.System;

namespace MessageLink.App;

// Send's change-of-service card in a merged conversation. When the next message would leave by another service than the last
// one sent here, or once per "Always use" pin when the person last wrote by another service, the first Send (Enter, the button, Send later's time) shows
// this card in the reply bar's place instead of sending. Its Send (or Enter) sends what the composer holds then; Cancel (or Esc) leaves it all there.
// Whether to ask is RouteConfirmation's; this only shows the card and carries the answer back. No animation and no popup: it is part of the composer.
public sealed partial class ConversationView
{
    private RouteAsk? routeAsk;
    // What Send was asked to do: send now, or keep for a time. Run once confirmed, against what the composer holds then.
    private (Func<Task> Send, Func<bool> WillGo)? routeAskSend;
    // Counts the cards shown: a confirmation still waiting on its pin write when another card has come since answers nothing.
    private int routeAskTurn;
    // The card's Send wears the route's send colour in every state; these brushes are its style's, recoloured as the route changes.
    private readonly SolidColorBrush routeAskFill = new(), routeAskFillOver = new(), routeAskFillPressed = new(), routeAskInk = new(), routeAskInkPressed = new();
    private bool RouteAskOpen => routeAsk is not null;
#if DEBUG
    internal RouteAsk? ProbeRouteAsk => routeAsk;
    internal FrameworkElement ProbeRouteAskCard { get { EnsureRouteAskCard(); return RouteAskCard; } }
    internal CheckBox ProbeRouteAskKeep { get { EnsureRouteAskCard(); return RouteAskKeep; } }
    internal Task ProbeConfirmRouteAskAsync() => ConfirmRouteAskAsync();
    internal void ProbeCancelRouteAsk() => CancelRouteAsk("probe");
    internal bool ProbeAskRoute(Func<Task> send) => AsksRouteFirst(send, () => true);
#endif

    private bool routeAskCardLoaded;
    private void EnsureRouteAskCard()
    {
        if (routeAskCardLoaded) return;
        routeAskCardLoaded = true;
        _ = FindName(nameof(RouteAskCard));
        // Lightweight styling of its accent style, set before the button's template first applies; high contrast keeps the system's own accent button.
        if (!accessibility.HighContrast)
        {
            var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            foreach (var (key, brush) in new (string, Brush)[]
            {
                ("AccentButtonBackground", routeAskFill), ("AccentButtonBackgroundPointerOver", routeAskFillOver), ("AccentButtonBackgroundPressed", routeAskFillPressed),
                ("AccentButtonForeground", routeAskInk), ("AccentButtonForegroundPointerOver", routeAskInk), ("AccentButtonForegroundPressed", routeAskInkPressed),
                ("AccentButtonBorderBrush", transparent), ("AccentButtonBorderBrushPointerOver", transparent), ("AccentButtonBorderBrushPressed", transparent),
            }) RouteAskSend.Resources[key] = brush;
        }
    }

    private void InitializeRouteAsk()
    {
        // What the card asked about has changed under it: it goes, and the next Send asks afresh.
        Composer.PropertyChanged += (_, e) =>
        {
            if (!RouteAskOpen) return;
            if (Composer.HasReply || Composer.IsEditing) CloseRouteAsk("changed");
            else if (e.PropertyName == nameof(Composer.Text) && string.IsNullOrWhiteSpace(Composer.Text) && !Transfers.HasPhoto) CloseRouteAsk("emptied");
        };
        Transfers.PropertyChanged += (_, e) =>
        {
            if (RouteAskOpen && e.PropertyName == nameof(Transfers.HasPhoto) && !Transfers.HasPhoto && string.IsNullOrWhiteSpace(Composer.Text)) CloseRouteAsk("emptied");
        };
        // Esc anywhere in the composer: the card's buttons, the box (whose own key handling takes it first), Send beside it.
        ComposerArea.KeyDown += RouteAsk_KeyDown;
        History.SendChatChanged += RouteAsk_SendChatChanged;
        History.ActiveChatChanged += RouteAsk_ActiveChatChanged;
        ActualThemeChanged += RouteAsk_ThemeChanged;
        OnClose(() =>
        {
            ComposerArea.KeyDown -= RouteAsk_KeyDown;
            History.SendChatChanged -= RouteAsk_SendChatChanged;
            History.ActiveChatChanged -= RouteAsk_ActiveChatChanged;
            ActualThemeChanged -= RouteAsk_ThemeChanged;
            routeAsk = null; routeAskSend = null;
        });
    }

    private void RouteAsk_SendChatChanged(object? sender, string? id) { if (routeAsk is { } ask && ask.Route.Id != id) CloseRouteAsk("route"); }
    private void RouteAsk_ActiveChatChanged(object? sender, string? id) { if (RouteAskOpen) CloseRouteAsk("left"); }
    private void RouteAsk_ThemeChanged(FrameworkElement sender, object args) { if (routeAsk is { } ask) FillRouteAsk(ask); }

    // True when the card took the send, which then goes only once confirmed. Asked before anything leaves the composer. willGo: whether the
    // send would go rather than be declined (too long, nothing ready), so a reminder is marked seen only when its message leaves.
    private bool AsksRouteFirst(Func<Task> send, Func<bool> willGo)
    {
        if (closed) return false;
        if (History.AskBeforeSend(Composer.HasReply, ComposeTransportLabel.Text ?? "", RouteReminders.Seen) is not { } ask) return false;
        routeAsk = ask; routeAskSend = (send, willGo); routeAskTurn++;
        EnsureRouteAskCard();
        FillRouteAsk(ask);
        RouteAskKeep.IsChecked = false;
        RouteAskCard.Visibility = Visibility.Visible;
        AppLog.Write($"route ask shown kind={(ask.Kind == RouteAskKind.Change ? "change" : "pin-reminder")}");
        // Said once as it appears; the text stays where it was, so Enter confirms and Esc goes back.
        var peer = FrameworkElementAutomationPeer.FromElement(ComposeBox) ?? FrameworkElementAutomationPeer.CreatePeerForElement(ComposeBox);
        peer?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent,
            ask.Spoken(History.Title) + " Enter to send, Esc to cancel.", "RouteAsk");
        return true;
    }

    private void FillRouteAsk(RouteAsk ask)
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var contrast = accessibility.HighContrast;
        Words(RouteAskTitle, ask.Title, false);
        Words(RouteAskLine, ask.Line(History.Title), true);
        RouteAskKeepText.Text = ask.KeepWords(History.Title);
        RouteAskKeep.Visibility = ask.Kind == RouteAskKind.Change ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(RouteAskKeep, ask.KeepWords(History.Title));
        AutomationProperties.SetName(RouteAskCard, ask.Spoken(History.Title));
        AutomationProperties.SetName(RouteAskSend, "Send with " + ask.RouteName);
        // The colour Send has for this route now (UpdateSendButton); none in high contrast, where the system's accent button stays.
        if (sendColors is { } colors)
        {
            routeAskFill.Color = colors.Fill;
            routeAskFillOver.Color = colors.Fill with { A = 0xE6 };
            routeAskFillPressed.Color = colors.Fill with { A = 0xCC };
            // Words, not a glyph: the bubbles' own text ink on this fill, which reads where Send's white arrow would not (Messenger's pale blue).
            var ink = BubblePalette.Ink(colors.Fill);
            routeAskInk.Color = ink;
            routeAskInkPressed.Color = ink with { A = 0xCC };
        }

        void Words(TextBlock block, IReadOnlyList<RouteAskWords> words, bool strong)
        {
            block.Inlines.Clear();
            foreach (var word in words)
            {
                var run = new Run { Text = word.Text };
                if (word.Network is not null)
                {
                    if (!contrast) run.Foreground = new SolidColorBrush(BubblePalette.CardTagInk(word.Network, word.Transport, dark));
                    if (strong) run.FontWeight = FontWeights.SemiBold;
                }
                block.Inlines.Add(run);
            }
        }
    }

    private async Task ConfirmRouteAskAsync()
    {
        if (closed || routeAsk is not { } ask || routeAskSend is not { } held) return;
        var turn = routeAskTurn;
        var keep = ask.Kind == RouteAskKind.Change && RouteAskKeep.IsChecked == true;
        CloseRouteAsk("send", keep);
        // A pin made here is a pin like any other: if the person's last message came by another service, its reminder says so once.
        if (keep) { await History.SetRoutePinnedAsync(ask.Route, true); await sendSelection; }
        // While the pin was written the route may have moved, or an edit or a reply begun: what was asked about is gone, and nothing goes.
        if (closed || turn != routeAskTurn || History.SendChatId != ask.Route.Id || Composer.IsEditing || Composer.HasReply) return;
        if (ask.ReminderKey is { } seen && held.WillGo()) RouteReminders.MarkSeen(seen);
        await held.Send();
        if (!closed) ComposeBox.Focus(FocusState.Programmatic);
    }

    private void CancelRouteAsk(string how)
    {
        if (!RouteAskOpen) return;
        CloseRouteAsk(how);
        ComposeBox.Focus(FocusState.Programmatic);
    }

    private void CloseRouteAsk(string how, bool keep = false)
    {
        if (routeAsk is null) return;
        routeAsk = null; routeAskSend = null;
        if (RouteAskCard is not null) RouteAskCard.Visibility = Visibility.Collapsed;
        AppLog.Write($"route ask closed how={how}" + (keep ? " keep=true" : ""));
    }

    private async void RouteAskSend_Click(object sender, RoutedEventArgs e)
    {
        try { await ConfirmRouteAskAsync(); }
        catch (Exception failure) { AppLog.Write($"route ask send failed type={failure.GetType().Name}"); }
    }

    private void RouteAskCancel_Click(object sender, RoutedEventArgs e) => CancelRouteAsk("cancel");

    // Esc with the focus on the card or on Send beside the box goes back to the text, as it does from the message box.
    private void RouteAsk_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || !RouteAskOpen) return;
        e.Handled = true;
        CancelRouteAsk("escape");
    }
}
