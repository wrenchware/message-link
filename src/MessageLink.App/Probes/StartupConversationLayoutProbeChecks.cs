using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

internal static class StartupConversationLayoutProbeChecks
{
    internal static async Task RunAsync(Grid host, System.Text.StringBuilder report)
    {
        var backend = new StartupBackend();
        using var chats = new ChatListViewModel(new InboxState(backend));
        using var history = new ConversationViewModel(backend, new ConversationCache());
        var connection = new ConnectionViewModel(backend);
        var root = new Grid { Width = 500, Height = 400 };
        var list = new ListView { ItemsSource = chats.Chats, SelectionMode = ListViewSelectionMode.Single };
        var blankChrome = new Border { Height = 40, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Add(list); root.Children.Add(blankChrome);
        host.Children.Clear(); host.Children.Add(root);
        var active = true;
        using var startup = new StartupConversationController(root, list, chats, connection, () => active, () => false,
            () => history.ActiveChatId is not null);
        var opening = Task.CompletedTask;
        var selections = 0;
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is ChatItemViewModel row)
            { selections++; opening = history.OpenAsync(row.Chat); }
        };
        startup.Enable();
        var connecting = connection.ConnectCommand.ExecuteAsync(null); // Held until after the first thread opens.
        var loading = chats.RefreshCommand.ExecuteAsync(null);
        await Task.Delay(250);
        Check(list.SelectedItem is null && history.ActiveChatId is null, "Startup chose an inbox row before it loaded.");
        backend.ReleaseChats();
        await loading;
        await UntilAsync(() => history.ActiveChatId is not null);
        await opening;
        Check(connection.IsBusy && history.ActiveChatId == backend.First.Id && list.SelectedItem == chats.Chats[0] &&
            history.Messages.Count == 1 && selections == 1,
            "A slow unrelated provider prevented the first displayed native row from opening its history.");
        backend.ReleaseConnection(); await connecting;
        startup.InitialLoadCompleted();
        chats.Inbox.Include(backend.Later);
        await Task.Delay(260);
        Check(history.ActiveChatId == backend.First.Id && selections == 1, "Later provider completion replaced the startup conversation.");
        report.AppendLine("PASS native startup opens the first displayed pinned row and its history while another provider is still connecting, once only");

        // Activation can happen before or after a focus click. Neither order means
        // the user selected a different task, unlike an actual list/button click.
        foreach (var focusFirst in new[] { false, true })
        {
            list.SelectedItem = null;
            var focused = false;
            using var focusStartup = new StartupConversationController(root, list, chats, connection, () => focused,
                () => false, () => false);
            focusStartup.Enable();
            focusStartup.InitialLoadCompleted();
            if (focusFirst) { focused = true; focusStartup.Schedule(); }
            focusStartup.NavigationRequested(blankChrome);
            if (!focusFirst) { focused = true; focusStartup.Schedule(); }
            await UntilAsync(() => list.SelectedItem is not null);
            await opening;
            Check(list.SelectedItem == chats.Chats[0], "Clicking blank shell chrome cancelled the startup selection.");
        }
        report.AppendLine("PASS native startup survives a blank-shell focus click before or after activation");

        list.SelectedItem = null;
        using (var unarmed = new StartupConversationController(root, list, chats, connection, () => true, () => false, () => false))
        {
            unarmed.InitialLoadCompleted();
            await Task.Delay(230);
            Check(list.SelectedItem is null, "A background notification-only window selected a conversation.");
            unarmed.Enable();
            await UntilAsync(() => list.SelectedItem is not null);
            await opening;
            Check(list.SelectedItem == chats.Chats[0], "Readiness before normal foreground activation was lost.");
        }
        report.AppendLine("PASS native startup handles readiness before foreground arming and leaves background notification-only windows unselected");

        list.SelectedItem = null;
        var temporarilyBlocked = true;
        using (var deferred = new StartupConversationController(root, list, chats, connection, () => true, () => temporarilyBlocked, () => false))
        {
            deferred.Enable(); deferred.InitialLoadCompleted();
            await Task.Delay(240);
            Check(list.SelectedItem is null, "Startup bypassed a temporary shell blocker.");
            temporarilyBlocked = false;
            // No inbox or activation event accompanies a dialog/overlay closing.
            await UntilAsync(() => list.SelectedItem is not null);
            await opening;
            Check(list.SelectedItem == chats.Chats[0], "Startup never retried when a temporary blocker ended.");
        }
        report.AppendLine("PASS native startup retries a temporary blocker without requiring a later inbox or activation event");

        list.SelectedItem = null;
        using (var cancelled = new StartupConversationController(root, list, chats, connection, () => true, () => false, () => false))
        {
            cancelled.Enable();
            cancelled.InitialLoadCompleted();
            cancelled.NavigationRequested(list);
            cancelled.Schedule();
            await Task.Delay(260);
            Check(list.SelectedItem is null && !cancelled.Pending, "An explicit list interaction lost priority to startup.");
        }
        report.AppendLine("PASS native startup preserves explicit navigation over automatic selection");

        // A conversation reopening in a window of its own (or already in one) is not also opened here: the next row is.
        list.SelectedItem = null;
        var passedOver = chats.Chats[0].Chat.Id;
        using (var restoring = new StartupConversationController(root, list, chats, connection, () => true, () => false, () => false,
            id => id == passedOver))
        {
            restoring.Enable(); restoring.InitialLoadCompleted();
            await UntilAsync(() => list.SelectedItem is not null);
            await opening;
            Check(list.SelectedItem == chats.Chats[1] && history.ActiveChatId == chats.Chats[1].Chat.Id,
                "Startup opened a conversation that is reopening in its own window.");
        }
        report.AppendLine("PASS native startup passes over a conversation reopening in its own window and opens the next row");
        host.Children.Clear();
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition() && deadline.ElapsedMilliseconds < 3000) await Task.Delay(20);
        Check(condition(), "Native startup did not select and open a conversation within its settling window.");
    }
    private static void Check(bool success, string message)
    { if (!success) throw new InvalidOperationException(message); }

    // No session, media, send or read-marker implementation exists in this fixture.
    private sealed class StartupBackend : IChatReader, IChatBackend
    {
        private readonly TaskCompletionSource<Page<ChatSummary>> chats = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<BackendInfo> connection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ChatSummary First { get; } = MakeChat("synthetic:startup-pinned", true, 1);
        public ChatSummary Later { get; } = MakeChat("synthetic:startup-later", false, 3);
        public void ReleaseChats() => chats.TrySetResult(new([MakeChat("synthetic:startup-newest", false, 2), First], false, null, null));
        public void ReleaseConnection() => connection.TrySetResult(new("Synthetic", "1", false));
        private static ChatSummary MakeChat(string id, bool pinned, int day) => new(id, "synthetic", "Generated startup conversation", "Messenger",
            "single", new DateTimeOffset(2026, 9, day, 12, 0, 0, TimeSpan.Zero), 0, false, pinned, false, false,
            null, null, [], null, null, ChatCapabilities.Unknown, [], 1);
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => connection.Task.WaitAsync(cancellationToken);
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>([]);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => chats.Task.WaitAsync(cancellationToken);
        public Task<ChatSummary> GetChatAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(id == First.Id ? First : Later);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([new("synthetic-startup-message", chatId, "synthetic-person", "Generated sender",
                First.LastActivity!.Value, "1", "Generated startup test message.", "text", false, false, false,
                null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()))], false, null, null));
    }
}
