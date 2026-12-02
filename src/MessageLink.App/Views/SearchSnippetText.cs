using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// A snippet with the words that match the search query in semibold: one line unless Lines asks for more. The text
// takes the control's own FontSize and Foreground.
public sealed class SearchSnippetText : UserControl
{
    private readonly TextBlock block = new() { MaxLines = 1, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(SearchSnippetText), new PropertyMetadata("", Changed));
    public static readonly DependencyProperty QueryProperty = DependencyProperty.Register(nameof(Query), typeof(string), typeof(SearchSnippetText), new PropertyMetadata("", Changed));
    public static readonly DependencyProperty LinesProperty = DependencyProperty.Register(nameof(Lines), typeof(int), typeof(SearchSnippetText), new PropertyMetadata(1, LinesChanged));
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string Query { get => (string)GetValue(QueryProperty); set => SetValue(QueryProperty, value); }
    public int Lines { get => (int)GetValue(LinesProperty); set => SetValue(LinesProperty, value); }

    public SearchSnippetText() => Content = block;

    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs args) => ((SearchSnippetText)sender).Render();
    private static void LinesChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var snippet = (SearchSnippetText)sender;
        snippet.block.MaxLines = Math.Max(1, snippet.Lines);
        snippet.block.TextWrapping = snippet.Lines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }

    private void Render()
    {
        block.Inlines.Clear();
        var text = Text ?? "";
        var at = 0;
        foreach (var (start, length) in SearchSnippet.Matches(text, Query ?? ""))
        {
            if (start > at) block.Inlines.Add(new Run { Text = text[at..start] });
            block.Inlines.Add(new Run { Text = text.Substring(start, length), FontWeight = FontWeights.SemiBold });
            at = start + length;
        }
        if (at < text.Length) block.Inlines.Add(new Run { Text = text[at..] });
    }
}
