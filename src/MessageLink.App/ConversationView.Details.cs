using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    public event EventHandler<string>? DetailsActionRequested;
    private SplitView? detailsSplit;
    private ConversationDetailsPane? detailsBody;

    private void InitializeDetailsPane()
    {
        var original = (UIElement)Content;
        Content = null;
        detailsSplit = new SplitView
        {
            Content = original, PanePlacement = SplitViewPanePlacement.Right,
            DisplayMode = SplitViewDisplayMode.Overlay, OpenPaneLength = 300,
            PaneBackground = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        Content = detailsSplit;
        detailsSplit.PaneOpening += (_, _) => RefreshDetails();
        SizeChanged += (_, args) => detailsSplit.DisplayMode = args.NewSize.Width >= 820 ? SplitViewDisplayMode.Inline : SplitViewDisplayMode.Overlay;
        ConversationTitle.Tapped += (_, _) => ToggleDetails();
        ToolTipService.SetToolTip(ConversationTitle, "Open conversation details");
        var refresh = OwnTimer((_, _) => { if (detailsSplit.IsPaneOpen) RefreshDetails(); }, TimeSpan.FromMilliseconds(120));
        void Schedule() { if (detailsSplit.IsPaneOpen) { refresh.Stop(); refresh.Start(); } }
        System.Collections.Specialized.NotifyCollectionChangedEventHandler changed = (_, _) => Schedule();
        History.Messages.CollectionChanged += changed;
        EventHandler<string?> active = (_, _) =>
        {
            if (!History.HasConversation) detailsSplit.IsPaneOpen = false;
            else Schedule();
        };
        History.ActiveChatChanged += active;
        System.ComponentModel.PropertyChangedEventHandler identities = (_, args) =>
        {
            if (args.PropertyName != nameof(History.Accounts)) return;
            if (!History.HasConversation) detailsSplit.IsPaneOpen = false;
            else if (detailsSplit.IsPaneOpen && History.CurrentChat is { } chat) detailsBody?.UpdateIdentity(chat, History.Accounts);
            CloseStaleIdentityMenu();
        };
        History.PropertyChanged += identities;
        cleanup.Add(() => { History.Messages.CollectionChanged -= changed; History.ActiveChatChanged -= active; History.PropertyChanged -= identities; });
    }

    public void ToggleDetails()
    {
        if (History.HasConversation && detailsSplit is not null) detailsSplit.IsPaneOpen = !detailsSplit.IsPaneOpen;
    }

    private void RefreshDetails()
    {
        if (History.CurrentChat is not { } chat) return;
        if (detailsBody is null)
        {
            detailsBody = new ConversationDetailsPane();
            detailsBody.CloseRequested += (_, _) => detailsSplit!.IsPaneOpen = false;
            detailsBody.ActionRequested += (_, action) => DetailsActionRequested?.Invoke(this, action);
            detailsBody.CopyRequested += (_, value) => CopyIdentityValue(value);
            detailsSplit!.Pane = detailsBody;
        }
        // "Also on <service>": the merge picker's own suggestions for this person, kept to services the merge does not have and
        // conversations active lately. Worked out from the loaded list only; choosing one opens the Add dialog.
        var alsoOn = History.AlsoOn(chats.Inbox.AllLoadedChats, DateTimeOffset.UtcNow)
            .Select(s => new ConversationDetailsPane.AlsoOnRow(s.Chat.Id, History.ServiceRoute(s.Chat), MergeSuggestions.Reason(s.Kind) + " · " + s.Chat.Title))
            .ToArray();
        detailsBody.Update(chat, History.Accounts, History.Messages.Select(row => row.Message).ToArray(), alsoOn);
    }
}
