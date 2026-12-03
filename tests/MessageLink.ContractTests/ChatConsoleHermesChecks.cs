using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Hermes threads in the console (protocol 31): /new and /repeat read and refused, the thread's own lines (notes, the
// Scheduled label, a reply that streams in), what Hermes is doing as the typing line, and the actions a Hermes thread
// has none of refused before anything is asked. Every Hermes call is the fake server's, recorded; nothing reaches a
// real Hermes or a real server.
internal static partial class ChatConsoleChecks
{
    private const string HermesChat = "hermes:default";

    private static void HermesParsing()
    {
        static ConsoleCommand P(string s) => ConsoleCommandParser.Parse(s);
        HermesCheck(P("/new") is ConsoleCommand.Act { Verb: "new", Ref: null } && P("/NEW") is ConsoleCommand.Act { Verb: "new" } && P("/new chat") is ConsoleCommand.Invalid { Command: "new" });
        HermesCheck(P("/repeat") is ConsoleCommand.Act { Verb: "repeat", Ref: null, Rest: "" } &&
            P("/repeat weekdays 7:00 Morning brief") is ConsoleCommand.Act { Verb: "repeat", Rest: "weekdays 7:00 Morning brief" } &&
            P("/repeats cancel 2") is ConsoleCommand.Act { Verb: "repeat", Rest: "cancel 2" });
        HermesCheck(ConsoleCatalog.Find("new") is { Acts: true, Sends: false, Category: "talk" } && ConsoleCatalog.Find("repeat") is { Acts: true, Sends: false });
        HermesCheck(ConversationTargets.ServiceOf("@hermes") == "Hermes" && ConsoleSender.ServiceWord("Hermes") == "hermes" && P("/w Hermes@hermes hi") is ConsoleCommand.Whisper { Name: "Hermes", Service: "hermes", Text: "hi" });
        HermesCheck(ServiceScopes.Name(HermesChat) == "Hermes" && ServiceScopes.Scope(HermesChat + ":0123456789abcdef") == "hermes:");

        static RepeatRequest R(string s) => RepeatRequest.Parse(s);
        HermesCheck(R("") is RepeatRequest.List && R("  list ") is RepeatRequest.List);
        HermesCheck(R("cancel 2") is RepeatRequest.Cancel { Number: 2 } && R("CANCEL 12") is RepeatRequest.Cancel { Number: 12 } &&
            R("cancel") is RepeatRequest.Invalid && R("cancel two") is RepeatRequest.Invalid && R("cancel 0") is RepeatRequest.Invalid);
        HermesCheck(R("weekdays 7:00 Morning brief") is RepeatRequest.Create { Days: RepeatRule.Weekdays, Minute: 420, Text: "Morning brief" });
        HermesCheck(R("every day 19:30 Plan  the day") is RepeatRequest.Create { Days: RepeatRule.Everyday, Minute: 1170, Text: "Plan  the day" });
        HermesCheck(R("daily 7 am Brief") is RepeatRequest.Create { Days: RepeatRule.Everyday, Minute: 420, Text: "Brief" } &&
            R("Everyday 12am x") is RepeatRequest.Create { Minute: 0 } && R("weekends 12pm x") is RepeatRequest.Create { Days: RepeatRule.Weekends, Minute: 720 });
        HermesCheck(R("mon,wed,fri 6:30pm Plan tomorrow") is RepeatRequest.Create { Days: 0b010_1010, Minute: 18 * 60 + 30, Text: "Plan tomorrow" } &&
            R("Tuesday,thurs 08:05 x") is RepeatRequest.Create { Days: 0b001_0100, Minute: 485 });
        // A bare number isn't a time, and neither is 25:00 or 13pm; days must be ones the parser knows; the prompt is
        // needed, up to the server's limit.
        HermesCheck(R("weekdays 7 Brief") is RepeatRequest.Invalid { Message: var bare } && bare.StartsWith("“7” isn't a time", StringComparison.Ordinal));
        HermesCheck(R("weekdays 25:00 x") is RepeatRequest.Invalid && R("weekdays 13pm x") is RepeatRequest.Invalid && R("weekdays 7:60 x") is RepeatRequest.Invalid);
        HermesCheck(R("someday 7:00 x") is RepeatRequest.Invalid { Message: RepeatRequest.Usage } && R("mon,funday 7:00 x") is RepeatRequest.Invalid { Message: RepeatRequest.Usage });
        HermesCheck(R("weekdays 7:00") is RepeatRequest.Invalid { Message: var empty } && empty.StartsWith("Type what to ask", StringComparison.Ordinal));
        HermesCheck(R("weekdays 7:00 " + new string('x', RepeatRequest.MaxText)) is RepeatRequest.Create && R("weekdays 7:00 " + new string('x', RepeatRequest.MaxText + 1)) is RepeatRequest.Invalid);
        HermesCheck(RepeatRequest.When(RepeatRule.Weekdays, 420) == "Weekdays at " + DateTime.MinValue.AddMinutes(420).ToString("t", System.Globalization.CultureInfo.CurrentCulture));
        Console.WriteLine("PASS Console Hermes parsing: /new alone, /repeat list, cancel N and days time text (daily, weekdays, weekends, mon,wed,fri; 7:00, 19:30, 7am, 7 am), bad times and days refused, @hermes");
    }

