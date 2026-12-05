using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Clicking a reply's quote goes to the message it quotes: the history is scrolled so the original sits in the middle of the
// view and the original's row is lit up for a moment. An original that is not loaded yet is looked for in at most three
// older pages — only because the user clicked, and never on Instagram or a combined conversation with an Instagram member,
// where every request is made on a real account with undocumented limits. Not found, a note over the quote says so; the
// composer's notice bar is not used, because it would resize the history under the reader.
public sealed partial class ConversationView
{
    private const string QuoteNotLoadedText = "The original message isn't loaded. Scroll up to load earlier messages.";
    private bool quoteJumping;
    private Flyout? quoteNotLoaded;

    // Also what the message menu's "Go to original message" calls.
    internal async Task JumpToQuoteAsync(MessageItemViewModel row)
    {
        if (closed || quoteJumping || row.Message.ReplyToId is not { Length: > 0 } quotedId || History.ActiveChatId is not { } chatId) return;
        quoteJumping = true;
#if DEBUG
        ProbeJumpTrace.Clear();
#endif
        var quotedChat = row.Message.ChatId;
        var wasFollowing = followLatest;
        var scrolls = userScrolls; var presses = latestPresses;
        var searching = false; var held = false;
        // The reader scrolling, pressing Latest or otherwise going back to the newest message, or opening another conversation
        // takes the history back from the jump, while it pages and while it settles: nothing more is read and nothing moves.
        // Latest leaves userScrolls alone, and an older page's render can set followLatest back after it, so its press counts.
        bool Away() => closed || History.ActiveChatId != chatId || userScrolls != scrolls || latestPresses != presses || followLatest;
        try
        {
            var target = QuotePaging.Target(History.Messages, quotedChat, quotedId);
            // Held below the drawn rows, on any service: drawn with nothing read, and looked for once that render is in.
            if (target is null && History.IsHeld(quotedChat, quotedId))
            {
                StopFollowingForJump();
                held = searching = History.Reach(quotedChat, quotedId);
                await AfterPrependAsync();
                if (Away()) { NoteQuoteJump("stopped", 0); EndJumpInPlace(chatId, wasFollowing, scrolls); return; }
                target = QuotePaging.Target(History.Messages, quotedChat, quotedId);
            }
            var allowed = QuotePaging.Allowed(History.CurrentChat, QuoteMembers());
            var pages = 0;
            if (target is null && allowed)
            {
                StopFollowingForJump();
                searching = true;
                // The pages a quote may read are for what isn't held: every held row is drawn first, with nothing read.
                if (History.DrawEveryHeldRow())
                {
                    await AfterPrependAsync();
                    if (Away()) { NoteQuoteJump("stopped", 0); EndJumpInPlace(chatId, wasFollowing, scrolls); return; }
                }
                bool Found() => (target = QuotePaging.Target(History.Messages, quotedChat, quotedId)) is not null;
                // Asked again right before every page, after any wait for a page already on its way: the conversation must
                // still be this one, the reader must not have taken it back, and it must still be one that may page.
                bool Stop() => Away() || !QuotePaging.Allowed(History.CurrentChat, QuoteMembers());
                var search = await QuotePaging.FindAsync(Found, () => QuotePaging.LoadOlderAsync(History, Found, Stop, AfterPrependAsync), Stop);
                pages = search.Pages;
                if (Away()) { NoteQuoteJump("stopped", pages); EndJumpInPlace(chatId, wasFollowing, scrolls); return; }
            }
            if (target is null)
            {
                NoteQuoteJump(allowed ? "not_loaded" : "instagram_not_loaded", pages);
                if (searching) EndJumpInPlace(chatId, wasFollowing, scrolls);
                ShowQuoteNotLoaded(row);
                return;
            }
            // After paging, the last page's render is holding its anchor (HoldAnchor) for a moment; the jump moves the view
            // now, so that hold lets go rather than pull it back as the quote is centred.
            if (!searching) StopFollowingForJump(); else scrollRevision++;
            searching = false;
            CentreOn(target);
            var bubble = await SettleOnAsync(target, Away);
            bubble?.Spotlight();
            UpdateJumpButton();
            NoteQuoteJump(pages > 0 ? "paged" : held ? "held" : "loaded", pages);
        }
        catch (Exception error)
        {
            MessageLink.App.Services.AppLog.Write($"jump quote failed error={error.GetType().Name}");
            if (searching) EndJumpInPlace(chatId, wasFollowing, scrolls);
        }
        finally { quoteJumping = false; }
    }

