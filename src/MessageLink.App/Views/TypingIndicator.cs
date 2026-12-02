using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;

namespace MessageLink.App.Views;

public sealed record TypingPerson(string Name, string? ChatId, string? OverrideId, string? AvatarUrl, string? AvatarColor);

// Teams-style: the typing person's avatar peeks out from behind the composer's top edge (the host clips it there) with
// three bouncing dots beside it. Up to three avatars overlap in group chats. Still dots when animation effects are off.
public sealed class TypingIndicator : UserControl
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(320), Stagger = TimeSpan.FromMilliseconds(140);
    private readonly Storyboard bounce = new();
    private readonly StackPanel avatars = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
    private readonly Ellipse[] dots = new Ellipse[3];
    // What the other end says it is doing (Hermes: the tool it is using), in a line after the dots. Empty for plain typing.
    private readonly TextBlock status = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(4, 2, 0, 0), Visibility = Visibility.Collapsed, MaxWidth = 300 };
    private string signature = "";

    public TypingIndicator()
    {
        // Dots sit level with the visible part of the avatar, without a bubble behind them.
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 6, 0, 0) };
        for (var i = 0; i < dots.Length; i++)
        {
            var move = new TranslateTransform();
            var dot = dots[i] = new Ellipse { Width = 6, Height = 6, RenderTransform = move };
            row.Children.Add(dot);
            // Each dot hops and settles; the stagger makes a wave across the three.
            bounce.Children.Add(Animate(move, "Y", 0, -4, TimeSpan.FromTicks(Stagger.Ticks * i)));
        }
        var layout = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        layout.Children.Add(avatars);
        layout.Children.Add(row);
        layout.Children.Add(status);
        Content = layout;
        Loaded += (_, _) => { Motion.Changed -= Motion_Changed; Motion.Changed += Motion_Changed; UpdateColors(); UpdateAnimation(); };
        Unloaded += (_, _) => { Motion.Changed -= Motion_Changed; bounce.Stop(); };
        ActualThemeChanged += (_, _) => UpdateColors();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateAnimation());
    }

    public void SetPeople(IReadOnlyList<TypingPerson> people)
    {
        var shown = people.Take(3).ToArray();
        var next = string.Join("\n", shown.Select(p => p.Name + "\t" + p.ChatId + "\t" + p.OverrideId + "\t" + p.AvatarUrl + "\t" + p.AvatarColor));
        if (next == signature) return;
        signature = next;
        avatars.Children.Clear();
        for (var i = 0; i < shown.Length; i++)
        {
            var person = shown[i];
            // A plain 24 px PersonPicture: ChatAvatar's scaled 42 px layout (placeholder circle under the photo) didn't
            // render cleanly this small. Initials show until the photo loads. Group avatars overlap slightly.
            var picture = new PersonPicture { Width = 24, Height = 24, DisplayName = person.Name, Margin = new Thickness(i == 0 ? 0 : -8, 0, 0, 0) };
            Canvas.SetZIndex(picture, shown.Length - i);
            avatars.Children.Add(picture);
            _ = LoadPhotoAsync(picture, person);
        }
    }

    public void SetStatus(string? text)
    {
        status.Text = text ?? "";
        status.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task LoadPhotoAsync(PersonPicture picture, TypingPerson person)
    {
        try
        {
            if (await ChatAvatar.ReadPhotoAsync(person.ChatId, person.OverrideId, person.AvatarUrl, ChatAvatar.Pixels(picture.Width, avatars.XamlRoot), CancellationToken.None) is { } bitmap && avatars.Children.Contains(picture))
                picture.ProfilePicture = bitmap;
        }
        catch (Exception) { /* Initials remain. */ }
    }

    private static DoubleAnimation Animate(DependencyObject target, string property, double from, double to, TimeSpan begin)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = new Duration(Step), AutoReverse = true, BeginTime = begin,
            RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

    private void UpdateAnimation()
    {
        if (IsLoaded && Visibility == Visibility.Visible && Motion.Enabled) bounce.Begin();
        else bounce.Stop();
    }
    private void Motion_Changed() => DispatcherQueue.TryEnqueue(UpdateAnimation);

    private void UpdateColors()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var fill = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(200, 255, 255, 255) : Windows.UI.Color.FromArgb(158, 0, 0, 0));
        foreach (var dot in dots) dot.Fill = fill;
        status.Foreground = fill;
    }
}
