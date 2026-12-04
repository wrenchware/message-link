using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Acting from the console: /msgs and its message references, the conversation and message commands, the two-step
// /delete and /unsend, commands without the slash, plain text that looks like a command, --help and /grep. The rules
// they keep: each action reaches the server once with the right ids and is never retried; an unavailable capability
// calls nothing; nothing that acts runs from a chain, a pipe, an alias or !!; /msgs reads only what the server holds
// and marks nothing read; and the log never carries a message's words.
internal static partial class ChatConsoleChecks
{
    private static void ActParser()
    {
        static ConsoleCommand P(string s) => ConsoleCommandParser.Parse(s);
        Check(P("/archive Alex Smith") is ConsoleCommand.Act { Verb: "archive", Ref: "Alex Smith", Confirmed: false } && P("/archive") is ConsoleCommand.Invalid { Command: "archive" });
        Check(P("/unarchive 2") is ConsoleCommand.Act { Verb: "unarchive", Ref: "2" } && P("/pin .") is ConsoleCommand.Act { Verb: "pin", Ref: "." } &&
            P("/unpin Bob") is ConsoleCommand.Act { Verb: "unpin" } && P("/unread 3") is ConsoleCommand.Act { Verb: "unread", Ref: "3" } && P("/unread") is ConsoleCommand.Invalid);
        Check(P("/delete 3") is ConsoleCommand.Act { Verb: "delete", Ref: "3", Confirmed: false } && P("/delete 3 yes") is ConsoleCommand.Act { Verb: "delete", Ref: "3", Confirmed: true } &&
            P("/DELETE Alex Smith YES") is ConsoleCommand.Act { Ref: "Alex Smith", Confirmed: true } && P("/delete") is ConsoleCommand.Invalid && P("/delete yes") is ConsoleCommand.Invalid);
        Check(P("/unsend m2") is ConsoleCommand.Act { Verb: "unsend", Ref: "m2", Confirmed: false } && P("/unsend m2 yes") is ConsoleCommand.Act { Confirmed: true } && P("/unsend") is ConsoleCommand.Invalid { Command: "unsend" });
        Check(P("/react m3 👍") is ConsoleCommand.Act { Verb: "react", Ref: "m3", Rest: "👍" } && P("/react m3") is ConsoleCommand.Invalid { Command: "react" } && P("/react") is ConsoleCommand.Invalid);
        Check(P("/unreact ^") is ConsoleCommand.Act { Verb: "unreact", Ref: "^", Rest: "" } && P("/unreact m1 ❤️") is ConsoleCommand.Act { Rest: "❤️" } && P("/unreact") is ConsoleCommand.Invalid);
        Check(P("/like ^2") is ConsoleCommand.Act { Verb: "like", Ref: "^2" } && P("/like ^ extra") is ConsoleCommand.Invalid { Command: "like" } && P("/like") is ConsoleCommand.Invalid);
        Check(P("/edit m1 new  words") is ConsoleCommand.Act { Verb: "edit", Ref: "m1", Rest: "new  words" } && P("/edit m1") is ConsoleCommand.Invalid { Command: "edit" });
        Check(P("/copy #2") is ConsoleCommand.Act { Verb: "copy", Ref: "#2" } && P("/save m1") is ConsoleCommand.Act { Verb: "save" } && P("/copy") is ConsoleCommand.Invalid);
        Check(P("/remind m1 1h") is ConsoleCommand.Act { Verb: "remind", Ref: "m1", Rest: "1h" } && P("/remind m1") is ConsoleCommand.Invalid { Command: "remind" });
        Check(P("/label \"Alex Smith\" Family") is ConsoleCommand.Act { Verb: "label", Ref: "\"Alex Smith\"", Rest: "Family" } && P("/label Alex") is ConsoleCommand.Invalid &&
            P("/unlabel 3 Work") is ConsoleCommand.Act { Verb: "unlabel", Ref: "3", Rest: "Work" });
        Check(P("/snooze Alex Smith 1h") is ConsoleCommand.Act { Verb: "snooze", Ref: "Alex Smith", Rest: "1h" } && P("/snooze 1h") is ConsoleCommand.Invalid { Command: "snooze" });
        Check(P("/msgs") is ConsoleCommand.Act { Verb: "msgs", Ref: null } && P("/msgs 3") is ConsoleCommand.Act { Ref: "3", Rest: "" } &&
            P("/msgs Alex Smith 20") is ConsoleCommand.Act { Ref: "Alex Smith", Rest: "20" } && P("/msgs * 50") is ConsoleCommand.Act { Ref: "*", Rest: "50" } &&
            P("/messages all") is ConsoleCommand.Act { Verb: "msgs", Ref: "all" });
        // /reply quotes only a message-shaped first word; anything else is /r.
        Check(P("/reply m3 see you") is ConsoleCommand.QuotedReply { Ref: "m3", Text: "see you" } && P("/reply ^ yes") is ConsoleCommand.QuotedReply { Ref: "^" } &&
            P("/reply #2 found it") is ConsoleCommand.QuotedReply { Ref: "#2" } && P("/reply 5 minutes") is ConsoleCommand.Reply { Text: "5 minutes" } &&
            P("/reply hello") is ConsoleCommand.Reply { Text: "hello" } && P("/reply m3") is ConsoleCommand.Invalid { Command: "reply" } && P("/r m3 hi") is ConsoleCommand.Reply { Text: "m3 hi" });
        Check(P("/grep pizza") is ConsoleCommand.Tool { Name: "grep", Rest: "pizza" } && P("/grep") is ConsoleCommand.Invalid { Command: "grep" });
        Check(ConsoleCommandParser.IsMessageRef("m12") && ConsoleCommandParser.IsMessageRef("^") && ConsoleCommandParser.IsMessageRef("^2") && ConsoleCommandParser.IsMessageRef("#4") &&
            ConsoleCommandParser.IsMessageRef("4") && !ConsoleCommandParser.IsMessageRef("4", numbers: false) && !ConsoleCommandParser.IsMessageRef("mom") && !ConsoleCommandParser.IsMessageRef("m"));

        // Times for /remind and /snooze, from 13:00 UTC on 24 September.
        var now = T0.AddHours(1);
        DateTimeOffset? W(string s) => ConsoleCommandParser.When(s, now, TimeZoneInfo.Utc);
        Check(W("1h") == now.AddHours(1) && W("30m") == now.AddMinutes(30) && W("2d") == now.AddDays(2) && W("0m") is null);
        Check(W("tonight") == new DateTimeOffset(2026, 9, 24, 20, 0, 0, TimeSpan.Zero) && W("tomorrow") == new DateTimeOffset(2026, 9, 25, 8, 0, 0, TimeSpan.Zero));
        Check(W("17:30") == new DateTimeOffset(2026, 9, 24, 17, 30, 0, TimeSpan.Zero) && W("5:30pm") == W("17:30") && W("9:00") == new DateTimeOffset(2026, 9, 25, 9, 0, 0, TimeSpan.Zero));
        Check(W("17") is null && W("25:00") is null && W("someday") is null);

        // --help: any word of a command, only the last of a send.
        Check(ConsoleCatalog.HelpAsked("/delete 3 --help")?.Name == "delete" && ConsoleCatalog.HelpAsked("ls -h")?.Name == "ls" &&
            ConsoleCatalog.HelpAsked("/w Bob hi -h")?.Name == "w" && ConsoleCatalog.HelpAsked("/w Bob -h means help") is null && ConsoleCatalog.HelpAsked("/ls") is null);

        // Text that looks like a command: narrow on purpose.
        static bool Looks(string line) => ConsoleCatalog.LooksLikeCommand(line, a => a == "u", n => n == "Lauren", out _);
        Check(Looks("ls unread") && Looks("delete 3") && Looks("msgs *") && Looks("help") && Looks("ls | grep x") && Looks("react m3 👍") && Looks("u") && Looks("read Lauren"));
        Check(!Looks("Open the door when you get here") && !Looks("open the door") && !Looks("save me a seat") && !Looks("like omg") &&
            !Looks("hello there") && !Looks("r u there") && !Looks("w Bob hi") && !Looks("ls unread please now ok"));
        Check(ConsoleCatalog.LooksLikeCommand("Delete 3", _ => false, _ => false, out var word) && word == "delete");
        Console.WriteLine("PASS Console acts: every new command parses, with its errors; /reply quotes only m3, ^ and #2; times; --help; look-alike text is narrow");
    }

