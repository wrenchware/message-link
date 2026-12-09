using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The console's shell and its apps: the catalogue, chains and pipes, aliases, history expansion, full-screen apps and
// the inspecting tools. The rule they all keep: nothing sends except a line typed and entered as a message, and nothing
// reads from a service or marks read except a key or command that says so.
internal static partial class ChatConsoleChecks
{
    // The first console log line that is not fixed words and counts, or null.
    private static string? BadLog()
    {
        lock (Logs)
            return Logs.Where(l => l.StartsWith("console ", StringComparison.Ordinal))
                .FirstOrDefault(l => !LogShape.IsMatch(l.StartsWith("console target locked ", StringComparison.Ordinal) ? "console target_locked " + l["console target locked ".Length..] : l));
    }

    private static void Catalog()
    {
        // Every word the catalogue lists parses to a command the console has; every one has a synopsis and a summary.
        foreach (var word in ConsoleCatalog.Words)
        {
            var parsed = ConsoleCommandParser.Parse("/" + word);
            Check(parsed is not ConsoleCommand.Unknown);
        }
        Check(ConsoleCatalog.All.All(c => c.Synopsis.StartsWith("/" + c.Name, StringComparison.Ordinal) && c.Summary.Length > 0));
        Check(ConsoleCatalog.All.Where(c => c.Sends).Select(c => c.Name).Order().SequenceEqual(["r", "reply", "w"]));
        Check(ConsoleCatalog.StartsWithSend("hello") && ConsoleCatalog.StartsWithSend("//x") && ConsoleCatalog.StartsWithSend("/msg Bob hi") &&
            !ConsoleCatalog.StartsWithSend("/ls") && !ConsoleCatalog.StartsWithSend("/top"));
        Check(ConsoleCatalog.Suggest("stauts") == "status" && ConsoleCatalog.Suggest("neofecth") == "neofetch" && ConsoleCatalog.Suggest("reactt") == "react" &&
            ConsoleCatalog.Suggest("xyz") is null);

        // Chains and pipes; a send is never split, chained or piped.
        var (chain, error) = ConsoleShell.Split("/ls unread | grep a | head 2");
        Check(error is null && chain is [{ Join: ConsoleJoin.First, Command: "/ls unread", Filters: [{ Name: "grep", Args: ["a"] }, { Name: "head", Args: ["2"] }] }]);
        (chain, error) = ConsoleShell.Split("/status && /top; /ls");
        Check(error is null && chain.Select(p => p.Join).SequenceEqual([ConsoleJoin.First, ConsoleJoin.IfOk, ConsoleJoin.Always]));
        Check(ConsoleShell.Split("/to Bob; hello").Error == ConsoleShell.NoSendsInChains);
        Check(ConsoleShell.Split("/ls | /w Bob hi").Error is not null);
        Check(ConsoleShell.Split("/w Bob see you; bring | snacks") is { Error: null, Chain: [{ Command: "/w Bob see you; bring | snacks", Filters.Count: 0 }] });
        Check(ConsoleShell.Split("hi; there | you") is { Error: null, Chain: [{ Command: "hi; there | you" }] });
        Check(ConsoleShell.Split("/search \"a;b|c\"") is { Error: null, Chain: [{ Command: "/search \"a;b|c\"", Filters.Count: 0 }] });
        Check(ConsoleShell.Split("/ls | frobnicate").Error!.Contains("frobnicate"));
        Check(ConsoleShell.Split("/ls ;; /top").Error is not null);
        // A filter that is only an empty quote has no name: said, not thrown.
        Check(ConsoleShell.Split("/status | \"\"") is { Error: not null, Chain.Count: 0 } && ConsoleShell.Split("/ls | \" \"").Error is not null);

        // Filters: smart-case grep (and -v), head, tail, sort, wc, nl, copy, less, cowsay.
        IReadOnlyList<ConsoleOutLine> lines = [ConsoleOutLine.Plain("Alpha one"), ConsoleOutLine.Plain("beta two"), ConsoleOutLine.Plain("alpha three")];
        string? copied = null;
        IReadOnlyList<ConsoleOutLine>? paged = null;
        IReadOnlyList<ConsoleOutLine>? Run(params ConsoleFilter[] filters) => ConsoleShell.Apply(lines, filters, l => paged = l, t => copied = t, out _);
        Check(Run(new ConsoleFilter("grep", ["alpha"]))!.Count == 2 && Run(new ConsoleFilter("grep", ["Alpha"]))!.Count == 1);
        Check(Run(new ConsoleFilter("grep", ["-v", "alpha"])) is [{ Text: "beta two" }]);
        Check(Run(new ConsoleFilter("grep", ["alpha"]))![0].Spans.Any(s => s is { Tone: ConsoleTone.Match, Text: "Alpha" }));
        Check(Run(new ConsoleFilter("head", ["1"])) is [{ Text: "Alpha one" }] && Run(new ConsoleFilter("tail", ["-1"])) is [{ Text: "alpha three" }]);
        Check(Run(new ConsoleFilter("sort", [])) is [{ Text: "Alpha one" }, { Text: "alpha three" }, { Text: "beta two" }]);
        Check(Run(new ConsoleFilter("wc", ["-l"])) is [{ Text: "3" }] && Run(new ConsoleFilter("nl", []))![1].Text.EndsWith("2  beta two", StringComparison.Ordinal));
        Check(Run(new ConsoleFilter("copy", [])) is [{ Text: "Copied 3 lines." }] && copied == string.Join(Environment.NewLine, lines.Select(l => l.Text)));
        Check(Run(new ConsoleFilter("less", [])) is null && paged!.Count == 3);
        Check(Run(new ConsoleFilter("cowsay", [])) is { Count: > 5 } cow && cow.Any(l => l.Text.Contains("(oo)")));
        Check(ConsoleShell.Apply(lines, [new ConsoleFilter("head", ["many"])], _ => { }, _ => { }, out var problem) is null && problem is not null);

        // Aliases run commands, never sends, never hide a command and never run themselves.
        Check(ConsoleSessionViewModel.AliasProblem("u", "/ls unread") is null && ConsoleSessionViewModel.AliasProblem("mon", "/top workers | grep x") is null);
        Check(ConsoleSessionViewModel.AliasProblem("x", "/w Bob hi") is not null && ConsoleSessionViewModel.AliasProblem("x", "/r hi") is not null &&
            ConsoleSessionViewModel.AliasProblem("x", "hello") is not null && ConsoleSessionViewModel.AliasProblem("x", "/ls; /msg Bob hi") is not null);
        Check(ConsoleSessionViewModel.AliasProblem("ls", "/top") is not null && ConsoleSessionViewModel.AliasProblem("loop", "/loop") is not null &&
            ConsoleSessionViewModel.AliasProblem("bad name", "/ls") is not null);

        // Cells: emoji take two, a fitted text never runs past its width.
        Check(ConsoleCells.Width("👍") == 2 && ConsoleCells.Width("abc") == 3 && ConsoleCells.Width("日本") == 4);
        Check(ConsoleCells.Fit("conversation", 6) == "conve…" && ConsoleCells.Width(ConsoleCells.Pad("👍👍👍", 5)) == 5);
        Check(ConsoleCells.Bytes(512) == "512B" && ConsoleCells.Bytes(48_000_000) == "45.8M" && ConsoleCells.Age(TimeSpan.FromMinutes(4)) == "4m");
        Check(ConsoleCells.Spark([0, 1, 2, 4]) == "▁▃▅█");
        var table = new ConsoleTable(new("A", 0), new("B", 0, Flex: true));
        table.Add(new ConsoleSpan("one"), new ConsoleSpan("a long cell that must give way"));
        Check(table.Render(20).All(row => ConsoleCells.Width(string.Concat(row.Spans.Select(s => s.Text))) <= 20));
        Console.WriteLine("PASS Console catalogue, chains, pipes and filters: every word parses, sends are never split or chained, aliases never send");
    }

