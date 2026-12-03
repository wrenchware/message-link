using System.Text.Json;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Helpers;

internal static class MessengerHistoryBackupChecks
{
    private const string Account = "0123456789abcdef0123456789abcdef";

    public static Task RunAsync()
    {
        // A page as the helper writes it: the header is read out, and the page itself is kept whole to be stored and
        // handed back unchanged.
        var middle = Parse($$"""
            {"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"a1b2c3d4e5f60708",
             "page":0,"expected":{"contacts":1,"threads":0,"mappings":0,"deletions":0,"messages":0,"media":0,"shares":0,
             "attachments":0,"reactions":0},"contacts":[{"id":"555","name":"Synthetic person"}],"next":"a1b2c3d4e5f60708.1.0"}
            """);
        var page = MessengerHistoryPage.Read(middle);
        Check(page is { Number: 0, IsLast: false, Next: "a1b2c3d4e5f60708.1.0", Export: "a1b2c3d4e5f60708", Account: Account });
        Check(page!.Raw.GetRawText() == middle.GetRawText());
        var last = MessengerHistoryPage.Read(Parse($$"""
            {"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"a1b2c3d4e5f60708",
             "page":7,"messages":[],"next":"","exported":{"messages":0} }
            """));
        Check(last is { Number: 7, IsLast: true, Next: null });
        Check(MessengerHistoryPage.Format == "messagelink.messenger.history");

        // Anything else is refused before it can be written to a backup or offered to the helper: a newer version,
        // another format (the earlier name pages carried, among them), or a page that does not say
        // whose it is.
        foreach (var other in new[]
        {
            $$"""{"format":"messagelink.messenger.history","version":2,"account":"{{Account}}","export":"e","page":0,"next":""}""",
            $$"""{"format":"something.else","version":1,"account":"{{Account}}","export":"e","page":0,"next":""}""",
            $$"""{"format":"messagelink.backup","version":1,"account":"{{Account}}","export":"e","page":0,"next":""}""",
            $$"""{"format":"oldname.messenger.history","version":1,"account":"{{Account}}","export":"e","page":0,"next":""}""",
            """{"format":"messagelink.messenger.history","version":1,"export":"e","page":0,"next":""}""",
            """{"format":"messagelink.messenger.history","version":1,"account":"not-a-key","export":"e","page":0,"next":""}""",
            $$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account.ToUpperInvariant()}}","export":"e","page":0,"next":""}""",
            $$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e","page":-1,"next":""}""",
            $$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e","page":0}""",
            // A number given as a string is malformed, not a failure of the reader.
            $$"""{"format":"messagelink.messenger.history","version":"1","account":"{{Account}}","export":"e","page":0,"next":""}""",
            $$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e","page":"0","next":""}""",
            // A field repeated or in another case, which the helper would read otherwise (it matches any case and keeps
            // the last).
            $$"""{"format":"messagelink.messenger.history","Format":"oldname.messenger.history","version":1,"account":"{{Account}}","export":"e","page":0,"next":""}""",
            $$"""{"format":"messagelink.messenger.history","format":"oldname.messenger.history","version":1,"account":"{{Account}}","export":"e","page":0,"next":""}""",
            $$"""{"Format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e","page":0,"next":""}""",
            $$"""{"format":"messagelink.messenger.history","version":1,"VERSION":2,"account":"{{Account}}","export":"e","page":0,"next":""}""",
            "[]",
        })
            Check(MessengerHistoryPage.Read(Parse(other)) is null);
        // Of those, only a page of this kind under an earlier name is told apart, so a backup holding it is said to be
        // in an older format; it is still never read.
        Check(MessengerHistoryPage.IsRetired(Parse($$"""{"format":"oldname.messenger.history","version":1,"account":"{{Account}}","export":"e","page":0,"next":""}"""))
            && !MessengerHistoryPage.IsRetired(Parse($$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e","page":0,"next":""}"""))
            && !MessengerHistoryPage.IsRetired(Parse("""{"format":"oldname.messenger.history2"}""")) && !MessengerHistoryPage.IsRetired(Parse("[]"))
            && !MessengerHistoryPage.IsRetired(Parse("""{"format":"oldname.messenger.history","Format":"messagelink.messenger.history"}""")));
        // The rule is the shape: one lowercase word before a kind this build writes that is not today's and does not
        // begin with it, for a manifest as for a page.
        foreach (var earlier in new[] { "oldname.backup", "oldname.server-backup", "old2.messenger.history" })
            Check(MessageLink.App.Services.Backup.RetiredBackupFormats.Is(earlier));
        foreach (var other in new[] { null, "", "messagelink.backup", "messagelink.server-backup", "messagelink.messenger.history", "something.else", ".backup", "old.name.backup",
            "OldName.backup", "oldname.backup2", "oldname.messenger.history2", "messagelink2.backup", "messagelinkx.server-backup", "messagelink2.messenger.history" })
            Check(!MessageLink.App.Services.Backup.RetiredBackupFormats.Is(other));
        Check(!MessageLink.App.Services.Backup.RetiredBackupFormats.IsMessengerHistory("oldname.backup"));

        // What an import did, in total and by kind; a count the helper leaves out is zero.
        var result = MessengerHistoryImport.Read(Parse("""
            {"page":3,"added":5,"skipped":2,"refused":1,"removed":1,"cutoffs":1,
             "sections":{"messages":{"added":4,"skipped":1,"refused":1},"deletions":{"added":1,"skipped":0,"refused":0,"removed":1}}}
            """));
        Check(result is { Page: 3, Added: 5, Skipped: 2, Refused: 1, Removed: 1, Cutoffs: 1 });
        Check(result.Sections["messages"] == new MessengerHistoryCounts(4, 1, 1, 0) && result.Sections["deletions"].Removed == 1);
        try { MessengerHistoryImport.Read(Parse("""{"page":0}""")); Check(false); }
        catch (InvalidOperationException failure) { Check(failure.Message == "backup_failed"); }

        // The helper's refusals arrive as themselves, so another account's backup reads differently from a failure.
        foreach (var code in new[] { "backup_unavailable", "backup_expired", "backup_other_account", "backup_retired", "backup_unsupported", "backup_failed" })
            Check(HelperErrorCodes.Sanitize(code) == code);
        Console.WriteLine("PASS Messenger history backup pages are read only in their own format and import counts arrive by kind");
        return Task.CompletedTask;
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static void Check(bool value) { if (!value) throw new Exception("Messenger history backup assertion failed"); }
}