    // Alex on Messenger and Bob on Instagram with kept history, Vic on Google Voice with none kept.
    private static async Task<(Env Env, ConsoleSessionViewModel Session, ChatSummary Alex, ChatSummary Bob, ChatSummary Vic)> ActEnvAsync(Action<Env>? before = null)
    {
        var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex") with { UnreadCount = 2 });
        var bob = env.Add(Chat("instagram:bob", "Instagram", "Bob"));
        var vic = env.Add(Chat("gvoice:acct:vic", "Google Voice", "Vic"));
        env.Host.Saved[alex.Id] = new HistorySnapshot(alex, [
            Msg("a1", alex.Id, "dinner at 8?", at: T0.AddHours(-3)), Msg("a2", alex.Id, "sounds good", at: T0.AddHours(-2), outgoing: true),
            Msg("a3", alex.Id, "bring the wine", at: T0.AddHours(-1))], null, false, new HashSet<string>());
        env.Host.Saved[bob.Id] = new HistorySnapshot(bob, [
            Msg("b1", bob.Id, "dinner was great", at: T0.AddMinutes(-90)), Msg("b2", bob.Id, "thanks", at: T0.AddMinutes(-80), outgoing: true)],
            null, false, new HashSet<string>());
        before?.Invoke(env);
        return (env, env.Start(), alex, bob, vic);
    }

    private static (string Action, string Chat, string? Message, string? Detail)[] Acted(Env env) { lock (env.Host.Acts) return [.. env.Host.Acts]; }

    // Output bodies printed after a mark, without the echoed command lines.
    private static string[] After(ConsoleSessionViewModel session, int mark) =>
        [.. Lines(session).Skip(mark).Where(l => l.Line.Kind != ConsoleLineKind.Command).Select(l => l.Line.Body)];

    // The outbox confirms a send by looking it up (Resolve), never by sending again; resolves allows that many.
    private static void NothingReached(Env env, int resolves = 0) =>
        Check(env.Reader.Reads == 0 && env.Reads.Marks.Count == 0 && env.Reads.Asks == 0 && env.Sender.Resolves <= resolves);

