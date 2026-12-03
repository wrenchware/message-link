using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Terminal;
using MessageLink.Terminal.Vt;

// mlink: the terminal layer. Line layout and inks are checked directly; the prompt, the scroll, full-screen apps,
// sizes, send states and copying are driven through TerminalFront over a fake terminal whose output feeds a small VT
// screen model, so each check reads what a person would see. The session is the real console session over offline
// fakes, on mlink's own single-thread loop.
internal static class MlinkTerminalChecks
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly List<string> Logs = [];
    private const string Dim = "138;138;138", Text = "204;204;204", ErrorInk = "240;88;93", Selection = "38;52;58";

    public static async Task RunAsync()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            Layout();
            Widths();
            Narrow();
            Inks();
            Leaving();
            await PromptAsync();
            await PasteAsync();
            await FramedPasteAsync();
            await AppPasteAsync();
            await TallPromptAsync();
            await ArrivalAsync();
            await AppAsync();
            await ResizeAsync();
            await SendStateAsync();
            await CopyAndQuitAsync();
            await RedirectedAsync();
            await NoColorAsync();
            LogPerRun();
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    // A second mlink started while one runs keeps a log of its own; it never empties the first's or writes over its
    // lines.
    private static void LogPerRun()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mlink-log-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, MlinkLog.FileName), "the last run\n");
            using (var first = new MlinkLog(folder))
            {
                first.Write("first before");
                using (var second = new MlinkLog(folder)) second.Write("second");
                first.Write("first after");
            }
            var kept = File.ReadAllText(Path.Combine(folder, MlinkLog.FileName));
            var own = File.ReadAllText(Path.Combine(folder, $"mlink.{Environment.ProcessId}.log"));
            Check(kept.Contains("first before") && kept.Contains("first after") && !kept.Contains("second") && !kept.Contains('\0'));
            Check(own.Contains("second") && !own.Contains("first"));
            Check(File.ReadAllText(Path.Combine(folder, MlinkLog.PreviousFileName)) == "the last run\n");
            Console.WriteLine("PASS mlink terminal: a second mlink keeps its own log and leaves the running one's mlink.log and the last run's whole");

            // Earlier runs' own logs: the newest few from the last day stay; older ones and any past the few go, but
            // never one a run still holds.
            string RunLog(int pid) => Path.Combine(folder, $"mlink.{pid}.log");
            var now = DateTime.UtcNow;
            for (var pid = 1; pid <= 8; pid++)
            {
                File.WriteAllText(RunLog(pid), "a run\n");
                File.SetLastWriteTimeUtc(RunLog(pid), now.AddMinutes(-pid));
            }
            File.WriteAllText(RunLog(100), "a day old\n"); File.SetLastWriteTimeUtc(RunLog(100), now.AddDays(-2));
            File.WriteAllText(RunLog(200), "still running\n"); File.SetLastWriteTimeUtc(RunLog(200), now.AddDays(-2));
            var shared = OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None;
            using (new FileStream(RunLog(200), FileMode.Open, FileAccess.Write, shared))
            using (new MlinkLog(folder))
            using (new MlinkLog(folder)) { }
            Check(Enumerable.Range(1, 5).All(pid => File.Exists(RunLog(pid))) && !File.Exists(RunLog(6)) && !File.Exists(RunLog(8)));
            Check(!File.Exists(RunLog(100)) && File.Exists(RunLog(200)) && File.Exists(Path.Combine(folder, MlinkLog.FileName)));
            Console.WriteLine("PASS mlink terminal: earlier runs' own logs are kept for a day, the newest few, and one a run still holds is never removed");
        }
        finally { Directory.Delete(folder, true); }
    }

    // ---- Layout and inks ----

    private static ConsoleLine Line(ConsoleLineKind kind, string body, string tag = "Messenger", BubbleFamily? family = BubbleFamily.Messenger,
        string time = "1:00 PM", IReadOnlyList<ConsoleSpan>? spans = null, bool wide = false, long seq = 1) =>
        new(seq, T0, kind, tag, family, body, body, "messenger:sam", "messenger:sam", null, "Messenger", false, false, null, time, spans, wide);

    private static void Layout()
    {
        var layout = new LineLayout(CultureInfo.GetCultureInfo("en-US"));
        var ink = new VtPalette("campbell");
        Check(layout.TimeWidth == 8 && layout.TagWidth == 9 && layout.BodyColumn == 19);
        var body = "Sam: the quick brown fox jumps over the lazy dog again and again until the end";
        var rows = layout.Rows(Line(ConsoleLineKind.Incoming, body), ConsoleSendState.None, 40, ink);
        Check(rows.Count >= 3 && rows.All(row => VtText.Width(row) <= 40));
        Check(VtText.Plain(rows[0]).StartsWith("1:00 PM  Messenger Sam: the", StringComparison.Ordinal));
        // Hanging indent under the body column, and words kept whole.
        Check(rows.Skip(1).All(row => VtText.Plain(row).StartsWith(new string(' ', 19), StringComparison.Ordinal) && VtText.Plain(row)[19] != ' '));
        Check(string.Join(" ", rows.Select(row => VtText.Plain(row)[19..])) == body);

        // Emoji take two cells and are never split across rows.
        var emoji = string.Concat(Enumerable.Repeat("😀", 30));
        var wide = layout.Rows(Line(ConsoleLineKind.Incoming, emoji), ConsoleSendState.None, 40, ink);
        Check(wide.All(row => VtText.Width(row) <= 40) && VtText.Width(wide[0]) == 19 + 20 && wide.Count == 3);

        // A wide line's leading spaces are the indent its wrapped rows hang under.
        var manual = layout.Rows(Line(ConsoleLineKind.Info, "    a description long enough to wrap twice in a narrow terminal", wide: true, time: ""), ConsoleSendState.None, 30, ink);
        Check(manual.Count >= 2 && manual.All(row => VtText.Plain(row).StartsWith("    ", StringComparison.Ordinal) && VtText.Plain(row)[4] != ' ' && VtText.Width(row) <= 30));

        // A line from an earlier day: its date on the first row of the time column, its time under it.
        var dated = layout.Rows(Line(ConsoleLineKind.Incoming, "Sam: hi", time: "23 Sep 1:00 PM"), ConsoleSendState.None, 60, ink);
        Check(dated.Count == 2 && VtText.Plain(dated[0]).StartsWith("23 Sep   Messenger Sam: hi", StringComparison.Ordinal) && VtText.Plain(dated[1]) == "1:00 PM");

        // What a message carries can never act on the terminal.
        var hostile = layout.Render(Line(ConsoleLineKind.Incoming, "Sam: a\u001b[2J\u001b]52;c;eA==\ab\u009bc"), ConsoleSendState.None, 80, ink);
        Check(hostile.Count == 1 && !hostile[0].Contains("\u001b[2J", StringComparison.Ordinal) && !hostile[0].Contains("\u001b]", StringComparison.Ordinal) &&
            !hostile[0].Contains('\a') && !hostile[0].Contains('\u009b') && hostile[0].Contains('\uFFFD'));
        Console.WriteLine("PASS mlink terminal: lines lay out in time, service and body columns, wrap under the body, count emoji as two cells and draw no control character");
    }

    // Two cells for what terminals draw two cells wide: the emoji below U+1F300 that are wide by Unicode, flags, and
    // anything with VS16.
    private static void Widths()
    {
        string[] wide = ["✅", "❌", "⭐", "⚡", "☕", "⌛", "⌚", "⏩", "⏬", "⏰", "⏳", "◽", "◾", "☔", "♈", "♓", "♿", "⚓", "⚪", "⚫", "⚽", "⚾", "⛄", "⛅",
            "⛎", "⛔", "⛪", "⛲", "⛳", "⛵", "⛺", "⛽", "✊", "✋", "✨", "❎", "❓", "❔", "❕", "❗", "➕", "➗", "➰", "➿", "⬛", "⬜", "⭕",
            "🀄", "🃏", "🆎", "🆑", "🆚", "🈁", "🉑", "🇺🇸", "🇯🇵", "❤️", "☀️", "©️", "1️⃣", "😀", "👍🏽", "👨‍👩‍👧", "日"];
        string[] narrow = ["a", "✓", "✔", "⚠", "☀", "❤", "●", "→", "…", "▁", "█", "🇺"];
        Check(wide.All(text => ConsoleCells.Width(text) == 2) && narrow.All(text => ConsoleCells.Width(text) == 1));
        Check(ConsoleCells.Width("ok ✅ 🇺🇸 ❤️!") == 3 + 2 + 1 + 2 + 1 + 2 + 1);

        // A table keeps its columns lined up across such cells, and within the width.
        var table = new ConsoleTable(new ConsoleTable.Column("Name"), new ConsoleTable.Column("State"), new ConsoleTable.Column("Note", Flex: true));
        table.Add(new ConsoleSpan("✅ ok"), new ConsoleSpan("❤️"), new ConsoleSpan("🇺🇸 flag"));
        table.Add(new ConsoleSpan("plain"), new ConsoleSpan("⭐⚡"), new ConsoleSpan("☕ coffee and more words than fit"));
        table.Add(new ConsoleSpan("🀄"), new ConsoleSpan("-"), new ConsoleSpan("⌛"));
        var rendered = table.Render(30);
        var cells = rendered.Skip(1).Select(row => row.Spans.Select(span => ConsoleCells.Width(span.Text)).ToList()).ToList();
        Check(cells.All(row => row[0] == cells[0][0] && row[2] == cells[0][2] && row.Sum() <= 30) && cells[1].Sum() == 30);

        var layout = new LineLayout(CultureInfo.GetCultureInfo("en-US"));
        var rows = layout.Rows(Line(ConsoleLineKind.Incoming, "Sam: " + string.Concat(Enumerable.Repeat("✅❌⭐⚡ ", 8))), ConsoleSendState.None, 40, new VtPalette("campbell"));
        Check(rows.Count > 1 && rows.All(row => VtText.Width(row) <= 40) && rows.SelectMany(row => row).Where(cell => cell.Text == "✅").All(cell => cell.Width == 2));
        Console.WriteLine("PASS mlink terminal: emoji that terminals draw two cells wide (✅ ❌ ⭐ ⌛, flags, VS16) count as two, and tables stay lined up");
    }

    // Narrower than the columns and a ten-cell body: the time and tag run in front of the body, and no row is wider
    // than the terminal.
    private static void Narrow()
    {
        var layout = new LineLayout(CultureInfo.GetCultureInfo("en-US"));
        var ink = new VtPalette("campbell");
        var body = "Sam: the quick brown fox jumps over the lazy dog";
        for (var width = 2; width <= layout.BodyColumn + 12; width++)
        {
            Check(layout.Rows(Line(ConsoleLineKind.Incoming, body), ConsoleSendState.None, width, ink).All(row => VtText.Width(row) <= width));
            Check(layout.Rows(Line(ConsoleLineKind.Incoming, "Sam: hi", time: "23 Sep 1:00 PM"), ConsoleSendState.None, width, ink).All(row => VtText.Width(row) <= width));
        }
        var narrow = layout.Rows(Line(ConsoleLineKind.Incoming, body), ConsoleSendState.None, layout.BodyColumn + 9, ink);
        Check(VtText.Plain(narrow[0]) == "1:00 PM Messenger Sam: the" && string.Join(" ", narrow.Select(VtText.Plain)) == "1:00 PM Messenger " + body);
        var columns = layout.Rows(Line(ConsoleLineKind.Incoming, body), ConsoleSendState.None, layout.BodyColumn + 10, ink);
        Check(VtText.Plain(columns[0]).StartsWith("1:00 PM  Messenger Sam: the", StringComparison.Ordinal) && columns.All(row => VtText.Width(row) <= layout.BodyColumn + 10));
        Console.WriteLine("PASS mlink terminal: in a terminal too narrow for the columns, a line runs time, tag and body together and fits the width");
    }

    // Ctrl+C is a key only while keys are read one at a time; what a signal must undo is read from what was written.
    private static void Leaving()
    {
        Check(SystemTerminal.ControlCAsInput(true, true) && !SystemTerminal.ControlCAsInput(true, false) && !SystemTerminal.ControlCAsInput(false, true) &&
            !SystemTerminal.ControlCAsInput(false, false));
        var state = new VtScreenState();
        Check(state.Leave() == "");
        state.Observe("\u001b[?25l" + "drawn" + "\u001b[?25h");
        Check(!state.CursorHidden && !state.Alternate && state.Leave() == "");
        state.Observe("\u001b[?25l\u001b[?1049h\u001b[H\u001b[2J");
        state.Observe("a frame");
        Check(state.Alternate && state.CursorHidden);
        Check(state.Leave() == "\u001b[?1049l\u001b[0m\u001b[?25h" && state.Leave() == "" && !state.Alternate && !state.CursorHidden);
        state.Observe("\u001b[?1049h\u001b[?1049l\u001b[?25h");
        Check(!state.Alternate && !state.CursorHidden);
        state.Observe("\u001b[?2004h");
        Check(state.Bracketed && state.Leave() == "\u001b[0m\u001b[?2004l" && !state.Bracketed && state.Leave() == "");
        Console.WriteLine("PASS mlink terminal: Ctrl+C is read as a key only when keys are, and a signal leaves the alternate screen and shows the cursor");
    }

    private static void Inks()
    {
        var layout = new LineLayout(CultureInfo.GetCultureInfo("en-US"));
        var campbell = new VtPalette("campbell");
        var row = layout.Render(Line(ConsoleLineKind.Incoming, "Sam: hello"), ConsoleSendState.None, 80, campbell)[0];
        var tag = BubbleColours.TagInk(BubbleFamily.Messenger, null, true, new Rgba(0x0C, 0x0C, 0x0C));
        Check(row.Contains($"\u001b[0;38;2;{Dim}m1:00 PM", StringComparison.Ordinal));
        Check(row.Contains($"\u001b[0;38;2;{tag.R};{tag.G};{tag.B}mMessenger", StringComparison.Ordinal));
        Check(row.Contains($"\u001b[0;38;2;{Text}mSam: hello", StringComparison.Ordinal) && row.EndsWith(VtPalette.Reset, StringComparison.Ordinal));
        var error = layout.Render(Line(ConsoleLineKind.Error, "Not sent.", tag: "", family: null), ConsoleSendState.None, 80, campbell)[0];
        Check(error.Contains($"38;2;{ErrorInk}mNot sent.", StringComparison.Ordinal));
        // A send still waiting is dim throughout; once sent, only "You → " is.
        var you = Line(ConsoleLineKind.Outgoing, "You → Sam: on my way");
        Check(layout.Render(you, ConsoleSendState.Sending, 80, campbell)[0].Contains($"38;2;{Dim}mYou → Sam: on my way", StringComparison.Ordinal));
        var sent = layout.Render(you, ConsoleSendState.Sent, 80, campbell)[0];
        Check(sent.Contains($"38;2;{Dim}mYou → \u001b[0;38;2;{Text}mSam: on my way", StringComparison.Ordinal));
        // Strong is bold, Match bold and underlined, each scheme its own inks, and no styles at all where output is not
        // a terminal.
        var spans = Line(ConsoleLineKind.Info, "top match", spans: [new ConsoleSpan("top", ConsoleTone.Strong), new ConsoleSpan(" "), new ConsoleSpan("match", ConsoleTone.Match)], wide: true, time: "");
        var strong = layout.Render(spans, ConsoleSendState.None, 80, campbell)[0];
        Check(strong.Contains("38;2;242;242;242;1mtop", StringComparison.Ordinal) && strong.Contains("38;2;249;241;165;1;4mmatch", StringComparison.Ordinal));
        Check(layout.Render(Line(ConsoleLineKind.Incoming, "Sam: hello"), ConsoleSendState.None, 80, new VtPalette("amber"))[0].Contains("38;2;255;176;0mSam: hello", StringComparison.Ordinal));
        Check(!layout.Render(spans, ConsoleSendState.None, 80, new VtPalette("campbell", styles: false))[0].Contains('\u001b'));
        var plain = layout.Render(spans, ConsoleSendState.None, 80, new VtPalette("campbell", colors: false))[0];
        Check(plain.Contains("\u001b[0;1mtop", StringComparison.Ordinal) && !plain.Contains("38;2", StringComparison.Ordinal));
        Console.WriteLine("PASS mlink terminal: inks are 24-bit SGR from the console scheme, service tags in their service color, pending sends dim");
    }

    // ---- The prompt ----

    private static Task PromptAsync() => Scenario(60, 20, async (env, session, front, device) =>
    {
        await device.TypeAsync("/hel");
        Check(front.Input == "/hel");
        Check(device.Screen.RowWith("mlink> /hel") >= 0);
        await device.PressAsync(Key(ConsoleKey.LeftArrow), Key(ConsoleKey.LeftArrow));
        await device.TypeAsync("X");
        Check(front.Input == "/hXel" && front.Caret == 3);
        var (row, column) = device.Screen.Cursor;
        Check(row == device.Screen.RowWith("mlink> /hXel") && column == "mlink> ".Length + 3);
        await device.PressAsync(Key(ConsoleKey.Home));
        Check(front.Caret == 0 && device.Screen.Cursor.Column == "mlink> ".Length);
        await device.PressAsync(Ctrl('E'), Key(ConsoleKey.Backspace));
        Check(front.Input == "/hXe" && front.Caret == 4);
        await device.PressAsync(Ctrl('U'));
        Check(front.Input == "");

        // History: Up brings back what ran; Down returns to the draft.
        await device.TypeAsync("/echo first");
        await device.PressAsync(Key(ConsoleKey.Enter));
        Check(Bodies(session).Contains("mlink> /echo first") && Bodies(session).Contains("first") && front.Input == "");
        await device.TypeAsync("/status");
        await device.PressAsync(Key(ConsoleKey.Enter));
        await device.PressAsync(Key(ConsoleKey.UpArrow));
        Check(front.Input == "/status");
        await device.PressAsync(Key(ConsoleKey.UpArrow));
        Check(front.Input == "/echo first");
        await device.PressAsync(Key(ConsoleKey.DownArrow), Key(ConsoleKey.DownArrow));
        Check(front.Input == "");

        // The gray suggestion: drawn dim after the caret, and taken by Right.
        await device.TypeAsync("/st");
        row = device.Screen.RowWith("mlink> /status");
        Check(row >= 0 && front.Input == "/st" && device.Screen.At(row, "mlink> /st".Length).Fg == Dim);
        await device.PressAsync(Key(ConsoleKey.RightArrow));
        Check(front.Input == "/status" && front.Caret == 7);
        await device.PressAsync(Ctrl('U'));

        // Tab completes, Tab again cycles through the choices shown under the prompt, Shift+Tab goes back.
        await device.TypeAsync("/th");
        await device.PressAsync(Key(ConsoleKey.Tab));
        var first = front.Input;
        Check(first is "/theme " or "/thread " && session.CompletionChoices.Count >= 2);
        Check(device.Screen.RowWith("theme  thread") > device.Screen.RowWith("mlink> /th"));
        await device.PressAsync(Key(ConsoleKey.Tab));
        Check(front.Input != first && front.Input.StartsWith("/th", StringComparison.Ordinal));
        await device.PressAsync(Key(ConsoleKey.Tab, shift: true));
        Check(front.Input == first);
        await device.PressAsync(Ctrl('U'));
        Check(device.Screen.RowWith("theme  thread") < 0);

        // Ctrl+R: bash's reverse-i-search; Enter takes the match into the prompt without running it, Esc puts the draft
        // back.
        await device.TypeAsync("draft");
        await device.PressAsync(Ctrl('R'));
        await device.TypeAsync("ech");
        Check(device.Screen.RowWith("(reverse-i-search)'ech': /echo first") >= 0);
        await device.PressAsync(Key(ConsoleKey.Escape));
        Check(front.Input == "draft");
        await device.PressAsync(Ctrl('U'));
        var lines = session.Lines.Count;
        await device.PressAsync(Ctrl('R'));
        await device.TypeAsync("sta");
        Check(device.Screen.RowWith("(reverse-i-search)'sta': /status") >= 0);
        await device.PressAsync(Key(ConsoleKey.Enter));
        Check(front.Input == "/status" && session.Lines.Count == lines);
        await device.PressAsync(Ctrl('U'));

        // A paste arrives as one batch: its Enter is a new line in the prompt, never a send, and its Tab a space.
        await device.PressAsync([.. "one".Select(KeyOf), Key(ConsoleKey.Enter), .. "two".Select(KeyOf), Key(ConsoleKey.Tab), KeyOf('x')]);
        Check(front.Input == "one\ntwo x" && session.Lines.Count == lines && device.Screen.RowWith("mlink> one↵two x") >= 0);
        await device.PressAsync(Ctrl('C'));
        Check(front.Input == "" && Bodies(session).Last() == "mlink> one two x^C");
        Console.WriteLine("PASS mlink terminal: the prompt edits, recalls history, completes and cycles with Tab, takes the gray suggestion with Right, searches with Ctrl+R");
    });

    // A paste never sends: not with a newline at its end, not in pieces, not past 4096 keys. A newline typed on its own
    // still does.
    private static Task PasteAsync() => Scenario(60, 20, async (env, session, front, device) =>
    {
        var lines = session.Lines.Count;
        await device.PressAsync([.. "/echo pasted".Select(KeyOf), Key(ConsoleKey.Enter)]);
        Check(front.Input == "/echo pasted\n" && front.Caret == 13 && session.Lines.Count == lines);
        await device.PressAsync(Ctrl('U'));

        // In pieces, one of them a lone newline: one paste while each piece comes within the grace of the last.
        front.PasteGrace = TimeSpan.FromMilliseconds(400);
        device.Arrive([.. "/echo one".Select(KeyOf)]);
        await Task.Delay(15);
        device.Arrive(Key(ConsoleKey.Enter));
        await Task.Delay(15);
        device.Arrive([.. "/echo two".Select(KeyOf), Ctrl('M')]);
        await Idle(device);
        Check(front.Input == "/echo one\n/echo two\n" && session.Lines.Count == lines);
        await device.PressAsync(Ctrl('U'));
        front.PasteGrace = TimeSpan.FromMilliseconds(30);

        // Past 4096 keys, characters beyond the first plane joined.
        var big = string.Concat(Enumerable.Repeat("abcdefgh😀 ", 500));
        await device.PressAsync([.. big.Select(KeyOf), Key(ConsoleKey.Enter)]);
        Check(front.Input == big + "\n" && session.Lines.Count == lines);
        await device.PressAsync(Ctrl('U'));
        Check(front.Input == "");

        await device.TypeAsync("/echo typed");
        await device.PressAsync(Key(ConsoleKey.Enter));
        Check(Bodies(session).Contains("typed") && front.Input == "" && env.Sender.Sends == 0);
        Console.WriteLine("PASS mlink terminal: a paste's newlines stay in the prompt, also at its end and when it comes in pieces; a newline typed alone runs the line");
    });

    private static readonly ConsoleKeyInfo[] PasteStart = [Key(ConsoleKey.Escape), .. "[200~".Select(KeyOf)], PasteEnd = [Key(ConsoleKey.Escape), .. "[201~".Select(KeyOf)];

    // A terminal that marks its pastes (bracketed paste): a newline that comes on its own, late but before the end
    // mark, is still the paste's; a lost end mark lapses. Turned on at the start and off at the end, also by what a
    // signal writes.
    private static Task FramedPasteAsync() => Scenario(60, 20, async (env, session, front, device) =>
    {
        var lines = session.Lines.Count;
        Check(device.Output().Contains("\u001b[?2004h", StringComparison.Ordinal));
        var written = new VtScreenState();
        written.Observe(device.Output());
        Check(written.Bracketed);

        await device.PressAsync([.. PasteStart, .. "/echo framed".Select(KeyOf)]);
        await Task.Delay(80);
        await device.PressAsync(Key(ConsoleKey.Enter));
        await device.PressAsync(PasteEnd);
        Check(front.Input == "/echo framed\n" && session.Lines.Count == lines && !front.Input.Contains('~'));
        await device.PressAsync(Ctrl('U'));

        // The end mark never came: past the limit, a newline typed alone runs the line again.
        front.PasteFrameLimit = TimeSpan.FromMilliseconds(50);
        await device.PressAsync([.. PasteStart, .. "/echo lost".Select(KeyOf)]);
        await Task.Delay(120);
        await device.PressAsync(Key(ConsoleKey.Enter));
        Check(Bodies(session).Contains("lost") && front.Input == "" && env.Sender.Sends == 0);
        Check(Logs.Contains("terminal paste outcome=end_mark_missing"));
        front.PasteFrameLimit = TimeSpan.FromSeconds(1);
        Console.WriteLine("PASS mlink terminal: with bracketed paste a newline that comes late inside the marks stays in the prompt, and a lost end mark lapses");
    }, frames: true, after: device =>
    {
        Check(device.Output().EndsWith("\u001b[?2004l", StringComparison.Ordinal));
        var written = new VtScreenState();
        written.Observe(device.Output());
        Check(!written.Bracketed);
    });

    // A paste in a full-screen app is text only where the app takes text (its filter line); anywhere else none of it is
    // a key, so a paste can't ask to mark a conversation read, nor answer the question, also when its y comes late
    // inside a bracketed paste. A y typed alone still answers.
    private static Task AppPasteAsync() => Scenario(80, 20, async (env, session, front, device) =>
    {
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex") with { UnreadCount = 2 });
        await env.ArriveAsync(alex, Msg("a1", alex.Id, "ping"));
        await session.SubmitAsync("/chats unread");
        await Idle(device);
        var chats = (ChatsApp)session.ActiveApp!;
        Check(chats.Selected?.Title == "Alex" && device.Screen.Alternate);
        string Bar() => device.Screen.Row(19);

        await device.PressAsync(KeyOf('r'), KeyOf('y'));
        Check(env.Reads.Marks.Count == 0 && session.ActiveApp == chats && Bar().StartsWith("Pasted text isn't used here. Press / to filter.", StringComparison.Ordinal));
        await device.PressAsync(Key(ConsoleKey.DownArrow));
        Check(!Bar().Contains("Pasted", StringComparison.Ordinal));

        await device.TypeAsync("r");
        Check(Bar().Contains("y/n", StringComparison.Ordinal));
        await device.PressAsync(KeyOf('y'), KeyOf('y'));
        Check(env.Reads.Marks.Count == 0 && Bar().StartsWith("Not marked read. Pasted text can't answer.", StringComparison.Ordinal));
        await device.TypeAsync("y");
        Check(env.Reads.Marks.Count == 0);

        // Inside the marks, a y that comes on its own is still pasted.
        await device.TypeAsync("r");
        await device.PressAsync(PasteStart);
        await device.PressAsync(KeyOf('y'));
        await device.PressAsync(PasteEnd);
        Check(env.Reads.Marks.Count == 0 && Bar().StartsWith("Not marked read.", StringComparison.Ordinal));

        // Typed, one key at a time: asked, then answered.
        await device.TypeAsync("r");
        await device.TypeAsync("y");
        var until = DateTime.UtcNow.AddSeconds(3);
        while (env.Reads.Marks.Count == 0 && DateTime.UtcNow < until) await Task.Delay(5);
        Check(env.Reads.Marks is [(var chat, "a1")] && chat == alex.Id);

        // The filter line takes a paste's text, its newline dropped and its Tab a space; the line stays open.
        await device.TypeAsync("/");
        await device.PressAsync([.. "al".Select(KeyOf), Key(ConsoleKey.Tab), KeyOf('x'), Key(ConsoleKey.Enter)]);
        Check(chats.Filter == "al x" && Bar().StartsWith("chats/al x", StringComparison.Ordinal));
        await device.PressAsync(Key(ConsoleKey.Escape));
        await device.PressAsync(Key(ConsoleKey.Escape));
        Check(session.ActiveApp is null && env.Sender.Sends == 0);
        Console.WriteLine("PASS mlink terminal: a paste in a full-screen app is never its keys: it can't mark read or answer y/n; its filter line takes the text");
    }, frames: true);

    // A long input in a short pane: the prompt area stays within the window less a row, shows the rows around the caret
    // with a dim … for the rest, and adds nothing to the scrollback as keys come.
    private static Task TallPromptAsync() => Scenario(30, 6, async (env, session, front, device) =>
    {
        List<int> Marks() => [.. Enumerable.Range(0, device.Rows).Where(r => device.Screen.Row(r) == "…")];
        await device.PressAsync([.. new string('x', 203).Select(KeyOf)]);
        var scrollback = device.Screen.Scrollback.Count;
        await device.TypeAsync("yyy");
        var (row, column) = device.Screen.Cursor;
        var marks = Marks();
        Check(device.Screen.Scrollback.Count == scrollback && front.Input == new string('x', 203) + "yyy");
        Check(device.Screen.Row(row) == "yyy" && column == 3 && marks.Count == 1 && marks[0] < row && row - marks[0] <= 4 && device.Screen.At(marks[0], 0).Fg == Dim);
        await device.PressAsync(Key(ConsoleKey.Home));
        var top = device.Screen.RowWith("mlink> xxx");
        marks = Marks();
        Check(device.Screen.Scrollback.Count == scrollback && top >= 0 && device.Screen.Cursor == (top, "mlink> ".Length) && marks.Count == 1 && marks[0] > top &&
            marks[0] - top <= 4);
        await device.PressAsync(Ctrl('E'));
        Check(device.Screen.Scrollback.Count == scrollback && device.Screen.Row(device.Screen.Cursor.Row) == "yyy");
        Console.WriteLine("PASS mlink terminal: a prompt longer than the window shows the rows around the caret within the window and leaves the scrollback alone");
    });

    // ---- The scroll ----

    private static Task ArrivalAsync() => Scenario(60, 20, async (env, session, front, device) =>
    {
        var sam = env.Add(Chat("messenger:sam", "Messenger", "Sam"));
        await device.TypeAsync("hello wor");
        await device.PressAsync(Key(ConsoleKey.LeftArrow), Key(ConsoleKey.LeftArrow));
        await env.ArriveAsync(sam, Msg("m1", sam.Id, "are you there"));
        await Idle(device);
        var line = device.Screen.RowWith("Sam: are you there");
        var prompt = device.Screen.RowWith("mlink> hello wor");
        Check(line >= 0 && prompt > line && front.Input == "hello wor" && front.Caret == 7);
        Check(device.Screen.Cursor == (prompt, "mlink> ".Length + 7));
        // Printed into the normal scrollback once, with nothing of the old prompt left behind.
        Check(device.Screen.Transcript().Count(row => row.Contains("Sam: are you there", StringComparison.Ordinal)) == 1);
        Check(device.Screen.Transcript().Count(row => row.Contains("mlink> hello", StringComparison.Ordinal)) == 1);

        // /clear clears the screen and the scrollback.
        await device.PressAsync(Ctrl('U'));
        await device.PressAsync(Ctrl('L'));
        Check(session.Lines.Count == 0 && device.Screen.Scrollback.Count == 0 && device.Screen.RowWith("Sam: are you there") < 0);
        Check(device.Screen.RowWith("mlink>") == 0);

        // With a target, "mlink:" and ">" keep the accent and the name between them takes its service's colour.
        await device.PressAsync(Ctrl('E'), Ctrl('U'));
        await device.TypeAsync("/to Sam");
        await device.PressAsync(Key(ConsoleKey.Enter));
        await Idle(device);
        var targeted = device.Screen.RowWith("mlink:Sam>");
        Check(targeted >= 0 && device.Screen.At(targeted, 0).Fg == device.Screen.At(targeted, "mlink:Sam".Length).Fg &&
            device.Screen.At(targeted, "mlink:".Length).Fg != device.Screen.At(targeted, 0).Fg);
        Console.WriteLine("PASS mlink terminal: a line arriving while typing prints above the prompt and keeps the input and caret; Ctrl+L clears the screen and scrollback; a target's name in the prompt takes its service's colour");
    });

    private static Task AppAsync() => Scenario(60, 20, async (env, session, front, device) =>
    {
        var sam = env.Add(Chat("messenger:sam", "Messenger", "Sam"));
        var app = new ProbeApp(session);
        session.ActiveApp = app;
        await Idle(device);
        Check(device.Screen.Alternate && device.Output().Contains("\u001b[?1049h", StringComparison.Ordinal));
        var written = new VtScreenState();
        written.Observe(device.Output());
        Check(written.Alternate && written.CursorHidden);
        Check(device.Screen.Row(0).StartsWith("probe", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.IsMatch(device.Screen.Row(0), @"\d\d:\d\d:\d\d$"));
        Check(device.Screen.Row(19).StartsWith("q Quit   / Filter", StringComparison.Ordinal) && app.Height == 18 && app.Width == 60);
        Check(device.Screen.Row(1) == "item 0" && device.Screen.At(1, 0).Bg == Selection && device.Screen.At(1, 59).Bg == Selection && device.Screen.At(2, 0).Bg == "");
        await device.PressAsync(Key(ConsoleKey.DownArrow));
        Check(app.Presses.Contains(new ConsoleKeyPress(ConsoleKeyKind.Down)) && device.Screen.At(2, 0).Bg == Selection && device.Screen.At(1, 0).Bg == "");
        await device.TypeAsync("x");
        Check(app.Presses.Contains(ConsoleKeyPress.Of('x')));
        // The app asks for the filter line: the bottom row edits it, Esc clears it.
        await device.TypeAsync("/");
        await device.TypeAsync("ab");
        Check(app.Filter == "ab" && device.Screen.Row(19).StartsWith("probe/ab", StringComparison.Ordinal) && device.Screen.CursorVisible);
        await device.PressAsync(Key(ConsoleKey.UpArrow));
        Check(app.Presses.Contains(new ConsoleKeyPress(ConsoleKeyKind.Up)) && app.Filter == "ab");
        await device.PressAsync(Key(ConsoleKey.Escape));
        Check(app.Filter == "" && device.Screen.Row(19).StartsWith("q Quit", StringComparison.Ordinal));
        // A line arriving under the app waits for the scroll to come back.
        await env.ArriveAsync(sam, Msg("m2", sam.Id, "while away"));
        await Idle(device);
        Check(device.Screen.Alternate && !device.Output().Contains("while away", StringComparison.Ordinal));
        await device.TypeAsync("q");
        Check(session.ActiveApp is null && !device.Screen.Alternate && device.Output().Contains("\u001b[?1049l", StringComparison.Ordinal));
        written.Observe(device.Output());
        Check(!written.Alternate && !written.CursorHidden && written.Leave() == "");
        var line = device.Screen.RowWith("Sam: while away");
        Check(line >= 0 && device.Screen.RowWith("mlink>") > line && device.Screen.CursorVisible);
        // Ctrl+C closes an app too.
        session.ActiveApp = new ProbeApp(session);
        await Idle(device);
        await device.PressAsync(Ctrl('C'));
        Check(session.ActiveApp is null && !device.Screen.Alternate);
        Console.WriteLine("PASS mlink terminal: a full-screen app takes the alternate screen with a title, a key bar, its keys and its filter line, and gives the scroll back");
    });

    private static Task ResizeAsync() => Scenario(80, 20, async (env, session, front, device) =>
    {
        Check(session.Columns == 80);
        var sam = env.Add(Chat("messenger:sam", "Messenger", "Sam"));
        device.Resize(40, 20);
        await Idle(device);
        Check(session.Columns == 40);
        await env.ArriveAsync(sam, Msg("m3", sam.Id, "a message long enough that forty columns must wrap it twice over at least"));
        await Idle(device);
        var first = device.Screen.RowWith("Sam: a message");
        Check(first >= 0 && device.Screen.Row(first + 1).StartsWith(new string(' ', 19), StringComparison.Ordinal) && device.Screen.Row(first).Length <= 40);
        device.Resize(20, 20);
        await Idle(device);
        Check(session.Columns == 30);
        var app = new ProbeApp(session);
        session.ActiveApp = app;
        await Idle(device);
        device.Resize(50, 16);
        await Idle(device);
        Check(app.Width == 50 && app.Height == 14 && device.Screen.Row(15).StartsWith("q Quit", StringComparison.Ordinal));
        session.CloseApp();
        await Idle(device);
        Console.WriteLine("PASS mlink terminal: a new size sets the session's columns, wraps new lines to it and draws the app again at it");
    });

    private static Task SendStateAsync() => Scenario(60, 20, async (env, session, front, device) =>
    {
        // Lines as the session appends them for a console send: printed dim while waiting.
        var mine = new ConsoleLineViewModel(Line(ConsoleLineKind.Outgoing, "You → Sam: on my way", seq: 1_000_000)) { SendState = ConsoleSendState.Sending };
        session.Lines.Add(mine);
        await Idle(device);
        var row = device.Screen.RowWith("You → Sam: on my way");
        var body = device.Screen.Row(row).IndexOf("Sam:", StringComparison.Ordinal);
        Check(row >= 0 && device.Screen.At(row, body).Fg == Dim);
        // Still the last line printed: drawn again in place, no longer dim.
        mine.SendState = ConsoleSendState.Sent;
        await Idle(device);
        Check(device.Screen.RowWith("You → Sam: on my way") == row && device.Screen.At(row, body).Fg == Text);
        Check(device.Screen.Transcript().Count(r => r.Contains("on my way", StringComparison.Ordinal)) == 1 && device.Screen.RowWith("sent ·") < 0);
        // Scrolled past: a short follow-up says it went; the line itself cannot be reached any more.
        var second = new ConsoleLineViewModel(Line(ConsoleLineKind.Outgoing, "You → Sam: second", seq: 1_000_001)) { SendState = ConsoleSendState.Sending };
        session.Lines.Add(second);
        session.Lines.Add(new ConsoleLineViewModel(Line(ConsoleLineKind.Info, "something else", tag: "", family: null, seq: 1_000_002)));
        await Idle(device);
        second.SendState = ConsoleSendState.Unconfirmed;
        await Idle(device);
        Check(device.Screen.RowWith("sent ·") < 0);
        second.SendState = ConsoleSendState.Sent;
        await Idle(device);
        var followUp = device.Screen.RowWith("sent · You → Sam: second");
        Check(followUp > device.Screen.RowWith("something else") && device.Screen.At(followUp, 19).Fg == Dim);
        Check(device.Screen.Transcript().Count(r => r.Contains("second", StringComparison.Ordinal)) == 2);
        Check(env.Sender.Sends == 0);
        Console.WriteLine("PASS mlink terminal: a send's line is redrawn in place while it is the last one, and gets a dim follow-up once scrolled past");
    });

    private static async Task CopyAndQuitAsync()
    {
        await Scenario(60, 20, async (env, session, front, device) =>
        {
            front.Copy("héllo ✓");
            var expected = "\u001b]52;c;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("héllo ✓")) + "\a";
            Check(TerminalFront.Osc52("héllo ✓") == expected && device.Output().Contains(expected, StringComparison.Ordinal));
            Check(device.Screen.Osc.Contains("52;c;aMOpbGxvIOKckw==") && device.Clipboard.SequenceEqual(["héllo ✓"]));
            await device.TypeAsync("/exit");
            await device.PressAsync(Key(ConsoleKey.Enter));
        }, expectEnd: true);
        await Scenario(60, 20, async (env, session, front, device) =>
        {
            await device.TypeAsync("x");
            await device.PressAsync(Ctrl('D'));
            Check(front.Input == "x");
            await device.PressAsync(Key(ConsoleKey.Backspace), Ctrl('D'));
        }, expectEnd: true);
        Console.WriteLine("PASS mlink terminal: copying writes OSC 52 (and the local clipboard on this PC), and /exit or Ctrl+D on an empty line ends the console with 0");
    }

    private static Task RedirectedAsync() => Scenario(60, 20, (env, session, front, device) =>
    {
        device.Lines("/echo piped", "/clear", "/echo after");
        device.Finish();
        return Task.CompletedTask;
    }, expectEnd: true, terminal: false, after: device =>
    {
        var output = device.Output();
        Check(!output.Contains('\u001b') && output.Contains("mlink> /echo piped\r\npiped\r\n", StringComparison.Ordinal) && output.Contains("mlink> /echo after\r\nafter\r\n", StringComparison.Ordinal));
        Check(device.Starts == 1 && device.Restores >= 1);
        Console.WriteLine("PASS mlink terminal: input and output that are not a terminal get plain lines with no prompt drawing, and the console ends with its input");
    });

    // NO_COLOR, as the terminal reports it: no color anywhere in what the front draws, bold still marks what it marked.
    private static Task NoColorAsync() => Scenario(60, 20, async (env, session, front, device) =>
    {
        await device.TypeAsync("/echo plain");
        await device.PressAsync(Key(ConsoleKey.Enter));
        await device.TypeAsync("/ec");
        var output = device.Output();
        Check(!output.Contains("38;2;", StringComparison.Ordinal) && !output.Contains("48;2;", StringComparison.Ordinal) && output.Contains("plain", StringComparison.Ordinal));
        Check(front.Input == "/ec");
        Console.WriteLine("PASS mlink terminal: with NO_COLOR the front writes no color, and the checks never take the caller's");
    }, colors: false);

    // ---- Running a scenario on mlink's own loop ----

    private static async Task Scenario(int columns, int rows, Func<Env, ConsoleSessionViewModel, TerminalFront, FakeTerminal, Task> steps,
        bool expectEnd = false, bool terminal = true, Action<FakeTerminal>? after = null, bool colors = true, bool frames = false)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                TerminalLoop.Run(async () =>
                {
                    try
                    {
                        await using var env = await Env.CreateAsync();
                        var session = env.Start();
                        var device = new FakeTerminal(columns, rows, terminal) { Colors = colors, FramesPastes = frames };
                        using var front = TerminalFront.Create(device, Log);
                        using var stop = new CancellationTokenSource();
                        var run = front.RunAsync(session, null, stop.Token);
                        await Idle(device);
                        await steps(env, session, front, device);
                        if (expectEnd) Check(await run.WaitAsync(TimeSpan.FromSeconds(3)) == 0);
                        else
                        {
                            Check(!run.IsCompleted);
                            stop.Cancel();
                            await run.WaitAsync(TimeSpan.FromSeconds(3));
                        }
                        device.Finish();
                        Check(device.Restores >= 1 && device.Screen.CursorVisible && !device.Screen.Alternate);
                        after?.Invoke(device);
                        finished.SetResult();
                    }
                    catch (Exception failure) { finished.TrySetException(failure); }
                    return 0;
                });
            }
            catch (Exception failure) { finished.TrySetException(failure); }
        }) { IsBackground = true, Name = "mlink checks loop" };
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // Every key taken by the front and every write it posted since: the reader is waiting again, and the loop has come
    // round a few times.
    private static async Task Idle(FakeTerminal device)
    {
        var until = DateTime.UtcNow.AddSeconds(3);
        while (!device.Idle)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The terminal's keys were not taken.");
            await Task.Delay(1);
        }
        for (var turn = 0; turn < 6; turn++) await Task.Yield();
    }

    private static ConsoleKeyInfo Key(ConsoleKey key, bool shift = false, bool control = false) =>
        new(key switch { ConsoleKey.Enter => '\r', ConsoleKey.Tab => '\t', ConsoleKey.Backspace => '\b', ConsoleKey.Escape => '\u001b', _ => '\0' }, key, shift, false, control);

    private static ConsoleKeyInfo Ctrl(char letter) => new((char)(letter - 'A' + 1), ConsoleKey.A + (letter - 'A'), false, false, true);

    private static ConsoleKeyInfo KeyOf(char c) => new(c,
        char.IsAsciiLetter(c) ? ConsoleKey.A + (char.ToUpperInvariant(c) - 'A') : char.IsAsciiDigit(c) ? ConsoleKey.D0 + (c - '0') : c == ' ' ? ConsoleKey.Spacebar : 0,
        char.IsUpper(c), false, false);

    private static List<string> Bodies(ConsoleSessionViewModel session) => [.. session.Lines.Select(l => l.Line.Body)];

    private static void Log(string line) { lock (Logs) Logs.Add(line); }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"mlink terminal assertion failed at MlinkTerminalChecks.cs:{line}");
    }

    // A full-screen app that records what it is given.
    private sealed class ProbeApp(IConsoleAppHost shell) : ConsoleApp(shell)
    {
        private int selected;
        public readonly List<ConsoleKeyPress> Presses = [];
        public int Width, Height;
        public override string Name => "probe";
        public override TimeSpan Refresh => TimeSpan.Zero;
        public override bool CanFilter => true;
        public override ConsoleScreen Render(int width, int height)
        {
            (Width, Height) = (width, height);
            return Screen([new ConsoleSpan("probe", ConsoleTone.Accent)],
                Fill(Enumerable.Range(0, 30).Select(i => new ConsoleRow([new ConsoleSpan("item " + i.ToString(CultureInfo.InvariantCulture))], i == selected)), height),
                ("q", "Quit"), ("/", "Filter"));
        }
        public override bool Key(ConsoleKeyPress key)
        {
            Presses.Add(key);
            switch (key.Kind)
            {
                case ConsoleKeyKind.Down: selected++; return true;
                case ConsoleKeyKind.Up: selected = Math.Max(0, selected - 1); return true;
                case ConsoleKeyKind.Char when key.Char == '/': Shell.BeginFilter(); return true;
                case ConsoleKeyKind.Char when key.Char == 'x': return true;
                default: return false;
            }
        }
    }

    // ---- A terminal in memory ----

    private sealed class FakeTerminal(int columns, int rows, bool terminal) : ITerminalDevice
    {
        // Keys pressed together are queued together, so the reader takes them as one batch, as it does a paste.
        private readonly Queue<ConsoleKeyInfo> keys = new();
        private bool finished;
        private readonly BlockingCollection<string> lines = [];
        private readonly StringBuilder output = new();
        private long returned, idleMark = -1;
        private long added;
        public readonly VtScreen Screen = new(columns, rows);
        public readonly List<string> Clipboard = [];
        public int Starts, Restores;

        // Its own, never the caller's NO_COLOR: a shell that sets it must not change what these checks see.
        public bool Colors { get; init; } = true;
        public bool FramesPastes { get; init; }
        public bool InputIsTerminal => terminal;
        public bool OutputIsTerminal => terminal;
        public int Columns { get; private set; } = columns;
        public int Rows { get; private set; } = rows;
        public event Action? Resized;
        public bool KeyAvailable { get { lock (keys) return keys.Count > 0; } }
        public bool Idle => terminal ? Interlocked.Read(ref idleMark) == Interlocked.Read(ref added) : true;

        public void Start() => Starts++;
        public void Restore() => Restores++;
        public string Output() { lock (output) return output.ToString(); }

        public void Write(string text)
        {
            lock (output) { output.Append(text); Screen.Feed(text); }
        }

        public ConsoleKeyInfo? ReadKey()
        {
            lock (keys)
            {
                // Waiting with nothing queued: every key returned before has been handed to the loop.
                if (keys.Count == 0) Interlocked.Exchange(ref idleMark, Interlocked.Read(ref returned));
                while (keys.Count == 0 && !finished) Monitor.Wait(keys);
                if (keys.Count == 0) return null;
                Interlocked.Increment(ref returned);
                return keys.Dequeue();
            }
        }

        public string? ReadLine()
        {
            try { return lines.Take(); }
            catch (InvalidOperationException) { return null; }
        }

        public bool SetLocalClipboard(string text) { Clipboard.Add(text); return true; }

        public void Resize(int nextColumns, int nextRows)
        {
            (Columns, Rows) = (nextColumns, nextRows);
            lock (output) Screen.Resize(nextColumns, nextRows);
            Resized?.Invoke();
        }

        public void Lines(params string[] text) { foreach (var line in text) lines.Add(line); }

        public void Finish()
        {
            lock (keys) { finished = true; Monitor.PulseAll(keys); }
            if (!lines.IsAddingCompleted) lines.CompleteAdding();
        }

        public async Task PressAsync(params ConsoleKeyInfo[] pressed)
        {
            Arrive(pressed);
            await MlinkTerminalChecks.Idle(this);
        }

        // Keys that arrive without waiting for them to be taken: one piece of a paste that comes in several.
        public void Arrive(params ConsoleKeyInfo[] pressed)
        {
            lock (keys)
            {
                Interlocked.Add(ref added, pressed.Length);
                foreach (var key in pressed) keys.Enqueue(key);
                Monitor.PulseAll(keys);
            }
        }

        public async Task TypeAsync(string text)
        {
            foreach (var c in text) await PressAsync(KeyOf(c));
        }
    }

    // Enough of a VT terminal to read the front's output as a screen: printing with wrap and scrolling into a
    // scrollback, CR and LF, cursor moves, erasing, SGR colors, the alternate screen, cursor visibility and OSC.
    private sealed class VtScreen
    {
        public readonly record struct Cell(string Text, string Fg, string Bg);
        private static readonly Cell Blank = new(" ", "", "");
        private int width, height, row, column;
        private bool pending, alternate;
        private (int Row, int Column) saved;
        private Cell[][] main, alt;
        private string fg = "", bg = "";
        public readonly List<string> Scrollback = [];
        public readonly List<string> Osc = [];
        public bool CursorVisible { get; private set; } = true;
        public bool Alternate => alternate;
        public (int Row, int Column) Cursor => (row, column);

        public VtScreen(int width, int height)
        {
            (this.width, this.height) = (width, height);
            main = Grid(width, height);
            alt = Grid(width, height);
        }

        private static Cell[][] Grid(int width, int height) => [.. Enumerable.Range(0, height).Select(_ => Enumerable.Repeat(Blank, width).ToArray())];
        private Cell[][] Current => alternate ? alt : main;

        public Cell At(int r, int c) => Current[r][c];
        public string Row(int r) => string.Concat(Current[r].Select(cell => cell.Text)).TrimEnd();
        // The lowest row holding the text: the prompt is at the bottom, under echoes of earlier lines.
        public int RowWith(string text)
        {
            for (var r = height - 1; r >= 0; r--) if (Row(r).Contains(text, StringComparison.Ordinal)) return r;
            return -1;
        }
        public List<string> Transcript() => [.. Scrollback, .. Enumerable.Range(0, height).Select(r => string.Concat(main[r].Select(cell => cell.Text)).TrimEnd())];

        public void Resize(int nextWidth, int nextHeight)
        {
            Cell[][] Copy(Cell[][] grid) => [.. Enumerable.Range(0, nextHeight).Select(r => Enumerable.Range(0, nextWidth).Select(c => r < height && c < width ? grid[r][c] : Blank).ToArray())];
            main = Copy(main);
            alt = Copy(alt);
            (width, height) = (nextWidth, nextHeight);
            row = Math.Min(row, height - 1);
            column = Math.Min(column, width - 1);
            pending = false;
        }

        public void Feed(string text)
        {
            for (var index = 0; index < text.Length; index++)
            {
                var c = text[index];
                if (c == '\u001b' && index + 1 < text.Length)
                {
                    if (text[index + 1] == '[')
                    {
                        var end = index + 2;
                        while (end < text.Length && text[end] is < '@' or > '~') end++;
                        Csi(text[(index + 2)..end], text[end]);
                        index = end;
                    }
                    else if (text[index + 1] == ']')
                    {
                        var end = text.IndexOf('\a', index);
                        Osc.Add(text[(index + 2)..end]);
                        index = end;
                    }
                    else index++;
                    continue;
                }
                if (c == '\r') { column = 0; pending = false; continue; }
                if (c == '\n') { LineFeed(); pending = false; continue; }
                if (c < ' ') continue;
                var length = Math.Max(1, StringInfo.GetNextTextElementLength(text, index));
                var element = text.Substring(index, length);
                index += length - 1;
                Put(element, ConsoleCells.Width(element));
            }
        }

        private void Put(string element, int cells)
        {
            if (pending) { column = 0; LineFeed(); pending = false; }
            if (column + cells > width) { column = 0; LineFeed(); }
            Current[row][column] = new Cell(element, fg, bg);
            if (cells == 2 && column + 1 < width) Current[row][column + 1] = new Cell("", fg, bg);
            column += cells;
            if (column >= width) { column = width - 1; pending = true; }
        }

        private void LineFeed()
        {
            if (row < height - 1) { row++; return; }
            var grid = Current;
            if (!alternate) Scrollback.Add(string.Concat(grid[0].Select(cell => cell.Text)).TrimEnd());
            for (var r = 0; r < height - 1; r++) grid[r] = grid[r + 1];
            grid[height - 1] = Enumerable.Repeat(Blank, width).ToArray();
        }

        private void Csi(string parameters, char final)
        {
            var priv = parameters.StartsWith('?');
            var numbers = (priv ? parameters[1..] : parameters).Split(';').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
            var n0 = numbers.Length > 0 ? numbers[0] : 0;
            var count = Math.Max(1, n0);
            switch (final)
            {
                case 'A': row = Math.Max(0, row - count); pending = false; break;
                case 'B': row = Math.Min(height - 1, row + count); pending = false; break;
                case 'C': column = Math.Min(width - 1, column + count); pending = false; break;
                case 'D': column = Math.Max(0, column - count); pending = false; break;
                case 'G': column = Math.Clamp(count - 1, 0, width - 1); pending = false; break;
                case 'H':
                    row = Math.Clamp(Math.Max(1, n0) - 1, 0, height - 1);
                    column = Math.Clamp((numbers.Length > 1 ? Math.Max(1, numbers[1]) : 1) - 1, 0, width - 1);
                    pending = false;
                    break;
                case 'J':
                    if (n0 == 3) { Scrollback.Clear(); break; }
                    for (var r = n0 == 2 ? 0 : row; r < height; r++)
                        for (var c = r == row && n0 == 0 ? column : 0; c < width; c++) Current[r][c] = Blank with { Bg = bg };
                    break;
                case 'K':
                    for (var c = column; c < width; c++) Current[row][c] = Blank with { Bg = bg };
                    break;
                case 'm': Sgr(numbers); break;
                case 'h' or 'l' when priv:
                    var on = final == 'h';
                    if (n0 == 25) CursorVisible = on;
                    if (n0 == 1049 && on != alternate)
                    {
                        if (on) { saved = (row, column); alt = Grid(width, height); alternate = true; }
                        else { alternate = false; (row, column) = saved; }
                        pending = false;
                    }
                    break;
            }
        }

        private void Sgr(int[] numbers)
        {
            for (var i = 0; i < numbers.Length; i++)
            {
                switch (numbers[i])
                {
                    case 0: fg = ""; bg = ""; break;
                    case 38 when i + 4 < numbers.Length && numbers[i + 1] == 2: fg = $"{numbers[i + 2]};{numbers[i + 3]};{numbers[i + 4]}"; i += 4; break;
                    case 48 when i + 4 < numbers.Length && numbers[i + 1] == 2: bg = $"{numbers[i + 2]};{numbers[i + 3]};{numbers[i + 4]}"; i += 4; break;
                    case 7: bg = "reverse"; break;
                }
            }
        }
    }

    // ---- The session's offline world (as the chat console's own checks build it) ----

    private static ChatSummary Chat(string id, string network, string title) =>
        new(id, "account:" + network, title, network, "single", T0, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new("me", "Me", IsSelf: true), new("them", title)], 2);

    private static ChatMessage Msg(string id, string chatId, string? text) =>
        new(id, chatId, "them", null, T0.AddSeconds(1), id, text, "text", false, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()));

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

        private Env()
        {
            State = new PrivateState(Store, Tokens);
            Merges = new MergedConversations(State);
            Stream = new ActivityStream(Peek, Tokens, Merges, null, StreamClock, launchedAt: T0.AddSeconds(-1));
            Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.Connected)], true, new Dictionary<string, ChatSummary>()));
            worker = Stream.RunAsync(action => { action(); return Task.CompletedTask; }, stop.Token);
            Outbox = new Outbox(Sender, followUpDelays: [TimeSpan.FromMinutes(10)]);
            Chats = new ChatListViewModel(Reader, State, Merges);
            Targets = new ConversationTargets(() => snapshot, Merges);
            Explicit = new ExplicitRead(Reads, Chats, Merges);
            ConsoleSender = new ConsoleSender(Sender, Outbox, Targets, Merges, Clock, Log, Replies);
        }

        public static async Task<Env> CreateAsync()
        {
            var env = new Env();
            await env.Merges.EnsureLoadedAsync();
            return env;
        }

        public ChatSummary Add(ChatSummary chat)
        {
            list.Add(chat);
            snapshot = [.. list];
            Merges.Observe(snapshot);
            return chat;
        }

        public ConsoleSessionViewModel Start()
        {
            snapshot = [.. list];
            Session = new ConsoleSessionViewModel(Stream, Targets, Explicit, ConsoleSender, Search, Merges, Host, Preferences, Clock, Log);
            Session.Attach();
            return Session;
        }

        public async Task ArriveAsync(ChatSummary chat, ChatMessage message)
        {
            Peek.Put(message);
            Stream.Offer(new AppliedBatch([new RealtimeEvent(RealtimeKind.MessageChanged, chat.Id, [message.Id], true, T0)], false,
                new Dictionary<string, ChatSummary> { [chat.Id] = chat }));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (!Session!.Lines.Any(l => l.Line.MessageId == message.Id)) await Task.Delay(5, timeout.Token);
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

    private sealed class PeekFake : IMessagePeek
    {
        private readonly Dictionary<string, ChatMessage> messages = new(StringComparer.Ordinal);
        public void Put(ChatMessage message) { lock (messages) messages[message.Id] = message; }
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            lock (messages) return ValueTask.FromResult(messages.TryGetValue(messageId, out var found) && found.ChatId == chatId ? found : null);
        }
    }

    // Counts every submission: nothing in these checks may reach it.
    private sealed class FakeSender : IMessageSender
    {
        public int Sends;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Sends);
            return Task.FromResult(new SendReceipt(chatId, "pending"));
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Resolve must not be reached from the console.");
    }

    private sealed class ThrowingReader : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("must not be read");
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("must not be read");
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("must not be read");
    }

    private sealed class Reads : IReadStateWriter
    {
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        // Recorded, never done: only a y typed alone may come here.
        public readonly List<(string ChatId, string MessageId)> Marks = [];
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            lock (Marks) Marks.Add((chatId, messageId));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHost : IConsoleHost
    {
        public ConsoleSystemStatus SystemStatus { get; set; } = new("test", []);
        public Task SetMutedAsync(ChatSummary chat, bool muted) => Task.CompletedTask;
        public void Copy(string text) { }
        public Task<HistorySnapshot?> SavedHistoryAsync(string chatId) => Task.FromResult<HistorySnapshot?>(null);
        public IReadOnlyList<string> LogSources { get; set; } = [];
        public Task<ConsoleLogRead> ReadLogAsync(string source, long from, CancellationToken cancellationToken = default) => Task.FromResult(new ConsoleLogRead([], from, false));
        public IReadOnlyList<ConsoleCheck> Checks() => [];
        public Task<ConsoleActionResult> SetArchivedAsync(ChatSummary chat, bool archived) => ConsoleActionResult.NotHere;
        public Task<ConsoleActionResult> SetPinnedAsync(ChatSummary chat, bool pinned) => ConsoleActionResult.NotHere;
        public Task<ConsoleActionResult> MarkUnreadAsync(ChatSummary chat) => ConsoleActionResult.NotHere;
        public Task<ConsoleActionResult> DeleteChatAsync(ChatSummary chat) => ConsoleActionResult.NotHere;
        public Task<ConsoleActionResult> SnoozeAsync(ChatSummary chat, DateTimeOffset? until) => ConsoleActionResult.NotHere;
        public IReadOnlyList<string> LabelNames => [];
        public Task<ConsoleActionResult> SetLabelAsync(ChatSummary chat, string label, bool on) => ConsoleActionResult.NotHere;
        public Task<ConsoleMessageMenu?> MessageMenuAsync(ChatMessage message) => Task.FromResult<ConsoleMessageMenu?>(null);
        public Task<ConsoleActionResult> ReactAsync(ConsoleMessageMenu menu, string reaction, bool remove) => ConsoleActionResult.NotHere;
        public Task<ConsoleActionResult> EditAsync(ConsoleMessageMenu menu, string text) => ConsoleActionResult.NotHere;
        public Task<ConsoleActionResult> DeleteMessageAsync(ConsoleMessageMenu menu, bool everyone) => ConsoleActionResult.NotHere;
        public Task<ConsoleActionResult> SaveMessageAsync(ChatSummary chat, ChatMessage message) => ConsoleActionResult.NotHere;
        public Task<ConsoleActionResult> RemindAsync(ChatSummary chat, ChatMessage message, DateTimeOffset at) => ConsoleActionResult.NotHere;
    }

    private sealed class FakeReplies : IMessageActions
    {
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("not from the console");
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new InvalidOperationException("must not reply");
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new InvalidOperationException("must not react");
    }

    private sealed class FakeSearch : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<SearchHit>([], false, null, null));
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("terminal-profile");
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

    // Every timer fires at once, so the stream's waits cost nothing.
    private sealed class InstantClock(DateTimeOffset start) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => start;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    // Time never moves: the session's own timers (backfill, echo holds) never fire in these checks.
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => start;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Idle();
        private sealed class Idle : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
