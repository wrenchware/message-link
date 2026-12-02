using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// A message's reactions, placed as Messages for Web places them: on the message's bottom corner, each in its own round
// badge as Google Messages draws them (ReactionNotch, in MessageBubble.xaml), kept in step with its row by hand rather
// than bound. The strip springs in with the first reaction and shrinks out with the last (Motion.Pop, Motion.Shrink), a
// reaction added beside others springs in as they glide aside, one taken away shrinks out as they close up, and one
// this person just made here bursts as it lands. Bound, every change would rebuild every chip and each would just
// appear. A bubble drawing another message (a recycled row), or drawn for the first time, shows its reactions as they
// are.
public sealed partial class MessageBubble
{
    private MessageItemViewModel? reactionsRow;
    private IReadOnlyList<ReactionChip>? reactionsShown;
    // Chips taken away, still shrinking; one that comes back meanwhile stays. The whole strip, when its last chip went.
    private readonly HashSet<string> shrinking = [];
    private bool notchLeaving;
    // The reaction this person just made on this message from here, to burst when it lands (MarkOwnReaction).
    private string? ownReaction;
    private bool notchHooked;
    // Every badge on this bubble shares these, so a change of theme or background repaints them all at once.
    private readonly SolidColorBrush reactionBadge = new();
    private readonly SolidColorBrush reactionBadgeEdge = new(Microsoft.UI.Colors.Transparent);

    // Called as a reaction is sent from this bubble's chip, toolbar or menu: it bursts when it shows.
    private void MarkOwnReaction(string emoji) => ownReaction = emoji;

