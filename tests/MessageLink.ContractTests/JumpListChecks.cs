using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// The taskbar jump list's suggestions and pictures: what ranks a conversation, what is never suggested, how the record
// of sends and opens is kept, and the .ico container Windows reads the pictures from.
internal static class JumpListChecks
{
    public static void Run()
    {
        var now = new DateTimeOffset(2026, 10, 7, 18, 0, 0, TimeSpan.FromHours(-4)); // a Wednesday, 6 pm
        ChatSummary Chat(string id, DateTimeOffset? last = null, bool pinned = false, bool archived = false, bool spam = false, bool readOnly = false, string? mergedInto = null) =>
            new(id, "account", "Name " + id, "Google Messages", "single", last ?? now.AddDays(-1), 0, false, pinned, archived, readOnly, null, null, [],
                null, mergedInto, ChatCapabilities.Unknown, [], 2, IsSpam: spam);
        ActivityEvent Sent(string id, double daysAgo, double hourOffset = 0) => new(id, now.AddDays(-daysAgo).AddHours(hourOffset), ConversationActivityKind.Sent);
        string Same(string id) => id;
        var none = new HashSet<string>(StringComparer.Ordinal);

        // Frequency: more sends rank higher; three are suggested.
        var chats = new[] { Chat("google-direct:a"), Chat("google-direct:b"), Chat("google-direct:c"), Chat("google-direct:d") };
        var events = new List<ActivityEvent>();
        for (var i = 0; i < 5; i++) events.Add(Sent("google-direct:a", 1 + i * 0.1));
        for (var i = 0; i < 3; i++) events.Add(Sent("google-direct:b", 1 + i * 0.1));
        events.Add(Sent("google-direct:c", 1));
        var ranked = ConversationSuggestions.Rank(events, chats, Same, none, now);
        Check(ranked.Select(chat => chat.Id).SequenceEqual(["google-direct:a", "google-direct:b", "google-direct:c"]));
        Console.WriteLine("PASS Jump list suggestions: the conversations you message most, three of them");

        // Recency: the same count a month ago loses to a few sends this week.
        var old = Enumerable.Range(0, 6).Select(i => Sent("google-direct:a", 30 + i * 0.1)).Concat(Enumerable.Range(0, 3).Select(i => Sent("google-direct:b", 1 + i * 0.1))).ToArray();
        Check(ConversationSuggestions.Rank(old, chats, Same, none, now)[0].Id == "google-direct:b");
        // Time of day: equal sends, one person always at about this hour, the other in the morning.
        var timed = Enumerable.Range(1, 4).SelectMany(day => new[] { Sent("google-direct:a", day, -8), Sent("google-direct:b", day) }).ToArray();
        Check(ConversationSuggestions.Rank(timed, chats, Same, none, now)[0].Id == "google-direct:b");
        Check(ConversationSuggestions.Weight(Sent("x", 0), now) > ConversationSuggestions.Weight(Sent("x", 0, -8), now));
        // Opens count, but a send counts more.
        var opened = new[] { new ActivityEvent("google-direct:a", now.AddDays(-1), ConversationActivityKind.Opened), Sent("google-direct:b", 1) };
        Check(ConversationSuggestions.Rank(opened, chats, Same, none, now)[0].Id == "google-direct:b");
        Console.WriteLine("PASS Jump list suggestions favour this week, this time of day, and sends over opens");

        // Never suggested: pinned (already in the list), archived, spam, a member shown inside its merged conversation
        // (its sends count for the merged one), or anything past the six-week window.
        var mixed = new[] { Chat("google-direct:pinned", pinned: true), Chat("google-direct:archived", archived: true), Chat("google-direct:spam", spam: true),
            Chat("merged:1"), Chat("google-direct:ok") };
        var sends = new[] { Sent("google-direct:pinned", 1), Sent("google-direct:archived", 1), Sent("google-direct:spam", 1), Sent("google-direct:member", 1),
            Sent("google-direct:member", 1.1), Sent("google-direct:ok", 50) };
        string Display(string id) => id == "google-direct:member" ? "merged:1" : id;
        var exclude = new HashSet<string>(["google-direct:pinned"], StringComparer.Ordinal);
        var picked = ConversationSuggestions.Rank(sends, mixed, Display, exclude, now).Select(chat => chat.Id).ToArray();
        Check(picked[0] == "merged:1" && !picked.Contains("google-direct:pinned") && !picked.Contains("google-direct:archived") && !picked.Contains("google-direct:spam"));
        Console.WriteLine("PASS Jump list suggestions leave out pins, archive and spam, and count a member's sends for its merged conversation");

        // Cold start: no record yet, so the most recently active conversations fill in; read-only ones (short codes)
        // and ones quiet for over six weeks do not.
        var cold = new[] { Chat("google-direct:1", now.AddHours(-1)), Chat("google-direct:2", now.AddHours(-3)), Chat("google-direct:code", now.AddMinutes(-5), readOnly: true),
            Chat("google-direct:3", now.AddDays(-2)), Chat("google-direct:4", now.AddDays(-60)) };
        Check(ConversationSuggestions.Rank([], cold, Same, none, now).Select(chat => chat.Id).SequenceEqual(["google-direct:1", "google-direct:2", "google-direct:3"]));
        Check(ConversationSuggestions.Rank([Sent("google-direct:3", 2)], cold, Same, none, now)[0].Id == "google-direct:3");
        Check(ConversationSuggestions.Rank(events, chats, Same, none, now, count: 0).Count == 0);
        Console.WriteLine("PASS Jump list suggestions fall back to recent conversations until there is a record");

        // The record: an open repeated within ten minutes is one open; sends always count; old and future events
        // trimmed.
        var log = new ConversationActivityLog();
        Check(log.Add(new("google-direct:a", now, ConversationActivityKind.Opened)) && !log.Add(new("google-direct:a", now.AddMinutes(5), ConversationActivityKind.Opened)));
        Check(log.Add(new("google-direct:b", now.AddMinutes(5), ConversationActivityKind.Opened)) && log.Add(new("google-direct:a", now.AddMinutes(11), ConversationActivityKind.Opened)));
        Check(log.Add(Sent("google-direct:a", 0)) && log.Add(Sent("google-direct:a", 0)) && !log.Add(new("", now, ConversationActivityKind.Sent)));
        Check(log.Events.Count == 5);
        log.Load([Sent("google-direct:z", 3), Sent("google-direct:y", 60), new("google-direct:x", now.AddDays(1), ConversationActivityKind.Sent)], now.AddMinutes(11));
        Check(log.Events.Count == 6 && log.Events[0].ChatId == "google-direct:z" && log.Events.All(e => e.ChatId is not ("google-direct:y" or "google-direct:x")));
        Check(ConversationSuggestions.Trim(Enumerable.Range(0, 2500).Select(i => Sent("google-direct:a", i / 100.0)), now).Count == ConversationSuggestions.MaxEvents);
        Console.WriteLine("PASS Jump list activity: repeated opens count once, sends always, and the record keeps six weeks");

        // The .ico: a header, one 16-byte entry per size (256 written as 0), and the PNGs in order.
        byte[] Png(int length) => [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, .. new byte[length]];
        var icon = IconFile.FromPngs([(16, Png(10)), (256, Png(20))]);
        Check(icon[0] == 0 && icon[1] == 0 && icon[2] == 1 && icon[3] == 0 && icon[4] == 2 && icon[5] == 0);
        Check(icon[6] == 16 && icon[7] == 16 && icon[22] == 0 && icon[23] == 0);
        Check(BitConverter.ToUInt32(icon, 6 + 8) == 18 && BitConverter.ToUInt32(icon, 6 + 12) == 38 && BitConverter.ToUInt32(icon, 22 + 12) == 56);
        Check(icon.Length == 38 + 18 + 28 && icon[38] == 0x89 && icon[56] == 0x89);
        Check(Throws(() => IconFile.FromPngs([])) && Throws(() => IconFile.FromPngs([(300, Png(4))])) && Throws(() => IconFile.FromPngs([(16, new byte[12])])));
        Console.WriteLine("PASS Jump list pictures are .ico files of PNG images, one entry per size");
        Fitting();
        SavedSignature();
        OwnFolder();
    }

