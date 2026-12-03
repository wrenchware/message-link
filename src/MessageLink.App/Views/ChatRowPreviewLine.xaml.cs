using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App.Views;

// The second line of a conversation row (MainWindow.xaml). Every property change lays the whole line out again in one
// pass (Show), so the draft label, the preview and the typing line never disagree for a frame.
public sealed partial class ChatRowPreviewLine : UserControl
{
    public static readonly DependencyProperty PreviewProperty = Register(nameof(Preview), typeof(string), "");
    public static readonly DependencyProperty DraftPreviewProperty = Register(nameof(DraftPreview), typeof(string), null);
    public static readonly DependencyProperty TypingTextProperty = Register(nameof(TypingText), typeof(string), "");
    public static readonly DependencyProperty IsUnreadProperty = Register(nameof(IsUnread), typeof(bool), false);

    /// <summary>The last message.</summary>
    public string Preview { get => (string)GetValue(PreviewProperty); set => SetValue(PreviewProperty, value); }
    /// <summary>The unsent text, shown after "Draft:" in place of the preview; null when there is none to show.</summary>
    public string? DraftPreview { get => (string?)GetValue(DraftPreviewProperty); set => SetValue(DraftPreviewProperty, value); }
    /// <summary>Who is typing, shown in place of the whole line; empty when nobody is.</summary>
    public string TypingText { get => (string)GetValue(TypingTextProperty); set => SetValue(TypingTextProperty, value); }
    /// <summary>Brighter while the conversation has something unread.</summary>
    public bool IsUnread { get => (bool)GetValue(IsUnreadProperty); set => SetValue(IsUnreadProperty, value); }

    public ChatRowPreviewLine()
    {
        InitializeComponent();
        Motion.ClipToBounds(Line);
        Show();
    }

    // What the line said, and for which row: it changes with motion only when the same row's line becomes another (a new
    // message, "typing…", a draft), as the phone's does. A recycled container now drawing another conversation, and a
    // draft's keystrokes, change it at once.
    private object? shownFor;
    private string? shownKey;
    private int leaving;

    private static DependencyProperty Register(string name, Type type, object? initial) =>
        DependencyProperty.Register(name, type, typeof(ChatRowPreviewLine), new PropertyMetadata(initial, (owner, _) => ((ChatRowPreviewLine)owner).Show()));

    private void Show()
    {
        var draft = DraftPreview is { Length: > 0 } text ? text : null;
        var typing = TypingText is { Length: > 0 } words ? words : null;
        var key = typing is not null ? "typing" : draft is not null ? "draft" : "message\n" + Preview;
        var changing = IsLoaded && shownKey is not null && key != shownKey && ReferenceEquals(DataContext, shownFor);
        if (changing) Leave();
        shownFor = DataContext;
        shownKey = key;
        DraftLabel.Visibility = draft is null ? Visibility.Collapsed : Visibility.Visible;
        PreviewText.Text = draft ?? Preview ?? "";
        // Unread is bright, like the name and time, and SemiBold where they are Bold.
        PreviewText.Style = (Style)Resources[IsUnread ? "PreviewUnread" : "PreviewRead"];
        // Typing covers the line: the preview keeps its place and its measure, and only stops being drawn.
        var shown = typing is null ? 1d : 0d;
        DraftLabel.Opacity = shown;
        PreviewText.Opacity = shown;
        TypingLine.Text = typing ?? "";
        TypingLine.Visibility = typing is null ? Visibility.Collapsed : Visibility.Visible;
        if (!changing) return;
        var generation = leaving;
        // The new words come up half a line into it while the old ones fade, as the phone's do (ChatRow's AnimatedContent).
        UIElement[] arriving = typing is not null ? [TypingLine] : draft is not null ? [DraftLabel, PreviewText] : [PreviewText];
        Motion.CrossFade(LeavingLine, 8, () => { if (generation == leaving) LeavingLine.Visibility = Visibility.Collapsed; }, arriving);
    }

    // The line as it is drawn now, copied into LeavingLine to fade out over what replaces it.
    private void Leave()
    {
        leaving++;
        LeavingLine.Inlines.Clear();
        if (TypingLine.Visibility == Visibility.Visible)
            LeavingLine.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = TypingLine.Text, Foreground = TypingLine.Foreground });
        else
        {
            if (DraftLabel.Visibility == Visibility.Visible)
                LeavingLine.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = DraftLabel.Text + " ", Foreground = DraftLabel.Foreground });
            LeavingLine.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = PreviewText.Text, Foreground = PreviewText.Foreground, FontWeight = PreviewText.FontWeight });
        }
        LeavingLine.Visibility = Visibility.Visible;
    }
}
