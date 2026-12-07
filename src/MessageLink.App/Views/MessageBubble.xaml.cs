using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.ViewModels;
using MessageLink.Presentation.Services;
using Microsoft.UI.Xaml.Documents;

namespace MessageLink.App.Views;

public sealed partial class MessageBubble : UserControl
{
    private MessageItemViewModel? observed;
    private MessageLink.Core.Messaging.ChatMessage? mediaMessage;
    private string? renderedBody;
    private string? renderedCaption;
    private MessageLink.Core.Messaging.MessageAttachment[] groupedPhotos = [];
    // Which messages the set above came from, in order: a recycled row is another set, whatever its photos look like.
    private string[] groupedMessages = [];
    private int renderedMediaReloadVersion = -1;
    // The widest times this clock shows, two-digit hours in the morning and the evening (digits are all one width), so the
    // room held for the hover time fits every time of day in either 12- or 24-hour form.
    private static readonly string HoverTimeMorningSample = new DateTime(2000, 1, 1, 10, 58, 0).ToString("t");
    private static readonly string HoverTimeEveningSample = new DateTime(2000, 1, 1, 22, 58, 0).ToString("t");
    // Below this width inside the row's padding the hover time is left out, giving its room back to the message: the buttons
    // and the time together would leave a long message about 200 px.
    private const double HoverTimeRowMinimum = 360;
    private void UpdateHoverTimeRoom()
    {
        var width = MessageRoot.ActualWidth;
        var room = width <= 0 || width - MessageRoot.Padding.Left - MessageRoot.Padding.Right >= HoverTimeRowMinimum;
        var visibility = room ? Visibility.Visible : Visibility.Collapsed;
        if (HoverStamp.Visibility != visibility) HoverStamp.Visibility = visibility;
    }