    private static async Task MessageRefsAsync()
    {
        var (env, session, alex, bob, _) = await ActEnvAsync();
        await using var _env = env;
        await session.SubmitAsync("/msgs Alex");
        var bodies = Bodies(session);
        Check(bodies.Any(b => b.StartsWith("m1", StringComparison.Ordinal) && b.EndsWith("Alex: dinner at 8?", StringComparison.Ordinal)) &&
            bodies.Any(b => b.StartsWith("m2", StringComparison.Ordinal) && b.EndsWith("You: sounds good", StringComparison.Ordinal)) &&
            bodies.Any(b => b.StartsWith("m3", StringComparison.Ordinal) && b.EndsWith("Alex: bring the wine", StringComparison.Ordinal)));
        Check(env.Host.SavedReads > 0 && env.Sender.Sends == 0 && env.Sender.Permissions == 0);
        NothingReached(env);

        // mN, out of range, and a word that names no message.
        await session.SubmitAsync("/copy m3");
        Check(env.Host.Copied == "bring the wine");
        await session.SubmitAsync("/copy m4");
        Check(Bodies(session).Last() == "There's no m4. The last /msgs listed m1 to m3.");
        await session.SubmitAsync("/copy mom");
        Check(Bodies(session).Last().StartsWith("“mom” isn't a message.", StringComparison.Ordinal));
        // Too long to be a number, or ^ before something that is not one: said, not thrown.
        await session.SubmitAsync("/copy m123456789012");
        Check(Bodies(session).Last() == "There's no m123456789012. The last /msgs listed m1 to m3.");
        await session.SubmitAsync("/copy ^a");
        Check(Bodies(session).Last().StartsWith("“^a” isn't a message.", StringComparison.Ordinal));
        // ^ needs a target; then it is the newest from them, ^2 the one before, and ^3 is past what is kept.
        await session.SubmitAsync("/copy ^");
        Check(Bodies(session).Last().StartsWith("^ is the newest message from the person the prompt shows", StringComparison.Ordinal));
        await session.SubmitAsync("/to Alex");
        await session.SubmitAsync("/copy ^");
        Check(env.Host.Copied == "bring the wine");
        await session.SubmitAsync("/copy ^2");
        Check(env.Host.Copied == "dinner at 8?");
        await session.SubmitAsync("/copy ^3");
        Check(Bodies(session).Last() == "There's no ^3: 2 messages from Alex on the server.");
        // A search hit is a message by its number, or #N.
        env.Search.Hits = [new SearchHit(bob, Msg("s1", bob.Id, "found words", at: T0.AddDays(-1)))];
        await session.SubmitAsync("/search found");
        await session.SubmitAsync("/copy 1");
        Check(env.Host.Copied == "found words");
        env.Host.Copied = null;
        await session.SubmitAsync("/copy #1");
        Check(env.Host.Copied == "found words");
        await session.SubmitAsync("/copy 2");
        Check(Bodies(session).Last() == "There's no 2 in the last list. It has 1.");
        // A /ls row is a conversation, not a message.
        await session.SubmitAsync("/ls");
        await session.SubmitAsync("/copy 1");
        Check(Bodies(session).Last().Contains("is a conversation, not a message", StringComparison.Ordinal));

        // /msgs * | grep finds words in two conversations, numbered so the hits can be acted on.
        var mark = session.BufferCount;
        await session.SubmitAsync("/msgs * | grep dinner");
        var hits = After(session, mark);
        Check(hits.Length == 2 && hits.Any(h => h.Contains("Alex · Messenger", StringComparison.Ordinal) && h.EndsWith("Alex: dinner at 8?", StringComparison.Ordinal)) &&
            hits.Any(h => h.Contains("Bob · Instagram", StringComparison.Ordinal) && h.EndsWith("Bob: dinner was great", StringComparison.Ordinal)));
        var bobHit = Regex.Match(hits.Single(h => h.Contains("Bob", StringComparison.Ordinal)), @"^m\d+").Value;
        await session.SubmitAsync("/react " + bobHit + " 😂");
        Check(Acted(env) is [("react", "instagram:bob", "b1", "😂")]);
        await session.SubmitAsync("/msgs *");
        Check(Bodies(session).Last() == "1 conversation has nothing held here yet: /msgs name reads one from the server. /search words looks deeper: Messenger's full store and Google's archive.");

        // /ls * is /ls all; a grep for a name that isn't one points at /msgs * | grep.
        mark = session.BufferCount;
        await session.SubmitAsync("/ls *");
        var star = After(session, mark);
        mark = session.BufferCount;
        await session.SubmitAsync("/ls all");
        Check(star.Length > 1 && star.SequenceEqual(After(session, mark)));
        await session.SubmitAsync("/ls * | grep wine");
        Check(Bodies(session).Last() == "No conversation name matches. For words in messages, try /msgs * | grep words.");
        // Nothing of all that read a provider, marked anything read or sent anything.
        Check(env.Sender.Sends == 0 && env.Sender.Permissions == 0 && env.Replies.Replies.Count == 0);
        NothingReached(env);
        Check(BadLog() is null);
        Console.WriteLine("PASS Console refs: /msgs numbers kept messages; m3, ^, ^2, a search number and #N; out-of-range refused; /msgs * | grep acts on hits; /ls * is /ls all; nothing read or sent");
    }

