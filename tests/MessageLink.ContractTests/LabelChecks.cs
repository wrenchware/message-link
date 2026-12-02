using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The user's own labels: colours that stay legible, a store that keeps them per profile and in order, a list filter
// that combines with service and kind and treats a merged row as itself, labels that follow a merge and an unmerge,
// the row's two pills and "+N", and opening a conversation from outside the list clearing the label filter too.
internal static class LabelChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 23, 12, 0, 0, TimeSpan.Zero);
    // The longest any one await of a check here waits: below the harness's 5 s.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(4);

    public static async Task RunAsync()
    {
        Palette();
        Names();
        Book();
        Pills();
        await StoreAsync();
        await UnreadableAsync();
        await OrderedSavesAsync();
        await FailedSaveAsync();
        await CommandAsync();
        await ReloadingAsync();
        Transfers();
        await RowsAsync();
        await FilterAsync();
        await RestoredAsync();
        Console.WriteLine("19 chat label checks passed.");
    }

    private static void Palette()
    {
        var colours = LabelColors.Colors;
        Check(colours.Count == 8 && colours.Select(c => c.Key).Distinct().Count() == 8 && colours.Select(c => c.Name).Distinct().Count() == 8);
        foreach (var colour in colours)
        {
            // Ink on fill passes WCAG AA for text in each theme.
            Check(LabelColors.Contrast(colour.LightInk, colour.LightFill) >= 4.5 && LabelColors.Contrast(colour.DarkInk, colour.DarkFill) >= 4.5);
            // None is a neutral grey, which is Pinned's; a fill and an ink both carry a hue.
            Check(LabelColors.Chroma(colour.LightFill) >= 16 && LabelColors.Chroma(colour.DarkFill) >= 16);
            Check(LabelColors.Chroma(colour.LightInk) >= 40 && LabelColors.Chroma(colour.DarkInk) >= 40);
        }
        // The arithmetic itself: black on white is the 21:1 the formula is anchored to.
        Check(Math.Abs(LabelColors.Contrast(new(0, 0, 0), new(255, 255, 255)) - 21) < .01);
        Check(colours.Select(c => c.LightFill).Distinct().Count() == 8 && colours.Select(c => c.DarkFill).Distinct().Count() == 8);
        Check(LabelColors.Get("no-such-colour").Key == colours[0].Key);
        Console.WriteLine("PASS Labels: eight colours, each ink 4.5:1 on its fill in both themes, and none of them grey");
    }

    private static void Names()
    {
        Check(LabelBook.CleanName("  Work  ") == "Work" && LabelBook.CleanName("a\nb\tc") == "a b c");
        Check(LabelBook.CleanName("   ") is null && LabelBook.CleanName(null) is null);
        Check(LabelBook.CleanName(new string('x', 40)) == new string('x', 32));
        // An emoji straddling the limit is left out whole rather than cut in half.
        var straddling = new string('x', 31) + "\U0001F600";
        Check(LabelBook.CleanName(straddling) == new string('x', 31));
        Check(LabelStore.DeleteQuestion("Work", 0) == "Delete “Work”? No conversations have this label.");
        Check(LabelStore.DeleteQuestion("Work", 1) == "Delete “Work”? 1 conversation will lose this label.");
        Check(LabelStore.DeleteQuestion("Work", 3) == "Delete “Work”? 3 conversations will lose this label.");
        Console.WriteLine("PASS Labels: names are trimmed to 32 characters without splitting one, and deleting says how many conversations lose it");
    }

    // The book's own rules, with no store: what the window, mlink and a server's Marketplace labeller all keep.
    private static void Book()
    {
        var book = LabelBook.Of([new("w", "Work", "red"), new("m", "Market\tplace ", "orange")], new() { ["gm:one"] = ["w"] });
        // Two names read the same once cleaned and ignoring case; a label is matched, never made twice.
        Check(LabelBook.SameName(" WORK ", "work") && !LabelBook.SameName("Work", "Works") && !LabelBook.SameName(null, "Work") && !LabelBook.SameName("  ", "  "));
        Check(book.Named("market place")?.Id == "m" && book.Taken("work") && !book.Taken("work", "w") && book.Named("   ") is null);
        Check(book.Ensure(" MARKET PLACE ", out var made).Id == "m" && !made && book.Labels.Count == 2);
        // A new one: cleaned, cut to the limit, in the first colour no label uses.
        var travel = book.Ensure("  " + new string('t', 40), out made);
        Check(made && travel.Name == new string('t', 32) && travel.Color == "yellow" && book.Labels.Count == 3 && Throws<ArgumentException>(() => book.Ensure(" \n ", out _)));
        // Every colour in use: round again, by how many labels there are.
        var full = LabelBook.Of([.. LabelColors.Colors.Select(c => new Label(c.Key, c.Name, c.Key)), new("x", "Extra", "red")], []);
        Check(full.NextColor() == LabelColors.Colors[9 % LabelColors.Colors.Count].Key);
        // Assignments: once each, off again, and a deleted label leaves every conversation; what is kept reads back the
        // same.
        Check(book.Assign("gm:two", travel.Id) && !book.Assign("gm:two", travel.Id) && book.Assign("gm:one", travel.Id) && book.CountUsing(travel.Id) == 2);
        Check(book.Unassign("gm:two", travel.Id) && !book.ChatIds.Contains("gm:two") && book.On("gm:one").SequenceEqual(["w", travel.Id]));
        var copy = book.Copy();
        Check(copy.SameAs(book) && JsonSerializer.Deserialize<LabelBook>(JsonSerializer.SerializeToUtf8Bytes(book))!.SameAs(book));
        // A book in its saved form reads, and writes back the same: these bytes are in protected stores, shared spaces
        // and backups, and Android writes them.
        var kept = """{"Labels":[{"Id":"w","Name":"Work","Color":"red"},{"Id":"h","Name":"Home","Color":"teal"}],"Assignments":{"gm:one":["w","h"],"merged:00112233445566778899aabbccddeeff":["h"]}}""";
        var keptBook = JsonSerializer.Deserialize<LabelBook>(kept)!;
        Check(keptBook.Labels.SequenceEqual([new Label("w", "Work", "red"), new Label("h", "Home", "teal")]) && keptBook.On("gm:one").SequenceEqual(["w", "h"])
            && keptBook.On("merged:00112233445566778899aabbccddeeff").SequenceEqual(["h"]) && JsonSerializer.Serialize(keptBook) == kept);
        // What a reader mends is mended as it is read; JSON null and an empty object are no book and an empty one.
        var mended = JsonSerializer.Deserialize<LabelBook>("""{"Labels":[null,{"Id":"x","Name":" ","Color":"red"},{"Id":"p","Name":"Pay","Color":"Plaid"}],"Assignments":{"gm:one":["x","p","p"],"":["p"]}}""")!;
        Check(mended.Labels.SequenceEqual([new Label("p", "Pay", "red")]) && mended.On("gm:one").SequenceEqual(["p"]) && mended.ChatIds.Count() == 1);
        Check(JsonSerializer.Deserialize<LabelBook>("null") is null && JsonSerializer.Deserialize<LabelBook>("{}") is { Labels.Count: 0, AssignmentCount: 0 }
            && JsonSerializer.Serialize(new LabelBook()) == """{"Labels":[],"Assignments":{}}""");
        Check(copy.Delete(travel.Id) == 1 && copy.Delete(travel.Id) is null && !copy.SameAs(book) && book.Find(travel.Id) is not null);
        Check(copy.Replace("w", label => label with { Name = "Job" }) == true && copy.Replace("w", label => label) == false && copy.Replace("gone", label => label) is null);
        Check(copy.Forget("gm:one") is ["w"] && copy.Forget("gm:one") is null && copy.AssignmentCount == 0);
        Console.WriteLine("PASS Labels: the book matches a name cleaned and ignoring case, makes a label once in the first free colour, and keeps its assignments");
    }

    private static void Pills()
    {
        Label work = new("w", "Work", "blue"), family = new("f", "Family", "green"), travel = new("t", "Travel", "orange");
        Check(LabelPills.Layout(false, []).Length == 0);
        Check(LabelPills.Layout(true, []).SequenceEqual([LabelPills.Pinned]));
        Check(LabelPills.Layout(true, [work]).SequenceEqual([LabelPills.Pinned, new LabelChip("Work", "blue")]));
        Check(LabelPills.Layout(false, [work, family]).SequenceEqual([new LabelChip("Work", "blue"), new LabelChip("Family", "green")]));
        // More than two: the second pill becomes a grey "+N" that names the rest.
        Check(LabelPills.Layout(true, [work, family, travel]).SequenceEqual([LabelPills.Pinned, new LabelChip("+3", null, "Work, Family, Travel")]));
        Check(LabelPills.Layout(false, [work, family, travel]).SequenceEqual([new LabelChip("Work", "blue"), new LabelChip("+2", null, "Family, Travel")]));
        // A row's line: anything that keeps its width is taken out first; the text gives way before any pill does.
        Check(Fits(LabelPills.Fit(200, 100, [40, 50]), 100, 40, 50));
        Check(Fits(LabelPills.Fit(150, 100, [40, 50]), 60, 40, 50));
        // Past the name's few characters the pills narrow: the narrow one keeps its width, the wide one takes the rest.
        Check(Fits(LabelPills.Fit(120, 100, [20, 80]), 48, 20, 52));
        Check(Fits(LabelPills.Fit(120, 100, [60, 60]), 48, LabelPills.MinPill, LabelPills.MinPill));
        // Too narrow to read is left out rather than drawn as an ellipsis: the last first, and the other gets its width
        // back.
        Check(Fits(LabelPills.Fit(100, 100, [40, 50]), 60, 40, 0));
        Check(Fits(LabelPills.Fit(60, 30, [40, 40]), 60, 0, 0));
        // A name already shorter than the floor keeps its own width.
        Check(Fits(LabelPills.Fit(110, 30, [40, 50]), 30, 40, 40));
        Check(Fits(LabelPills.Fit(-10, 30, [40]), 0, 0));
        // Pinned keeps its full width: the name gives way below its floor for it. A label alone
        // in the same room is left out instead, and one beside Pinned goes before Pinned is touched.
        Check(LabelPills.KeepsWidth(LabelPills.Pinned) && !LabelPills.KeepsWidth(new LabelChip("Pinned", "blue")) &&
            !LabelPills.KeepsWidth(new LabelChip("+2", null, "Work, Family")) && !LabelPills.KeepsWidth(null));
        Check(Fits(LabelPills.Fit(82, 200, [48], kept: 1), 34, 48));
        Check(Fits(LabelPills.Fit(82, 200, [48]), 82, 0));
        Check(Fits(LabelPills.Fit(82, 200, [48, 40], kept: 1), 34, 48, 0));
        Check(Fits(LabelPills.Fit(140, 200, [48, 40], kept: 1), 52, 48, 40));
        Console.WriteLine("PASS Labels: Pinned first, two pills at most with +N naming the rest, the name gives way before a label, and Pinned is never cut short");
    }
    private static bool Fits((double Name, double[] Pills) fit, double name, params double[] pills) =>
        Math.Abs(fit.Name - name) < .01 && fit.Pills.Length == pills.Length && fit.Pills.Zip(pills).All(pair => Math.Abs(pair.First - pair.Second) < .01);

    private static async Task StoreAsync()
    {
        var store = new Store(); var tokens = new ProfileTokens();
        var state = new PrivateState(store, tokens);
        var labels = new LabelStore(state);
        await labels.EnsureLoadedAsync();
        Check(labels.IsAvailable && labels.Count == 0 && labels.NextColor() == LabelColors.Colors[0].Key);
        var work = labels.Create("  Work  ", "blue", applyTo: "gm:one");
        Check(work.Name == "Work" && labels.For("gm:one").SequenceEqual([work]));
        Check(labels.NextColor() == LabelColors.Colors[0].Key);
        var family = labels.Create("Family", "green");
        Check(labels.NameTaken("family") && labels.NameTaken(" WORK ") && !labels.NameTaken("Travel") && !labels.NameTaken("Work", work.Id));
        Check(Throws<ArgumentException>(() => labels.Create("work", "red")) && Throws<ArgumentException>(() => labels.Create("  ", "red")));
        Check(labels.Set("merged:abc", family.Id, true) && labels.Set("merged:abc", work.Id, true) && !labels.Set("merged:abc", work.Id, true));
        // A conversation's labels come back in the order the labels were made, whatever order they were put on.
        Check(labels.For("merged:abc").SequenceEqual([work, family]));
        Check(labels.Rename(family.Id, "Home") && !labels.Rename(family.Id, "work") && !labels.Rename(family.Id, "  "));
        Check(labels.Recolor(work.Id, "red") && !labels.Recolor(work.Id, "red"));
        Check(labels.CountUsing(work.Id) == 2 && labels.AssignmentCount == 3);
        await labels.LastSave;

        var reopened = new LabelStore(state);
        await reopened.EnsureLoadedAsync();
        Check(reopened.Labels.SequenceEqual(labels.Labels) && reopened.Labels.Select(l => (l.Name, l.Color)).SequenceEqual([("Work", "red"), ("Home", "green")]));
        Check(reopened.For("gm:one").Select(l => l.Id).SequenceEqual([work.Id]) && reopened.For("merged:abc").Select(l => l.Id).SequenceEqual([work.Id, family.Id]));
        // One sealed row per profile, under the labels category, named only by a keyed hash.
        var keys = store.Values.Keys.Where(key => key.StartsWith(LabelStore.Category + ":", StringComparison.Ordinal)).ToArray();
        Check(keys.Length == 1 && store.Values.Count == 1 && !keys[0].Contains("gm:one") && !keys[0].Contains("Work"));
        Console.WriteLine("PASS Labels: definitions and assignments survive a reload, per profile, in one row of the protected store");

        // Deleting a label takes it off every conversation and says how many; a deleted conversation's labels go.
        Check(reopened.Delete(work.Id) == 2 && reopened.For("gm:one").Count == 0 && reopened.For("merged:abc").Select(l => l.Id).SequenceEqual([family.Id]));
        Check(reopened.Forget("merged:abc") && !reopened.Forget("merged:abc") && reopened.AssignmentCount == 0 && reopened.Count == 1);
        await reopened.LastSave;

        // Another profile sees none of it, and with no profile labels are off rather than kept somewhere unowned.
        tokens.Profile = "synthetic-other-profile";
        await reopened.EnsureLoadedAsync();
        Check(reopened.IsAvailable && reopened.Count == 0);
        tokens.Profile = null;
        await reopened.EnsureLoadedAsync();
        Check(!reopened.IsAvailable && reopened.Count == 0 && Throws<InvalidOperationException>(() => reopened.Create("Work", "blue")));
        tokens.Profile = "synthetic-profile";
        await reopened.EnsureLoadedAsync();
        Check(reopened.Labels.Select(l => l.Name).SequenceEqual(["Home"]));

        // What is read back is mended rather than trusted: no name, an unknown colour, a label that is gone.
        var profile = (await state.ProfileAsync())!;
        await state.WriteAsync(profile, LabelStore.Category, "book", new KeptBook(
            [new("a", "  Kept  ", "no-such-colour"), new("b", "   ", "blue"), new("a", "Duplicate id", "blue")],
            new() { ["gm:one"] = ["a", "gone", "a"], ["gm:two"] = ["b"] }));
        var mended = new LabelStore(state);
        await mended.EnsureLoadedAsync();
        Check(mended.Labels.SequenceEqual([new Label("a", "Kept", LabelColors.Colors[0].Key)]));
        Check(mended.For("gm:one").Select(l => l.Id).SequenceEqual(["a"]) && mended.For("gm:two").Count == 0 && mended.AssignmentCount == 1);
        Console.WriteLine("PASS Labels: deleting counts what loses it, another profile sees nothing, no profile means no labels, and bad rows are mended");
    }

    // A book that is there but cannot be read leaves labels off rather than empty, because the first change to an empty
    // book would be written over it. The failure is told by type, once, and the book is back when it can be read.
    private static async Task UnreadableAsync()
    {
        var store = new Store(); var state = new PrivateState(store, new ProfileTokens());
        var first = new LabelStore(state);
        await first.EnsureLoadedAsync();
        var work = first.Create("Work", "blue", applyTo: "gm:one");
        await first.LastSave;
        var key = store.Values.Keys.Single(k => k.StartsWith(LabelStore.Category + ":", StringComparison.Ordinal));
        var book = store.Values[key];
        byte[] damaged = [.. "not a label book"u8];
        store.Values[key] = damaged;
        var writes = store.Writes;

        var failures = new List<string>();
        var labels = new LabelStore(state, failures.Add);
        await labels.EnsureLoadedAsync();
        Check(!labels.IsAvailable && labels.Count == 0 && failures.SequenceEqual(["JsonException"]));
        // Nothing can be made or put on, so nothing is written over what is there.
        Check(Throws<InvalidOperationException>(() => labels.Create("Home", "green")) && Throws<InvalidOperationException>(() => labels.Set("gm:one", work.Id, true)));
        await labels.LastSave;
        Check(store.Writes == writes && store.Values[key].SequenceEqual(damaged));
        // Each load tries again; the same failure is not told twice.
        await labels.EnsureLoadedAsync();
        Check(!labels.IsAvailable && failures.Count == 1);
        store.Values[key] = book;
        await labels.EnsureLoadedAsync();
        Check(labels.IsAvailable && labels.Labels.SequenceEqual([work]) && labels.For("gm:one").SequenceEqual([work]) && failures.Count == 1);
        Console.WriteLine("PASS Labels: a saved book that cannot be read leaves labels off and untouched, is logged by type once, and loads when readable");
    }

    // The change is on screen before its write finishes, and a burst of changes ends with the last one stored: changes
    // made while a write is on its way ride the next one, which carries the book as it is then.
    private static async Task OrderedSavesAsync()
    {
        var store = new Store(); var state = new PrivateState(store, new ProfileTokens());
        var labels = new LabelStore(state);
        await labels.EnsureLoadedAsync();
        store.Hold = new TaskCompletionSource();
        var label = labels.Create("Work", "blue");
        // Returned with the write still held: the label is already there to show.
        Check(labels.Find(label.Id) is not null && !labels.LastSave.IsCompleted && store.Writes == 0);
        labels.Set("gm:one", label.Id, true);
        labels.Rename(label.Id, "Clients");
        var last = labels.LastSave;
        store.Hold.SetResult();
        await last;
        Check(store.Writes is 1 or 2);
        var reopened = new LabelStore(state);
        await reopened.EnsureLoadedAsync();
        Check(reopened.Labels.Single().Name == "Clients" && reopened.For("gm:one").Single().Id == label.Id);
        Console.WriteLine("PASS Labels: a change shows before its write, and writes land in order, the changes made meanwhile riding one, so the last change is kept");
    }

    // Over a store that shares nothing the same rules hold: a create whose write fails is undone with the rename that
    // needed it, both said to be, while a recolor made meanwhile stands and is written; the book's change notification
    // fires as each change shows and again when they are undone.
    private static async Task FailedSaveAsync()
    {
        var store = new Store(); var state = new PrivateState(store, new ProfileTokens());
        var labels = new LabelStore(state);
        List<LabelChange> told = [];
        labels.ChangedElsewhere += (_, changes) => { lock (told) told.AddRange(changes); };
        var notified = 0;
        labels.Changed += (_, _) => Interlocked.Increment(ref notified);
        await labels.EnsureLoadedAsync();
        var other = labels.Create("Other", "green");
        await labels.Settled.WaitAsync(Limit);
        store.Hold = new TaskCompletionSource();
        store.FailNext = true;
        var lost = labels.Create("Lost", "blue");
        var created = labels.LastSave;
        // The create's write is taken (and held) before the next two are made.
        await store.Begun(2).WaitAsync(Limit);
        Check(labels.Rename(lost.Id, "Renamed") && labels.Recolor(other.Id, "purple"));
        var recolored = labels.LastSave;
        Check(notified == 4 && labels.Find(lost.Id)?.Name == "Renamed");
        store.Hold.SetResult();
        Check(await Fails(created) && !await Fails(recolored));
        await labels.Settled.WaitAsync(Limit);
        Check(labels.Find(lost.Id) is null && labels.Find(other.Id)?.Color == "purple" && Volatile.Read(ref notified) == 5);
        lock (told) Check(told.SequenceEqual([new LabelChange(LabelChangeKind.Create, lost.Id), new LabelChange(LabelChangeKind.Rename, lost.Id)]));
        var reopened = new LabelStore(state);
        await reopened.EnsureLoadedAsync();
        Check(reopened.Labels.SequenceEqual([other with { Color = "purple" }]));
        Console.WriteLine("PASS Labels: over a store that shares nothing, a create whose write fails is undone with the rename that needed it and said to be, and a change made meanwhile stands");

        static async Task<bool> Fails(Task save)
        {
            try { await save.WaitAsync(Limit); return false; }
            catch (IOException) { return true; }
        }
    }

    // mlink's label command answers once the change is saved: not before its write lands, refused with the window's
    // words for a write that fails, and with "Reconnect before changing labels." while there is no book to change.
    private static async Task CommandAsync()
    {
        var store = new Store(); var tokens = new ProfileTokens(); var state = new PrivateState(store, tokens);
        var labels = new LabelStore(state);
        await labels.EnsureLoadedAsync();
        var work = labels.Create("Work", "blue");
        await labels.Settled.WaitAsync(Limit);
        const string Otherwise = "Could not change this conversation's labels. Try again.";
        store.Hold = new TaskCompletionSource();
        var shown = false;
        var answer = labels.SetAndSaveAsync("gm:one", work.Id, true, Otherwise, () => shown = true);
        Check(shown && labels.Has("gm:one", work.Id) && !answer.IsCompleted);
        store.Hold.SetResult();
        Check(await answer.WaitAsync(Limit) == ConsoleActionResult.Done);
        // Nothing to change answers at once.
        Check(await labels.SetAndSaveAsync("gm:one", work.Id, true, Otherwise).WaitAsync(Limit) == ConsoleActionResult.Done);
        store.Hold = null;
        store.FailNext = true;
        Check(await labels.SetAndSaveAsync("gm:two", work.Id, true, Otherwise).WaitAsync(Limit) == new ConsoleActionResult(ConsoleActionOutcome.Refused, Otherwise) && !labels.Has("gm:two", work.Id));
        // A label gone meanwhile (another device deleted it) is not done.
        Check(await labels.SetAndSaveAsync("gm:one", "no-such-label", true, Otherwise).WaitAsync(Limit) == new ConsoleActionResult(ConsoleActionOutcome.Refused, Otherwise));
        tokens.Profile = null;
        await labels.EnsureLoadedAsync();
        Check(await labels.SetAndSaveAsync("gm:one", work.Id, false, Otherwise).WaitAsync(Limit) == new ConsoleActionResult(ConsoleActionOutcome.Refused, LabelStore.Refused));
        Console.WriteLine("PASS Labels: mlink's label command is done only once its write lands, says the window's words when it fails, and is refused while there are no labels to change");
    }

    // While a reload (a restore) reads the book again, a change is refused: what it reads would be put back over it.
    // Once read, changes are taken.
    private static async Task ReloadingAsync()
    {
        var store = new Store(); var state = new PrivateState(store, new ProfileTokens());
        var labels = new LabelStore(state);
        await labels.EnsureLoadedAsync();
        var work = labels.Create("Work", "blue");
        await labels.Settled.WaitAsync(Limit);
        var hold = store.HoldRead = new TaskCompletionSource();
        var reload = labels.ReloadAsync();
        await store.ReadBegun.Task.WaitAsync(Limit);
        Check(Throws<InvalidOperationException>(() => labels.Set("gm:one", work.Id, true)) && !reload.IsCompleted);
        // A second reload waits its turn behind the first; the book is not settled until it too has read.
        var reads = store.Reads;
        var settled = labels.Settled;
        var again = labels.ReloadAsync();
        hold.SetResult();
        await settled.WaitAsync(Limit);
        Check(store.Reads == reads + 1);
        await Task.WhenAll(reload, again).WaitAsync(Limit);
        Check(labels.Set("gm:one", work.Id, true) && labels.Has("gm:one", work.Id));
        Console.WriteLine("PASS Labels: while a reload reads the book again a change is refused, a reload queued behind it keeps the book unsettled until it has read, and once read, changes are taken");
    }

    private static void Transfers()
    {
        var labels = new LabelStore(new PrivateState(new Store(), new ProfileTokens()));
        labels.EnsureLoadedAsync().GetAwaiter().GetResult();
        var a = labels.Create("A", "red"); var b = labels.Create("B", "blue"); var c = labels.Create("C", "green");
        labels.Set("x", a.Id, true); labels.Set("y", b.Id, true); labels.Set("y", a.Id, true); labels.Set("other", c.Id, true);
        // Merging: the merged row wears the union, and its members' own are taken off while they are out of sight.
        Check(labels.Merge("merged:1", ["x", "y", "z"]));
        Check(labels.For("merged:1").SequenceEqual([a, b]) && labels.For("x").Count == 0 && labels.For("y").Count == 0 && labels.For("other").SequenceEqual([c]));
        // A label changed on the merged row is what unmerging hands back to every member, the one that had none
        // included.
        labels.Set("merged:1", a.Id, false); labels.Set("merged:1", c.Id, true);
        Check(labels.Unmerge("merged:1", ["x", "y", "z"]));
        Check(new[] { "x", "y", "z" }.All(id => labels.For(id).SequenceEqual([b, c])) && labels.For("merged:1").Count == 0);
        Check(!labels.Merge("merged:2", ["unlabelled"]) && !labels.Unmerge("merged:2", ["unlabelled"]));
        Console.WriteLine("PASS Labels: merging gives the merged row every member's labels and unmerging copies them back to each member");
    }

    // A list over one conversation per service, a Voice call, an archived one, and two merged into one row.
    private sealed record ListFixture(ChatListViewModel Model, LabelStore Labels, Reader Reader, string Merged) : IDisposable
    {
        public void Dispose() => Model.Dispose();
    }
    private static async Task<ListFixture> ListFixtureAsync()
    {
        var state = new PrivateState(new Store(), new ProfileTokens());
        var merges = new MergedConversations(state);
        var labels = new LabelStore(state);
        var reader = new Reader
        {
            Chats =
            [
                Chat("gm:one", "a", "Google Messages"), Chat("gm:two", "a", "Google Messages"), Chat("ms:three", "m", "Messenger"),
                Chat("gv:call", "v", "Google Voice") with { Preview = CallPreview("gv:call") }, Chat("gm:archived", "a", "Google Messages") with { IsArchived = true },
            ],
        };
        var merged = await merges.MergeAsync("Merged person", [reader.Chats[1], reader.Chats[2]]);
        var model = new ChatListViewModel(reader, state, merges, labels);
        model.SetAccounts([new("a", "Google Messages", "One", "connected", "b", "cloud"), new("m", "Messenger", "Two", "connected", "b", "cloud"), new("v", "Google Voice", "Three", "connected", "v", "local")]);
        await model.RefreshCommand.ExecuteAsync(null);
        Check(Ids(model).SequenceEqual(["gm:one", "gv:call", merged]) && labels.IsAvailable && labels.Count == 0);
        return new(model, labels, reader, merged);
    }

    // The row: Pinned first, then its labels in their colours, "+N" past two, and the reader hears every label.
    private static async Task RowsAsync()
    {
        using var fixture = await ListFixtureAsync();
        var (model, labels) = (fixture.Model, fixture.Labels);
        var work = labels.Create("Work", "blue", applyTo: "gm:one");
        var family = labels.Create("Family", "green", applyTo: "gm:one");
        labels.Set(fixture.Merged, work.Id, true);
        model.ApplyLabels();
        var row = model.Chats.Single(item => item.Chat.Id == "gm:one");
        Check(row.Labels.SequenceEqual([work, family]) && model.Chats.Single(item => item.Chat.Id == fixture.Merged).Labels.SequenceEqual([work]));
        Check(row.FirstPill == new LabelChip("Work", "blue") && row.SecondPill == new LabelChip("Family", "green"));
        Check(row.AccessibleName.EndsWith(" unread. Labels: Work, Family.", StringComparison.Ordinal));
        model.ApplyLocalSetting("gm:one", ChatSetting.Pinned, true);
        Check(row.FirstPill == LabelPills.Pinned && row.SecondPill == new LabelChip("+2", null, "Work, Family"));
        Check(row.AccessibleName.Contains("Pinned. Labels: Work, Family."));
        // Taking a label off shows at once; with Pinned and one label, both fit.
        labels.Set("gm:one", work.Id, false); model.ApplyLabels();
        Check(row.FirstPill == LabelPills.Pinned && row.SecondPill == new LabelChip("Family", "green"));
        model.ApplyLocalSetting("gm:one", ChatSetting.Pinned, false);
        Check(row.FirstPill == new LabelChip("Family", "green") && row.SecondPill is null);
        await labels.LastSave;
        Console.WriteLine("PASS Labels: rows show Pinned then labels in their colours, +N past two, and say every label to a screen reader");
    }

    private static async Task FilterAsync()
    {
        using var fixture = await ListFixtureAsync();
        var (model, labels, reader, merged) = (fixture.Model, fixture.Labels, fixture.Reader, fixture.Merged);
        Check(!model.HasLabels);
        var work = labels.Create("Work", "blue", applyTo: "gm:one");
        labels.Set(merged, work.Id, true);
        labels.Set("gv:call", work.Id, true);
        // Put on a member while it is merged, which nothing in the app does: a merged row still matches only its own.
        var family = labels.Create("Family", "green", applyTo: "ms:three");
        model.ApplyLabels();
        Check(model.HasLabels);

        model.LabelFilter = work.Id;
        Check(Ids(model).SequenceEqual(["gm:one", "gv:call", merged]) && model.FilterDescription == "Work" && model.HasLabelFilter);
        model.LabelFilter = family.Id;
        Check(model.Chats.Count == 0);
        Console.WriteLine("PASS Labels: the label filter lists the labelled rows, and a merged row matches by its own labels, not its members'");

        var personal = labels.Create("Personal", "teal", applyTo: "gm:one");
        model.SetLabelFilters([family.Id, personal.Id, work.Id, personal.Id, "missing"]);
        Check(model.LabelFilters.Count == 3 && model.HasLabelFilter && Ids(model).SequenceEqual(["gm:one", "gv:call", merged]));
        model.ToggleLabelFilter(work.Id);
        Check(model.LabelFilters.Count == 2 && Ids(model).SequenceEqual(["gm:one"]));
        model.SetServiceFilters(model.Filters.Where(f => f.Network is "Messenger" or "Google Messages"));
        Check(model.SelectedFilters.Count == 2 && Ids(model).SequenceEqual(["gm:one"]));
        model.Kind = ChatKind.Calls;
        Check(model.Chats.Count == 0);
        Check(model.ClearFilters(InboxScope.Inbox) == (ChatListFilters.Service | ChatListFilters.Kind | ChatListFilters.Label) &&
            !model.HasLabelFilter && !model.HasAccountFilter && Ids(model).Count() == 3);
        model.SetLabelFilters([personal.Id, work.Id]);
        labels.Delete(personal.Id); model.ApplyLabels();
        Check(model.LabelFilters.SequenceEqual([work.Id]) && Ids(model).SequenceEqual(["gm:one", "gv:call", merged]));
        Console.WriteLine("PASS Labels: multiple labels match any selected label, compose with services/kind, clear together and prune deleted choices");

        // ANDed with the service (a merged row by any member) and with the kind.
        model.LabelFilter = work.Id;
        model.SelectedFilter = model.Filters.Single(f => f.Network == "Messenger");
        Check(Ids(model).SequenceEqual([merged]));
        model.SelectedFilter = model.Filters.Single(f => f.Network == "Google Messages");
        Check(Ids(model).SequenceEqual(["gm:one", merged]));
        model.SelectedFilter = model.Filters[0]; model.Kind = ChatKind.Calls;
        Check(Ids(model).SequenceEqual(["gv:call"]) && model.FilterDescription == "Calls · Work");
        model.Kind = ChatKind.Messages;
        labels.Set("gm:one", work.Id, false); model.ApplyLabels();
        Check(Ids(model).SequenceEqual([merged]));
        Console.WriteLine("PASS Labels: the label filter combines with the service and the kind");

        // Opening a conversation from outside the list clears the label filter with the others, and says so.
        labels.Set("gm:one", family.Id, true);
        model.Kind = ChatKind.All; model.LabelFilter = family.Id;
        Check(Ids(model).SequenceEqual(["gm:one"]));
        var (revealed, cleared) = model.RevealChat(reader.Chats[3]);
        Check(revealed?.Chat.Id == "gv:call" && cleared == ChatListFilters.Label && model.LabelFilter is null);
        model.Kind = ChatKind.Voicemails; model.LabelFilter = family.Id;
        (revealed, cleared) = model.RevealChat(reader.Chats[0]);
        Check(revealed?.Chat.Id == "gm:one" && cleared == (ChatListFilters.Kind | ChatListFilters.Label));
        model.LabelFilter = work.Id;
        Check(model.ClearFilters(InboxScope.Inbox) == ChatListFilters.Label && Ids(model).Count() == 3);
        Console.WriteLine("PASS Labels: opening a conversation from outside the list, or Clear filters, clears the label filter too");

        // Deleting the label being shown puts the list back to every conversation rather than an empty view.
        model.LabelFilter = work.Id;
        labels.Delete(work.Id);
        model.ApplyLabels();
        Check(model.LabelFilter is null && Ids(model).Count() == 3 && model.FilterDescription == "All");
        // A label that does not exist cannot be chosen.
        model.LabelFilter = "no-such-label";
        Check(model.LabelFilter is null);
        Console.WriteLine("PASS Labels: deleting the label being shown lists every conversation again, and a missing label cannot be chosen");

        // New chat: a conversation just started has no label, so a label filter hides it even at the top of the inbox.
        // Clearing the inbox's filters, as New chat does when its row is missing, lists it first and says Label was on.
        model.LabelFilter = family.Id;
        var started = Chat("gm:new", "a", "Google Messages");
        model.PromoteChat(started);
        Check(Ids(model).SequenceEqual(["gm:one"]));
        Check(model.ClearFilters(InboxScope.Inbox) == ChatListFilters.Label && model.Chats[0].Chat.Id == started.Id && model.Chats.Count == 4);
        await labels.LastSave;
        Console.WriteLine("PASS Labels: a new conversation a label filter hid is listed first once New chat clears the filters");
    }

    // A backup restore adds a label book, a merge and a pinned order to the store beside what the list already holds
    // in memory, as LocalStateBackup does. Read again, each survives the next change instead of being written over, and
    // the restored merge takes the labels its members wore, as merging by hand does.
    private static async Task RestoredAsync()
    {
        var store = new Store();
        var state = new PrivateState(store, new ProfileTokens());
        var merges = new MergedConversations(state);
        var labels = new LabelStore(state);
        var reader = new Reader { Chats = [Chat("gm:one", "a", "Google Messages"), Chat("gm:two", "a", "Google Messages"), Chat("ms:three", "m", "Messenger")] };
        using var model = new ChatListViewModel(reader, state, merges, labels);
        model.SetAccounts([new("a", "Google Messages", "One", "connected", "b", "cloud"), new("m", "Messenger", "Two", "connected", "b", "cloud")]);
        await model.RefreshCommand.ExecuteAsync(null);
        Check(labels.IsAvailable && labels.Count == 0 && Ids(model).SequenceEqual(["gm:one", "gm:two", "ms:three"]));

        var profile = (await state.ProfileAsync())!;
        var merged = await new MergedConversations(state).MergeAsync("Restored person", [reader.Chats[1], reader.Chats[2]]);
        await state.WriteAsync(profile, LabelStore.Category, "book",
            LabelBook.Of([new("restored", "Restored", "teal")], new() { ["gm:two"] = ["restored"] }));
        await state.WriteAsync(profile, "preferences", "pinned-order", new[] { "gm:one" });
        // Held in memory, none of it shows yet.
        Check(labels.Count == 0 && merges.GroupIds.Count == 0);

        Check(await model.ReloadRestoredAsync() == 1);
        Check(Ids(model).SequenceEqual(["gm:one", merged]) && labels.Find("restored") is { Name: "Restored" });
        Check(labels.For(merged).Select(l => l.Id).SequenceEqual(["restored"]) && labels.For("gm:two").Count == 0);
        // The next change keeps what was restored rather than writing the empty copy over it.
        var work = labels.Create("Work", "blue", applyTo: "gm:one");
        await labels.LastSave;
        var book = (await state.ReadAsync<LabelBook>(profile, LabelStore.Category, "book"))!;
        Check(book.Labels.Select(l => l.Id).SequenceEqual(["restored", work.Id]) && book.On(merged).SequenceEqual(["restored"]));
        model.ApplyLocalSetting(merged, ChatSetting.Pinned, true);
        await Task.Yield();
        Check((await state.ReadAsync<string[]>(profile, "preferences", "pinned-order"))!.SequenceEqual([merged, "gm:one"]));
        await merges.SetAsync(merged, group => group with { Muted = true });
        Check((await state.ReadAsync<MergedConversation[]>(profile, "merges", "groups"))!.Single().Id == merged);
        Console.WriteLine("PASS Labels: a restored book, merge and pinned order are read again, survive the next change, and the merge takes its members' labels");
    }

    private static IEnumerable<string> Ids(ChatListViewModel model) => model.Chats.Select(row => row.Chat.Id).Order(StringComparer.Ordinal);
    private static ChatSummary Chat(string id, string account, string network) => new(id, account, "Synthetic " + id, network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person")], 1);
    private static ChatMessage CallPreview(string chat) => new("call", chat, "sender", "Synthetic", At, "call", "", "system", false, false, false, null, null, [], [],
        new(null, null, null, null, new Dictionary<string, bool?>())) { CallKind = "missed" };
    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }
    private static void Check(bool value) { if (!value) throw new Exception("Label assertion failed"); }

    private sealed class Reader : IChatReader
    {
        public ChatSummary[] Chats = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
    private sealed class ProfileTokens : IAccessTokenStore
    {
        public string? Profile = "synthetic-profile";
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Profile);
    }
    private sealed class Store : IPrivateStateStore
    {
        public Dictionary<string, byte[]> Values = [];
        public TaskCompletionSource? Hold;
        // The next write fails, once Hold lets it go.
        public bool FailNext;
        public int Writes;
        // Writes begun, held or not, and who waits for a count of them.
        public int Started;
        private readonly List<(int Count, TaskCompletionSource Seen)> begun = [];
        public Task Begun(int count)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (begun) { if (Started >= count) return Task.CompletedTask; begun.Add((count, seen)); }
            return seen.Task;
        }
        // The next read waits for this, once it has said it began.
        public TaskCompletionSource? HoldRead;
        public TaskCompletionSource ReadBegun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads;
        public async Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            if (HoldRead is { } hold)
            {
                HoldRead = null;
                ReadBegun.TrySetResult();
                await hold.Task;
            }
            return Values.GetValueOrDefault(key);
        }
        public async Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            lock (begun)
            {
                Started++;
                foreach (var (count, seen) in begun.Where(waiting => Started >= waiting.Count).ToList()) { seen.TrySetResult(); begun.Remove((count, seen)); }
            }
            if (Hold is { } hold) await hold.Task;
            if (FailNext) { FailNext = false; throw new IOException("The write failed, as the check asked."); }
            lock (Values) { Values[key] = value; Writes++; }
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
}

// A label book as it is stored, read without LabelBook's mending: for checks of the bytes another writer (Android, a
// host, a fixture of a bad row) put there, which LabelBook would tidy before they could be looked at.
internal sealed record KeptBook(Label[] Labels, Dictionary<string, string[]> Assignments);
