using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Storage;
using static ProtocolSharedPreferenceChecks;
using static SharedRig;
using static ProtocolTransportChecks;

// The shared state: the saved messages with their reminder times, and the custom avatars, as rows, protocol version 8;
// the saved photos' originals kept by the server and read from it only when one is opened. Two clients on one host
// (SharedRig's test server, each device a client composed by the client composition). Nothing touches a provider, an
// account or the person's data; the reminders' notifications are a synthetic presenter's.
internal static class ProtocolSharedSavedChecks
{
    public static async Task RunAsync()
    {
        await CategoriesAsync();
        await SaveAndUnsaveAsync();
        await CreateOnlyAsync();
        await RemindersAsync();
        await OwedAsync();
        await ChangedMeanwhileAsync();
        await StaleMarkAsync();
        await MarkLostAsync();
        await MarkBehindWriteAsync();
        await FirstPassAsync();
        await LateRaiseDuringQuietPeriodAsync();
        await RaisedAtOfAnotherClockIsClampedAsync();
        await AvatarsAsync();
        await LegacyAvatarAsync();
        await PhotosAsync();
        await ForgetOnSignOutAsync();
        await OldHostAsync();
        await InProcessAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedSavedChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private const string Scope = "scope-a";
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static ChatSummary SavedChat(string id = "messenger:thread") => new(id, "messenger:me", "Synthetic person", "Messenger",
        "single", Start, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new("synthetic-contact", "Synthetic person")], 1);

    private static ChatMessage SavedMessage(string chat, string id = "m1", string text = "synthetic private words", params MessageAttachment[] attachments) =>
        new(id, chat, "synthetic-sender", "Synthetic sender", Start, "1", text, "text", false, false, false, null, null, attachments, [],
            new(null, null, null, null, new Dictionary<string, bool?>()));

    private static MessageAttachment Photo(string id) => new(id + ".jpg", "img", "image/jpeg", 100, false, false, false, Id: id, SourceUrl: "src-" + id);

    // ---- A store that tells what it was asked ----