    private static async Task ShellAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex") with { UnreadCount = 2 });
        var bob = env.Add(Chat("instagram:bob", "Instagram", "Bob"));
        var session = env.Start();
        var suggested = new List<string>();
        session.InputSuggested += suggested.Add;
        var start = session.BufferCount;

        // One echo for the line, then each command's output, wide.
        await session.SubmitAsync("/echo one; /echo two");
        var added = Lines(session).Skip(start).ToArray();
        Check(added is [{ Line: { Kind: ConsoleLineKind.Command, Body: "mlink> /echo one; /echo two", Wide: true } }, { Line: { Body: "one", Wide: true } }, { Line.Body: "two" }]);
        // && stops at a failure; ; does not.
        await session.SubmitAsync("/xyz && /echo skipped; /echo ran");
        Check(!Bodies(session).Contains("skipped") && Bodies(session).Last() == "ran");
        await session.SubmitAsync("/ls | grep Bob");
        Check(Bodies(session).Last().Contains("Bob") && !Bodies(session).Last().Contains("Alex"));

        // Numbered lists: /to N picks from the last list.
        await session.SubmitAsync("/ls");
        var listed = Bodies(session).TakeLast(3).ToArray();
        await session.SubmitAsync("/to 2");
        Check(session.Target is { } numbered && listed.Any(l => l.Contains(numbered.Title)));
        await session.SubmitAsync("/to 9");
        Check(Bodies(session).Last().StartsWith("There's no 9 in the last list", StringComparison.Ordinal));
        await session.SubmitAsync("/to Alex");
        Check(session.Prompt == "mlink:Alex>");