    // Explorer starts a row as the program and its argument, without the copy's MESSAGELINK_DATA_ROOT, so a row of a copy
    // with a folder of its own would start a plain copy on the default data folder. Only a copy on the default folder keeps a
    // list. One with its own folder withdraws the list its folder records committing, but only unpackaged: a package's copy
    // shares the installed package's list. A sample of the installed program has a new folder, so it never withdraws that list.
    private static void OwnFolder()
    {
        var path = MessageLink.App.Services.AppPaths.Combine("jump-list-own-folder", "jump-list.sha256");
        var directory = Path.GetDirectoryName(path)!;
        var record = new MessageLink.App.Services.ShownJumpList(path);
        Check(!record.Recorded);
        foreach (var packaged in new[] { false, true })
        foreach (var recorded in new[] { false, true })
            Check(MessageLink.App.Services.ShownJumpList.Part(ownFolder: false, packaged, recorded) == MessageLink.App.Services.JumpListPart.Kept);
        Check(MessageLink.App.Services.ShownJumpList.Part(ownFolder: true, packaged: false, recorded: false) == MessageLink.App.Services.JumpListPart.None);
        Check(MessageLink.App.Services.ShownJumpList.Part(ownFolder: true, packaged: true, recorded: true) == MessageLink.App.Services.JumpListPart.None);
        Check(MessageLink.App.Services.ShownJumpList.Part(ownFolder: true, packaged: false, recorded: true) == MessageLink.App.Services.JumpListPart.Withdrawn);

        // An earlier build's commit is recorded; once withdrawn, the record is gone and the next run has nothing to withdraw.
        record.Committed(ShownJumpListHash, []);
        Check(record.Recorded && new MessageLink.App.Services.ShownJumpList(path).Recorded);
        record.Forget();
        Check(!record.Recorded && !record.Holds(ShownJumpListHash) && record.Pictures is null && !File.Exists(path));
        Check(!new MessageLink.App.Services.ShownJumpList(path).Recorded);
        Directory.Delete(directory);
        Console.WriteLine("PASS A copy with a data folder of its own keeps no jump list, and withdraws one it committed unless it is a package's");
    }

