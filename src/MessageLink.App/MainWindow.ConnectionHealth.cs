using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Services;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    internal async void ConnectionHealth_Click(object sender, RoutedEventArgs args) => await ShowConnectionHealthAsync();

    // From Commands, which can run anywhere.
    private Task OpenConnectionHealthAsync()
    {
        ShowSettings(true, SettingsPage.Troubleshooting);
        return ShowConnectionHealthAsync();
    }

    private int connectionHealthOpenings;

    // Settings → Troubleshooting › Connection health: a card per service, read again every ten seconds while the screen shows.
    private async Task ShowConnectionHealthAsync()
    {
        if (closed || settingsView is null) return;
        var panel = new StackPanel { Spacing = 8 };
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(10);
        var logged = false;
        void Refresh(IReadOnlyList<ServerHelper> helpers)
        {
            panel.Children.Clear();
            // Each service a helper connects, by its one scope; Google Voice after them, a card per account.
            var sources = MessageLink.Core.Services.ServiceTags.All.Where(tag => tag.HasHelper && !tag.ScopedByAccount).Select(tag => (tag.Name, Scope: tag.Prefix)).ToList();
            var voice = App.Ports.VoiceAccounts.KnownAccountKeys;
            var voiceTag = MessageLink.Core.Services.ServiceTags.GoogleVoice;
            for (var index = 0; index < voice.Count; index++) sources.Add(($"{voiceTag.Name} {index + 1}", $"{voiceTag.Prefix}{voice[index]}:"));
            int running = 0, stopped = 0, onItsOwn = 0;
            foreach (var source in sources)
            {
                var configured = App.Ports.ProviderConnections.IsConfigured(source.Scope);
                var connected = App.Ports.ProviderConnections.IsScopeConnected(source.Scope);
                var row = new StackPanel { Spacing = 4 };
                row.Children.Add(new TextBlock { Text = $"{source.Name} — {(connected ? "Connected" : configured ? "Not connected" : "Not configured")}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                var helper = helpers.FirstOrDefault(status => status.Scope == source.Scope);
                if (helper is { Running: true }) running++;
                else if (helper is not null) { stopped++; if (helper.LastExit?.How == "gone") onItsOwn++; }
                row.Children.Add(new TextBlock
                {
                    Text = $"Last activity: {When(App.Ports.ConnectionHealth.LastEvent(source.Scope))}\nLast message sent: {When(App.Ports.ConnectionHealth.LastConfirmedSend(source.Scope))}\n{HelperLine(helper, DateTimeOffset.UtcNow)}",
                    FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap,
                });
                if (RestartControl(source.Scope, configured) is { } restart) row.Children.Add(restart);
                panel.Children.Add(new Border { Style = (Style)SettingsPane.Resources["SettingsCard"], Child = row });
            }
            if (!logged)
            {
                logged = true;
                // Exit codes are not shown here; each is in the helper's "helper exit ... code=" log line.
                Services.AppLog.Write($"connection health opened helpers={running} stopped={stopped} stopped_on_own={onItsOwn}");
            }
        }
        // This app's own helpers, by the scope each serves (the host's, which are not a development copy's), read before each draw.
        async Task ReloadAsync()
        {
            IReadOnlyList<ServerHelper> helpers;
            try { helpers = App.Ports.DiagnosticsReader is { } reader ? (await reader.ReadAsync()).Helpers : []; } catch (Exception) { helpers = []; }
            Refresh(helpers);
        }
        timer.Tick += async (_, _) => await ReloadAsync();
        var opening = ++connectionHealthOpenings;
        try
        {
            await ReloadAsync();
            // Opened again while this one loaded: the newer one shows. Shown after it, this one's leaving would end the newer screen's questions, and every
            // restart that needs asking would be declined unasked.
            if (opening != connectionHealthOpenings || closed) return;
            timer.Start();
            settingsView.ShowScreen("Connection health", panel, () => { timer.Stop(); EndRestartQuestions(); });
            // After ShowScreen, whose leaving the screen before it ends the questions (EndRestartQuestions).
            restartLinesChanged = () => _ = ReloadAsync();
        }
        catch
        {
            timer.Stop();
            EndRestartQuestions();
            ShowActionNotice("Connection health couldn't be loaded. Try again.");
        }

        static string When(DateTimeOffset? value) => value is { } at ? at.ToLocalTime().ToString("g") : "not since Message Link started";
    }

    // One line per service's helper, in plain words (HelperStatusWords); its exit code is in the app log. Its Restart
    // (MainWindow.HelperRestart) is the resume from the saved session the service already makes when its helper stops by
    // itself, never a pairing or a new sign-in; on Instagram it spends the same small budget as that recovery, since every
    // resume is a sign-in against the real account.
    private static string HelperLine(ServerHelper? helper, DateTimeOffset now) => Services.HelperStatusWords.Line(helper, now);
}
