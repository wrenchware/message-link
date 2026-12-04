using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Connection health's Restart, one per service's helper, asked of the host through IHelperRestarter. A restart outlives the
// dialog: closing it neither cancels one under way nor loses what it said, which the next opening shows. A question still
// unanswered when the dialog closes is answered no, since nobody is there to say yes.
public sealed partial class MainWindow
{
    private readonly Dictionary<string, RestartLine> restartLines = new(StringComparer.Ordinal);
    // Redraws Connection health while it is open; null otherwise.
    private Action? restartLinesChanged;

    private sealed class RestartLine
    {
        public string Text = "";
        public bool Running;
        public TaskCompletionSource<bool>? Question;
    }

    private void RestartLinesChanged() => DispatcherQueue.TryEnqueue(() => { if (!closed) restartLinesChanged?.Invoke(); });

    // The Restart control under one service's line: the button, or while a restart runs what it is doing, and the
    // question when a send outlasts the wait.
    private UIElement? RestartControl(string scope, bool configured)
    {
        restartLines.TryGetValue(scope, out var line);
        if (!configured && line is null) return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (line is { Question: { } question })
        {
            var anyway = new Button { Content = "Restart anyway", FontSize = 12, Padding = new Thickness(10, 3, 10, 4) };
            var wait = new Button { Content = "Don't restart", FontSize = 12, Padding = new Thickness(10, 3, 10, 4) };
            anyway.Click += (_, _) => question.TrySetResult(true);
            wait.Click += (_, _) => question.TrySetResult(false);
            row.Children.Add(anyway);
            row.Children.Add(wait);
        }
        else if (configured)
        {
            var restart = new Button
            {
                Content = "Restart", FontSize = 12, Padding = new Thickness(10, 3, 10, 4),
                IsEnabled = line is not { Running: true },
            };
            ToolTipService.SetToolTip(restart, "Closes this service's connection and reconnects from the saved sign-in. Waits for any message still sending.");
            restart.Click += async (_, _) =>
            {
                try { await RestartHelperAsync(scope); }
                catch (Exception) { AppLog.Write("helper restart ui=failed"); }
            };
            row.Children.Add(restart);
        }
        if (line is not null)
            row.Children.Add(new TextBlock
            {
                Text = line.Text, FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center, MaxWidth = 360,
            });
        return row;
    }

    private async Task RestartHelperAsync(string scope)
    {
        if (closed || restartLines.TryGetValue(scope, out var existing) && existing.Running) return;
        if (App.Ports.HelperRestarter is not { } restarter) return;
        // The host does the waiting and does not report it, so the line says it from what this app can see: one of its own sends to that
        // service still in flight (the host's count of calls on the helper is the host's alone).
        var line = restartLines[scope] = new RestartLine
        {
            Running = true, Text = HelperRestarts.Describe(SendingTo(scope) ? HelperRestartStep.Waiting : HelperRestartStep.Restarting),
        };
        RestartLinesChanged();
        HelperRestartResult result;
        try
        {
            // This window opens no sign-in of its own (accounts sign in on the server's page), so it never refuses the stop and holds nothing.
            result = await HelperRestartStages.RunAsync(restarter, scope, signingIn: static () => false, hold: static () => NothingHeld.Instance,
                sending: () => SendingTo(scope), ask: retract => Ask(line, retract),
                step: step => { line.Text = HelperRestarts.Describe(step); RestartLinesChanged(); }, TimeProvider.System);
        }
        catch (Exception) { result = new("failed", "unexpected", 0); }
        line.Running = false;
        line.Question = null;
        line.Text = $"{DateTime.Now:t} · {HelperRestarts.Describe(result, scope)}";
        RestartLinesChanged();
        if (closed) return;
        UpdateSettingsStatus();
        UpdateGoogleVoiceSettings();
        UpdateAccountFilters();
    }

    // One of this app's own sends to that service still in flight.
    private bool SendingTo(string scope) =>
        App.Ports.Outbox.Unsettled.Any(message => message.State == OutgoingState.Sending && message.ChatId.StartsWith(scope, StringComparison.Ordinal));

    // The question under a service's line. With nobody to answer, since the dialog is closed, the answer is no: going on regardless
    // is exactly what asking is there to prevent. Retracted when the sends it is about were answered.
    private Task<bool> Ask(RestartLine line, CancellationToken retract)
    {
        var question = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (restartLinesChanged is null) { question.TrySetResult(false); return question.Task; }
        line.Question = question;
        retract.Register(() => { line.Question = null; question.TrySetCanceled(); RestartLinesChanged(); });
        RestartLinesChanged();
        return question.Task;
    }

    // Called as Connection health closes: an open question is answered no, and the dialog stops being redrawn.
    private void EndRestartQuestions()
    {
        restartLinesChanged = null;
        foreach (var line in restartLines.Values)
            if (line.Question is { } question) { line.Question = null; question.TrySetResult(false); }
    }

    private sealed class NothingHeld : IDisposable
    {
        public static readonly NothingHeld Instance = new();
        public void Dispose() { }
    }
}