    public MessageBubble()
    {
        InitializeComponent();
        // The words show the message's menu, not the text's own Select All one (Text_ContextRequested).
        foreach (var text in new[] { MessageBody, MediaCaption })
        {
            text.ContextFlyout = null;
            text.AddHandler(ContextRequestedEvent,
                new Windows.Foundation.TypedEventHandler<UIElement, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs>(Text_ContextRequested), true);
        }
        // A click on a sent bubble shows its receipt (Bubble_Tapped): heard after the words' own text selection has handled it.
        Bubble.AddHandler(TappedEvent, new Microsoft.UI.Xaml.Input.TappedEventHandler(Bubble_Tapped), true);
        HoverTimeMorning.Text = HoverTimeMorningSample;
        HoverTimeEvening.Text = HoverTimeEveningSample;
        MessageRoot.SizeChanged += (_, _) => UpdateHoverTimeRoom();
        Loaded += (_, _) => { Subscribe(true); WatchContainerFocus(); };
        DataContextChanged += (_, _) => Observe();
        // A recycled container now draws another message; the highlight belonged to the one before.
        DataContextChanged += (_, _) => { if (spotlightRow is not null && !ReferenceEquals(DataContext, spotlightRow)) StopSpotlight(); };
        Loaded += (_, _) => Observe();
        Unloaded += (_, _) =>
        {
            // A row the list moves can hear its Loaded before the Unloaded of the place it left (as ChatAvatar does):
            // taken as it comes, that Unloaded would stop the row on screen listening to its message, so its receipt
            // and reactions would stop changing.
            if (IsLoaded) return;
            // A reply being written out is shown whole: the reveal runs a frame at a time only while the row is on screen.
            FinishReveal();
            Subscribe(false);
            pointerOver = keyboardWithin = flyoutOpen = false;
            SetToolbarVisibility();
            if (observed is not null) observed.PropertyChanged -= RowChanged;
            observed = null;
            // Settings it no longer hears may change while it is out (receipts as words or icons): drawn afresh when it returns.
            renderedRevision = -1;
            if (focusContainer is not null) { focusContainer.GotFocus -= Container_GotFocus; focusContainer = null; }
        };
        ActualThemeChanged += (_, _) => { UpdateAppearance(); if (editTinted) { editTinted = false; ShowEditing(); } };
    }
    // The actions' availability, and Settings (switching between receipt icons and text updates visible messages).
    // Subscribed once however often Loaded comes, and released from the very instance subscribed to, so a Loaded with no
    // Unloaded between cannot leave a second handler holding the row, and an Unloaded that comes after the services were
    // swapped (the history probe swaps them for each scene) cannot miss the first.
    private MessageActionsViewModel? actionsSource;
    private bool preferencesSubscribed;
    private void Subscribe(bool on)
    {
        var actions = on ? App.Ports.MessageActions : null;
        if (!ReferenceEquals(actionsSource, actions))
        {
            if (actionsSource is not null) actionsSource.PropertyChanged -= ActionAvailabilityChanged;
            actionsSource = actions;
            if (actions is not null) actions.PropertyChanged += ActionAvailabilityChanged;
        }
        SubscribeEditing(on);
        if (preferencesSubscribed == on) return;
        preferencesSubscribed = on;
        if (on) MessageLink.App.Services.AppPreferences.Changed += PreferencesChanged;
        else MessageLink.App.Services.AppPreferences.Changed -= PreferencesChanged;
    }
    private void PreferencesChanged() => Render();
    // The row the bindings ({x:Bind Row.…}, refreshed by Bindings.Update in Render) read.
    public MessageItemViewModel? Row => observed;
    // The row and its change (MessageItemViewModel.Revision) drawn last: a change raises each property it moves, and a new
    // container hears both DataContextChanged and Loaded, but each is drawn once.
    private MessageItemViewModel? renderedRow;
    private int renderedRevision = -1;
    private void Observe()
    {
        var row = DataContext as MessageItemViewModel;
        if (!ReferenceEquals(row, observed))
        {
            if (observed is not null) observed.PropertyChanged -= RowChanged;
            observed = row;
            if (observed is not null) observed.PropertyChanged += RowChanged;
        }
        // Consumed once, so a recycled container never replays another message's entrance -- and only once the bubble is in
        // the tree: DataContextChanged fires before that, and an animation started on a visual not yet connected is
        // dropped while the flag is spent, and sent messages would appear with no entrance at all. Loaded calls this again.
        if (observed is { AnimateEntrance: true } && IsLoaded) { observed.AnimateEntrance = false; Motion.Enter(this); }
        RowChanged(this, new(null));
    }
    private void RowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (ReferenceEquals(observed, renderedRow) && (observed?.Revision ?? -1) == renderedRevision) return;
        Render();
    }
    private void Render()
    {
        renderedRow = observed; renderedRevision = observed?.Revision ?? -1;
        LoadParts(observed);
        Bindings.Update();
        UpdateAppearance(); UpdateImages(); UpdateText(); ShowReactions(observed); SetToolbarVisibility(); NoteReadFaces(); CheckSlackAfterLayout(); ShowEditing();
    }
    // The parts few rows draw are made the first time a row drawn here needs them (x:Load in MessageBubble.xaml), then kept
    // for whatever the container draws next, collapsed when not needed.
    private void LoadParts(MessageItemViewModel? row)
    {
        if (row is null) return;
        if (row.ShowUnreadDivider && UnreadDivider is null) FindName(nameof(UnreadDivider));
        if (row.IsSystem && SystemNote is null) FindName(nameof(SystemNote));
        if (row.HasReply && QuoteHost is null) { FindName(nameof(QuoteHost)); FullTextToolTip.Attach(QuoteText); }
        if (row.PreviewHeld && LoadPreview is null) FindName(nameof(LoadPreview));
        if (row.HasReactions && ReactionHost is null) FindName(nameof(ReactionHost));
        if (row.IsHeld && UndoSend is null) FindName(nameof(UndoSend));
        if (row.IsScheduled && ScheduledActions is null) FindName(nameof(ScheduledActions));
        if (row.IsNotSent && NotSentActions is null) FindName(nameof(NotSentActions));
        if (row.HasReadBy && ReadFaces is null) FindName(nameof(ReadFaces));
    }

    // How much taller the message column is than the parts it holds: 0 for a row laid out correctly. A row that was
    // measured while it held a photo and never measured again after the photo went keeps that height, drawn empty: a
    // band under a short message in a Messenger group, 341 px until the pointer crossed it. Reads sizes only.
    // The hover toolbar shares the column's row and can be the taller of the two, which is not slack.
    internal double LayoutSlack()
    {
        var container = RowContainer();
        // Cached rows can have fresh desired sizes but still retain their last arranged sizes. They are not drawn;
        // compare geometry once the panel places them in the viewport, rather than repairing valid cached work.
        if (container is not null)
            for (DependencyObject? element = VisualTreeHelper.GetParent(container); element is not null; element = VisualTreeHelper.GetParent(element))
                if (element is ListView list && list.ItemsPanelRoot is ItemsStackPanel panel)
                {
                    var index = list.IndexFromContainer(container);
                    if (index < panel.FirstVisibleIndex || index > panel.LastVisibleIndex) return 0;
                    break;
                }
        if (MessageRoot.Visibility == Visibility.Collapsed) return container?.ActualHeight ?? ActualHeight;
        // A row measured but not yet placed has no heights to compare, only margins.
        if (MessageRoot.ActualHeight <= 0) return 0;
        // A correct body can still sit in an oversized root/container. Compare the root's auto rows with their
        // visible children too; checking only the body would miss blank space around it and collapsed album members.
        Span<double> rowHeights = stackalloc double[MessageRoot.RowDefinitions.Count];
        rowHeights.Clear();
        foreach (var child in MessageRoot.Children)
            if (child is FrameworkElement { Visibility: Visibility.Visible } part)
                rowHeights[Grid.GetRow(part)] = Math.Max(rowHeights[Grid.GetRow(part)], part.ActualHeight + part.Margin.Top + part.Margin.Bottom);
        double rootUsed = 0;
        foreach (var height in rowHeights) rootUsed += height;
        var rootSlack = MessageRoot.ActualHeight - rootUsed - MessageRoot.Padding.Top - MessageRoot.Padding.Bottom;
        var containerSlack = (container?.ActualHeight ?? ActualHeight) - MessageRoot.ActualHeight - Margin.Top - Margin.Bottom;
        var outerSlack = Math.Abs(rootSlack) > Math.Abs(containerSlack) ? rootSlack : containerSlack;
        if (MessageContent.Visibility != Visibility.Visible || MessageBodyContent.ActualHeight <= 0) return outerSlack;
        double used = 0;
        var shown = 0;
        foreach (var child in MessageBodyContent.Children)
        {
            if (child is not FrameworkElement { Visibility: Visibility.Visible } part) continue;
            used += part.ActualHeight + part.Margin.Top + part.Margin.Bottom;
            shown++;
        }
        if (shown > 1) used += MessageBodyContent.Spacing * (shown - 1);
        var toolbar = HoverActions.Visibility == Visibility.Visible ? HoverActions.ActualHeight + HoverActions.Margin.Top + HoverActions.Margin.Bottom : 0;
        var bodySlack = MessageBodyContent.ActualHeight - Math.Max(used, toolbar);
        return Math.Abs(bodySlack) > Math.Abs(outerSlack) ? bodySlack : outerSlack;
    }

    private ListViewItem? RowContainer()
    {
        for (DependencyObject? element = VisualTreeHelper.GetParent(this); element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is ListViewItem item) return item;
        return null;
    }

    // The list sometimes misses that a row's column needs measuring again after its content changed: the column stays
    // marked, but nothing above it hears, so the list keeps arranging the row at its old height until an unrelated change
    // inside the same row (the pointer placing the hover toolbar) reaches it. A row lost its photo that way and stayed
    // 341 px tall through three arrivals, receipts and a window switch. So after each change, once the layout that follows
    // has run, a row reads its own slack; if it has some and still has it SuspectGrace later, it tells every level up to
    // the list's panel that it needs measuring. No row with its right height is touched. Counted for the layout watch and
    // noted in app.log (history row re-measured).
    private bool slackCheckQueued;
    private static int rowsRemeasured;
    private static DateTimeOffset lastRemeasureNote;
    internal static int RowsRemeasured => rowsRemeasured;
    // Rows found too tall or too short right after a layout pass. Almost all are a step the list is still taking and are
    // right a few passes later (the history probe with the check off: every one, 20 to 34 a run, within 40 ms), and some
    // happen as a message is sent, where a pass of our own in the middle of the photo's glide made the row above it change
    // direction. So a row is looked at again after SuspectGrace and measured afresh only if it is still wrong then; the
    // fault this is for lasted minutes. A recycled row is never touched: the list keeps it loaded, drawing nothing.
    private static readonly List<(MessageBubble Row, long Since)> suspects = [];
    private static Microsoft.UI.Dispatching.DispatcherQueueTimer? suspectTimer;
    private static readonly TimeSpan SuspectGrace = TimeSpan.FromMilliseconds(300);
#if DEBUG
    // Found wrong right after a pass (both modes), and measured afresh (only with the check on).
    internal static event Action<MessageBubble, double>? ProbeCaught, ProbeRemeasured;
    // The probe switches the check off to see what the list does by itself; MESSAGELINK_PROBE_ROWCHECK=off does it for a
    // whole run, to tell a probe failure the check causes from one it only reveals.
    internal static bool ProbeCheckDisabled = Environment.GetEnvironmentVariable("MESSAGELINK_PROBE_ROWCHECK") == "off";