    private static void HermesLines()
    {
        var f = new ConsoleLineFormatter(null, TimeZoneInfo.Utc);
        ConsoleLine L(ActivityEntry entry) => f.Line(entry, 1, false)!;
        var note = HermesMsg("hermes:default:00000000000000a1", "Hermes isn't reachable.", type: "system");
        var scheduled = HermesMsg("hermes:default:00000000000000a2", "Morning brief", type: "scheduled", outgoing: true);
        var reply = HermesMsg("hermes:default:00000000000000a3", "Good morning.");
        HermesCheck(L(E(ActivityKind.Message, HermesChat, "Hermes", message: note, network: "Hermes")) is { Kind: ConsoleLineKind.Event, ServiceTag: "Hermes", Body: "· Hermes isn't reachable." } line &&
            line.Spoken.EndsWith("Hermes, Hermes isn't reachable.", StringComparison.Ordinal));
        HermesCheck(L(E(ActivityKind.Message, HermesChat, "Hermes", outgoing: true, message: scheduled, network: "Hermes")) is { Kind: ConsoleLineKind.Event, Body: "· Scheduled: Morning brief" });
        HermesCheck(L(E(ActivityKind.Message, HermesChat, "Hermes", message: reply, network: "Hermes")) is { Kind: ConsoleLineKind.Incoming, Body: "Hermes: Good morning." });
        HermesCheck(L(E(ActivityKind.Typing, HermesChat, "Hermes", network: "Hermes")).Body == "· Hermes is working…");
        // The same types on another service are not Hermes's lines.
        HermesCheck(ConsoleLineFormatter.HermesNote(E(ActivityKind.Message, "messenger:alex", "Alex", message: Msg("x1", "messenger:alex", "note") with { Type = "scheduled" })) is null);
        HermesCheck(ConsoleLineFormatter.Tag("Hermes") == "Hermes" && ConsoleLineFormatter.Provider("Hermes") == "hermes");

        var clock = new ManualClock(T0);
        var typing = new ConsoleTyping(clock);
        HermesCheck(typing.Update(new TypingUpdate(HermesChat, [new(HermesChat + ":agent", "Hermes", T0.AddMinutes(2), "Using terminal: date -u")])) &&
            typing.Text == "Hermes: Using terminal: date -u · Hermes");
        HermesCheck(typing.Update(new TypingUpdate(HermesChat, [new(HermesChat + ":agent", "Hermes", T0.AddMinutes(2))])) && typing.Text == "Hermes is working… · Hermes");
        typing.Update(new TypingUpdate(HermesChat, []));
        HermesCheck(typing.Text is null && typing.Update(new TypingUpdate("messenger:alex", [new("a", "Alex", T0.AddSeconds(5))])) && typing.Text == "Alex is typing… · Messenger");
        Console.WriteLine("PASS Console Hermes lines: a note as a dim line, a repeat's prompt as \"Scheduled: text\", replies as Hermes's, and its status as the typing line (\"working\" without one)");
    }

