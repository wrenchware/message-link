using System.Globalization;
using System.Security;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Markup;
using MessageLink.App.Services.Move;

namespace MessageLink.App.Views;

// Where key expiry is in Tailscale's admin console, drawn the way the console draws it: its Machine settings button, then the menu's
// Disable key expiry. Loaded from markup so its brushes are theme resources, which follow a theme picked on the setup pages; one built in code keeps the
// theme the app started with. A screen reader reads its words in order: "On the page that opens:", "Machine settings", "Disable key expiry".
internal static class TailscaleConsoleHint
{
    /// <summary>"On the page that opens:" over the button, a chevron and the menu item; <paramref name="fontSize"/> as the words around it.</summary>
    public static FrameworkElement Create(double fontSize)
    {
        var size = fontSize.ToString(CultureInfo.InvariantCulture);
        var chevron = Math.Max(8, fontSize - 4).ToString(CultureInfo.InvariantCulture);
        return (FrameworkElement)XamlReader.Load($$"""
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Spacing="6">
              <TextBlock Text="{{SecurityElement.Escape(ServerWords.TailscaleExpiryWhere)}}" FontSize="{{size}}" TextWrapping="Wrap" Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
              <StackPanel Orientation="Horizontal" Spacing="8">
                <Border CornerRadius="6" BorderThickness="1" Padding="10,4" VerticalAlignment="Center"
                        Background="{ThemeResource ControlFillColorDefaultBrush}" BorderBrush="{ThemeResource ControlStrokeColorDefaultBrush}">
                  <StackPanel Orientation="Horizontal" Spacing="6">
                    <FontIcon Glyph="&#xE713;" FontSize="{{size}}" VerticalAlignment="Center"/>
                    <TextBlock Text="{{SecurityElement.Escape(ServerWords.TailscaleMachineSettings)}}" FontSize="{{size}}" VerticalAlignment="Center"/>
                  </StackPanel>
                </Border>
                <FontIcon Glyph="&#xE76C;" FontSize="{{chevron}}" VerticalAlignment="Center" Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
                <TextBlock Text="{{SecurityElement.Escape(ServerWords.TailscaleDisableExpiry)}}" FontSize="{{size}}" VerticalAlignment="Center"/>
              </StackPanel>
            </StackPanel>
            """);
    }
}