    private static async Task MessageActionsAsync()
    {
        var (env, session, alex, bob, vic) = await ActEnvAsync(e =>
            e.Host.Saved["gvoice:acct:vic"] = new HistorySnapshot(Chat("gvoice:acct:vic", "Google Voice", "Vic"),
                [Msg("v1", "gvoice:acct:vic", "call me", at: T0.AddHours(-1))], null, false, new HashSet<string>()));
        await using var _env = env;
        await session.SubmitAsync("/msgs Alex");
        await session.SubmitAsync("/react m3 👍");
        Check(Acted(env) is [("react", "messenger:alex", "a3", "👍")] && Bodies(session).Last().StartsWith("Reacted 👍 to Alex's message.", StringComparison.Ordinal));
        // ❤ without its variation selector is the offered ❤️.
        await session.SubmitAsync("/react m1 ❤");
        Check(Acted(env)[^1] == ("react", "messenger:alex", "a1", "❤️"));
        var count = Acted(env).Length;
        await session.SubmitAsync("/react m1 🦄");
        Check(Acted(env).Length == count && Bodies(session).Last() == "Messenger doesn't offer 🦄 here. It offers 👍 ❤️ 😂.");
        // Where the service takes any emoji, one off its row goes as typed; words never do.
        var shortRow = env.Host.Options!;
        env.Host.Options = shortRow with { AnyReaction = true };
        await session.SubmitAsync("/react m1 🦄");
        Check(Acted(env)[^1] == ("react", "messenger:alex", "a1", "🦄"));
        count = Acted(env).Length;
        await session.SubmitAsync("/react m1 🦄🦄");
        Check(Acted(env).Length == count && Bodies(session).Last() == "No single emoji matches 🦄🦄. React with one emoji or its name, such as /react m1 heart.");
        env.Host.Options = shortRow;
        // /like is the service's own: 👍 on Messenger, ❤️ on Instagram.
        await session.SubmitAsync("/like m1");
        Check(Acted(env)[^1] == ("react", "messenger:alex", "a1", "👍"));
        await session.SubmitAsync("/msgs Bob");
        await session.SubmitAsync("/like m1");
        Check(Acted(env)[^1] == ("react", "instagram:bob", "b1", "❤️"));
        // Taking a reaction back: none, then the only one.
        count = Acted(env).Length;
        await session.SubmitAsync("/unreact m1");
        Check(Acted(env).Length == count && Bodies(session).Last() == "You haven't reacted to Bob's message.");
        env.Host.Options = new(true, ["❤️", "😂"], ["👍"], CanEdit: true, CanDeleteForMe: true, CanDeleteForEveryone: true);
        await session.SubmitAsync("/unreact m1");
        Check(Acted(env)[^1] == ("unreact", "instagram:bob", "b1", "👍"));
        // Edit: only your own, with the new words, once.
        await session.SubmitAsync("/edit m1 changed words");
        Check(Bodies(session).Last() == "Only your own messages can be edited.");
        await session.SubmitAsync("/edit m2 changed words");
        Check(Acted(env)[^1] == ("edit", "instagram:bob", "b2", "changed words"));
        // The edit length is in UTF-8 bytes, as the Meta helpers count: three emoji are 12 bytes in 6 UTF-16 units.
        env.Host.Options = env.Host.Options with { MaxEditLength = 11 };
        count = Acted(env).Length;
        await session.SubmitAsync("/edit m2 😀😀😀");
        Check(Acted(env).Length == count && Bodies(session).Last() == "That's longer than Instagram allows.");
        env.Host.Options = env.Host.Options with { MaxEditLength = 12 };
        await session.SubmitAsync("/edit m2 😀😀😀");
        Check(Acted(env)[^1] == ("edit", "instagram:bob", "b2", "😀😀😀"));
        env.Host.Options = env.Host.Options with { MaxEditLength = 65536 };
        // Save and remind are local, through the server.
        await session.SubmitAsync("/save m1");
        Check(Acted(env)[^1] == ("save", "instagram:bob", "b1", null));
        await session.SubmitAsync("/remind m1 1h");
        Check(Acted(env)[^1] == ("remind", "instagram:bob", "b1", T0.AddHours(2).ToString("O")));
        count = Acted(env).Length;
        await session.SubmitAsync("/remind m1 someday");
        Check(Acted(env).Length == count && Bodies(session).Last().StartsWith("“someday” isn't a time", StringComparison.Ordinal));

        // A capability the service doesn't have, or one the server can't say: refused plainly, nothing called.
        env.Host.OptionsFor = m => m.ChatId == "gvoice:acct:vic" ? new MessageActionOptions(false, [], []) : m.Id == "a1" ? null : env.Host.Options;
        await session.SubmitAsync("/msgs Vic");
        count = Acted(env).Length;
        await session.SubmitAsync("/react m1 👍");
        Check(Bodies(session).Last() == "Google Voice can't react to this message.");
        await session.SubmitAsync("/like m1");
        await session.SubmitAsync("/edit m1 x");
        await session.SubmitAsync("/reply m1 hello");
        Check(Bodies(session).Last() == "Google Voice can't reply to this message.");
        await session.SubmitAsync("/msgs Alex");
        await session.SubmitAsync("/react m1 👍");
        Check(Bodies(session).Last().StartsWith("Messenger can't react to this message from here right now", StringComparison.Ordinal));
        Check(Acted(env).Length == count && env.Replies.Replies.Count == 0);
        env.Host.OptionsFor = null;

        // A quoted reply goes once through the reply operation, to the quoted message's own conversation.
        await session.SubmitAsync("/reply m3 on my way");
        await Until(() => env.Replies.Replies.Count == 1);
        Check(env.Replies.Replies[0] == ("messenger:alex", "a3", "on my way") && env.Sender.Sends == 0 &&
            Lines(session).Any(l => l.Line is { Kind: ConsoleLineKind.Outgoing, Body: var body } && body.Contains("on my way", StringComparison.Ordinal)));
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(env.Replies.Replies.Count == 1);

        // An unknown outcome is said, and never tried again.
        env.Host.Next = new ConsoleActionResult(ConsoleActionOutcome.Unknown);
        count = Acted(env).Length;
        await session.SubmitAsync("/react m1 😂");
        Check(Acted(env).Length == count + 1 && Bodies(session).Last().Contains("The outcome is unknown.", StringComparison.Ordinal));
        env.Host.Next = new ConsoleActionResult(ConsoleActionOutcome.Refused, "Reconnect before changing this message.");
        await session.SubmitAsync("/edit m2 again");
        Check(Bodies(session).Last() == "Reconnect before changing this message." && Acted(env).Length == count + 2);
        env.Host.Next = ConsoleActionResult.Done;

        NothingReached(env, resolves: 10);
        Check(BadLog() is null);
        lock (Logs) Check(!Logs.Any(l => l.Contains("wine", StringComparison.Ordinal) || l.Contains("changed words", StringComparison.Ordinal) ||
            l.Contains("on my way", StringComparison.Ordinal) || l.Contains("Alex", StringComparison.Ordinal)));
        Console.WriteLine("PASS Console message actions: react, like, unreact, edit, save, remind and a quoted reply each reach the host or reply operation once; an absent capability calls nothing; no words in the log");
    }