    private static readonly string ShownJumpListHash = MessageLink.App.Services.ShownJumpList.Hash("C:\\Messages\\MessageLink.exe\n1\n");

    // Windows gives the list a number of slots; the suggestions keep their three and the pins have the rest, up to
    // nine. Only the pictures of what this chooses are kept (TaskbarJumpList.Update returns those of the entries
    // committed).
    private static void Fitting()
    {
        var pinned = Enumerable.Range(1, 9).Select(i => "p" + i).ToArray();
        string[] suggested = ["s1", "s2", "s3"];
        bool None(string _) => false;
        var (p, s) = ConversationSuggestions.Fit(pinned, suggested, 5, None);
        Check(s.Length == 3 && p.SequenceEqual(["p1", "p2"]));
        (p, s) = ConversationSuggestions.Fit(pinned, suggested, 20, None);
        Check(s.Length == 3 && p.Length == ConversationSuggestions.MaxPinned);
        (p, s) = ConversationSuggestions.Fit(pinned, suggested, 2, None);
        Check(s.Length == 2 && p.Length == 0);
        // One the user removed is left out and its slot goes to the next.
        (p, s) = ConversationSuggestions.Fit(pinned, suggested, 5, item => item is "p1" or "s2");
        Check(s.SequenceEqual(["s1", "s3"]) && p.SequenceEqual(["p2", "p3", "p4"]));
        Console.WriteLine("PASS The jump list shows what Windows' slots hold, suggestions first, and leaves out what the user removed");
    }

