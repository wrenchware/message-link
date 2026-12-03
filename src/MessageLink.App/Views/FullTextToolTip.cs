using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App.Views;

// A tooltip that repeats a text block only when the block had to shorten it. One that always repeats the visible text
// pops up over whatever the pointer rests on and says nothing new. Trimming is known only after layout, and a recycled
// block can get new text without its trimming changing, so both are followed.
internal static class FullTextToolTip
{
    internal static void Attach(TextBlock block)
    {
        void Update() => ToolTipService.SetToolTip(block, block.IsTextTrimmed && block.Text.Length > 0 ? block.Text : null);
        block.IsTextTrimmedChanged += (_, _) => Update();
        block.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => Update());
    }
}