    private static async Task ConversationActionsAsync()
    {
        var (env, session, alex, bob, vic) = await ActEnvAsync();
        await using var _env = env;
        await session.SubmitAsync("/archive Alex");
        Check(Acted(env) is [("archive", "messenger:alex", null, null)] && Bodies(session).Last() == "Archived Alex on Messenger.");
        await session.SubmitAsync("/archive Bob");
        Check(Acted(env)[^1] == ("archive", "instagram:bob", null, null) && Bodies(session).Last() == "Archived Bob in Message Link (Instagram can't archive from Message Link).");
        await session.SubmitAsync("/pin Vic");
        Check(Acted(env)[^1] == ("pin", "gvoice:acct:vic", null, null) && Bodies(session).Last() == "Pinned Vic in Message Link.");
        // Mark as unread only where nothing is unread, as the menu offers it.
        var count = Acted(env).Length;
        await session.SubmitAsync("/unread Alex");
        Check(Acted(env).Length == count && Bodies(session).Last() == "Alex already has unread messages.");
        await session.SubmitAsync("/unread Bob");
        Check(Acted(env)[^1] == ("unread", "instagram:bob", null, null));
        await session.SubmitAsync("/label Bob family");
        Check(Acted(env)[^1] == ("label", "instagram:bob", null, "Family"));
        count = Acted(env).Length;
        await session.SubmitAsync("/label Bob Nope");
        Check(Acted(env).Length == count && Bodies(session).Last() == "There's no label called “Nope”. Yours: Family, Work.");
        // No book loaded is refused in the window's words, not taken for no labels.
        env.Host.LabelsAvailable = false;
        await session.SubmitAsync("/label Bob Family");
        Check(Acted(env).Length == count && Bodies(session).Last() == LabelStore.Refused);
        env.Host.LabelsAvailable = true;
        await session.SubmitAsync("/snooze Bob 1h");
        Check(Acted(env)[^1] == ("snooze", "instagram:bob", null, T0.AddHours(2).ToString("O")));
        await session.SubmitAsync("/snooze Bob off");
        Check(Acted(env)[^1] == ("snooze", "instagram:bob", null, null));
        // A number from the last list.
        await session.SubmitAsync("/ls instagram");
        await session.SubmitAsync("/unpin 1");
        Check(Bodies(session).Last() == "Bob isn't pinned.");
        // What the app says when it can't, or refuses.
        env.Host.Next = ConsoleActionResult.Unavailable;
        await session.SubmitAsync("/pin Bob");
        Check(Bodies(session).Last() == "/pin isn't available here.");
        env.Host.Next = new ConsoleActionResult(ConsoleActionOutcome.Refused, "Could not change this conversation. Check your phone before trying again.");
        await session.SubmitAsync("/archive Vic");
        Check(Bodies(session).Last() == "Could not change this conversation. Check your phone before trying again.");
        env.Host.Next = ConsoleActionResult.Done;
        Check(env.Sender.Sends == 0);
        NothingReached(env);
        Check(BadLog() is null);
        Console.WriteLine("PASS Console conversation actions: archive (on the service, or in Message Link for Instagram), pin, unread, label and snooze each call the host once with the right id");
    }