        // History expansion runs a command again, but a message only comes back to the prompt.
        await session.SubmitAsync("hello there");
        Check(env.Sender.Sends == 1);
        await session.SubmitAsync("!!");
        Check(env.Sender.Sends == 1 && suggested.SequenceEqual(["hello there"]));
        await session.SubmitAsync("/echo again");
        await session.SubmitAsync("!!");
        Check(Bodies(session).TakeLast(2).SequenceEqual(["mlink:Alex> /echo again", "again"]));
        await session.SubmitAsync("!ec");
        Check(Bodies(session).Last() == "again");
        await session.SubmitAsync("!zzz");
        Check(Bodies(session).Last().StartsWith("!zzz: event not found", StringComparison.Ordinal) && env.Sender.Sends == 1);
        await session.SubmitAsync("\\!wow");
        Check(env.Sender.Sends == 2 && Bodies(session).Any(b => b.EndsWith(": !wow", StringComparison.Ordinal)));
        var sends = env.Sender.Sends;

        // Aliases: saved through the server, run with arguments, refused when they would send.
        await session.SubmitAsync("/alias greet=/echo hi from");
        Check(env.Preferences.SavedAliases["greet"] == "/echo hi from");
        await session.SubmitAsync("/greet the alias");
        Check(Bodies(session).Last() == "hi from the alias");
        await session.SubmitAsync("/alias spam=/w Bob hi");
        Check(Bodies(session).Last() == "Aliases can't send. They run console commands only." && !env.Preferences.SavedAliases.ContainsKey("spam"));
        await session.SubmitAsync("/unalias greet");
        Check(!env.Preferences.SavedAliases.ContainsKey("greet"));
        Check(session.Synopsis("/route Al") is { Synopsis: "/route [name|N]" } && session.Synopsis("hello") is null);

        // Copy and less end a pipe.
        await session.SubmitAsync("/echo clip me | copy");
        Check(env.Host.Copied == "clip me" && Bodies(session).Last() == "Copied 1 line.");
        await session.SubmitAsync("/help | less");
        Check(session.ActiveApp is PagerApp { Name: "less", LineCount: > 10 });
        session.CloseApp();

