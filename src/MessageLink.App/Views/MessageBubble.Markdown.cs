using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// A Hermes reply drawn from its Markdown, and its words fading in as it streams.
//
// The server shows a streaming reply by changing the same message about every 300 ms (HermesBackend.FillEvery), each time with all of
// it so far, and the row takes the new text in place (MessageItemViewModel.UpdateFrom). Drawn as it comes, each change would put a sentence on
// screen at once. So when the text this bubble already shows grows, the characters that are new fade in one word after another over
// about the time until the next change is due, each over FadeLength: the reply reads as written, not dropped in. The blocks are laid
// out whole each time, so the bubble grows by the lines a change brings while their words are still clear; the list follows the
// bottom as it always does (HistoryBottomAnchor). Only a reply growing in front of the reader fades: opening the conversation, or a
// row scrolled back into view, draws it whole. With animation effects off the words appear as they come.
public sealed partial class MessageBubble
{
    private static readonly TimeSpan FadeLength = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan FadePaceShortest = TimeSpan.FromMilliseconds(120), FadePaceLongest = TimeSpan.FromMilliseconds(600);
    // A change that brings more words than this (a report arriving whole) is shown at once.
    private const int FadeMostPieces = 400;
    private const double ItemIndent = 20;

    private string? markdownKey;
    private string? markdownText;
    private Brush? markdownInk;
    private int markdownShown;
    private long markdownGrewAt;
    // The fade under way: characters fadeFrom to fadeTo, fadeRate of them a second from fadeStarted.
    private Storyboard? fade;
    private int fadeFrom, fadeTo;
    private double fadeRate;
    private long fadeStarted;

    private static bool ShowsMarkdown(MessageItemViewModel item) =>
        MessageText.IsMarkdown(item.Message) && !item.IsLargeEmoji && !(item.AnswerInBubble && item.AnswerUri is not null);

    private void HideMarkdown()
    {
        if (markdownKey is null) return;
        StopFade();
        markdownKey = null; markdownText = null; markdownInk = null; markdownShown = 0;
        DropFlows("hidden");
        if (MarkdownBody is not null) { MarkdownBody.Children.Clear(); MarkdownBody.Visibility = Visibility.Collapsed; }
    }

    // The reply's text blocks now on screen, so one drawn again can say a selection went with it, and why.
    private readonly List<ReplyFlow> flows = [];
    private void DropFlows(string reason)
    {
        foreach (var flow in flows) flow.Dropped(reason);
        flows.Clear();
    }

    private void StopFade()
    {
        var board = fade;
        fade = null;
        board?.Stop();
    }

