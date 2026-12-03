using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.ViewModels;
using Windows.System;

namespace MessageLink.App.Views;

/// <summary>"Always send with" asked for (Pinned) or cleared, for this route.</summary>
public sealed record RoutePinRequest(ConversationMember Member, bool Pinned);

// Shared by the real composer and the offline native layout probe. The swap arrows alone, as the emoji button beside them:
// the Send button's colour, the empty box's words and Send's change-of-service card say where a message goes. "Choose service" in words while no route
// is selected; each service's mark when open.
public sealed class SendingServicePicker : Button
{
    // 10 px from the arrows (the panel's 6 and 4 of its own): the words are only ever "Choose service", and closer they read as one with the arrows.
    private readonly TextBlock label = new() { FontSize = 12, MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis, Text = "Choose service",
        Margin = new Thickness(0, 0, 4, 0) };
    // Shown while the selected route is the merged conversation's "Always send with" one. Collapsed otherwise, so an
    // unpinned picker takes no room for it.
    private readonly FontIcon pin = new() { Glyph = ((char)0xE718).ToString(), FontSize = 12, Visibility = Visibility.Collapsed };
    // Windows' own swap arrows in place of a chevron, like the Android composer's route button. 16 px, as
    // the paperclip, emoji and mic beside it.
    private readonly FontIcon swap = new() { Glyph = ((char)0xE8AB).ToString(), FontSize = 16 };
    private readonly Flyout choices = new() { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedRight };
    private ConversationMember[] members = [];
    private string? selectedId;
    // Who "Always send with <service> to <name>" names; null leaves the choice out (the layout probe's plain picker).
    private string? person;
    // The open list's selected row, focused once the flyout has opened: before then it is not in the tree, Focus does nothing,
    // and the flyout puts focus on its first row, so the highlight would sit on another service than the check.
    private Control? focusOnOpen;
    public event EventHandler<ConversationMember>? RouteSelected;
    public event EventHandler<RoutePinRequest>? PinChanged;
#if DEBUG
    internal FrameworkElement? ProbeChoices => choices.Content as FrameworkElement;
    internal DelayedToolTip? ProbeHint { get; private set; }
    internal bool ProbePinShown => pin.Visibility == Visibility.Visible;
    internal bool ProbeLabelShown => label.Visibility == Visibility.Visible;
    internal CheckBox? ProbePinChoice { get; private set; }
#endif