        // ^C drops the line and leaves it in the scroll; the grey suggestion offers only commands.
        session.Interrupt("half a thought");
        Check(Bodies(session).Last() == "mlink:Alex> half a thought^C");
        Check(session.Suggestion("/ec") == "ho clip me | copy" && session.Suggestion("hel") is null);
        Check(env.Sender.Sends == sends && env.Reads.Marks.Count == 0 && env.Sender.Resolves <= sends && env.Reader.Reads == 0);
        Check(BadLog() is null);
        Console.WriteLine("PASS Console shell: one echo per line, && and ;, numbered lists, !! never resends a message, aliases never send, copy and less end a pipe");
    }

    private static async Task AppsAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex") with { UnreadCount = 2 });
        var sam = env.Add(Chat("instagram:sam", "Instagram", "Sam"));
        env.Host.SystemStatus = new("test", [new("Messenger", ConsoleServiceState.Connected, true, TimeSpan.FromMinutes(5), 1, Network: "Messenger", ProcessId: 99),
            new("Instagram", ConsoleServiceState.Offline, false, Network: "Instagram")], 0);
        env.Host.LogSources = ["Messages", "Messenger", "Messenger helper"];
        var session = env.Start();
        await env.ArriveAsync(alex, Msg("a1", alex.Id, "ping", at: T0.AddSeconds(5)));

        await session.SubmitAsync("/top");
        Check(session.ActiveApp is TopApp { Page: "overview" } && session.AppPrompt == "top>");
        var screen = session.ActiveApp!.Render(100, 30);
        Check(screen.Rows.Count == 30 && screen.Rows.Any(r => r.Text.Contains("Messenger") && r.Text.Contains("● connected")) &&
            screen.Rows.Any(r => r.Text.Contains("Instagram") && r.Text.Contains("○ offline")));
        session.AppKey(new ConsoleKeyPress(ConsoleKeyKind.Tab));
        Check(session.ActiveApp is TopApp { Page: "workers" });
        session.AppKey(ConsoleKeyPress.Of('3'));
        Check(session.ActiveApp is TopApp { Page: "queues" } && session.ActiveApp.Render(100, 20).Rows[0].Text.Contains("Nothing in flight"));
        session.AppKey(ConsoleKeyPress.Of('q'));
        Check(session.ActiveApp is null);
        // In a pipe an app prints one screen instead of taking over.
        await session.SubmitAsync("/top | grep Messenger");
        Check(session.ActiveApp is null && Bodies(session).Last().Contains("Messenger"));
        await session.SubmitAsync("/top nonsense");
        Check(session.ActiveApp is null && Bodies(session).Last().StartsWith("Use /top", StringComparison.Ordinal));

        // The chat browser: views, filter, target, mute; marking read asks first.
        await session.SubmitAsync("/chats unread");
        var chats = (ChatsApp)session.ActiveApp!;
        Check(chats.Rows.Count == 1 && chats.Selected?.Title == "Alex");
        session.AppKey(new ConsoleKeyPress(ConsoleKeyKind.Tab));
        Check(chats.Rows.Count == 0);
        session.AppKey(new ConsoleKeyPress(ConsoleKeyKind.BackTab));
        session.AppKey(new ConsoleKeyPress(ConsoleKeyKind.BackTab));
        Check(chats.Rows.Count == 2);
        chats.SetFilter("sa");
        Check(chats.Rows is [{ Title: "Sam" }]);
        chats.SetFilter("");
        session.AppKey(new ConsoleKeyPress(ConsoleKeyKind.Home));
        for (var n = 0; n < 5 && chats.Selected?.Title != "Alex"; n++) session.AppKey(new ConsoleKeyPress(ConsoleKeyKind.Down));
        Check(chats.Selected?.Title == "Alex" && chats.Render(100, 10).Keys.Contains(("⏎", "target")) && !chats.Render(100, 10).Keys.Any(k => k.Label == "open"));
        session.AppKey(ConsoleKeyPress.Of('r'));
        Check(chats.Render(100, 10).Message!.EndsWith("y/n", StringComparison.Ordinal) && env.Reads.Marks.Count == 0);
        session.AppKey(ConsoleKeyPress.Of('n'));
        Check(env.Reads.Marks.Count == 0);
        // A paste answers the question no, and the y after it finds no question; the note goes at the next key.
        session.AppKey(ConsoleKeyPress.Of('r'));
        Check(session.AppPasted() && chats.Render(100, 10).Message == "Not marked read. Pasted text can't answer.");
        session.AppKey(ConsoleKeyPress.Of('y'));
        Check(env.Reads.Marks.Count == 0 && chats.Render(100, 10).Message is null);
        Check(session.AppPasted() && chats.Render(100, 10).Message!.StartsWith("Pasted text isn't used here.", StringComparison.Ordinal));
        session.AppKey(new ConsoleKeyPress(ConsoleKeyKind.Home));
        Check(chats.Render(100, 10).Message is null && env.Reads.Marks.Count == 0);
        session.AppKey(ConsoleKeyPress.Of('r'));
        session.AppKey(ConsoleKeyPress.Of('y'));
        await Until(() => env.Reads.Marks.Count == 1);
        Check(env.Reads.Marks[0] == (alex.Id, "a1"));
        session.AppKey(ConsoleKeyPress.Of('m'));
        await Until(() => env.Host.Mutes.Count == 1);
        Check(env.Host.Mutes[0] == (alex.Id, true));
        session.AppKey(ConsoleKeyPress.Of('t'));
        await Until(() => session.Target is not null);
        Check(session.ActiveApp is null && session.Target?.SourceChatId == alex.Id);
        // Enter does what t does: the row becomes the target, typed into the scroll as /to.
        await session.SubmitAsync("/to off");
        await session.SubmitAsync("/chats unread");
        Check(((ChatsApp)session.ActiveApp!).Selected?.Title == "Alex");
        session.AppKey(new ConsoleKeyPress(ConsoleKeyKind.Enter));
        await Until(() => session.Target is not null);
        Check(session.ActiveApp is null && session.Target?.SourceChatId == alex.Id && Bodies(session).Count(b => b == "mlink> /to Alex") == 2);

        // The log pager: picks a log by word, follows, greps.
        await session.SubmitAsync("/logs helper");
        var pager = (PagerApp)session.ActiveApp!;
        await Until(() => pager.LineCount == 2);
        Check(pager.Source == "Messenger helper" && pager.Render(80, 10).Rows.Any(r => r.Text.Contains("helper started")));
        Check(PagerApp.Pick(env.Host.LogSources, "messenger") == 1 && PagerApp.Pick(env.Host.LogSources, "app") == 0);
        var inked = PagerApp.Ink("10:00:01.000 send failed error=Refused");
        Check(inked.Error && inked.Spans[0] is { Tone: ConsoleTone.Dim, Text: "10:00:01.000 " } && inked.Spans.Any(s => s is { Tone: ConsoleTone.Dim, Text: "error=" }));
        pager.SetFilter("failed");
        Check(pager.Render(80, 10).Rows.Count(r => r.Text.Length > 0) == 1);
        session.AppKey(new ConsoleKeyPress(ConsoleKeyKind.Escape));
        Check(session.ActiveApp is null);

        await session.SubmitAsync("/matrix");
        Check(session.ActiveApp is MatrixApp);
        session.ActiveApp!.Tick();
        Check(session.ActiveApp.Render(40, 10).Rows.Count == 10);
        session.AppKey(ConsoleKeyPress.Of('x'));
        Check(session.ActiveApp is null);
        Check(env.Sender.Sends == 0 && env.Reads.Marks.Count == 1 && env.Sender.Resolves == 0 && env.Reader.Reads == 0 && env.Search.Calls == 0);
        Console.WriteLine("PASS Console apps: top's pages, chats (Enter or t targets, mute; read only after y), the log pager and matrix; a pipe prints one screen");
    }

    // A count names its noun in the singular for one only: the welcome status, /ls and /thread read right for 0, 1 and 2.
    private static async Task CountWordsAsync()
    {
        Check(ConsoleCells.Count(0, "chat") == "0 chats" && ConsoleCells.Count(1, "chat") == "1 chat" && ConsoleCells.Count(2, "chat") == "2 chats");
        Check(ConsoleCells.Count(1, "person", "people") == "1 person" && ConsoleCells.Count(2, "person", "people") == "2 people");

        await using var env = await Env.CreateAsync();
        env.Host.SystemStatus = new("test", [], 0);
        var session = env.Start();
        Check(session.WelcomeStatus == "0 chats · 0 unread · 0 pending sends");

        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex") with { Participants = [new("them", "Alex")], ParticipantCount = 1 });
        var photos = Msg("h1", alex.Id, "morning", at: T0.AddHours(-3)) with { Attachments = [new MessageAttachment("a.jpg", "img", "image/jpeg", 1_000, false, false, false),
            new MessageAttachment("b.jpg", "img", "image/jpeg", 1_000, false, false, false), new MessageAttachment("v.m4a", "audio", "audio/mp4", 1_000, true, false, false)] };
        env.Host.Saved[alex.Id] = new HistorySnapshot(alex, [photos], null, false, new HashSet<string>());
        env.Host.SystemStatus = new("test", [], 1);
        Check(session.WelcomeStatus == "1 chat · 0 unread · 1 pending send");
        await session.SubmitAsync("/ls");
        Check(Bodies(session).Last().StartsWith("1 chat · * pinned", StringComparison.Ordinal));
        await session.SubmitAsync("/thread info Alex");
        Check(Bodies(session).Any(b => b.StartsWith("held here", StringComparison.Ordinal) && b.Contains(" 1 message since ")));
        Check(Bodies(session).Any(b => b.StartsWith("kind", StringComparison.Ordinal) && b.EndsWith("one-to-one · 1 person", StringComparison.Ordinal)));
        await session.SubmitAsync("/thread stats Alex");
        Check(Bodies(session).Any(b => b.StartsWith("Alex · 1 message over ", StringComparison.Ordinal)));
        Check(Bodies(session).Contains("  1 with media · 0 reactions · 0 edited · 0 replies to a message"));
        await session.SubmitAsync("/thread members Alex");
        Check(Bodies(session).Contains("Alex · 1 person"));
        await session.SubmitAsync("/thread media Alex");
        Check(Bodies(session).Last() == "3 here: 2 photos, 1 voice");

        env.Add(Chat("instagram:sam", "Instagram", "Sam") with { UnreadCount = 1 });
        env.Host.SystemStatus = new("test", [], 2);
        Check(session.WelcomeStatus == "2 chats · 1 unread · 2 pending sends");
        await session.SubmitAsync("/ls");
        Check(Bodies(session).Last().StartsWith("2 chats · * pinned", StringComparison.Ordinal));
        await session.SubmitAsync("/ls unread");
        Check(Bodies(session).Last().StartsWith("1 chat · * pinned", StringComparison.Ordinal));
        Check(env.Sender.Sends == 0 && env.Reads.Marks.Count == 0);
        Console.WriteLine("PASS Console counts: one chat, pending send, message and person read in the singular, others in the plural");
    }

    private static async Task ToolsAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex") with { UnreadCount = 1, Participants = [new("me", "Me", IsSelf: true), new("them", "Alex", Username: "alexr")] });
        var fam = env.Add(Chat("instagram:fam", "Instagram", "Family", group: true));
        env.Host.SystemStatus = new("test", [new("Messenger", ConsoleServiceState.Connected, true, TimeSpan.FromMinutes(5), Network: "Messenger", ProcessId: 42)], 0);
        var photo = Msg("p1", alex.Id, null, at: T0.AddHours(-2)) with { Attachments = [new MessageAttachment("cat.jpg", "img", "image/jpeg", 120_000, false, false, false),
            new MessageAttachment("plan.pdf", "file", null, null, false, false, false, Availability: AttachmentAvailability.Deleted)] };
        env.Host.Saved[alex.Id] = new HistorySnapshot(alex, [
            Msg("h1", alex.Id, "morning", at: T0.AddHours(-3)), Msg("h2", alex.Id, "hey", at: T0.AddHours(-3).AddMinutes(4), outgoing: true),
            photo, Msg("h3", alex.Id, "see you", at: T0.AddHours(-1))], null, false, new HashSet<string>());
        var session = env.Start();

        await session.SubmitAsync("/thread info Alex");
        Check(Bodies(session).Any(b => b.StartsWith("held here", StringComparison.Ordinal) && b.Contains("4 messages")) &&
            Bodies(session).Any(b => b.StartsWith("flags", StringComparison.Ordinal) && b.Contains("1 unread")) &&
            Bodies(session).Any(b => b.StartsWith("sends by", StringComparison.Ordinal) && b.Contains("Messenger")));
        await session.SubmitAsync("/thread stats Alex");
        Check(Bodies(session).Contains("WHO WRITES") && Bodies(session).Any(b => b.Contains("you answer in") && b.Contains("4m")));
        await session.SubmitAsync("/thread media Alex");
        Check(Bodies(session).Any(b => b.Contains("photo") && b.Contains("cat.jpg")));
        // A file deleted from the server's store is listed by its name and says so.
        Check(Bodies(session).Any(b => b.Contains("file") && b.Contains("plan.pdf (deleted)")));
        // ...and isn't counted as here.
        Check(Bodies(session).Any(b => b.StartsWith("1 here: 1 photo", StringComparison.Ordinal)));
        await session.SubmitAsync("/thread members Alex");
        Check(Bodies(session).Any(b => b.Contains("@alexr")) && Bodies(session).Any(b => b.Contains("(you)")));
        await session.SubmitAsync("/thread raw Alex");
        Check(Bodies(session).Any(b => b.StartsWith("display_id", StringComparison.Ordinal) && b.EndsWith(alex.Id, StringComparison.Ordinal)));
        await session.SubmitAsync("/route Alex");
        Check(Bodies(session).Any(b => b.StartsWith("route to Alex", StringComparison.Ordinal)) &&
            Bodies(session).Last() == " ⇒ plain text to Alex would go by Messenger" && session.Target is null);
        // "." is the conversation the prompt shows.
        await session.SubmitAsync("/to Family");
        Check(session.Target?.SourceChatId == fam.Id);
        var marked = Bodies(session).Count(b => b.StartsWith("kind       group", StringComparison.Ordinal));
        await session.SubmitAsync("/thread info .");
        Check(Bodies(session).Count(b => b.StartsWith("kind       group", StringComparison.Ordinal)) == marked + 1);
        await session.SubmitAsync("/to off");
        await session.SubmitAsync("/thread info .");
        Check(Bodies(session).Last() == "No one is selected. /to name chooses who . means." && session.Target is null);

        // Help: the index, a manual page, the manual searched, and a near miss.
        await session.SubmitAsync("/help");
        Check(Bodies(session).Any(b => b.StartsWith("APPS", StringComparison.Ordinal) && b.Contains("top")));
        await session.SubmitAsync("/man w");
        Check(Bodies(session).Contains("SYNOPSIS") && Bodies(session).Any(b => b.Contains("never chained, piped, aliased or repeated")));
        await session.SubmitAsync("/help newest");
        Check(Bodies(session).Any(b => b.StartsWith("/reply", StringComparison.Ordinal)) && !Bodies(session).Any(b => b.StartsWith("/next", StringComparison.Ordinal)));
        // A group of the index lists its commands; Tab offers the groups.
        await session.SubmitAsync("/help talk");
        Check(Bodies(session).Contains("TALK · /help command for its manual page") &&
            Bodies(session).Any(b => b.TrimStart().StartsWith("/read", StringComparison.Ordinal) && b.Contains("mark a conversation read without opening it")));
        Check(session.Complete("/help ta", 8, false) == ("/help talk ", 11));
        // A blank Enter leaves the prompt in the scroll, as a shell does, and keeps nothing in history.
        var blank = session.BufferCount;
        await session.SubmitAsync("   ");
        Check(session.BufferCount == blank + 1 && Bodies(session).Last().EndsWith("> ", StringComparison.Ordinal));
        await session.SubmitAsync("/stauts");
        Check(Bodies(session).Last() == "Unknown command /stauts. Did you mean /status?");

        await session.SubmitAsync("/theme amber");
        Check(session.Theme == "amber" && env.Preferences.Theme == "amber");
        await session.SubmitAsync("/theme vt100");
        Check(session.Theme == "amber" && Bodies(session).Last().StartsWith("There's no theme", StringComparison.Ordinal));
        await session.SubmitAsync("/diag");
        Check(Bodies(session).Any(b => b.StartsWith(" ✗ Instagram", StringComparison.Ordinal)));
        foreach (var fun in new[] { "/neofetch", "/cowsay moo", "/uptime", "/date", "/whoami", "/fortune", "/banner", "/status" })
            await session.SubmitAsync(fun);
        Check(Bodies(session).Any(b => b.Contains("< moo >")) && Bodies(session).Any(b => b.Contains(" up ")));
        await session.SubmitAsync("/watch Alex");
        Check(session.Hint is { } watching && watching.Contains("Alex"));
        await session.SubmitAsync("/watch off");
        Check(session.Hint is null);
        await session.SubmitAsync("/next");
        Check(Bodies(session).Last() == "Unknown command /next. Type /help for commands.");

        // Search: numbered, the match inked, and /thread N inspects a result's conversation.
        env.Search.Hits = [new SearchHit(alex, Msg("s1", alex.Id, "the alternator is fixed", at: T0.AddDays(-1)))];
        await session.SubmitAsync("/search alternator @messenger");
        Check(env.Search.Last is { Query: "alternator", Filters.Service: "Messenger" } &&
            Lines(session)[^1].Line.Spans!.Any(s => s is { Tone: ConsoleTone.Match, Text: "alternator" }));
        await session.SubmitAsync("/thread 1");
        Check(Bodies(session).Any(b => b.StartsWith("held here", StringComparison.Ordinal)));
        Check(env.Sender.Sends == 0 && env.Reads.Marks.Count == 0 && env.Sender.Resolves == 0 && env.Reader.Reads == 0);
        Check(BadLog() is null);
        Console.WriteLine("PASS Console tools: /thread info, stats, media, members, raw; /route traces hops; . and N name a chat; help, themes, diag and the fun ones send nothing");
    }
}