    // Committing the list at every launch, though it is usually the list of the run before, costs shell COM on the
    // interface thread 60-90 ms just after launch, so what was committed is kept across runs as a hash and its
    // pictures' file names, never the names in it. Until this run commits, the pictures kept are the last run's list's,
    // which Windows still shows.
    private static void SavedSignature()
    {
        var path = MessageLink.App.Services.AppPaths.Combine("jump-list-check", "jump-list.sha256");
        var directory = Path.GetDirectoryName(path)!;
        string Picture(char conversation, char picture) => Path.Combine("C:\\Pictures", new string(conversation, 24) + "-" + new string(picture, 12) + ".ico");
        var a = Picture('a', '1');
        var b = Picture('b', '2');
        var c = Picture('c', '3');
        string[] Names(params string[] paths) => paths.Select(Path.GetFileName).OfType<string>().ToArray();
        bool Same(IEnumerable<string> kept, params string[] paths) => kept.Order(StringComparer.Ordinal).SequenceEqual(Names(paths).Order(StringComparer.Ordinal));

        var signature = "C:\\Messages\\MessageLink.exe\n1\np\t--open-chat google-direct:a\tSynthetic Contact Name\t" + a;
        var hash = MessageLink.App.Services.ShownJumpList.Hash(signature);
        var other = MessageLink.App.Services.ShownJumpList.Hash(signature.Replace("\n1\n", "\n0\n", StringComparison.Ordinal));
        Check(hash.Length == 64 && hash == MessageLink.App.Services.ShownJumpList.Hash(signature) && hash != other);

        // No list known: nothing is held, and every picture is kept (null) until a commit succeeds.
        var first = new MessageLink.App.Services.ShownJumpList(path);
        Check(!first.Holds(hash) && first.Pictures is null);
        first.Committed(hash, [a]);
        Check(first.Holds(hash) && !first.Holds(other) && first.Pictures is { } firstKept && Same(firstKept, a));
        var written = File.ReadAllText(path);
        Check(written.Contains(hash, StringComparison.Ordinal) && !written.Contains("Synthetic", StringComparison.Ordinal) &&
            !written.Contains("Pictures", StringComparison.Ordinal) && !File.Exists(path + ".tmp"));

        // The next run, offered other entries and pictures, before its commit succeeds (or with both refused): the list
        // Windows holds is still the last run's, so its picture stays and the new offer's do not stand in for it.
        var next = new MessageLink.App.Services.ShownJumpList(path);
        Check(next.Holds(hash) && !next.Holds(other) && next.Pictures is { } nextKept && Same(nextKept, a));
        next.Committed(other, [b, c]);
        Check(next.Holds(other) && next.Pictures is { } committed && Same(committed, b, c));
        Check(new MessageLink.App.Services.ShownJumpList(path).Pictures is { } reread && Same(reread, b, c));
        // A list showing no pictures (Photos in the taskbar menu off) is a list known, holding none.
        next.Committed(hash, []);
        var none = new MessageLink.App.Services.ShownJumpList(path);
        Check(none.Holds(hash) && none.Pictures is { Count: 0 });

        // Every picture removed (photos turned off, a sign-out, a reset): none is kept from here, this run or the next,
        // even while Windows refuses the list drawn without them, and no list counts as held, so one is committed.
        none.Committed(hash, [a]);
        none.PicturesCleared();
        Check(!none.Holds(hash) && none.Pictures is { Count: 0 });
        var cleared = new MessageLink.App.Services.ShownJumpList(path);
        Check(!cleared.Holds(hash) && cleared.Pictures is { Count: 0 } && !File.ReadAllText(path).Contains(Path.GetFileName(a), StringComparison.Ordinal));

        // A record that cannot be replaced (here, its temporary file is a folder) still holds this run to the list
        // Windows took, and is removed rather than left naming the list before, whose pictures the next run would keep
        // in place of these: with none, the next run keeps every picture until it commits.
        File.WriteAllText(path, "jump-list v2\n" + hash + "\n" + Path.GetFileName(a));
        Directory.CreateDirectory(path + ".tmp");
        var blocked = new MessageLink.App.Services.ShownJumpList(path);
        Check(blocked.Holds(hash));
        blocked.Committed(other, [b]);
        Check(blocked.Holds(other) && blocked.Pictures is { } held && Same(held, b) && !File.Exists(path));
        Check(new MessageLink.App.Services.ShownJumpList(path) is var after && !after.Holds(hash) && after.Pictures is null);
        Directory.Delete(path + ".tmp");

        // An older file (the hash alone), a picture that is not one JumpListIcons named, or anything else
        // reads as no list known: the list is committed again and every picture kept until it is.
        foreach (var text in new[] { hash, "jump-list v2\n" + hash + "\n..\\" + Path.GetFileName(a), "jump-list v2\n-\n" + Path.GetFileName(a), "Synthetic Contact Name" })
        {
            File.WriteAllText(path, text);
            var unknown = new MessageLink.App.Services.ShownJumpList(path);
            Check(!unknown.Holds(hash) && unknown.Pictures is null);
        }
        File.Delete(path);
        Directory.Delete(directory);
        Console.WriteLine("PASS The jump list Windows holds is remembered across runs by hash and picture names, and its pictures are kept until a new list commits or they are cleared");

        // The COM side, which the harness cannot run: a list the same as the one held (with the program's path and the
        // category setting) is not committed; a refused commit keeps the held list's pictures; a committed one is recorded;
        // the window keeps every picture while no list is known; clearing the pictures clears them from the record first.
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "Services", "TaskbarJumpList.cs"));
        var update = source.IndexOf("public static IReadOnlyCollection<string>? Update(", StringComparison.Ordinal);
        var hashed = source.IndexOf("ShownJumpList.Hash(exe + \"\\n\" + CategoriesShown() + \"\\n\" + signature)", StringComparison.Ordinal);
        var same = source.IndexOf("if (same) return listed.Pictures;", StringComparison.Ordinal);
        var refused = source.IndexOf("asCategory: false)) is not { } shown) return listed.Pictures;", StringComparison.Ordinal);
        var kept = source.IndexOf("listed.Committed(hash, Pictures(shown));", StringComparison.Ordinal);
        Check(update > 0 && update < hashed && hashed < same && same < refused && refused < kept);
        Check(!source.Contains("File.Write", StringComparison.Ordinal));
        Check(File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "MainWindow.JumpList.cs")).Contains("if (shown is not null) icons?.Keep(shown);", StringComparison.Ordinal));
        var icons = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "Services", "JumpListIcons.cs"));
        var clear = icons.IndexOf("public int Clear(string reason)", StringComparison.Ordinal);
        Check(clear > 0 && icons.IndexOf("TaskbarJumpList.PicturesCleared();", clear, StringComparison.Ordinal) is var forgot && forgot > clear &&
            forgot < icons.IndexOf("Remove(_ => true, reason)", clear, StringComparison.Ordinal));
        Console.WriteLine("PASS An unchanged jump list is not committed again at launch; a refused one keeps the pictures shown");
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (ArgumentException) { return true; }
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Jump list assertion failed at line {line}"); }
}
