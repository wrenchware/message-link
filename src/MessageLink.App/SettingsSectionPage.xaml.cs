using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace MessageLink.App;

internal sealed class SettingsSection(StackPanel panel)
{
    public StackPanel Panel { get; } = panel;
    public SettingsSectionPage? Host { get; set; }
}

public sealed partial class SettingsSectionPage : Page
{
    public SettingsSectionPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is not SettingsSection section) return;
        // Each section keeps its controls, but a fresh Page lets Frame replay its native entrance on every visit.
        // Detach from an earlier host, including when a rapid return interrupts that host's outgoing transition.
        if (section.Host is { } previous) previous.Content = null;
        section.Panel.Visibility = Visibility.Visible;
        section.Host = this;
        Content = section.Panel;
    }
}