#endif
    private bool Measurable => IsLoaded;
    // Only a row drawing a message now: the list keeps recycled rows loaded, holding whatever they last drew.
    internal bool IsBoundRow()
    {
        ListViewItem? item = null;
        for (DependencyObject? element = VisualTreeHelper.GetParent(this); element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (item is null && element is ListViewItem container) item = container;
            else if (item is not null && element is ListView list) return list.IndexFromContainer(item) >= 0;
        }
        return false;
    }
    internal void CheckSlackAfterLayout()
    {
        if (slackCheckQueued) return;
        slackCheckQueued = true;
        LayoutUpdated += SlackCheck_LayoutUpdated;
    }
    private void SlackCheck_LayoutUpdated(object? sender, object args)
    {
        LayoutUpdated -= SlackCheck_LayoutUpdated;
        slackCheckQueued = false;
        CheckSlackNow();
    }
    // Also called for every row on screen shortly after the list is laid out (ConversationView.SweepRows): a row can be
    // left wrong by a change in another row, with nothing of its own changing, as when a link card two rows below
    // dropped its picture and the row stayed 58 px too tall for five minutes, never checked.
    internal void CheckSlackNow()
    {
        // Slack first: it is a handful of reads, and only a row that has some needs the walk up to its list.
        if (!Measurable || LayoutSlack() is var slack && Math.Abs(slack) <= 1.5 || !IsBoundRow()) return;
#if DEBUG
        ProbeCaught?.Invoke(this, slack);
        if (ProbeCheckDisabled) return;
#endif
        if (!suspects.Exists(suspect => ReferenceEquals(suspect.Row, this))) suspects.Add((this, System.Diagnostics.Stopwatch.GetTimestamp()));
        if (suspectTimer is null)
        {
            suspectTimer = DispatcherQueue.CreateTimer();
            suspectTimer.IsRepeating = false;
            suspectTimer.Tick += (_, _) => ReviewSuspects();
        }
        if (!suspectTimer.IsRunning) { suspectTimer.Interval = SuspectGrace; suspectTimer.Start(); }
    }
    private static void ReviewSuspects()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = suspects.Count - 1; i >= 0; i--)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(suspects[i].Since, now) < SuspectGrace) continue;
            var row = suspects[i].Row;
            suspects.RemoveAt(i);
            row.RemeasureIfStillWrong();
        }
        // A row found later than the first waits for its own grace.
        if (suspects.Count > 0 && suspectTimer is not null)
        {
            var oldest = suspects.Min(suspect => suspect.Since);
            suspectTimer.Interval = SuspectGrace - System.Diagnostics.Stopwatch.GetElapsedTime(oldest, now) + TimeSpan.FromMilliseconds(1);
            suspectTimer.Start();
        }
    }
    private void RemeasureIfStillWrong()
    {
        if (!Measurable || LayoutSlack() is var slack && Math.Abs(slack) <= 1.5 || !IsBoundRow()) return;
        for (DependencyObject? element = MessageBodyContent; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is UIElement part) part.InvalidateMeasure();
            if (element is ItemsStackPanel) break;
        }
        rowsRemeasured++;
#if DEBUG
        ProbeRemeasured?.Invoke(this, slack);
