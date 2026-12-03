using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Up in an empty composer, without a window (UpToEdit): which message it would edit, every guard that leaves Up to the
// box, and the menu read with its re-check of everything that may have moved while the service was asked. Run on the
// synthetic interface thread, over the real conversation, composer and message actions view models; the menu read waits
// for the check to answer it, and nothing reaches a sender.
internal static class UpToEditChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(ChoosesNewestAsync);
        await ui.InvokeAsync(GuardsAsync);
        await ui.InvokeAsync(InstagramMemoryAsync);
        await ui.InvokeAsync(BeginsAsync);
        await ui.InvokeAsync(MenuRefusesAsync);
        await ui.InvokeAsync(ClosedDuringReadAsync);
        await ui.InvokeAsync(ChangedDuringReadAsync);
        await ui.InvokeAsync(ReadThrowsAsync);
    }

    private static async Task ChoosesNewestAsync()
    {
        await using var f = await Fixture.OpenAsync(Messenger);
        Check(f.Up.Choose()?.Id == "mine" && f.Log.Count == 0);
        // The rule's own nothing is written with its reason.
        await using var empty = await Fixture.OpenAsync(Messenger, mine: false);
        Check(empty.Up.Choose() is null && empty.Log.SequenceEqual(["edit shortcut none reason=no_message"]));
        Console.WriteLine("PASS Up to edit: the newest own message on the send route; with none, edit shortcut none reason=no_message");
    }

    // Each of these leaves Up to the box silently: an Up-to-edit already under way is the read's (BeginsAsync).
    private static async Task GuardsAsync()
    {
        await using var f = await Fixture.OpenAsync(Messenger);
        f.Screen.DialogOpen = true;
        Check(f.Up.Choose() is null);
        f.Screen.DialogOpen = false; f.Screen.Text = "A draft";
        Check(f.Up.Choose() is null);
        f.Screen.Text = "";
        Check(f.Composer.SelectReply(f.Chat.Id, "theirs", "Their words") && f.Up.Choose() is null);
        f.Composer.CancelReplyCommand.Execute(null);
        f.PhotoWaiting = true;
        Check(f.Up.Choose() is null);
        f.PhotoWaiting = false;
        Check(f.Composer.BeginEdit(f.Mine, new ProfileEpochs(_ => Task.FromResult<string?>("synthetic-profile")).Current, 2000) && f.Up.Choose() is null);
        f.Composer.CancelEdit();
        Check(f.Log.Count == 0 && f.Up.Choose()?.Id == "mine" && f.Actions.MenuReads == 0);
        Console.WriteLine("PASS Up to edit: an edit in the box, a dialog, words typed, a reply chosen or a photo waiting each leave Up to the box, with no line and no read");
    }

    // Instagram's options come from its memory only for a message it read this session; Up asks the screen, which asks
    // Instagram nothing, and a check that throws counts as not held.
    private static async Task InstagramMemoryAsync()
    {
        await using var f = await Fixture.OpenAsync(Instagram);
        Check(f.Up.Choose()?.Id == "mine" && f.Screen.HoldsAsked == 1);
        f.Screen.Holds = _ => false;
        Check(f.Up.Choose() is null && f.Log.SequenceEqual(["edit shortcut none reason=not_confirmed"]));
        f.Log.Clear();
        f.Screen.Holds = _ => throw new InvalidOperationException("Instagram's services have ended.");
        Check(f.Up.Choose() is null && f.Log.SequenceEqual(["edit shortcut none reason=not_confirmed"]));
        // Messenger is never asked.
        await using var messenger = await Fixture.OpenAsync(Messenger);
        messenger.Screen.Holds = _ => throw new InvalidOperationException("Not Instagram.");
        Check(messenger.Up.Choose()?.Id == "mine" && messenger.Screen.HoldsAsked == 0);
        Check(f.Actions.MenuReads == 0);
        Console.WriteLine("PASS Up to edit: Instagram's memory check holding gives the message; refusing or throwing gives reason=not_confirmed; Messenger's is not asked");
    }

    private static async Task BeginsAsync()
    {
        await using var f = await Fixture.OpenAsync(Messenger);
        var message = f.Up.Choose()!;
        var begin = f.Up.BeginAsync(message);
        await f.Actions.Asked(1);
        // Under way: a second Up asks nothing and says nothing.
        Check(f.Up.Choose() is null && f.Log.Count == 0);
        f.Actions.Answer(new(false, [], [], CanEdit: true, MaxEditLength: 1234));
        var start = await Settled(begin);
        Check(start is { } s && ReferenceEquals(s.Message, message) && s.MaxEditLength == 1234 && s.Epoch?.Profile is not null && f.Log.Count == 0);
        Check(f.Up.Choose()?.Id == "mine" && f.Actions.MenuReads == 1);
        // A press soon after reuses the read rather than asking the service again (a second read would start at once,
        // and nothing here would answer it).
        var again = f.Up.BeginAsync(message);
        Check(f.Actions.MenuReads == 1, "a second press read the menu again");
        Check(await Settled(again) is not null);
        Check(!f.Composer.IsEditing && f.Sender.Sends == 0);
        Console.WriteLine("PASS Up to edit: one menu read, a second Up meanwhile does nothing, and the message, profile and edit length come back for the view to begin the edit");
    }

    private static async Task MenuRefusesAsync()
    {
        await using var f = await Fixture.OpenAsync(Messenger);
        var begin = f.Up.BeginAsync(f.Up.Choose()!);
        await f.Actions.Asked(1);
        f.Actions.Answer(new(false, [], [], CanEdit: false));
        Check(await Settled(begin) is null && f.Log.SequenceEqual(["edit shortcut none reason=not_editable"]));
        Console.WriteLine("PASS Up to edit: the service saying the message can't be edited gives edit shortcut none reason=not_editable");
    }

    private static async Task ClosedDuringReadAsync()
    {
        await using var f = await Fixture.OpenAsync(Messenger);
        var begin = f.Up.BeginAsync(f.Up.Choose()!);
        await f.Actions.Asked(1);
        f.Screen.Closed = true;
        f.Actions.Answer(new(false, [], [], CanEdit: true));
        Check(await Settled(begin) is null && f.Log.Count == 0);
        // Closed wins even over a refusal.
        await using var refused = await Fixture.OpenAsync(Messenger);
        var refusing = refused.Up.BeginAsync(refused.Up.Choose()!);
        await refused.Actions.Asked(1);
        refused.Screen.Closed = true;
        refused.Actions.Answer(new(false, [], [], CanEdit: false));
        Check(await Settled(refusing) is null && refused.Log.Count == 0);
        Console.WriteLine("PASS Up to edit: the view closing while the service is asked ends it silently");
    }

    // Whatever moved while the service was asked wins: each change alone gives reason=changed.
    private static async Task ChangedDuringReadAsync()
    {
        var changes = new (string What, Func<Fixture, Task> Change)[]
        {
            ("route", f => f.History.OpenAsync(f.Other)),
            ("window", f => { f.Screen.Active = false; return Task.CompletedTask; }),
            ("typed", f => { f.Screen.Text = "w"; return Task.CompletedTask; }),
            ("reply", f => { Check(f.Composer.SelectReply(f.Chat.Id, "theirs", "Their words")); return Task.CompletedTask; }),
            ("edit", f => { Check(f.Composer.BeginEdit(f.Mine, new ProfileEpochs(_ => Task.FromResult<string?>("synthetic-profile")).Current, 2000)); return Task.CompletedTask; }),
            ("dialog", f => { f.Screen.DialogOpen = true; return Task.CompletedTask; }),
        };
        foreach (var (what, change) in changes)
        {
            await using var f = await Fixture.OpenAsync(Messenger);
            var begin = f.Up.BeginAsync(f.Up.Choose()!);
            await f.Actions.Asked(1);
            await change(f);
            f.Actions.Answer(new(false, [], [], CanEdit: true));
            Check(await Settled(begin) is null && f.Log.SequenceEqual(["edit shortcut none reason=changed"]), what);
        }
        // In a merged conversation the conversation stays the same while its sending member changes: that is the route
        // that moved, not the conversation.
        await using var merged = await Fixture.OpenAsync(Messenger, merged: true);
        var active = merged.History.ActiveChatId;
        var switching = merged.Up.BeginAsync(merged.Up.Choose()!);
        await merged.Actions.Asked(1);
        Check(merged.History.SelectSendRoute(merged.Other.Id) && merged.History.ActiveChatId == active && merged.History.SendChatId == merged.Other.Id);
        merged.Actions.Answer(new(false, [], [], CanEdit: true));
        Check(await Settled(switching) is null && merged.Log.SequenceEqual(["edit shortcut none reason=changed"]), "merged route");
        // A photo staged meanwhile is not one of them: the composer edit's own guard is the view's.
        await using var photo = await Fixture.OpenAsync(Messenger);
        var staged = photo.Up.BeginAsync(photo.Up.Choose()!);
        await photo.Actions.Asked(1);
        photo.PhotoWaiting = true;
        photo.Actions.Answer(new(false, [], [], CanEdit: true));
        Check(await Settled(staged) is not null && photo.Log.Count == 0);
        Console.WriteLine("PASS Up to edit: another route, the window leaving the front, words typed, a reply chosen, an edit begun or a dialog opened during the read each give reason=changed");
    }

    private static async Task ReadThrowsAsync()
    {
        await using var f = await Fixture.OpenAsync(Messenger);
        f.Actions.Throwing = true;
        Exception? thrown = null;
        try { await Settled(f.Up.BeginAsync(f.Up.Choose()!)); }
        catch (InvalidOperationException failure) { thrown = failure; }
        f.Actions.Throwing = false;
        Check(thrown is not null && f.Up.Choose()?.Id == "mine");
        Console.WriteLine("PASS Up to edit: a menu read that throws still clears the under-way mark, so the next Up is considered");
    }

    private const string Messenger = "Messenger", Instagram = "Instagram";

    private sealed class Fixture : IAsyncDisposable
    {
        public required ChatSummary Chat, Other;
        public required ChatMessage Mine;
        public required ConversationViewModel History;
        public required ComposerViewModel Composer;
        public required GatedActions Actions;
        public required Sender Sender;
        public required Outbox Outbox;
        public required UpToEdit Up;
        public readonly Screen Screen = new();
        public readonly List<string> Log = [];
        public bool PhotoWaiting;

        // Merged: the conversation joins this one with an Instagram one (Other), sending through this one.
        public static async Task<Fixture> OpenAsync(string network, bool mine = true, bool merged = false)
        {
            var prefix = network == Instagram ? "instagram:" : "messenger:";
            var chat = ChatOf(prefix + "up", network);
            var other = merged ? ChatOf("instagram:joined", Instagram) : ChatOf(prefix + "elsewhere", network);
            var own = MessageOf("mine", chat.Id, 2, "Mine to edit", true);
            var page = mine ? new[] { MessageOf("theirs", chat.Id, 1, "Theirs", false), own } : [MessageOf("theirs", chat.Id, 1, "Theirs", false)];
            var reader = new Reader(new() { [chat.Id] = (chat, page), [other.Id] = (other, [MessageOf("o", other.Id, 1, "Elsewhere", false)]) });
            var sender = new Sender();
            var outbox = new Outbox(sender, []);
            var gated = new GatedActions();
            var composer = new ComposerViewModel(sender, outbox, gated) { IsLive = true };
            var actions = new MessageActionsViewModel(gated, new Tokens(), composer, new Mutations());
            actions.SetLive(true);
            ConversationViewModel history;
            if (merged)
            {
                var merges = new MergedConversations(new PrivateState(new MemoryStore(), new Tokens()));
                await merges.MergeAsync("Joined", [chat, other]);
                history = new ConversationViewModel(new MergedChatReader(reader, merges), new(), merges: merges);
                await history.OpenAsync(chat);
                Check(history.IsMerged && history.SelectSendRoute(chat.Id));
            }
            else
            {
                history = new ConversationViewModel(reader, new());
                await history.OpenAsync(chat);
            }
            await composer.SelectAsync(chat.Id);
            Fixture? made = null;
            made = new Fixture
            {
                Chat = chat, Other = other, Mine = own, History = history, Composer = composer, Actions = gated, Sender = sender, Outbox = outbox,
                Up = null!,
            };
            made.Up = new UpToEdit(history, composer, actions, () => made!.PhotoWaiting, made.Screen, made.Log.Add);
            Check(composer.IsReady && history.SendChatId == chat.Id);
            return made;
        }

        public ValueTask DisposeAsync()
        {
            History.Dispose(); Composer.Dispose(); Outbox.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Screen : IUpToEditScreen
    {
        public string Text { get; set; } = "";
        public bool DialogOpen { get; set; }
        public bool Active { get; set; } = true;
        public bool Closed { get; set; }
        public Func<ChatMessage, bool> Holds = _ => true;
        public int HoldsAsked;
        public bool InstagramHolds(ChatMessage message) { HoldsAsked++; return Holds(message); }
    }

    // Options answered when the check says; connected throughout unless told to throw, which is the read's only way to
    // fail outward (MessageActionsViewModel turns every other failure into an empty menu).
    private sealed class GatedActions : IMessageActions, IProviderConnectionState
    {
        private TaskCompletionSource<MessageActionOptions>? pending;
        private readonly TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MenuReads;
        public bool Throwing;
        public bool AnyConnected => true;
        public bool IsConnected(string chatId) => Throwing ? throw new InvalidOperationException("Synthetic connection state failed.") : true;
        public bool IsScopeConnected(string scope) => true;
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            MenuReads++;
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            asked.TrySetResult();
            return pending.Task;
        }
        public async Task Asked(int reads)
        {
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Check(MenuReads == reads);
        }
        public void Answer(MessageActionOptions options) => pending!.SetResult(options);
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Reader(Dictionary<string, (ChatSummary Chat, ChatMessage[] Page)> chats) : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chats[chatId].Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([.. chats.Values.Select(value => value.Chat)], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(chats[chatId].Page, false, null, null));
    }

    private sealed class Sender : IMessageSender
    {
        public int Sends;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new BackendException(BackendFailure.Unavailable, "Not loaded.");
    }

    private sealed class Mutations : IMessageMutations
    {
        public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class MemoryStore : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    // Every awaited read has a deadline: one the code under check never finishes fails here rather than holding the
    // run.
    private static Task<T> Settled<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(2));

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile");
    }

    private static ChatSummary ChatOf(string id, string network) => new(id, "account", "Generated", network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Generated person")], 1);

    private static ChatMessage MessageOf(string id, string chatId, int minute, string text, bool outgoing) =>
        new(id, chatId, outgoing ? "self" : "person", outgoing ? "You" : "Person", At.AddMinutes(minute), minute.ToString("D6"), text, "text",
            outgoing, false, false, null, null, [], [], new(outgoing ? "SUCCESS" : null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, string what = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Up to edit assertion failed at UpToEditChecks.cs:{line} {what}"); }
}
