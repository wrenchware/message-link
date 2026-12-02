using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    private void InitializeComposeTransport()
    {
        History.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(History.ExpectedTransport) or nameof(History.SelectedMember) or nameof(History.HasMembers) or nameof(History.IsMerged) or nameof(History.SendChat)) UpdateComposeTransport(); };
        History.Members.CollectionChanged += (_, _) => UpdateComposeTransport();
        Composer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Composer.IsLive) or nameof(Composer.HasConversation) or nameof(Composer.Text) or nameof(Composer.CanChooseRoute)) UpdateComposeTransport();
            if (e.PropertyName is nameof(Composer.Text) or nameof(Composer.HasReply) or nameof(Composer.IsReady)) ScheduleRouteRefresh();
        };
        Transfers.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Transfers.HasPhoto) or nameof(Transfers.HasPhotoDrafts)) UpdateComposeTransport();
            if (e.PropertyName == nameof(Transfers.HasPhotoDrafts)) ScheduleRouteRefresh();
        };
        UpdateComposeTransport();
    }
    private bool routeRefreshQueued;
    private void ScheduleRouteRefresh()
    {
        if (closed || routeRefreshQueued || !History.IsMerged || !Composer.IsReady || Composer.Text.Length > 0 || Composer.IsEditing || Composer.HasReply || Transfers.HasPhotoDrafts) return;
        routeRefreshQueued = DispatcherQueue.TryEnqueue(() =>
        {
            routeRefreshQueued = false;
            if (!closed) History.RefreshAutomaticSendRoute();
        });
    }
    // Text-only route hint. The composer keeps its normal surface; message bubbles carry transport colors.
    private void UpdateComposeTransport()
    {
        if (closed) return;
        var label = ComposeTransport.Label(History.ExpectedTransport, Transfers.HasPhoto, phoneLink.LabelConnected);
        composeRouteFamily = ComposeTransport.BubbleFamily(label);
        // A linked conversation sends through one member at a time; BubbleColours.Sending decides which network speaks.
        composeNetworks = (History.SendChat?.Network, History.CurrentChat?.Network);
        UpdateSendButton();
        ComposeBox.PlaceholderText = ComposeTransport.Placeholder(label, Transfers.HasPhoto);
        ComposeTransportLabel.Text = label;
        // The placeholder already names the route; the small label keeps it visible while typing.
        ComposeTransportLabel.Visibility = label.Length == 0 || string.IsNullOrEmpty(Composer.Text) ? Visibility.Collapsed : Visibility.Visible;
        // A merged conversation picks its route from the newest incoming message, so until its first render there is
        // no route to name. The label stays empty rather than saying "Message" and then changing.
        if (History.IsMerged && !History.HasMembers) { ComposeBox.PlaceholderText = ""; ComposeTransportLabel.Visibility = Visibility.Collapsed; }
        else if (History.HasMembers)
        {
            // "Google Voice · (202) 555-0182" when another route is Google Voice too, so the next text's number is named.
            ComposeBox.PlaceholderText = History.SelectedMember is { } member
                ? ComposeTransport.Placeholder(member, History.Members, label, Transfers.HasPhoto) : "Choose a sending service";
            ComposeTransportLabel.Visibility = Visibility.Collapsed;
        }
        // A merged conversation's picker also offers "Always send with <service> to <name>".
        ServicePicker.Update(History.Members, History.SelectedMember?.Id, Composer.CanChooseRoute, History.IsMerged ? History.Title : null);
        var hint = label.Length == 0 ? "" : $"Expected: {label}. Your phone may change the delivery method or convert long texts to MMS.";
        ToolTipService.SetToolTip(ComposeTransportLabel, label.Length == 0 ? null : hint);
        // The keys live here rather than on the box: the pointer rests over the box, so a tooltip there would show on every
        // pause. The button is only shown with something to send, and hovering it is deliberate.
        var keys = sendLaterMenu is null ? "Send (Enter)" : "Send (Enter) · Right-click to send later";
        ToolTipService.SetToolTip(ComposerSend, hint.Length == 0 ? keys : $"{keys}\n{hint}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ComposerSend, label.Length == 0 ? "Send" : $"Send message · expected {label}");
        ApplyEditingComposer();
    }
}
