using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server.Linux;

// Private reading's default on a server. A client reads a service with no private-reading row as private
// (SharedPrivateReading), so without defaults a new install, whose space no device has made the choice in, reads every
// service privately: no read receipts and nothing marked read on the phone, while the guide says off. A server that
// gives the defaults writes the four rows as false once, after a put has pinned the space, and only where no device
// ever wrote one. A space made anew by --reset-space stays private until a choice is made or moved in. Scratch folders
// only.
internal static class ReadingDefaultsChecks
{
    public static async Task RunAsync()
    {
        await NewSpaceAsync();
        await EarlierSpaceAsync();
        await ChosenAsync();
        await ResetAsync();
        Wiring();
    }

    private const string Own = "local:unpaired";
    private static string Profile => NotificationIdentity.ProfileOf(Own)!;
    private static string Choice(string word) => SharedCategories.PrivateReadingKey(Profile, word);
    private static string QuickReplies => SharedCategories.KeyOf(Profile, "preferences", "quick-replies");

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ReadingDefaultsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private sealed class Root : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-reading-defaults-" + Guid.NewGuid().ToString("N"));
        public Root() => Directory.CreateDirectory(System.IO.Path.Combine(Path, "Server"));
        public string Store => System.IO.Path.Combine(Path, "Server", SharedStateStore.FileName);
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(Path, true); } catch (IOException) { }
        }
    }

    // A server's store as the two servers make it: attached to its space, and giving the defaults unless told otherwise
    // (standing in for an older server, which gives none).
    private static SharedStateStore Server(Root root, List<string> lines, bool defaults = true)
    {
        var store = new SharedStateStore(root.Store, new StateImportChecks.Protector(), line => { lock (lines) lines.Add(line); });
        store.AttachSpace(null, new StateImportChecks.Live(Own));
        if (defaults) store.GiveReadingDefaults();
        return store;
    }

    private static async Task<SharedWriteStatus> PutAsync(SharedStateStore store, string key, string json) =>
        (await store.PutAsync(new StatePutParams("op-" + Guid.NewGuid().ToString("N"), [new SharedWrite(key, StateImportChecks.Json(json))]))).Results.Single().Status;

    // Each service's live row, as its JSON text, or null for none.
    private static async Task<Dictionary<string, string?>> ChoicesAsync(SharedStateStore store)
    {
        var choices = new Dictionary<string, string?>();
        foreach (var word in SharedCategories.PrivateReadingWords)
            choices[word] = await store.ReadLiveAsync(Choice(word)) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;
        return choices;
    }

    private static int Count(List<string> lines, string pattern) { lock (lines) return lines.Count(line => Regex.IsMatch(line, pattern)); }

    private static string Said(List<string> lines) { lock (lines) return string.Join(" | ", lines.Where(line => line.Contains("defaults", StringComparison.Ordinal))); }

    // A new install: the first put pins the space, and the four rows are written as false with it. Once: a later run
    // adds nothing, and leaves a choice made since.
    private static async Task NewSpaceAsync()
    {
        using var root = new Root();
        var lines = new List<string>();
        var store = Server(root, lines);
        Check((await ChoicesAsync(store)).Values.All(value => value is null), "a row before any put");
        Check(await PutAsync(store, QuickReplies, "[]") == SharedWriteStatus.Written);
        var choices = await ChoicesAsync(store);
        Check(choices.Count == 4 && choices.Values.All(value => value == "false"), "a new space is not off: " + string.Join(",", choices.Select(pair => pair.Key + "=" + pair.Value)));
        Check(Count(lines, "^shared defaults kind=private-reading outcome=off added=4$") == 1, Said(lines));
        // A device turns Messenger private; the next run of the server gives nothing again.
        Check(await PutAsync(store, Choice("messenger"), "true") == SharedWriteStatus.Written);
        var next = new List<string>();
        var again = Server(root, next);
        Check(await PutAsync(again, QuickReplies, "[\"On my way\"]") == SharedWriteStatus.Written);
        choices = await ChoicesAsync(again);
        Check(choices["messenger"] == "true" && choices.Where(pair => pair.Key != "messenger").All(pair => pair.Value == "false"), "a later run undid a choice");
        Check(Count(next, "^shared defaults") == 0, Said(next));
        // No key, profile or value in what was said.
        foreach (var line in lines.Concat(next)) Check(!line.Contains(Profile, StringComparison.Ordinal) && !line.Contains("unpaired", StringComparison.Ordinal), line);
        Console.WriteLine("PASS A new server space gives private reading off for each service with its first put, once, and a choice made since is never undone");
    }

    // A space an older server pinned with no choice in it: the first put of a server that gives the defaults writes
    // them.
    private static async Task EarlierSpaceAsync()
    {
        using var root = new Root();
        var lines = new List<string>();
        var before = Server(root, lines, defaults: false);
        Check(await PutAsync(before, QuickReplies, "[]") == SharedWriteStatus.Written && Count(lines, "^space key pinned via=write$") == 1);
        Check((await ChoicesAsync(before)).Values.All(value => value is null), "a server that does not give the defaults wrote one");
        var after = Server(root, lines);
        Check(await PutAsync(after, QuickReplies, "[\"Running late\"]") == SharedWriteStatus.Written);
        Check((await ChoicesAsync(after)).Values.All(value => value == "false"), "an earlier space with no choice was not given the defaults");
        Check(Count(lines, "^shared defaults kind=private-reading outcome=off added=4$") == 1, Said(lines));
        Console.WriteLine("PASS A space made before the defaults, with no choice in it, is given them at the first put after the server is updated");
    }

    // A device chose for one service (any row, private or not, live or deleted): the space has a choice, and nothing is
    // added for the others, which stay private.
    private static async Task ChosenAsync()
    {
        using var root = new Root();
        var lines = new List<string>();
        var before = Server(root, lines, defaults: false);
        Check(await PutAsync(before, Choice("instagram"), "true") == SharedWriteStatus.Written);
        var after = Server(root, lines);
        Check(await PutAsync(after, QuickReplies, "[]") == SharedWriteStatus.Written);
        var choices = await ChoicesAsync(after);
        Check(choices["instagram"] == "true" && choices.Where(pair => pair.Key != "instagram").All(pair => pair.Value is null), "a space with a choice was given defaults");
        Check(Count(lines, "^shared defaults kind=private-reading outcome=chosen added=0$") == 1, Said(lines));

        using var deleted = new Root();
        var gone = new List<string>();
        var old = Server(deleted, gone, defaults: false);
        Check(await PutAsync(old, Choice("messenger"), "false") == SharedWriteStatus.Written);
        Check((await old.PutAsync(new StatePutParams("op-delete", [new SharedWrite(Choice("messenger"), StateImportChecks.Json("null"))]))).Results.Single().Status == SharedWriteStatus.Written);
        var updated = Server(deleted, gone);
        Check(await PutAsync(updated, QuickReplies, "[]") == SharedWriteStatus.Written);
        Check((await ChoicesAsync(updated)).Values.All(value => value is null), "a row deleted since was not a choice");
        Console.WriteLine("PASS A space where a device made a private-reading choice, kept or deleted since, is given no defaults");
    }

    // --reset-space starts the space anew: the person had choices, and a receipt cannot be taken back, so it stays
    // private until one is made or moved in.
    private static async Task ResetAsync()
    {
        using var root = new Root();
        var lines = new List<string>();
        var before = Server(root, lines, defaults: false);
        Check(await PutAsync(before, Choice("google-messages"), "true") == SharedWriteStatus.Written);
        SqliteConnection.ClearAllPools();
        var reset = SpaceReset.Run(root.Path, ServerLease.TryAcquire, true, new StringReader(SpaceReset.Confirmation + "\n"), new StringWriter());
        Check(reset is { ExitCode: 0, Word: SpaceReset.Done }, reset.ToString());
        var after = Server(root, lines);
        Check(await PutAsync(after, QuickReplies, "[]") == SharedWriteStatus.Written);
        Check((await ChoicesAsync(after)).Values.All(value => value is null), "a reset space was given the defaults");
        Check(Count(lines, "^shared defaults") == 0, Said(lines));
        // A restore neither: a backup carries live rows only, so a reset space's backup (no record, no row) would
        // otherwise come back as one nobody chose in.
        using var restored = new Root();
        SharedStateStore.CreateRestored(restored.Store, [], row => 0, [], DateTimeOffset.UtcNow);
        var fromBackup = Server(restored, lines);
        Check(await PutAsync(fromBackup, QuickReplies, "[]") == SharedWriteStatus.Written);
        Check((await ChoicesAsync(fromBackup)).Values.All(value => value is null), "a restored space was given the defaults");
        Check(Count(lines, "^shared defaults") == 0, Said(lines));
        Console.WriteLine("PASS A space started anew by --reset-space or put back from a backup is given no defaults");
    }

    // Both servers give the defaults; the sample server writes its own choice (Instagram left without a row on
    // purpose).
    private static void Wiring()
    {
        string root = AppContext.BaseDirectory;
        for (var folder = new DirectoryInfo(root); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) { root = folder.FullName; break; }
        string Clean(string path) => Regex.Replace(File.ReadAllText(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))), "//[^\\r\\n]*", "");
        // Both servers' stores give them: asked of the composed servers (ServerCompositionChecks).
        Check(!Clean("tools/MessageLink.SampleServer/SampleHost.cs").Contains("GiveReadingDefaults", StringComparison.Ordinal), "the sample server gives defaults over its own choice");
        Console.WriteLine("PASS Both servers give private reading's defaults; the sample server does not");
    }
}