    private static async Task HermesSessionAsync()
    {
        await using var env = await Env.CreateAsync();
        var hermes = env.Add(Chat(HermesChat, "Hermes", "Hermes"));
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex"));
        var session = env.Start();

        // Nothing selected, or someone else: /new and /repeat say where they work and ask nothing.
        await session.SubmitAsync("/new");
        HermesCheck(Bodies(session).Last() == "/new works in a Hermes conversation, and no one is selected. Use /to Hermes first.");
        await session.SubmitAsync("/to Alex");
        await session.SubmitAsync("/new");
        HermesCheck(Bodies(session).Last() == "/new works only in a Hermes conversation, and Alex isn't one.");
        await session.SubmitAsync("/repeat weekdays 7:00 Morning brief");
        HermesCheck(Bodies(session).Last() == "/repeat works only in a Hermes conversation, and Alex isn't one.");
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls.Count == 0);

        await session.SubmitAsync("/to Hermes");
        HermesCheck(session.Target?.SourceChatId == HermesChat && session.Prompt == "mlink:Hermes>");
        await session.SubmitAsync("/new");
        HermesCheck(Bodies(session).Last().StartsWith("Started a new conversation with Hermes.", StringComparison.Ordinal));
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls.SequenceEqual([("new", HermesChat)]));

        // A server that keeps no repeats (an app, or an older server) offers none.
        await session.SubmitAsync("/repeat");
        HermesCheck(Bodies(session).Last() == "Repeats are kept by Message Link Server, and this one doesn't keep them.");
        env.Host.KeepsRepeats = true;
        await session.SubmitAsync("/repeat");
        HermesCheck(Bodies(session).Last().StartsWith("No repeats in Hermes.", StringComparison.Ordinal));
        await session.SubmitAsync("/repeat weekdays 7 Morning brief");
        HermesCheck(Bodies(session).Last().StartsWith("“7” isn't a time", StringComparison.Ordinal));
        await session.SubmitAsync("/repeat weekdays 7:00 Morning brief");
        HermesCheck(Bodies(session).Last().StartsWith("Hermes will be asked “Morning brief” Weekdays at ", StringComparison.Ordinal) && Bodies(session).Last().Contains("the server's time. Next: ", StringComparison.Ordinal));
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls[^1] == ("create", $"{HermesChat}|Morning brief|{RepeatRule.Weekdays}|420"));
        // The server's refusal is said in its words; nothing is retried.
        env.Host.NextRepeat = new(ConsoleActionOutcome.Refused, "You have 20 repeats, the most the server keeps.");
        await session.SubmitAsync("/repeat daily 6:00 One more");
        HermesCheck(Bodies(session).Last() == "You have 20 repeats, the most the server keeps.");
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls.Count(c => c.Action == "create") == 2);
        env.Host.NextRepeat = new(ConsoleActionOutcome.Done);

        env.Host.Repeats.Add(new("r2", HermesChat, "Plan tomorrow", 0b010_1010, 18 * 60 + 30, T0.AddMinutes(2), T0.AddHours(30), T0.AddHours(-1), "sent"));
        env.Host.Repeats.Add(new("r1", HermesChat, "Morning brief", RepeatRule.Weekdays, 420, T0.AddMinutes(1), T0.AddHours(20)));
        env.Host.Repeats.Add(new("r9", "hermes:other", "Not this one", RepeatRule.Everyday, 60, T0, T0.AddHours(1)));
        await session.SubmitAsync("/repeat");
        var listed = Bodies(session);
        HermesCheck(listed.Any(b => b.StartsWith("Repeats in Hermes", StringComparison.Ordinal)) &&
            listed.Any(b => b.StartsWith("1  Weekdays at ", StringComparison.Ordinal) && b.Contains("“Morning brief”", StringComparison.Ordinal)) &&
            listed.Any(b => b.StartsWith("2  ", StringComparison.Ordinal) && b.Contains("“Plan tomorrow”", StringComparison.Ordinal) && b.EndsWith("· last sent", StringComparison.Ordinal)) &&
            !listed.Any(b => b.Contains("Not this one", StringComparison.Ordinal)));
        await session.SubmitAsync("/repeat cancel 3");
        HermesCheck(Bodies(session).Last() == "There's no repeat 3. /repeat lists 1 to 2.");
        await session.SubmitAsync("/repeat cancel 2");
        HermesCheck(Bodies(session).Last().StartsWith("Stopped asking “Plan tomorrow”", StringComparison.Ordinal));
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls[^1] == ("cancel", "r2"));
        // They change things, so they run only typed on a line of their own.
        await session.SubmitAsync("/repeat | grep brief");
        HermesCheck(Bodies(session).Last().StartsWith("/repeat changes a conversation or a message", StringComparison.Ordinal));

        // Plain text goes to Hermes like any conversation.
        await session.SubmitAsync("What's on today?");
        HermesCheck(env.Sender.SentTo.Last() == HermesChat);

        // What a Hermes thread has none of is refused here, before the menu or the server is asked.
        await env.ArriveAsync(hermes, HermesMsg("hermes:default:00000000000000b1", "Good morning.", at: T0.AddSeconds(3)));
        await session.SubmitAsync("/msgs Hermes");
        var asks = env.Host.OptionAsks;
        foreach (var (line, said) in new[]
        {
            ("/react m1 👍", "Hermes conversations don't take reactions."), ("/like m1", "Hermes conversations don't take reactions."),
            ("/edit m1 better", "Messages in a Hermes conversation can't be edited."), ("/unsend m1", "Messages in a Hermes conversation can't be removed."),
            ("/delete m1", "Messages in a Hermes conversation can't be removed."),
            ("/reply m1 thanks", "Hermes conversations don't take replies to a message. Type your message instead."),
            ("/archive Hermes", "Hermes conversations can't be archived."), ("/delete Hermes", "Hermes conversations can't be deleted."),
        })
        {
            await session.SubmitAsync(line);
            HermesCheck(Bodies(session).Last() == said, line);
        }
        HermesCheck(env.Host.OptionAsks == asks && env.Replies.Replies.Count == 0);
        lock (env.Host.Acts) HermesCheck(env.Host.Acts.Count == 0);
        // Local conveniences stay.
        await session.SubmitAsync("/pin Hermes");
        lock (env.Host.Acts) HermesCheck(env.Host.Acts.SequenceEqual([("pin", HermesChat, (string?)null, (string?)null)]));
        HermesCheck(alex.Id == "messenger:alex");
        Console.WriteLine("PASS Console Hermes: /new and /repeat only in the Hermes conversation the prompt shows and only where the host keeps repeats; list, create, cancel N, the server's refusal said; reply, react, edit, remove, archive and delete refused before anything is asked");
    }

    // A command Hermes holds for approval (protocol 32): its line says what it wants to run, /approve and /deny answer
    // the one waiting in the conversation the prompt shows, number one of several, and say how the request stands
    // after; nothing is asked where nothing waits.
    private static async Task HermesApprovalsAsync()
    {
        static ChatMessage Held(string id, string command, string state, DateTimeOffset? at = null) =>
            HermesMsg(id, "Hermes needs your approval to run a command.", type: "approval", at: at) with
            { Approval = new(command, "recursive delete", state, DateTimeOffset.UtcNow.AddHours(1)) };
        var f = new ConsoleLineFormatter(null, TimeZoneInfo.Utc);
        var first = Held("hermes:default:00000000000000c1", "rm -rf /tmp/one", AgentApprovalStates.Pending);
        HermesCheck(f.Line(E(ActivityKind.Message, HermesChat, "Hermes", message: first, network: "Hermes"), 1, false) is
            { Kind: ConsoleLineKind.Incoming, Body: "Hermes: wants to run: rm -rf /tmp/one · Reason: recursive delete · /approve or /deny" });
        HermesCheck(ConsoleLineFormatter.Words(first with { Approval = first.Approval! with { State = AgentApprovalStates.Denied, Advised = true } })
            == "wants to run: rm -rf /tmp/one · Reason: recursive delete · " + AgentApprovals.AdvisedText + " · Denied. Hermes didn't run it.");
        HermesCheck(ConsoleCommandParser.Parse("/approve") is ConsoleCommand.Act { Verb: "approve", Rest: "" } && ConsoleCommandParser.Parse("/deny 2") is ConsoleCommand.Act { Verb: "deny", Rest: "2" });
        HermesCheck(ConsoleCatalog.Find("approve") is { Acts: true, Sends: false, Category: "talk" } && ConsoleCatalog.Find("deny") is { Acts: true, Sends: false });

        await using var env = await Env.CreateAsync();
        var hermes = env.Add(Chat(HermesChat, "Hermes", "Hermes"));
        var session = env.Start();
        await session.SubmitAsync("/approve");
        HermesCheck(Bodies(session).Last() == "/approve works in a Hermes conversation, and no one is selected. Use /to Hermes first.");
        await session.SubmitAsync("/to Hermes");
        var done = Held("hermes:default:00000000000000c0", "ls", AgentApprovalStates.Approved, T0);
        env.Host.Saved[HermesChat] = new(hermes, [done], null, false, new HashSet<string>());
        await session.SubmitAsync("/approve");
        HermesCheck(Bodies(session).Last() == "Nothing in Hermes is waiting for your approval.");
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls.Count == 0, "nothing asked where nothing waits");

        await env.ArriveAsync(hermes, first);
        env.Host.Saved[HermesChat] = new(hermes, [done, first], null, false, new HashSet<string>());
        await session.SubmitAsync("/approve");
        HermesCheck(Bodies(session).Last() == "Approved. Hermes runs it once.");
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls[^1] == ("approve", HermesChat + "|" + first.Id));

        var second = Held("hermes:default:00000000000000c2", "rm -rf /tmp/two", AgentApprovalStates.Unknown, T0.AddSeconds(2));
        env.Host.Saved[HermesChat] = new(hermes, [done, first, second], null, false, new HashSet<string>());
        await session.SubmitAsync("/deny 2");
        HermesCheck(Bodies(session).Last() == "/deny alone lists the requests waiting in Hermes, numbered; then /deny N answers one.", "a number means the last list's");
        await session.SubmitAsync("/deny");
        var listed = Bodies(session);
        HermesCheck(listed.Any(b => b == "2 requests wait in Hermes") && listed.Any(b => b == "1  rm -rf /tmp/one") && listed.Any(b => b == "2  rm -rf /tmp/two")
            && listed.Last() == "/deny 1 answers the first.");
        await session.SubmitAsync("/deny 3");
        HermesCheck(Bodies(session).Last() == "There's no request 3. The last list had 1 to 2.");
        env.Host.NextApproval = new(ConsoleActionOutcome.Done, AgentApprovalStates.Denied);
        await session.SubmitAsync("/deny 2");
        HermesCheck(Bodies(session).Last() == "Denied. Hermes won't run it.");
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls[^1] == ("deny", HermesChat + "|" + second.Id));
        env.Host.NextApproval = new(ConsoleActionOutcome.Done, AgentApprovalStates.Closed);
        await session.SubmitAsync("/approve 1");
        HermesCheck(Bodies(session).Last() == "Hermes was no longer waiting for an answer.");
        env.Host.NextApproval = new(ConsoleActionOutcome.Unknown);
        await session.SubmitAsync("/approve 1");
        HermesCheck(Bodies(session).Last().StartsWith("The outcome is unknown.", StringComparison.Ordinal));
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls.Count == 4, "each answer asked once");
        // Request 1 answered elsewhere: /approve 1 still means it, and says so, never what is now first.
        env.Host.Saved[HermesChat] = new(hermes, [done, first with { Approval = first.Approval! with { State = AgentApprovalStates.Approved } }, second], null, false, new HashSet<string>());
        await session.SubmitAsync("/approve 1");
        HermesCheck(Bodies(session).Last() == "Request 1 is no longer waiting. /approve lists the ones that are.");
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls.Count == 4, "the second request wasn't answered in its place");
        // A command cut short is only denied.
        var cut = Held("hermes:default:00000000000000c3", "rm -rf /tmp/three", AgentApprovalStates.Pending, T0.AddSeconds(3)) is var c ? c with { Approval = c.Approval! with { Cut = true } } : null!;
        env.Host.Saved[HermesChat] = new(hermes, [done, first with { Approval = first.Approval! with { State = AgentApprovalStates.Approved } }, cut], null, false, new HashSet<string>());
        HermesCheck(ConsoleLineFormatter.Words(cut).EndsWith(" · " + AgentApprovals.CutText + " · /deny", StringComparison.Ordinal));
        await session.SubmitAsync("/approve");
        HermesCheck(Bodies(session).Last() == AgentApprovals.CutText);
        env.Host.NextApproval = new(ConsoleActionOutcome.Done, AgentApprovalStates.Denied);
        await session.SubmitAsync("/deny");
        lock (env.Host.HermesCalls) HermesCheck(env.Host.HermesCalls.Count == 5 && env.Host.HermesCalls[^1] == ("deny", HermesChat + "|" + cut.Id));
        await session.SubmitAsync("/approve | grep x");
        HermesCheck(Bodies(session).Last().StartsWith("/approve changes a conversation or a message", StringComparison.Ordinal));
        await session.SubmitAsync("/approve one");
        HermesCheck(Bodies(session).Last() == "/approve takes a request's number: /approve 2.");
        Console.WriteLine("PASS Console Hermes approvals: the request's line with its command, /approve and /deny on the one waiting or a numbered one, the outcome said, nothing asked where nothing waits");
    }

    // The stream's lines for a Hermes thread: its notes and a repeat's prompt, which its backend announces as changes,
    // and a reply that streams in under one id, printed once when whole.
    private static async Task HermesStreamAsync()
    {
        await using var env = await Env.CreateAsync();
        var hermes = env.Add(Chat(HermesChat, "Hermes", "Hermes"));
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex"));
        var session = env.Start();
        void Change(ChatSummary chat, ChatMessage message, bool? isNew)
        {
            env.Peek.Put(message);
            env.Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.MessageChanged, chat.Id, [message.Id], isNew, T0)], false,
                new Dictionary<string, ChatSummary> { [chat.Id] = chat }));
        }
        // Another service's system line still has no line of its own; it goes first, so the note after it proves it was
        // passed over.
        Change(alex, Msg("sys1", alex.Id, "You are now connected", at: T0.AddSeconds(1)) with { Type = "system" }, true);
        var note = HermesMsg("hermes:default:00000000000000c1", "Hermes isn't reachable.", type: "system", at: T0.AddSeconds(2));
        Change(hermes, note, false);
        await Until(() => Lines(session).Any(l => l.Line.MessageId == note.Id));
        HermesCheck(Lines(session).Single(l => l.Line.MessageId == note.Id).Line is { Kind: ConsoleLineKind.Event, Body: "· Hermes isn't reachable." } &&
            !Lines(session).Any(l => l.Line.MessageId == "sys1"));

        var prompt = HermesMsg("hermes:default:00000000000000c2", "Morning brief", type: "scheduled", outgoing: true, at: T0.AddSeconds(3));
        Change(hermes, prompt, false);
        await Until(() => Lines(session).Any(l => l.Line.MessageId == prompt.Id));
        HermesCheck(Lines(session).Single(l => l.Line.MessageId == prompt.Id).Line.Body == "· Scheduled: Morning brief");

        var id = "hermes:default:00000000000000c3";
        Change(hermes, HermesMsg(id, "Good", at: T0.AddSeconds(4)), false);
        Change(hermes, HermesMsg(id, "Good morning. Here is", at: T0.AddSeconds(4)), false);
        Change(hermes, HermesMsg(id, "Good morning. Here is your brief.", at: T0.AddSeconds(4)), true);
        await Until(() => Lines(session).Any(l => l.Line.MessageId == id));
        // A later change to the whole reply (a repeat of the last event) is not a second line.
        Change(hermes, HermesMsg(id, "Good morning. Here is your brief.", at: T0.AddSeconds(4)), true);
        var marker = HermesMsg("hermes:default:00000000000000c4", "Hermes stopped before finishing its reply.", type: "system", at: T0.AddSeconds(5));
        Change(hermes, marker, false);
        await Until(() => Lines(session).Any(l => l.Line.MessageId == marker.Id));
        HermesCheck(Lines(session).Where(l => l.Line.MessageId == id).Select(l => l.Line.Body).SequenceEqual(["Hermes: Good morning. Here is your brief."]));
        Console.WriteLine("PASS Console Hermes stream: notes and a repeat's prompt are lines though announced as changes, a streamed reply prints once when whole, another service's system line still has none");
    }

    private static ChatMessage HermesMsg(string id, string text, string? type = null, bool outgoing = false, DateTimeOffset? at = null) =>
        new(id, HermesChat, outgoing ? HermesChat + ":me" : HermesChat + ":agent", outgoing ? null : "Hermes", at ?? T0.AddSeconds(1), id, text, type,
            outgoing, false, false, null, null, [], [], new(outgoing ? "sent" : null, null, null, null, new Dictionary<string, bool?>()));

    private static void HermesCheck(bool value, string? detail = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Chat console assertion failed at ChatConsoleHermesChecks.cs:{line} {detail}");
    }
}
