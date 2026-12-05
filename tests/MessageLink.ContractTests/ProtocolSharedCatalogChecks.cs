using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.Core.Services;
using MessageLink.Protocol;

// The shared categories as one list (SharedCategories.All): each entry's key rules and the version that brought it are
// written into Fixtures/shared-categories.json, which the phone's own catalogue is held to
// (android/app/src/test/.../SharedCategoriesTest.kt). A category added, moved to another version or filed otherwise
// changes the file, so the phone fails until it is held to the same list. The file is written when missing or with
// MESSAGES_CATEGORY_FIXTURE_WRITE=1 (FixtureFiles.Written).
internal static class ProtocolSharedCatalogChecks
{
    public static Task RunAsync()
    {
        Catalogue();
        Entries();
        return Task.CompletedTask;
    }

    private static void Catalogue()
    {
        var text = JsonSerializer.Serialize(new
        {
            note = "The shared categories as the PC and the server file them (SharedCategories.All, ProtocolSharedCatalogChecks); the phone's SharedKeys is held to this list.",
            categories = SharedCategories.All.Select(entry => new
            {
                category = entry.Category,
                row = entry.Row,
                since = entry.Since,
                policy = entry.Policy == SharedConflictPolicy.CompareAndSet ? "compareAndSet" : "lastWriterWins",
                hostOwned = entry.HostOwned,
            }),
        }, FixtureFiles.Json);
        FixtureFiles.Written("shared-categories.json", text, "MESSAGES_CATEGORY_FIXTURE_WRITE", "the shared categories");
        // Every category came with a version a peer may still speak or an older one, and none with a version newer than
        // this build's: a server hands a connection only the categories its version knows.
        Check(SharedCategories.All.All(entry => entry.Since is >= ProtocolVersion.SharedState and <= ProtocolVersion.Current), "a category's version is outside the protocol");
        Check(SharedCategories.All.Select(entry => (entry.Category, entry.Row)).Distinct().Count() == SharedCategories.All.Count, "a category is listed twice");
        Console.WriteLine($"PASS The {SharedCategories.All.Count} shared categories are in the fixture the phone's catalogue is held to, each once, none newer than protocol {ProtocolVersion.Current}");
    }

    // An entry files a row's key from the profile and the id, and holds only the keys under its own prefix.
    private static void Entries()
    {
        var snooze = SharedCategories.Snooze;
        var key = snooze.KeyOf("profile-sample", "chat-sample");
        Check(key == SharedCategories.KeyOf("profile-sample", "snooze", "chat-sample") && key.StartsWith("snooze:", StringComparison.Ordinal), "a snooze's key");
        Check(snooze.Holds(key) && !snooze.Holds("snoozed:" + key[7..]) && !snooze.Holds("chatpref:" + key[7..]), "the prefix a snooze holds");
        Check(SharedRows.Snoozes.Category == snooze && SharedRows.Snoozes.KeyOf("profile-sample", new ChatSnooze("profile-sample", "chat-sample", DateTimeOffset.UnixEpoch)) == key,
            "a snooze's row is not filed under its conversation");
        Console.WriteLine("PASS A category's entry files a row's key from the profile and the id, and holds only its own prefix");
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedCatalogChecks.cs:{line} {what}");
    }
}