    private static async Task ConfirmationsAsync()
    {
        var (env, session, alex, bob, vic) = await ActEnvAsync();
        await using var _env = env;
        // Step one says what will happen, in the app's words, and does nothing.
        await session.SubmitAsync("/delete Alex");
        Check(Acted(env).Length == 0 && Bodies(session).Contains("Delete this conversation? “Alex” will be deleted from Messenger, along with the history Message Link keeps of it. This can't be undone.") &&
            Bodies(session).Last() == "Type /delete Alex yes within 60 seconds to delete it.");
        await session.SubmitAsync("/delete Alex yes");
        Check(Acted(env) is [("delete_chat", "messenger:alex", null, null)] && Bodies(session).Last() == "Deleted Alex.");
        // Used once: the same yes again does nothing.
        await session.SubmitAsync("/delete Alex yes");
        Check(Acted(env).Length == 1 && Bodies(session).Last().StartsWith("Nothing is waiting for that yes.", StringComparison.Ordinal));
        // Too late.
        await session.SubmitAsync("/delete Vic");
        env.Clock.Advance(TimeSpan.FromSeconds(61));
        await session.SubmitAsync("/delete Vic yes");
        Check(Acted(env).Length == 1 && Bodies(session).Last() == "That waited more than 60 seconds. Type /delete Vic again.");
        // A yes for something else.
        await session.SubmitAsync("/delete Vic");
        await session.SubmitAsync("/delete Alex yes");
        Check(Acted(env).Length == 1 && Bodies(session).Last().StartsWith("Nothing is waiting for that yes.", StringComparison.Ordinal));
        // The same words naming something else by then: the list changed under "1".
        await session.SubmitAsync("/ls messenger");
        await session.SubmitAsync("/delete 1");
        await session.SubmitAsync("/ls voice");
        await session.SubmitAsync("/delete 1 yes");
        Check(Acted(env).Length == 1 && Bodies(session).Last().StartsWith("1 means something else now", StringComparison.Ordinal));
        // Where the menu offers no Delete, nothing is asked.
        await session.SubmitAsync("/delete Bob");
        Check(Bodies(session).Last() == "Instagram conversations can't be deleted from Message Link.");

        // Messages: delete for me; unsend (for everyone) only your own.
        await session.SubmitAsync("/msgs Alex");
        await session.SubmitAsync("/delete m1");
        Check(Acted(env).Length == 1 && Bodies(session).Any(b => b.StartsWith("Delete for me: Remove this message only for your account? Other participants keep their copy.", StringComparison.Ordinal)));
        await session.SubmitAsync("/delete m1 yes");
        Check(Acted(env)[^1] == ("delete_me", "messenger:alex", "a1", null));
        await session.SubmitAsync("/unsend m1");
        Check(Acted(env).Length == 2 && Bodies(session).Last().StartsWith("Only your own messages can be unsent.", StringComparison.Ordinal));
        await session.SubmitAsync("/unsend m2");
        Check(Bodies(session).Any(b => b.StartsWith("Delete for everyone: Request removal of this message for everyone in the conversation?", StringComparison.Ordinal)) &&
            Bodies(session).Last() == "Type /unsend m2 yes within 60 seconds to unsend it.");
        await session.SubmitAsync("/unsend m2 yes");
        Check(Acted(env)[^1] == ("delete_everyone", "messenger:alex", "a2", null) && Acted(env).Length == 3);
        await session.SubmitAsync("/unsend m2 yes");
        Check(Acted(env).Length == 3);
        // A delete /unsend would do needs the service to offer it.
        env.Host.Options = new(true, ["👍"], [], CanDeleteForMe: true, CanDeleteForEveryone: false);
        await session.SubmitAsync("/unsend m2");
        Check(Bodies(session).Last() == "Messenger can't unsend this message." && Acted(env).Length == 3);
        // Where only for everyone is offered, /delete says so in the menu's words.
        env.Host.Options = new(true, ["👍"], [], CanDeleteForMe: false, CanDeleteForEveryone: true);
        await session.SubmitAsync("/delete m2");
        Check(Bodies(session).Any(b => b.StartsWith("Delete for everyone:", StringComparison.Ordinal)) && Acted(env).Length == 3);
        Check(env.Sender.Sends == 0);
        NothingReached(env);
        Check(BadLog() is null);
        Console.WriteLine("PASS Console /delete and /unsend: nothing without yes, yes only once, only within 60 s, only for the same thing; the app's own wording");
    }

    // /block and /notspam: offered only where ConversationActions offers them, /block in two steps with the menu's own
    // words.
    private static async Task BlockAndNotSpamAsync()
    {
        var (env, session, _, _, _) = await ActEnvAsync(env =>
        {
            env.Add(Chat("google-direct:gina", "Google Messages", "Gina"));
            env.Add(Chat("google-direct:team", "Google Messages", "Team", group: true));
            env.Add(Chat("google-direct:sam", "Google Messages", "Sam") with { IsSpam = true });
        });
        await using var _env = env;
        await session.SubmitAsync("/block Gina");
        Check(Acted(env).Length == 0 && Bodies(session).Contains("Block and report spam? " + ConversationActions.BlockQuestion) &&
            Bodies(session).Last() == "Type /block Gina yes within 60 seconds to block it.");
        await session.SubmitAsync("/block Gina yes");
        Check(Acted(env) is [("block", "google-direct:gina", null, null)] && Bodies(session).Last() == "Blocked Gina and reported it as spam. It's in Spam now.");
        await session.SubmitAsync("/block Gina yes");
        Check(Acted(env).Length == 1 && Bodies(session).Last().StartsWith("Nothing is waiting for that yes.", StringComparison.Ordinal));
        // Not offered: nothing asked, nothing called.
        await session.SubmitAsync("/block Alex");
        Check(Bodies(session).Last() == "Messenger conversations can't be blocked from Message Link.");
        await session.SubmitAsync("/block Team");
        Check(Bodies(session).Last() == "Only one person's conversation can be blocked, not a group or a call.");
        await session.SubmitAsync("/block Bob yes");
        Check(Acted(env).Length == 1 && Bodies(session).Last() == "Instagram conversations can't be blocked from Message Link.");
        // Spam is left out of names everywhere else; /ls spam numbers it, and /notspam takes the number or a name in
        // Spam.
        await session.SubmitAsync("/notspam Gina");
        Check(Acted(env).Length == 1 && Bodies(session).Last() == "Nothing in Spam is called “Gina”. /ls spam numbers what's there.");
        await session.SubmitAsync("/ls spam");
        Check(Bodies(session).Any(b => b.Contains("Sam", StringComparison.Ordinal)) && !Bodies(session).Skip(Bodies(session).Count - 3).Any(b => b.Contains("Gina", StringComparison.Ordinal)));
        await session.SubmitAsync("/notspam 1");
        Check(Acted(env)[^1] == ("notspam", "google-direct:sam", null, null) && Bodies(session).Last() == "Moved Sam out of Spam.");
        await session.SubmitAsync("/notspam sam");
        Check(Acted(env).Length == 3 && Acted(env)[^1].Chat == "google-direct:sam");
        // The server's refusal is said in its words, never retried.
        env.Host.Next = new ConsoleActionResult(ConsoleActionOutcome.Refused, "Google Messages didn't move it.");
        await session.SubmitAsync("/notspam Sam");
        Check(Acted(env).Length == 4 && Bodies(session).Last() == "Google Messages didn't move it.");
        env.Host.Next = ConsoleActionResult.Done;
        Check(env.Sender.Sends == 0);
        NothingReached(env);
        Check(BadLog() is null);
        Console.WriteLine("PASS Console /block and /notspam: offered where the menu offers them, /block only on yes within 60 s, spam named by /ls spam or its name");
    }

