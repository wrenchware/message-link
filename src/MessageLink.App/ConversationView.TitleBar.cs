using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App;

// A conversation window shows this view's name and number, its filter and its ⋯ in the window's own title bar
// (ConversationWindow), which lays them out and owns the drag regions around them. What each one does stays here: Details
// on the name, the number's menu, the filter's menu and the ⋯ menu.
public sealed partial class ConversationView
{
    // The number line's height. The phone's status takes the line's place in a title bar, at this height, so the bar
    // never changes height (ConversationView.xaml).
    private const double NumberLineHeight = 16;
    private bool headerInTitleBar;

    // Takes the name and the header's buttons out of the header, which is then left empty and collapsed. The buttons take
    // the window's style for them, and their glyphs the size given.
    internal (FrameworkElement Title, FrameworkElement Buttons) MoveHeaderToTitleBar(Style buttonStyle, double glyphSize)
    {
        var header = (Panel)ConversationHeader.Child;
        header.Children.Remove(ConversationTitle);
        header.Children.Remove(HeaderButtons);
        ConversationHeader.Visibility = Visibility.Collapsed;
        HeaderButtons.Spacing = 0;
        foreach (var button in new[] { SourceFilterButton, ConversationOptionsButton })
        {
            button.ClearValue(WidthProperty); button.ClearValue(HeightProperty); button.ClearValue(PaddingProperty);
            button.Style = buttonStyle;
        }
        SourceFilterGlyph.FontSize = SourceFilterActiveGlyph.FontSize = ConversationOptionsGlyph.FontSize = glyphSize;
        headerInTitleBar = true;
        PhoneConnectionStatus.Height = NumberLineHeight;
        ShowPhoneStatus(phoneLink.Visible);
        return (ConversationTitle, HeaderButtons);
    }

    // The phone's dot and status: on a line of its own under the number in the main window, in the number's place in a
    // window's title bar.
    private void ShowPhoneStatus(bool shown)
    {
        PhoneConnectionStatus.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        NumberLine.Visibility = shown && headerInTitleBar ? Visibility.Collapsed : Visibility.Visible;
    }

#if DEBUG
    // For the history probe's conversation window case, which FindName no longer reaches once they have moved.
    internal (Microsoft.UI.Xaml.Controls.StackPanel Title, FrameworkElement Number, FrameworkElement Status, FrameworkElement Filter, FrameworkElement Options) ProbeHeaderParts =>
        (ConversationTitle, NumberLine, PhoneConnectionStatus, SourceFilterButton, ConversationOptionsButton);
    // The status as a disconnected phone shows it.
    internal void ProbeShowPhoneStatus(bool shown, string text)
    {
        PhoneConnectionText.Text = text;
        ShowPhoneStatus(shown);
    }
#endif
}