    // A search that went nowhere has not moved the history, so what the jump changed is put back. A reader who was following
    // the newest message follows it again (a message that came in meanwhile is brought into view, as following would have
    // done), and one who scrolled back to the end while pages were read is reattached, as that scroll would have been had
    // the jump not been reading. Anyone else keeps the place they had, and older history loads by itself again as usual.
    private void EndJumpInPlace(string chatId, bool wasFollowing, long scrolls)
    {
        if (closed || History.ActiveChatId != chatId || followLatest) return;
        quoteJumpHold = false;
        if (wasFollowing && userScrolls == scrolls) { followLatest = true; scrollRevision++; ScrollToLatest(); return; }
        if (messageScroller is { } viewer && viewer.ScrollableHeight - viewer.VerticalOffset < 1) followLatest = true;
        UpdateJumpButton();
    }

    private void NoteQuoteJump(string result, int pages)
    {
        MessageLink.App.Services.AppLog.Write($"jump quote result={result} pages={pages}");
#if DEBUG
        probeQuoteResult = result;
#endif
    }

    // The conversation and every conversation a combined one is made of: any of them being Instagram rules paging out.
    private ChatSummary?[] QuoteMembers()
    {
        var chat = History.CurrentChat;
        IEnumerable<ChatSummary?> members = chat is not null && History.IsMerged ? chat.MemberChatIds.Select(id => (ChatSummary?)History.SourceChat(id)) : [];
        return members.Concat(History.Messages.Select(message => (ChatSummary?)message.SourceChat)).DistinctBy(member => member?.Id).ToArray();
    }

    // As a scroll of the reader's own does: the history stops following the newest message, anything waiting to put it
    // back at the end is dropped, and the layout watch is told why rows are about to move.
    private void StopFollowingForJump()
    {
        followLatest = false; scrollRevision++;
        StopLatestReveal();
        // The watch is woken if it has already finished with this conversation, so the jump's own movement is measured.
        layoutWatch?.Resume("jump quote", History.IsMerged, revealPending);
        layoutWatch?.Note("jump quote", cause: true);
        quoteJumpHold = true;
        // A scroll the app makes: never the reader's, so the date pill stays away.
        userScrollAt = 0;
        HideDatePill();
    }