    private static async Task ActsAloneAsync()
    {
        var (env, session, alex, _, _) = await ActEnvAsync(e => e.Preferences.SavedAliases["arc"] = "/archive Alex");
        await using var _env = env;
        var suggested = new List<string>();
        session.InputSuggested += suggested.Add;
        var refused = "/archive changes a conversation or a message, so it runs only typed on a line of its own: not in a chain, a pipe or an alias.";
        var mark = session.BufferCount;
        await session.SubmitAsync("/echo first; /archive Alex");
        Check(Acted(env).Length == 0 && Bodies(session).Last() == refused && !After(session, mark).Contains("first"));
        await session.SubmitAsync("/archive Alex | grep x");
        Check(Acted(env).Length == 0 && Bodies(session).Last() == refused);
        await session.SubmitAsync("/msgs Alex");
        await session.SubmitAsync("/react m1 👍 && /ls");
        Check(Acted(env).Length == 0 && Bodies(session).Last().StartsWith("/react changes a conversation", StringComparison.Ordinal));
        // An alias can't hold one: refused when made, and one saved some other way is never loaded.
        await session.SubmitAsync("/alias pinit=/pin Alex");
        Check(Bodies(session).Last().StartsWith("Aliases can't change conversations or messages", StringComparison.Ordinal));
        await session.SubmitAsync("/arc");
        Check(Acted(env).Length == 0 && Bodies(session).Last().StartsWith("Unknown command /arc", StringComparison.Ordinal));
        // The yes step of a delete is no different.
        await session.SubmitAsync("/delete Alex");
        await session.SubmitAsync("/echo ok; /delete Alex yes");
        Check(Acted(env).Length == 0);
        // !! puts an act back in the prompt rather than doing it again.
        await session.SubmitAsync("/pin Alex");
        Check(Acted(env).Length == 1);
        await session.SubmitAsync("!!");
        Check(Acted(env).Length == 1 && suggested.SequenceEqual(["/pin Alex"]));
        Check(ConsoleSessionViewModel.AliasProblem("x", "/react m1 👍") is not null && ConsoleSessionViewModel.AliasProblem("x", "/msgs * | grep x") is null);
        Check(BadLog() is null);
        Console.WriteLine("PASS Console acts run alone: a chain, a pipe or an alias with one runs none of it; !! only puts it back in the prompt");
    }

    private static async Task CommandModeAsync()
    {
        var (env, session, alex, bob, _) = await ActEnvAsync();
        await using var _env = env;
        Check(session.Prompt == "mlink>" && Bodies(session).Contains(ConsoleSessionViewModel.Banner) && ConsoleSessionViewModel.Banner.Contains("without the /", StringComparison.Ordinal));
        // With no one selected, a line starting with a command runs it.
        await session.SubmitAsync("ls unread");
        Check(Bodies(session).Any(b => b == "mlink> /ls unread") && Bodies(session).Any(b => b.Contains("Alex", StringComparison.Ordinal) && b.Contains("2", StringComparison.Ordinal)));
        await session.SubmitAsync("man ls");
        Check(Bodies(session).Any(b => b.StartsWith("LS(1)", StringComparison.Ordinal)));
        await session.SubmitAsync("msgs Alex");
        Check(Bodies(session).Any(b => b.EndsWith("Alex: bring the wine", StringComparison.Ordinal)));
        await session.SubmitAsync("help");
        Check(Bodies(session).Any(b => b.StartsWith("MANAGE", StringComparison.Ordinal) && b.Contains("archive", StringComparison.Ordinal)));
        Check(session.Synopsis("ls un") is { Synopsis: "/ls [view|name]" });
        // A near miss gets the no-target error and a hint; a send still needs its slash.
        await session.SubmitAsync("lss unread");
        Check(Bodies(session).Last() == "No one is selected. Use /r to reply or /w name message. Did you mean ls?");
        await session.SubmitAsync("w Bob hi");
        Check(Bodies(session).Last().StartsWith("No one is selected.", StringComparison.Ordinal) && env.Sender.Sends == 0 && env.Sender.Permissions == 0);
        // Acting without the slash is the same as with it: delete still asks first.
        await session.SubmitAsync("delete Alex");
        Check(Acted(env).Length == 0 && Bodies(session).Last() == "Type /delete Alex yes within 60 seconds to delete it.");
        await session.SubmitAsync("delete Alex yes");
        Check(Acted(env) is [("delete_chat", "messenger:alex", null, null)]);
        Check(env.Sender.Sends == 0);
        Check(BadLog() is null);
        Console.WriteLine("PASS Console command mode: with no one selected, ls, man, msgs and help run without the slash; a near miss is suggested; sends still need it; delete still asks");
    }

