using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using MessageLink.Terminal;
using MessageLink.Terminal.Connection;
using MessageLink.Terminal.Session;

// mlink's console session over a server: MlinkSession composed against a host in this process (a real dispatcher over
// loopback pairs, its shared store, its event log and its state) whose one provider is made up and counts what it is
// asked. Nothing touches a real server, account or data folder; the session runs on a TerminalLoop as the program runs
// it.
internal static class MlinkSessionChecks
{
    public static async Task RunAsync()
    {
        var (previous, retry) = (MlinkSession.ResyncDelay, MlinkSession.FeedRetryDelay);
        MlinkSession.ResyncDelay = MlinkSession.FeedRetryDelay = TimeSpan.FromMilliseconds(20);
        try { await Task.Run(() => TerminalLoop.Run(async () => { await SessionAsync(); return 0; })); }
        finally { (MlinkSession.ResyncDelay, MlinkSession.FeedRetryDelay) = (previous, retry); }
    }

    internal const string LocalKey = "google-direct:synthetic-device";
    internal static readonly string Profile = NotificationIdentity.ProfileOf(LocalKey)!;
    internal const string Alex = "messenger:alex", Bea = "messenger:bea";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at MlinkSessionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(5);
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(5);
        }
    }

    private static List<ConsoleLineViewModel> Lines(MlinkSession session)
    {
        while (true)
        {
            try { return [.. session.Console.Lines]; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        }
    }

    private static List<string> Bodies(MlinkSession session) => [.. Lines(session).Select(l => l.Line.Body)];

    private static async Task SessionAsync()
    {
        using var host = new Host();
        var folder = Path.Combine(Path.GetTempPath(), "mlink-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var lines = new LogLines();
        var said = new StringWriter();
        var copied = new List<string>();
        var context = new MlinkContext(folder, new Scrambling(), lines.Add, "0.0.0-test", said, _ => null);
        try
        {
            // A label the person made on another device: a row of the server's shared state before this terminal ever
            // ran.
            var family = new Label("label-1", "Family", LabelColors.Colors[0].Key);
            await host.Store.PutAsync(new StatePutParams(Guid.NewGuid().ToString("N"),
                [new SharedWrite(PrivateState.KeyOf(Profile, LabelStore.Category, "book"), JsonSerializer.SerializeToElement(LabelBook.Of([family], [])))]));

            var link = host.Link();
            var session = await MlinkSession.CreateAsync(link, context, copied.Add, CancellationToken.None);
            try
            {
                await LoadAsync(session, host, lines);
                await IncomingAsync(session, host);
                await ListAsync(session);
                await HistoryAsync(session, host);
                await SendAsync(session, host);
                await SharedRowsAsync(session, host);
                await ChangedElsewhereAsync(session, host);
                await ReadClearsRowsAsync(session, host);
                await ReadHereElsewhereAsync(session, host);
                await MessageActionsAsync(session, host);
                await ArchiveAsync(session, host);
                await ServerAsync(session);
                await ReconnectAsync(host, lines);
            }
            finally { await session.DisposeAsync(); }
            Check(!said.ToString().Contains(MlinkSession.UnknownOutcomeLine, StringComparison.Ordinal), "a session whose sends settled said an outcome was unknown");
            await link.DisposeAsync();
            await QuitAsync(host, context, said);
            Privacy(folder, lines);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        await OfflineStartAsync();
        await QuickOpenAsync();
    }

    // The console opens after the feed's first pass, so that pass must not wait out the resync delay meant for a
    // reconnection or a failure, which would hold every launch for a second. With the delay long, the console still
    // opens at once, its first full read done.
    private static async Task QuickOpenAsync()
    {
        using var host = new Host();
        var folder = Path.Combine(Path.GetTempPath(), "mlink-quick-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var lines = new LogLines();
        var context = new MlinkContext(folder, new Scrambling(), lines.Add, "0.0.0-test", new StringWriter(), _ => null);
        var previous = MlinkSession.ResyncDelay;
        MlinkSession.ResyncDelay = TimeSpan.FromSeconds(3);
        try
        {
            var link = host.Link();
            var clock = Stopwatch.StartNew();
            var session = await MlinkSession.CreateAsync(link, context, _ => { }, CancellationToken.None);
            var opened = clock.Elapsed;
            try
            {
                Check(opened < TimeSpan.FromSeconds(1.5), $"the console took {opened.TotalMilliseconds:0} ms to open with a 3 s resync delay");
                Check(lines.Has("^mlink resync "), "the console opened before the feed's first full read");
            }
            finally { await session.DisposeAsync(); }
            await link.DisposeAsync();
        }
        finally
        {
            MlinkSession.ResyncDelay = previous;
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine("PASS mlink session: the console opens without waiting out the resync delay, after the feed's first full read");
    }

    // Another device mutes Bea, marks her unread and snoozes her: rows of the server's shared state that this terminal
    // did not write. The list follows with no reload, as the window's does (SharedListChanges).
    private static async Task ChangedElsewhereAsync(MlinkSession session, Host host)
    {
        var on = JsonDocument.Parse("""{"Version":1,"Value":true}""").RootElement.Clone();
        var until = DateTimeOffset.UtcNow.AddHours(2);
        await host.Store.PutAsync(new StatePutParams(Guid.NewGuid().ToString("N"),
        [
            new SharedWrite(SharedRows.ChatPreferenceKey(Profile, Bea, nameof(ChatSetting.Muted)), on),
            new SharedWrite(SharedRows.ChatPreferenceKey(Profile, Bea, nameof(ChatSetting.MarkedUnread)), on),
            new SharedWrite(SharedRows.SnoozeKey(Profile, Bea), JsonDocument.Parse(SharedRows.SnoozeValue(new ChatSnooze(Profile, Bea, until))).RootElement.Clone()),
        ]));
        await Until(() => session.Conversations.FirstOrDefault(c => c.Id == Bea) is { IsMuted: true, IsMarkedUnread: true, SnoozedUntil: not null },
            "another device's mute, mark and snooze reaching the list");
        Console.WriteLine("PASS mlink session: another device's mute, Mark unread and snooze reach the console's list with no reload");
    }

    // /read clears Mark unread and the snooze in the list, and the server's rows follow, so neither comes back or stays
    // on other devices.
    private static async Task ReadClearsRowsAsync(MlinkSession session, Host host)
    {
        var marked = SharedRows.ChatPreferenceKey(Profile, Bea, nameof(ChatSetting.MarkedUnread));
        var snooze = SharedRows.SnoozeKey(Profile, Bea);
        await session.Console.SubmitAsync("/read Bea");
        await UntilAsync(async () =>
        {
            var rows = await host.RowsAsync();
            var mark = rows.FirstOrDefault(row => row.Key == marked);
            var reminder = rows.FirstOrDefault(row => row.Key == snooze);
            return (mark is null || mark.Deleted || mark.Value is { } value && !value.GetProperty("Value").GetBoolean()) && (reminder is null || reminder.Deleted);
        }, "/read clearing the server's Mark unread and snooze rows");
        Check(session.Conversations.FirstOrDefault(c => c.Id == Bea) is { IsMarkedUnread: false, SnoozedUntil: null, IsMuted: true }, "the list after /read");
        Console.WriteLine("PASS mlink session: /read clears Mark unread and the snooze in the server's rows too, and leaves the mute");
    }

    // Bea's service says she has a message unread, and another device read her privately through it: its read-here
    // mark, a row of the server's shared state. mlink shows her read, as every other device does; /read still tells the
    // service; and a newer message makes her unread again.
    private static async Task ReadHereElsewhereAsync(MlinkSession session, Host host)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var arrival = Message("bea-3", Bea, "made-up unread line", at);
        ServiceSays(host, arrival, unread: 1);
        await Until(() => Shown(session) is { UnreadCount: 1 } && session.Console.UnreadChats == 1, "Bea unread on the service reaching the list");

        var marks = new Dictionary<string, DateTimeOffset> { [Bea] = at };
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
            [new SharedWrite(SharedCategories.ReadHereKey(Profile), JsonSerializer.SerializeToElement(marks))]));
        await Until(() => Shown(session) is { UnreadCount: 0 } && session.Console.UnreadChats == 0, "another device's read-here mark reaching the list");
        await session.Console.SubmitAsync("/ls unread");
        Check(Bodies(session).Last().Contains("No matching chats", StringComparison.Ordinal), "/ls unread listed a conversation read privately elsewhere");

        var reads = host.Provider.Reads;
        await session.Console.SubmitAsync("/read Bea");
        await Until(() => host.Provider.Reads == reads + 1, "/read telling the service of a conversation shown read here");

        var newer = Message("bea-4", Bea, "made-up newer line", DateTimeOffset.UtcNow);
        ServiceSays(host, newer, unread: 2);
        await Until(() => Shown(session) is { UnreadCount: 2 } && session.Console.UnreadChats == 1, "a message newer than the mark making Bea unread again");
        Console.WriteLine("PASS mlink session: another device's read-here mark shows a conversation read, /read still tells its service, and a newer message is unread");

        static ChatSummary? Shown(MlinkSession session) => session.Conversations.FirstOrDefault(c => c.Id == Bea);
    }

    // A message action asks the server for the message's menu once, and the console's check of what it offers is the
    // only one: the host acts on that same menu rather than reading it again. A /delete reads it for its question and
    // again at its yes, a command each.
    private static async Task MessageActionsAsync(MlinkSession session, Host host)
    {
        await session.Console.SubmitAsync("/msgs Alex");
        await Until(() => Bodies(session).Any(b => b.StartsWith("m1", StringComparison.Ordinal)), "Alex's numbered messages");
        var asks = host.Provider.OptionAsks;
        await session.Console.SubmitAsync("/react m1 👍");
        await Until(() => host.Provider.Reacts.Count == 1, "the reaction reaching the provider");
        Check(host.Provider.OptionAsks == asks + 1, $"/react read the message menu {host.Provider.OptionAsks - asks} times");
        // m1 is the one message of Alex's this terminal has seen (the server keeps none of his history here).
        Check(host.Provider.Reacts.Single() == (Alex, "alex-2", "👍", false), "the reaction asked of the provider");

        asks = host.Provider.OptionAsks;
        await session.Console.SubmitAsync("/delete m1");
        await Until(() => host.Provider.OptionAsks == asks + 1, "the question's menu read");
        await session.Console.SubmitAsync("/delete m1 yes");
        await Until(() => host.Provider.Deletes.Count == 1, "the delete reaching the provider");
        Check(host.Provider.OptionAsks == asks + 2, $"/delete and its yes read the message menu {host.Provider.OptionAsks - asks} times");
        Check(host.Provider.Deletes.Single() == (Alex, "alex-2", false), "the delete asked of the provider");
        Console.WriteLine("PASS mlink session: /react and /delete … yes each read the message menu from the server once per command, and reach the provider once");
    }

    // The service's own row for Bea, with this message newest and this many unread, as its feed announces it.
    private static void ServiceSays(Host host, ChatMessage newest, int unread)
    {
        host.Provider.Put(newest);
        host.Provider.Chats = [.. host.Provider.Chats.Select(chat => chat.Id == Bea ? chat with { Preview = newest, LastActivity = newest.Timestamp, UnreadCount = unread } : chat)];
        host.Log.Append(new RealtimeEvent(RealtimeKind.MessageChanged, Bea, [newest.Id], true, DateTimeOffset.UtcNow, Scope: ProviderScopes.Messenger));
        // The server builds the row again after the event and announces it, which is what the list follows.
        host.Log.AppendRow(new HistoryRowChange(Bea, host.Provider.Chats.Single(chat => chat.Id == Bea)));
    }

    // The connection to the server drops and comes back: each time, what changed meanwhile is read again whole.
    private static async Task ReconnectAsync(Host host, LogLines lines)
    {
        for (var round = 1; round <= 3; round++)
        {
            host.Drop();
            await Until(() => lines.Count("^mlink resync reason=reconnected") >= round, $"the resync after reconnection {round}");
        }
        Console.WriteLine("PASS mlink session: a connection to the server that drops and comes back is followed by a full resync, every time");
    }

    // A server with nothing connected as the console opens: the console opens after the feed's first pass, and the
    // list's first full read is kept until something connects, rather than dropped.
    private static async Task OfflineStartAsync()
    {
        using var host = new Host(Host.State with { Scopes = [.. Host.State.Scopes.Select(scope => scope with { Connected = false })] });
        var folder = Path.Combine(Path.GetTempPath(), "mlink-offline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var lines = new LogLines();
        var context = new MlinkContext(folder, new Scrambling(), lines.Add, "0.0.0-test", new StringWriter(), _ => null);
        try
        {
            var link = host.Link();
            var session = await MlinkSession.CreateAsync(link, context, _ => { }, CancellationToken.None);
            try
            {
                Check(Bodies(session).Contains(ConsoleSessionViewModel.Banner), "the console did not open with nothing connected");
                Check(!lines.Has("^mlink resync "), "a resync ran with nothing connected");
                host.Current = Host.State;
                host.Publisher.Refresh();
                await Until(() => lines.Has("^mlink resync "), "the kept resync once something connected");
            }
            finally { await session.DisposeAsync(); }
            await link.DisposeAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine("PASS mlink session: with nothing connected the console still opens, and its first full read waits for a connection instead of being dropped");
    }

    private static async Task LoadAsync(MlinkSession session, Host host, LogLines lines)
    {
        await Until(() => session.Conversations.Select(c => c.Id).Order().SequenceEqual([Alex, Bea]), "the conversations loading");
        // The feed's first pass read the list whole, which is where the stream's since begins.
        await Until(() => lines.Has("^mlink resync reason="), "the first resync");
        Check(session.Typing is { CanSend: false }, "mlink could tell someone it is typing");
        Check(Bodies(session).Contains(ConsoleSessionViewModel.Banner), "the console did not open");
        Console.WriteLine("PASS mlink session: the server's conversations load into the console's list, the feed's first pass reads them whole, and typing is watched only");
    }

    private static async Task IncomingAsync(MlinkSession session, Host host)
    {
        var message = Message("alex-2", Alex, "made-up arrival", DateTimeOffset.UtcNow);
        host.Provider.Put(message);
        host.Log.Append(new RealtimeEvent(RealtimeKind.MessageChanged, Alex, [message.Id], true, DateTimeOffset.UtcNow, Scope: ProviderScopes.Messenger));
        await Until(() => Lines(session).Any(l => l.Line.MessageId == message.Id && l.Line.Kind == ConsoleLineKind.Incoming), "the arrival's line");
        // Seeing it marks nothing read.
        Check(host.Provider.Reads == 0, "a line seen in the console was marked read");
        Console.WriteLine("PASS mlink session: a message arriving on the server's feed becomes a console line, and nothing is marked read");
    }

    private static async Task ListAsync(MlinkSession session)
    {
        await session.Console.SubmitAsync("/ls");
        var bodies = Bodies(session);
        Check(bodies.Any(b => b.Contains("Alex", StringComparison.Ordinal)) && bodies.Any(b => b.Contains("Bea", StringComparison.Ordinal)), "/ls did not list both");
        Console.WriteLine("PASS mlink session: /ls lists the server's conversations");
    }

    private static async Task HistoryAsync(MlinkSession session, Host host)
    {
        // The list asked for Bea's newest messages (it has no preview), which made this terminal's copy of the server's
        // whole history of it.
        await UntilAsync(async () => await session.Host.SavedHistoryAsync(Bea) is { Messages.Count: 2 }, "the copy of Bea's history");
        var syncs = host.Provider.Syncs;
        var pages = host.Provider.Pages;
        var peeks = host.Provider.Peeks;
        await session.Console.SubmitAsync("/history");
        var shown = Lines(session).Select(l => l.Line.MessageId).ToHashSet();
        Check(shown.Contains("bea-1") && shown.Contains("bea-2"), "/history did not show the server's copy");
        // Read from what this terminal holds: nothing was asked of the server, so nothing could be asked of a service.
        Check(host.Provider.Syncs == syncs && host.Provider.Pages == pages && host.Provider.Peeks == peeks, "/history made a read");
        Console.WriteLine("PASS mlink session: /history shows the server's whole history as this terminal holds it, and asks the server for nothing");
    }

    private static async Task SendAsync(MlinkSession session, Host host)
    {
        await session.Console.SubmitAsync("/w Alex hello from a terminal");
        await Until(() => Lines(session).Any(l => l.Line.Kind == ConsoleLineKind.Outgoing && l.SendState == ConsoleSendState.Sent), "the sent line");
        await Task.Delay(150);
        Check(host.Provider.Sent.SequenceEqual([Alex]), "the send did not reach the provider exactly once");
        Console.WriteLine("PASS mlink session: a console send reaches the provider through the server exactly once, and its line becomes Sent");
    }

    private static async Task SharedRowsAsync(MlinkSession session, Host host)
    {
        await session.Console.SubmitAsync("/mute Alex");
        var muted = SharedRows.ChatPreferenceKey(Profile, Alex, ChatSetting.Muted.ToString());
        await UntilAsync(async () => (await host.RowsAsync()).Any(row => row.Key == muted && !row.Deleted), "the mute row on the server");

        await Until(() => session.Host.LabelNames.Contains("Family"), "the server's label reaching the terminal");
        await session.Console.SubmitAsync("/label Alex Family");
        var book = PrivateState.KeyOf(Profile, LabelStore.Category, "book");
        await UntilAsync(async () => (await host.RowsAsync()).FirstOrDefault(row => row.Key == book) is { Value: { } value }
            && value.Deserialize<LabelBook>() is { } labels && labels.Has(Alex, "label-1"), "the label on the server");
        Console.WriteLine("PASS mlink session: /mute and /label write the server's shared rows through the replica");
    }

    private static async Task ArchiveAsync(MlinkSession session, Host host)
    {
        await session.Console.SubmitAsync("/archive Alex");
        await Until(() => host.Provider.Settings.Contains((Alex, ChatSetting.Archived, true)), "the archive reaching the provider");
        Check(host.Provider.Settings.Count == 1, "the archive was asked more than once");
        Check(Bodies(session).Any(b => b.StartsWith("Archived Alex on Messenger", StringComparison.Ordinal)), "the archive's line");
        Console.WriteLine("PASS mlink session: /archive goes to the service through the server's protocol, once");
    }

    private static async Task ServerAsync(MlinkSession session)
    {
        Check(session.Host.LogSources.FirstOrDefault() == "Server" && session.Host.LogSources.Contains("Messenger helper"), "the server's logs are not listed");
        await session.Console.SubmitAsync("/logs");
        await Until(() => session.Console.ActiveApp is PagerApp { Source: "Server", LineCount: 2 }, "the server's log in the pager");
        session.Console.CloseApp();
        var read = await session.Host.ReadLogAsync("Messenger helper", 0);
        Check(read is { Reset: true, Lines: ["10:00:00.000 helper started name=messenger-helper", "10:00:01.000 helper connected"] }, "the helper's log");
        Console.WriteLine("PASS mlink session: /logs lists the server's logs and reads them over host.logs");

        await Until(() => session.Host.SystemStatus.Processes.Any(p => p is { Name: "Messenger", State: ConsoleServiceState.Connected, Running: true, ProcessId: 4242 }), "the server's helper in /top");
        var status = session.Host.SystemStatus;
        Check(status.Processes.Select(p => p.Name).SequenceEqual(["Google Messages", "Messenger", "Google Voice", "Instagram"]), "the services' order");
        Check(status.Processes.Single(p => p.Name == "Instagram").State == ConsoleServiceState.Offline && status.Processes.Single(p => p.Name == "Google Messages").State == ConsoleServiceState.Unconfigured);
        await session.Console.SubmitAsync("/top | grep Messenger");
        Check(Bodies(session).Any(b => b.Contains("Messenger", StringComparison.Ordinal) && b.Contains("4242", StringComparison.Ordinal)), "/top did not name the server's helper");
        await session.Console.SubmitAsync("/neofetch");
        var bodies = Bodies(session);
        Check(bodies.Any(b => b.Contains("UI: Terminal", StringComparison.Ordinal)) && !bodies.Any(b => b.Contains("WinUI", StringComparison.Ordinal) || b.Contains("Font:", StringComparison.Ordinal)),
            "/neofetch named the window's interface");
        session.Console.OpenGuide("console");
        Check(session.Console.ActiveApp is PagerApp { Source: null, LineCount: > 3 }, "the guide was not shown in the pager");
        session.Console.CloseApp();
        Console.WriteLine("PASS mlink session: /top's status names the server's helpers in the house order, /neofetch says Terminal, and the guide opens in the pager");
    }

    // A send whose answer never comes: the session waits its bound, says the outcome is unknown once, and never sends
    // it again.
    private static async Task QuitAsync(Host host, MlinkContext context, StringWriter said)
    {
        host.Provider.HoldSends = true;
        var link = host.Link();
        var session = await MlinkSession.CreateAsync(link, context, _ => { }, CancellationToken.None);
        try
        {
            // The input history of the first session, sealed in this terminal's folder, came back.
            Check(session.Console.HistoryUp("") is { Length: > 0 } last && last.StartsWith('/'), "the input history did not come back");
            await Until(() => session.Conversations.Count == 2, "the second session's list");
            await session.Console.SubmitAsync("/w Bea are you there");
            await Until(() => host.Provider.Sent.Count == 2, "the held send reaching the provider");
            session.SettleBound = TimeSpan.FromMilliseconds(300);
            var clock = Stopwatch.StartNew();
            await session.DisposeAsync();
            Check(clock.Elapsed >= TimeSpan.FromMilliseconds(250) && clock.Elapsed < TimeSpan.FromSeconds(4), "the quit did not wait its bound, or waited past it");
            Check(Regex.Matches(said.ToString(), Regex.Escape(MlinkSession.UnknownOutcomeLine)).Count == 1, "the unknown outcome was not said once");
        }
        finally { await session.DisposeAsync(); }
        await link.DisposeAsync();
        await Task.Delay(150);
        Check(host.Provider.Sent.SequenceEqual([Alex, Bea]), "a send of unknown outcome was sent again");
        Console.WriteLine("PASS mlink session: quitting with a send that never answers waits its bound, says the outcome is unknown once, and never sends it again");
    }

    // What this terminal keeps is sealed, and its log says nothing of anyone.
    private static void Privacy(string folder, LogLines lines)
    {
        var inputs = File.ReadAllBytes(Path.Combine(folder, "console-inputs.sealed"));
        Check(!Encoding.UTF8.GetString(inputs).Contains("hello from a terminal", StringComparison.Ordinal), "the input history was kept in the clear");
        foreach (var word in new[] { "Alex", "Bea", "hello from a terminal", "made-up arrival", "are you there", LocalKey })
            Check(!lines.All.Any(line => line.Contains(word, StringComparison.Ordinal)), "the log named something: " + word);
        Console.WriteLine("PASS mlink session: the input history is sealed in mlink's folder, and mlink.log names no one and no message");
    }

    // ---- The server, and its made-up provider ----

    private static ChatMessage Message(string id, string chatId, string text, DateTimeOffset at, bool outgoing = false) =>
        new(id, chatId, outgoing ? "me" : "them", null, at, id, text, "text", outgoing, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()));

    private static ChatSummary Chat(string id, string title, ChatMessage? preview, DateTimeOffset activity) =>
        new(id, "messenger:me", title, "Messenger", "single", activity, 0, false, false, false, false, null, preview, [], null, null, ChatCapabilities.Unknown,
            [new("me", "Me", IsSelf: true), new("them", title)], 2);

    internal sealed class Host : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "mlink-host-" + Guid.NewGuid().ToString("N"));
        private readonly ProtocolServices services;
        private readonly List<IFrameChannel> open = [];

        /// <param name="initial">The state the server publishes first; <see cref="State"/> when none is given.</param>
        /// <param name="serve">What serves state.* in place of the store itself, given the store (MlinkFixtureChecks
        /// counts what the terminal writes).</param>
        public Host(ServerState? initial = null, Func<SharedStateStore, ISharedState>? serve = null)
        {
            Current = initial ?? State;
            Directory.CreateDirectory(folder);
            Log = new EventLog(new Idle());
            Store = new SharedStateStore(Path.Combine(folder, SharedStateStore.FileName), new Scrambling(), _ => { });
            Store.Attach(change => Log.AppendShared(change), _ => Task.FromResult<string?>(Profile));
            Publisher = new StatePublisher(Log, () => Current, TimeSpan.FromHours(1));
            Publisher.Start();
            services = new ProtocolServices(Chats: Provider, Sender: Provider, Peek: Provider, ReadState: Provider, Settings: Provider, Deletion: Provider, Events: Log,
                State: Publisher, SharedState: serve?.Invoke(Store) ?? Store, Snoozes: SharedChatSnoozes.Over(Store, new NoSnoozes()), Diagnostics: Provider, Logs: Provider, WholeHistory: Provider, Actions: Provider, Mutations: Provider);
        }

        public Provider Provider { get; } = new();
        public EventLog Log { get; }
        public SharedStateStore Store { get; }
        public StatePublisher Publisher { get; }

        // Messenger connected with its helper running; Instagram set up and offline; Google not set up.
        public static ServerState State { get; } = new(
            [new ScopeState(ProviderScopes.Messenger, true, true, WindowReads: WindowReads.Always), new ScopeState(ProviderScopes.Instagram, false, true)],
            new MessengerAccountState(true, true, false, MessengerEncryption.Unknown), new InstagramAccountState(false, true, null, null),
            new GoogleMessagesAccountState(false, false, false, false, null, null, false), [], [], new ServerLimits(true, 321, 77, 9, 10), new TypingState(true, true),
            new AccountRevisions(), new ServerIdentity(false, LocalKey, []));

        /// <summary>The state the server publishes now (<see cref="StatePublisher.Refresh"/> pushes a change); <see
        /// cref="State"/> unless a check says otherwise.</summary>
        public volatile ServerState Current;

        /// <summary>Every connection to this server ends at once, as a network that drops does; the clients connect
        /// again by themselves.</summary>
        public void Drop()
        {
            IFrameChannel[] all;
            lock (open) { all = [.. open]; open.Clear(); }
            foreach (var channel in all) channel.Close();
        }

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            var (client, server) = LoopbackChannel.CreateInProcessPair();
            _ = new ProtocolDispatcher(server, services, "0.0.0-test", null, _ => { }).Start();
            lock (open) open.Add(client);
            return Task.FromResult(client);
        }

        /// <summary>A connection as mlink's connector hands one over: a client of its own, and the server's state
        /// already in hand.</summary>
        public ServerLink Link()
        {
            var cache = new ServerStateCache();
            cache.Apply(Current);
            var client = new ProtocolClient(Connect, "0.0.0-test", MlinkContext.ClientWord, cache: cache)
            {
                ReconnectDelay = TimeSpan.FromMilliseconds(5), MaxReconnectDelay = TimeSpan.FromMilliseconds(40), CallRetryInterval = TimeSpan.FromMilliseconds(5),
            };
            return new ServerLink(client, cache, "test-" + Guid.NewGuid().ToString("N")[..8], "the test server", false);
        }

        public async Task<IReadOnlyList<SharedRow>> RowsAsync() => (await Store.SyncAsync(new StateSyncParams())).Rows;

        public void Dispose()
        {
            lock (open) foreach (var channel in open) channel.Close();
            Publisher.Dispose();
            Log.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // The provider behind the server, made up: two conversations, and a count of everything asked of it.
    internal sealed class Provider : IChatReader, IMessageSender, IMessagePeek, IReadStateWriter, IChatSettingsBackend, IChatDeletion, IServerDiagnostics, IServerLogs, IWholeHistory,
        IMessageActions, IMessageMutations
    {
        private readonly Dictionary<string, ChatMessage> messages = new(StringComparer.Ordinal);
        private readonly List<string> sent = [];
        private readonly List<(string, ChatSetting, bool)> settings = [];
        private readonly ChatMessage[] beaHistory;
        private int syncs, pages, peeks, reads;

        public Provider()
        {
            var now = DateTimeOffset.UtcNow;
            Put(Message("alex-1", Alex, "an older line", now.AddHours(-3)));
            beaHistory = [Message("bea-1", Bea, "first of two", now.AddHours(-2)), Message("bea-2", Bea, "second of two", now.AddHours(-1))];
            Chats = [Chat(Alex, "Alex", messages["alex-1"], now.AddHours(-3)), Chat(Bea, "Bea", null, now.AddHours(-1))];
        }

        /// <summary>The conversations as the service reports them; a check replaces one to change what the service
        /// says.</summary>
        public IReadOnlyList<ChatSummary> Chats
        {
            get => chats;
            set
            {
                lock (feedGate)
                {
                    foreach (var chat in chats) if (!value.Any(kept => kept.Id == chat.Id)) gone.Add(chat.Id);
                    foreach (var chat in value) gone.Remove(chat.Id);
                    chats = value;
                    version++;
                }
            }
        }
        private readonly object feedGate = new();
        private readonly HashSet<string> gone = new(StringComparer.Ordinal);
        /// <summary>When set, the list's first page (chats.list) holds only this many of the newest rows, as a service's does.</summary>
        public int? FirstPage;
        /// <summary>While set, the list's pages cannot be read, as a service that is down for a moment.</summary>
        public volatile bool FailLists;
        /// <summary>The position the last feed read asked from.</summary>
        public volatile string? LastSince;
        public int ChatReads => Volatile.Read(ref chatReads);
        private int chatReads;
        private volatile IReadOnlyList<ChatSummary> chats = [];
        private int version;
        public volatile bool HoldSends;
        public int Syncs => Volatile.Read(ref syncs);
        public int Pages => Volatile.Read(ref pages);
        public int Peeks => Volatile.Read(ref peeks);
        public int Reads => Volatile.Read(ref reads);
        public IReadOnlyList<string> Sent { get { lock (sent) return [.. sent]; } }
        public IReadOnlyList<(string, ChatSetting, bool)> Settings { get { lock (settings) return [.. settings]; } }

        public void Put(ChatMessage message) { lock (messages) messages[message.Id] = message; }

        private ChatSummary Row(string chatId) => Chats.Single(chat => chat.Id == chatId);

        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            FailLists ? Task.FromException<Page<ChatSummary>>(new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unavailable, "Down for a moment.")) :
            Task.FromResult(FirstPage is { } most && olderThan is null && Chats.Count > most
                ? new Page<ChatSummary>([.. Chats.OrderByDescending(chat => chat.LastActivity).Take(most)], true, "older", null)
                : new Page<ChatSummary>(olderThan is null ? Chats : [], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref chatReads);
            return Task.FromResult(Row(chatId));
        }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref pages);
            lock (messages) return Task.FromResult(new Page<ChatMessage>([.. messages.Values.Where(m => m.ChatId == chatId)], false, null, null));
        }

        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public async Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            lock (sent) sent.Add(chatId);
            if (HoldSends) await Task.Delay(Timeout.Infinite, cancellationToken);
            return new SendReceipt(chatId, "pending-" + Guid.NewGuid().ToString("N")[..6]);
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromException<ChatMessage>(new BackendException(BackendFailure.Unavailable, "Not here."));

        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref peeks);
            lock (messages) return ValueTask.FromResult(messages.TryGetValue(messageId, out var found) && found.ChatId == chatId ? found : null);
        }

        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Interlocked.Increment(ref reads); return Task.CompletedTask; }

        public Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new ChatSettings(Row(chatId), true));
        public Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        {
            lock (settings) settings.Add((chatId, setting, value));
            return Task.FromResult(setting == ChatSetting.Archived ? Row(chatId) with { IsArchived = value } : Row(chatId));
        }
        public Task DeleteChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Nothing is deleted in these checks.");

        // The message menu: a short row of reactions and Delete for me, with a count of each read.
        private int optionAsks;
        private readonly List<(string, string, string, bool)> reacts = [];
        private readonly List<(string, string, bool)> deletes = [];
        public int OptionAsks => Volatile.Read(ref optionAsks);
        public IReadOnlyList<(string Chat, string Message, string Reaction, bool Remove)> Reacts { get { lock (reacts) return [.. reacts]; } }
        public IReadOnlyList<(string Chat, string Message, bool Everyone)> Deletes { get { lock (deletes) return [.. deletes]; } }
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref optionAsks);
            return Task.FromResult(new MessageActionOptions(true, ["👍", "❤️"], [], CanDeleteForMe: true));
        }
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Nothing is replied to in these checks.");
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default)
        {
            lock (reacts) reacts.Add((chatId, messageId, reaction, remove));
            return Task.CompletedTask;
        }
        public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Nothing is edited in these checks.");
        public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default)
        {
            lock (deletes) deletes.Add((chatId, messageId, forEveryone));
            return Task.CompletedTask;
        }

        // The server's helpers: Messenger's running.
        public Task<ServerDiagnostics> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ServerDiagnostics(
            [new ServerHelper(ProviderScopes.Messenger, DateTimeOffset.UtcNow.AddMinutes(-5), 1, null, true, 4242, 64 << 20, 1200)], []));

        public Task<ServerLogChunk> ReadAsync(string name, long offset, CancellationToken cancellationToken = default)
        {
            var text = name switch
            {
                ServerLogNames.Server => "10:00:00.000 server started\n10:00:01.000 server connections=1\n",
                ServerLogNames.MessengerHelper => "10:00:00.000 helper started name=messenger-helper\n10:00:01.000 helper connected\n",
                _ => null,
            };
            if (text is null) return Task.FromResult(ServerLogChunk.Missing);
            var bytes = Encoding.UTF8.GetBytes(text);
            var from = (int)Math.Min(offset, bytes.Length);
            return Task.FromResult(new ServerLogChunk(true, bytes.Length, bytes.Length, Encoding.UTF8.GetString(bytes, from, bytes.Length - from)));
        }

        // The server's whole history, held: Bea's two messages, answered from the store with no service read.
        public Task<HistorySyncResult> SyncAsync(HistorySyncParams request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref syncs);
            return Task.FromResult(new HistorySyncResult("e1.5", true, request.ChatId == Bea ? beaHistory : [], [], false, true));
        }
        public Task<HistoryOlderResult> OlderAsync(HistoryOlderParams request, CancellationToken cancellationToken = default) => Task.FromResult(new HistoryOlderResult([], false, true));
        public Task<HistoryChangesResult> ChangesAsync(HistoryChangesParams request, CancellationToken cancellationToken = default) => Task.FromResult(new HistoryChangesResult("e1.5", true, []));
        // The server's list as its feed hands it out: every row again whenever the rows moved since the revision asked from, with the rows that left,
        // and all of them on a start-over.
        public Task<HistoryFeedResult> FeedAsync(HistoryFeedParams request, CancellationToken cancellationToken = default)
        {
            LastSince = request.Since;
            lock (feedGate)
            {
                var revision = "e1." + version.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (request.Since == revision) return Task.FromResult(new HistoryFeedResult(revision, false, [], [], []));
                var reset = request.Since?.StartsWith("e1.", StringComparison.Ordinal) != true;
                return Task.FromResult(new HistoryFeedResult(revision, reset, chats, reset ? [] : [.. gone], []));
            }
        }
        public Task<HistoryVerifyResult> VerifyAsync(HistoryVerifyParams request, CancellationToken cancellationToken = default) => Task.FromResult(new HistoryVerifyResult([]));
        public Task<HistoryMirrorResult> MirrorAsync(HistoryMirrorParams request, CancellationToken cancellationToken = default) => Task.FromResult(new HistoryMirrorResult(false, []));
    }

    private sealed class Idle : IRealtimeFeed
    {
        public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private sealed class NoSnoozes : IChatSnoozes, IChatSnoozeFiles
    {
        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatSnooze>>([]);
        public Task<ChatSnoozeFiles> ReadAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ChatSnoozeFiles([], 0));
    }

    // Sealing that can be seen: every byte turned, so nothing sealed reads in the clear. A copy each way, as a real
    // protector hands back.
    internal sealed class Scrambling : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    internal sealed class LogLines
    {
        private readonly List<string> lines = [];
        public void Add(string line) { lock (lines) lines.Add(line); }
        public bool Has(string pattern) { lock (lines) return lines.Any(line => Regex.IsMatch(line, pattern)); }
        public int Count(string pattern) { lock (lines) return lines.Count(line => Regex.IsMatch(line, pattern)); }
        public IReadOnlyList<string> All { get { lock (lines) return [.. lines]; } }
    }
}
