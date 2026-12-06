using MessageLink.Presentation.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App.Views;

// The second line of a conversation row (MainWindow.xaml). Every property change lays the whole line out again in one
// pass (Show), so the draft label, the preview and the typing line never disagree for a frame.
public sealed partial class ChatRowPreviewLine : UserControl
{
    public static readonly DependencyProperty LineProperty = Register(nameof(Line), typeof(object), null);
    public static readonly DependencyProperty CoveredProperty = Register(nameof(Covered), typeof(object), null);
    public static readonly DependencyProperty IsUnreadProperty = Register(nameof(IsUnread), typeof(bool), false);

    private static readonly RowSummary.Line Nothing = new(RowSummary.Kind.Message, "", null);

    /// <summary>What the line shows (RowSummary): the last message, "Draft:" and the unsent text, or who is typing over the whole line.</summary>
    public RowSummary.Line? Line { get => (RowSummary.Line?)GetValue(LineProperty); set => SetValue(LineProperty, value); }
    /// <summary>While someone types, the line their typing covers. It keeps its place undrawn, so nothing is measured again.</summary>
    public RowSummary.Line? Covered { get => (RowSummary.Line?)GetValue(CoveredProperty); set => SetValue(CoveredProperty, value); }
    /// <summary>Brighter while the conversation has something unread.</summary>
    public bool IsUnread { get => (bool)GetValue(IsUnreadProperty); set => SetValue(IsUnreadProperty, value); }

    public ChatRowPreviewLine()
    {
        InitializeComponent();
        Motion.ClipToBounds(Frame);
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
        var line = Line ?? Nothing;
        var typing = line.Kind == RowSummary.Kind.Typing ? line.Words : null;
        var beneath = typing is null ? line : Covered ?? Nothing;
        var draft = beneath.Kind == RowSummary.Kind.Draft ? beneath.Words : null;
        var key = line.Kind switch { RowSummary.Kind.Typing => "typing", RowSummary.Kind.Draft => "draft", _ => "message\n" + line.Words };
        var changing = IsLoaded && shownKey is not null && key != shownKey && ReferenceEquals(DataContext, shownFor);
        if (changing) Leave();
        shownFor = DataContext;
        shownKey = key;
        DraftLabel.Visibility = draft is null ? Visibility.Collapsed : Visibility.Visible;
        PreviewText.Text = beneath.Words;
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