    private void ReactionBadge_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is not Border badge) return;
        badge.Background = reactionBadge;
        badge.BorderBrush = reactionBadgeEdge;
    }

    // The badges' colour, from the incoming bubble of this theme and background (BubbleColours.ReactionBadge). High contrast
    // draws them in the window's own colours, ringed in its text colour so each still shows as a badge.
    private void PaintReactionBadges(bool dark, bool highContrast)
    {
        var (fill, edge) = (BubblePalette.ReactionBadge(dark), Microsoft.UI.Colors.Transparent);
        if (highContrast)
        {
            var settings = new Windows.UI.ViewManagement.UISettings();
            (fill, edge) = (settings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background), settings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground));
        }
        if (reactionBadge.Color != fill) reactionBadge.Color = fill;
        if (reactionBadgeEdge.Color != edge) reactionBadgeEdge.Color = edge;
    }

    private void ShowReactions(MessageItemViewModel? row)
    {
        var chips = row?.ReactionChips ?? [];
        // The strip is made with the first reaction this container draws (LoadParts); until then there is nothing to take away.
        if (ReactionHost is null) { reactionsRow = row; reactionsShown = chips; return; }
        HookNotch();
        if (ReferenceEquals(row, reactionsRow) && ReferenceEquals(chips, reactionsShown)) return;
        var animate = IsLoaded && Motion.Enabled && row is not null && ReferenceEquals(row, reactionsRow) && reactionsShown is not null;
        reactionsRow = row;
        reactionsShown = chips;
        var items = ReactionStrip.Items;
        if (!animate)
        {
            shrinking.Clear();
            notchLeaving = false;
            ownReaction = null;
            Motion.Unpop(ReactionNotch);
            items.Clear();
            foreach (var chip in chips) items.Add(chip);
            ReactionHost.Visibility = chips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            PlaceNotch();
            return;
        }
        var wanted = chips.Select(chip => chip.Emoji).ToHashSet();
        var appearing = ReactionHost.Visibility != Visibility.Visible;
        var before = chips.Any(chip => IndexOfChip(chip.Emoji) < 0) ? ChipPositions() : null;
        // Each wanted chip in its place: kept (its people may have changed), brought back from shrinking, or new after the
        // chip before it.
        var added = new List<ReactionChip>();
        var after = -1;
        foreach (var chip in chips)
        {
            var index = IndexOfChip(chip.Emoji);
            if (index >= 0)
            {
                if (shrinking.Remove(chip.Emoji) && ReactionStrip.ContainerFromIndex(index) is UIElement back) { Motion.Unpop(back); back.IsHitTestVisible = true; }
                if (!Equals(items[index], chip)) items[index] = chip;
                after = index;
                continue;
            }
            items.Insert(++after, chip);
            added.Add(chip);
        }
        if (wanted.Count > 0 && notchLeaving) { notchLeaving = false; Motion.Unpop(ReactionNotch); appearing = false; }
        var gone = items.OfType<ReactionChip>().Where(item => !wanted.Contains(item.Emoji) && !shrinking.Contains(item.Emoji)).ToList();
        if (wanted.Count == 0) { if (gone.Count > 0) ShrinkNotch(); }
        else foreach (var chip in gone) ShrinkChip(chip);
        if (added.Count == 0) return;
        ReactionHost.Visibility = Visibility.Visible;
        // Laid out now, before the frame that draws them, so nothing shows in its new place first.
        UpdateLayout();
        PlaceNotch();
        UpdateLayout();
        if (appearing) Motion.Pop(ReactionNotch);
        else
        {
            foreach (var chip in added) if (ReactionStrip.ContainerFromItem(chip) is FrameworkElement container) Motion.Pop(container);
            if (before is not null) GlideChips(before, added);
        }
        if (ownReaction is { } own && added.FirstOrDefault(chip => chip.Emoji == own) is { } mine && ReactionStrip.ContainerFromItem(mine) is FrameworkElement landed)
        {
            ownReaction = null;
            Burst(landed);
        }
    }

    // The last reaction taken away: the whole strip shrinks out, then goes.
    private void ShrinkNotch()
    {
        notchLeaving = true;
        Motion.Shrink(ReactionNotch, () =>
        {
            if (!notchLeaving) return;
            notchLeaving = false;
            shrinking.Clear();
            ReactionStrip.Items.Clear();
            ReactionHost.Visibility = Visibility.Collapsed;
            Motion.Unpop(ReactionNotch);
            SetToolbarVisibility();
        });
    }

    private void ShrinkChip(ReactionChip chip)
    {
        shrinking.Add(chip.Emoji);
        if (ReactionStrip.ContainerFromItem(chip) is not FrameworkElement container) { RemoveChip(chip); return; }
        container.IsHitTestVisible = false;
        Motion.Shrink(container, () => { if (shrinking.Remove(chip.Emoji)) RemoveChip(chip); });
    }

    // Gone once shrunk: the chips after it glide into its place.
    private void RemoveChip(ReactionChip chip)
    {
        var index = IndexOfChip(chip.Emoji);
        if (index < 0) return;
        var before = ChipPositions();
        ReactionStrip.Items.RemoveAt(index);
        UpdateLayout();
        PlaceNotch();
        UpdateLayout();
        GlideChips(before, []);
    }

    private int IndexOfChip(string emoji)
    {
        var items = ReactionStrip.Items;
        for (var i = 0; i < items.Count; i++) if (items[i] is ReactionChip chip && chip.Emoji == emoji) return i;
        return -1;
    }

    // Where each chip stands across the message, by its emoji: measured from the canvas the strip hangs on, which stays put
    // as the strip grows and shrinks.
    private Dictionary<string, double> ChipPositions()
    {
        var positions = new Dictionary<string, double>();
        for (var i = 0; i < ReactionStrip.Items.Count; i++)
            if (ReactionStrip.Items[i] is ReactionChip chip && ReactionStrip.ContainerFromIndex(i) is UIElement container)
                positions[chip.Emoji] = container.TransformToVisual(ReactionHost).TransformPoint(default).X;
        return positions;
    }

    private void GlideChips(Dictionary<string, double> before, IReadOnlyCollection<ReactionChip> added)
    {
        for (var i = 0; i < ReactionStrip.Items.Count; i++)
        {
            if (ReactionStrip.Items[i] is not ReactionChip chip || added.Contains(chip) || !before.TryGetValue(chip.Emoji, out var was)) continue;
            if (ReactionStrip.ContainerFromIndex(i) is not UIElement container) continue;
            var moved = was - container.TransformToVisual(ReactionHost).TransformPoint(default).X;
            if (Math.Abs(moved) > .5) Motion.SlideFromX(container, (float)moved, 220);
        }
    }

    // The strip on the message's bottom corner, 4 px in from its end: the far corner of a received message, the near one of
    // a sent one, as Messages for Web places it. Measured from what the message ends with (its photos, else its bubble);
    // one wider than the message hangs past it on the open side rather than off the screen's edge.
    private void PlaceNotch()
    {
        if (ReactionHost is not { Visibility: Visibility.Visible }) return;
        var anchor = Images.Visibility == Visibility.Visible && Images.Children.Count > 0 && Images.ActualWidth > 0 ? (FrameworkElement)Images : Bubble;
        var width = ReactionNotch.ActualWidth > 0 ? ReactionNotch.ActualWidth : ReactionNotch.DesiredSize.Width;
        var left = reactionsRow?.IsOutgoing == true
            ? Math.Min(4 - anchor.ActualWidth, -width - 4)
            : Math.Max(anchor.ActualWidth - width - 4, 4);
        if (Canvas.GetLeft(ReactionNotch) != left) Canvas.SetLeft(ReactionNotch, left);
        // The badge's top 8 px over the message's own bottom edge, a third of it, as Google Messages overlaps its own,
        // and the rest in the canvas's 16 px below. Measured from the edge itself: the empty photo row and the spacing
        // between them would put a fixed offset 2 px over it.
        var top = anchor.TransformToVisual(ReactionHost).TransformPoint(new(0, anchor.ActualHeight)).Y - 8;
        if (Canvas.GetTop(ReactionNotch) != top) Canvas.SetTop(ReactionNotch, top);
    }

    private void HookNotch()
    {
        if (notchHooked) return;
        notchHooked = true;
        Bubble.SizeChanged += (_, _) => PlaceNotch();
        Images.SizeChanged += (_, _) => PlaceNotch();
        ReactionNotch.SizeChanged += (_, _) => PlaceNotch();
    }

    // Six sparks out of a reaction this person just made, 16 px out over half a second.
    private static readonly Windows.UI.Color[] Sparks =
    [
        Windows.UI.Color.FromArgb(255, 0xFF, 0xD5, 0x4F), Windows.UI.Color.FromArgb(255, 0xFF, 0x8A, 0x65), Windows.UI.Color.FromArgb(255, 0x81, 0xD4, 0xFA),
        Windows.UI.Color.FromArgb(255, 0xCE, 0x93, 0xD8), Windows.UI.Color.FromArgb(255, 0xA5, 0xD6, 0xA7), Windows.UI.Color.FromArgb(255, 0xFF, 0xF5, 0x9D),
    ];

    private void Burst(FrameworkElement chip)
    {
        if (!Motion.Enabled) return;
        var centre = chip.TransformToVisual(ReactionHost).TransformPoint(new(chip.ActualWidth / 2, chip.ActualHeight / 2));
        for (var i = 0; i < Sparks.Length; i++)
        {
            var dot = new Ellipse { Width = 5, Height = 5, Fill = new SolidColorBrush(Sparks[i]), IsHitTestVisible = false };
            Canvas.SetLeft(dot, centre.X - 2.5);
            Canvas.SetTop(dot, centre.Y - 2.5);
            ReactionHost.Children.Add(dot);
            var angle = i * Math.PI * 2 / Sparks.Length;
            Motion.Fly(dot, new((float)(Math.Cos(angle) * 16), (float)(Math.Sin(angle) * 16)), 500, () => ReactionHost.Children.Remove(dot));
        }
    }

    // One emoji to pick, as the reaction flyout draws its row.
    private static Button ReactionTile(object content) => new()
    {
        Content = content, FontSize = 22, Width = 44, Height = 44, Padding = new Thickness(4),
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
    };

    // Google Messages' smile+, drawn as one shape: the face's ring opens around a plus at its lower right, as Fluent's
    // emoji-add draws it. Two stacked font glyphs (Emoji2 under a bold Add) never matched in weight or position.
    private const string MoreReactionsPath =
        "F1 M11.19,16.17 A7.5,7.5 0 1 1 16.17,11.19 L14.98,10.83 A6.25,6.25 0 1 0 10.83,14.98 Z " +
        "M10.385,15.58 A0.625,0.625 0 1 1 11.635,15.58 A0.625,0.625 0 1 1 10.385,15.58 Z " +
        "M14.955,11.01 A0.625,0.625 0 1 1 16.205,11.01 A0.625,0.625 0 1 1 14.955,11.01 Z " +
        "M5.55,7.5 A0.95,0.95 0 1 1 7.45,7.5 A0.95,0.95 0 1 1 5.55,7.5 Z " +
        "M10.55,7.5 A0.95,0.95 0 1 1 12.45,7.5 A0.95,0.95 0 1 1 10.55,7.5 Z " +
        "M5.64,10.85 A4.1,4.1 0 0 0 12.36,10.85 L11.33,10.13 A2.85,2.85 0 0 1 6.67,10.13 Z " +
        "M5.525,10.49 A0.625,0.625 0 1 0 6.775,10.49 A0.625,0.625 0 1 0 5.525,10.49 Z " +
        "M11.225,10.49 A0.625,0.625 0 1 0 12.475,10.49 A0.625,0.625 0 1 0 11.225,10.49 Z " +
        "M13,14.875 H18 V16.125 H13 Z M14.875,13 H16.125 V18 H14.875 Z";

    private static FrameworkElement MoreReactionsGlyph() => new Viewbox
    {
        Width = 26, Height = 26, IsHitTestVisible = false,
        Child = new PathIcon
        {
            Width = 20, Height = 20,
            Data = (Microsoft.UI.Xaml.Media.Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Microsoft.UI.Xaml.Media.Geometry), MoreReactionsPath),
        },
    };

    // An emoji chosen from every emoji: one already this person's takes it away, as Google Messages does; any other is added.
    private Task ReactWithAsync(MessageActionsViewModel actions, MessageLink.Core.Messaging.ChatMessage message,
        MessageLink.Core.Services.MessageActionOptions options, string key, MessageLink.Presentation.Services.ProfileEpoch? profile)
    {
        if (options.Own(key) is { } mine) return actions.ReactAsync(message, mine, true, profile);
        MarkOwnReaction(key);
        return actions.ReactAsync(message, key, false, profile);
    }

    // The message menu's More reactions: every emoji, in a flyout of its own over the message.
    private void ShowEveryReaction(FrameworkElement anchor, MessageActionsViewModel actions, MessageLink.Core.Messaging.ChatMessage message,
        MessageLink.Core.Services.MessageActionOptions options, MessageLink.Presentation.Services.ProfileEpoch? profile)
    {
        var flyout = new Flyout();
        var every = new ReactionEmojiPicker(App.Ports.State, key => { flyout.Hide(); _ = ReactWithAsync(actions, message, options, key, profile); });
        flyout.Content = every.Content;
        flyout.Opened += async (_, _) => { flyoutOpen = true; SetToolbarVisibility(); every.Focus(); await every.LoadAsync(); };
        flyout.Closed += (_, _) => { flyoutOpen = false; pointerOver = false; keyboardWithin = HasKeyboardFocus(); SetToolbarVisibility(); };
        flyout.ShowAt(anchor);
    }
}
