using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.Presentation.Services;

// One table of file types, read both ways. A file sent with an ending is saved, when it comes back with no name, with
// an ending that is sent as the same type; a kind Windows runs is never given its ending. The table and the endings
// Windows runs are written to Fixtures/file-types.json, which the phone's ReceivedNamesTest holds its own copies to.
internal static class FileTypeChecks
{
    public static void Run()
    {
        SentFilesSaveWithTheirEnding();
        ThePhoneHoldsTheSameTable();
    }

    private static void SentFilesSaveWithTheirEnding()
    {
        var endings = 0;
        foreach (var row in FileTypes.Rows)
            foreach (var ending in row.Endings)
            {
                var sent = FileTypes.Sent("Report." + ending.ToUpperInvariant(), "application/x-anything");
                Check(sent == row.Sent, $".{ending} was sent as {sent}");
                var saved = ReceivedFiles.SaveName("3f2a9c1e8b7d4e6fa0c1d2e3f4a5b6c7", sent, ReceivedFiles.Unnamed);
                if (row.Saved.Length == 0) Check(saved == ReceivedFiles.Unnamed, $"{sent}, a kind Windows runs, was saved as {saved}");
                else Check(saved == ReceivedFiles.Unnamed + "." + row.Endings[0] && FileTypes.Sent(saved, null) == sent, $"{sent} sent from .{ending} came back as {saved}");
                endings++;
            }
        // A row saves by default for the type it sends, so a kind added for sending is never saved with an ending
        // Windows runs unless its row says none.
        foreach (var row in FileTypes.Rows.Where(row => row.Saved.Length > 0))
            Check(AttachmentLabel.Runnable("Attachment." + row.Endings[0]) is null, $".{row.Endings[0]} is saved for {row.Saved[0]}, and Windows runs it");
        // Every type a file saves for is one row's: no type names two endings.
        var saves = FileTypes.Rows.SelectMany(row => row.Saved).ToArray();
        Check(saves.Distinct(StringComparer.OrdinalIgnoreCase).Count() == saves.Length, "a type is saved with two endings");
        Check(FileTypes.Rows.SelectMany(row => row.Endings).Distinct().Count() == endings, "an ending is sent as two types");
        Console.WriteLine($"PASS Every file type sent by its ending is saved with that kind's ending when it comes back nameless ({endings} endings)");
    }

    // Written when missing or with MESSAGES_FILE_TYPES_FIXTURE_WRITE=1 (FixtureFiles.Written); otherwise the table must
    // still be what the file says.
    private static void ThePhoneHoldsTheSameTable()
    {
        var text = JsonSerializer.Serialize(new
        {
            about = "FileTypes' rows (src/MessageLink.Presentation/Services/FileTypes.cs), written by the harness's FileTypeChecks; the phone's ReceivedNames holds " +
                "the same endings and saved types (ReceivedNamesTest). endings: the first is what a save adds; sent: the type a picked file goes as; saved: the types " +
                "a received file is saved with the first ending for, the first being what the phone opens those endings as; none for a kind Windows runs. " +
                "runnable: the endings Windows runs (AttachmentLabel), which the phone never takes from its own type map for a file with no ending.",
            rows = FileTypes.Rows.Select(row => new { endings = row.Endings, sent = row.Sent, saved = row.Saved }),
            runnable = AttachmentLabel.RunnableExtensions.Order(StringComparer.Ordinal),
        }, FixtureFiles.Json);
        FixtureFiles.Written("file-types.json", text, "MESSAGES_FILE_TYPES_FIXTURE_WRITE", "the file types");
        Console.WriteLine("PASS The file types table is the one in the fixture the phone holds its own to");
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"File type assertion failed at FileTypeChecks.cs:{line} {what}");
    }
}
