using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The pieces a set of files and words goes out as (SendPlan), the one plan the composer's Send and a scheduled message
// the server sends both follow: given the service's answers, which pieces, in which order, and whether a caption was
// too long. The cases the phone shares (its SendPlan in OutgoingFiles.kt is a port of this one) are written to
// Fixtures/send-plan.json, which the phone's OutgoingFilesTest plans case for case, so a change on either side fails
// until both agree. What only the window does stays out of the file: a reply (the phone sends no files with one), the
// too-long answer the composer refuses on (the phone sends the words apart), and an album asked of files that are not
// all still photos (the phone doesn't ask; every service says no).
internal static class SendPlanChecks
{
    public static void Run()
    {
        Shared();
        Asks();
        TooLong();
        Several();
        Reply();
        Console.WriteLine("PASS Send plan: one file carries the words where the service takes a caption that long, never a recording's or a reply's; several go as an album where the service makes one, else one by one; words no file carried go last on their own");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SendPlanChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static readonly AttachmentCaptionSupport Takes = new(true, null), TakesNone = new(false, null);

    private static AttachmentFile Photo(int number) => new($"photo-{number}.jpg", "image/jpeg", 3, _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3])));
    private static AttachmentFile[] Photos(int count) => [.. Enumerable.Range(0, count).Select(Photo)];

    // The kinds of file a shared case names; the phone makes the same from the same word (OutgoingFilesTest).
    private static AttachmentFile File(string kind, int number) => kind switch
    {
        "photo" => Photo(number),
        "gif" => new($"photo-{number}.gif", "image/gif", 3, _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3]))),
        "video" => new($"clip-{number}.mp4", "video/mp4", 3, _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3]))),
        "document" => new($"notes-{number}.pdf", "application/pdf", 3, _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3]))),
        "recording" => VoiceNoteRules.File([1, 2, 3], TimeSpan.FromSeconds(4)),
        _ => throw new ArgumentException(kind),
    };

    private static string Shape(SendPlan plan) => Pieces(plan) + (plan.CaptionTooLong ? " (too long)" : "");
    private static string Pieces(SendPlan plan) => string.Join(" ", plan.Pieces.Select(piece => piece switch
    {
        SendPiece.Album album => "album:" + string.Join(",", album.Items),
        SendPiece.One one => $"one:{one.Item}{(one.Captioned ? "+caption" : "")}",
        _ => "words",
    }));

    /// <summary>Where the words go with this many photos and this caption answer, for the checks that ask only where
    /// the words go: as the caption, apart, or neither.</summary>
    public static (bool Captioned, bool Apart) Words(int files, bool hasWords, bool captionSupported)
    {
        var plan = SendPlan.Make(Photos(files), hasWords ? "Synthetic words" : "", false, captionSupported ? Takes : TakesNone, false);
        return (plan.Captioned, plan.WordsApart);
    }

    // A case both plans answer alike: the files by kind, the words (repeated, for one past the longest caption), the
    // service's caption answer (null: not asked or not answered) and album answer, and the pieces.
    private sealed record Case(string[] Files, string Words, AttachmentCaptionSupport? Caption, bool Album, string Pieces, int Repeat = 1);

    private static readonly Case[] Cases =
    [
        // One file carries the words where the service takes a caption.
        new(["photo"], "Synthetic words", Takes, false, "one:0+caption"),
        new(["photo"], "Synthetic words", TakesNone, false, "one:0 words"),
        new(["photo"], "", Takes, false, "one:0"),
        new(["photo"], " ", Takes, false, "one:0"),
        new(["document"], "Synthetic words", Takes, false, "one:0+caption"),
        new(["video"], "Synthetic words", Takes, false, "one:0+caption"),
        // An album answer means nothing for one file.
        new(["photo"], "", null, true, "one:0"),
        // A caption is measured in UTF-8 bytes (five letters, six bytes), and a service's limit above the default is
        // held to the default.
        new(["photo"], "héllo", new(true, 6), false, "one:0+caption"),
        new(["photo"], "héllo", new(true, 5), false, "one:0 words"),
        new(["photo"], "a", new(true, int.MaxValue), false, "one:0 words", TextLimit.Default + 1),
        new(["photo"], "a", Takes, false, "one:0 words", TextLimit.Default + 1),
        new(["photo"], "a", Takes, false, "one:0+caption", TextLimit.Default),
        // A recording takes no caption.
        new(["recording"], "Synthetic words", Takes, false, "one:0 words"),
        new(["recording"], "héllo", new(true, 1), false, "one:0 words"),
        // Several: one album where the service makes one, else one by one; either way the words last on their own.
        new(["photo", "photo", "photo"], "Synthetic words", null, true, "album:0,1,2 words"),
        new(["photo", "photo", "photo"], "Synthetic words", null, false, "one:0 one:1 one:2 words"),
        new(["photo", "photo"], "", null, true, "album:0,1"),
        new(["photo", "photo"], "", null, false, "one:0 one:1"),
        new(["photo", "photo", "photo"], "Synthetic words", Takes, true, "album:0,1,2 words"),
        // A caption answer means nothing for several files.
        new(["photo", "document"], "Synthetic words", Takes, false, "one:0 one:1 words"),
        new(["photo", "gif"], "", null, false, "one:0 one:1"),
        // Not asked or not answered: the words on their own, the files one by one.
        new(["photo"], "Synthetic words", null, false, "one:0 words"),
        new(["photo", "photo"], "Synthetic words", null, false, "one:0 one:1 words"),
        // Words only, where no file is left to send.
        new([], "Synthetic words", null, false, "words"),
        new([], "", null, false, ""),
    ];

    private static void Shared()
    {
        foreach (var (item, index) in Cases.Select((item, index) => (item, index)))
        {
            var plan = SendPlan.Make([.. item.Files.Select(File)], string.Concat(Enumerable.Repeat(item.Words, item.Repeat)), false, item.Caption, item.Album);
            Check(Pieces(plan) == item.Pieces, $"case {index} planned {Pieces(plan)}");
        }
        var text = JsonSerializer.Serialize(new
        {
            about = "The window's SendPlan cases the phone's SendPlan (OutgoingFiles.kt) plans alike, written by the harness's SendPlanChecks and read by the phone's " +
                "OutgoingFilesTest. files: kinds (photo, gif, video, document, recording); words: repeated repeat times; caption: the service's answer, null " +
                "where not asked or not answered; album: the service's answer; pieces: album:<files>, one:<file> with +caption when it carries the words, words.",
            cases = Cases.Select(item => new
            {
                files = item.Files, words = item.Words, repeat = item.Repeat,
                caption = item.Caption is { } caption ? new { supported = caption.Supported, maxLength = caption.MaxLength } : null,
                album = item.Album, pieces = item.Pieces,
            }),
        }, FixtureFiles.Json);
        FixtureFiles.Written("send-plan.json", text, "MESSAGES_SEND_PLAN_FIXTURE_WRITE", "the shared send plan cases");
    }

    private static void Asks()
    {
        Check(SendPlan.AsksCaption(1, "Synthetic words", false) && !SendPlan.AsksCaption(1, " ", false) && !SendPlan.AsksCaption(2, "Synthetic words", false));
        Check(SendPlan.AsksAlbum(2) && !SendPlan.AsksAlbum(1));
    }

    // The window's composer refuses a caption too long, so the plan says so; no caption offered (a recording's) was not
    // too long.
    private static void TooLong()
    {
        Check(Shape(SendPlan.Make(Photos(1), "héllo", false, new(true, 5), false)) == "one:0 words (too long)");
        Check(Shape(SendPlan.Make(Photos(1), new string('a', TextLimit.Default + 1), false, Takes, false)) == "one:0 words (too long)");
        // A service's limit above the default is held to the default, and that is too long too.
        Check(Shape(SendPlan.Make(Photos(1), new string('a', TextLimit.Default + 1), false, new(true, int.MaxValue), false)) == "one:0 words (too long)");
        Check(Shape(SendPlan.Make([File("recording", 0)], "héllo", false, new(true, 1), false)) == "one:0 words");
    }

    private static void Several()
    {
        // The window asks any two files about an album, and follows the answer.
        Check(Shape(SendPlan.Make([Photo(0), File("document", 1)], "", false, null, true)) == "album:0,1");
        // An album changes nothing of where the words go (the composer settles the words before it asks for one).
        foreach (var words in new[] { "", "Synthetic words" })
            foreach (var count in new[] { 1, 2, 3 })
            {
                var one = SendPlan.Make(Photos(count), words, false, Takes, false);
                var album = SendPlan.Make(Photos(count), words, false, Takes, true);
                Check(one.Captioned == album.Captioned && one.WordsApart == album.WordsApart && one.CaptionTooLong == album.CaptionTooLong, $"{count} files, words {words.Length}");
            }
    }

    private static void Reply()
    {
        Check(!SendPlan.AsksCaption(1, "Synthetic words", true));
        // A reply's words go on their own (as the reply), whatever the service would say of captions.
        Check(Shape(SendPlan.Make(Photos(1), "Synthetic words", true, Takes, false)) == "one:0 words");
        Check(Shape(SendPlan.Make(Photos(1), "héllo", true, new(true, 1), false)) == "one:0 words");
    }
}