    private static async Task LookalikeAsync()
    {
        var (env, session, alex, _, _) = await ActEnvAsync();
        await using var _env = env;
        var suggested = new List<string>();
        session.InputSuggested += suggested.Add;
        await session.SubmitAsync("/to Alex");
        // Held once: nothing sent, the words back in the prompt, and what Enter will do.
        await session.SubmitAsync("ls unread");
        Check(env.Sender.Sends == 0 && env.Sender.Permissions == 0 && suggested.SequenceEqual(["ls unread"]) &&
            Bodies(session).Last() == "That looks like the ls command. Enter again sends it to Alex on Messenger; /ls runs it; /to off leaves Alex.");
        // Enter again on the same words sends them, once.
        session.InputChanged("");
        session.InputChanged("ls unread");
        await session.SubmitAsync("ls unread");
        await Until(() => env.Sender.Sends == 1);
        // An edited line warns again.
        await session.SubmitAsync("ls unread");
        session.InputChanged("ls unrea");
        session.InputChanged("ls unread");
        await session.SubmitAsync("ls unread");
        Check(env.Sender.Sends == 1 && suggested.Count == 3);
        // And so does one entered again too late.
        env.Clock.Advance(TimeSpan.FromSeconds(16));
        await session.SubmitAsync("ls unread");
        Check(env.Sender.Sends == 1 && suggested.Count == 4);
        // A sentence goes at once.
        await session.SubmitAsync("Open the door when you get here");
        await Until(() => env.Sender.Sends == 2);
        // "delete 3" to a target never runs delete: held, then sent as words.
        await session.SubmitAsync("delete 3");
        Check(env.Sender.Sends == 2 && Acted(env).Length == 0 && Bodies(session).Last().StartsWith("That looks like the delete command.", StringComparison.Ordinal));
        await session.SubmitAsync("delete 3");
        await Until(() => env.Sender.Sends == 3);
        Check(Acted(env).Length == 0 && !Bodies(session).Any(b => b.StartsWith("Type /delete", StringComparison.Ordinal)));
        // An explicit send is never held.
        await session.SubmitAsync("/w Alex ls unread");
        await Until(() => env.Sender.Sends == 4);
        Check(Acted(env).Length == 0 && BadLog() is null);
        Console.WriteLine("PASS Console look-alike text: held once with what Enter will do; Enter again sends once; an edit or 15 s warns again; sentences and /w go at once; delete 3 never deletes");
    }

    private static async Task GrepAndHelpAsync()
    {
        var (env, session, alex, bob, _) = await ActEnvAsync();
        await using var _env = env;
        await env.ArriveAsync(alex, Msg("g1", alex.Id, "pizza tonight?", at: T0.AddSeconds(5)));
        await env.ArriveAsync(bob, Msg("g2", bob.Id, "Pizza party", at: T0.AddSeconds(6)));
        var mark = session.BufferCount;
        await session.SubmitAsync("/grep pizza");
        Check(After(session, mark) is [var one, var two] && one.Contains("pizza tonight?", StringComparison.Ordinal) && two.Contains("Pizza party", StringComparison.Ordinal));
        mark = session.BufferCount;
        await session.SubmitAsync("/grep Pizza");
        // Smart case: a capital makes it exact (the earlier /grep output is in the scroll too, so it matches again).
        Check(After(session, mark) is { Length: > 0 } exact && exact.All(l => l.Contains("Pizza party", StringComparison.Ordinal)));
        await session.SubmitAsync("/grep zzz");
        Check(Bodies(session).Last().StartsWith("No lines in the scroll match.", StringComparison.Ordinal));
        // /msgs | grep searches one conversation's kept words.
        mark = session.BufferCount;
        await session.SubmitAsync("/msgs Alex | grep wine");
        Check(After(session, mark) is [var wine] && wine.EndsWith("Alex: bring the wine", StringComparison.Ordinal));

        // --help shows the manual and never runs the command, mutating or sending.
        await session.SubmitAsync("/delete Alex --help");
        Check(Bodies(session).Any(b => b.StartsWith("DELETE(1)", StringComparison.Ordinal)) && Bodies(session).Any(b => b.Contains("can't be undone", StringComparison.Ordinal)));
        await session.SubmitAsync("/delete Alex yes");
        Check(Bodies(session).Last().StartsWith("Nothing is waiting for that yes.", StringComparison.Ordinal));
        await session.SubmitAsync("/react m1 👍 -h");
        Check(Bodies(session).Any(b => b.StartsWith("REACT(1)", StringComparison.Ordinal)) && Bodies(session).Any(b => b.Contains("Everyone in the conversation sees your reaction.", StringComparison.Ordinal)));
        await session.SubmitAsync("ls -h");
        Check(Bodies(session).Last().StartsWith("    /ls", StringComparison.Ordinal) || Bodies(session).Any(b => b.StartsWith("LS(1)", StringComparison.Ordinal)));
        await session.SubmitAsync("/w Alex see you --help");
        Check(Bodies(session).Any(b => b.StartsWith("W(1)", StringComparison.Ordinal)) && env.Sender.Sends == 0 && env.Sender.Permissions == 0);
        Check(Acted(env).Length == 0 && env.Replies.Replies.Count == 0);
        // Tab offers message references and reactions.
        await session.SubmitAsync("/msgs Alex");
        Check(session.Complete("/react m", 8, false).Input.StartsWith("/react m", StringComparison.Ordinal) && session.CompletionChoices.Contains("m1"));
        Check(session.Complete("/react m1 ", 10, false).Input == "/react m1 👍 " && session.Complete("/remind m1 to", 13, false).Input == "/remind m1 tonight ");
        // A line starting // is text to send, not a command: Tab leaves it alone.
        Check(session.Complete("//react m1 ", 11, false).Input == "//react m1 ");
        NothingReached(env);
        Check(BadLog() is null);
        Console.WriteLine("PASS Console /grep searches the scroll with smart case; /msgs | grep; --help and -h show the manual and run nothing; Tab offers m3 and reactions");
    }
}