    // Keys are named in the order they first appear (k1, k2, ...), so a transcript says the same thing whatever the
    // digests are.
    private sealed class Recording : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> names = new(StringComparer.Ordinal);
        private readonly List<string> ops = [];
        private string Name(string key) { lock (names) return names.TryGetValue(key, out var name) ? name : names[key] = "k" + (names.Count + 1); }
        public string Transcript() { lock (ops) return string.Join(" ", ops); }
        public void Clear() { lock (ops) ops.Clear(); }
        private void Note(string op) { lock (ops) ops.Add(op); }
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
        {
            Note("R" + Name(key));
            lock (values) return Task.FromResult(values.TryGetValue(key, out var value) ? value.ToArray() : null);
        }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            Note("W" + Name(key));
            lock (values) values[key] = value.ToArray();
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            Note("D" + Name(key));
            lock (values) values.Remove(key);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        {
            Note("K");
            lock (values) return Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)]);
        }
    }

    // What a reminder raises: the notifications a synthetic presenter was given, and the records that claim their
    // identities.
    private sealed class Notifications
    {
        public readonly NotificationPreferences Preferences = new() { RequireUnreadSnapshot = false };
        public readonly Presenter Presenter = new();
        public readonly NotificationObserver Observer;
        public Notifications() => Observer = new NotificationObserver(null!, null!, null!, new Tokens(LocalKey), new Records(), Presenter, Preferences);
    }

    private sealed class Presenter : INotificationPresenter
    {
        public readonly List<NotificationContent> Shown = [];
        public int Count { get { lock (Shown) return Shown.Count; } }
        public Task ShowMessageAsync(NotificationContent content) { lock (Shown) Shown.Add(content); return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }

    private sealed class Records : INotificationStore
    {
        private readonly Dictionary<string, NotificationRecord> records = [];
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            lock (records)
            {
                records.TryGetValue(id, out var prior);
                var (next, result) = mutation(prior);
                if (next is not null) records[id] = next;
                return Task.FromResult(result);
            }
        }
    }

    // ---- Two devices of one server ----

    // A server and two devices of it, each a composed client with the Saved Messages it made over its replica, on its
    // clock and with its kept photos.
    private sealed class Pair : IDisposable
    {
        private readonly Folder root = new();
        public TestServer Host { get; }
        public TestClient A { get; }
        public TestClient B { get; }
        public SavedMessages SavedA => A.Saved;
        public SavedMessages SavedB => B.Saved;
        public int ChangedA, ChangedB;

        public Pair(TimeProvider? clock = null, int? highest = null, SavedPhotos? photosA = null, SavedPhotos? photosB = null, IMediaReader? media = null,
            IGoogleVoiceAccounts? voice = null, Action<string, string?>? ended = null)
        {
            Host = highest is { } version ? new TestServer { Highest = version } : new TestServer();
            Host.Media = media;
            Host.VoiceAccounts = voice;
            Host.AccountEnded = ended;
            A = new TestClient(Host, root.Sub("a"), clock: clock, photos: photosA);
            B = new TestClient(Host, root.Sub("b"), clock: clock, photos: photosB);
            SavedA.Changed += (_, _) => Interlocked.Increment(ref ChangedA);
            SavedB.Changed += (_, _) => Interlocked.Increment(ref ChangedB);
        }

        public string Sub(string name) => root.Sub(name);

        // Only B loses the server: its connection is closed and its reconnects fail until ReconnectB.
        public async Task CutOffBAsync()
        {
            B.Cut();
            await UntilAsync(() => Task.FromResult(!B.Client.IsConnected), "B cut off");
        }

        public void ReconnectB() => B.Mend();

        public async Task ReadyAsync()
        {
            await A.SyncedAsync();
            await B.SyncedAsync();
        }

        public Task SettledAsync() => UntilAsync(async () => await A.Replica.PendingCountAsync() == 0 && await B.Replica.PendingCountAsync() == 0, "the writes reaching the host");

        // The saved rows the server holds, by key, as the saved messages they are.
        public async Task<IReadOnlyList<SavedMessage>> HostSavedAsync() =>
            [.. (await Host.RowsAsync()).Where(row => row.Key.StartsWith("saved:", StringComparison.Ordinal) && !row.Deleted && row.Value is not null)
                .Select(row => SavedMessages.FromRow(row.Key, Encoding.UTF8.GetBytes(row.Value!.Value.GetRawText()))).OfType<SavedMessage>()];

        public void Dispose()
        {
            A.Dispose();
            B.Dispose();
            Host.Dispose();
            root.Dispose();
        }
    }

    private static async Task<SavedMessage?> HeldAsync(SavedMessages saved, ChatSummary chat, ChatMessage message) => await saved.GetAsync(Scope, chat.Id, message.Id);

    // ---- What is shared ----

    private static async Task CategoriesAsync()
    {
        var added = SharedCategories.All.Where(category => category.Since == ProtocolVersion.SharedSaved).ToList();
        Check(added.Count == 2 && ProtocolVersion.SharedSaved == 8 && added.All(category => category is { Row: null, Policy: SharedConflictPolicy.LastWriterWins })
            && added.Any(category => category.Category == "saved") && added.Any(category => category.Category == "avatar-v2"), "the categories of version 8");
        Check(added.All(SharedCategories.SharesEveryKey) && !SharedCategories.SharesEveryKey(SharedCategories.All.First(category => category.Category == "preferences")));
        // Filed exactly as SavedMessages and the avatars file them: by account scope for a saved message, by profile
        // for a picture.
        using var pair = new Pair();
        await pair.ReadyAsync();
        var chat = SavedChat();
        var message = SavedMessage(chat.Id);
        await pair.SavedA.SaveAsync(Scope, chat, message);
        var key = (await pair.A.Replica.KeysAsync("saved:")).Single();
        Check(key == "saved:" + NotificationIdentity.Hash(Scope) + ":" + NotificationIdentity.Hash(JsonSerializer.Serialize(new[] { chat.Id, message.Id })));
        Check(SharedCategories.Match(key, Profile) is { Since: 8, Category: "saved" } && SharedCategories.Match(key, null) is { Since: 8 } && SharedCategories.SinceOf(key, Profile) == 8);
        var avatar = PrivateState.KeyOf(Profile, "avatar-v2", "contact:messenger:x");
        Check(SharedCategories.KeyOf(Profile, SharedCategories.Avatar, "contact:messenger:x") == avatar && SharedCategories.Match(avatar, Profile) is { Since: 8, Category: "avatar-v2" });
        // Never to a peer of version 7, which keeps both on its own device; the older avatar slot (a bare conversation
        // id) was never shared.
        Check(SharedCategories.Match(key, Profile, protocol: 7) is null && SharedCategories.Match(avatar, Profile, protocol: 7) is null);
        Check(SharedCategories.Match(PrivateState.KeyOf(Profile, "avatar", "messenger:x"), Profile) is null && !SharedCategories.MayBeShared("avatar:" + new string('A', 64)));
        Console.WriteLine("PASS The saved messages and the custom avatars are shared at version 8, last writer wins, filed as their stores file them; the older avatar slot is not");
    }

    // ---- Saved Messages ----

    private static async Task SaveAndUnsaveAsync()
    {
        using var pair = new Pair();
        await pair.ReadyAsync();
        var chat = SavedChat();
        var first = SavedMessage(chat.Id, "m1", "first words");
        var second = SavedMessage(chat.Id, "m2", "second words");
        // Saved on A, it is in B's Saved Messages with no reload: B is told its list changed.
        await pair.SavedA.SaveAsync(Scope, chat, first);
        await UntilAsync(async () => (await pair.SavedB.ListAsync([Scope])).Select(saved => saved.Message.Id).SequenceEqual(["m1"]), "B's Saved Messages holding A's save");
        Check(await pair.SavedB.ContainsAsync(Scope, chat.Id, first.Id) && (await HeldAsync(pair.SavedB, chat, first))!.Message.Text == "first words");
        Check(Volatile.Read(ref pair.ChangedB) >= 1, "B was not told");
        // Saving the same message again, on either device, is done already: nothing changes and nothing more is sent.
        var puts = pair.A.Lines.Count("^shared put ");
        await pair.SavedA.SaveAsync(Scope, chat, first with { Text = "edited later" });
        await pair.SavedB.SaveAsync(Scope, chat, first with { Text = "edited later" });
        await Task.Delay(100);
        Check((await HeldAsync(pair.SavedB, chat, first))!.Message.Text == "first words" && pair.A.Lines.Count("^shared put ") == puts && pair.B.Lines.Count("^shared put ") == 0);
        // Another message, saved on B, reaches A, and a different account's scope does not see either.
        await pair.SavedB.SaveAsync(Scope, chat, second);
        await UntilAsync(async () => (await pair.SavedA.ListAsync([Scope])).Count == 2, "A's Saved Messages holding B's save");
        Check((await pair.SavedA.ListAsync(["another-scope"])).Count == 0);
        // Unsaved on A, it is gone from B, and from the server.
        await pair.SavedA.RemoveAsync(Scope, chat.Id, first.Id);
        await UntilAsync(async () => !await pair.SavedB.ContainsAsync(Scope, chat.Id, first.Id), "the unsave reaching B");
        await pair.SettledAsync();
        Check((await pair.HostSavedAsync()).Select(saved => saved.Message.Id).SequenceEqual(["m2"]));
        Check((await pair.SavedB.ListAsync([Scope])).Select(saved => saved.Message.Id).SequenceEqual(["m2"]));
        // Saved again after an unsave: it is a new save, and reaches the other device.
        await pair.SavedB.SaveAsync(Scope, chat, first with { Text = "saved anew" });
        await UntilAsync(async () => (await HeldAsync(pair.SavedA, chat, first)) is { } again && again.Message.Text == "saved anew", "the second save reaching A");
        pair.A.Lines.All.ToList().ForEach(line => Check(!line.Contains("words", StringComparison.Ordinal) && !line.Contains(chat.Id, StringComparison.Ordinal) && !line.Contains(Scope, StringComparison.Ordinal)));
        Console.WriteLine("PASS Saving on one device puts the message in the other's Saved Messages, saving it again changes nothing, and unsaving removes it everywhere");
    }

    // Both devices save the same message while neither reaches the server: the first to arrive stands, the other takes
    // its row ("already saved" counts as done).
    private static async Task CreateOnlyAsync()
    {
        using var pair = new Pair();
        await pair.ReadyAsync();
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1");
        pair.Host.Down = true;
        pair.Host.Sever();
        await UntilAsync(() => Task.FromResult(!pair.A.Client.IsConnected && !pair.B.Client.IsConnected), "both devices cut off");
        await pair.SavedA.SaveAsync(Scope, chat, message with { Text = "A's words" });
        await pair.SavedB.SaveAsync(Scope, chat, message with { Text = "B's words" });
        Check((await HeldAsync(pair.SavedA, chat, message))!.Message.Text == "A's words" && (await HeldAsync(pair.SavedB, chat, message))!.Message.Text == "B's words");
        pair.Host.Down = false;
        await pair.SettledAsync();
        var held = (await pair.HostSavedAsync()).Single();
        await UntilAsync(async () => (await HeldAsync(pair.SavedA, chat, message))!.Message.Text == held.Message.Text && (await HeldAsync(pair.SavedB, chat, message))!.Message.Text == held.Message.Text,
            "both devices holding the one row that stands");
        // One create stood; the other found it there (a conflict) and took it, which it did not send again.
        Check(pair.A.Lines.Count("^shared put n=1 conflicts=1") + pair.B.Lines.Count("^shared put n=1 conflicts=1") == 1);
        Console.WriteLine("PASS Two devices saving the same message offline end with the one row that reached the host first, on both");
    }

    // ---- Reminders ----

    private static readonly IReadOnlyDictionary<string, string> Accounts = new Dictionary<string, string> { ["messenger:me"] = Scope };

    // A device's reminders over its Saved Messages, on its own clock and with its own notifications.
    private sealed class Remind : IDisposable
    {
        private readonly ManualClock clock;
        public readonly Notifications Notifications = new();
        private readonly List<string> log = [];
        public readonly MessageReminders Reminders;

        public Remind(SavedMessages saved, ManualClock clock)
        {
            this.clock = clock;
            Reminders = new MessageReminders(saved, _ => Task.FromResult(Accounts), Notifications.Observer, clock, log: line => { lock (log) log.Add(line); });
        }

        public int Shown => Notifications.Presenter.Count;
        public IReadOnlyList<string> AllLog { get { lock (log) return [.. log]; } }
        public int Delivered => AllLog.Count(line => line.StartsWith("message-reminder delivered", StringComparison.Ordinal));
        public int Owed => AllLog.Count(line => line.Contains("via=other_device", StringComparison.Ordinal));

        // Moves this device's clock a little (or by `by`) and lets the pass it wakes finish.
        public async Task TickAsync(TimeSpan? by = null)
        {
            clock.Advance(by ?? TimeSpan.FromMilliseconds(1));
            await Reminders.Idle;
        }

        public void Dispose() => Reminders.Dispose();
    }

    private static async Task RemindersAsync()
    {
        var clock = new ManualClock(Start);
        using var pair = new Pair(clock);
        await pair.ReadyAsync();
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "remind me");
        var at = Start.AddHours(1);
        await pair.SavedA.SaveAsync(Scope, chat, message);
        await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: { } due } && due == at, "the reminder time reaching B");
        using var a = new Remind(pair.SavedA, clock);
        using var b = new Remind(pair.SavedB, clock);
        a.Reminders.Start(TimeSpan.Zero);
        b.Reminders.Start(TimeSpan.Zero);
        await a.TickAsync(); await b.TickAsync();
        Check(a.Shown == 0 && b.Shown == 0);
        // Its time comes on both devices at once: each raises it for itself, once.
        clock.Advance(TimeSpan.FromHours(1));
        await a.Reminders.Idle; await b.Reminders.Idle;
        Check(a.Shown == 1 && b.Shown == 1, $"A showed {a.Shown}, B {b.Shown}");
        await pair.SettledAsync();
        // Marked reminded everywhere, once: no device holds it as pending, and the server's row says it was raised at
        // that time.
        foreach (var saved in new[] { pair.SavedA, pair.SavedB })
            await UntilAsync(async () => (await HeldAsync(saved, chat, message)) is { RemindAt: null, RemindedAt: { } done } && done == at, "the reminder marked raised everywhere");
        Check((await pair.HostSavedAsync()).Single() is { RemindAt: null, RemindedAt: { } hostDone } && hostDone == at);
        // And nothing more is raised however long they go on: neither is "new" again.
        for (var pass = 0; pass < 4; pass++)
        {
            await a.TickAsync(TimeSpan.FromMinutes(5)); await b.TickAsync(TimeSpan.FromMinutes(5));
        }
        Check(a.Shown == 1 && b.Shown == 1 && a.Delivered == 1 && b.Delivered == 1);
        // Nothing here sent anything: the synthetic notifications are all there is, and no log line names a message.
        foreach (var line in a.AllLog.Concat(b.AllLog).Concat(pair.A.Lines.All).Concat(pair.B.Lines.All))
            Check(!line.Contains("remind me", StringComparison.Ordinal) && !line.Contains(chat.Id, StringComparison.Ordinal) && !line.Contains(chat.Title, StringComparison.Ordinal));
        Console.WriteLine("PASS A reminder fires once on every running device and is marked reminded once, everywhere, however the two race");
    }

    // A device is later than the other: the mark of the first arrives before its own alarm is due, and the reminder
    // still fires there, once, with no mark of its own.
    private static async Task OwedAsync()
    {
        var clockA = new ManualClock(Start);
        var clockB = new ManualClock(Start);
        using var pair = new Pair(clockA);
        await pair.ReadyAsync();
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "remind me");
        var at = Start.AddHours(1);
        await pair.SavedA.SaveAsync(Scope, chat, message);
        await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: { } due } && due == at, "the reminder time reaching B");
        using var a = new Remind(pair.SavedA, clockA);
        using var b = new Remind(pair.SavedB, clockB);
        a.Reminders.Start(TimeSpan.Zero);
        b.Reminders.Start(TimeSpan.Zero);
        await a.TickAsync(); await b.TickAsync();
        var changedB = Volatile.Read(ref pair.ChangedB);
        // A's clock reaches it first: A raises it and marks the row.
        clockA.Advance(TimeSpan.FromHours(1));
        await a.Reminders.Idle;
        Check(a.Shown == 1);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: null, RemindedAt: { } done } && done == at && Volatile.Read(ref pair.ChangedB) > changedB, "A's mark reaching B");
        var putsB = pair.B.Lines.Count("^shared put ");
        // B is not due yet by its own clock: nothing is raised, and the time stays owed.
        await b.TickAsync();
        Check(b.Shown == 0);
        clockB.Advance(TimeSpan.FromHours(1));
        await b.Reminders.Idle;
        Check(b.Shown == 1 && b.Delivered == 1 && b.Owed == 1, $"B showed {b.Shown}");
        // B marked nothing: the row already said so, and it is B's own part that is done.
        await pair.SettledAsync();
        Check(pair.B.Lines.Count("^shared put ") == putsB && pair.B.Lines.Count("^shared put ") == 0);
        for (var pass = 0; pass < 3; pass++) { await a.TickAsync(TimeSpan.FromMinutes(5)); await b.TickAsync(TimeSpan.FromMinutes(5)); }
        Check(a.Shown == 1 && b.Shown == 1);
        Console.WriteLine("PASS A reminder another device raised first still fires on a device that has not reached its time yet, once, and writes nothing");
    }

    // The owed time is only owed while the row says what it said: set again, cancelled or unsaved, a device raises
    // nothing for the old one.
    private static async Task ChangedMeanwhileAsync()
    {
        var clockA = new ManualClock(Start);
        var clockB = new ManualClock(Start);
        using var pair = new Pair(clockA);
        await pair.ReadyAsync();
        var chat = SavedChat();
        var at = Start.AddHours(1);
        var later = Start.AddHours(3);
        var cancelled = SavedMessage(chat.Id, "cancelled");
        var moved = SavedMessage(chat.Id, "moved");
        var unsaved = SavedMessage(chat.Id, "unsaved");
        foreach (var message in new[] { cancelled, moved, unsaved })
            await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await UntilAsync(async () => (await pair.SavedB.ListAsync([Scope])).Count(saved => saved.RemindAt == at) == 3, "the three reminders reaching B");
        using var a = new Remind(pair.SavedA, clockA);
        using var b = new Remind(pair.SavedB, clockB);
        a.Reminders.Start(TimeSpan.Zero);
        b.Reminders.Start(TimeSpan.Zero);
        await a.TickAsync(); await b.TickAsync();
        // Cancelled before it is due: nobody raises it.
        await pair.SavedA.SetReminderAsync(Scope, chat, cancelled, null);
        // A raises the other two, and B hears of it.
        var changedB = Volatile.Read(ref pair.ChangedB);
        clockA.Advance(TimeSpan.FromHours(1));
        await a.Reminders.Idle;
        Check(a.Shown == 2, $"A showed {a.Shown}");
        await UntilAsync(async () => (await pair.SavedB.ListAsync([Scope])).Count(saved => saved.RemindedAt == at) == 2 && Volatile.Read(ref pair.ChangedB) > changedB, "A's marks reaching B");
        await b.TickAsync();
        // Before B's clock reaches it, one is set again for later, and one is unsaved.
        await pair.SavedA.SetReminderAsync(Scope, chat, moved, later);
        await pair.SavedA.RemoveAsync(Scope, chat.Id, unsaved.Id);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, moved)) is { RemindAt: { } next } && next == later && !await pair.SavedB.ContainsAsync(Scope, chat.Id, unsaved.Id), "B hearing of both");
        await b.TickAsync();
        clockB.Advance(TimeSpan.FromHours(1));
        await b.Reminders.Idle;
        Check(b.Shown == 0, $"B showed {b.Shown} for times that were cancelled, set again or unsaved");
        // The new time is its own reminder, on both.
        clockA.Advance(TimeSpan.FromHours(2)); clockB.Advance(TimeSpan.FromHours(2));
        await a.Reminders.Idle; await b.Reminders.Idle;
        Check(a.Shown == 3 && b.Shown == 1, $"A {a.Shown}, B {b.Shown}");
        Console.WriteLine("PASS A time another device cancelled, set again or unsaved is not raised for the old one, and the new time is its own reminder everywhere");
    }

    // A device that raises a reminder without having heard that the time was changed marks it only while the row is as
    // it read it: the newer time stands.
    private static async Task StaleMarkAsync()
    {
        var clockA = new ManualClock(Start);
        var clockB = new ManualClock(Start);
        using var pair = new Pair(clockA);
        await pair.ReadyAsync();
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "remind me");
        var at = Start.AddHours(1);
        var later = Start.AddHours(5);
        await pair.SavedA.SaveAsync(Scope, chat, message);
        await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: { } due } && due == at, "the reminder time reaching B");
        using var b = new Remind(pair.SavedB, clockB);
        b.Reminders.Start(TimeSpan.Zero);
        await b.TickAsync();
        // B loses the server; A sets a new time meanwhile; B's time comes and it raises the old one, offline.
        await pair.CutOffBAsync();
        await pair.SavedA.SetReminderAsync(Scope, chat, message, later);
        await UntilAsync(async () => (await pair.HostSavedAsync()).SingleOrDefault()?.RemindAt == later, "A's new time reaching the host");
        clockB.Advance(TimeSpan.FromHours(1));
        await b.Reminders.Idle;
        Check(b.Shown == 1);
        Check((await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: null, RemindedAt: { } mark } && mark == at, "B's own mark");
        pair.ReconnectB();
        await pair.SettledAsync();
        // B's mark found the server's row moved on, and the server's row was taken: the new time stands, on both.
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: { } kept } && kept == later, "the newer time standing on B");
        Check((await pair.HostSavedAsync()).Single() is { RemindAt: { } hostKept, RemindedAt: null } && hostKept == later);
        Check(pair.B.Lines.Count("^shared put n=1 conflicts=1") == 1);
        Console.WriteLine("PASS A stale mark never undoes a time set meanwhile: the mark goes only while the row is as it was read");
    }

    // This device raised the reminder, and its mark lost to another device's rewrite of the row with the same time: the
    // entry is pending again, and only the mark is made again; the reminder is not raised a second time.
    private static async Task MarkLostAsync()
    {
        var clockA = new ManualClock(Start);
        var clockB = new ManualClock(Start);
        using var pair = new Pair(clockA);
        await pair.ReadyAsync();
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "remind me");
        var at = Start.AddHours(1);
        await pair.SavedA.SaveAsync(Scope, chat, message);
        await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: { } due } && due == at, "the reminder time reaching B");
        using var b = new Remind(pair.SavedB, clockB);
        b.Reminders.Start(TimeSpan.Zero);
        await b.TickAsync();
        await pair.CutOffBAsync();
        // A sets the very same time again: the row is rewritten, so B's copy of it is out of date.
        await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await pair.SettledAsync();
        clockB.Advance(TimeSpan.FromHours(1));
        await b.Reminders.Idle;
        Check(b.Shown == 1 && (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: null });
        pair.ReconnectB();
        // B's mark finds the server's row moved on and takes it, which is pending again; the mark is made again and
        // nothing more is shown.
        await UntilAsync(async () => pair.B.Lines.Count("^shared put n=1 conflicts=1") == 1, "B's mark losing");
        await UntilAsync(async () =>
        {
            await b.TickAsync();
            return (await pair.HostSavedAsync()).Single() is { RemindAt: null, RemindedAt: { } done } && done == at;
        }, "the mark made again reaching the host");
        for (var pass = 0; pass < 3; pass++) await b.TickAsync(TimeSpan.FromMinutes(1));
        Check(b.Shown == 1 && b.Delivered == 1, $"B showed {b.Shown}");
        Console.WriteLine("PASS A mark that lost to another device's rewrite of the same time is made again, and the reminder is not raised a second time");
    }

    // The first state.put's answer is held back after the host has committed it, as a slow link would: what the device
    // queues meanwhile waits behind it.
    private sealed class Slow(ISharedState inner) : ISharedState
    {
        private int puts;
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.GetAsync(request, protocol, cancellationToken);
        public async Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            var result = await inner.PutAsync(request, protocol, cancellationToken);
            if (Interlocked.Increment(ref puts) == 1)
            {
                Committed.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    // A reminder not yet taken by the server (no rev from it) is marked raised while its first write is on its way: the
    // mark waits for that write's rev and is made against it, so a time another device sets in between stands (it was
    // queued unconditionally, and cleared the newer time).
    private static async Task MarkBehindWriteAsync()
    {
        using var pair = new Pair();
        await pair.ReadyAsync();
        var slow = new Slow(pair.Host.Store);
        pair.Host.Serving = slow;
        pair.Host.Sever();
        await pair.A.SyncedAsync(2); await pair.B.SyncedAsync(2);
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "remind me");
        var at = Start.AddHours(1);
        var later = Start.AddHours(5);
        // A's first write is committed by the server, and its answer is on its way.
        await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await slow.Committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The reminder is raised on A and marked; another device then sets a later time.
        Check(await pair.SavedA.MarkRemindedAsync(Scope, chat.Id, message.Id, at));
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { } seen && seen.RemindAt == at, "B holding A's reminder");
        await pair.SavedB.SetReminderAsync(Scope, chat, message, later);
        await UntilAsync(async () => (await pair.HostSavedAsync()).SingleOrDefault()?.RemindAt == later, "B's later time reaching the host");
        slow.Release.SetResult();
        await pair.SettledAsync();
        // The mark was made against the first write's rev, found the row moved on, and the later time stands, on the
        // server and on both devices.
        Check((await pair.HostSavedAsync()).Single() is { RemindAt: { } kept, RemindedAt: null } && kept == later, "the host's row");
        await UntilAsync(async () => (await HeldAsync(pair.SavedA, chat, message)) is { RemindAt: { } held } && held == later, "the later time standing on A");
        Console.WriteLine("PASS A reminder marked raised before the server took its first write is marked against that write's rev, so a time set meanwhile stands");
    }

    // A device that has not made its first pass (still in its quiet period) when another raises the reminder still
    // raises it once, itself.
    private static async Task FirstPassAsync()
    {
        var clockA = new ManualClock(Start);
        var clockB = new ManualClock(Start);
        using var pair = new Pair(clockA);
        await pair.ReadyAsync();
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "remind me");
        var at = Start.AddHours(1);
        await pair.SavedA.SaveAsync(Scope, chat, message);
        await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: { } due } && due == at, "the reminder time reaching B");
        using var a = new Remind(pair.SavedA, clockA);
        using var b = new Remind(pair.SavedB, clockB);
        a.Reminders.Start(TimeSpan.Zero);
        // B has only just started: its quiet period runs, and it has read nothing.
        b.Reminders.Start(TimeSpan.FromSeconds(30));
        await a.TickAsync();
        clockA.Advance(TimeSpan.FromHours(1));
        await a.Reminders.Idle;
        Check(a.Shown == 1);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: null, RemindedAt: { } done } && done == at, "A's mark reaching B");
        Check(b.Shown == 0);
        // B's quiet period ends and its time has come: its first pass raises it, once, and writes nothing.
        clockB.Advance(TimeSpan.FromHours(1));
        await b.Reminders.Idle;
        Check(b.Shown == 1 && b.Delivered == 1 && b.Owed == 1, $"B showed {b.Shown}");
        for (var pass = 0; pass < 3; pass++) await b.TickAsync(TimeSpan.FromMinutes(1));
        Check(b.Shown == 1 && pair.B.Lines.Count("^shared put ") == 0);
        Console.WriteLine("PASS A reminder another device raised during this device's quiet period is still raised on this device's first pass, once");
    }

    // A reminder due at 12:00 is raised late, at 12:00:10, by a device that was busy; the device that starts at
    // 12:00:05 is still in its quiet period and has read nothing. The row says it was reminded for 12:00, which is
    // before this device began running; the moment it was raised, which is after, is what decides that this device was
    // running for it.
    private static async Task LateRaiseDuringQuietPeriodAsync()
    {
        var at = Start.AddHours(1);
        var clockA = new ManualClock(Start);
        var clockB = new ManualClock(at.AddSeconds(5));
        using var pair = new Pair(clockA);
        await pair.ReadyAsync();
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "remind me");
        await pair.SavedA.SaveAsync(Scope, chat, message);
        await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: { } due } && due == at, "the reminder time reaching B");
        using var a = new Remind(pair.SavedA, clockA);
        using var b = new Remind(pair.SavedB, clockB);
        a.Reminders.Start(TimeSpan.Zero);
        b.Reminders.Start(TimeSpan.FromSeconds(30));
        await a.TickAsync();
        clockA.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(10));
        await a.Reminders.Idle;
        Check(a.Shown == 1);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: null, RemindedAt: { } done } && done == at, "A's mark reaching B");
        Check(b.Shown == 0);
        clockB.Advance(TimeSpan.FromSeconds(40));
        await b.Reminders.Idle;
        Check(b.Shown == 1 && b.Delivered == 1 && b.Owed == 1, $"B showed {b.Shown} of a reminder raised after it started");
        for (var pass = 0; pass < 3; pass++) await b.TickAsync(TimeSpan.FromMinutes(1));
        Check(b.Shown == 1 && pair.B.Lines.Count("^shared put ") == 0);
        Console.WriteLine("PASS A reminder another device raised late, after this device started and during its quiet period, is raised on this device once");
    }

    // The moment a reminder was raised is the raising device's clock, which may be wrong by any amount: one before the
    // reminder was due cannot be earlier than the reminder (it is lifted to the time it was due), so a device that was
    // running when it was due, and has read nothing yet, still raises it.
    private static async Task RaisedAtOfAnotherClockIsClampedAsync()
    {
        var at = Start.AddHours(1);
        var clockA = new ManualClock(Start);
        var clockB = new ManualClock(Start);
        // What the saved messages stamp a mark with: a day behind.
        var lagging = new ManualClock(Start.AddDays(-1));
        using var pair = new Pair(lagging);
        await pair.ReadyAsync();
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "remind me");
        await pair.SavedA.SaveAsync(Scope, chat, message);
        await pair.SavedA.SetReminderAsync(Scope, chat, message, at);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: { } due } && due == at, "the reminder time reaching B");
        using var a = new Remind(pair.SavedA, clockA);
        using var b = new Remind(pair.SavedB, clockB);
        a.Reminders.Start(TimeSpan.Zero);
        b.Reminders.Start(TimeSpan.FromSeconds(30));
        await a.TickAsync();
        clockA.Advance(TimeSpan.FromHours(1));
        await a.Reminders.Idle;
        Check(a.Shown == 1);
        await UntilAsync(async () => (await HeldAsync(pair.SavedB, chat, message)) is { RemindAt: null, RemindedAt: { } done } && done == at, "A's mark reaching B");
        clockB.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await b.Reminders.Idle;
        Check(b.Shown == 1 && b.Owed == 1, $"B showed {b.Shown} of a reminder marked by a clock a day behind");
        Console.WriteLine("PASS A reminder stamped by a clock that is wrong is judged by a moment no earlier than its due time, and no later than now");
    }

    // ---- Custom avatars ----

    private static async Task AvatarsAsync()
    {
        using var pair = new Pair();
        await pair.ReadyAsync();
        using var onA = new LocalAvatarRows(pair.A.State);
        using var onB = new LocalAvatarRows(pair.B.State);
        const string person = "contact:messenger:alex", legacy = "messenger:alex", group = "chat:messenger:group";
        var heard = new List<string>();
        onB.Changed += (_, id) => { lock (heard) heard.Add(id); };
        // B has drawn the picture before (nothing chosen), so it is one it will be told of.
        Check(await onB.ReadAsync(person, legacy) is null && await onB.ReadAsync(group) is null);
        // A picture larger than a row's inline limit (a 256 px picture is often more): it comes by its size, and B
        // reads it with state.get.
        var picture = new byte[200_000];
        new Random(8).NextBytes(picture);
        var gets = pair.Host.Served.Count(ProtocolMethods.StateGet);
        await onA.StoreAsync(await pair.A.State.EpochAsync(), person, legacy, picture);
        await UntilAsync(async () => await onB.ReadAsync(person, legacy) is { } seen && seen.SequenceEqual(picture), "the picture reaching B");
        Check(pair.Host.Served.Count(ProtocolMethods.StateGet) > gets, "the large picture did not come by state.get");
        await UntilAsync(() => Task.FromResult(heard.Contains(person)), "B being told the picture changed");
        // A small one comes with its commit, and a removal is told as a change too.
        await onA.StoreAsync(await pair.A.State.EpochAsync(), group, group, [1, 2, 3]);
        await UntilAsync(async () => await onB.ReadAsync(group) is { Length: 3 }, "the small picture reaching B");
        var removed = await onA.ForgetAsync(Profile, ["messenger:group"]);
        Check(removed.Chosen == 1);
        await UntilAsync(async () => await onB.ReadAsync(group) is null, "the removal reaching B");
        lock (heard) Check(heard.Count(id => id == group) >= 2, "B was not told of the small picture and its removal");
        // Last writer wins: A chooses the provider's picture over its own earlier one.
        await onA.StoreAsync(await pair.A.State.EpochAsync(), person, legacy, null);
        await UntilAsync(async () => await onB.ReadAsync(person, legacy) is null, "the provider's picture chosen on A reaching B");
        await pair.SettledAsync();
        Check((await pair.Host.RowsAsync()).Count(row => row.Key.StartsWith("avatar-v2:", StringComparison.Ordinal)) >= 1);
        foreach (var line in pair.A.Lines.All.Concat(pair.B.Lines.All).Concat(pair.Host.Lines.All))
            Check(!line.Contains(person, StringComparison.Ordinal) && !line.Contains("alex", StringComparison.Ordinal));
        Console.WriteLine("PASS A picture chosen on one device reaches the other (a large one by state.get), the other is told which picture changed, and the last choice stands");
    }

    // A photo chosen by an older release, kept as it came: a small one is copied into a shared row; one larger than the
    // server keeps a row stays in the older slot (never shared), is read from there, and is not lost to the snapshot
    // that would drop a row the server never took.
    private static async Task LegacyAvatarAsync()
    {
        using var pair = new Pair();
        await pair.ReadyAsync();
        using var onA = new LocalAvatarRows(pair.A.State);
        using var onB = new LocalAvatarRows(pair.B.State);
        var small = new byte[10_000];
        var large = new byte[900_000];
        new Random(3).NextBytes(small);
        new Random(4).NextBytes(large);
        await pair.A.State.WriteAsync(Profile, "avatar", "messenger:small", small);
        await pair.A.State.WriteAsync(Profile, "avatar", "messenger:large", large);
        Check((await onA.ReadAsync("contact:messenger:small", "messenger:small"))!.SequenceEqual(small));
        Check((await onA.ReadAsync("contact:messenger:large", "messenger:large"))!.SequenceEqual(large));
        await UntilAsync(async () => await onB.ReadAsync("contact:messenger:small") is { } seen && seen.SequenceEqual(small), "the small legacy photo reaching B");
        await pair.SettledAsync();
        // The large one's base64 is past a row's limit: no row was made for it, here or there, and it still reads from
        // the older slot, after a snapshot too.
        Check((await pair.A.Replica.KeysAsync("avatar-v2:")).Count == 1 && await onB.ReadAsync("contact:messenger:large") is null);
        pair.Host.Sever();
        await pair.A.SyncedAsync(2);
        Check((await onA.ReadAsync("contact:messenger:large", "messenger:large"))!.SequenceEqual(large) && (await pair.A.Replica.KeysAsync("avatar-v2:")).Count == 1);
        Console.WriteLine("PASS A photo from an older release too large for a row stays in the older slot instead of becoming a row the host would not keep");
    }

    // The server lets the originals of an account go when it is signed out there (or Google's local data is reset), as
    // a PC does, and keeps the saved messages.
    private static async Task ForgetOnSignOutAsync()
    {
        using var folder = new Folder();
        var service = new Provider();
        SavedPhotos? onHost = null;
        var router = new Router(() => onHost!, service);
        onHost = new SavedPhotos(new SavedPhotoStore(folder.Sub("host-photos.db"), new Copying()), () => router);
        var voice = new ProtocolStateChecks.VoiceFake();
        ServerSavedPhotos? keeper = null;
        using var pair = new Pair(media: router, voice: voice, ended: (account, key) => keeper?.Ended(account, key));
        var keeperLog = new List<string>();
        keeper = new ServerSavedPhotos(pair.Host.Store, onHost, line => { lock (keeperLog) keeperLog.Add(line); });
        using var held = keeper;
        await pair.ReadyAsync();
        var voiceChat = SavedChat(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Account("v1") + ":thread");
        var otherVoice = SavedChat(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Account("v2") + ":thread");
        var messenger = SavedChat();
        var google = SavedChat("google-direct:thread");
        var photos = new[] { (voiceChat, "pv1"), (otherVoice, "pv2"), (messenger, "pm"), (google, "pg") };
        foreach (var (chat, id) in photos) await pair.SavedA.SaveAsync(Scope, chat, SavedMessage(chat.Id, "m-" + id, "words", Photo(id)));
        await UntilAsync(async () => (await pair.HostSavedAsync()).Count == 4, "the saves reaching the host");
        await keeper.IdleAsync(); await onHost.WhenIdleAsync();
        foreach (var (_, id) in photos) Check(await onHost.HoldsAsync(Photo(id)), id);
        // One Voice number gone (its sign-out on the server forgets it, GoogleVoiceAccounts.Forget): only its originals
        // go; the saved message stays.
        keeper.Ended("voice", "v1");
        await UntilAsync(async () => !await onHost.HoldsAsync(Photo("pv1")), "the signed-out account's original going");
        Check(await onHost.HoldsAsync(Photo("pv2")) && await onHost.HoldsAsync(Photo("pm")) && await onHost.HoldsAsync(Photo("pg")) && (await pair.HostSavedAsync()).Count == 4);
        // The others by the server's word of them.
        keeper.Ended("messenger", null);
        await UntilAsync(async () => !await onHost.HoldsAsync(Photo("pm")), "Messenger's original going");
        keeper.Ended("google-reset", null);
        await UntilAsync(async () => !await onHost.HoldsAsync(Photo("pg")), "Google's original going after a reset");
        keeper.Ended("instagram", null);
        keeper.Ended("voice", null);
        keeper.Ended("nothing-we-know", null);
        await keeper.IdleAsync();
        Check(await onHost.HoldsAsync(Photo("pv2")));
        lock (keeperLog)
            Check(keeperLog.Where(line => line.Contains("forgotten", StringComparison.Ordinal)).All(line => Regex.IsMatch(line, "^server saved photos forgotten reason=(signed_out|reset) photos=\\d+$"))
                && keeperLog.Count(line => line.Contains("forgotten reason=signed_out photos=1", StringComparison.Ordinal)) == 2
                && keeperLog.Count(line => line.Contains("forgotten reason=reset photos=1", StringComparison.Ordinal)) == 1, string.Join(" | ", keeperLog));
        Console.WriteLine("PASS Signing an account out of the server (or resetting Google's local data) lets that account's saved photos' originals go and keeps the saved messages");
    }

    // ---- The saved photos' originals ----

    // What the services have: counts each read, and answers each photo with bytes of its own (3 MiB, more than a frame
    // carries at once).
    private sealed class Provider : IMediaReader
    {
        public readonly List<string> Reads = [];
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            lock (Reads) Reads.Add(attachment.Id + (inline ? ":inline" : ":full"));
            return Task.FromResult(Bytes(attachment.Id!));
        }
        public int Count { get { lock (Reads) return Reads.Count; } }
        public static byte[] Bytes(string id)
        {
            var bytes = new byte[3 * 1024 * 1024];
            new Random(id.GetHashCode(StringComparison.Ordinal) ^ 0x5eed).NextBytes(bytes);
            return bytes;
        }
    }

    // The photo store clears the bytes it was given once sealed (an owner is sealed from its own array), so the
    // protector must hand back a copy, as a real one does.
    private sealed class Copying : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }

    // The server's media router as it reads a photo that is opened: its kept original first, then the service.
    private sealed class Router(Func<SavedPhotos> kept, IMediaReader service) : IMediaReader
    {
        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            if (!inline && await kept().ReadAsync(attachment, cancellationToken) is { } original) return original;
            return await service.ReadImageAsync(attachment, cancellationToken, inline);
        }
    }

    private static async Task PhotosAsync()
    {
        using var folder = new Folder();
        var service = new Provider();
        var ownA = new Provider();
        SavedPhotos? onHost = null;
        var router = new Router(() => onHost!, service);
        onHost = new SavedPhotos(new SavedPhotoStore(folder.Sub("host-photos.db"), new Copying()), () => router);
        var photosA = new SavedPhotos(new SavedPhotoStore(folder.Sub("a-photos.db"), new Copying()), () => ownA);
        var clock = new ManualClock(Start);
        using var pair = new Pair(clock, photosA: photosA, media: router);
        var keeperLog = new List<string>();
        using var keeper = new ServerSavedPhotos(pair.Host.Store, onHost, line => { lock (keeperLog) keeperLog.Add(line); });
        await pair.ReadyAsync();
        var media = new MediaProxy(pair.B.Client, new ServerStateCache());
        var chat = SavedChat();
        var photo = Photo("p1");
        var message = SavedMessage(chat.Id, "m1", "a photo", photo, Photo("p2"));
        await pair.SavedA.SaveAsync(Scope, chat, message);
        await UntilAsync(async () => (await pair.HostSavedAsync()).Count == 1, "the saved message reaching the host");
        await keeper.IdleAsync();
        await onHost.WhenIdleAsync();
        // The server read each original once, from the service; the device that saved kept none of its own.
        Check(service.Reads.Order().SequenceEqual(["p1:full", "p2:full"]) && ownA.Count == 0 && await onHost.HoldsAsync(photo) && await onHost.HoldsAsync(Photo("p2")));
        Check(await photosA.UsageAsync() is { Photos: 0 });
        // B has the saved message and nothing of its photos: nothing was asked of the server for them.
        await UntilAsync(async () => await pair.SavedB.ContainsAsync(Scope, chat.Id, message.Id), "B holding the saved message");
        Check(pair.Host.Served.Count(ProtocolMethods.MediaRead) == 0, "an original was sent before it was opened");
        // Opened on B, the original comes from the server's copy, whole, and the service is not asked again.
        var opened = await media.ReadImageAsync(photo);
        Check(opened.SequenceEqual(Provider.Bytes("p1")) && service.Count == 2 && pair.Host.Served.Count(ProtocolMethods.MediaRead) >= 3, $"{pair.Host.Served.Count(ProtocolMethods.MediaRead)} chunks");
        // The reminder's time rewrites the row, and the photos are not read again for it.
        await pair.SavedA.SetReminderAsync(Scope, chat, message, Start.AddHours(1));
        await pair.SettledAsync();
        await keeper.IdleAsync();
        await onHost.WhenIdleAsync();
        Check(service.Count == 2);
        // Unsaved on A, the server lets the originals go.
        await pair.SavedA.RemoveAsync(Scope, chat.Id, message.Id);
        await UntilAsync(async () => !await onHost.HoldsAsync(photo) && !await onHost.HoldsAsync(Photo("p2")), "the server letting the originals go");
        Check(await onHost.UsageAsync() is { Photos: 0 });
        // A photo another saved message still shows is kept until the last of them is unsaved.
        var other = SavedMessage(chat.Id, "m2", "same photo", photo);
        await pair.SavedA.SaveAsync(Scope, chat, other);
        await pair.SavedB.SaveAsync(Scope, chat, SavedMessage(chat.Id, "m3", "the same photo again", photo));
        await UntilAsync(async () => (await pair.HostSavedAsync()).Count == 2, "both saves reaching the host");
        await keeper.IdleAsync(); await onHost.WhenIdleAsync();
        await pair.SavedA.RemoveAsync(Scope, chat.Id, other.Id);
        await UntilAsync(async () => (await pair.HostSavedAsync()).Count == 1, "the first unsave reaching the host");
        await keeper.IdleAsync(); await onHost.WhenIdleAsync();
        Check(await onHost.HoldsAsync(photo));
        // A row that is no saved message (damaged, or from a build that wrote it otherwise) is passed over, and the
        // keeper goes on.
        var damaged = (await pair.Host.Store.PutAsync(new StatePutParams("damaged-row", [new SharedWrite("saved:" + new string('A', 64) + ":" + new string('B', 64), JsonSerializer.SerializeToElement(new { Version = 1 }))]))).Results.Single();
        Check(damaged.Status == SharedWriteStatus.Written);
        await keeper.IdleAsync();
        await pair.SavedB.SaveAsync(Scope, chat, SavedMessage(chat.Id, "m4", "after the damaged one", Photo("p4")));
        await UntilAsync(async () => (await pair.HostSavedAsync()).Count == 2, "the save after the damaged row reaching the host");
        await keeper.IdleAsync(); await onHost.WhenIdleAsync();
        Check(await onHost.HoldsAsync(Photo("p4")));
        // What the keeper says is counts and fixed words.
        lock (keeperLog) Check(keeperLog.Count > 0 && keeperLog.All(line => Regex.IsMatch(line, "^server saved photos (queued|released) photos=\\d+$")), string.Join(" | ", keeperLog));
        foreach (var line in pair.A.Lines.All.Concat(pair.B.Lines.All).Concat(pair.Host.Lines.All))
            Check(!line.Contains("p1", StringComparison.Ordinal) && !line.Contains(chat.Id, StringComparison.Ordinal) && !line.Contains(Scope, StringComparison.Ordinal));
        Console.WriteLine("PASS The server keeps the saved photos' originals from the rows, a device fetches one only when it opens it, and the server lets it go when the last saved message is unsaved");
    }

    // ---- A server of 7 ----

    private static async Task OldHostAsync()
    {
        using var folder = new Folder();
        var ownA = new Provider();
        var photosA = new SavedPhotos(new SavedPhotoStore(folder.Sub("a-photos.db"), new Copying()), () => ownA);
        using var pair = new Pair(photosA: photosA, highest: 7);
        await pair.ReadyAsync();
        using var onA = new LocalAvatarRows(pair.A.State);
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "kept here", Photo("p1"));
        await pair.SavedA.SaveAsync(Scope, chat, message);
        await onA.StoreAsync(await pair.A.State.EpochAsync(), "contact:messenger:alex", "messenger:alex", [9, 9]);
        await photosA.WhenIdleAsync();
        await Task.Delay(100);
        // Everything stays on A: nothing reached the host or B, the writes wait, and A keeps the original itself
        // (nothing else will).
        Check((await pair.Host.RowsAsync()).All(row => !row.Key.StartsWith("saved", StringComparison.Ordinal) && !row.Key.StartsWith("avatar", StringComparison.Ordinal)) && pair.A.Lines.Count("^shared put ") == 0);
        Check((await pair.SavedA.ListAsync([Scope])).Count == 1 && (await pair.SavedB.ListAsync([Scope])).Count == 0 && await pair.B.State.ReadAsync<object>(Profile, "avatar-v2", "contact:messenger:alex") is null);
        Check(ownA.Count == 1 && await photosA.HoldsAsync(Photo("p1")) && await pair.A.Replica.PendingCountAsync() >= 2);
        // The server is upgraded: what waited goes, and B has it.
        pair.Host.Highest = ProtocolVersion.Current;
        pair.Host.Sever();
        await UntilAsync(async () => (await pair.SavedB.ListAsync([Scope])).Count == 1 && await pair.B.State.ReadAsync<JsonElement?>(Profile, "avatar-v2", "contact:messenger:alex") is not null,
            "what waited for a host of 8 reaching B");
        Console.WriteLine("PASS A host of 7 keeps the saved messages and the avatars on each device (the photos' originals too), held for a host that keeps them");
    }

    // ---- The in-process app and the loopback: nothing changes ----

    // Their state.db shares nothing, so SavedMessages, MessageReminders and LocalAvatarStore run exactly the code they
    // ran before protocol 8. This holds the store calls they make for a script to the transcript the code made before
    // protocol 8 (the same check was run against that code first), with every event they raise and the notifications a
    // reminder shows.
    private static async Task InProcessAsync()
    {
        var store = new Recording();
        var clock = new ManualClock(Start);
        var saved = new SavedMessages(store, clock);
        var changed = 0;
        saved.Changed += (_, _) => changed++;
        var chat = SavedChat();
        var message = SavedMessage(chat.Id, "m1", "synthetic private words", Photo("p1"));
        var at = Start.AddHours(1);

        await saved.SaveAsync(Scope, chat, message);
        Check(store.Transcript() == "Rk1 Wk1" && changed == 1, store.Transcript());
        store.Clear();
        await saved.SaveAsync(Scope, chat, message);
        Check(store.Transcript() == "Rk1" && changed == 1, "saving again changed nothing: " + store.Transcript());
        store.Clear();
        await saved.SetReminderAsync(Scope, chat, message, at);
        Check(store.Transcript() == "Rk1 Wk1" && changed == 2, store.Transcript());
        store.Clear();
        Check(await saved.MarkRemindedAsync(Scope, chat.Id, message.Id, at) && store.Transcript() == "Rk1 Wk1" && changed == 3, store.Transcript());
        store.Clear();
        Check(!await saved.MarkRemindedAsync(Scope, chat.Id, message.Id, at) && store.Transcript() == "Rk1" && changed == 3, store.Transcript());
        store.Clear();
        await saved.SetReminderAsync(Scope, chat, message, null);
        Check(store.Transcript() == "Rk1 Wk1" && changed == 4 && (await saved.GetAsync(Scope, chat.Id, message.Id)) is { RemindAt: null, RemindedAt: { } done } && done == at);
        store.Clear();
        Check((await saved.ListAsync([Scope])).Count == 1 && store.Transcript() == "K Rk1", store.Transcript());
        store.Clear();
        await saved.RemoveAsync(Scope, chat.Id, message.Id);
        Check(store.Transcript() == "Dk1" && changed == 5 && (await saved.ListAsync([Scope])).Count == 0, store.Transcript());

        // The reminder's cycle: the store calls of the alarm's passes and the one notification, once.
        store.Clear();
        var notifications = new Notifications();
        var accounts = new Dictionary<string, string> { [chat.AccountId] = Scope };
        var other = SavedMessage(chat.Id, "m2");
        await saved.SetReminderAsync(Scope, chat, other, Start.AddMinutes(30));
        store.Clear();
        using (var reminders = new MessageReminders(saved, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(accounts), notifications.Observer, clock))
        {
            reminders.Start(TimeSpan.Zero);
            clock.Advance(TimeSpan.FromSeconds(1)); await reminders.Idle;
            clock.Advance(TimeSpan.FromMinutes(31)); await reminders.Idle;
            clock.Advance(TimeSpan.FromMinutes(5)); await reminders.Idle;
        }
        Check(notifications.Presenter.Count == 1 && store.Transcript() == "K Rk2 K Rk2 Rk2 Rk2 Wk2 K Rk2", "reminder cycle: " + store.Transcript());

        // The avatars: the calls LocalAvatarStore made to read, set to the provider's photo and forget, and the ids it
        // announced (the same code, moved into LocalAvatarRows so that it runs here; derived from the store as it was,
        // which holds Windows APIs the harness cannot load).
        var avatarStore = new Recording();
        var avatarState = new PrivateState(avatarStore, new Tokens(LocalKey));
        var avatars = new LocalAvatarRows(avatarState);
        var ids = new List<string>();
        avatars.Changed += (_, id) => ids.Add(id);
        var profile = NotificationIdentity.ProfileOf("google-direct:synthetic-device")!;
        Check(await avatars.ReadAsync("contact:messenger:x", "messenger:x") is null && avatarStore.Transcript() == "Rk1 Rk2", avatarStore.Transcript());
        avatarStore.Clear();
        await avatars.StoreAsync(await avatarState.EpochAsync(), "contact:messenger:x", "messenger:x", null);
        Check(avatarStore.Transcript() == "Wk1 Wk2" && ids.SequenceEqual(["contact:messenger:x", "messenger:x"]), avatarStore.Transcript());
        avatarStore.Clear();
        Check(await avatars.ReadAsync("contact:messenger:x", "messenger:x") is null && avatarStore.Transcript() == "Rk1", avatarStore.Transcript());
        avatarStore.Clear();
        ids.Clear();
        Check(await avatars.ForgetAsync(profile, ["x"]) is (0, 0) && avatarStore.Transcript() == "K K" && ids.Count == 0, avatarStore.Transcript());
        // Nothing here is a replica: a store that shares nothing offers no rows of another device's, and nothing
        // subscribes to them.
        Check(new PrivateState(avatarStore, new Tokens(LocalKey)).Shared is null && saved.IsShared == false);
        Check(!typeof(IConditionalSharedRows).IsAssignableFrom(typeof(SqlitePrivateStateStore)) && typeof(IConditionalSharedRows).IsAssignableFrom(typeof(ReplicatedStateStore)));
        // The app hosts nothing and gives the server's photo keeper nothing to watch: a shared state is the servers'
        // alone.
        var app = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "MessageLink.App"), "App*.cs").Select(path => Regex.Replace(File.ReadAllText(path), "//[^\\r\\n]*", ""));
        Check(!app.Any(text => text.Contains("SavedPhotos:", StringComparison.Ordinal) || text.Contains("SharedState:", StringComparison.Ordinal)), "the app gives a host its saved photos or a shared state");
        // Both servers give their server both: asked of the composed servers (ServerCompositionChecks).
        Console.WriteLine("PASS In process: Saved Messages, the reminders and the avatars make the same store calls and raise the same events as before protocol 8");
    }
}
