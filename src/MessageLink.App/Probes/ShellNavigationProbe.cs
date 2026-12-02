using Microsoft.Extensions.DependencyInjection;

namespace MessageLink.App;

// The real shell in a fresh empty data root; no provider startup, account, sends or remote reads. Its rows are the sample
// conversations' (SampleConversations), which the development preview and the Store screenshots share; this keeps only what is the
// probe's and the preview's own: the result file, the checks and the screenshots (MainWindow.NavigationProbe).
internal static class ShellNavigationProbe
{
    public static bool StoreShots => SampleConversations.StoreShots;
    // The development preview (--shell-preview, --store-shots), not the welcome's sample: only it is checked and photographed.
    public static bool Preview => SampleConversations.DevelopmentPreview;
    public static bool Enabled => Preview || SampleConversations.Probe;
    public static SampleConversations.Fixture Backend => SampleConversations.Backend;
    public static MessageLink.App.Services.WindowClient Configure(ServiceCollection services)
    {
        if (!Preview)
        {
            var result = Path.Combine(AppContext.BaseDirectory, "shell-navigation-probe-result.txt");
            File.WriteAllText(result, "RUNNING shell navigation startup\n");
            App.Current.UnhandledException += (_, error) =>
            {
                File.WriteAllText(result, "FAIL shell navigation exception\n" + error.Exception);
                error.Handled = true; Environment.Exit(1);
            };
        }
        return SampleConversations.Configure(services);
    }
}
