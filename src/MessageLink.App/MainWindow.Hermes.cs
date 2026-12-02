using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Hermes Agent (protocol 31): the Settings card, the chat list's filters for its profiles, and New conversation. Assistants are set up on the
// server's page, and the card goes to the page's Hermes section like every other card.
public sealed partial class MainWindow
{
    private IHermesAccount HermesService => App.Ports.Hermes;

    private void InitializeHermes()
    {
        var hermes = HermesService;
        hermes.Changed += HermesAccount_Changed;
        Closed += (_, _) => hermes.Changed -= HermesAccount_Changed;
    }

    private void HermesAccount_Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closed) return;
        UpdateAccountFilters();
        UpdateHermesSettings();
    });

    // One filter account each profile, under the profile's thread id: the chat list offers Hermes as a service, and each profile once there are two.
    private IReadOnlyList<ChatAccount> HermesFilterAccounts()
    {
        if (!App.Ports.HermesRuns) return [];
        return [.. HermesService.State.Agents.Select(agent => new ChatAccount(HermesIds.Chat(agent.Name) + ":account", HermesIds.Network,
            HermesThreads.Title(agent), HermesThreads.StatusWord(agent.Status), "", "hermes"))];
    }

    private void UpdateHermesSettings()
    {
        if (closed || !SettingsLoaded || settingsView?.FindName("HermesCard") is not FrameworkElement card) return;
        var shown = App.Ports.HermesRuns && HermesThreads.Shown(HermesService.State);
        card.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (!shown || settingsView.FindName("HermesAccountsPanel") is not StackPanel panel) return;
        ShowServiceAccounts(panel, ConnectionRows.Hermes(HermesService.State));
    }

    // New conversation: the thread starts over on a fresh Hermes session. Its scrollback stays, and a line marks where the new one begins.
    internal async Task NewHermesConversationAsync(string chatId)
    {
        if (!HermesThreads.Is(chatId)) return;
        try
        {
            await HermesService.NewConversationAsync(chatId);
            AppLog.Write("hermes new conversation outcome=done");
        }
        catch (Exception failure)
        {
            AppLog.Write($"hermes new conversation outcome=failed error={failure.GetType().Name}");
            if (!closed) ShowActionNotice("A new conversation couldn't be started. Try again.");
        }
    }
}