    private void ShowMarkdown(MessageItemViewModel item)
    {
        var text = item.Message.Text!;
        var key = item.Message.ChatId + "\n" + item.Message.Id;
        // The ink taken from the bubble's fill (SetInk), as its links are drawn. The theme's MessageTextBrush can't be handed to words made
        // here: its colour is a theme reference, which a TextBlock built in code resolves in the app's theme, not the window's, and a light
        // window on a dark system would draw these replies white on the light bubble. High contrast has no ink and keeps the theme's brush.
        var ink = linkInk is { } fill ? markdownInk as SolidColorBrush is { } kept && kept.Color == fill ? kept : new SolidColorBrush(fill) : MessageBody.Foreground;
        bool sameKey = key == markdownKey, sameInk = ReferenceEquals(ink, markdownInk), same = sameKey && sameInk;
        // The stream's end trims the reply it built: the same words, so nothing is drawn again and a fade still running finishes.
        if (same && markdownText is { } drawn && (text == drawn || text.TrimEnd() == drawn.TrimEnd())) { markdownText = text; return; }

        if (MarkdownBody is null) FindName(nameof(MarkdownBody));
        // The plain words are drawn afresh when this bubble next shows another message.
        renderedBody = null;
        MessageBody.Inlines.Clear();
        MessageBody.Visibility = Visibility.Collapsed;
        MarkdownBody!.Visibility = Visibility.Visible;

        var now = Stopwatch.GetTimestamp();
        var grew = same && markdownText is { } before && text.Length > before.TrimEnd().Length && text.StartsWith(before.TrimEnd(), StringComparison.Ordinal);
        // What is already fully drawn: everything shown before, less what a fade still running had not reached.
        var settled = markdownShown;
        if (fade is not null) settled = Math.Min(fadeTo, fadeFrom + (int)(Stopwatch.GetElapsedTime(fadeStarted, now).TotalSeconds * fadeRate));
        StopFade();
        var pace = grew ? Stopwatch.GetElapsedTime(markdownGrewAt, now) : TimeSpan.Zero;
        pace = pace < FadePaceShortest ? FadePaceShortest : pace > FadePaceLongest ? FadePaceLongest : pace;
        markdownGrewAt = now;
        markdownKey = key; markdownText = text; markdownInk = ink;

        var blocks = HermesMarkdown.Parse(text);
        var colour = linkInk ?? (ink as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Gray;
        var animate = grew && Motion.Enabled && IsLoaded && ink is SolidColorBrush;
        var painter = new MarkdownPainter(this, ink, colour, animate ? settled : int.MaxValue);
        // How many characters there are tells the pace; a first pass counts them, then they are drawn.
        var total = MarkdownPainter.Count(blocks);
        if (animate && total > settled) painter.Rate = (total - settled) / pace.TotalSeconds;
        DropFlows(!sameKey ? "row_reused" : grew ? "grew" : !sameInk ? "ink" : "text");
        MarkdownBody.Children.Clear();
        Draw(blocks, painter);
        markdownShown = painter.Offset;

        if (painter.Fading.Count == 0) return;
        if (painter.Fading.Count > FadeMostPieces) { foreach (var (brush, _) in painter.Fading) brush.Opacity = 1; return; }
        var board = new Storyboard();
        foreach (var (brush, begin) in painter.Fading)
        {
            var step = new DoubleAnimation { From = 0, To = 1, Duration = FadeLength, BeginTime = begin, EnableDependentAnimation = true };
            Storyboard.SetTarget(step, brush);
            Storyboard.SetTargetProperty(step, "Opacity");
            board.Children.Add(step);
        }
        // At its end every word is left solid as its own value, not as the animation's: words still clear when it stops would stay unseen.
        var fading = painter.Fading;
        board.Completed += (_, _) =>
        {
            foreach (var (brush, _) in fading) brush.Opacity = 1;
            board.Stop();
            if (ReferenceEquals(fade, board)) fade = null;
        };
        fade = board; fadeFrom = settled; fadeTo = painter.Offset; fadeRate = painter.Rate; fadeStarted = now;
        board.Begin();
    }

    // A reply is one RichTextBlock, so one drag selects it from its first word to its last as it does the plain words:
    // paragraphs, headings and list items, quotes, code and rules are all its paragraphs. Pieces in elements of their own would stop a drag
    // at every edge. What a paragraph can't draw itself (a quote's bar, code's tinted box, a rule's line) is drawn behind the words from
    // where the paragraphs were laid out (ReplyFlow.Decorate). Code wraps rather than scrolling sideways: a paragraph can't scroll on its
    // own, and a copy still gives its lines as written. Only a table stays an element of its own, a grid no text block can hold as words:
    // a drag stops at its edges.
    private const double QuoteIndent = 13, CodeInset = 10, CodePad = 8;

    private void Draw(IReadOnlyList<MarkdownBlock> blocks, MarkdownPainter painter)
    {
        MarkdownBlock? previous = null;
        ReplyFlow? flow = null;
        foreach (var block in blocks)
        {
            double gap = previous is null ? 0 : previous.Kind == MarkdownBlockKind.Item && block.Kind == MarkdownBlockKind.Item ? 4
                : block.Kind == MarkdownBlockKind.Heading ? 12 : 8;
            // A paragraph's bottom margin is not laid out, so the room under a code block's box comes before what follows it.
            if (previous?.Kind == MarkdownBlockKind.Code) gap += CodePad;
            if (block.Kind == MarkdownBlockKind.Table)
            {
                flow = null;
                FrameworkElement element = Table(block, painter);
                element.Margin = new Thickness(block.Depth * ItemIndent, block.Quote > 0 ? 0 : gap, 0, 0);
                // A quoted table sits inside its bars, the gap before it inside the bars it shares with what came before.
                var shared = previous is null ? 0 : Math.Min(previous.Quote, block.Quote);
                for (var level = block.Quote; level > 0; level--)
                    element = new Border
                    {
                        Child = element, BorderThickness = new Thickness(3, 0, 0, 0), BorderBrush = Tint(painter.Colour, 0x59),
                        Padding = new Thickness(10, level == shared ? gap : 0, 0, 0),
                        Margin = new Thickness(0, level == 1 && shared == 0 ? gap : 0, 0, 0),
                    };
                MarkdownBody!.Children.Add(element);
                previous = block;
                continue;
            }
            if (flow is null)
            {
                flow = new ReplyFlow(this, painter);
                flows.Add(flow);
                flow.Root.Margin = new Thickness(0, gap, 0, 0);
                MarkdownBody!.Children.Add(flow.Root);
                gap = 0;
            }
            flow.Add(block, block.Kind switch
            {
                MarkdownBlockKind.Code => Code(block, painter, gap),
                MarkdownBlockKind.Rule => Rule(block, gap),
                _ => Paragraph(block, painter, gap),
            });
            previous = block;
        }
    }

    // Where a block's words start: under its list item, inside its quotes.
    private static double Inset(MarkdownBlock block) => block.Depth * ItemIndent + block.Quote * QuoteIndent;

    // A paragraph, heading or list item. An item's marker hangs in the indent: the marker and a space are words (a copied list keeps
    // its bullets and numbers), then a blank as wide as the indent has left, so the item's first line starts where its wrapped lines do.
    private Paragraph Paragraph(MarkdownBlock block, MarkdownPainter painter, double gap)
    {
        var paragraph = new Paragraph();
        if (block.Kind == MarkdownBlockKind.Heading) paragraph.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var indent = Inset(block);
        if (block.Kind == MarkdownBlockKind.Item)
        {
            var marker = block.Marker ?? "•";
            // Measured with a no-break space, which a measure keeps where it drops a trailing ordinary one.
            var probe = new TextBlock { Text = marker + " ", FontSize = 14 };
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var hang = Math.Max(ItemIndent, Math.Ceiling(probe.DesiredSize.Width) + 2);
            painter.Add(paragraph.Inlines, new MessageTextRun(marker));
            paragraph.Inlines.Add(new Run { Text = " " });
            var rest = hang - probe.DesiredSize.Width;
            if (rest > 0.5) paragraph.Inlines.Add(new InlineUIContainer { Child = new Border { Width = rest, Height = 0 } });
            indent += hang;
            paragraph.TextIndent = -hang;
        }
        paragraph.Margin = new Thickness(indent, gap, 0, 0);
        foreach (var run in block.Runs) painter.Add(paragraph.Inlines, run);
        return paragraph;
    }

    // Code as written, a line a line, inset in the box drawn behind it; its spaces and blank lines are kept.
    private static Paragraph Code(MarkdownBlock block, MarkdownPainter painter, double gap)
    {
        var paragraph = new Paragraph
        {
            Margin = new Thickness(Inset(block) + CodeInset, gap + CodePad, CodeInset, 0),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13,
        };
        var lines = block.Code.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) { paragraph.Inlines.Add(new LineBreak()); painter.Skip(1); }
            // A blank line is two breaks in a row, which keep its height; a copy gives it back empty.
            if (lines[i].Length > 0) painter.Add(paragraph.Inlines, new MessageTextRun(lines[i], Code: true));
        }
        return paragraph;
    }

    // A rule is a short paragraph of one space, its line drawn across the middle of it.
    private static Paragraph Rule(MarkdownBlock block, double gap)
    {
        var paragraph = new Paragraph { Margin = new Thickness(Inset(block), gap, 0, 0), FontSize = 8, LineHeight = 9 };
        paragraph.Inlines.Add(new Run { Text = " " });
        return paragraph;
    }

    // One RichTextBlock of a reply's paragraphs, and behind it what they can't draw: each quote's bar, each code block's box, each rule's
    // line, placed from where the words were laid out each time its size changes (the width changing re-wraps them, a streamed change
    // lays out a new one).
    private sealed class ReplyFlow
    {
        private readonly MarkdownPainter painter;
        private readonly Canvas behind = new() { IsHitTestVisible = false };
        private readonly List<(Paragraph Paragraph, MarkdownBlock Block)> placed = [];

        public ReplyFlow(MessageBubble bubble, MarkdownPainter painter)
        {
            this.painter = painter;
            Text = new RichTextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 14, Foreground = painter.Ink };
            Text.ContextFlyout = null;
            Text.AddHandler(ContextRequestedEvent,
                new Windows.Foundation.TypedEventHandler<UIElement, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs>(bubble.Text_ContextRequested), true);
            Text.SizeChanged += (_, _) => Decorate();
            Text.AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(Pressed), true);
            Text.AddHandler(PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(Released), true);
            Text.AddHandler(PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(Moved), true);
            Text.SelectionChanged += SelectionMoved;
            Text.LostFocus += FocusLeft;
            Text.AddHandler(PointerExitedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => Lost()), true);
            // A drag that ends without a release here (the window lost the pointer) leaves no anchor behind for keys to move.
            Text.AddHandler(PointerCaptureLostEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => { dragging = false; pressAt = -1; pressPointer = null; pointer = null; }), true);
            Root = new Grid { Children = { behind, Text } };
        }

        // A drag selects from where it was pressed, so the press stays at one end of what it selects (give or take the
        // word it snaps to). A drag down in a long reply can also take the text above the press: in front of a press
        // left inside its own selection, this line says where the press landed, whether the reply moved under it and
        // how it was drawn. Offsets only, never the words.
        private const int JumpSlack = 40;
        private int pressAt = -1;
        private double pressTop;
        private FocusState pressFocus;
        // A press inside a selection leaves it as it was ("kept"); "new" is a selection this press made.
        private (int Start, int End) pressSelection;

        private double Top() => Text.TransformToVisual(null).TransformPoint(default).Y;

        // The text's own drag can keep an anchor at the reply's first character (start=0) even when the press found
        // where it landed and nothing moved, so the selection runs from the start to the pointer. While a drag is
        // under way the reply holds the anchor at the press itself, and the line also says what was selected before the
        // press.
        private TextPointer? pressPointer, pointer;
        private Windows.Foundation.Point pressPoint;
        private bool dragging, correcting;
        private int corrections;

        private void Pressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(Text);
            pressPointer = point.Properties.IsLeftButtonPressed ? Text.GetPositionFromPoint(point.Position) : null;
            pressAt = pressPointer?.Offset ?? -1;
            pointer = null;
            dragging = false;
            corrections = 0;
            pressTop = Top();
            pressPoint = point.Position;
            pressFocus = Text.FocusState;
            pressSelection = (Text.SelectionStart?.Offset ?? -1, Text.SelectionEnd?.Offset ?? -1);
            presses++;
            // A press is the person choosing again: what was selected before it is not put back.
            keptStart = keptEnd = null;
        }

        // Only a drag: a double or triple click selects around the press without moving, and stays as the text made it.
        private void Moved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var at = e.GetCurrentPoint(Text);
            if (pressAt < 0 || !at.Properties.IsLeftButtonPressed) { Lost(); return; }
            // A click that wobbles a pixel or two is still a click (Windows' own drag threshold is 4 pixels).
            if (!dragging && Math.Abs(at.Position.X - pressPoint.X) < 4 && Math.Abs(at.Position.Y - pressPoint.Y) < 4) return;
            dragging = true;
            pointer = Text.GetPositionFromPoint(at.Position);
            Hold();
        }

        private void SelectionMoved(object sender, RoutedEventArgs e)
        {
            if (dragging && !correcting) Hold();
            Remember();
        }

        // Selected words are highlighted only while the text has focus, and Ctrl+C copies from wherever focus is, so a
        // selection is as good as gone the moment focus leaves (a click in the message box, as in any window, but a
        // selection can also vanish on its own). Each such loss is logged with where focus went and how (pointer,
        // keyboard, or the app's own Programmatic move), or why the reply was drawn again, so the cause is named before
        // anything takes focus back.
        private TextPointer? keptStart, keptEnd;
        private long keptAt;

        private void Remember()
        {
            if (Text.SelectionStart is { } first && Text.SelectionEnd is { } last && last.Offset > first.Offset)
            {
                if (keptStart is null) { keptAt = Stopwatch.GetTimestamp(); restores = 0; }
                (keptStart, keptEnd) = (first, last);
                return;
            }
            Lost();
        }

        // Cleared with no press here: a link changing to its hover look clears the whole text's selection inside
        // Windows' rich text, without a SelectionChanged (the selection vanishes as the pointer crosses a link). So the
        // pointer moving over the text checks too, and the selection is put back. A click clears it before the press
        // reaches this reply's handler, so the restore waits for that input to finish and stands down when a press
        // came.
        private void Lost()
        {
            if (restoring || keptStart is not { } start || keptEnd is not { } end) return;
            if (Text.SelectionStart is { } first && Text.SelectionEnd is { } last && last.Offset > first.Offset) return;
            // While a press is under way the selection is the person's to change (a click inside it clears it, in Released).
            if (pressAt >= 0) { keptStart = keptEnd = null; return; }
            var presses = this.presses;
            Text.DispatcherQueue.TryEnqueue(() =>
            {
                if (presses != this.presses || pressAt >= 0 || Text.XamlRoot is null) { keptStart = keptEnd = null; return; }
                restoring = true;
                try { Text.Select(start, end); }
                catch (Exception) { keptStart = keptEnd = null; }
                finally { restoring = false; }
                if (restores++ == 0) MessageLink.App.Services.AppLog.Write(
                    $"hermes selection restored after_ms={(long)Stopwatch.GetElapsedTime(keptAt).TotalMilliseconds} length={end.Offset - start.Offset}");
            });
        }
        private bool restoring;
        private int presses, restores;

        private void FocusLeft(object sender, RoutedEventArgs e)
        {
            if (keptStart is not { } start || keptEnd is not { } end) return;
            // Deferred: focus has left, but the element taking it is only known once the move completes.
            Text.DispatcherQueue.TryEnqueue(() =>
            {
                var focused = Text.XamlRoot is { } root ? Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) as UIElement : null;
                if (ReferenceEquals(focused, Text)) return;
                MessageLink.App.Services.AppLog.Write($"hermes selection hidden to={Describe(focused)} state={focused?.FocusState ?? FocusState.Unfocused} " +
                    $"after_ms={(long)Stopwatch.GetElapsedTime(keptAt).TotalMilliseconds} length={end.Offset - start.Offset}");
            });
        }

        private static string Describe(UIElement? element) => element switch
        {
            null => "none",
            FrameworkElement { Name: { Length: > 0 } name } => element.GetType().Name + ":" + name,
            _ => element.GetType().Name,
        };

        // The reply drawn again or its row given to another message: its selection goes with the old text.
        public void Dropped(string reason)
        {
            if (keptStart is not { } start || keptEnd is not { } end) return;
            keptStart = keptEnd = null;
            MessageLink.App.Services.AppLog.Write($"hermes selection hidden to=redrawn reason={reason} " +
                $"after_ms={(long)Stopwatch.GetElapsedTime(keptAt).TotalMilliseconds} length={end.Offset - start.Offset}");
        }

        // A drag's selection has its press at one end, give or take the word it snaps to. One that runs well past the press on both
        // sides, or ends well before it, kept another anchor: it becomes the press to the pointer. (A press inside a selection keeps
        // that selection whole as the pointer moves, so the pointer's own position is the other end, not the selection's.)
        private void Hold()
        {
            if (pressPointer is not { } press || Text.SelectionStart is not { } first || Text.SelectionEnd is not { } last) return;
            // Once held, the drag stays held to its release: the text's own drag no longer moves a selection it didn't make.
            var kept = (first.Offset, last.Offset) == pressSelection && first.Offset < pressAt && pressAt < last.Offset;
            if (corrections == 0 && !kept && !(first.Offset < pressAt - JumpSlack && last.Offset > pressAt + JumpSlack) && last.Offset >= pressAt - JumpSlack) return;
            var end = pointer ?? last;
            var (from, to) = end.Offset < pressAt ? (end, press) : (press, end);
            correcting = true;
            try { Text.Select(from, to); corrections++; }
            catch (Exception) { }
            finally { correcting = false; }
        }

        private void Released(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var at = pressAt;
            if (at >= 0 && dragging) Hold();
            // A click inside a selection clears it, as text does everywhere else in Windows; the rich text leaves it as
            // it was. Only a left click with no drag: the right button opens the menu with Copy selection.
            else if (at >= 0 && pressPointer is { } spot && pressSelection.Start < at && at < pressSelection.End &&
                (Text.SelectionStart?.Offset ?? -1, Text.SelectionEnd?.Offset ?? -1) == pressSelection)
            {
                // Forgotten first: the rich text reports this change after the press has ended, which the restore would take for a loss.
                keptStart = keptEnd = null;
                try { Text.Select(spot, spot); } catch (Exception) { }
            }
            pressAt = -1;
            pressPointer = null;
            dragging = false;
            if (at < 0 || corrections == 0 || Text.SelectionStart is not { } first || Text.SelectionEnd is not { } last) return;
            var release = Text.GetPositionFromPoint(e.GetCurrentPoint(Text).Position)?.Offset ?? -1;
            MessageLink.App.Services.AppLog.Write($"hermes selection jump held press={at} before={pressSelection.Start}-{pressSelection.End} " +
                $"start={first.Offset} end={last.Offset} release={release} corrections={corrections} length={Text.ContentEnd.Offset} " +
                $"blocks={placed.Count} moved={Math.Round(Top() - pressTop)} focus={pressFocus} word_pieces={painter.Fading.Count}");
        }

        public Grid Root { get; }
        public RichTextBlock Text { get; }

        public void Add(MarkdownBlock block, Paragraph paragraph)
        {
            Text.Blocks.Add(paragraph);
            placed.Add((paragraph, block));
            // A reply ending in code keeps the room under its box.
            Text.Margin = new Thickness(0, 0, 0, block.Kind == MarkdownBlockKind.Code ? CodePad : 0);
        }

        // Each block's top and bottom as laid out: its first character's top and its last one's bottom.
        private static (double Top, double Bottom) Span(Paragraph paragraph)
        {
            var first = paragraph.ContentStart.GetCharacterRect(LogicalDirection.Forward);
            var last = paragraph.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
            return (first.Top, Math.Max(first.Bottom, last.Bottom));
        }

        private void Decorate()
        {
            behind.Children.Clear();
            var width = Text.ActualWidth;
            if (placed.Count == 0 || width <= 0) return;
            var spans = new (double Top, double Bottom)[placed.Count];
            for (var i = 0; i < placed.Count; i++)
            {
                var (paragraph, block) = placed[i];
                var (top, bottom) = Span(paragraph);
                // A code block's box takes in the room around its lines, and its quote's bar runs alongside the box.
                if (block.Kind == MarkdownBlockKind.Code) { top -= CodePad; bottom += CodePad; }
                spans[i] = (top, bottom);
                var left = Inset(block);
                if (block.Kind == MarkdownBlockKind.Code)
                    Place(new Rectangle { Width = Math.Max(0, width - left), Height = bottom - top, RadiusX = 6, RadiusY = 6, Fill = Tint(painter.Colour, 0x14) }, left, top);
                else if (block.Kind == MarkdownBlockKind.Rule)
                    Place(new Rectangle { Width = Math.Max(48, width - left), Height = 1, Fill = Tint(painter.Colour, 0x40) }, left, Math.Round((top + bottom) / 2));
            }
            // A bar a quote level, unbroken down the blocks next to each other that are inside it; the gap before a quote is outside it.
            var deepest = placed.Max(entry => entry.Block.Quote);
            for (var level = 1; level <= deepest; level++)
                for (var i = 0; i < placed.Count; i++)
                {
                    if (placed[i].Block.Quote < level) continue;
                    var end = i;
                    while (end + 1 < placed.Count && placed[end + 1].Block.Quote >= level) end++;
                    Place(new Rectangle { Width = 3, Height = Math.Max(0, spans[end].Bottom - spans[i].Top), Fill = Tint(painter.Colour, 0x59) },
                        (level - 1) * QuoteIndent, spans[i].Top);
                    i = end;
                }
        }

        private void Place(FrameworkElement element, double left, double top)
        {
            Canvas.SetLeft(element, left);
            Canvas.SetTop(element, top);
            behind.Children.Add(element);
        }
    }

    private FrameworkElement Table(MarkdownBlock block, MarkdownPainter painter)
    {
        var grid = new Grid();
        var rows = block.Rows ?? [];
        var columns = rows.Count == 0 ? 0 : rows[0].Count;
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < columns; c++)
            {
                var words = Words(painter);
                words.MaxWidth = 280;
                words.TextAlignment = block.Align.Length > c && block.Align[c] == 'r' ? TextAlignment.Right
                    : block.Align.Length > c && block.Align[c] == 'c' ? TextAlignment.Center : TextAlignment.Left;
                if (r == 0) words.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                foreach (var run in rows[r][c]) painter.Add(words.Inlines, run);
                var cell = new Border
                {
                    Child = words, Padding = new Thickness(10, 5, 10, 5),
                    BorderThickness = new Thickness(0, r == 0 ? 0 : 1, 0, 0), BorderBrush = Tint(painter.Colour, 0x26),
                    Background = r == 0 ? Tint(painter.Colour, 0x0F) : null,
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return new Border
        {
            CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = Tint(painter.Colour, 0x26),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new ScrollViewer
            {
                Content = grid, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
        };
    }

    // Words as the bubble's own are: selectable, in its colour, and with the message's menu rather than the text's (Text_ContextRequested).
    private TextBlock Words(MarkdownPainter painter)
    {
        var words = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 14, Foreground = painter.Ink };
        words.ContextFlyout = null;
        words.AddHandler(ContextRequestedEvent,
            new Windows.Foundation.TypedEventHandler<UIElement, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs>(Text_ContextRequested), true);
        return words;
    }

    private static SolidColorBrush Tint(Windows.UI.Color colour, byte alpha) => new(Windows.UI.Color.FromArgb(alpha, colour.R, colour.G, colour.B));

    // Puts runs into the blocks, counting the characters it draws; those from `from` on each get their own brush, faded in later.
    private sealed class MarkdownPainter(MessageBubble bubble, Brush ink, Windows.UI.Color colour, int from)
    {
        public Brush Ink { get; } = ink;
        public Windows.UI.Color Colour { get; } = colour;
        public double Rate { get; set; }
        public int Offset { get; private set; }
        public List<(SolidColorBrush Brush, TimeSpan Begin)> Fading { get; } = [];

        public static int Count(IReadOnlyList<MarkdownBlock> blocks)
        {
            var count = 0;
            foreach (var block in blocks)
            {
                count += block.Kind switch
                {
                    MarkdownBlockKind.Code => block.Code.Length,
                    MarkdownBlockKind.Item => (block.Marker ?? "•").Length + Shown(block.Runs),
                    MarkdownBlockKind.Table => (block.Rows ?? []).Sum(row => row.Sum(Shown)),
                    _ => Shown(block.Runs),
                };
            }
            return count;
        }
        private static int Shown(IReadOnlyList<MessageTextRun> runs) => runs.Sum(run => (run.Link is { } uri ? Shortened(run.Text, uri) : run.Text).Length);

        // Characters counted (Count) but drawn as no run: a code block's line breaks.
        public void Skip(int count) => Offset += count;

        public void Add(InlineCollection into, MessageTextRun part)
        {
            var text = part.Link is { } uri ? Shortened(part.Text, uri) : part.Text;
            var start = Offset;
            Offset += text.Length;
            var target = into;
            Hyperlink? link = null;
            if (part.Link is { } address && LinkTo(address) is { } made)
            {
                link = made;
                ToolTipService.SetToolTip(link, address.AbsoluteUri);
                bubble.PaintLink(link);
                into.Add(link);
                target = link.Inlines;
            }
            if (Rate <= 0 || Offset <= from) { target.Add(Styled(text, part, null)); return; }
            var cut = Math.Max(0, from - start);
            if (cut > 0) target.Add(Styled(text[..cut], part, null));
            // One brush a word, the spaces after it with it, so the words come one at a time.
            for (var i = cut; i < text.Length;)
            {
                var end = i;
                while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
                while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
                var brush = new SolidColorBrush(Colour) { Opacity = 0 };
                Fading.Add((brush, TimeSpan.FromSeconds((start + i - from) / Rate)));
                target.Add(Styled(text[i..end], part, brush));
                i = end;
            }
        }

        private static Run Styled(string text, MessageTextRun part, Brush? brush)
        {
            var run = new Run { Text = text };
            if (part.Bold) run.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            if (part.Italic) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
            // A size down, so code in a sentence sits at the height of the words around it.
            if (part.Code) { run.FontFamily = new FontFamily("Cascadia Mono, Consolas"); run.FontSize = 13; }
            if (part.Strike) run.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
            if (brush is not null) run.Foreground = brush;
            return run;
        }
    }
}
