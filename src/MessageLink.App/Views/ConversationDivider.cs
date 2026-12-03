using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App.Views;

public sealed class ConversationDivider : UserControl
{
    public event DragDeltaEventHandler? DragDelta;
    public ConversationDivider()
    {
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        var thumb = new Thumb { IsTabStop = false };
        // Invisible grab area: the conversation card's edge already separates the panes.
        thumb.Template = (ControlTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Thumb"><Grid Background="Transparent"/></ControlTemplate>
            """);
        thumb.DragDelta += (_, args) => DragDelta?.Invoke(this, args);
        Content = thumb;
    }
}


