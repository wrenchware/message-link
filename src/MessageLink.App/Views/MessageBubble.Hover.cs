using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

public sealed partial class MessageBubble
{
    private bool pointerOver, keyboardWithin, flyoutOpen, checkingActions, watchingToolbarLayout;
    private static WeakReference<MessageBubble>? hoveredMessage;
    public static void TrackPointer(PointerRoutedEventArgs args)
    {
        if (hoveredMessage is null || !hoveredMessage.TryGetTarget(out var row) || !row.IsLoaded) return;
        var point=args.GetCurrentPoint(row.MessageRoot).Position;
        if (point.X>=0 && point.Y>=0 && point.X<row.MessageRoot.ActualWidth && point.Y<row.MessageRoot.ActualHeight) return;
        row.pointerOver=false; row.keyboardWithin=row.HasKeyboardFocus(); row.SetToolbarVisibility();
        hoveredMessage=null;
    }
    private async void ActionAvailabilityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if(args.PropertyName==nameof(MessageActionsViewModel.IsLive) && IsLoaded && (pointerOver || keyboardWithin) &&
            App.Ports.MessageActions.IsLive) await RefreshQuickActionsAsync();
    }
    private void MessageContent_LayoutUpdated(object? sender, object args)
    {
        // LayoutUpdated fires for unrelated layout (including every composer edit), in every loaded row.
        // Hidden toolbars need no placement work; SetToolbarVisibility positions them before revealing them.
        if (!IsLoaded || !(pointerOver || keyboardWithin || flyoutOpen)) return;
        // The toolbar sits beside what the message is: centred on its photo or photo set when it has one, otherwise on
        // its text bubble. A link preview is one card with its bubble as the header, so it centres on both together.
        var media = Images.Visibility == Visibility.Visible && Images.ActualHeight > 0;
        var text = Bubble.Visibility == Visibility.Visible && Bubble.ActualHeight > 0;
        var linkCard = media && Images.Children.Count == 1 && Images.Children[0] is AttachmentImage { IsLinkCard: true };
        // A message that is only a file or a recording centres on that card.
        var files = AttachmentActions.Visibility == Visibility.Visible && AttachmentActions.ActualHeight > 0;
        FrameworkElement? first = media && !(linkCard && text) ? Images : text ? Bubble : files ? AttachmentActions : null;
        FrameworkElement? last = media ? Images : first;
        if (first is null || last is null) return;
        var top = MessageToolbarLayout.Top(MessageBodyContent, first, last);
        // Positioning is drawing, not row height. A hidden toolbar would otherwise keep a tall photo's top margin when
        // its container is reused for short text, reserving blank space until hovering positions it again.
        if (Math.Abs(HoverOffset.Y - top) > .5) HoverOffset.Y = top;
    }
    // Photos this message can save now, in order: one photo, or every photo of a grouped set. Link previews and video
    // stills are not photos to save, and a provider that cannot fetch originals right now offers nothing.
    private MessageLink.Core.Messaging.MessageAttachment[] SaveablePhotos()
    {
        if (DataContext is not MessageItemViewModel { Message.IsDeleted: false, Message.IsHidden: false, IsPhotoGroupMember: false } row) return [];
        var messages = row.PhotoGroupMessages.Count > 1 ? row.PhotoGroupMessages : [row.Message];
        if (messages.All(message => message.Attachments.Count == 0)) return [];
        var attachments = App.Ports.Attachments;
        return messages.SelectMany(message => message.Attachments)
            .Where(MessageLink.Presentation.Services.PhotoPresentation.IsPhoto).Where(photo => photo.Link is null)
            .Where(attachments.CanSave).ToArray();
    }
    private void UpdateQuickSave()
    {
        var count = SaveablePhotos().Length;
        QuickSave.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var label = count > 1 ? $"Save {count} photos" : "Save photo";
        ToolTipService.SetToolTip(QuickSave, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(QuickSave, label);
    }
    private async void QuickSave_Click(object sender, RoutedEventArgs args)
    {
        var photos = SaveablePhotos();
        if (photos.Length == 0) return;
        var transfers = App.Ports.AttachmentsFor(XamlRoot);
        QuickSave.IsEnabled = false;
        try
        {
            if (photos.Length == 1) await transfers.SaveAsync(photos[0]);
            else await transfers.SavePhotosAsync(photos);
        }
        finally { QuickSave.IsEnabled = true; }
    }
    private void Message_BringIntoViewRequested(UIElement sender, BringIntoViewRequestedEventArgs args)
    {
        // Pointer/flyout focus restoration must not reposition a tall photo just to reveal its toolbar.
        // Keyboard navigation retains the native bring-into-view behavior.
        if (XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is Control control && control.FocusState != FocusState.Keyboard)
            args.Handled = true;
    }
    // The receipt's words giving way to the next for the same message (Sent, Delivered, Read) cross-fade, as the icon and the
    // phone's receipt do. Another message's words, the first ones, and the same ones again (every hover) go in at once.
    private MessageItemViewModel? receiptRow;
    private int receiptChanges;
    private void ShowReceiptWords(MessageItemViewModel row, string words)
    {
        var before = MessageReceipt.Text;
        var sameRow = ReferenceEquals(row, receiptRow);
        receiptRow = row;
        MessageReceipt.Text = words;
        if (!sameRow) { receiptChanges++; MessageReceiptLeaving.Visibility = Visibility.Collapsed; }
        if (!sameRow || !IsLoaded || MessageReceipt.Visibility != Visibility.Visible || before.Length == 0 || words.Length == 0 || words == before) return;
        var change = ++receiptChanges;
        MessageReceiptLeaving.Text = before;
        MessageReceiptLeaving.Visibility = Visibility.Visible;
        Motion.CrossFade(MessageReceiptLeaving, 0, () => { if (change == receiptChanges) MessageReceiptLeaving.Visibility = Visibility.Collapsed; }, MessageReceipt);
    }

    // The toolbar's buttons, made the first time this row is hovered or focused, in the room HoverButtonsRoom held for them.
    private void EnsureHoverButtons()
    {
        if (HoverButtons is not null) return;
        FindName(nameof(HoverButtons));
        HoverButtonsRoom.Visibility = Visibility.Collapsed;
        ShowReplyAndReact(replyAndReact);
    }
    // Hermes takes no reply or reaction (the server refuses both), so its messages offer neither; until the buttons are made,
    // their room is held at the width they will take.
    private bool replyAndReact = true;
    private void ShowReplyAndReact(bool shown)
    {
        replyAndReact = shown;
        HoverButtonsRoom.Width = shown ? 90 : 30;
        if (HoverButtons is null) return;
        QuickReply.Visibility = QuickReact.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    }
    // Keyboard focus can reach the row through its container before anything in it: the buttons are made then, so Tab finds them.
    private ListViewItem? focusContainer;
    private void WatchContainerFocus()
    {
        var container = RowContainer();
        if (ReferenceEquals(container, focusContainer)) return;
        if (focusContainer is not null) focusContainer.GotFocus -= Container_GotFocus;
        focusContainer = container;
        if (container is not null) container.GotFocus += Container_GotFocus;
    }
    private void Container_GotFocus(object sender, RoutedEventArgs args) => EnsureHoverButtons();

    private void SetToolbarVisibility()
    {
        var reveal=pointerOver || keyboardWithin || flyoutOpen;
        var watch = reveal && IsLoaded;
        if (watch != watchingToolbarLayout)
        {
            watchingToolbarLayout = watch;
            if (watch) MessageContent.LayoutUpdated += MessageContent_LayoutUpdated;
            else MessageContent.LayoutUpdated -= MessageContent_LayoutUpdated;
        }
        // Decided as the toolbar appears, so Save follows whether the provider can fetch originals right now.
        if(reveal) { EnsureHoverButtons(); UpdateQuickSave(); MessageContent_LayoutUpdated(this, EventArgs.Empty); }
        HoverActions.Opacity=reveal?1:0;
        HoverActions.IsHitTestVisible=reveal;
        if(DataContext is MessageItemViewModel row)
        {
            // Receipts as words (the default) or icons; "Edited" stays a word beside the icon.
            var receiptsAsText=MessageLink.App.Services.AppPreferences.ReceiptsAsText;
            // An attention state such as "Not confirmed yet" also shows its words, since its icon matches an ordinary send.
            ShowReceiptWords(row, receiptsAsText?row.Status:string.Join(" · ",new[]{row.IsEdited?"Edited":"",row.AttentionText}.Where(s=>s.Length>0)));
            // A refused send keeps its red alert beside its words in either mode, so it reads as an error at a glance.
            MessageReceiptIcon.Visibility=(!receiptsAsText || row.IsNotSent) && row.ShowReceipt && row.ReceiptStage.Length>0?Visibility.Visible:Visibility.Collapsed;
            ShowNotSent(row);
            // Hover time for every message whose own time is not already drawn above it (a name alone does not say when).
            HoverTime.Visibility=row.ShowTime?Visibility.Collapsed:Visibility.Visible;
            // A refused send says "Not sent" in red beside its actions instead (ShowNotSent).
            MessageReceipt.Visibility=row.ShowReceipt && !row.IsNotSent && MessageReceipt.Text.Length>0?Visibility.Visible:Visibility.Collapsed;
            MessageReceiptHost.Visibility=MessageReceipt.Visibility;
            if(UndoSend is not null) UndoSend.Visibility=row.IsHeld?Visibility.Visible:Visibility.Collapsed;
            if(ScheduledActions is not null) ScheduledActions.Visibility=row.IsScheduled?Visibility.Visible:Visibility.Collapsed;
            MessageMetadata.Visibility=MessageReceipt.Visibility==Visibility.Visible || MessageReceiptIcon.Visibility==Visibility.Visible || row.IsHeld || row.IsScheduled || row.IsNotSent?Visibility.Visible:Visibility.Collapsed;
            // Only for the receipt row: reactions hang on the message's corner instead (MessageBubble.Reactions).
            MessageFooter.Visibility=MessageMetadata.Visibility==Visibility.Visible?Visibility.Visible:Visibility.Collapsed;
            // The lock comes and goes with the toolbar instead of waiting in a tooltip: beside the receipt when
            // the newest message has one, else by the toolbar's time. Neither takes room it did not already have.
            var footerLock=row.ShowLock && MessageMetadata.Visibility==Visibility.Visible;
            FooterLock.Visibility=footerLock?Visibility.Visible:Visibility.Collapsed;
            FooterLock.Opacity=reveal?1:0; FooterLock.IsHitTestVisible=reveal;
            if(footerLock) PlaceFooterLock();
            ToolbarLock.Visibility=row.ShowLock && !footerLock?Visibility.Visible:Visibility.Collapsed;
            // The time's room is held whether or not this message shows it, so a message heading its group wraps at the
            // same width as the ones under it.
            UpdateHoverTimeRoom();
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(MessageContent,
                string.Join(" · ",new[]{row.FullTime,row.Status,row.ShowLock?"End-to-end encrypted":""}.Where(s=>s.Length>0)));
            if(SystemNote is not null) ToolTipService.SetToolTip(SystemNote, row.FullTime);
        }
    }
    // Just left of the receipt, centred on it: it shares the receipt's cell and is moved by a transform, which layout ignores.
    // It keeps its own height: sized to the receipt, the 11 px lock would be clipped top and bottom by the 10 px circles.
    private void PlaceFooterLock()
    {
        FooterLockOffset.X=-(MessageMetadata.ActualWidth+5);
        FooterLockOffset.Y=MessageMetadata.ActualHeight>0 && FooterLock.ActualHeight>0?Math.Round((MessageMetadata.ActualHeight-FooterLock.ActualHeight)/2):0;
    }
    private void MessageMetadata_SizeChanged(object sender, SizeChangedEventArgs args)
    { if (FooterLock.Visibility==Visibility.Visible) PlaceFooterLock(); }
    private async void Message_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (hoveredMessage?.TryGetTarget(out var prior)==true && prior!=this) { prior.pointerOver=false; prior.SetToolbarVisibility(); }
        hoveredMessage=new(this); pointerOver = true; SetToolbarVisibility(); await RefreshQuickActionsAsync();
    }
    private void Message_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        // Child exits (image -> gap -> toolbar) are not exits from the message row.
        var point = args.GetCurrentPoint(MessageRoot).Position;
        if (point.X >= 0 && point.Y >= 0 && point.X < MessageRoot.ActualWidth && point.Y < MessageRoot.ActualHeight) return;
        pointerOver = false; SetToolbarVisibility();
    }
    private async void Message_GotFocus(object sender, RoutedEventArgs args)
    { keyboardWithin = HasKeyboardFocus(); SetToolbarVisibility(); if (keyboardWithin) await RefreshQuickActionsAsync(); }
    private void Message_LostFocus(object sender, RoutedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            keyboardWithin = HasKeyboardFocus();
            SetToolbarVisibility();
        });
    }
    private bool HasKeyboardFocus()
    {
        if (!IsLoaded || XamlRoot is null || FocusManager.GetFocusedElement(XamlRoot) is not Control { FocusState: FocusState.Keyboard } control) return false;
        for (DependencyObject? element = control; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
            if (element == this) return true;
        return false;
    }
    private async Task RefreshQuickActionsAsync()
    {
        if (checkingActions || HoverButtons is null || DataContext is not MessageItemViewModel row) return;
        checkingActions = true;
        var message = row.ActionMessage;
        // A message only this PC has (scheduled, held for Undo send, still sending) has no service actions yet, so the
        // service is not asked: for Instagram that ask is a history read, and a scheduled row sits under the pointer for hours.
        if (message.Id.StartsWith("local:", StringComparison.Ordinal)) { QuickReply.IsEnabled = false; QuickReact.IsEnabled = false; checkingActions = false; return; }
        // Let the picker acknowledge the click while its first capability read is in flight.
        QuickReact.IsEnabled = App.Ports.MessageActions.IsLive && !message.IsDeleted;
        try
        {
            var (options, _) = await App.Ports.MessageActions.GetMenuAsync(message, reuseRecent: true);
            if (!IsLoaded || !ReferenceEquals(DataContext, row) || row.ActionMessage != message) return;
            QuickReply.IsEnabled = options.CanReply;
            QuickReact.IsEnabled = options.AddReactions.Count > 0 || options.RemoveReactions.Count > 0 || options.AnyReaction;
        }
        finally { checkingActions = false; }
    }
    private async void QuickReply_Click(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MessageItemViewModel row) return;
        var message = row.ActionMessage;
        var actions = App.Ports.MessageActions;
        var (options, profile) = await actions.GetMenuAsync(message, reuseRecent: true);
        if (IsLoaded && ReferenceEquals(DataContext, row) && options.CanReply)
            await ReplyAsync(actions, message, profile);
    }
    private async void QuickReact_Click(object sender, RoutedEventArgs args)
    {
        if (flyoutOpen || DataContext is not MessageItemViewModel row) return;
        var message = row.ActionMessage;
        var actions = App.Ports.MessageActions;
        var content = new StackPanel { Spacing = 8, MinWidth = 176 };
        var loading = new ProgressRing { IsActive = true, Width = 20, Height = 20, Margin = new Thickness(12) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(loading,"Loading reactions");
        content.Children.Add(loading);
        var picker = new Flyout { Content = content };
        var dismissed = false;
        flyoutOpen = true; SetToolbarVisibility();
        picker.Closed += (_, _) => { dismissed=true; flyoutOpen = false; pointerOver = false; keyboardWithin = HasKeyboardFocus(); SetToolbarVisibility(); };
        var menu = actions.GetMenuAsync(message, reuseRecent: true);
        // Local backends fill the picker before opening, without flashing a spinner.
        var shown = !menu.IsCompletedSuccessfully;
        if (shown) picker.ShowAt(QuickReact);
        var (options, profile) = await menu;
        if (dismissed) return;
        if (!IsLoaded || !ReferenceEquals(DataContext, row) || row.ActionMessage != message) { picker.Hide(); flyoutOpen=false; SetToolbarVisibility(); return; }
        content.Children.Clear();
        void AddChoices(IEnumerable<string> keys, bool remove, bool more = false)
        {
            var grid = new Grid();
            for (var column = 0; column < 4; column++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var index = 0;
            void Place(Button tile, string label)
            {
                if (index % 4 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tile, label);
                ToolTipService.SetToolTip(tile, label);
                Grid.SetColumn(tile, index % 4); Grid.SetRow(tile, index / 4); index++;
                grid.Children.Add(tile);
            }
            foreach (var key in keys.Take(8))
            {
                var choice = ReactionTile(key);
                choice.Click += async (_, _) => { picker.Hide(); if (!remove) MarkOwnReaction(key); await actions.ReactAsync(message, key, remove, profile); };
                Place(choice, (remove ? "Remove reaction " : "React ") + key);
            }
            // Google Messages' smile+ at the end of the row: every emoji, in place of the row, in the same flyout.
            if (more)
            {
                var tile = ReactionTile(MoreReactionsGlyph());
                tile.Click += async (_, _) =>
                {
                    var every = new ReactionEmojiPicker(App.Ports.State, key => { picker.Hide(); _ = ReactWithAsync(actions, message, options, key, profile); });
                    picker.Content = every.Content;
                    every.Focus();
                    await every.LoadAsync();
                };
                Place(tile, "More reactions");
            }
            content.Children.Add(grid);
        }
        if (options.AddReactions.Count > 0 || options.AnyReaction) AddChoices(options.AddReactions, false, options.AnyReaction);
        if (options.RemoveReactions.Count > 0)
        {
            content.Children.Add(new TextBlock { Text = "Your reactions · click to remove", FontSize = 12 });
            AddChoices(options.RemoveReactions, true);
        }
        if (content.Children.Count == 0) content.Children.Add(new TextBlock { Text="Reactions are unavailable right now.", FontSize=12 });
        if (!shown) picker.ShowAt(QuickReact);
    }
    // The composer that sent it takes the words back (ComposerViewModel's Undone handler). Once the wait has ended the
    // message is on its way and this does nothing: nothing is ever taken back from the provider here.
    private void UndoSend_Click(object sender, RoutedEventArgs args)
    {
        if (DataContext is MessageItemViewModel { IsHeld: true } row) OwningView()?.History.UndoHeld(row.Message.Id);
    }
    private async void ReactionChip_Click(object sender,RoutedEventArgs args)
    {
        if(sender is not Button { DataContext: ReactionChip chip } || DataContext is not MessageItemViewModel row) return;
        var actions=App.Ports.MessageActions;
        // A set's chips combine every photo's reactions. Removing yours takes it off whichever photo holds it; adding one
        // puts it on the set's first photo, as Messenger's own client does.
        foreach(var member in row.PhotoGroupMessages.Count>1?row.PhotoGroupMessages:[row.Message])
        {
            var (memberOptions,memberProfile)=await actions.GetMenuAsync(member, reuseRecent: true);
            if(!IsLoaded || !ReferenceEquals(DataContext,row)) return;
            if(memberOptions.RemoveReactions.Contains(chip.Emoji)) { await actions.ReactAsync(member,chip.Emoji,true,memberProfile); return; }
        }
        var message=row.ActionMessage;
        var (options,profile)=await actions.GetMenuAsync(message, reuseRecent: true);
        if(!IsLoaded || !ReferenceEquals(DataContext,row)) return;
        if(options.CanAdd(chip.Emoji)) { MarkOwnReaction(chip.Emoji); await actions.ReactAsync(message,chip.Emoji,false,profile); }
    }
}