#endif
        var now = DateTimeOffset.UtcNow;
        if (now - lastRemeasureNote < TimeSpan.FromSeconds(2)) return;
        lastRemeasureNote = now;
        MessageLink.App.Services.AppLog.Write($"history row re-measured slack={slack:0} total={rowsRemeasured} " +
            $"media={(Images.Visibility == Visibility.Visible ? 1 : 0)} bubble={(Bubble.Visibility == Visibility.Visible ? 1 : 0)}");
    }

    // Whether a row that has readers actually draws them. The helper's log says whether Facebook sent the receipts and
    // the app's says whether they reached the conversation; this is the last unmeasured step, and without it a face
    // computed and never drawn looks exactly like one that was never computed. Counts only, and rarely.
    private static DateTimeOffset lastFaceNote;
    private void NoteReadFaces()
    {
        if (DataContext is not MessageItemViewModel { HasReadBy: true } item || ReadFaces is null) return;
        var now = DateTimeOffset.UtcNow;
        if (now - lastFaceNote < TimeSpan.FromSeconds(2)) return;
        lastFaceNote = now;
        Services.Messenger.MessengerLog.Write(
            $"read faces count={item.ReadBy.Count} visible={ReadFaces.Visibility} items={ReadFaces.Items.Count} width={ReadFaces.ActualWidth:0} loaded={IsLoaded}");
    }
    private void UpdateText()
    {
        if (DataContext is not MessageItemViewModel item) return;
        if (ShowsMarkdown(item)) { ShowMarkdown(item); return; }
        HideMarkdown();
        var answer = item.AnswerInBubble ? item.AnswerUri : null;
        var rendering = item.Body + "\n" + answer?.AbsoluteUri;
        if (renderedBody == rendering) return;
        renderedBody = rendering;
        MessageBody.Inlines.Clear();
        MessageBody.Visibility = string.IsNullOrWhiteSpace(item.Body) && answer is null ? Visibility.Collapsed : Visibility.Visible;
        foreach (var part in MessageText.Parse(item.Body))
        {
            var run = new Run { Text = part.Text };
            if (part.Bold) run.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
            if (part.Italic) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
            if (part.Code) run.FontFamily = new FontFamily("Cascadia Mono");
            if (part.Link is { } uri && LinkTo(uri) is { } hyperlink)
            {
                // A tracking-laden address runs to hundreds of characters and would fill the bubble with six lines of
                // query string. What is shown is shortened to where it goes; the whole address is still what opens,
                // and the tooltip still says it in full.
                run.Text = Shortened(part.Text, uri);
                ToolTipService.SetToolTip(hyperlink, uri.AbsoluteUri);
                PaintLink(hyperlink);
                hyperlink.Inlines.Add(run);
                MessageBody.Inlines.Add(hyperlink);
            }
            else MessageBody.Inlines.Add(run);
        }
        // A question only the service can answer (Messenger's Marketplace Assistant, whose buttons only Messenger presses):
        // a link to the conversation there, on its own line under the words.
        if (answer is not null)
        {
            if (MessageBody.Inlines.Count > 0) MessageBody.Inlines.Add(new LineBreak());
            var hyperlink = new Hyperlink { NavigateUri = answer };
            PaintLink(hyperlink);
            hyperlink.Inlines.Add(new Run { Text = item.AnswerTitle });
            MessageBody.Inlines.Add(hyperlink);
        }
    }
    private void UpdateImages()
    {
        var caption = DataContext is MessageItemViewModel { Message.IsDeleted: false, Message.IsHidden: false } captionItem ? PhotoPresentation.Captions(captionItem.Message) : "";
        var captioned = !string.IsNullOrWhiteSpace(caption);
        // A pictured card's answer link (MessageItemViewModel.AnswerUnderCard), under the card in the system's link colour, as
        // the bubble's ink is not the colour behind it here.
        (Uri? uri, string title) answered = DataContext is MessageItemViewModel { AnswerUnderCard: true, AnswerUri: { } link } linked ? (link, linked.AnswerTitle) : (null, "");
        // Built from its own parts, and only when they change, as UpdateText builds the words: this runs on every change to
        // the row, and a link added to whatever the caption last held would pile up or stay with a recycled bubble's next
        // message.
        var rendering = caption + "\n" + answered.uri?.AbsoluteUri;
        if (renderedCaption != rendering)
        {
            renderedCaption = rendering;
            MediaCaption.Inlines.Clear();
            if (captioned) MediaCaption.Inlines.Add(new Run { Text = caption });
            if (answered.uri is { } answer)
            {
                if (captioned) MediaCaption.Inlines.Add(new LineBreak());
                var hyperlink = new Hyperlink { NavigateUri = answer, UnderlineStyle = UnderlineStyle.Single };
                hyperlink.Inlines.Add(new Run { Text = answered.title });
                MediaCaption.Inlines.Add(hyperlink);
            }
        }
        MediaCaption.Visibility = captioned || answered.uri is not null ? Visibility.Visible : Visibility.Collapsed;
        try { RebuildMedia(); }
        // An empty panel still takes a slot in the column's spacing, plus its own margin — together the gap that would sit
        // between a bubble and its reactions and receipt. Collapsed when empty, it takes nothing.
        finally
        {
            Images.Visibility = Images.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            AttachmentActions.Visibility = AttachmentActions.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ShapeLinkCard();
        }
    }

    // A message that is a link with its preview draws as one card: the bubble becomes the card's header, the same width,
    // with square bottom corners and no gap. Anything else keeps the ordinary bubble.
    private void ShapeLinkCard()
    {
        var linkCard = Images.Children.Count == 1 && Images.Children[0] is AttachmentImage { IsLinkCard: true } ? (AttachmentImage)Images.Children[0] : null;
        var header = linkCard is not null && Bubble.Visibility == Visibility.Visible;
        Bubble.Width = header ? AttachmentImage.LinkCardWidth : double.NaN;
        Bubble.CornerRadius = header ? new CornerRadius(12, 12, 0, 0) : new CornerRadius(8);
        // The column puts 2px between children and the picture panel adds 2px more; a card sits flush under its header.
        Images.Margin = header ? new Thickness(0, -2, 0, 0) : new Thickness(0, 2, 0, 0);
        linkCard?.AttachToBubble(header);
    }
    private void RebuildMedia()
    {
        RebuildMediaControls();
        if (DataContext is MessageItemViewModel mediaRow && renderedMediaReloadVersion != mediaRow.MediaReloadVersion)
        {
            // Failed controls hold their Retry state even when the attachment identity is unchanged. A provider-ready
            // recovery asks only those to try again; decoded pictures and downloads in progress are left in place.
            renderedMediaReloadVersion = mediaRow.MediaReloadVersion;
            RetryFailedMedia(Images);
        }
    }
    private static void RetryFailedMedia(DependencyObject element)
    {
        switch (element)
        {
            case AttachmentImage image: image.RetryIfFailed(); break;
            case PhotoCollage collage: collage.RetryFailed(); break;
            // The clip and the still under it each try again.
            case AnimatedAttachment clip: clip.RetryIfFailed(); foreach (var child in clip.Children) RetryFailedMedia(child); break;
            case Panel panel: foreach (var child in panel.Children) RetryFailedMedia(child); break;
        }
    }
    private bool CanKeepConfirmedPhotos(MessageItemViewModel row, IReadOnlyList<MessageLink.Core.Messaging.MessageAttachment> photos) =>
        mediaMessage is { IsOutgoing: true } prior && row.IsOutgoing && !row.Message.IsDeleted && !row.Message.IsHidden &&
        row.ConfirmedLocalId == prior.Id && row.Message.ChatId == prior.ChatId &&
        prior.Attachments.Count > 0 && prior.Attachments.Count == photos.Count &&
        // A GIF sent as one is a picture like any other here: our own animated pixels stay, and Google's copy, reloaded
        // in their place, would play the GIF from the start and resize it from the fallback box. A GIF that
        // comes back as a clip is not an image and fails IsPhoto, so it is still rebuilt as the clip it now is.
        prior.Attachments.Concat(photos).All(photo => PhotoPresentation.IsPhoto(photo) && !photo.IsSticker && !photo.Play && photo.Link is null);

    private async Task ShowGroupedPhotoActionsAsync(MessageLink.Core.Messaging.MessageAttachment photo, FrameworkElement anchor)
    {
        if (DataContext is not MessageItemViewModel row || !IsLoaded) return;
        var source = row.PhotoGroupMessages.FirstOrDefault(message => message.Attachments.Any(item => AttachmentIdentity.SameMedia(item, photo)));
        if (source is not null) await ShowMessageActionsAsync(source, anchor);
    }
    private void RebuildMediaControls()
    {
        if (DataContext is MessageItemViewModel { IsPhotoGroupMember: true })
        { Images.Children.Clear(); AttachmentActions.Children.Clear(); mediaMessage = null; groupedPhotos = []; groupedMessages = []; return; }
        if (DataContext is MessageItemViewModel { PhotoGroupMessages.Count: > 1 } grouped)
        {
            var groupPhotos = grouped.PhotoGroupMessages.SelectMany(m => m.Attachments).ToArray();
            var groupMessages = grouped.PhotoGroupMessages.Select(MessageIdentity.Key).ToArray();
            var sameMessages = groupMessages.SequenceEqual(groupedMessages, StringComparer.Ordinal) && groupedPhotos.Length == groupPhotos.Length;
            var handoff = CanKeepConfirmedPhotos(grouped, groupPhotos);
            // The set this PC sent, still drawn from here: Google gives a photo another media id once it has finished
            // with it, which no upgrade rule recognises, and rebuilding the whole set would download it again — a ring
            // over the second photo two seconds after it was delivered. The same messages in the same order hold the
            // same photos, so each tile takes its new identity and keeps its pixels.
            var ownSet = sameMessages && Images.Children.Count == 1 && Images.Children[0] is PhotoCollage { OwnsAllPixels: true } &&
                groupPhotos.All(photo => PhotoPresentation.IsPhoto(photo) && !photo.IsSticker && photo.Link is null);
            if (Images.Children.Count == 1 && Images.Children[0] is PhotoCollage existing &&
                (handoff || ownSet || groupedPhotos.Length == groupPhotos.Length && groupedPhotos.Zip(groupPhotos).All(pair => AttachmentIdentity.SameMediaOrUpgrade(pair.First, pair.Second))))
            {
                if (handoff) { NoteConfirm(); existing.ConfirmPhotos(groupPhotos, ShowGroupedPhotoActionsAsync); }
                else existing.Update(groupPhotos);
            }
            else
            {
                if (sameMessages && Images.Children.Count > 0) NoteMediaRebuilt("set", groupPhotos);
                Images.Children.Clear(); AttachmentActions.Children.Clear();
                Images.Children.Add(new PhotoCollage(App.Ports.MediaReader, groupPhotos, grouped.IsOutgoing, ShowGroupedPhotoActionsAsync));
            }
            groupedPhotos = groupPhotos; groupedMessages = groupMessages; mediaMessage = null; return;
        }
        if (groupedPhotos.Length > 0) { mediaMessage = null; groupedPhotos = []; groupedMessages = []; }
        var message = (DataContext as MessageItemViewModel)?.Message;
        // A single-message album may reorder attachments without exposing an exact
        // attachment mapping. Only the ordered multi-message batch above, or one
        // confirmed photo here, can safely retain local pixels under new IDs.
        if (DataContext is MessageItemViewModel confirmed && confirmed.Message.Attachments.Count == 1 &&
            CanKeepConfirmedPhotos(confirmed, confirmed.Message.Attachments))
        {
            var confirmedPhotos = confirmed.Message.Attachments.ToArray();
            if (Images.Children.Count == 1 && Images.Children[0] is AttachmentImage photo && confirmedPhotos.Length == 1)
            { NoteConfirm(); photo.ConfirmAttachment(confirmedPhotos[0]); mediaMessage = message; return; }
        }
        // Our own picture, still drawn from this PC, can come back under yet another media id once Google has finished
        // with it — a GIF about two minutes after it went, which no upgrade rule recognises. It is the same message and
        // the only picture in it, so it is the picture this PC sent: it takes the new identity and keeps its pixels.
        if (message is not null && mediaMessage is not null && message.ChatId == mediaMessage.ChatId && message.Id == mediaMessage.Id &&
            !message.IsDeleted && !message.IsHidden && message.Attachments.Count == 1 && mediaMessage.Attachments.Count == 1 &&
            PhotoPresentation.IsPhoto(message.Attachments[0]) && !message.Attachments[0].IsSticker && message.Attachments[0].Link is null &&
            Images.Children.Count == 1 && Images.Children[0] is AttachmentImage { OwnsPixels: true } kept)
        { kept.ConfirmAttachment(message.Attachments[0]); mediaMessage = message; return; }
        if (message is not null && mediaMessage is not null && message.ChatId == mediaMessage.ChatId && message.Id == mediaMessage.Id &&
            message.IsDeleted == mediaMessage.IsDeleted && message.IsHidden == mediaMessage.IsHidden &&
            message.Attachments.Count == mediaMessage.Attachments.Count && message.Attachments.Zip(mediaMessage.Attachments).All(pair => AttachmentIdentity.SameMediaOrUpgrade(pair.Second, pair.First) && pair.First.Link == pair.Second.Link) &&
            VideosKeepTheirControls(message.Attachments))
        {
            mediaMessage = message;
            var images = message.Attachments.Where(a => a.Type == "img" || a.MimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true).ToArray();
            var controls = Images.Children.OfType<AttachmentImage>().ToArray();
            foreach (var collage in Images.Children.OfType<PhotoCollage>()) collage.Update(images.Where(a => a.Link is null).ToArray());
            if (Images.Children.OfType<PhotoCollage>().Any()) images = images.Where(a => a.Link is not null).ToArray();
            for (var i = 0; i < Math.Min(images.Length, controls.Length); i++) controls[i].UpdateAttachment(images[i]);
            // A recording refreshed from Google (a voicemail's file name, its media type) replaces the cached one in place.
            var recordings = BubbleMedia.Recordings(message.Attachments);
            var players = AttachmentActions.Children.OfType<AudioAttachment>().ToArray();
            for (var i = 0; i < Math.Min(recordings.Length, players.Length); i++) players[i].UpdateAttachment(recordings[i]);
            // So does a video's (what its button opens) and a file's (the name, size and kind its card shows, what it saves).
            var videos = BubbleMedia.Videos(message.Attachments);
            var videoControls = VideoControls();
            for (var i = 0; i < Math.Min(videos.Length, videoControls.Length); i++) UpdateVideo(videoControls[i], videos[i]);
            var files = BubbleMedia.Files(message.Attachments);
            var cards = AttachmentActions.Children.OfType<AttachmentCard>().ToArray();
            for (var i = 0; i < Math.Min(files.Length, cards.Length); i++) cards[i].UpdateAttachment(files[i]);
            return;
        }
        if (message is not null && mediaMessage is not null && message.ChatId == mediaMessage.ChatId && message.Id == mediaMessage.Id &&
            Images.Children.Count > 0) NoteMediaRebuilt("single", message.Attachments);
        mediaMessage = message;
        Images.Children.Clear();
        AttachmentActions.Children.Clear();
        if (DataContext is not MessageItemViewModel { Message.IsDeleted: false, Message.IsHidden: false } item) return;
        var photos = item.Message.Attachments.Where(PhotoPresentation.IsPhoto).Where(a => a.Link is null).ToArray();
        if (photos.Length > 1) Images.Children.Add(new PhotoCollage(App.Ports.MediaReader, photos, item.IsOutgoing));
        foreach (var attachment in item.Message.Attachments.Where(PhotoPresentation.IsPhoto).Where(a => a.Link is not null || photos.Length == 1))
            Images.Children.Add(new AttachmentImage(App.Ports.MediaReader, attachment, isOutgoing: item.IsOutgoing));
        foreach (var attachment in BubbleMedia.Clips(item.Message.Attachments))
            Images.Children.Add(new AnimatedAttachment(attachment));
        foreach (var attachment in BubbleMedia.Videos(item.Message.Attachments))
        {
            // A still to show behind the play button, from any network that supplies one. Which prefixes name a still
            // is declared once in ProviderMedia; a provider missing from that table draws an empty button here.
            if (MessageLink.Presentation.Services.ProviderMedia.IsVideoStill(attachment.SourceUrl))
            {
                var preview = new Grid { Tag = attachment };
                preview.Children.Add(new AttachmentImage(App.Ports.MediaReader, attachment));
                preview.Children.Add(new SymbolIcon(Symbol.Play) { IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                Images.Children.Add(preview);
                continue;
            }
            // The video it opens is the button's Tag, so a row reused for the same message can hand it a refreshed one.
            var play = new Button { Content = new SymbolIcon(Symbol.Play), Width = 240, Height = 135, CornerRadius = new CornerRadius(12), Tag = attachment };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(play, "Open video");
            ToolTipService.SetToolTip(play, "Open video");
            play.Click += async (sender, _) =>
            {
                if (sender is Button { Tag: MessageLink.Core.Messaging.MessageAttachment video }) await App.Ports.OpenMediaAsync(video, XamlRoot);
            };
            // No still from the network, but one can be made from the video itself (VideoStills): the button holds the
            // tile's footprint until it is ready, then becomes the picture.
            Images.Children.Add(MessageLink.Presentation.Services.ProviderMedia.DerivesVideoStill(attachment)
                ? new VideoStillTile(App.Ports.MediaReader, attachment, play) : play);
        }
        // A recording (a Google Voice voicemail) plays in place, under its transcript.
        foreach (var attachment in BubbleMedia.Recordings(item.Message.Attachments))
            AttachmentActions.Children.Add(new AudioAttachment(attachment));
        foreach (var attachment in BubbleMedia.Files(item.Message.Attachments))
        {
            AttachmentActions.Children.Add(new AttachmentCard(attachment, contact: true));
        }
    }
    // The controls the rebuild made for a message's real videos, in its order: a still with the play mark over it, the
    // plain play button, or the tile that becomes the picture once a frame is made. Each carries the video it opens.
    private UIElement[] VideoControls() => Images.Children.Where(control => control is VideoStillTile ||
        control is Button { Tag: MessageLink.Core.Messaging.MessageAttachment } ||
        control is Grid { Tag: MessageLink.Core.Messaging.MessageAttachment } and not PhotoCollage and not AnimatedAttachment).ToArray();
    // Whether the refreshed videos would be drawn with the controls the bubble has: the same clips, and each real video the same
    // kind (a network still, a tile that makes one, a plain button). A video later flagged a GIF, or given a still, is drawn
    // again instead, so no button is handed its neighbour's video.
    private bool VideosKeepTheirControls(IReadOnlyList<MessageLink.Core.Messaging.MessageAttachment> attachments)
    {
        if (BubbleMedia.Clips(attachments).Length != Images.Children.OfType<AnimatedAttachment>().Count()) return false;
        var videos = BubbleMedia.Videos(attachments);
        var controls = VideoControls();
        if (videos.Length != controls.Length) return false;
        for (var i = 0; i < videos.Length; i++)
        {
            var still = MessageLink.Presentation.Services.ProviderMedia.IsVideoStill(videos[i].SourceUrl);
            var made = !still && MessageLink.Presentation.Services.ProviderMedia.DerivesVideoStill(videos[i]);
            var fits = controls[i] switch { VideoStillTile => made, Button => !still && !made, Grid => still, _ => false };
            if (!fits) return false;
        }
        return true;
    }
    private static void UpdateVideo(UIElement control, MessageLink.Core.Messaging.MessageAttachment video)
    {
        switch (control)
        {
            case VideoStillTile tile: tile.UpdateAttachment(video); break;
            case Button play: play.Tag = video; break;
            case Grid preview:
                preview.Tag = video;
                foreach (var still in preview.Children.OfType<AttachmentImage>()) still.UpdateAttachment(video);
                break;
        }
    }
    // Whether our own photo kept its place when its send was confirmed: how far the row and the picture in it moved on
    // that update, and where a caption ended up — in the bubble above, under the photo, or nowhere. Measured from the
    // layout before the update to the first one after it; pixels and fixed words only. A captioned photo drawn with its
    // caption under it while pending would grow here, and its picture move down by the caption's height.
    // A row's pictures built again for the same message or set: what a flash or a ring over a delivered photo looks like
    // in the log. Its kind and provider only.
    private static void NoteMediaRebuilt(string kind, IEnumerable<MessageLink.Core.Messaging.MessageAttachment> attachments) =>
        MessageLink.App.Services.AppLog.Write($"media rebuilt kind={kind} provider={MessageLink.Presentation.Services.ProviderMedia.DiagnosticFor(attachments.FirstOrDefault()?.Id)}");
    private void NoteConfirm()
    {
        if (!IsLoaded) return;
        var rowBefore = ActualHeight;
        double mediaBefore;
        try { mediaBefore = Images.TransformToVisual(this).TransformPoint(default).Y; }
        catch (ArgumentException) { return; }
        void Measured(object? sender, object args)
        {
            LayoutUpdated -= Measured;
            if (!IsLoaded) return;
            double mediaAfter;
            try { mediaAfter = Images.TransformToVisual(this).TransformPoint(default).Y; }
            catch (ArgumentException) { return; }
            var caption = MediaCaption.Visibility == Visibility.Visible ? "below" : Bubble.Visibility == Visibility.Visible ? "body" : "none";
            MessageLink.App.Services.AppLog.Write($"photo confirm row_delta_px={ActualHeight - rowBefore:0} media_delta_px={mediaAfter - mediaBefore:0} caption={caption}");
        }
        LayoutUpdated += Measured;
    }
    private void UpdateAppearance()
    {
        MessageRoot.Visibility = DataContext is MessageItemViewModel { IsPhotoGroupMember: true } ? Visibility.Collapsed : Visibility.Visible;
        var system = DataContext is MessageItemViewModel { IsSystem: true };
        // Hermes takes no reply or reaction (the server refuses both), so its messages offer neither.
        ShowReplyAndReact(DataContext is not MessageItemViewModel { Message.ChatId: var chatId } || !MessageLink.Presentation.Services.HermesThreads.Is(chatId));
        if (SystemNote is not null) SystemNote.Visibility = system ? Visibility.Visible : Visibility.Collapsed;
        MessageContent.Visibility = system ? Visibility.Collapsed : Visibility.Visible;
        UpdateApprovalCard();
        // 20 px sides match the conversation pane's inset (header, composer).
        MessageRoot.Padding = new Thickness(20, DataContext is MessageItemViewModel { ContinuesGroup: true } ? 1 : 10, 20, 2);
        Bubble.Margin = DataContext is MessageItemViewModel { HasReply: true } ? new Thickness(20, 0, 0, 0) : new Thickness(0);
        Bubble.HorizontalAlignment = DataContext is MessageItemViewModel { IsOutgoing: true } ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        // Media follows the bubble's side, and an attachment with no words shows no empty bubble above it.
        Images.HorizontalAlignment = AttachmentActions.HorizontalAlignment = MediaCaption.HorizontalAlignment = Bubble.HorizontalAlignment;
        if (LoadPreview is not null) LoadPreview.HorizontalAlignment = Bubble.HorizontalAlignment;
        if (ReactionHost is not null) ReactionHost.HorizontalAlignment = Bubble.HorizontalAlignment;
        // A link keeps its words, even when a preview of it is drawn underneath. Messenger itself shows the address
        // and previews only what is worth previewing, and a shared link you cannot read is worse than a repeated one.
        // The exception is a reel card: it names the reel and opens it, so a body that is just its address goes.
        Bubble.Visibility = DataContext is MessageItemViewModel { ShowsBody: true } ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(HoverActions, DataContext is MessageItemViewModel { IsOutgoing: true } ? 0 : 2);
        // The hover time sits on the side away from the bubble: after the buttons for incoming, before them for outgoing.
        var timeIndex = DataContext is MessageItemViewModel { IsOutgoing: true } ? 0 : HoverActions.Children.Count - 1;
        if (HoverActions.Children.IndexOf(HoverStamp) != timeIndex) { HoverActions.Children.Remove(HoverStamp); HoverActions.Children.Insert(timeIndex, HoverStamp); }
        // Against the buttons within its room: its left edge after an incoming message's, its right edge before an outgoing
        // one's, the same 6 px clear on both sides.
        HoverTime.HorizontalAlignment = DataContext is MessageItemViewModel { IsOutgoing: true } ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        var largeEmoji = DataContext is MessageItemViewModel { IsLargeEmoji: true };
        MessageBody.FontSize = largeEmoji ? 48 : 14;
        MessageBody.Margin = largeEmoji ? new Thickness(2,4,2,4) : new Thickness(14,10,14,10);
        var dark = ActualTheme == ElementTheme.Dark;
        var highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        PaintReactionBadges(dark, highContrast);
        // A message deleted for everyone: a bubble halfway between the received one and the conversation's
        // background, on either side, with "Message deleted" in gray italics, so it reads as the gap where a message was. All
        // opaque: a see-through outline and see-through words look grainy (the outline's rounded corners, and words that lose
        // ClearType). High contrast has no fills, so there it is an outline in the system's text colour.
        var deleted = DataContext is MessageItemViewModel { Message.IsDeleted: true };
        MessageBody.FontStyle = deleted ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;
        Bubble.BorderThickness = new Thickness(deleted && highContrast ? 1 : 0);
        if (deleted)
        {
            SetBubbleTheme(ElementTheme.Default);
            SetInk(null, null);
            if (highContrast)
            {
                var contrast = new Windows.UI.ViewManagement.UISettings();
                var text = contrast.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground);
                SetWords(new SolidColorBrush(text));
                Bubble.BorderBrush = new SolidColorBrush(text);
                Bubble.Background = new SolidColorBrush(contrast.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background));
                return;
            }
            var received = BubblePalette.Incoming(dark);
            // Halfway to the conversation's own background in either theme, read from App.xaml rather than assumed white, so a
            // deleted bubble never comes out lighter than the background around it.
            var behind = ((SolidColorBrush)ThemeResources.Theme(dark)["HistorySurfaceBrush"]).Color;
            var fill = Mix(received, behind, 0.5);
            Bubble.Background = new SolidColorBrush(fill);
            SetWords(new SolidColorBrush(Mix(BubblePalette.Ink(received), fill, 0.45)));
            return;
        }
        if (largeEmoji) { SetBubbleTheme(ElementTheme.Default); SetInk(null, null); SetWords(ThemeWords(dark ? ResourceTheme.Dark : ResourceTheme.Light)); Bubble.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); return; }
        if (highContrast)
        {
            SetBubbleTheme(ElementTheme.Default);
            SetInk(null, null);
            SetWords(ThemeWords(ResourceTheme.HighContrast));
            Bubble.Background = new SolidColorBrush(new Windows.UI.ViewManagement.UISettings().GetColorValue(Windows.UI.ViewManagement.UIColorType.Background));
            return;
        }
        // Opaque surfaces hide the quote underneath the overlapping reply.
        if (DataContext is MessageItemViewModel { IsOutgoing: true } row)
        {
            // Google by each message's reported route, the other services by their own colour; see BubbleColours.Resolve.
            var family = BubblePalette.Family(row);
            var color = BubblePalette.Outgoing(family, dark);
            SetBubbleTheme(BubblePalette.ContentTheme(color));
            SetInk(BubblePalette.Ink(color), BubblePalette.SelectionHighlight(color));
            SetWords(new SolidColorBrush(BubblePalette.Ink(color)));
            BubblePalette.Paint(Bubble, color, BubblePalette.Gradient(family, dark));
        }
        else
        {
            var color = BubblePalette.Incoming(dark);
            SetBubbleTheme(ElementTheme.Default);
            SetInk(BubblePalette.Ink(color), null);
            SetWords(ThemeWords(dark ? ResourceTheme.Dark : ResourceTheme.Light));
            Bubble.Background = new SolidColorBrush(color);
        }
    }

    // From one colour toward another, opaque.
    private static Windows.UI.Color Mix(Windows.UI.Color from, Windows.UI.Color to, double toward) =>
        Windows.UI.Color.FromArgb(0xFF, (byte)(from.R + (to.R - from.R) * toward), (byte)(from.G + (to.G - from.G) * toward), (byte)(from.B + (to.B - from.B) * toward));
    // The words' colour, set from the fill rather than left to MessageTextBrush under the bubble's requested theme: in
    // a dark window that brush can draw white words on the light SMS bubble. Elsewhere the words keep the theme's own
    // brush (the Debug colour picker recolours it), picked by name.
    private void SetWords(Brush words)
    {
        if (ReferenceEquals(MessageBody.Foreground, words)) return;
        MessageBody.Foreground = words;
        // A Hermes reply's blocks are drawn in the words' colour, so they are drawn again in the new one (a theme change).
        if (markdownKey is not null) UpdateText();
    }
    private static Brush ThemeWords(ResourceTheme theme) =>
        (Brush)ThemeResources.Theme(theme)["MessageTextBrush"];
    // Reassigning an unchanged theme would re-resolve the subtree on every row update.
    private void SetBubbleTheme(ElementTheme theme) { if (Bubble.RequestedTheme != theme) Bubble.RequestedTheme = theme; }

    // Links wear the bubble's ink, underlined, because the accent colour disappears on a blue bubble. The
    // selection highlight is the bubble's own colour taken darker, for the same reason. Null restores the system's own
    // (high contrast, and a large emoji with no bubble behind it).
    private Windows.UI.Color? linkInk;
    private Windows.UI.Color? selectionHighlight;
    private void SetInk(Windows.UI.Color? ink, Windows.UI.Color? highlight)
    {
        if (selectionHighlight != highlight)
        {
            selectionHighlight = highlight;
            if (highlight is { } shade) MessageBody.SelectionHighlightColor = new SolidColorBrush(shade);
            else MessageBody.ClearValue(TextBlock.SelectionHighlightColorProperty);
        }
        if (linkInk == ink) return;
        linkInk = ink;
        // A Hermes reply's words are drawn in this ink (MessageBubble.Markdown).
        if (markdownKey is not null) UpdateText();
        // Pointer-over and pressed can be drawn from these theme keys instead of the link's own colour; keep them in ink too.
        if (ink is { } colour)
        {
            MessageBody.Resources["HyperlinkForegroundPointerOver"] = new SolidColorBrush(colour) { Opacity = .8 };
            MessageBody.Resources["HyperlinkForegroundPressed"] = new SolidColorBrush(colour) { Opacity = .6 };
        }
        else
        {
            MessageBody.Resources.Remove("HyperlinkForegroundPointerOver");
            MessageBody.Resources.Remove("HyperlinkForegroundPressed");
        }
        foreach (var link in MessageBody.Inlines.OfType<Hyperlink>()) PaintLink(link);
    }
    private void PaintLink(Hyperlink link)
    {
        if (linkInk is { } ink) link.Foreground = new SolidColorBrush(ink);
        else link.ClearValue(TextElement.ForegroundProperty);
        // Once a link has the text's own colour, the underline is what marks it.
        link.UnderlineStyle = UnderlineStyle.Single;
    }

    // A link to the address, or none where Windows refuses an address .NET took (MessageText.WebLink): the words are then drawn plain.
    // A throw here would stop the whole bubble part way and fail the synchronization pass that draws it.
    private static Hyperlink? LinkTo(Uri uri)
    {
        try { return new Hyperlink { NavigateUri = uri }; }
        catch (Exception failure) when (failure is System.Runtime.InteropServices.COMException or ArgumentException or UriFormatException) { return null; }
    }

    // A long address, cut down to what tells you where it goes: the site, and enough of the path to recognise it.
    // Only the display changes: the link still opens the whole address.
    private const int LinkLimit = 64;
    private static string Shortened(string shown, Uri uri)
    {
        if (shown.Length <= LinkLimit || !MessageText.IsWeb(uri)) return shown;
        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        var path = uri.AbsolutePath.Trim('/');
        if (path.Length == 0) return host;
        var first = path.Split('/')[0];
        if (host.Length + first.Length + 2 > LinkLimit) first = first[..Math.Max(1, LinkLimit - host.Length - 2)];
        return host + "/" + first + "/…";
    }

    // Load preview: the one link page the conversation held back, fetched because it was asked for.
    private void LoadPreview_Click(object sender, RoutedEventArgs args)
    {
        if (DataContext is MessageItemViewModel { PreviewHeld: true } row && OwningView() is { } view) view.History.LoadLinkPreview(row.Message);
    }

    // A click on a sent message shows its receipt, and another puts it away, as a tap does on the phone. A button in
    // the bubble (a photo, a file, Load preview) keeps its click to itself.
    private void Bubble_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs args)
    {
        if (DataContext is not MessageItemViewModel { Message.IsOutgoing: true } row || OwningView() is not { } view) return;
        for (var element = args.OriginalSource as DependencyObject; element is not null && !ReferenceEquals(element, Bubble); element = VisualTreeHelper.GetParent(element))
            if (element is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase) return;
        view.History.ToggleReceipt(row);
    }

    // Clicking a reply's quote goes to the message it quotes; the conversation it sits in does the finding and scrolling.
    private void Quote_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs args)
    {
        if (DataContext is not MessageItemViewModel { HasReply: true, Message.ReplyToId: not null } row) return;
        args.Handled = true;
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ConversationView view) { _ = view.JumpToQuoteAsync(row); return; }
    }

    // Where a note about the quoted message is anchored: the quote itself while it is drawn.
    internal FrameworkElement? QuoteAnchor => QuoteHost is { Visibility: Visibility.Visible, IsLoaded: true } ? QuoteHost : null;

    // The message a quote led to is picked out by a tint of the accent colour behind its row that fades away over 1.2 s.
    // Only the root's background brush changes: nothing is measured again and no row moves. With animation effects off the
    // tint is held for the same time and then cleared.
    private static readonly TimeSpan SpotlightDuration = TimeSpan.FromMilliseconds(1200);
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? spotlight;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? spotlightHold;
    private MessageItemViewModel? spotlightRow;
    internal void Spotlight()
    {
        StopSpotlight();
        if (DataContext is not MessageItemViewModel row) return;
        spotlightRow = row;
        var accent = SpotlightColour();
        var tint = Windows.UI.Color.FromArgb(46, accent.R, accent.G, accent.B); // 18 % of 255
        var brush = new SolidColorBrush(tint);
        MessageRoot.Background = brush;
        if (!Motion.Enabled)
        {
            spotlightHold ??= DispatcherQueue.CreateTimer();
            spotlightHold.IsRepeating = false;
            spotlightHold.Interval = SpotlightDuration;
            spotlightHold.Tick -= SpotlightHold_Tick;
            spotlightHold.Tick += SpotlightHold_Tick;
            spotlightHold.Start();
            return;
        }
        var fade = new Microsoft.UI.Xaml.Media.Animation.ColorAnimation
        {
            From = tint, To = Windows.UI.Color.FromArgb(0, accent.R, accent.G, accent.B), Duration = SpotlightDuration,
            EnableDependentAnimation = true,
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseIn },
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, brush);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Color");
        var board = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        board.Children.Add(fade);
        board.Completed += (_, _) => { if (ReferenceEquals(spotlight, board)) StopSpotlight(); };
        spotlight = board;
        board.Begin();
    }
    private void SpotlightHold_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => StopSpotlight();
    private void StopSpotlight()
    {
        var board = spotlight;
        spotlight = null;
        board?.Stop();
        // Detached once done: an attached Tick keeps the row, and the list it sits in, alive (ConversationView.OwnTimer).
        if (spotlightHold is not null) { spotlightHold.Stop(); spotlightHold.Tick -= SpotlightHold_Tick; }
        if (spotlightRow is null && board is null) return;
        spotlightRow = null;
        // Transparent rather than none: the row's hover toolbar is found by hit-testing this background.
        MessageRoot.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        editTinted = false; ShowEditing();
    }
    // AccentFillColorDefault: the accent's darker shade on light, its lighter shade on dark; the highlight colour in high contrast.
    private Windows.UI.Color SpotlightColour()
    {
        var settings = new Windows.UI.ViewManagement.UISettings();
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
            return settings.UIElementColor(Windows.UI.ViewManagement.UIElementType.Highlight);
        return settings.GetColorValue(ActualTheme == ElementTheme.Dark
            ? Windows.UI.ViewManagement.UIColorType.AccentLight2 : Windows.UI.ViewManagement.UIColorType.AccentDark1);
    }
#if DEBUG
    internal bool ProbeSpotlit => spotlightRow is not null;
#endif
}

// The quote above a reply: the hand cursor says it can be clicked.
public sealed partial class QuoteSurface : Grid
{
    public QuoteSurface() => ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Hand);
}