    public SendingServicePicker()
    {
        // The composer's rail look (rounded 4 px, the subtle hover the emoji and mic buttons have, chrome-coloured glyph).
        // A Button subclass misses the app's implicit Button style and falls back to a square, brighter hover.
        if (ThemeResources.FindStyle("RailButton") is { } style) Style = style;
        // RailButton is a fixed 36 px square; the picker is the composer row's 32 px, wider only for the pin or "Choose service".
        Width = double.NaN; Height = 32; MinWidth = 32; Padding = new Thickness(6);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        // RailButton keeps its resting look when disabled; the picker dims while a reply holds the route.
        IsEnabledChanged += (_, _) => content.Opacity = IsEnabled ? 1 : 0.6;
        AutomationProperties.SetAccessibilityView(pin, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        content.Children.Add(pin);
        content.Children.Add(label);
        content.Children.Add(swap);
        Content = content;
        AutomationProperties.SetAcceleratorKey(this, "Alt+Down");
        Click += (_, _) => OpenChoices();
        Unloaded += (_, _) => choices.Hide();
        // Programmatic: the focus rectangle shows only after keyboard use, as Windows' own menus do.
        choices.Opened += (_, _) => focusOnOpen?.Focus(FocusState.Programmatic);
    }

    public void Update(IReadOnlyList<ConversationMember> routes, string? selected, bool canChoose, string? person = null)
    {
        if (!members.SequenceEqual(routes) || selectedId != selected || !canChoose) choices.Hide();
        members = routes.ToArray(); selectedId = selected; this.person = person;
        var member = members.FirstOrDefault(m => m.Id == selected);
        // The tooltip and the name read out keep the service, with the number when two routes share one.
        var route = member?.RouteTo(members) ?? "Choose service";
        label.Visibility = member is null ? Visibility.Visible : Visibility.Collapsed;
        var pinned = member?.IsPinned == true;
        pin.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
        IsEnabled = canChoose && members.Length > 0;
        var hint = !canChoose ? $"Reply uses {route}. Cancel the reply to change service."
            : pinned ? $"Always sends with {route} · Change service (Alt+Down)" : $"Send using {route} · Change service (Alt+Down)";
        ToolTipService.SetToolTip(this, hint);
        AutomationProperties.SetName(this, hint);
    }

    public bool OpenChoices()
    {
        if (!IsEnabled || !IsLoaded || members.Length == 0) return false;
        var panel = new StackPanel { Spacing = 2, Width = Math.Clamp((XamlRoot?.Size.Width ?? 360) - 72, 200, 300) };
        panel.Children.Add(new TextBlock { Text = "Send using", FontSize = 12, Opacity = .7, Margin = new Thickness(8, 0, 8, 6) });
        var buttons = new List<Control>();
        foreach (var member in members)
        {
            // The service's own flat mark at 20 px, so a row keeps a menu's 32 px. A 28 px ServiceBadge makes rows tall
            // and looks uneven; the four PNGs fill their canvases alike (75 to 79 percent), so one size reads even.
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(20) });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var mark = MainWindow.ServiceIcon(member.Network, 20);
            ((FrameworkElement)mark).VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetAccessibilityView(mark, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            row.Children.Add(mark);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            text.Children.Add(new TextBlock { Text = member.DisplayRoute, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            // Two routes with one name (the person's two numbers on one Voice account) are told apart by the number or
            // handle, else by kind (RCS or SMS, Encrypted); the label ("Google Voice · Alex") would repeat too. It is the
            // fallback when nothing differs.
            var twin = member.IsAmbiguous(members);
            var second = twin ? member.DistinctDetail(members) ?? member.Label : null;
            // "Last message" says why a reply goes there by default.
            var detail = string.Join(" · ", new[] { second, member.IsLastIncoming ? "Last message" : null }.OfType<string>());
            if (detail.Length > 0)
                text.Children.Add(new TextBlock { Text = detail, FontSize = 11, Opacity = .7, TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(text, 1); row.Children.Add(text);
            var check = new FontIcon { Glyph = ((char)0xE73E).ToString(), FontSize = 12, Opacity = member.Id == selectedId ? 1 : 0 };
            // The pinned route wears a pin beside its check; a picker with no pin in it keeps its plain row.
            if (members.Any(m => m.IsPinned))
            {
                var marks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                marks.Children.Add(new FontIcon { Glyph = ((char)0xE718).ToString(), FontSize = 12, Opacity = member.IsPinned ? 1 : 0 });
                marks.Children.Add(check);
                Grid.SetColumn(marks, 2); row.Children.Add(marks);
            }
            else { Grid.SetColumn(check, 2); row.Children.Add(check); }
            var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 32,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 6, 8, 6), BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            var named = twin && second != member.Label ? member.Label + " · " + second : member.Label;
            AutomationProperties.SetName(button, named + (member.Id == selectedId ? " · selected" : "") + (member.IsPinned ? " · always used" : "")
                + (member.IsLastIncoming ? " · last message" : ""));
            var hint = DelayedToolTip.Attach(button, named);
#if DEBUG
            if (buttons.Count == 0) ProbeHint = hint;
#endif
            button.Click += (_, _) => { choices.Hide(); if (IsEnabled && members.Any(m => m.Id == member.Id)) RouteSelected?.Invoke(this, member); };
            buttons.Add(button); panel.Children.Add(button);
        }
#if DEBUG
        ProbePinChoice = null;
#endif
        // "Always send with" is for the route chosen above: choose a service, then keep it. Cleared from the same place.
        if (person is not null && members.FirstOrDefault(m => m.Id == selectedId) is { } chosen)
        {
            // The ticked row above already names the service, so the box says only whom it is for, in Send's
            // card's words too; the full sentence stays its spoken name. "Google Messages · RCS to Alex" when the routes differ only in kind.
            var words = chosen.NumberApart(members) is not null ? $"Always send with {chosen.RouteTo(members)}"
                : $"Always send with {chosen.RouteTo(members)} to {person}";
            var shown = chosen.AlwaysUseFor(members, person);
            // Centred on the box: the template's top-aligned 5 px pad suits 14 px text and leaves these 12 px words 2.5 px high.
            var keep = new CheckBox { IsChecked = chosen.IsPinned, Margin = new Thickness(8, 6, 8, 2), HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = shown, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center } };
            AutomationProperties.SetName(keep, words);
            AutomationProperties.SetHelpText(keep, "Otherwise the service follows the next message that arrives.");
            keep.Click += (_, _) =>
            {
                choices.Hide();
                if (IsEnabled && members.Any(m => m.Id == chosen.Id)) PinChanged?.Invoke(this, new(chosen, keep.IsChecked == true));
            };
            panel.Children.Add(new MenuFlyoutSeparator { Margin = new Thickness(0, 4, 0, 0) });
            buttons.Add(keep); panel.Children.Add(keep);
#if DEBUG
            ProbePinChoice = keep;
#endif
        }
        panel.KeyDown += (_, e) =>
        {
            var focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot);
            var index = buttons.FindIndex(b => ReferenceEquals(b, focused));
            if (e.Key is VirtualKey.Down or VirtualKey.Up)
            {
                e.Handled = true;
                buttons[(index + (e.Key == VirtualKey.Down ? 1 : buttons.Count - 1) + buttons.Count) % buttons.Count].Focus(FocusState.Keyboard);
            }
        };
        focusOnOpen = buttons.OfType<Button>().FirstOrDefault(b => members[buttons.IndexOf(b)].Id == selectedId);
        choices.Content = panel;
        choices.ShowAt(this);
        return true;
    }
}
