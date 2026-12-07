using System.Collections.Specialized;
using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The chat console's logic: the parser, the line formatter, the session (feed, filter, targets, commands) and the
// sender. Every provider reach is a fake that counts: a sender whose ResolveMessageAsync throws, a chat reader whose
// every read throws, a read writer that counts. The stream is the real ActivityStream over a fake peek, and the outbox
// the real Outbox over the fake sender.
internal static partial class ChatConsoleChecks
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly List<string> Logs = [];
    // The console's log rule; "console target locked" is its one two-word event name, read as one word here.
    private static readonly Regex LogShape = new(@"^console [a-z_]+( [a-z_]+=[A-Za-z0-9_|.:-]+)*$");

    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(RunOnUiAsync);
    }

    /// <summary>What a fresh, headless session prints for each line, run one after another: the guide's checks read
    /// /help through it.</summary>
    internal static async Task<IReadOnlyList<IReadOnlyList<string>>> OutputAsync(params string[] lines)
    {
        using var ui = new UiThread();
        return await ui.Run<IReadOnlyList<IReadOnlyList<string>>>(async () =>
        {
            await using var env = await Env.CreateAsync();
            var session = env.Start();
            var outputs = new List<IReadOnlyList<string>>();
            foreach (var line in lines)
            {
                var before = Lines(session).Count;
                await session.SubmitAsync(line);
                outputs.Add([.. Bodies(session).Skip(before)]);
            }
            return outputs;
        });
    }

    // The console and Outbox belong to the interface thread. Two permission awaits released on a pool thread with no
    // context both resume into Outbox.Submit concurrently, and a dictionary write can throw before the plain text ever
    // reaches the fake sender. Keep the real interleaving at awaits, on one interface thread as in the app.
    private static async Task RunOnUiAsync()
    {
        lock (Logs) Logs.Clear();
        Parser();
        Formatter();
        await TerminalCommandsAsync();
        await TargetLockAsync();
        await HeldReplyAsync();
        await WeakNamesAsync();
        await LinesAsync();
        await BackfillAndDaysAsync();
        await BufferAsync();
        await SendingAsync();
        await EchoAsync();
        await ReadMuteSearchAsync();
        await ReadAllAsync();
        await MergedTimedMuteAsync();
        await VerbosityAndFilterAsync();
        await KeysAsync();
        Typing();
        await LogsAsync();
        await HistoryAsync();
        Catalog();
        await ShellAsync();
        await AppsAsync();
        await ToolsAsync();
        ActParser();
        await MessageRefsAsync();
        await MessageActionsAsync();
        await ConversationActionsAsync();
        await ConfirmationsAsync();
        await BlockAndNotSpamAsync();
        await ActsAloneAsync();
        await CommandModeAsync();
        await LookalikeAsync();
        await GrepAndHelpAsync();
        HermesParsing();
        HermesLines();
        await HermesSessionAsync();
        await HermesApprovalsAsync();
        await HermesStreamAsync();
    }

    // ---- Parser ----

    private static void Parser()
    {
        static ConsoleCommand P(string s) => ConsoleCommandParser.Parse(s);
        Check(P("/r hi") is ConsoleCommand.Reply { Text: "hi" } && P("/REPLY  hi there ") is ConsoleCommand.Reply { Text: "hi there" } &&
            P("/r") is ConsoleCommand.Reply { Text: "" });
        Check(P("/w \"Alex Smith\"@fb hello there") is ConsoleCommand.Whisper { Name: "Alex Smith", Service: "fb", Text: "hello there", Exact: true });
        Check(P("/w \"Alex Smith\" hello") is ConsoleCommand.Whisper { Name: "Alex Smith", Service: null, Text: "hello", Exact: true });
        Check(P("/W Alex@ig hey") is ConsoleCommand.Whisper { Name: "Alex", Service: "ig", Text: "hey", Exact: true });
        // Only a first word carries an attached service; anything later, a spaced service included, is Lead's to read,
        // because an @ig further on may be the message.
        Check(P("/w Alex Smith @messenger") is ConsoleCommand.Whisper { Name: "Alex Smith @messenger", Service: null, Text: null, Exact: false });
        Check(P("/w Alex follow me @ig") is ConsoleCommand.Whisper { Name: "Alex follow me @ig", Service: null, Text: null, Exact: false });
        Check(P("/w Alex ping bob@fb later") is ConsoleCommand.Whisper { Name: "Alex ping bob@fb later", Exact: false });
        Check(P("/w \"Alex\" @ig hi") is ConsoleCommand.Whisper { Name: "Alex", Service: "ig", Text: "hi", Exact: true });
        Check(P("/w \"Alex\" @home soon") is ConsoleCommand.Whisper { Name: "Alex", Service: null, Text: "@home soon", Exact: true });
        Check(P("/w Alex Smith hey") is ConsoleCommand.Whisper { Name: "Alex Smith hey", Service: null, Text: null, Exact: false });
        Check(P("/msg Bob yo") is ConsoleCommand.Whisper { Name: "Bob yo", Exact: false } && P("/QUERY \"Bob\"") is ConsoleCommand.Whisper { Name: "Bob", Text: null, Exact: true });
        Check(P("/w") is ConsoleCommand.Invalid { Command: "w" } && P("/w \"Alex") is ConsoleCommand.Invalid && P("/w \"Alex\"@carrierpigeon hi") is ConsoleCommand.Invalid);
        Check(P("//shrug") is ConsoleCommand.Say { Text: "/shrug" } && P("// ") is ConsoleCommand.Say { Text: "/" });
        Check(P("") is ConsoleCommand.Say { Text: "" } && P("   ") is ConsoleCommand.Say { Text: "" } && P("  hello  ") is ConsoleCommand.Say { Text: "hello" });
        Check(P("/xyz") is ConsoleCommand.Unknown { Word: "xyz" } && P("/react ❤") is ConsoleCommand.Invalid { Command: "react" } && P("/") is ConsoleCommand.Unknown { Word: "" });
        // Opening, the tour and pausing notifications are the app's: the console has no such words.
        Check(P("/pause") is ConsoleCommand.Unknown { Word: "pause" } && P("/resume") is ConsoleCommand.Unknown && P("/open Alex Smith") is ConsoleCommand.Unknown &&
            P("/next") is ConsoleCommand.Unknown && P("/tour") is ConsoleCommand.Unknown && P("/latest") is ConsoleCommand.Unknown);
        Check(P("/exit") is ConsoleCommand.Exit && P("/QUIT") is ConsoleCommand.Exit && P("/clear") is ConsoleCommand.Clear && P("/HELP") is ConsoleCommand.Help { Topic: null } &&
            P("/help w") is ConsoleCommand.Help { Topic: "w" });
        Check(P("/read") is ConsoleCommand.Read { Name: null } && P("/read Alex") is ConsoleCommand.Read { Name: "Alex" });
        Check(P("/read all") is ConsoleCommand.ReadAll { Service: null, Confirmed: false } && P("/read *") is ConsoleCommand.ReadAll { Service: null, Confirmed: false } &&
            P("/READ ALL YES") is ConsoleCommand.ReadAll { Service: null, Confirmed: true } && P("/read all @FB yes") is ConsoleCommand.ReadAll { Service: "fb", Confirmed: true } && P("/read all @ig") is ConsoleCommand.Invalid { Command: "read" } &&
            P("/read * @messenger") is ConsoleCommand.ReadAll { Service: "messenger", Confirmed: false });
        // A name that starts with All is still a name; one Voice number isn't a scope /read all takes.
        Check(P("/read All Hands") is ConsoleCommand.Read { Name: "All Hands" } && P("/read all @pigeon") is ConsoleCommand.Read { Name: "all @pigeon" } &&
            P("/read Allison") is ConsoleCommand.Read { Name: "Allison" } && P("/read yes") is ConsoleCommand.Read { Name: "yes" } &&
            P("/read all @voice:work") is ConsoleCommand.Invalid { Command: "read" } && !ConsoleCatalog.StartsWithAct("/read All Hands"));
        Check(ConsoleCatalog.StartsWithAct("/read all") && ConsoleCatalog.StartsWithAct("/read * yes") && !ConsoleCatalog.StartsWithAct("/read Alex") && !ConsoleCatalog.StartsWithAct("/read"));
        Check(P("/mute Alex") is ConsoleCommand.Mute { Name: "Alex" } && P("/unmute Alex") is ConsoleCommand.Unmute { Name: "Alex" } && P("/mute") is ConsoleCommand.Invalid);
        Check(P("/events quiet") is ConsoleCommand.Events { Level: ConsoleVerbosity.Quiet } && P("/events ALL") is ConsoleCommand.Events { Level: ConsoleVerbosity.All } &&
            P("/events loud") is ConsoleCommand.Invalid { Message: "Use /events quiet, normal or all." });
        Check(P("/search dinner plans") is ConsoleCommand.Search { Words: "dinner plans" } && P("/search") is ConsoleCommand.Invalid);
        Check(P("/filter person \"Alex Smith\"") is ConsoleCommand.Filter { Args: ["person", "Alex Smith"] } &&
            P("/filter messenger instagram") is ConsoleCommand.Filter { Args: ["messenger", "instagram"] } && P("/filter") is ConsoleCommand.Invalid);
        Check(ConsoleCommandParser.SplitName("\"Alex Smith\"@fb") == ("Alex Smith", "fb") && ConsoleCommandParser.SplitName("Alex@ig") == ("Alex", "ig") &&
            ConsoleCommandParser.SplitName("Alex") == ("Alex", null) && ConsoleCommandParser.SplitName("bob@example") == ("bob@example", null));
        Console.WriteLine("PASS Console parser: /r, /reply, /w with quotes and @service, /msg, /query, //literal, empty, unknown, /exit, no /open or /pause, /react without a message");
    }

    private static async Task TerminalCommandsAsync()
    {
        await using var env = await Env.CreateAsync();
        env.Add(Chat("messenger:terminal", "Messenger", "Terminal Friend") with { IsMarkedUnread = true, IsPinned = true });
        env.Add(Chat("instagram:quiet-terminal", "Instagram", "Quiet Friend") with { IsMuted = true, IsArchived = true });
        env.Host.SystemStatus = new("test", [new("Messenger", ConsoleServiceState.Connected, true, TimeSpan.FromMinutes(5), 2)], 2);
        var session = env.Start();
        await session.SubmitAsync("/ls chats unread");
        Check(Bodies(session).Any(b => b.Contains("Terminal Friend")) && !Bodies(session).Any(b => b.Contains("Quiet Friend")));
        await session.SubmitAsync("/to \"Terminal Friend\"");
        var recipient = session.Target;
        Check(recipient?.SourceChatId == "messenger:terminal" && session.PromptName == "Sending to Terminal Friend on Messenger");
        await session.SubmitAsync("/route \"Quiet Friend\"");
        Check(ReferenceEquals(session.Target, recipient));
        foreach (var command in new[] { "/status", "/whoami", "/fortune", "/apps", "/top", "/banner", "/commands" })
            await session.SubmitAsync(command);
        Check(session.ActiveApp is TopApp);
        session.CloseApp();
        Check(session.ActiveApp is null);
        Check(Bodies(session).Any(b => b.Contains("2 pending sends")) && Bodies(session).Any(b => b.StartsWith("Messenger", StringComparison.Ordinal) && b.Contains("● connected")));
        Check(env.Sender.Permissions == 0 && env.Sender.Sends == 0 && env.Sender.Resolves == 0 && env.Reader.Reads == 0 &&
            env.Reads.Asks == 0 && env.Reads.Marks.Count == 0 && env.Search.Calls == 0);

        // Completion never executes or changes a recipient, and replacing the found input does not submit it.
        Check(session.Complete("/st", 3, false) == ("/status ", 8));
        Check(session.Complete("/events n", 9, false) == ("/events normal ", 15));
        Check(session.Complete("/chats u", 8, false) == ("/chats unread ", 14));
        Check(session.Complete("/to Term", 8, false).Input.Contains("Terminal Friend"));
        Check(session.FindInputHistory("/TO ") == "/to \"Terminal Friend\"" && session.FindInputHistory("missing") is null);
        Check(session.FindInputHistory("/status") == "/status" && ReferenceEquals(session.Target, recipient));
        await session.SubmitAsync("/to off"); Check(session.Target is null);
        Check(ConsoleCommandParser.Parse("/to Terminal Friend extra words") is ConsoleCommand.To { Name: "Terminal Friend extra words" });
        Check(ConsoleCommandParser.Parse("/history inputs") is ConsoleCommand.Commands && ConsoleCommandParser.Parse("/ls chats pinned") is ConsoleCommand.Chats { Selector: "pinned" });
        Check(ConsoleCommandParser.Parse("/top extra") is ConsoleCommand.Invalid && ConsoleCommandParser.Parse("/banner nope") is ConsoleCommand.Invalid);
        Console.WriteLine("PASS Console terminal: local apps, status, chat filters, recipient/route commands and command/option completion make no provider calls; history lookup never submits");
    }

    // ---- Formatter ----

    private static void Formatter()
    {
        var f = new ConsoleLineFormatter(null, TimeZoneInfo.Utc);
        ConsoleLine L(ActivityEntry entry) => f.Line(entry, 1, false)!;
        var hey = Msg("m1", "messenger:alex", "hey");
        Check(L(E(ActivityKind.Message, "messenger:alex", "Alex", message: hey)) is { Kind: ConsoleLineKind.Incoming, ServiceTag: "Messenger", Body: "Alex: hey", Family: BubbleFamily.Messenger } one &&
            one.Spoken == one.Time + ", Messenger, Alex: hey" && one.Time == f.Time(hey.Timestamp, false));
        Check(L(E(ActivityKind.Message, "instagram:fam", "Family", group: true, sender: "Sam", message: Msg("m2", "instagram:fam", "see you at 5"))).Body == "Family › Sam: see you at 5");
        Check(L(E(ActivityKind.Message, "google-direct:mom", "Mom", outgoing: true, network: "Google Messages", message: Msg("m3", "google-direct:mom", "on my way", outgoing: true)))
            is { Kind: ConsoleLineKind.Outgoing, Body: "You → Mom: on my way", ServiceTag: "Google" });
        Check(L(E(ActivityKind.Message, "messenger:alex", "Alex", message: Msg("m4", "messenger:alex", "line one\nline two"))).Body == "Alex: line one\nline two");
        var photo = Msg("m5", "messenger:alex", null) with { Attachments = [new MessageAttachment("a.jpg", "img", "image/jpeg", 10, false, false, false)] };
        Check(L(E(ActivityKind.Message, "messenger:alex", "Alex", message: photo)).Body == "Alex: " + MessageRow.PreviewText(photo) &&
            MessageRow.PreviewText(photo) == "Photo");
        var voice = Msg("m6", "messenger:alex", null) with { Attachments = [new MessageAttachment(null, "audio", "audio/ogg", 10, true, false, false)] };
        Check(L(E(ActivityKind.Message, "messenger:alex", "Alex", message: voice)).Body == "Alex: Voice message");
        Check(L(E(ActivityKind.Message, "messenger:alex", "Alex Smith", source: ActivitySource.Generic)).Body == "Alex Smith: new message · /msgs \"Alex Smith\" to read");
        Check(L(E(ActivityKind.Edited, "messenger:alex", "Alex", message: Msg("m7", "messenger:alex", "fixed"))) is { Kind: ConsoleLineKind.Event, Body: "· Alex edited: fixed" });
        Check(L(E(ActivityKind.Unsent, "messenger:alex", "Alex", message: hey)).Body == "· Alex unsent a message");
        var long45 = new string('x', 45);
        Check(L(E(ActivityKind.Reaction, "instagram:fam", "Family", group: true, sender: "Sam", detail: "+❤", message: Msg("m8", "instagram:fam", "see you at 5"))).Body ==
            "· Sam reacted ❤ to “see you at 5”");
        Check(L(E(ActivityKind.Reaction, "instagram:fam", "Family", group: true, sender: "Sam", detail: "+❤", message: Msg("m9", "instagram:fam", long45))).Body ==
            "· Sam reacted ❤ to “" + new string('x', 40) + "…”");
        Check(L(E(ActivityKind.Reaction, "instagram:fam", "Family", group: true, sender: "Sam", detail: "-❤", message: hey)).Body == "· Sam removed ❤");
        Check(L(E(ActivityKind.Call, "gvoice:a:alex", "Alex", network: "Google Voice", detail: "missed")) is { Body: "· Missed call from Alex", ServiceTag: "Voice" });
        Check(L(E(ActivityKind.Call, "gvoice:a:alex", "Alex", network: "Google Voice", detail: "incoming")).Body == "· Call from Alex");
        Check(L(E(ActivityKind.Voicemail, "gvoice:a:alex", "Alex", network: "Google Voice", detail: "call me back")).Body == "· Voicemail from Alex: call me back");
        Check(L(E(ActivityKind.Voicemail, "gvoice:a:alex", "Alex", network: "Google Voice")).Body == "· Voicemail from Alex");
        Check(L(E(ActivityKind.Read, "messenger:alex", "Alex", outgoing: true, message: hey)).Body == "· Alex read your message");
        Check(L(E(ActivityKind.Typing, "messenger:alex", "Alex")).Body == "· Alex is typing…");
        Check(L(Conn(ActivityKind.Disconnected, "Messenger")) is { Kind: ConsoleLineKind.Connection, Body: "Messenger disconnected" } &&
            L(Conn(ActivityKind.Connected, "Messenger")).Body == "Messenger connected again" &&
            L(Conn(ActivityKind.SignInNeeded, "Instagram")).Body == "Instagram needs you to sign in again in Message Link" &&
            L(Conn(ActivityKind.SignInNeeded, "Google Messages")).Body == "Google Messages needs pairing again in Message Link" &&
            L(Conn(ActivityKind.SignInNeeded, "Google Messages") with { Detail = ActivityEntry.SignInOnly }).Body == "Google Messages needs its sign-in renewed in Message Link");
        Check(ConsoleLineFormatter.Level(ActivityKind.Message) == ConsoleVerbosity.Quiet && ConsoleLineFormatter.Level(ActivityKind.Call) == ConsoleVerbosity.Quiet &&
            ConsoleLineFormatter.Level(ActivityKind.Voicemail) == ConsoleVerbosity.Quiet && ConsoleLineFormatter.Level(ActivityKind.Edited) == ConsoleVerbosity.Normal &&
            ConsoleLineFormatter.Level(ActivityKind.Unsent) == ConsoleVerbosity.Normal && ConsoleLineFormatter.Level(ActivityKind.Reaction) == ConsoleVerbosity.Normal &&
            ConsoleLineFormatter.Level(ActivityKind.Disconnected) == ConsoleVerbosity.Normal && ConsoleLineFormatter.Level(ActivityKind.Read) == ConsoleVerbosity.All &&
            ConsoleLineFormatter.Level(ActivityKind.Typing) == ConsoleVerbosity.All);
        Check(f.Day(T0, 1) is { Kind: ConsoleLineKind.Day, Body: var day } && day == "— " + T0.ToString("dddd d MMMM", System.Globalization.CultureInfo.CurrentCulture) + " —");
        Check(f.Time(T0, true) == T0.ToString("d MMM", System.Globalization.CultureInfo.CurrentCulture) + " " + T0.ToString("t", System.Globalization.CultureInfo.CurrentCulture));
        Console.WriteLine("PASS Console lines: one-to-one, group, outgoing, list preview words with newlines kept, generic, events, calls, connections, levels, day and spoken text");
    }

    // ---- Target lock ----

    private static async Task TargetLockAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex"));
        var sam = env.Add(Chat("instagram:sam", "Instagram", "Sam"));
        var session = env.Start();
        var prompts = new List<string>();
        session.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ConsoleSessionViewModel.Prompt)) lock (prompts) prompts.Add(session.Prompt); };
        Check(session.Prompt == "mlink>" && session.PromptName == "No one selected");

        // Nobody to answer yet, and no target for plain text: refused, nothing sent.
        await session.SubmitAsync("/r hello");
        await session.SubmitAsync("hello");
        Check(Bodies(session).Contains("No one has written since the console started. Use /w name message.") &&
            Bodies(session).Contains("No one is selected. Use /r to reply or /w name message.") && env.Sender.Sends == 0 && env.Sender.Permissions == 0);

        await env.ArriveAsync(alex, Msg("a1", alex.Id, "hey", at: T0.AddSeconds(1)));
        session.InputChanged("/");
        session.InputChanged("/r");
        Check(session.Prompt == "mlink>");
        session.InputChanged("/r ");
        Check(session.Prompt == "mlink:Alex>" && session.PromptName == "Sending to Alex on Messenger");
        session.InputChanged("/r on my");
        await env.ArriveAsync(sam, Msg("s1", sam.Id, "yo", at: T0.AddSeconds(2)));
        session.InputChanged("/r on my way");
        Check(session.Prompt == "mlink:Alex>" && session.Target?.SourceChatId == alex.Id);
        Check(session.Hint == "Newer: Sam · Instagram — Esc, then /r, to answer Sam");
        await session.SubmitAsync("/r on my way");
        session.InputChanged("");
        Check(env.Sender.SentTo.SequenceEqual([alex.Id]));
        // The prompt changed exactly once, straight to its final value, and a successful /r kept Alex as the target.
        lock (prompts) Check(prompts.SequenceEqual(["mlink:Alex>"]));
        Check(session.Prompt == "mlink:Alex>" && session.Hint is null);
        Check(Lines(session).Single(l => l.Line.Kind == ConsoleLineKind.Outgoing).Line is { Body: "You → Alex: on my way", SourceChatId: "messenger:alex", LocalId: not null });

        // Plain text goes only to the target the prompt shows.
        await session.SubmitAsync("second");
        Check(env.Sender.SentTo.SequenceEqual([alex.Id, alex.Id]));
        // Esc on an empty input clears it; plain text is then refused and sends nothing.
        Check(session.Escape("") == "" && session.Prompt == "mlink>");
        await session.SubmitAsync("third");
        Check(env.Sender.Sends == 2);
        // Pasted in one go: fixed at Enter, to the newest shown incoming line (Sam now).
        await session.SubmitAsync("/r pasted");
        Check(env.Sender.SentTo.Last() == sam.Id && session.Prompt == "mlink:Sam>");
        Console.WriteLine("PASS Console /r fixes its target when typed, a newer arrival moves neither target nor prompt and sets the hint, and plain text needs a shown target");
    }

    // While a /r is still being sent (its permission check has not answered), the prompt shows the reply's person, and
    // plain text goes to exactly that person. A /w meanwhile takes over the prompt and plain text at once, and the /r
    // finishing does not take it back.
    private static async Task HeldReplyAsync()
    {
        await using var env = await Env.CreateAsync();
        var bob = env.Add(Chat("messenger:bob", "Messenger", "Bob"));
        var mom = env.Add(Chat("google-direct:mom", "Google Messages", "Mom"));
        var session = env.Start();
        await session.SubmitAsync("/w Bob");
        Check(session.Prompt == "mlink:Bob>" && env.Sender.Sends == 0);
        await env.ArriveAsync(mom, Msg("m1", mom.Id, "call me", at: T0.AddSeconds(1)));

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerThread = Environment.CurrentManagedThreadId;
        var changedOnOwner = true;
        env.Outbox.ItemChanged += (_, _) => changedOnOwner &= Environment.CurrentManagedThreadId == ownerThread;
        env.Sender.Hold = chatId => chatId == mom.Id ? held.Task : Task.CompletedTask;
        var reply = session.SubmitAsync("/r ok");
        await Until(() => env.Sender.Permissions == 1);
        var shown = session.Prompt;
        Check(shown == "mlink:Mom>" && session.Target?.SourceChatId == mom.Id);
        var plain = session.SubmitAsync("love you");
        await Until(() => env.Sender.Permissions == 2);
        held.SetResult();
        await reply; await plain;
        await Until(() => env.Sender.Sends == 2);
        lock (env.Sender.SentTo) Check(env.Sender.SentTo.SequenceEqual([mom.Id, mom.Id]));
        Check(session.Prompt == shown && !Bodies(session).Any(b => b.StartsWith("You → Bob", StringComparison.Ordinal)));

        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Sender.Hold = chatId => chatId == mom.Id ? again.Task : Task.CompletedTask;
        var second = session.SubmitAsync("/r one more");
        await Until(() => env.Sender.Permissions == 3);
        Check(session.Prompt == shown);
        await session.SubmitAsync("/w Bob");
        Check(session.Prompt == "mlink:Bob>");
        await session.SubmitAsync("for bob");
        again.SetResult();
        await second;
        await Until(() => env.Sender.Sends == 4);
        lock (env.Sender.SentTo) Check(env.Sender.SentTo.Count(id => id == bob.Id) == 1 && env.Sender.SentTo.Count(id => id == mom.Id) == 3);
        Check(session.Prompt == "mlink:Bob>" && session.Target?.SourceChatId == bob.Id);
        Check(changedOnOwner);
        Console.WriteLine("PASS Console plain text goes to the person the prompt shows, while a /r is still being sent and after a /w meanwhile");
    }

    // A /w with text goes only to a whole title, label or name: a name that only begins one, or a group found through
    // somebody in it, is offered and nothing is sent. Alone, such a name only makes the target, which the prompt shows.
    private static async Task WeakNamesAsync()
    {
        await using var env = await Env.CreateAsync();
        env.Add(Chat("messenger:soccer", "Messenger", "Soccer parents", group: true));
        var jordan = env.Add(Chat("messenger:jordan", "Messenger", "Jordan"));
        var session = env.Start();
        await session.SubmitAsync("/w Ann can you call me?");
        Check(Bodies(session).Last() == "“Ann” could be Soccer parents · Messenger. Type more of the name, or add @service.");
        await session.SubmitAsync("/w Jo running late");
        Check(Bodies(session).Last() == "“Jo” could be Jordan · Messenger. Type more of the name, or add @service.");
        await session.SubmitAsync("/w \"Jo\" running late");
        Check(Bodies(session).Last() == "“Jo” could be Jordan · Messenger. Type more of the name, or add @service.");
        await session.SubmitAsync("/w jo@fb running late");
        Check(Bodies(session).Last() == "“jo” could be Jordan · Messenger. Type more of the name, or add @service.");
        Check(env.Sender.Sends == 0 && env.Sender.Permissions == 0 && session.Prompt == "mlink>");

        await session.SubmitAsync("/w Ann");
        Check(session.Prompt == "mlink:Soccer parents>" && env.Sender.Sends == 0);
        session.Escape("");
        // An @service later in the line is the message; one straight after the name is the service.
        await session.SubmitAsync("/w Jordan follow me @ig");
        await session.SubmitAsync("/w Jordan @fb see you");
        await Until(() => env.Sender.Sends == 2);
        lock (env.Sender.SentTo) Check(env.Sender.SentTo.SequenceEqual([jordan.Id, jordan.Id]));
        Check(Bodies(session).Contains("You → Jordan: follow me @ig") && Bodies(session).Contains("You → Jordan: see you"));
        Console.WriteLine("PASS Console /w sends only to a whole name; a partial name or a group member is offered, and a later @service is text");
    }

    // ---- Lines ----

    private static async Task LinesAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex") with { UnreadCount = 1 });
        var fam = env.Add(Chat("instagram:fam", "Instagram", "Family", group: true));
        var spam = env.Add(Chat("gvoice:a:spam", "Google Voice", "Spammer") with { IsSpam = true });
        var arch = env.Add(Chat("google-direct:arch", "Google Messages", "Archie") with { IsArchived = true });
        var quiet = env.Add(Chat("messenger:quiet", "Messenger", "Quiet") with { IsMuted = true });
        var session = env.Start();
        var opening = session.BufferCount;
        var adds = new Dictionary<long, int>();
        var actions = new List<NotifyCollectionChangedAction>();
        var changed = new List<string?>();
        session.Lines.CollectionChanged += (_, e) =>
        {
            actions.Add(e.Action);
            foreach (ConsoleLineViewModel vm in e.NewItems ?? Array.Empty<ConsoleLineViewModel>())
            {
                adds[vm.Line.Seq] = adds.GetValueOrDefault(vm.Line.Seq) + 1;
                vm.PropertyChanged += (_, p) => changed.Add(p.PropertyName);
            }
        };
        var chats = new[] { alex, fam, spam, arch, quiet };
        for (var n = 0; n < 200; n++)
        {
            var chat = chats[n % 5];
            env.Offer(chat, Msg("x" + n, chat.Id, "text " + n, sender: chat.Id == fam.Id ? "sam" : "them", at: T0.AddSeconds(10 + n)));
        }
        await Until(() => env.Stream.Snapshot().Count == 160 && session.BufferCount == opening + 120);
        // Fixed: nothing further should reach the sender or reader, and that has no event to wait for, only time for it to happen.
        await Task.Delay(50);
        Check(env.Sender.Resolves == 0 && env.Reader.Reads == 0 && env.Reads.Marks.Count == 0 && env.Reads.Asks == 0 && env.Sender.Sends == 0);
        Check(adds.Values.All(count => count == 1) && adds.Count == 80 && actions.All(a => a == NotifyCollectionChangedAction.Add) && changed.Count == 0);
        var lines = Lines(session);
        Check(lines.All(l => l.Line.SourceChatId is not ("gvoice:a:spam" or "google-direct:arch" or "messenger:quiet")) && lines.Count == opening + 80);
        Check(lines.Count(l => l.Line.Body.StartsWith("Family › ", StringComparison.Ordinal)) == 40);
        await session.SubmitAsync("/filter muted");
        Check(Lines(session).Count(l => l.Line.SourceChatId == quiet.Id) == 40 && session.Hint == "Showing muted conversations · /filter all to reset");
        Check(!Lines(session).Any(l => l.Line.SourceChatId is "gvoice:a:spam" or "google-direct:arch"));
        await session.SubmitAsync("/filter all");
        Check(Lines(session).Count == opening + 82 && session.Hint is null);
        Check(actions.All(a => a is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove) && changed.Count == 0);
        Console.WriteLine("PASS Console: 200 events, no Resolve or chat read; each line appended once and never rewritten; spam and archived never shown; muted only under /filter muted");
    }

    private static async Task BackfillAndDaysAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex"));
        var session = env.Start();
        env.StreamClock.Now = T0.AddMinutes(10);
        env.Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.Connected, Scope: "messenger:")], false, new Dictionary<string, ChatSummary>()));
        env.Offer(alex, Msg("b1", alex.Id, "one", at: T0.AddMinutes(1)));
        env.Offer(alex, Msg("b2", alex.Id, "two", at: T0.AddMinutes(2)));
        env.Offer(alex, Msg("b3", alex.Id, "three", at: T0.AddMinutes(3)));
        await Until(() => env.Stream.Snapshot().Count(e => e.IsBackfill) == 3);
        // Fixed: a line that should not be printed yet has no event to wait for, only time for it to appear.
        await Task.Delay(50);
        Check(!Lines(session).Any(l => l.Line.Body.Contains("Alex:", StringComparison.Ordinal)));
        env.Clock.Advance(TimeSpan.FromSeconds(2));
        await Until(() => Lines(session).Any(l => l.Line.Body.StartsWith("· 3 new", StringComparison.Ordinal)));
        Check(Lines(session).Single(l => l.Line.Kind == ConsoleLineKind.Event).Line.Body == "· 3 new messages from Alex while disconnected: three");
        Check(Lines(session).Count(l => l.Line.Kind == ConsoleLineKind.Connection) == 1);
        Console.WriteLine("PASS Console: entries a reconnect replays are gathered into one catch-up line");

        // A later day starts with a day line; a line dated before it shows its date before its time.
        env.StreamClock.Now = T0.AddDays(1);
        env.Offer(alex, Msg("d1", alex.Id, "tomorrow", at: T0.AddDays(1).AddMinutes(1)));
        await Until(() => Lines(session).Any(l => l.Line.Body == "Alex: tomorrow"));
        var all = Lines(session);
        var index = all.FindIndex(l => l.Line.Body == "Alex: tomorrow");
        var formatter = new ConsoleLineFormatter(null, TimeZoneInfo.Utc);
        Check(all[index - 1].Line is { Kind: ConsoleLineKind.Day } dayLine && dayLine.Body == formatter.DayText(T0.AddDays(1)) && dayLine.Seq < all[index].Line.Seq);
        env.Offer(alex, Msg("d0", alex.Id, "late", at: T0.AddMinutes(30)));
        await Until(() => Lines(session).Any(l => l.Line.Body == "Alex: late"));
        Check(Lines(session).Single(l => l.Line.Body == "Alex: late").Line.Time == formatter.Time(T0.AddMinutes(30), true));
        Check(Lines(session).Count(l => l.Line.Kind == ConsoleLineKind.Day) == 1);
        Console.WriteLine("PASS Console: a day line at a date change, and an earlier-dated line shows its date");
    }

    private static async Task BufferAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex"));
        var session = env.Start();
        var opening = session.BufferCount;
        var ids = Enumerable.Range(0, 2300).Select(n => "big" + n).ToArray();
        for (var n = 0; n < ids.Length; n++) env.Peek.Put(Msg(ids[n], alex.Id, "n" + n, at: T0.AddSeconds(n)));
        var most = 0;
        session.Lines.CollectionChanged += (_, _) => most = Math.Max(most, session.Lines.Count);
        env.Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.MessageChanged, alex.Id, ids, true, T0)], false,
            new Dictionary<string, ChatSummary> { [alex.Id] = alex }));
        await Until(() => Lines(session).Any(l => l.Line.Body == "Alex: n2299"));
        Check(session.BufferCount == 2049 + opening && session.Lines.Count == 2049 + opening && most <= ConsoleSessionViewModel.TrimAfter + 1);
        lock (Logs) Check(Logs.Contains("console trimmed lines=251"));
        Check(Lines(session)[0].Line.Body == "Alex: n" + (251 - opening));
        await session.SubmitAsync("/clear");
        Check(session.BufferCount == 0 && session.Lines.Count == 0);
        Console.WriteLine("PASS Console: the buffer trims to 2,000 past 2,250 and /clear empties it");
    }

    // ---- Sending ----

    private static async Task SendingAsync()
    {
        await using var env = await Env.CreateAsync();
        var patG = Chat("google-direct:pat", "Google Messages", "Pat");
        var patM = Chat("messenger:pat", "Messenger", "Pat");
        env.Add(patG); env.Add(patM);
        var merged = await env.Merges.MergeAsync("Pat", [patG, patM]);
        var bob = env.Add(Chat("messenger:bob", "Messenger", "Bob"));
        var robinG = env.Add(Chat("google-direct:robin", "Google Messages", "Robin") with { Preview = Msg("r1", "google-direct:robin", "hi", at: T0) });
        await env.Merges.MergeAsync("Robin", [robinG, env.Add(Chat("messenger:robin", "Messenger", "Robin"))]);
        var session = env.Start();
        await env.ArriveAsync(patM, Msg("p1", patM.Id, "hi from messenger", at: T0.AddSeconds(1)));
        Check(Lines(session).Single(l => l.Line.Kind == ConsoleLineKind.Incoming).Line is { Body: "Pat: hi from messenger", DisplayChatId: var shown } && shown == merged);

        await session.SubmitAsync("/w Pat hello");
        Check(env.Sender.SentTo.SequenceEqual([patM.Id]) && env.Sender.SentTo.All(id => !id.StartsWith("merged:", StringComparison.Ordinal)));
        Check(session.Prompt == "mlink:Pat>" && session.Target?.DisplayChatId == merged);
        var sent = Lines(session).Single(l => l.Line.Kind == ConsoleLineKind.Outgoing);
        Check(sent.Line is { Body: "You → Pat: hello", SourceChatId: "messenger:pat", LocalId: not null } && sent.SendState == ConsoleSendState.Sent);
        // /w name alone only sets the target.
        await session.SubmitAsync("/w bob");
        Check(session.Prompt == "mlink:Bob>" && env.Sender.Sends == 1);
        // /route says the merged route's own reason, and a single conversation is its only one.
        string Choice() => Bodies(session).Last(b => b.Contains("choice", StringComparison.Ordinal));
        await session.SubmitAsync("/route Pat");
        Check(Choice().Contains("Messenger · they last wrote here ", StringComparison.Ordinal));
        await env.Merges.SetAsync(merged, g => g with { SendingRoute = new(patG.Id, T0.AddMinutes(1)) });
        await session.SubmitAsync("/route Pat");
        Check(Choice().EndsWith(" · chosen in Send using", StringComparison.Ordinal));
        await env.Merges.SetAsync(merged, g => g with { SendingRoute = null, PinnedRoute = new(patG.Id, T0) });
        await session.SubmitAsync("/route Pat");
        Check(Choice().EndsWith(" · always send with is on", StringComparison.Ordinal));
        await env.Merges.SetAsync(merged, g => g with { PinnedRoute = null });
        await session.SubmitAsync("/route Bob");
        Check(Choice().EndsWith("Messenger · its only conversation", StringComparison.Ordinal) && env.Sender.Sends == 1);
        await session.SubmitAsync("/route Robin");
        Check(Choice().EndsWith(" · their newest message in the list", StringComparison.Ordinal));

        // A pending permission queues nothing and says so; a refusal says why; a text too long is not sent.
        env.Sender.Permission = _ => new SendPermission(false, $"Connecting", Pending: true);
        await session.SubmitAsync("not yet");
        env.Sender.Permission = _ => new SendPermission(false, $"This conversation is read-only.");
        await session.SubmitAsync("still no");
        env.Sender.Permission = _ => new SendPermission(true, $"", MaxTextLength: 5);
        await session.SubmitAsync("far too long");
        // In UTF-8 bytes: two emoji are 4 UTF-16 units and 8 bytes.
        env.Sender.Permission = _ => new SendPermission(true, $"", MaxTextLength: 7);
        await session.SubmitAsync("😀😀");
        Check(env.Sender.Sends == 1 && env.Outbox.ForChat(bob.Id).Count == 0);
        var bodies = Bodies(session);
        Check(bodies.Contains("Not sent: Messenger is still connecting. Nothing was queued.") && bodies.Contains("Not sent: This conversation is read-only.") &&
            bodies.Count(body => body == "Not sent: that's longer than Messenger allows.") == 2);
        env.Sender.Permission = _ => new SendPermission(true, $"");

        // An unknown outcome is said once and never resent.
        env.Sender.Next = _ => Task.FromException<SendReceipt>(new SendException(true, $"The helper stopped."));
        await session.SubmitAsync("maybe");
        await Until(() => Lines(session).Any(l => l.Line.Body == "You → Bob: maybe" && l.SendState == ConsoleSendState.Unknown));
        // Fixed: a second unknown-outcome note that should not be printed has no event to wait for, only time for it to appear.
        await Task.Delay(300);
        Check(env.Sender.Sends == 2 && Bodies(session).Count(b => b == "Outcome unknown. Check the conversation (/msgs) before sending again.") == 1);
        // A refusal says so, and Up brings the text back.
        env.Sender.Next = _ => Task.FromException<SendReceipt>(new SendException(false, $"Refused by the network"));
        await session.SubmitAsync("refuse me");
        await Until(() => Lines(session).Any(l => l.Line.Body == "You → Bob: refuse me" && l.SendState == ConsoleSendState.NotSent));
        Check(Bodies(session).Contains("Not sent: Refused by the network. Press Up to get the text back.") && session.HistoryUp("") == "refuse me");
        // The text lives in the Up history, so the refused record leaves the outbox: Quit and the conversation don't
        // keep it.
        Check(env.Sender.Sends == 3 && !env.Outbox.ForChat(bob.Id).Any(m => m.State == OutgoingState.Rejected));
        // The outbox's cap refuses before anything is submitted.
        var never = new TaskCompletionSource<SendReceipt>();
        env.Sender.Next = _ => never.Task;
        for (var n = env.Outbox.Unsettled.Count; n < 100; n++) env.Outbox.Submit("messenger:elsewhere", "m" + n);
        var before = env.Sender.Sends;
        await session.SubmitAsync("one too many");
        Check(env.Sender.Sends == before && Bodies(session).Contains("Not sent: review pending sends in their conversations first."));
        Console.WriteLine("PASS Console sending: one SendTextAsync to the source, never the merged id; pending, refused, too long and a full outbox queue nothing; unknown never resent");
    }

    private static async Task EchoAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex"));
        var session = env.Start();
        await env.ArriveAsync(alex, Msg("a1", alex.Id, "hey", at: T0.AddSeconds(1)));
        // Accepted at once: the provider's echo carries the pending id and attaches to the line.
        await session.SubmitAsync("/r first");
        env.Offer(alex, Msg("pending", alex.Id, "first", outgoing: true, at: T0.AddSeconds(2)));
        env.Offer(alex, Msg("marker1", alex.Id, "marker", at: T0.AddSeconds(3)));
        await Until(() => Lines(session).Any(l => l.Line.Body == "Alex: marker"));
        Check(Lines(session).Count(l => l.Line.Kind == ConsoleLineKind.Outgoing) == 1);
        // The echo arriving before the receipt: held, then attached once the receipt names it.
        var receipt = new TaskCompletionSource<SendReceipt>();
        env.Sender.Next = _ => receipt.Task;
        await session.SubmitAsync("second");
        Check(Lines(session).Single(l => l.Line.Body == "You → Alex: second").SendState == ConsoleSendState.Sending);
        env.Offer(alex, Msg("real-2", alex.Id, "second", outgoing: true, at: T0.AddSeconds(4)));
        await Until(() => env.Stream.Snapshot().Any(e => e.Message?.Id == "real-2"));
        // Fixed: an echo that should still be held back has no event to wait for, only time for it to print.
        await Task.Delay(50);
        Check(Lines(session).Count(l => l.Line.Kind == ConsoleLineKind.Outgoing) == 2);
        receipt.SetResult(new SendReceipt(alex.Id, "real-2"));
        await Until(() => Lines(session).Single(l => l.Line.Body == "You → Alex: second").SendState == ConsoleSendState.Sent);
        // Fixed: a duplicate line that should not appear has no event to wait for, only time for it to print.
        await Task.Delay(50);
        Check(Lines(session).Count(l => l.Line.Kind == ConsoleLineKind.Outgoing) == 2 && env.Sender.Sends == 2);
        // Another device's text in the same conversation is still printed.
        // Held a moment first, while a console send there is not yet confirmed, then printed as its own line.
        env.Offer(alex, Msg("phone", alex.Id, "from my phone", outgoing: true, at: T0.AddSeconds(5)));
        await Until(() => env.Stream.Snapshot().Any(e => e.Message?.Id == "phone"));
        // Fixed: a line that should still be held back has no event to wait for, only time for it to print.
        await Task.Delay(50);
        Check(!Lines(session).Any(l => l.Line.Body == "You → Alex: from my phone"));
        env.Clock.Advance(ConsoleSessionViewModel.EchoHold);
        await Until(() => Lines(session).Any(l => l.Line.Body == "You → Alex: from my phone"));
        Check(Lines(session).Count(l => l.Line.Body == "You → Alex: from my phone") == 1);
        Console.WriteLine("PASS Console: the provider's echo of a console send attaches to its line, early or late; another device's text still prints");
    }

    // /read all: two steps, the set /ls unread lists when yes is typed (no spam, no Instagram), one service with @service, and never
    // from a chain, a pipe, an alias or !!.
    private static async Task ReadAllAsync()
    {
        await using var env = await Env.CreateAsync();
        ChatSummary Unread(ChatSummary chat, string message) => chat with { UnreadCount = 1, Preview = Msg(message, chat.Id, "hi") };
        env.Add(Chat("messenger:quiet", "Messenger", "Quiet"));
        var session = env.Start();
        await session.SubmitAsync("/read all");
        Check(Bodies(session).Last() == "Nothing unread." && env.Reads.Marks.Count == 0);
        await session.SubmitAsync("/read all yes");
        Check(Bodies(session).Last() == "Nothing is waiting for that yes. Type /read all first: it says what will happen.");

        var alex = env.Add(Unread(Chat("messenger:alex", "Messenger", "Alex"), "a1"));
        var sam = env.Add(Unread(Chat("instagram:sam", "Instagram", "Sam"), "s1"));
        var gina = env.Add(Unread(Chat("google-direct:gina", "Google Messages", "Gina"), "g1") with { IsArchived = true });
        env.Add(Unread(Chat("google-direct:offer", "Google Messages", "Offer"), "o1") with { IsSpam = true });
        // Unread, with nothing incoming to mark through: it can't be marked read.
        var blank = env.Add(Chat("messenger:blank", "Messenger", "Blank") with { UnreadCount = 1 });
        await session.SubmitAsync("/read all");
        var asked = Bodies(session).TakeLast(2).ToArray();
        Check(asked[0] == "Mark 3 conversations read, on Google Messages and Messenger? The other people may see that you've read their messages. Instagram is left out: /read name marks one there." &&
            asked[1] == "Type /read all yes within 60 seconds to mark them read." && env.Reads.Marks.Count == 0);
        env.Clock.Advance(ConsoleSessionViewModel.ConfirmWindow + TimeSpan.FromSeconds(1));
        await session.SubmitAsync("/read all yes");
        Check(Bodies(session).Last() == "That waited more than 60 seconds. Type /read all again." && env.Reads.Marks.Count == 0);

        // A yes for another service's question is not this one's.
        await session.SubmitAsync("/read all @messenger");
        Check(Bodies(session).TakeLast(2).First() == "Mark 2 conversations read, on Messenger? The other people may see that you've read their messages.");
        await session.SubmitAsync("/read all yes");
        Check(Bodies(session).Last() == "Nothing is waiting for that yes. Type /read all first: it says what will happen." && env.Reads.Marks.Count == 0);

        await session.SubmitAsync("/read *");
        await session.SubmitAsync("/read all yes");
        Check(env.Reads.Marks.ToHashSet().SetEquals([(gina.Id, "g1"), (alex.Id, "a1")]) && env.Reads.Marks.Count == 2 && !env.Reads.Marks.Any(m => m.Chat == sam.Id) &&
            !env.Reads.Marks.Any(m => m.Chat == blank.Id));
        Check(Bodies(session).Last() == "Marked 2 conversations read. 1 couldn't be: its service isn't available or didn't confirm it. Nothing was retried.");
        // Its yes is used up.
        await session.SubmitAsync("/read all yes");
        Check(Bodies(session).Last().StartsWith("Nothing is waiting for that yes.", StringComparison.Ordinal) && env.Reads.Marks.Count == 2);

        env.Reads.Marks.Clear();
        await session.SubmitAsync("/read all @ig");
        Check(Bodies(session).Last() == ConsoleReadAll.LeftOutWords);
        await session.SubmitAsync("/read all @google");
        Check(Bodies(session).Last() == "Type /read all @google yes within 60 seconds to mark it read.");
        await session.SubmitAsync("/read all @google yes");
        Check(env.Reads.Marks.SequenceEqual([(gina.Id, "g1")]) && Bodies(session).Last() == "Marked 1 conversation read.");

        // A second /read all can't start while one is still marking: it would mark the same conversations again.
        env.Reads.Marks.Clear();
        var hold = new TaskCompletionSource();
        env.Reads.Hold = hold.Task;
        await session.SubmitAsync("/read all @google");
        var first = session.SubmitAsync("/read all @google yes");
        await Until(() => env.Reads.Marks.Count == 1);
        await session.SubmitAsync("/read all @google");
        var second = session.SubmitAsync("/read all @google yes");
        await Until(() => second.IsCompleted || env.Reads.Marks.Count > 1);
        Check(second.IsCompleted && Bodies(session).Last() == "/read all is still marking conversations read. Wait for its last line." && env.Reads.Marks.Count == 1);
        env.Reads.Hold = null;
        hold.SetResult();
        await first;
        Check(env.Reads.Marks.Count == 1 && Bodies(session).Last() == "Marked 1 conversation read.");

        // Never from a chain, a pipe, an alias or !!.
        env.Reads.Marks.Clear();
        var suggested = new List<string>();
        session.InputSuggested += suggested.Add;
        await session.SubmitAsync("/read all; /ls");
        Check(Bodies(session).Last().StartsWith("/read all changes", StringComparison.Ordinal));
        await session.SubmitAsync("/read all | grep Sam");
        Check(Bodies(session).Last().StartsWith("/read all changes", StringComparison.Ordinal));
        await session.SubmitAsync("/alias everything=/read all");
        Check(Bodies(session).Last().StartsWith("Aliases can't change conversations", StringComparison.Ordinal));
        await session.SubmitAsync("/read all");
        await session.SubmitAsync("!!");
        Check(suggested.LastOrDefault() == "/read all");
        await session.SubmitAsync("/ls unread");
        Check(env.Reads.Marks.Count == 0);

        // A linked person unread only through a member in Spam is left alone, and not counted under its read member's service.
        var leeM = env.Add(Chat("messenger:lee", "Messenger", "Lee"));
        var leeG = env.Add(Chat("google-direct:lee", "Google Messages", "Lee"));
        await env.Merges.MergeAsync("Lee", [leeM, leeG]);
        env.Replace(Unread(leeG, "l1") with { IsSpam = true });
        Check(env.Targets.Entries().Single(t => t.Title == "Lee").Unread());
        await session.SubmitAsync("/read all");
        Check(Bodies(session).TakeLast(2).First() == "Mark 3 conversations read, on Google Messages and Messenger? The other people may see that you've read their messages. Instagram is left out: /read name marks one there.");
        Console.WriteLine("PASS Console: /read all asks first, marks what /ls unread lists on yes within 60 seconds (no spam, no Instagram), one service with @service, never chained, piped, aliased or by !!");
    }

    // A merged person's timed mute, as /ls sees it: counted until its end, not after, though the group still says Muted
    // until something changes it (only the window settles one).
    private static async Task MergedTimedMuteAsync()
    {
        await using var env = await Env.CreateAsync(mergesOnClock: true);
        var shortG = env.Add(Chat("google-direct:short", "Google Messages", "Short Mute"));
        var shortM = env.Add(Chat("messenger:short", "Messenger", "Short Mute"));
        var longG = env.Add(Chat("google-direct:long", "Google Messages", "Long Mute"));
        var longM = env.Add(Chat("messenger:long", "Messenger", "Long Mute"));
        var lapsing = await env.Merges.MergeAsync("Short Mute", [shortG, shortM]);
        var lasting = await env.Merges.MergeAsync("Long Mute", [longG, longM]);
        await env.Merges.SetMutedAsync(lapsing, true, env.Clock.GetUtcNow().AddMinutes(5));
        await env.Merges.SetMutedAsync(lasting, true, env.Clock.GetUtcNow().AddHours(1));
        var session = env.Start();
        var before = Bodies(session).Count;
        await session.SubmitAsync("/ls chats muted");
        var listed = Bodies(session).Skip(before).ToArray();
        Check(listed.Any(b => b.Contains("Short Mute")) && listed.Any(b => b.Contains("Long Mute")));
        env.Clock.Advance(TimeSpan.FromMinutes(10));
        before = Bodies(session).Count;
        await session.SubmitAsync("/ls chats muted");
        listed = Bodies(session).Skip(before).ToArray();
        Check(env.Merges.Find(lapsing) is { Muted: true } && !listed.Any(b => b.Contains("Short Mute")) && listed.Any(b => b.Contains("Long Mute")));
        Check(env.Sender.Sends == 0 && env.Reader.Reads == 0 && env.Reads.Marks.Count == 0);
        Console.WriteLine("PASS Console: /ls chats muted counts a merged conversation's timed mute until it ends, and not after");
    }

    // ---- Read, mute, search ----

    private static async Task ReadMuteSearchAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex") with { UnreadCount = 3 });
        var sam = env.Add(Chat("instagram:sam", "Instagram", "Sam"));
        var session = env.Start();
        var opening = session.BufferCount;
        // Two batches, as a busy sync delivers them: the stream's queue is bounded, so 500 separate offers could be
        // dropped.
        foreach (var chat in new[] { alex, sam })
        {
            var ids = Enumerable.Range(0, 500).Where(n => n % 2 == (chat == alex ? 0 : 1)).Select(n => "r" + n).ToArray();
            foreach (var id in ids) env.Peek.Put(Msg(id, chat.Id, "line " + id, at: T0.AddSeconds(int.Parse(id[1..], System.Globalization.CultureInfo.InvariantCulture))));
            env.Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.MessageChanged, chat.Id, ids, true, T0)], false,
                new Dictionary<string, ChatSummary> { [chat.Id] = chat }));
        }
        await Until(() => session.BufferCount == opening + 500);
        Check(session.Lines.Count == opening + 500);
        Check(env.Reads.Marks.Count == 0 && env.Reads.Asks == 0);
        await session.SubmitAsync("/read Alex");
        Check(env.Reads.Marks.Count == 1 && env.Reads.Marks[0] == (alex.Id, "r498") && Bodies(session).Last() == "Marked read: Alex · Messenger");
        await session.SubmitAsync("/read Sam");
        Check(env.Reads.Marks.Count == 1 && Bodies(session).Last() == "Nothing unread in Sam.");
        Console.WriteLine("PASS Console: 500 lines shown mark nothing read; /read marks exactly once");

        var calls = (env.Sender.Sends, env.Sender.Permissions, env.Sender.Resolves, env.Reader.Reads, env.Reads.Asks, env.Search.Calls);
        await session.SubmitAsync("/mute Alex");
        Check(env.Host.Mutes.SequenceEqual([(alex.Id, true)]) && (env.Sender.Sends, env.Sender.Permissions, env.Sender.Resolves, env.Reader.Reads, env.Reads.Asks, env.Search.Calls) == calls);
        Check(Bodies(session).Last() == "Muted Alex in Message Link. /filter muted shows its lines." && !Lines(session).Any(l => l.Line.SourceChatId == alex.Id));
        await session.SubmitAsync("/unmute Alex");
        Check(env.Host.Mutes.Last() == (alex.Id, false) && Lines(session).Any(l => l.Line.SourceChatId == alex.Id) && Bodies(session).Last() == "Unmuted Alex.");
        await session.SubmitAsync("/mute Nobody");
        Check(Bodies(session).Last() == "Nobody called “Nobody” here. Press Tab after /w to see names." && env.Host.Mutes.Count == 2);
        // A merged conversation's refusal is said as it is; any other failure in the console's own words.
        env.Host.MuteFails = new InvalidOperationException(MergedConversations.Refused);
        await session.SubmitAsync("/mute Alex");
        Check(Bodies(session).Last() == MergedConversations.Refused && env.Host.Mutes.Count == 2);
        env.Host.MuteFails = new InvalidOperationException(ConversationPreferences.PreferenceFailedWords);
        await session.SubmitAsync("/mute Alex");
        Check(Bodies(session).Last() == "Couldn't mute Alex." && env.Host.Mutes.Count == 2);

        env.Search.Hits = [new SearchHit(alex, Msg("h1", alex.Id, "dinner at eight", at: new DateTimeOffset(2026, 9, 23, 18, 0, 0, TimeSpan.Zero)))];
        await session.SubmitAsync("/search dinner");
        Check(env.Search.Calls == 1 && env.Search.Last is { Query: "dinner", Kind: SearchKind.Messages, ChatId: null });
        Check(Bodies(session).Last() == "[1] " + new ConsoleLineFormatter(null, TimeZoneInfo.Utc).ShortDate(new DateTimeOffset(2026, 9, 23, 18, 0, 0, TimeSpan.Zero)) +
            "  Messenger  Alex: dinner at eight");
        Check((env.Sender.Sends, env.Sender.Permissions, env.Sender.Resolves, env.Reader.Reads) == (calls.Sends, calls.Permissions, calls.Resolves, calls.Reads));
        // A search result is a conversation for /thread N and a message for /reply #N; nothing opens it.
        await session.SubmitAsync("/thread 4");
        Check(Bodies(session).Last() == "There's no 4 in the last list. It has 1.");
        env.Search.Hits = [];
        await session.SubmitAsync("/search nothing here");
        Check(Bodies(session).Last() == "No messages found for “nothing here”.");
        // Opening, the tour and pausing notifications are the app's: each is an unknown command here, and does nothing
        // else.
        var before = (env.Sender.Sends, env.Reads.Marks.Count, env.Host.Mutes.Count, env.Search.Calls);
        foreach (var gone in new[] { "open", "next", "pause", "resume", "tour", "latest" })
        {
            await session.SubmitAsync("/" + gone);
            Check(Bodies(session).Last().StartsWith($"Unknown command /{gone}.", StringComparison.Ordinal));
        }
        Check((env.Sender.Sends, env.Reads.Marks.Count, env.Host.Mutes.Count, env.Search.Calls) == before);
        // /exit reaches the session only if the terminal let it through: nothing happens and nothing is sent.
        var lines = session.BufferCount;
        await session.SubmitAsync("/exit");
        Check(session.BufferCount == lines + 1 && Bodies(session).Last() == "mlink> /exit" && env.Sender.Sends == before.Sends);
        await session.SubmitAsync("/xyz");
        Check(Bodies(session).Last() == "Unknown command /xyz. Type /help for commands.");
        await session.SubmitAsync("/react ❤");
        Check(Bodies(session).Last() == "Type a message and a reaction: /react m3 👍");
        var count = session.BufferCount;
        await session.SubmitAsync("/help");
        Check(session.BufferCount > count + 6 && Lines(session).Skip(count).First().Line is { Kind: ConsoleLineKind.Command, Body: "mlink> /help" } &&
            Bodies(session).Any(b => b.StartsWith("TALK", StringComparison.Ordinal) && b.Contains("reply")) && Lines(session).Skip(count).All(l => l.Line.Wide));
        Check(Bodies(session).Contains(ConsoleSessionViewModel.ElsewhereText) && !Bodies(session).Skip(count).Any(b => b.Contains("PgUp", StringComparison.Ordinal) || b.Contains("zoom", StringComparison.Ordinal)) &&
            Bodies(session).Any(b => b.Contains("Ctrl+D or /exit quit", StringComparison.Ordinal)));
        Console.WriteLine("PASS Console: /mute and /unmute call only the host; /search only the search backend; no /open, /pause or /tour; /exit, /help and unknown commands");
    }

    // ---- Verbosity and filter ----

    private static async Task VerbosityAndFilterAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex"));
        var sam = env.Add(Chat("instagram:sam", "Instagram", "Sam"));
        var session = env.Start();
        var opening = session.BufferCount;
        await env.ArriveAsync(sam, Msg("s1", sam.Id, "from sam", at: T0.AddSeconds(1)));
        await env.ArriveAsync(alex, Msg("a1", alex.Id, "first", at: T0.AddSeconds(2)));
        // An edit, a reaction, typing and a connection line.
        env.Peek.Put(Msg("a1", alex.Id, "first, fixed", at: T0.AddSeconds(2)) with { EditedAt = T0.AddSeconds(3) });
        env.Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.MessageChanged, alex.Id, ["a1"], false, T0)], false, new Dictionary<string, ChatSummary> { [alex.Id] = alex }));
        env.Stream.ObserveTyping(new TypingUpdate(alex.Id, [new TypingParticipant("them", "Alex", T0.AddHours(1))]));
        env.StreamClock.Now = T0.AddMinutes(5);
        env.Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.Disconnected, Scope: "instagram:")], false, new Dictionary<string, ChatSummary>()));
        await Until(() => session.BufferCount == opening + 5);
        Check(env.Preferences.Verbosity == ConsoleVerbosity.Normal);
        IReadOnlyList<ConsoleLineKind> Kinds() => Lines(session).Where(l => l.Line.Kind is not (ConsoleLineKind.Info or ConsoleLineKind.Command)).Select(l => l.Line.Kind).ToArray();
        Check(Kinds().SequenceEqual([ConsoleLineKind.Incoming, ConsoleLineKind.Incoming, ConsoleLineKind.Event, ConsoleLineKind.Connection]) &&
            !Lines(session).Any(l => l.Line.Body == "· Alex is typing…"));
        await session.SubmitAsync("/events quiet");
        Check(env.Preferences.Verbosity == ConsoleVerbosity.Quiet && Kinds().SequenceEqual([ConsoleLineKind.Incoming, ConsoleLineKind.Incoming]) &&
            Bodies(session).Last() == "Showing messages only.");
        await session.SubmitAsync("/events all");
        Check(Lines(session).Any(l => l.Line.Body == "· Alex is typing…") && Lines(session).Any(l => l.Line.Body == "· Alex edited: first, fixed") &&
            Bodies(session).Last() == "Showing everything, including read receipts and typing.");
        await session.SubmitAsync("/events normal");
        Check(Bodies(session).Last() == "Showing messages and events.");

        await session.SubmitAsync("/filter instagram");
        Check(session.Hint == "Showing Instagram · /filter all to reset" && !Lines(session).Any(l => l.Line.SourceChatId == alex.Id) &&
            Lines(session).Any(l => l.Line.SourceChatId == sam.Id));
        // /r considers only shown lines: Sam, although Alex wrote later.
        session.InputChanged("/r ");
        Check(session.Prompt == "mlink:Sam>");
        Check(session.Escape("/r ") == "");
        session.InputChanged("");
        Check(session.Prompt == "mlink>");
        await session.SubmitAsync("/filter messenger instagram");
        Check(session.Hint == "Showing Messenger, Instagram · /filter all to reset");
        await session.SubmitAsync("/filter person Alex");
        Check(session.Hint == "Showing Messenger, Instagram, Alex · /filter all to reset" && Lines(session).All(l => l.Line.SourceChatId is null or "messenger:alex"));
        await session.SubmitAsync("/filter all");
        Check(session.Hint is null && Lines(session).Any(l => l.Line.SourceChatId == sam.Id));
        await session.SubmitAsync("/filter carrierpigeon");
        Check(Bodies(session).Last().StartsWith("There's no service called “carrierpigeon”", StringComparison.Ordinal));
        Console.WriteLine("PASS Console: verbosity levels show the right kinds; the filter hides lines, says so in the hint, and /r ignores hidden lines");
    }

    // ---- Keys: history, Esc, Tab ----

    private static async Task KeysAsync()
    {
        await using var env = await Env.CreateAsync();
        env.Add(Chat("messenger:alex", "Messenger", "Alex Smith"));
        env.Add(Chat("instagram:alan", "Instagram", "Alan"));
        env.Add(Chat("google-direct:alba", "Google Messages", "Alba"));
        var session = env.Start();
        var extra = ConsoleSessionViewModel.HistoryLimit + 10;
        for (var n = 0; n < extra; n++) await session.SubmitAsync("/echo w" + n);
        Check(session.HistoryUp("draft") == "/echo w" + (extra - 1) && session.HistoryUp("") == "/echo w" + (extra - 2) && session.HistoryDown("") == "/echo w" + (extra - 1) && session.HistoryDown("") == "draft");
        var up = 0;
        while (session.HistoryUp("") is not null) up++;
        Check(up == ConsoleSessionViewModel.HistoryLimit);
        Check(session.Escape("typed but dropped") == "" && session.HistoryUp("") == "typed but dropped");
        session.HistoryDown(""); session.HistoryDown("");

        await session.SubmitAsync("/w al hi");
        var could = Bodies(session).Last();
        Check(could.StartsWith("“al” could be ", StringComparison.Ordinal) && could.EndsWith(". Type more of the name, or add @service.", StringComparison.Ordinal) &&
            could.Contains("Alex Smith · Messenger", StringComparison.Ordinal) && could.Contains("Alan · Instagram", StringComparison.Ordinal) &&
            could.Contains("Alba · Google", StringComparison.Ordinal));
        Check(env.Sender.Sends == 0);
        await session.SubmitAsync("/w zed hi");
        Check(Bodies(session).Last() == "Nobody called “zed” here. Press Tab after /w to see names.");

        var first = session.Complete("/w al", 5, false);
        var names = env.Targets.Complete("al", null);
        Check(first == ("/w " + names[0] + " ", 3 + names[0].Length + 1));
        var second = session.Complete(first.Input, first.Caret, false);
        Check(second.Input == "/w " + names[1] + " ");
        var back = session.Complete(second.Input, second.Caret, true);
        Check(back.Input == first.Input);
        Check(session.Complete("hello al", 8, false) == ("hello al", 8));
        Check(session.Complete("hi @al", 6, false).Input == "hi @" + names[0] + " ");
        Console.WriteLine("PASS Console keys: history keeps the last 500 in memory, Esc files the input, Tab cycles names in a fixed order, and ambiguous or unknown names send nothing");
    }

    private static void Typing()
    {
        var clock = new ManualClock(T0);
        var shown = new HashSet<string> { "instagram:sam", "messenger:alex", "messenger:bob", "messenger:cy" };
        var typing = new ConsoleTyping(clock, shown.Contains);
        Check(typing.Text is null);
        Check(typing.Update(new TypingUpdate("instagram:sam", [new("s", "Sam", T0.AddSeconds(5))])) && typing.Text == "Sam is typing… · Instagram");
        typing.Update(new TypingUpdate("messenger:alex", [new("a", "Alex", T0.AddSeconds(10))]));
        Check(typing.Text == "Alex and Sam are typing…" || typing.Text == "Sam and Alex are typing…");
        typing.Update(new TypingUpdate("messenger:bob", [new("b", "Bob", T0.AddSeconds(10))]));
        Check(typing.Text == "3 people are typing…");
        typing.Update(new TypingUpdate("messenger:hidden", [new("h", "Hidden", T0.AddSeconds(10))]));
        Check(typing.Text == "3 people are typing…");
        clock.Advance(TimeSpan.FromSeconds(6));
        Check(typing.Tick() && typing.Text == "Alex and Bob are typing…");
        typing.Update(new TypingUpdate("messenger:bob", []));
        Check(typing.Text == "Alex is typing… · Messenger");
        clock.Advance(TimeSpan.FromSeconds(5));
        Check(typing.Tick() && typing.Text is null && !typing.Tick());
        Console.WriteLine("PASS Console typing strip: one, two or several people, expiry on the tick, and the filter respected");
    }

    // ---- Logs ----

    private static async Task LogsAsync()
    {
        await using var env = await Env.CreateAsync();
        var who = env.Add(Chat("messenger:SENTINEL-NAME", "Messenger", "SENTINEL-NAME") with { UnreadCount = 1 });
        var other = env.Add(Chat("instagram:SENTINEL-NAME-2", "Instagram", "SENTINEL-NAME Two"));
        var session = env.Start();
        await env.ArriveAsync(who, Msg("SENTINEL-TEXT-1", who.Id, "SENTINEL-TEXT", at: T0.AddSeconds(1)));
        session.InputChanged("/r ");
        await env.ArriveAsync(other, Msg("SENTINEL-TEXT-2", other.Id, "SENTINEL-TEXT", at: T0.AddSeconds(2)));
        await session.SubmitAsync("/r SENTINEL-TEXT");
        await session.SubmitAsync("SENTINEL-TEXT again");
        await session.SubmitAsync("/w \"SENTINEL-NAME Two\" SENTINEL-TEXT");
        await session.SubmitAsync("/w SENTINEL-NAME");
        await session.SubmitAsync("/w SENTINEL-NOBODY SENTINEL-TEXT");
        await session.SubmitAsync("/read SENTINEL-NAME@messenger");
        await session.SubmitAsync("/mute \"SENTINEL-NAME Two\"");
        await session.SubmitAsync("/unmute \"SENTINEL-NAME Two\"");
        await session.SubmitAsync("/filter person \"SENTINEL-NAME Two\"");
        await session.SubmitAsync("/filter all");
        env.Search.Hits = [new SearchHit(who, Msg("SENTINEL-TEXT-3", who.Id, "SENTINEL-TEXT"))];
        await session.SubmitAsync("/search SENTINEL-TEXT");
        await session.SubmitAsync("/thread 1");
        await session.SubmitAsync("/SENTINEL-TEXT");
        await session.SubmitAsync("/events SENTINEL-TEXT");
        await session.SubmitAsync("/status"); await session.SubmitAsync("/exit"); await session.SubmitAsync("/help"); await session.SubmitAsync("/clear");
        env.Sender.Next = _ => Task.FromException<SendReceipt>(new SendException(true, $"SENTINEL-TEXT"));
        await session.SubmitAsync("/w SENTINEL-NAME SENTINEL-TEXT");
        await Until(() => Lines(session).Any(l => l.SendState == ConsoleSendState.Unknown));
        string[] logs;
        lock (Logs) logs = [.. Logs];
        Check(logs.Length > 20);
        foreach (var line in logs)
        {
            var shape = line.StartsWith("console target locked ", StringComparison.Ordinal) ? "console target_locked " + line["console target locked ".Length..] : line;
            if (!LogShape.IsMatch(shape) || line.Contains("SENTINEL", StringComparison.Ordinal))
                throw new Exception("Console log line is not fixed words and counts: " + Regex.Replace(line, "SENTINEL[-A-Z0-9]*", "<sentinel>"));
        }
        Check(logs.Contains("console command name=w target=unique") && logs.Contains("console command name=w target=none") &&
            logs.Contains("console target locked kind=reply provider=messenger") && logs.Contains("console target locked kind=whisper provider=instagram") &&
            logs.Contains("console target locked kind=query provider=messenger") && logs.Contains("console read provider=messenger outcome=complete") &&
            logs.Any(l => l.StartsWith("console send provider=messenger outcome=sending ms=", StringComparison.Ordinal)) &&
            logs.Any(l => l.StartsWith("console send provider=messenger outcome=accepted ms=", StringComparison.Ordinal)) &&
            logs.Any(l => l.StartsWith("console send provider=messenger outcome=unknown ms=", StringComparison.Ordinal)) &&
            logs.Contains("console command name=unknown") && logs.Contains("console command name=clear"));
        Console.WriteLine("PASS Console logs are fixed words and counts and carry no name or text fed in");
    }

    // ---- Fixtures ----

    // The checks have no interface thread, so the stream's worker appends while a check polls: a copy taken mid-append
    // is simply taken again. (In the app every change and every read is on the one interface thread.) ---- History ----

    private static async Task HistoryAsync()
    {
        static HistorySnapshot Saved(ChatSummary chat, params ChatMessage[] messages) => new(chat, messages, null, false, new HashSet<string>());
        static ConsoleCommand P(string s) => ConsoleCommandParser.Parse(s);
        Check(P("/history") is ConsoleCommand.History { Hours: null } && P("/HISTORY 48") is ConsoleCommand.History { Hours: 48 } &&
            P("/history 168") is ConsoleCommand.History { Hours: 168 });
        Check(P("/history 0") is ConsoleCommand.Invalid { Command: "history" } && P("/history 169") is ConsoleCommand.Invalid &&
            P("/history two") is ConsoleCommand.Invalid && P("/history -4") is ConsoleCommand.Invalid);

        // What this PC keeps of the span: a source for its whole scope, each other active conversation's saved page
        // (and the merged one it is shown in), the list's newest message where nothing is saved; nothing hidden, system
        // or outside the span; oldest first.
        var now = T0.AddHours(1);
        var gia = Chat("google-direct:gia", "Google Messages", "Gia") with { LastActivity = now.AddHours(-4) };
        var alex = Chat("messenger:alex", "Messenger", "Alex") with { LastActivity = now.AddHours(-2) };
        var ivy = Chat("instagram:ivy", "Instagram", "Ivy") with { LastActivity = now.AddHours(-3), Preview = Msg("ivy-new", "instagram:ivy", "newest only", at: now.AddHours(-3)) };
        var quiet = Chat("messenger:quiet", "Messenger", "Quiet") with { LastActivity = now.AddDays(-3) };
        var pages = new Dictionary<string, HistorySnapshot>
        {
            [alex.Id] = Saved(alex, Msg("a-old", alex.Id, "two days ago", at: now.AddDays(-2)), Msg("a1", alex.Id, "morning", at: now.AddHours(-5)),
                Msg("a-sys", alex.Id, "joined", at: now.AddHours(-4)) with { Type = "system" }, Msg("a-gone", alex.Id, "x", at: now.AddHours(-3)) with { IsDeleted = true },
                Msg("a2", alex.Id, "afternoon", at: now.AddHours(-2)), Msg("a-later", alex.Id, "after the span", at: now.AddMinutes(5))),
            [quiet.Id] = Saved(quiet, Msg("q1", quiet.Id, "not read: the conversation was quiet all day", at: now.AddHours(-1))),
            [gia.Id] = Saved(gia, Msg("g-saved", gia.Id, "the archive answers for Google", at: now.AddHours(-1))),
        };
        var asked = new List<string>();
        Task<HistorySnapshot?> Page(string id) { lock (asked) asked.Add(id); return Task.FromResult(pages.GetValueOrDefault(id)); }
        var archive = new Recent("google-direct:", [new(gia, Msg("g1", gia.Id, "from the archive", at: now.AddHours(-4)))]);
        var items = await new ConsoleHistory(() => [gia, alex, ivy, quiet], Page, [archive]).ReadAsync(now.AddHours(-24), now, default);
        Check(items.Select(i => i.Message.Id).SequenceEqual(["a1", "g1", "ivy-new", "a2"]));
        Check(!asked.Contains(gia.Id) && !asked.Contains(quiet.Id) && asked.Contains(alex.Id) && archive.Asked == 1);
        // A source that cannot answer leaves its conversations to their saved pages.
        items = await new ConsoleHistory(() => [gia], Page, [new Recent("google-direct:", null)]).ReadAsync(now.AddHours(-24), now, default);
        Check(items.Select(i => i.Message.Id).SequenceEqual(["g-saved"]));
        // At most the newest Limit, still oldest first.
        var busy = Saved(alex, [.. Enumerable.Range(0, ConsoleHistory.Limit + 100).Select(n => Msg("m" + n, alex.Id, "n", at: now.AddHours(-20).AddMinutes(n)))]);
        items = await new ConsoleHistory(() => [alex], _ => Task.FromResult<HistorySnapshot?>(busy), []).ReadAsync(now.AddHours(-24), now, default);
        Check(items.Count == ConsoleHistory.Limit && items[0].Message.Id == "m100" && items[^1].Message.Id == "m" + (ConsoleHistory.Limit + 99));
        Console.WriteLine("PASS Console history: a source's scope, else saved pages, else the list's newest message, within the span, oldest first");

        // Opening: nothing earlier is read. /neofetch runs as if typed, then the banner, then what the stream holds,
        // then live lines below. /history reads the last day the server holds, when asked: nothing is read or marked
        // read, an archived conversation stays out, and a message the stream holds is shown once.
        await using var env = await Env.CreateAsync();
        var sam = env.Add(Chat("messenger:sam", "Messenger", "Sam") with { LastActivity = T0.AddSeconds(2) });
        var hidden = env.Add(Chat("messenger:arch", "Messenger", "Arch") with { IsArchived = true, LastActivity = T0 });
        env.Offer(sam, Msg("s-live", sam.Id, "arrived this session", at: T0.AddSeconds(2)));
        await Until(() => env.Stream.Snapshot().Any(e => e.Message?.Id == "s-live"));
        var kept = new Dictionary<string, HistorySnapshot>
        {
            [sam.Id] = Saved(sam, Msg("s1", sam.Id, "earlier hello", at: T0.AddHours(-3)), Msg("s2", sam.Id, "my earlier reply", at: T0.AddHours(-2), outgoing: true),
                Msg("s-live", sam.Id, "arrived this session", at: T0.AddSeconds(2)), Msg("s-30h", sam.Id, "yesterday morning", at: T0.AddHours(-30))),
            [hidden.Id] = Saved(hidden, Msg("h1", hidden.Id, "archived", at: T0.AddHours(-1))),
        };
        var history = new ConsoleHistory(() => [sam, hidden], id => Task.FromResult(kept.GetValueOrDefault(id)), []);
        var session = env.Build(history);
        session.Attach();
        var bodies = Bodies(session);
        var banner = bodies.IndexOf(ConsoleSessionViewModel.Banner);
        Check(bodies.IndexOf("mlink> /neofetch") is var fetch and >= 0 && fetch < banner && bodies.FindIndex(b => b.Contains("App: Message Link", StringComparison.Ordinal)) is var app && app > fetch && app < banner &&
            Lines(session).Skip(fetch).Take(banner - fetch).All(l => l.Line.Wide));
        Check(!bodies.Any(b => b.Contains("earlier hello", StringComparison.Ordinal) || b.Contains("my earlier reply", StringComparison.Ordinal)) &&
            bodies.Count(b => b.Contains("arrived this session", StringComparison.Ordinal)) == 1 && bodies.FindIndex(b => b.Contains("arrived this session", StringComparison.Ordinal)) > banner);
        lock (Logs) Check(!Logs.Any(l => l.StartsWith("console history", StringComparison.Ordinal)));
        await session.SubmitAsync("/history");
        bodies = Bodies(session);
        var above = bodies.IndexOf("Above: the last day the server has sent this terminal.");
        Check(above > 0 && bodies.IndexOf("Sam: earlier hello") is var first and >= 0 && first < above &&
            bodies.FindIndex(b => b.Contains("my earlier reply", StringComparison.Ordinal)) is var mine and >= 0 && mine < above);
        Check(bodies.Count(b => b.Contains("arrived this session", StringComparison.Ordinal)) == 1 &&
            bodies.FindIndex(b => b.Contains("arrived this session", StringComparison.Ordinal)) > above);
        Check(!bodies.Any(b => b.Contains("archived", StringComparison.Ordinal) || b.Contains("yesterday morning", StringComparison.Ordinal)));
        Check(env.Reads.Marks.Count == 0 && env.Reads.Asks == 0 && env.Reader.Reads == 0 && env.Sender.Resolves == 0 && env.Sender.Sends == 0);
        lock (Logs) Check(Logs.Any(l => l.StartsWith("console history reason=command span_h=24 lines=3 ", StringComparison.Ordinal) && l.EndsWith(" outcome=ok", StringComparison.Ordinal)) &&
            !Logs.Any(l => l.StartsWith("console history", StringComparison.Ordinal) && l.Contains("hello", StringComparison.Ordinal)));
        // /r answers the newest writer the console shows, history included.
        session.InputChanged("/r ");
        Check(session.Prompt == "mlink:Sam>");
        session.InputChanged("");
        // /history 48 redraws with the longer span, and the stream's lines come back below it.
        await session.SubmitAsync("/history 48");
        bodies = Bodies(session);
        Check(bodies.Contains("Sam: yesterday morning") && bodies.IndexOf("Sam: yesterday morning") < bodies.IndexOf("Sam: earlier hello") &&
            bodies.Contains("Above: the last 48 hours the server has sent this terminal.") &&
            bodies.Count(b => b.Contains("arrived this session", StringComparison.Ordinal)) == 1 && env.Sender.Sends == 0);
        Console.WriteLine("PASS Console history: the console opens with /neofetch and reads nothing earlier; /history reads what the host holds only, /history N a longer span");

        // History slower than its budget is given up on, and says so.
        await using var slow = await Env.CreateAsync();
        var stuck = new ConsoleHistory(() => [], _ => Task.FromResult<HistorySnapshot?>(null), [new Recent("google-direct:", null, hang: true)]);
        var slowSession = slow.Build(stuck);
        slowSession.Attach();
        var waiting = slowSession.SubmitAsync("/history");
        // Fixed: the command waits on a read that never answers, and nothing signals that it has started waiting.
        await Task.Delay(50);
        Check(!waiting.IsCompleted);
        slow.Clock.Advance(ConsoleSessionViewModel.CommandHistoryBudget);
        await Within(waiting);
        Check(Bodies(slowSession).Last() == "Reading the last day took too long. Try a shorter span, such as /history 24.");
        lock (Logs) Check(Logs.Any(l => l.StartsWith("console history reason=command", StringComparison.Ordinal) && l.EndsWith(" outcome=timeout", StringComparison.Ordinal)));
        Console.WriteLine("PASS Console history: a read slower than its budget is given up on and says so");
    }

    // A service's own answer for its scope; null answers with a failure, as a source that is not ready does.
    private sealed class Recent(string scope, ConsoleHistoryItem[]? items, bool hang = false) : IRecentMessages
    {
        public int Asked;
        public string Scope => scope;
        public async Task<IReadOnlyList<ConsoleHistoryItem>> RecentAsync(DateTimeOffset since, DateTimeOffset until, int limit, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Asked);
            if (hang) await Task.Delay(Timeout.Infinite, cancellationToken);
            return items ?? throw new InvalidOperationException("not ready");
        }
    }

    private static List<ConsoleLineViewModel> Lines(ConsoleSessionViewModel session)
    {
        while (true)
        {
            try { return [.. session.Lines]; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        }
    }
    private static List<string> Bodies(ConsoleSessionViewModel session) => [.. Lines(session).Select(l => l.Line.Body)];

    private static ChatSummary Chat(string id, string network, string title, bool group = false) =>
        new(id, "account:" + network, title, network, group ? "group" : "single", T0, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown,
            group ? [new("me", "Me", IsSelf: true), new("sam", "Sam"), new("ann", "Ann")] : [new("me", "Me", IsSelf: true), new("them", title)],
            group ? 3 : 2);

    private static ChatMessage Msg(string id, string chatId, string? text, string sender = "them", DateTimeOffset? at = null, bool outgoing = false) =>
        new(id, chatId, outgoing ? "me" : sender, null, at ?? T0.AddSeconds(1), id, text, "text", outgoing, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()));

    private static ActivityEntry E(ActivityKind kind, string chatId, string title, bool group = false, string? sender = null, bool outgoing = false,
        ChatMessage? message = null, string? detail = null, string network = "Messenger", ActivitySource source = ActivitySource.Peek) =>
        new(1, kind, message?.Timestamp ?? T0, chatId, chatId, network, "account", title, group, sender ?? title, outgoing, message, detail,
            false, false, false, source);

    private static ActivityEntry Conn(ActivityKind kind, string network) =>
        new(1, kind, T0, null, null, network, null, null, false, null, false, null, null, false, false, false, ActivitySource.State);

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Chat console assertion failed at ChatConsoleChecks.cs:{line}");
    }

    // Everything a session needs, all of it offline: a real stream and outbox over fakes that count.
    private sealed class Env : IAsyncDisposable
    {
        public readonly Store Store = new();
        public readonly PrivateState State;
        public readonly MergedConversations Merges;
        public readonly PeekFake Peek = new();
        public readonly Tokens Tokens = new();
        public readonly InstantClock StreamClock = new(T0);
        public readonly ManualClock Clock = new(T0.AddHours(1));
        public readonly FakeSender Sender = new();
        public readonly ThrowingReader Reader = new();
        public readonly Reads Reads = new();
        public readonly FakeHost Host = new();
        public readonly TestConsolePreferences Preferences = new();
        public readonly FakeReplies Replies = new();
        public readonly FakeSearch Search = new();
        public readonly ActivityStream Stream;
        public readonly Outbox Outbox;
        public readonly ChatListViewModel Chats;
        public readonly ConversationTargets Targets;
        public readonly ExplicitRead Explicit;
        public readonly ConsoleSender ConsoleSender;
        public ConsoleSessionViewModel? Session;
        private readonly List<ChatSummary> list = [];
        private IReadOnlyList<ChatSummary> snapshot = [];
        private readonly CancellationTokenSource stop = new();
        private readonly Task worker;

        private Env(bool mergesOnClock)
        {
            State = new PrivateState(Store, Tokens);
            // On the session's clock when a check moves time past a timed mute; else the system's.
            Merges = new MergedConversations(State, clock: mergesOnClock ? Clock : null);
            // Launched a moment ago and connected everywhere now, inside the start-up quiet: no connection line, and
            // everything from here on arrives live rather than as backfill.
            Stream = new ActivityStream(Peek, Tokens, Merges, null, StreamClock, launchedAt: T0.AddSeconds(-1));
            Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.Connected)], true, new Dictionary<string, ChatSummary>()));
            // Retain the synthetic UI context: the callback promises to append on that thread too.
            worker = Stream.RunAsync(action => { action(); return Task.CompletedTask; }, stop.Token);
            Outbox = new Outbox(Sender, followUpDelays: [TimeSpan.FromMinutes(10)]);
            Chats = new ChatListViewModel(new InboxState(Reader, State, Merges), merges: Merges);
            Targets = new ConversationTargets(() => snapshot, Merges);
            Explicit = new ExplicitRead(Reads, Chats.Inbox, Merges);
            ConsoleSender = new ConsoleSender(Sender, Outbox, Targets, Merges, Clock, Log, Replies);
        }

        public static async Task<Env> CreateAsync(bool mergesOnClock = false)
        {
            var env = new Env(mergesOnClock);
            await env.Merges.EnsureLoadedAsync();
            return env;
        }

        private static void Log(string line) { lock (Logs) Logs.Add(line); }

        public ChatSummary Add(ChatSummary chat)
        {
            list.Add(chat);
            snapshot = [.. list];
            Merges.Observe(snapshot);
            return chat;
        }

        // A row as the list has it now, in place of its earlier copy.
        public ChatSummary Replace(ChatSummary chat)
        {
            list[list.FindIndex(c => c.Id == chat.Id)] = chat;
            snapshot = [.. list];
            Merges.Observe(snapshot);
            return chat;
        }

        // A session with the console's history, not yet attached: the check attaches it as the window does.
        public ConsoleSessionViewModel Build(ConsoleHistory history)
        {
            snapshot = [.. list];
            Session = new ConsoleSessionViewModel(Stream, Targets, Explicit, ConsoleSender, Search, Merges, Host, Preferences, Clock, Log, history);
            return Session;
        }

        public ConsoleSessionViewModel Start()
        {
            snapshot = [.. list];
            Session = new ConsoleSessionViewModel(Stream, Targets, Explicit, ConsoleSender, Search, Merges, Host, Preferences, Clock, Log);
            Session.Attach();
            return Session;
        }

        public void Offer(ChatSummary chat, ChatMessage message)
        {
            Peek.Put(message);
            Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.MessageChanged, chat.Id, [message.Id], true, T0)], false,
                new Dictionary<string, ChatSummary> { [chat.Id] = chat }));
        }

        public async Task ArriveAsync(ChatSummary chat, ChatMessage message)
        {
            Offer(chat, message);
            await Until(() => Lines(Session!).Any(l => l.Line.MessageId == message.Id));
        }

        public async ValueTask DisposeAsync()
        {
            Session?.Dispose();
            ConsoleSender.Dispose();
            stop.Cancel();
            await worker;
            stop.Dispose();
            Outbox.Dispose();
            Chats.Dispose();
        }
    }

    // Memory by dictionary; a peek never reaches a provider.
    private sealed class PeekFake : IMessagePeek
    {
        private readonly Dictionary<string, ChatMessage> messages = new(StringComparer.Ordinal);
        public void Put(ChatMessage message) { lock (messages) messages[message.Id] = message; }
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            lock (messages) return ValueTask.FromResult(messages.TryGetValue(messageId, out var found) && found.ChatId == chatId ? found : null);
        }
    }

    // Counts every submission and permission; ResolveMessageAsync throws and counts.
    private sealed class FakeSender : IMessageSender
    {
        public int Sends, Permissions, Resolves;
        public readonly List<string> SentTo = [];
        public Func<string, SendPermission> Permission { get; set; } = _ => new SendPermission(true, $"");
        public Func<string, Task<SendReceipt>> Next { get; set; } = chatId => Task.FromResult(new SendReceipt(chatId, "pending"));
        // A permission check that has not answered yet, as Google's does while it asks the helper.
        public Func<string, Task>? Hold { get; set; }
        public async Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Permissions);
            if (Hold is { } hold) await hold(chatId);
            return Permission(chatId);
        }
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Sends);
            lock (SentTo) SentTo.Add(chatId);
            return Next(chatId);
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Resolves); throw new InvalidOperationException("Resolve must not be reached from the console."); }
    }

    private sealed class ThrowingReader : IChatReader
    {
        public int Reads;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Reads); throw new InvalidOperationException("must not be read"); }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Reads); throw new InvalidOperationException("must not be read"); }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Reads); throw new InvalidOperationException("must not be read"); }
    }

    private sealed class Reads : IReadStateWriter
    {
        public readonly List<(string Chat, string Message)> Marks = [];
        public int Asks;
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) { Asks++; return Task.FromResult(true); }
        // Holds each marker until it completes, as a slow service does.
        public Task? Hold;
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Marks.Add((chatId, messageId)); return Hold ?? Task.CompletedTask; }
    }

    private sealed class FakeHost : IConsoleHost
    {
        public ConsoleSystemStatus SystemStatus { get; set; } = new("test", []);
        public readonly List<(string Chat, bool Muted)> Mutes = [];
        // What the next mute throws, as the terminal's does when its preference is not saved.
        public Exception? MuteFails;
        public Task SetMutedAsync(ChatSummary chat, bool muted)
        {
            if (MuteFails is { } failure) { MuteFails = null; return Task.FromException(failure); }
            Mutes.Add((chat.Id, muted));
            return Task.CompletedTask;
        }
        public string? Copied;
        public void Copy(string text) => Copied = text;
        public readonly Dictionary<string, HistorySnapshot> Saved = new(StringComparer.Ordinal);
        public int SavedReads;
        public Task<HistorySnapshot?> SavedHistoryAsync(string chatId) { SavedReads++; return Task.FromResult(Saved.GetValueOrDefault(chatId)); }
        public IReadOnlyList<string> LogSources { get; set; } = [];
        public Task<ConsoleLogRead> ReadLogAsync(string source, long from, CancellationToken cancellationToken = default) =>
            Task.FromResult(from == 0 ? new ConsoleLogRead(["10:00:00.000 helper started name=messenger", "10:00:01.000 send failed error=Refused"], 100, true) : new ConsoleLogRead([], from, false));
        public IReadOnlyList<ConsoleCheck> Checks() => [new(ConsoleCheckLevel.Ok, "Message Link", "test"), new(ConsoleCheckLevel.Fail, "Instagram", "offline")];

        // Conversation and message actions: every call recorded with its ids, answered with Next.
        public readonly List<(string Action, string Chat, string? Message, string? Detail)> Acts = [];
        public ConsoleActionResult Next { get; set; } = ConsoleActionResult.Done;
        public int OptionAsks;
        // What the message menu offers; per message when OptionsFor is set (null: the server can't say).
        public MessageActionOptions? Options { get; set; } = new(true, ["👍", "❤️", "😂"], [], CanEdit: true, CanDeleteForMe: true, CanDeleteForEveryone: true);
        public Func<ChatMessage, MessageActionOptions?>? OptionsFor { get; set; }
        public IReadOnlyList<string> Labels { get; set; } = ["Family", "Work"];
        private Task<ConsoleActionResult> Did(string action, string chat, string? message = null, string? detail = null)
        {
            lock (Acts) Acts.Add((action, chat, message, detail));
            return Task.FromResult(Next);
        }
        public Task<ConsoleActionResult> SetArchivedAsync(ChatSummary chat, bool archived) => Did(archived ? "archive" : "unarchive", chat.Id);
        public Task<ConsoleActionResult> SetPinnedAsync(ChatSummary chat, bool pinned) => Did(pinned ? "pin" : "unpin", chat.Id);
        public Task<ConsoleActionResult> MarkUnreadAsync(ChatSummary chat) => Did("unread", chat.Id);
        public Task<ConsoleActionResult> DeleteChatAsync(ChatSummary chat) => Did("delete_chat", chat.Id);
        public Task<ConsoleActionResult> SetSpamAsync(ChatSummary chat, bool spam) => Did(spam ? "block" : "notspam", chat.Id);
        public Task<ConsoleActionResult> SnoozeAsync(ChatSummary chat, DateTimeOffset? until) => Did("snooze", chat.Id, null, until?.ToString("O"));
        public IReadOnlyList<string> LabelNames => Labels;
        public bool LabelsAvailable { get; set; } = true;
        public Task<ConsoleActionResult> SetLabelAsync(ChatSummary chat, string label, bool on) => Did(on ? "label" : "unlabel", chat.Id, null, label);
        public Task<ConsoleMessageMenu?> MessageMenuAsync(ChatMessage message)
        {
            Interlocked.Increment(ref OptionAsks);
            return Task.FromResult((OptionsFor is { } options ? options(message) : Options) is { } offered ? new ConsoleMessageMenu(message, offered, new ProfileEpochs(_ => Task.FromResult<string?>("profile")).Current) : null);
        }
        public Task<ConsoleActionResult> ReactAsync(ConsoleMessageMenu menu, string reaction, bool remove) => Did(remove ? "unreact" : "react", menu.Message.ChatId, menu.Message.Id, reaction);
        public Task<ConsoleActionResult> EditAsync(ConsoleMessageMenu menu, string text) => Did("edit", menu.Message.ChatId, menu.Message.Id, text);
        public Task<ConsoleActionResult> DeleteMessageAsync(ConsoleMessageMenu menu, bool everyone) => Did(everyone ? "delete_everyone" : "delete_me", menu.Message.ChatId, menu.Message.Id);
        public Task<ConsoleActionResult> SaveMessageAsync(ChatSummary chat, ChatMessage message) => Did("save", chat.Id, message.Id);
        public Task<ConsoleActionResult> RemindAsync(ChatSummary chat, ChatMessage message, DateTimeOffset at) => Did("remind", chat.Id, message.Id, at.ToString("O"));

        // Hermes: every call recorded, answered with NextRepeat.
        public bool KeepsRepeats { get; set; }
        public readonly List<RepeatingSend> Repeats = [];
        public readonly List<(string Action, string Detail)> HermesCalls = [];
        public ConsoleRepeatResult NextRepeat { get; set; } = new(ConsoleActionOutcome.Done, null, T0.AddDays(1));
        public Task<ConsoleActionResult> NewHermesConversationAsync(string chatId)
        {
            lock (HermesCalls) HermesCalls.Add(("new", chatId));
            return Task.FromResult(Next);
        }
        public ConsoleApprovalResult NextApproval { get; set; } = new(ConsoleActionOutcome.Done, AgentApprovalStates.Approved);
        public Task<ConsoleApprovalResult> AnswerHermesApprovalAsync(string chatId, string messageId, bool approve)
        {
            lock (HermesCalls) HermesCalls.Add((approve ? "approve" : "deny", chatId + "|" + messageId));
            return Task.FromResult(NextApproval);
        }
        public Task<IReadOnlyList<RepeatingSend>> RepeatsAsync(string chatId) => Task.FromResult<IReadOnlyList<RepeatingSend>>([.. Repeats]);
        public Task<ConsoleRepeatResult> CreateRepeatAsync(string chatId, string text, int days, int minute)
        {
            lock (HermesCalls) HermesCalls.Add(("create", $"{chatId}|{text}|{days}|{minute}"));
            return Task.FromResult(NextRepeat);
        }
        public Task<ConsoleRepeatResult> CancelRepeatAsync(string id)
        {
            lock (HermesCalls) HermesCalls.Add(("cancel", id));
            return Task.FromResult(NextRepeat);
        }
    }

    // The provider's reply operation, counted: a quoted reply reaches it once.
    private sealed class FakeReplies : IMessageActions
    {
        public readonly List<(string Chat, string Message, string Text)> Replies = [];
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The console asks the host for options, never the provider.");
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default)
        {
            lock (Replies) Replies.Add((chatId, messageId, text));
            return Task.FromResult(new SendReceipt(chatId, "pending-reply"));
        }
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Reactions go through the host.");
    }

    private sealed class FakeSearch : ISearchBackend
    {
        public int Calls;
        public SearchRequest? Last;
        public IReadOnlyList<SearchHit> Hits = [];
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
        {
            Calls++; Last = request;
            return Task.FromResult(new Page<SearchHit>(Hits, false, null, null));
        }
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("console-profile");
    }

    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (values) values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))]); }
    }

    // Now is set by hand; every timer fires at once, so the stream's waits cost nothing.
    private sealed class InstantClock(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks;
        public DateTimeOffset Now
        {
            get => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref ticks, value.UtcTicks);
        }
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    // Time moves only when a check advances it; a timer fires when its moment is passed.
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset now = start;
        private readonly List<Timer> timers = [];
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by)
        {
            Timer[] due;
            lock (gate)
            {
                now += by;
                due = [.. timers.Where(t => t.Due <= now)];
                foreach (var timer in due) timers.Remove(timer);
            }
            foreach (var timer in due) timer.Fire();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; private set; }
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    clock.timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = clock.now + dueTime;
                    clock.timers.Add(this);
                }
                return true;
            }
            public void Dispose() { lock (clock.gate) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}

/// <summary>The console's preferences in memory, for the console checks.</summary>
internal sealed class TestConsolePreferences : IConsolePreferences
{
    public Dictionary<string, string> SavedAliases = new(StringComparer.OrdinalIgnoreCase);
    public ConsoleVerbosity Verbosity { get; set; } = ConsoleVerbosity.Normal;
    public string Theme { get; set; } = ConsoleThemes.Default;
    public DateTimeOffset? LastOpened { get; set; }
    public IReadOnlyDictionary<string, string> Aliases => SavedAliases;
    public Task SaveAliasesAsync(IReadOnlyDictionary<string, string> aliases) { SavedAliases = new(aliases, StringComparer.OrdinalIgnoreCase); return Task.CompletedTask; }
    public List<string> Inputs { get; } = [];
}