    // An older page's rows are put in by a render that keeps the reading position a dispatcher turn later, at low priority.
    // Looking again only after that turn finds the rows where they will stay.
    private Task AfterPrependAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => done.TrySetResult())) done.TrySetResult();
        return done.Task;
    }

    // Instant, like the anchor correction after a render: the target's row is brought into view and, once drawn, to the
    // middle of it. SettleOnAsync follows it from there.
    private void CentreOn(MessageItemViewModel target)
    {
        var viewer = messageScroller ?? FindScrollViewer(MessageList);
        if (viewer is null) return;
        // Pages read on the way may have taken a while: the move itself is named as the jump's.
        layoutWatch?.Note("jump quote move", cause: true);
#if DEBUG
        JumpTrace($"centre i={History.Messages.IndexOf(target)}");
#endif
        adjustingScroll = true;
        try
        {
            if (RealizedRowFor(target) is null) MessageList.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
            MessageList.UpdateLayout();
        }
        finally { adjustingScroll = false; }
        CentreRealized(viewer, target);
#if DEBUG
        JumpTrace("centred");
#endif
    }

    // Instant: the row's middle to the view's middle. Rows realized on the way can refine the extent once; a second pass
    // corrects for it. Measured on the row that holds the message itself, never on a container still being recycled.
    private void CentreRealized(ScrollViewer viewer, MessageItemViewModel target)
    {
        adjustingScroll = true;
        try
        {
            for (var pass = 0; pass < 2; pass++)
            {
                if (RealizedRowFor(target) is not FrameworkElement container) break;
                var y = container.TransformToVisual(viewer).TransformPoint(default).Y;
                var height = container.ActualHeight;
                var above = height >= viewer.ViewportHeight ? 8 : (viewer.ViewportHeight - height) / 2;
                var offset = Math.Clamp(viewer.VerticalOffset + y - above, 0, viewer.ScrollableHeight);
                if (Math.Abs(offset - viewer.VerticalOffset) < 1) break;
                viewer.ChangeView(null, offset, null, true);
                MessageList.UpdateLayout();
            }
        }
        finally { adjustingScroll = false; }
        lastExtent = viewer.ScrollableHeight;
    }

    // A row scrolled into view far from where the list was is drawn over the next few frames: the list first answers with
    // a recycled container still showing another message, then measures the rows around it and moves them, by a row's
    // height or more, as real heights replace its estimates (in the probe the original slides 85 px after being centred,
    // and a paged original drifts off the view). The jump follows the original through that, bringing it back into view
    // and to the middle each frame, and lights it up only once four frames in a row have left it where it is: the
    // highlight never lands on the wrong row and never slides. A second at most; the reader scrolling, or leaving the
    // conversation, ends it without a highlight.
    private async Task<Views.MessageBubble?> SettleOnAsync(MessageItemViewModel target, Func<bool> away)
    {
        const int StillFrames = 4, MaxFrames = 60;
        double lastY = double.NaN, lastHeight = double.NaN;
        var still = 0;
        for (var frame = 0; frame < MaxFrames && still < StillFrames; frame++)
        {
            await Task.Delay(16);
            if (away() || (messageScroller ?? FindScrollViewer(MessageList)) is not { } viewer) return null;
            if (RealizedRowFor(target) is null)
            {
                still = 0; lastY = double.NaN;
                adjustingScroll = true;
                try { MessageList.ScrollIntoView(target, ScrollIntoViewAlignment.Leading); MessageList.UpdateLayout(); }
                finally { adjustingScroll = false; }
                continue;
            }
            CentreRealized(viewer, target);
            if (RealizedRowFor(target) is not FrameworkElement row) { still = 0; lastY = double.NaN; continue; }
            var y = row.TransformToVisual(viewer).TransformPoint(default).Y;
            still = Math.Abs(y - lastY) < .5 && Math.Abs(viewer.ExtentHeight - lastHeight) < .5 ? still + 1 : 0;
            lastY = y; lastHeight = viewer.ExtentHeight;
#if DEBUG
            if (still == 0) JumpTrace($"settle f={frame}");
#endif
        }
        var bubble = BubbleFor(target);
#if DEBUG
        ProbeSpotlightFound = bubble is null ? "never_realized" : still >= StillFrames ? "settled" : "unsettled";
#endif
        return bubble;
    }

    // The drawn row that holds this very message. ContainerFromItem can answer, right after a jump, with a recycled
    // container still showing another message (in the probe it holds a different row through a dozen dispatcher turns),
    // so the realized rows are searched for the one whose content is the message itself.
    internal Views.MessageBubble? BubbleFor(MessageItemViewModel row) =>
        RealizedRowFor(row) is { ContentTemplateRoot: Views.MessageBubble bubble } && ReferenceEquals(bubble.DataContext, row) ? bubble : null;
    internal SelectorItem? RealizedRowFor(MessageItemViewModel row)
    {
        if (MessageList.ItemsPanelRoot is not Panel panel) return null;
        foreach (var child in panel.Children)
            if (child is SelectorItem item && ReferenceEquals(item.Content, row)) return item;
        return null;
    }

    // An overlay anchored to the quote that was clicked (or to its message, from the message menu).
    private void ShowQuoteNotLoaded(MessageItemViewModel row)
    {
        var bubble = BubbleFor(row);
        FrameworkElement? anchor = bubble?.QuoteAnchor ?? bubble;
        if (anchor is not { IsLoaded: true }) return;
        quoteNotLoaded ??= new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            Content = new TextBlock { Text = QuoteNotLoadedText, TextWrapping = TextWrapping.Wrap, MaxWidth = 280 },
        };
        quoteNotLoaded.ShowAt(anchor);
    }

#if DEBUG
    private string? probeQuoteResult;
    internal string? ProbeQuoteResult => probeQuoteResult;
    internal bool ProbeQuoteNoteOpen => quoteNotLoaded?.IsOpen == true;
    internal void ProbeCloseQuoteNote() => quoteNotLoaded?.Hide();
    internal bool ProbeFollowingLatest => followLatest;
    internal bool ProbeQuoteJumpHold => quoteJumpHold;
    // Where the history was at each step of the latest jump, for the probe's failure messages; bounded, and started afresh
    // by each jump.
    internal readonly List<string> ProbeJumpTrace = [];
    internal void JumpTrace(string step)
    {
        if (messageScroller is not { } v || ProbeJumpTrace.Count >= 200) return;
        var panel = MessageList.ItemsPanelRoot as ItemsStackPanel;
        ProbeJumpTrace.Add($"{step}@{v.VerticalOffset:0}/{v.ScrollableHeight:0}[{panel?.FirstVisibleIndex}..{panel?.LastVisibleIndex}]");
    }
#endif
}
