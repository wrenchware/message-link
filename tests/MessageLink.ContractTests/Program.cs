using System.Net;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using static MessageLink.Presentation.Services.AttachmentBatchRules;

// Started again as a helper or app stand-in by LifecycleProbeChecks: that, and nothing else.
if (LifecycleProbeChecks.IsChild(args)) return await LifecycleProbeChecks.RunChildAsync(args);
// Started as a stand-in browser by the Linux launcher (FakeChromium), or asked for the real-browser smoke run
// (ChromiumSmoke); neither runs the checks.
if (FakeChromium.IsChild(args)) return await FakeChromium.RunChildAsync(args);
// The backup file's Argon2id at its least, so the many backups the checks write and open don't each spend 64 MiB and
// three passes (BackupChecks derives once at the real cost).
MessageLink.App.Services.Backup.BackupFile.Kdf = new(8, 1, 1);
// The harness starts its helpers on Windows, as the PC's server does (NewcomerSignInChecks reads Linux's table itself).
MessageLink.App.Services.HelperStartFailure.Platform = MessageLink.WindowsPlatform.WindowsHelperStarts.Table;
if (args.Contains("--smb-fixture", StringComparer.Ordinal)) return await ServerBackupChecks.RunSmbFixtureAsync();
// The real Hermes test profile, only on request and only with its address, profile and key file given
// (HermesLiveChecks); never part of a run.
if (args.Contains("--hermes-live", StringComparer.Ordinal)) { await HermesLiveChecks.RunAsync(); return 0; }
if (ChromiumSmoke.Asked(args))
{
    var smoked = await ChromiumSmoke.RunAsync(args);
    await HarnessIsolation.RemoveAsync();
    return smoked;
}
// The sign-in browser against a real Chromium and local pages, by hand.
if (ChromiumSignInSmoke.Asked(args))
{
    var signInSmoked = await ChromiumSignInSmoke.RunAsync(args);
    await HarnessIsolation.RemoveAsync();
    return signInSmoked;
}
HarnessLock.Take();
var passed = 0;
var failed = new List<string>();
// Which build this is, so a run shows it is the binary just built and not a stale second output folder that
// `--no-build` ran (building the test project on its own can write one).
Console.WriteLine($"Harness built {File.GetLastWriteTimeUtc(typeof(HarnessIsolation).Assembly.Location):u}");
Only.Parse(args);
if (Only.Active) Console.WriteLine($"ONLY suites and checks naming: {string.Join(", ", Only.Words)}");
await Test("The harness keeps to its own data root", () =>
{
    var root = Path.GetFullPath(HarnessIsolation.DataRoot);
    Check(MessageLink.App.Services.AppPaths.IsIsolated && MessageLink.App.Services.AppPaths.DataRoot == root);
    Check(root.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase));
    Check(MessageLink.App.Services.AppLog.FilePath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    return Task.CompletedTask;
});
await Test("Instagram sign-in stays on HTTPS first-party hosts and blocks conversation navigation", () =>
{
    Check(MessageLink.Instagram.Spike.InstagramSignInRules.RequiredCookies.SequenceEqual(["sessionid", "csrftoken", "ds_user_id", "mid", "ig_did"]));
    foreach (var url in new[] { "https://www.instagram.com/accounts/login/", "https://instagram.com/challenge/" })
        Check(MessageLink.Instagram.Spike.InstagramSignInRules.IsLoginNavigation(url));
    foreach (var url in new[] { "http://instagram.com/", "https://instagram.com.attacker.test/", "https://notinstagram.com/", "https://instagram.com:444/", "https://user@instagram.com/", "file:///tmp/signin", "https://facebook.com/", "https://www.instagram.com/direct/t/123/", "https://www.instagram.com/direct/inbox/", "https://www.instagram.com/%64irect/t/123/" })
        Check(!MessageLink.Instagram.Spike.InstagramSignInRules.IsLoginNavigation(url));
    foreach (var domain in new[] { ".instagram.com", "www.instagram.com" })
        Check(MessageLink.Instagram.Spike.InstagramSignInRules.ReadCookie("optional_first_party", domain, "synthetic") == "synthetic");
    foreach (var domain in new[] { "facebook.com", "instagram.com.attacker.test", "notinstagram.com" })
        Check(MessageLink.Instagram.Spike.InstagramSignInRules.ReadCookie("sessionid", domain, "synthetic") is null);
    Check(MessageLink.Instagram.Spike.InstagramSignInRules.ReadCookie("bad;name", ".instagram.com", "synthetic") is null);
    Check(MessageLink.Instagram.Spike.InstagramSignInRules.ReadCookie("sessionid", ".instagram.com", "") is null);
    Check(MessageLink.Instagram.Spike.InstagramSignInRules.ReadCookie("sessionid", ".instagram.com", new string('x', 32768)) is null);
    return Task.CompletedTask;
});
await Test("Google indexing yields to every provider's composer and resumes only after the quiet period", () =>
{
    long now = 100_000;
    var activity = new MessageLink.App.Services.GoogleMessages.GoogleIndexActivity(() => now);
    var quiet = TimeSpan.FromSeconds(15);
    Check(!activity.RecentlyActive(quiet));
    foreach (var chat in new[] { "google-direct:test", "messenger:test", "gvoice:test", "future-provider:test" })
    {
        activity.NoteComposerActivity(chat);
        Check(activity.RecentlyActive(quiet));
        now += 14_999;
        Check(activity.RecentlyActive(quiet));
        activity.NoteComposerActivity(chat); // Continuing to type extends the pause.
        now += 14_999;
        Check(activity.RecentlyActive(quiet));
        now++;
        Check(!activity.RecentlyActive(quiet));
    }
    activity.NoteComposerActivity(null);
    activity.NoteComposerActivity("");
    Check(!activity.RecentlyActive(quiet));
    activity.NoteForeground();
    Check(activity.RecentlyActive(quiet));
    now += 15_000;
    Check(!activity.RecentlyActive(quiet));
    return Task.CompletedTask;
});
await Test("The gallery collects videos beside photos while the viewer's photo set stays photographs", () =>
{
    // A video somebody sent is as much part of what was shared as a picture is, so the gallery collects both. The
    // viewer walks its set with the arrow keys, though, and stepping from a picture into a clip is not what those
    // keys mean — so Collect and Dated, which feed that set, stay photographs only.
    var at = DateTimeOffset.UtcNow;
    MessageLink.Core.Messaging.MessageAttachment Attachment(string id, string type, string? mime) =>
        new(id + ".x", type, mime, 10, false, false, false, Id: id);
    var message = new MessageLink.Core.Messaging.ChatMessage("m", "c", "p", "Person", at, "m", "shared", "TEXT",
        false, false, false, null, null,
        [Attachment("pic", "img", "image/jpeg"), Attachment("clip", "video", "video/mp4"),
         Attachment("doc", "file", "application/pdf")], [],
        new(null, null, null, null, new Dictionary<string, bool?>()));
    var photosOnly = MessageLink.Presentation.Services.ThreadPhotos.Collect([message]);
    Check(photosOnly.Length == 1 && photosOnly[0].Id == "pic");
    var media = MessageLink.Presentation.Services.ThreadPhotos.DatedMedia([message]);
    Check(media.Length == 2);
    Check(media.Count(item => item.IsVideo) == 1 && media.Single(item => item.IsVideo).Attachment.Id == "clip");
    // A file is not media the gallery can draw, so it is not collected and no tab pretends otherwise.
    Check(media.All(item => item.Attachment.Id != "doc"));
    // Every collected item carries the time of the message that brought it, which is the only time it has.
    Check(media.All(item => item.At == at));
    Check(MessageLink.Presentation.Services.ThreadPhotos.IsVideo(Attachment("v", "video", null)));
    Check(MessageLink.Presentation.Services.ThreadPhotos.IsVideo(Attachment("v", "other", "video/quicktime")));
    Check(!MessageLink.Presentation.Services.ThreadPhotos.IsVideo(Attachment("p", "img", "image/png")));
    // And the count says what it is counting rather than calling a clip a photograph.
    var Describe = MessageLink.Presentation.Services.PhotoGalleryStatus.Describe;
    Check(Describe(2, 0, false) == "2 photos");
    Check(Describe(2, 0, false, "item") == "2 items");
    Check(Describe(1, 0, false, "video") == "1 video");
    Check(Describe(0, 0, false, "video") == "No videos are available in this conversation.");
    return Task.CompletedTask;
});
await Test("Photo gallery headings name recent days and then months, and every boundary lands where it reads", () =>
{
    // Sixty pictures in one unbroken grid is a wall with no landmarks. These are the headings over it, and the point
    // of them is that somebody can tell this morning from March without opening anything.
    var Heading = MessageLink.Presentation.Services.PhotoGalleryGrouping.Heading;
    // Local, because a day is the viewer's day: a photo taken at half past midnight belongs to the date they would
    // say it was, not to whatever date it is in UTC at that moment.
    static DateTimeOffset Local(int year, int month, int day, int hour) =>
        new(new DateTime(year, month, day, hour, 30, 0, DateTimeKind.Local));
    var now = Local(2026, 9, 20, 14);
    Check(Heading(now, now) == "Today");
    Check(Heading(now.AddHours(-14), now) == "Today");                 // Earlier the same day.
    Check(Heading(now.AddDays(-1), now) == "Yesterday");
    Check(Heading(now.AddDays(-2), now) == "This week");
    Check(Heading(now.AddDays(-6), now) == "This week");
    // Seven days back is not "this week" any more; it is the same month, so it says so.
    Check(Heading(now.AddDays(-7), now) == "This month");
    Check(Heading(now.AddDays(-19), now) == "This month");             // The 1st, still September.
    // Out of the month, into month names. The year is only named once it is no longer this one, because "August"
    // stops meaning one month as soon as there have been two of them.
    Check(Heading(now.AddDays(-25), now) == "August");
    Check(Heading(Local(2026, 1, 4, 9), now) == "January");
    Check(Heading(Local(2025, 12, 31, 9), now) == "December 2025");
    Check(Heading(Local(2024, 9, 20, 9), now) == "September 2024");
    // A photo dated ahead of the clock is somebody's device disagreeing, not a category of its own.
    Check(Heading(now.AddDays(3), now) == "Today");
    // Every heading is non-empty, and the recent ones are the only ones that are words rather than dates.
    for (var back = 0; back < 400; back++)
    {
        var text = Heading(now.AddDays(-back), now);
        Check(!string.IsNullOrWhiteSpace(text));
        Check(back > 0 || text == "Today");
    }
    var Count = MessageLink.Presentation.Services.PhotoGalleryGrouping.Count;
    Check(Count(1) == "1 item" && Count(0) == "0 items" && Count(8) == "8 items");
    return Task.CompletedTask;
});
await Test("The photo gallery omits pictures a provider has lost and says how many are gone", () =>
{
    // A wall of pictures with holes in it says only that something is broken, so a tile whose picture the provider
    // no longer holds is taken out. It is still counted: "63 photos" for a conversation that plainly had more is its
    // own kind of wrong.
    var Describe = MessageLink.Presentation.Services.PhotoGalleryStatus.Describe;
    Check(Describe(0, 0, false) == "No photos are available in this conversation.");
    Check(Describe(0, 0, true) == "No photos in the messages loaded so far.");
    Check(Describe(1, 0, false) == "1 photo");
    Check(Describe(12, 0, false) == "12 photos");
    Check(Describe(12, 0, true) == "12 photos · scroll for earlier messages");
    Check(Describe(12, 1, false) == "12 photos · 1 is no longer stored by its service");
    Check(Describe(12, 3, true) == "12 photos · 3 are no longer stored by their service · scroll for earlier messages");
    Check(Describe(1, 2, false) == "1 photo · 2 are no longer stored by their service");
    // Everything gone reads as a fact about the conversation, not as an empty gallery.
    Check(Describe(0, 1, false) == "The only photo here is no longer stored by its service.");
    Check(Describe(0, 4, false) == "None of the 4 photos here are still stored by their service.");
    Check(Describe(0, 4, true) == "None of the 4 photos here are still stored by their service.");
    // Nothing ever claims a count it cannot show.
    foreach (var shown in new[] { 0, 1, 9 })
        foreach (var lost in new[] { 0, 1, 5 })
            foreach (var more in new[] { false, true })
            {
                var text = Describe(shown, lost, more);
                Check(text.Length > 0 && !text.Contains("  "));
                // The hint is only offered when there is something to scroll: an empty grid cannot be.
                Check(text.Contains("scroll for earlier messages") == (more && shown > 0));
                Check(lost > 0 || !text.Contains("no longer stored"));
            }
    return Task.CompletedTask;
});
await Test("The shared composer activity is noted by every provider's composer and lapses on its own", () =>
{
    // The Google one above throttles Google's background indexing and is consulted only inside that backend, so it
    // holds back no Messenger or Google Voice event burst. This is the shared one the synchronization apply asks, which
    // is where every provider's events converge.
    long now = 100_000;
    var typing = new MessageLink.Presentation.Services.ComposerActivity(() => now);
    var quiet = TimeSpan.FromMilliseconds(900);
    // Nothing is held back before anybody has typed, so a launch is never slowed by this.
    Check(!typing.RecentlyActive(quiet));
    foreach (var chat in new[] { "google-direct:test", "messenger:test", "gvoice:test", "instagram:test", "future-provider:test" })
    {
        typing.Note(chat);
        Check(typing.RecentlyActive(quiet));
        now += 899;
        Check(typing.RecentlyActive(quiet));
        typing.Note(chat); // Still typing keeps the wider window.
        now += 899;
        Check(typing.RecentlyActive(quiet));
        now++;
        Check(!typing.RecentlyActive(quiet)); // Stopping restores the ordinary window at once.
    }
    // A composer with no conversation is not somebody typing into one.
    typing.Note(null);
    typing.Note("");
    Check(!typing.RecentlyActive(quiet));
    typing.Note();
    Check(typing.RecentlyActive(quiet));
    return Task.CompletedTask;
});
await Test("Thread photo navigation preserves attachment order and repeated originals, excluding unavailable content", () =>
{
    var first = new MessageLink.Core.Messaging.MessageAttachment("one.jpg", "img", "image/jpeg", 10, false, false, false, Id: "photo-one");
    var repeated = first with { Name = "one-again.jpg" };
    var second = first with { Id = "photo-two" };
    MessageLink.Core.Messaging.ChatMessage Message(string id, params MessageLink.Core.Messaging.MessageAttachment[] attachments) =>
        new(id, "thread", "sender", null, DateTimeOffset.UtcNow, id, "", "text", false, false, false, null, null, attachments, [], new(null, null, null, null, new Dictionary<string, bool?>()));
    var collected = MessageLink.Presentation.Services.ThreadPhotos.Collect([
        Message("1", first, second), Message("2", repeated),
        Message("3", first with { Link = "https://example.com" }, first with { IsSticker = true }, first with { Type = "video", MimeType = "video/mp4" }),
        Message("4", first) with { IsDeleted = true }, Message("5", first) with { IsHidden = true }]);
    Check(collected.SequenceEqual([first, second, repeated]));
    Check(MessageLink.Presentation.Services.ThreadPhotos.IndexOf(collected, repeated) == 2);
    Check(MessageLink.Presentation.Services.ThreadPhotos.IndexOf(collected, second with { Name = "enriched.jpg" }) == 1);
    Check(MessageLink.Presentation.Services.ThreadPhotos.IndexOf(collected, first with { Id = "unknown" }) == -1);
    return Task.CompletedTask;
});
await Test("Nearby photo messages group without losing originals or crossing caption/sender boundaries", () =>
{
    var stamp = DateTimeOffset.UtcNow;
    var photo = new MessageLink.Core.Messaging.MessageAttachment("photo.jpg", "img", "image/jpeg", 10, false, false, false, Id: "original");
    MessageLink.Core.Messaging.ChatMessage Photo(int index) => new(index.ToString(), "thread", "sender", null, stamp.AddSeconds(index), index.ToString(), "", "text", false, false, false, null, null, [photo], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    var chat = new MessageLink.Core.Messaging.ChatSummary("thread", "mock", "Synthetic", "Mock", "single", null, 0, false, false, false, false, null, null, [], null, null, MessageLink.Core.Messaging.ChatCapabilities.Unknown, [], 0);
    var network = "Mock";
    MessageLink.Presentation.ViewModels.MessageItemViewModel[] Rows(params MessageLink.Core.Messaging.ChatMessage[] messages)
    {
        var lookup = messages.ToDictionary(m => m.Id);
        var rows = messages.Select((m, i) => MessageLink.Presentation.ViewModels.MessageRow.Derive(m, i > 0 ? messages[i - 1] : null, chat, lookup)).ToArray();
        MessageLink.Presentation.Services.PhotoGroups.Apply(rows, network);
        return [.. rows.Select(row => new MessageLink.Presentation.ViewModels.MessageItemViewModel(row))];
    }
    foreach (var count in new[] { 2, 3, 4, 6 })
    {
        var originals = Enumerable.Range(0, count).Select(Photo).ToArray();
        var rows = Rows(originals);
        Check(rows.Take(count - 1).All(r => r.IsPhotoGroupMember));
        Check(rows[^1].PhotoGroupMessages.SequenceEqual(originals) && rows[^1].ShowDate && rows[^1].ShowHeader);
        Check(rows.Select(r => r.Message).SequenceEqual(originals));
    }
    Check(Rows(Enumerable.Range(0, 7).Select(Photo).ToArray())[^1].PhotoGroupMessages.Count == 0);
    // Reactions on any photo keep the set whole; the set shows them together and acts on its first photo.
    var reacted = Rows(Photo(0) with { Reactions = [new("\U0001F44D", "friend")] }, Photo(1), Photo(2), Photo(3) with { Reactions = [new("❤", "self"), new("\U0001F44D", "other")] });
    Check(reacted.Take(3).All(r => r.IsPhotoGroupMember) && reacted[^1].PhotoGroupMessages.Count == 4);
    Check(reacted[^1].ActionMessage.Id == "0" && reacted[0].ActionMessage.Id == "0" && Rows(Photo(5))[0].ActionMessage.Id == "5");
    Check(reacted[^1].ReactionChips.Select(chip => chip.Emoji).OrderBy(e => e, StringComparer.Ordinal).SequenceEqual(new[] { "❤", "\U0001F44D" }.OrderBy(e => e, StringComparer.Ordinal)));
    Check(reacted[^1].HasReactions && reacted[^1].ReactionChips.Count == 2);
    var groupedRows = Rows(Photo(0), Photo(1));
    var separateRows = Rows(Photo(0), Photo(1) with { Text = "New caption" });
    Check(!groupedRows[0].HasSameContent(separateRows[0]) && !groupedRows[1].HasSameContent(separateRows[1]));
    groupedRows[0].UpdateFrom(separateRows[0].Row); groupedRows[1].UpdateFrom(separateRows[1].Row);
    Check(!groupedRows[0].IsPhotoGroupMember && groupedRows[1].PhotoGroupMessages.Count == 0);
    foreach (var boundary in new[] {
        Photo(1) with { Text = "Caption" }, Photo(1) with { Attachments = [photo with { Caption = "Caption" }] },
        Photo(1) with { SenderId = "other" }, Photo(1) with { IsOutgoing = true },
        Photo(1) with { ReplyToId = "0" }, Photo(1) with { IsDeleted = true },
        Photo(1) with { Timestamp = stamp.AddMinutes(6) }, Photo(1) with { Attachments = [photo with { IsSticker = true }] },
        Photo(1) with { Delivery = new(null, null, null, null, new Dictionary<string, bool?>()) { Local = new(MessageLink.Core.Messaging.LocalSendState.Rejected) } } })
        Check(Rows(Photo(0), boundary).All(r => !r.IsPhotoGroupMember && r.PhotoGroupMessages.Count == 0));
    network = "Messenger";
    var messengerRows = Rows(Photo(0) with { Timestamp = stamp.AddSeconds(-10) },
        Photo(1) with { Timestamp = stamp }, Photo(2) with { Timestamp = stamp }, Photo(3) with { Timestamp = stamp });
    Check(!messengerRows[0].IsPhotoGroupMember && messengerRows[0].PhotoGroupMessages.Count == 0);
    Check(messengerRows[^1].PhotoGroupMessages.Count == 3 && messengerRows[1].IsPhotoGroupMember);
    Check(Rows(Photo(0), Photo(1))[^1].PhotoGroupMessages.Count == 2);
    Check(Rows(Photo(0), Photo(1) with { Timestamp = stamp.AddSeconds(3) }).All(r => !r.IsPhotoGroupMember));
    var portrait = MessageLink.Presentation.Services.PhotoPresentation.StripTile(photo with { Width = 1200, Height = 1600 });
    var landscape = MessageLink.Presentation.Services.PhotoPresentation.StripTile(photo with { Width = 1600, Height = 1000 });
    Check(portrait.Width == 210 && portrait.Height == 280 && landscape.Width == 220 && landscape.Height == 137.5);
    var screenshot = MessageLink.Presentation.Services.PhotoPresentation.StripTile(photo with { Width = 1600, Height = 400 });
    Check(screenshot.Width == 220 && screenshot.Height == 55);
    Check(Math.Abs(portrait.Width / portrait.Height - 1200d / 1600) < .001);
    Check(portrait.Height * 2.2 <= 620); // Three overlapping portraits stay bounded.
    Check(MessageLink.Presentation.Services.PhotoPresentation.StripTile(photo with { Width = double.NaN, Height = 1600 }).Height == 220);
    return Task.CompletedTask;
});
await Test("Messenger encrypted attachments send accompanying text separately so Facebook Web can show it", () =>
{
    var ordinary = new MessageLink.App.Services.Messenger.MessengerChat("synthetic", "Generated", [], "", DateTimeOffset.UtcNow, false, false);
    var supports = MessageLink.App.Services.Messenger.MessengerModels.SupportsAttachmentCaption;
    Check(SendPlanChecks.Words(1, true, supports(ordinary)) == (true, false));
    foreach (var chat in new[] { ordinary with { Encrypted = true }, ordinary with { Encrypted = true, Group = true },
        ordinary with { ReadOnly = true }, null })
    {
        Check(SendPlanChecks.Words(1, true, supports(chat)) == (false, true));
        Check(SendPlanChecks.Words(1, false, supports(chat)) == (false, false));
    }
    Check(SendPlanChecks.Words(2, true, supports(ordinary with { Encrypted = true })) == (false, true));
    return Task.CompletedTask;
});
await Test("Multi-photo drafts enforce bounds, keep captions out of sets and stop after uncertain sends", () =>
{
    var photo = new MessageLink.Presentation.Services.AttachmentBatchItem("image/jpeg", 5 * 1024 * 1024);
    const string chat = "google:1";
    Check(Validate(chat, 0, 0, 0, Enumerable.Repeat(photo, 10).ToArray()) is null);
    Check(Validate(chat, 0, 0, 0, Enumerable.Repeat(photo, 11).ToArray())?.Contains("10 photos") == true);
    Check(Validate(chat, 0, 0, 0, [photo, new("application/pdf", 10)])?.Contains("photos") == true);
    // iPhone photos on a PC that registers no Content Type for .heic are still photos, and may be chosen together.
    var heic = MessageLink.Presentation.Services.FileTypes.Sent("IMG_0701.HEIC", "");
    Check(heic == "image/heic" && Validate(chat, 0, 0, 0, [photo, new(heic, 10)]) is null);
    // And they are staged as JPEGs: Google Messages for Web sends a HEIC as an unreadable .bin.
    Check(MessageLink.Presentation.Services.AttachmentBatchRules.ConvertsToJpeg(heic) && MessageLink.Presentation.Services.AttachmentBatchRules.ConvertsToJpeg("image/HEIF")
        && !MessageLink.Presentation.Services.AttachmentBatchRules.ConvertsToJpeg("image/jpeg"));
    Check(MessageLink.Presentation.Services.FileTypes.Sent("notes.xyz", null) == "application/octet-stream");
    // The types Windows' registry can give these are replaced by the file's own: a .zip sent to Google as
    // x-zip-compressed reaches the phone with no extension, and a .csv or .rtf would go as Excel or Word.
    foreach (var (name, windows, sent) in new[] {
        ("a.zip", "application/x-zip-compressed", "application/zip"), ("B.ZIP", "", "application/zip"),
        ("data.csv", "application/vnd.ms-excel", "text/csv"), ("letter.rtf", "application/msword", "application/rtf"),
        ("card.vcf", "text/x-vcard", "text/vcard"), ("a.7z", "application/x-compressed", "application/x-7z-compressed"),
        ("a.rar", "application/x-compressed", "application/vnd.rar"), ("a.gz", "application/x-gzip", "application/gzip"),
        ("song.aac", "audio/vnd.dlna.adts", "audio/aac"), ("song.flac", "audio/x-flac", "audio/flac"),
        ("clip.avi", "video/avi", "video/x-msvideo"), ("a.heic", "image/heif", "image/heic"),
        ("notes.md", "", "text/markdown"), ("app.log", "", "text/plain"), ("feed.xml", "text/xml", "text/xml"),
        // An ending this table doesn't know keeps what Windows said, and none at all is a plain file.
        ("setup.exe", "application/x-msdownload", "application/x-msdownload"), ("notes.xyz", "application/octet-stream", "application/octet-stream"),
        // A drawing is never made a photo by its ending, so it never joins a photo set.
        ("drawing.svg", "text/xml", "text/xml"), ("drawing.svg", "", "application/octet-stream") })
        if (MessageLink.Presentation.Services.FileTypes.Sent(name, windows) is var type && type != sent) throw new Exception(name + " is sent as " + type);
    Check(Validate(chat, 0, 0, 0, [photo with { Length = 50L * 1024 * 1024 + 1 }]) == "Choose files under 50 MB each.");
    Check(Validate(chat, 1, 99 * 1024 * 1024, 99 * 1024 * 1024, [photo])?.Contains("100 MB") == true);
    Check(Validate(chat, 0, 0, AllDraftBytesLimit - 1024, [photo])?.Contains("another attachment draft") == true);
    Check(SendPlanChecks.Words(1, true, true) == (true, false));
    Check(SendPlanChecks.Words(2, true, true) == (false, true));
    Check(SendPlanChecks.Words(2, false, true) == (false, false));
    Check(NoticeAfter(MessageLink.Presentation.Services.OutgoingState.Unknown));
    Check(!ContinueBatch(MessageLink.Presentation.Services.OutgoingState.Unknown));
    Check(!NoticeAfter(MessageLink.Presentation.Services.OutgoingState.Rejected));
    return Task.CompletedTask;
});
await Test("Attachment limits: a file to a Hermes conversation may be 100 MB, every other conversation keeps 50 MB", () =>
{
    const long Megabyte = 1024 * 1024;
    var file = new MessageLink.Presentation.Services.AttachmentBatchItem("application/pdf", 60 * Megabyte);
    Check(Validate("hermes:default", 0, 0, 0, [file]) is null);
    Check(Validate("google:1", 0, 0, 0, [file]) == "Choose files under 50 MB each.");
    Check(Validate("hermes:default", 0, 0, 0, [file with { Length = 100 * Megabyte }]) is null);
    Check(Validate("hermes:default", 0, 0, 0, [file with { Length = 100 * Megabyte + 1 }]) == "Choose files under 100 MB each.");
    Check(FileBytesLimit("hermes:default") == 100 * Megabyte && FileBytesLimit("google:1") == ServiceFileBytes && ServiceFileBytes == 50 * Megabyte);
    return Task.CompletedTask;
});
await Test("Photo set saves preserve originals, existing files and successes while cleaning failed partials", async () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "messages-photo-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
        var photo = new MessageLink.Core.Messaging.MessageAttachment("photo", "img", "image/png", 3, false, false, false, Id: "ok");
        await File.WriteAllBytesAsync(Path.Combine(folder, "01-photo.png"), [9]);
        var result = await MessageLink.Presentation.Services.PhotoSetSaver.SaveAsync([photo, photo with { Id = "fail" }, photo], folder,
            async (attachment, stream, token) => { await stream.WriteAsync(new byte[] { 1, 2, 3 }, token); if (attachment.Id == "fail") throw new IOException("Synthetic failure"); });
        Check(result == (2, 1));
        Check((await File.ReadAllBytesAsync(Path.Combine(folder, "01-photo.png"))).SequenceEqual(new byte[] { 9 }));
        Check((await File.ReadAllBytesAsync(Path.Combine(folder, "01-photo (1).png"))).SequenceEqual(new byte[] { 1, 2, 3 }));
        Check(File.Exists(Path.Combine(folder, "03-photo.png")) && !Directory.EnumerateFiles(folder, "*.partial").Any());
        using var cancellation = new CancellationTokenSource();
        try
        {
            await MessageLink.Presentation.Services.PhotoSetSaver.SaveAsync([photo], folder,
                async (_, stream, token) => { await stream.WriteAsync(new byte[] { 4 }, token); cancellation.Cancel(); token.ThrowIfCancellationRequested(); }, cancellation.Token);
            Check(false);
        }
        catch (OperationCanceledException) { }
        Check(!Directory.EnumerateFiles(folder, "*.partial").Any());
    }
    finally { foreach (var file in Directory.EnumerateFiles(folder)) File.Delete(file); Directory.Delete(folder); }
});
await Test("Photo collages place every tile without overlap, including odd and large counts", () =>
{
    for (var count = 2; count <= 100; count++)
    {
        var occupied = new HashSet<(int, int)>();
        var columns = count <= 4 ? 2 : 3;
        for (var index = 0; index < count; index++)
        {
            var cell = MessageLink.Presentation.Services.PhotoPresentation.Cell(count, index);
            Check(cell.Column >= 0 && cell.Column + cell.ColumnSpan <= columns && cell.Row >= 0);
            for (var row = cell.Row; row < cell.Row + cell.RowSpan; row++)
                for (var column = cell.Column; column < cell.Column + cell.ColumnSpan; column++) Check(occupied.Add((column, row)));
        }
    }
    Check(MessageLink.Presentation.Services.PhotoPresentation.Cell(3, 0).RowSpan == 2);
    return Task.CompletedTask;
});
await Test("Photo captions remain distinct from filenames, link descriptions and provider message text", () =>
{
    var media = new MessageLink.App.Services.Messenger.MessengerMedia("photo", "filename.jpg", "image/jpeg", 10, 1200, 800, false, Caption: "At the lake");
    var message = MessageLink.App.Services.Messenger.MessengerModels.Map(new MessageLink.App.Services.Messenger.MessengerMessage("1", "2", "3", null, "At the lake", DateTimeOffset.UtcNow, false, false, Media: [media]));
    Check(message.Attachments[0].Caption == "At the lake");
    Check(MessageLink.Presentation.Services.PhotoPresentation.Captions(message) == "");
    Check(MessageLink.Presentation.Services.PhotoPresentation.Captions(message with { Text = "", Attachments = [message.Attachments[0], message.Attachments[0]] }) == "At the lake");
    Check(MessageLink.Presentation.Services.PhotoPresentation.Captions(message with { Text = "", IsDeleted = true }) == "");
    Check(MessageLink.Presentation.Services.PhotoPresentation.Captions(message with { Text = "", IsHidden = true }) == "");
    Check(MessageLink.Presentation.Services.PhotoPresentation.Captions(message with { Text = "", Attachments = [message.Attachments[0] with { Caption = null, Description = "Link description" }] }) == "");
    var chat = new MessageLink.App.Services.GoogleMessages.GoogleChat("2", "Synthetic", [], "", DateTimeOffset.UtcNow, false, false);
    var google = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(new("1", "2", "3", "", DateTimeOffset.UtcNow, "INCOMING_COMPLETE", Media: [new("photo", "filename.jpg", "image/jpeg", 10, 1200, 800, Caption: "Google caption")]), chat);
    Check(MessageLink.Presentation.Services.PhotoPresentation.Captions(google) == "Google caption");
    var roundTrip = System.Text.Json.JsonSerializer.Deserialize<MessageLink.Core.Messaging.ChatMessage>(System.Text.Json.JsonSerializer.Serialize(google))!;
    Check(roundTrip.Attachments[0].Caption == "Google caption");
    return Task.CompletedTask;
});
await Test("Messenger share cards with no picture draw as link cards with nothing to fetch", () =>
{
    const string link = "https://www.facebook.com/share/p/synthetic/";
    var words = new MessageLink.App.Services.Messenger.MessengerMedia("e2ee:m:share:card", "Synthetic post", null, 0, 0, 0, false, Link: link, Description: "Synthetic author");
    var pictured = new MessageLink.App.Services.Messenger.MessengerMedia("e2ee:m:share:0", "Synthetic post", "image/jpeg", 0, 600, 400, false, Link: link);
    var file = new MessageLink.App.Services.Messenger.MessengerMedia("file", "notes.pdf", null, 10, 0, 0, false);
    var message = MessageLink.App.Services.Messenger.MessengerModels.Map(new MessageLink.App.Services.Messenger.MessengerMessage("m", "2", "3", null, link, DateTimeOffset.UtcNow, false, false, Media: [words, pictured, file]));
    var card = message.Attachments[0];
    Check(card.Type == "img" && card.Id is null && card.SourceUrl is null && card.MimeType is null && card.Link == link);
    Check(card.Name == "Synthetic post" && card.Description == "Synthetic author");
    Check(message.Attachments[1].Id is { Length: > 0 } && message.Attachments[1].MimeType == "image/jpeg");
    Check(message.Attachments[2].Type == "file" && message.Attachments[2].Id is { Length: > 0 } && message.Attachments[2].Link is null);
    // The link stays the message's words, so the list and notifications read it, not "Photo".
    Check(MessageLink.Presentation.ViewModels.MessageRow.PreviewText(message) == link);
    var roundTrip = System.Text.Json.JsonSerializer.Deserialize<MessageLink.Core.Messaging.ChatMessage>(System.Text.Json.JsonSerializer.Serialize(message))!;
    Check(roundTrip.Attachments[0].Id is null && roundTrip.Attachments[0].Link == link);
    // The same card on its next update, so its bubble keeps it rather than rebuilding it; another link is another card.
    Check(MessageLink.Presentation.Services.AttachmentIdentity.SameMedia(card, roundTrip.Attachments[0]));
    Check(!MessageLink.Presentation.Services.AttachmentIdentity.SameMedia(card, card with { Link = link + "other" }));
    Check(!MessageLink.Presentation.Services.AttachmentIdentity.SameMedia(card with { Link = null }, card with { Link = null }));
    return Task.CompletedTask;
});
await Test("Meta AI fallback renders cached blank replies without replacing provider text or media", () =>
{
    var message = MessageLink.App.Services.Messenger.MessengerModels.Map(new MessageLink.App.Services.Messenger.MessengerMessage("ai", "thread", "156025504001094", "Meta AI", "", DateTimeOffset.UtcNow, false, false));
    var chat = MessageLink.App.Services.Messenger.MessengerModels.Map(new MessageLink.App.Services.Messenger.MessengerChat("thread", "Synthetic", [], "", DateTimeOffset.UtcNow, false, true));
    var item = new MessageLink.Presentation.ViewModels.MessageItemViewModel(message, null, chat, new Dictionary<string, MessageLink.Core.Messaging.ChatMessage>());
    Check(item.Body == MessageLink.Presentation.Services.MetaAiMessages.UnavailableReply);
    Check(MessageLink.Presentation.ViewModels.MessageRow.PreviewText(message) == item.Body);
    Check(message.Text == "");
    var restored = System.Text.Json.JsonSerializer.Deserialize<MessageLink.Core.Messaging.ChatMessage>(System.Text.Json.JsonSerializer.Serialize(message with { Text = null }))!;
    Check(MessageLink.Presentation.Services.MetaAiMessages.Text(restored) == item.Body);
    Check(MessageLink.Presentation.Services.MetaAiMessages.Text(message with { Text = " \n\t" }) == item.Body);
    Check(MessageLink.Presentation.Services.MetaAiMessages.Text(message with { Text = "Synthetic AI answer" }) == "Synthetic AI answer");
    Check(MessageLink.Presentation.Services.MetaAiMessages.Text(message with { SenderId = "fb:200", SenderName = "Meta AI" }) == "");
    Check(MessageLink.Presentation.Services.MetaAiMessages.Text(message with { ChatId = "google:thread" }) == "");
    Check(MessageLink.Presentation.Services.MetaAiMessages.Text(message with { IsOutgoing = true }) == "");
    Check(MessageLink.Presentation.Services.MetaAiMessages.Text(message with { IsDeleted = true }) == "");
    Check(MessageLink.Presentation.Services.MetaAiMessages.Text(message with { IsHidden = true }) == "");
    Check(MessageLink.Presentation.Services.MetaAiMessages.Text(message with { Attachments = [new("photo", "img", "image/png", 1, false, false, false)] }) == "");
    item.UpdateFrom(MessageLink.Presentation.ViewModels.MessageRow.Derive(message with { Text = "Synthetic AI answer" }, null, chat, new Dictionary<string, MessageLink.Core.Messaging.ChatMessage>()));
    Check(item.Body == "Synthetic AI answer");
    return Task.CompletedTask;
});
await Test("Compose route hints distinguish media, fallback and unavailable transport", () =>
{
    Check(MessageLink.Presentation.Services.ComposeTransport.Label("RCS",true,true)=="RCS");
    Check(MessageLink.Presentation.Services.ComposeTransport.Label("SMS",false,true)=="SMS");
    Check(MessageLink.Presentation.Services.ComposeTransport.Label("SMS",true,true)=="MMS");
    Check(MessageLink.Presentation.Services.ComposeTransport.Label("SMS/MMS",false,true)=="SMS/MMS");
    Check(MessageLink.Presentation.Services.ComposeTransport.Label("SMS/MMS",true,true)=="MMS");
    Check(MessageLink.Presentation.Services.ComposeTransport.Label("RCS",false,false)=="");
    Check(MessageLink.Presentation.Services.ComposeTransport.Label(null,true,true)=="");
    Check(MessageLink.Presentation.Services.ComposeTransport.Label("unknown",false,true)=="");
    // With a photo attached the text box asks for its caption, still naming the route where there is one.
    Check(MessageLink.Presentation.Services.ComposeTransport.Placeholder("MMS",true)=="Add a caption · MMS");
    Check(MessageLink.Presentation.Services.ComposeTransport.Placeholder("",true)=="Add a caption");
    Check(MessageLink.Presentation.Services.ComposeTransport.Placeholder("RCS",false)=="Message · RCS");
    Check(MessageLink.Presentation.Services.ComposeTransport.Placeholder("",false)=="Message");
    // A linked conversation names the route as the picker does, plus the number or kind that tells two of one service
    // apart.
    {
        static MessageLink.Presentation.ViewModels.ConversationMember M(string id, string network, string? detail = null, string? kind = null) =>
            new(id, network, network, Detail: detail, Kind: kind);
        static string P(MessageLink.Presentation.ViewModels.ConversationMember m, MessageLink.Presentation.ViewModels.ConversationMember[] all, string label = "", bool photo = false) =>
            MessageLink.Presentation.Services.ComposeTransport.Placeholder(m, all, label, photo);
        var google = M("g", "Google Messages", "+1 202-555-0100", "RCS");
        var googleSms = M("gs", "Google Messages", "+1 202-555-0100", "SMS");
        var messenger = M("m", "Messenger");
        var encrypted = M("me", "Messenger", kind: "Encrypted");
        var voice = M("v1", "Google Voice", "(202) 555-0182");
        var voice2 = M("v2", "Google Voice", "(202) 555-0183");
        Check(P(messenger, [google, messenger]) == "Messenger");
        Check(P(google, [google, messenger], "RCS") == "Google Messages · RCS");
        Check(P(google, [google, googleSms, messenger], "RCS") == "Google Messages · RCS");
        Check(P(encrypted, [messenger, encrypted]) == "Messenger · Encrypted");
        Check(P(voice, [voice, voice2]) == "Google Voice · (202) 555-0182");
        Check(P(google, [google, messenger], "MMS", photo: true) == "Add a caption · Google Messages · MMS");
    }
    var chat=new MessageLink.App.Services.GoogleMessages.GoogleChat("42","Test",[],"",DateTimeOffset.UtcNow,false,false,ExpectedTransport:"SMS");
    // A recording sitting there names itself, and a name nobody wrote is not a name: Google Messages sends a bare
    // identifier where a phone shows the length of the recording, and that is never drawn under the waveform.
    var Describe = MessageLink.Presentation.Services.RecordingLabel.Describe;
    Check(Describe("77824fc2-3ce3-430d-b691-66beb7e6bcb8", false) == "Audio message");
    Check(Describe("77824fc23ce3430db69166beb7e6bcb8.m4a", false) == "Audio message");
    Check(Describe(null, false) == "Audio message" && Describe("   ", false) == "Audio message");
    // A voicemail says what it is, whatever it is called.
    Check(Describe("voicemail-from-someone.mp3", true) == "Voicemail");
    // And a recording somebody actually named keeps its name, extension aside.
    Check(Describe("band practice.m4a", false) == "band practice");
    Check(Describe("interview.wav", false) == "interview");
    // Short words that happen to be hexadecimal are names, not identifiers.
    Check(Describe("decade.mp3", false) == "decade" && Describe("beef.m4a", false) == "beef");
    // Anything with a letter past F in it was typed by somebody.
    Check(Describe("zzzzzzzzzzzzzzzzzzzz.m4a", false) == "zzzzzzzzzzzzzzzzzzzz");

    // An audio message plays where it sits, the way Google Messages shows one on a phone: a player, not a file card
    // with a filename on it.
    var recording = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(
        new("a1", "2", "3", "", DateTimeOffset.UtcNow, "INCOMING_COMPLETE",
            Media: [new("rec", "audio.m4a", "audio/mp4", 4096, 0, 0)]), chat).Attachments.Single();
    Check(recording.Type == "audio" && recording.MimeType == "audio/mp4");
    // Not claimed as a voice note: Google says it is audio, not who recorded it, and the player calls a voice note a
    // voicemail. It takes its name from the file instead.
    Check(!recording.IsVoiceNote && recording.Name == "audio.m4a");
    // And the identifier still routes to the Google backend, so the player can actually fetch and save it.
    Check(recording.Id == "google-media:rec");
    // A document is still a file.
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(
        new("a2", "2", "3", "", DateTimeOffset.UtcNow, "INCOMING_COMPLETE",
            Media: [new("doc", "notes.pdf", "application/pdf", 10, 0, 0)]), chat).Attachments.Single().Type == "file");
    // A Messenger voice message plays in place too, labelled by its name rather than as a voicemail; a document stays a
    // file.
    var messengerVoice = MessageLink.App.Services.Messenger.MessengerModels.Map(new MessageLink.App.Services.Messenger.MessengerMessage("v1", "thread", "3", null, "", DateTimeOffset.UtcNow, true, false,
        Media: [new("voice", "Voice message", "audio/mp4", 24000, 0, 0, false), new("pdf", "notes.pdf", "application/pdf", 10, 0, 0, false)])).Attachments;
    Check(messengerVoice[0] is { Type: "audio", IsVoiceNote: false } && messengerVoice[1].Type == "file");
    Check(MessageLink.Presentation.Services.RecordingLabel.Describe(messengerVoice[0].Name, messengerVoice[0].IsVoiceNote) == "Voice message");
    // The list's preview line, a reply's quote and a notification call it what it is named when that is words, and
    // "Audio" for a file's name or an identifier, never "File" (Messenger's voice message in the sample inbox).
    MessageLink.Core.Messaging.ChatMessage Alone(MessageLink.Core.Messaging.MessageAttachment attachment) => new("m", "messenger:1", "fb:2", "Alex",
        DateTimeOffset.UtcNow, "1", null, "text", false, false, false, null, null, [attachment], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    Check(MessageLink.Presentation.ViewModels.MessageRow.PreviewText(Alone(messengerVoice[0])) == "Voice message");
    Check(MessageLink.Presentation.ViewModels.MessageRow.PreviewText(Alone(recording)) == "Audio");
    // A file deleted from the server's store: the list's preview and a reply's quote say so when the message has no
    // words, and keep its words when it has.
    var deletedFile = new MessageLink.Core.Messaging.MessageAttachment("notes.pdf", "file", null, null, false, false, false, Availability: MessageLink.Core.Messaging.AttachmentAvailability.Deleted);
    Check(MessageLink.Presentation.ViewModels.MessageRow.PreviewText(Alone(messengerVoice[1])) == "File");
    Check(MessageLink.Presentation.ViewModels.MessageRow.PreviewText(Alone(deletedFile)) == "File deleted");
    Check(MessageLink.Presentation.ViewModels.MessageRow.PreviewText(Alone(deletedFile) with { Text = "Here are the notes." }) == "Here are the notes.");
    var Preview = MessageLink.Presentation.Services.RecordingLabel.Preview;
    Check(Preview("Audio", false) == "Audio" && Preview("77824fc2-3ce3-430d-b691-66beb7e6bcb8", false) == "Audio" && Preview(null, false) == "Audio" &&
        Preview("band practice.m4a", false) == "Audio" && Preview("Voice message.m4a", true) == "Voice message" && Preview(@"C:\memo", false) == "Audio");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(chat).ExpectedTransport=="SMS");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(chat with { Archived = true }).IsArchived && !MessageLink.App.Services.GoogleMessages.GoogleModels.Map(chat).IsArchived);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(chat with { AvatarColor = "#1A73E8" }).AvatarColor == "#1A73E8");
    var pendingPhoto=new MessageLink.App.Services.GoogleMessages.GoogleMessage("p1","42","other","",DateTimeOffset.UtcNow,"INCOMING_AUTO_DOWNLOADING",Media:[new("m","photo.jpg","image/jpeg",10,0,0)]);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(pendingPhoto,chat).Attachments.Single().Availability=="downloading");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(pendingPhoto with { Status="INCOMING_YET_TO_MANUAL_DOWNLOAD" },chat).Attachments.Single().Availability=="manual");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(pendingPhoto with { Status="INCOMING_DOWNLOAD_FAILED_SIM_HAS_NO_DATA" },chat).Attachments.Single().Availability=="failed");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(pendingPhoto with { Status="INCOMING_COMPLETE" },chat).Attachments.Single().Availability is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(pendingPhoto with { Status="INCOMING_COMPLETE", Media=[new("m","photo.jpg","image/jpeg",10,0,0,false,false)] },chat).Attachments.Single().Availability=="preview");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(pendingPhoto with { Status="INCOMING_COMPLETE", Media=[new("m","notes.pdf","application/pdf",10,0,0,false,false)] },chat).Attachments.Single().Availability is null);
    var direct=MessageLink.App.Services.GoogleMessages.GoogleModels.Map(new MessageLink.App.Services.GoogleMessages.GoogleChat("9","Lauren",[new("+18605551234","Lauren",false,"p1"),new("+18605550000","Me",true,"p0")],"",DateTimeOffset.UtcNow,false,false,false));
    // The number alone: the route is the header's dot, not words.
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(direct,"RCS")=="(860) 555-1234");
    var directWithOpaqueId = direct with { Participants = [new("opaque-participant", "Lauren", Phone: "+18605551234")] };
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(directWithOpaqueId,"RCS")=="(860) 555-1234");
    // Google Messages lists rows the phone never shows and can repeat a person under a second identity, so a
    // direct RCS conversation is not one participant row. Agreeing rows still print; disagreeing ones do not.
    var repeated = direct with { Participants = [new("opaque-rcs","Lauren",null,false,"+18605551234"), new("+18605551234","Lauren",null,false,null), new("+18605550000","Me",null,true,null)] };
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(repeated,"RCS")=="(860) 555-1234");
    var numberless = direct with { Participants = [new("opaque-rcs","Lauren",null,false,null), new("+18605551234","Lauren",null,false,null)] };
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(numberless,"RCS")=="(860) 555-1234");
    var disagreeing = direct with { Participants = [new("opaque-rcs","Lauren",null,false,"+18605551234"), new("opaque-sms","Lauren",null,false,"+18605559999")] };
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(disagreeing,"RCS")=="RCS");
    // Nothing identifies the counterpart: the header stays honest rather than inventing a number.
    var opaqueOnly = direct with { Participants = [new("opaque-rcs","Lauren",null,false,null)] };
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(opaqueOnly,"RCS")=="RCS");
    var unknown=MessageLink.App.Services.GoogleMessages.GoogleModels.Map(new MessageLink.App.Services.GoogleMessages.GoogleChat("11","(860) 555-1234",[new("+18605551234","(860) 555-1234",false,"p1")],"",DateTimeOffset.UtcNow,false,false,false));
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(unknown,"SMS")=="SMS");
    // The number on its own, for the header's Copy phone number. It answers for exactly the conversations whose
    // subtitle prints one: never a group, never a merged row, and never where the rows disagree or carry no number.
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Number(direct)=="(860) 555-1234");
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Number(repeated)=="(860) 555-1234");
    // A conversation whose title already is the number still offers it: the subtitle omits it only to avoid saying
    // the same thing twice, which is not a reason to refuse to copy it.
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Number(unknown)=="(860) 555-1234");
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Number(disagreeing) is null);
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Number(opaqueOnly) is null);
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Number(direct with { Type = "group" }) is null);
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Number(direct with { MemberChatIds = ["a","b"] }) is null);
    var team=MessageLink.App.Services.GoogleMessages.GoogleModels.Map(new MessageLink.App.Services.GoogleMessages.GoogleChat("10","Team",[new("+18605551234","A",false,"p1"),new("+18605552345","B",false,"p2"),new("+18605550000","Me",true,"p0")],"",DateTimeOffset.UtcNow,false,true,true));
    var olderThread=new MessageLink.App.Services.GoogleMessages.GoogleChat("12","Lauren",[new("+18605551234","Lauren",false,"p1"),new("+18605550000","Me",true,"p0")],"",DateTimeOffset.UtcNow.AddDays(-400),false,false,false);
    var newerThread=olderThread with {Id="13",At=DateTimeOffset.UtcNow.AddDays(-2)};
    var groupThread=new MessageLink.App.Services.GoogleMessages.GoogleChat("14","Team",[new("+18605551234","A",false,"p1"),new("+18605552345","B",false,"p2")],"",DateTimeOffset.UtcNow,false,true,false);
    var readOnlyThread=olderThread with {Id="15",At=DateTimeOffset.UtcNow,ReadOnly=true};
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.FindDirect([olderThread,newerThread,groupThread,readOnlyThread,null],"(860) 555-1234")?.Id=="13");
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.FindDirect([olderThread],"860-555-9999") is null && MessageLink.App.Services.GoogleMessages.GoogleDirectory.FindDirect([olderThread],"not a number") is null);
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(team,null)=="3 people · Read-only");
    // Google's group rows repeat a person under a second identity and carry numberless rows; the header counts the
    // people Details lists, once per number, and this account.
    var crowded=MessageLink.App.Services.GoogleMessages.GoogleModels.Map(new MessageLink.App.Services.GoogleMessages.GoogleChat("16","Family",[new("+18605551234","A",false,"p1","+18605551234"),new("opaque-a","A",false,"p1b","+18605551234"),new("+18605552345","B",false,"p2","+18605552345"),new("hidden","",false,"p3"),new("+18605550000","Me",true,"p0")],"",DateTimeOffset.UtcNow,false,true,false));
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(crowded,null)=="3 people");
    Check(MessageLink.Presentation.Services.ConversationHeaderText.Phone("+44 20 7946 0958")=="+44 20 7946 0958" && MessageLink.Presentation.Services.ConversationHeaderText.Phone("860.555.1234")=="(860) 555-1234");
    Check(MessageLink.Presentation.Services.NotificationDelayText.Summary([]).Contains("after the next"));
    MessageLink.Core.Messaging.MessageReaction[] reactionsBefore = [new("👍", "me"), new("❤️", "other")];
    Check(MessageLink.Presentation.Services.ReactionPrediction.Apply(reactionsBefore, "😂", false, ["me"]).SequenceEqual([new("❤️", "other"), new("😂", "me")]));
    Check(MessageLink.Presentation.Services.ReactionPrediction.Apply(reactionsBefore, "👍", true, ["me"]).SequenceEqual([new MessageLink.Core.Messaging.MessageReaction("❤️", "other")]));
    Check(MessageLink.Presentation.Services.ReactionPrediction.Apply([new("❤️", "other")], "❤️", false, []).SequenceEqual([new("❤️", "other"), new("❤️", MessageLink.Presentation.Services.ReactionPrediction.LocalSelf)]));
    Check(MessageLink.Presentation.Services.ReactionPrediction.Apply([new("❤️", "other"), new("❤️", "sim")], "❤️", true, []).Count == 1);
    Check(MessageLink.Presentation.Services.AvatarCachePolicy.Decide(true, false, true, false) == (MessageLink.Presentation.Services.AvatarCacheAction.UsePhoto, false));
    Check(MessageLink.Presentation.Services.AvatarCachePolicy.Decide(true, false, false, false) == (MessageLink.Presentation.Services.AvatarCacheAction.UsePhoto, true));
    Check(MessageLink.Presentation.Services.AvatarCachePolicy.Decide(false, true, false, false) == (MessageLink.Presentation.Services.AvatarCacheAction.UseNoPhoto, true));
    Check(MessageLink.Presentation.Services.AvatarCachePolicy.Decide(false, true, false, true) == (MessageLink.Presentation.Services.AvatarCacheAction.UseNoPhoto, false));
    Check(MessageLink.Presentation.Services.AvatarCachePolicy.Decide(false, false, true, false) == (MessageLink.Presentation.Services.AvatarCacheAction.Fetch, false));
    Check(MessageLink.Presentation.Services.AvatarCachePolicy.Decide(false, false, false, true) == (MessageLink.Presentation.Services.AvatarCacheAction.WaitAfterFailure, false));
    Check(MessageLink.Presentation.Services.SearchSnippet.Matches("Dinner at the Café restaurant", "cafe rest").SequenceEqual([(14, 4), (19, 4)]));
    Check(MessageLink.Presentation.Services.SearchSnippet.Matches("preset", "set").Count == 0 && MessageLink.Presentation.Services.SearchSnippet.Matches("anything", " ").Count == 0);
    var longText = string.Join(' ', Enumerable.Repeat("filler", 30)) + " the unique target words are here";
    var excerpt = MessageLink.Presentation.Services.SearchSnippet.Excerpt(longText, "target");
    Check(excerpt.StartsWith('…') && excerpt.Contains("target") && excerpt.Length <= 103 && MessageLink.Presentation.Services.SearchSnippet.Excerpt("short  text\nhere", "x") == "short text here");
    var delaySummary=MessageLink.Presentation.Services.NotificationDelayText.Summary([(1.0,0.1),(9.0,0.2),(2.0,0.3)]);
    Check(delaySummary.StartsWith("Last 3 notifications") && delaySummary.Contains($"reached this app {2.0:0.0} s") && delaySummary.Contains($"slowest {9.0:0.0} s") && delaySummary.Contains($"appeared {0.2:0.0} s"));
    return Task.CompletedTask;
});
await Test("Outgoing bubble colors follow only recognized per-message transport", () =>
{
    Check(MessageLink.Presentation.Services.ComposeTransport.BubbleFamily("RCS")=="RCS");
    Check(MessageLink.Presentation.Services.ComposeTransport.BubbleFamily("SMS")=="SMS" && MessageLink.Presentation.Services.ComposeTransport.BubbleFamily("MMS")=="SMS" && MessageLink.Presentation.Services.ComposeTransport.BubbleFamily("SMS/MMS")=="SMS");
    Check(MessageLink.Presentation.Services.ComposeTransport.BubbleFamily(null) is null && MessageLink.Presentation.Services.ComposeTransport.BubbleFamily("unknown") is null);
    var chat=new MessageLink.App.Services.GoogleMessages.GoogleChat("42","Test",[new("self","Me",true,"native-self")],"",DateTimeOffset.UtcNow,false,false,false,false,"RCS","sim");
    var sent=new MessageLink.App.Services.GoogleMessages.GoogleMessage("7","42","native-self","Hi",DateTimeOffset.UtcNow,"OUTGOING_COMPLETE",Transport:"MMS");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(sent,chat).Transport=="MMS");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(sent with { Transport="" },chat).Transport is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.MergeUpdate(sent,sent with { Transport=null, Status="OUTGOING_DELIVERED" }).Transport=="MMS");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.MergeUpdate(sent,sent with { Transport="RCS" }).Transport=="RCS");
    var summary=MessageLink.App.Services.GoogleMessages.GoogleModels.Map(chat);
    var loaded=new Dictionary<string,MessageLink.Core.Messaging.ChatMessage>();
    var row=new MessageLink.Presentation.ViewModels.MessageItemViewModel(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(sent,chat),null,summary,loaded);
    var rerouted=new MessageLink.Presentation.ViewModels.MessageItemViewModel(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(sent with { Transport="RCS" },chat),null,summary,loaded);
    Check(!row.HasSameContent(rerouted) && row.FullTime.EndsWith(" · MMS") && rerouted.FullTime.EndsWith(" · RCS"));
    var pending=row.Message with { Delivery=row.Message.Delivery with { SendState="LOCAL_SENDING" } };
    Check(!new MessageLink.Presentation.ViewModels.MessageItemViewModel(pending,null,summary,loaded).FullTime.Contains('·'));
    return Task.CompletedTask;
});
await Test("Google reaction choices use synchronized state and respect conversation limits", () =>
{
    var chat = new MessageLink.App.Services.GoogleMessages.GoogleChat("42", "Test", [new("self", "Me", true, "native-self")], "", DateTimeOffset.UtcNow, false, false, false, false, "RCS", "sim");
    var message = new MessageLink.App.Services.GoogleMessages.GoogleMessage("7", "42", "other", "Hello", DateTimeOffset.UtcNow, "INCOMING_COMPLETE",
        Reactions: [new("👍", "native-self"), new("❤️", "sim"), new("😂", "other")]);
    var options = MessageLink.App.Services.GoogleMessages.GoogleModels.Actions(chat, message);
    Check(options.CanReply && options.AddReactions.Count == 6 && options.AddReactions.Contains("👍"));
    Check(options.RemoveReactions.SequenceEqual(new[] { "👍", "❤️" }));
    var sms = MessageLink.App.Services.GoogleMessages.GoogleModels.Actions(chat with { Transport="SMS" }, message);
    Check(!sms.CanReply && sms.AddReactions.Count == 6);
    foreach (var invalid in new[] { chat with { ReadOnly=true }, chat with { Transport=null }, chat with { OutgoingId=null }, chat with { Id="other" } })
        Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Actions(invalid, message).AddReactions.Count == 0);
    foreach (var status in new[] { "INCOMING_DELETED", "OUTGOING_DRAFT" })
        Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Actions(chat, message with { Status=status }).AddReactions.Count == 0);
    return Task.CompletedTask;
});
await Test("Attachment cards label PDF, documents, unknown sizes and large files", () =>
{
    Check(MessageLink.Presentation.Services.AttachmentLabel.Detail("invoice.pdf","application/pdf",1536)=="PDF · 1.5 KB");
    Check(MessageLink.Presentation.Services.AttachmentLabel.Detail("report.docx",null,null)=="DOCX");
    Check(MessageLink.Presentation.Services.AttachmentLabel.Kind(null,null)=="File");
    Check(MessageLink.Presentation.Services.AttachmentLabel.Size(-1)=="");
    // A file deleted from the server's store (a Hermes file deleted on the server's page): its card says so, with no
    // kind, size or Unavailable.
    var pdf = new MessageLink.Core.Messaging.MessageAttachment("invoice.pdf", "file", "application/pdf", 1536, false, false, false, "hermes-media:1");
    Check(MessageLink.Presentation.Services.AttachmentLabel.CardStatus(pdf, "invoice.pdf", true) == "PDF · 1.5 KB");
    Check(MessageLink.Presentation.Services.AttachmentLabel.CardStatus(pdf, "invoice.pdf", false) == "PDF · 1.5 KB · Unavailable");
    var gone = pdf with { MimeType = null, Size = null, Id = null, Availability = MessageLink.Core.Messaging.AttachmentAvailability.Deleted };
    Check(MessageLink.Presentation.Services.AttachmentLabel.CardStatus(gone, "invoice.pdf", false) == "File deleted");
    return Task.CompletedTask;
});
await Test("Google Voice sign-in finishes only on the Voice app and reads only its declared cookies", () =>
{
    var rules = typeof(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules);
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsLoginNavigation("https://accounts.google.com/signin"));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsLoginNavigation("https://voice.google.com/"));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsLoginNavigation("https://accounts.youtube.com/accounts/SetSID?continue=synthetic"));
    foreach (var url in new[] { "https://google.com.evil.test/", "https://evil.test/", "http://accounts.google.com/", "https://evil@accounts.google.com/", "https://accounts.google.com:8443/",
        "https://accounts.youtube.com/", "https://www.youtube.com/accounts/SetSID", "https://accounts.youtube.com.evil.test/accounts/SetSID" })
        Check(!MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsLoginNavigation(url));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsRecoveryNavigation("https://voice.google.com/"));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsRecoveryNavigation("https://voice.google.com/u/0/messages"));
    foreach (var url in new[] { "https://voice.google.com/signup", "https://accounts.google.com/", "https://voice.google.com.evil.test/" })
        Check(!MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsRecoveryNavigation(url));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsVoicePage("https://voice.google.com/u/0/messages"));
    foreach (var url in new[] { "https://voice.google.com/signup", "http://voice.google.com/u/0/messages", "https://voice.google.com.evil.test/u/0/messages",
        "https://evil@voice.google.com/u/0/messages", "https://voice.google.com:8443/u/0/messages", "https://accounts.google.com/" })
        Check(!MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsVoicePage(url));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.ReadCookie("SID", ".google.com", "synthetic") == "synthetic");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.ReadCookie("OSID", "voice.google.com", "synthetic") == "synthetic");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.ReadCookie("COMPASS", "clients6.google.com", "synthetic") == "synthetic");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.ReadCookie("__Secure-1PSID", ".google.com", "synthetic") == "synthetic");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.ReadCookie("__Secure-1PSID", "voice.google.com", "synthetic") is null);
    foreach (var (name, domain, value) in new[] { ("OSID", "messages.google.com", "synthetic"), ("SID", ".google.com.evil.test", "synthetic"),
        ("COMPASS", ".google.com", "synthetic"), ("other", ".google.com", "synthetic"), ("SID", ".google.com", ""), ("SID", ".google.com", new string('x', 32768)) })
        Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.ReadCookie(name, domain, value) is null);
    var cookies = MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.RequiredCookies.ToDictionary(name => name, _ => "synthetic");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsComplete(cookies));
    cookies.Remove("SAPISID");
    Check(!MessageLink.App.Services.GoogleVoice.GoogleVoiceSignInRules.IsComplete(cookies) && rules.IsAbstract);
    return Task.CompletedTask;
});
await Test("Google Voice cookie persistence serializes writes and keeps only the newest pending generation", async () =>
{
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var written = new List<string>();
    var discarded = new List<string>();
    var writer = new MessageLink.App.Services.GoogleVoice.LatestGenerationWriter<string>(async value =>
    {
        written.Add(value);
        if (value == "one") { started.TrySetResult(); await release.Task; }
    }, discarded.Add);
    writer.Offer(1, "one");
    await started.Task;
    writer.Offer(2, "two");
    writer.Offer(3, "three");
    writer.Offer(2, "stale");
    release.TrySetResult();
    await writer.Completion;
    Check(written.SequenceEqual(["one", "three"]));
    Check(discarded.Order().SequenceEqual(new[] { "stale", "two" }));
});
await Test("Google Voice ids carry their account, and conversations map with calls as notes and voicemail to play", () =>
{
    const string key = "0123456789abcdef";
    var models = typeof(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels);
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Parse(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Qualify(key, "t.+1:2")) == (key, "t.+1:2"));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.ParseMedia(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.QualifyMedia(key, "m1")) == (key, "m1"));
    foreach (var bad in new[] { null, "", "gvoice:", "gvoice:0123456789abcdef", "gvoice:0123456789abcdef:", "gvoice:0123456789ABCDEF:t1",
        "gvoice:0123456789abcde:t1", "gvoice:0123456789abcdeg:t1", "messenger:0123456789abcdef:t1", "gvoice-media:0123456789abcdef:m1" })
        Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Parse(bad) is null);
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.ParseMedia("gvoice:0123456789abcdef:m1") is null);
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.AccountKey(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Account(key)) == key);
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.AccountKey("gvoice:short") is null && models.IsAbstract);
    Check(!MessageLink.App.Services.Messenger.MessengerModels.Owns(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Qualify(key, "t1")));

    var incoming = new MessageLink.App.Services.GoogleVoice.VoiceMessage("m2", "t1", "+15550000001", 2_000, false, "text", "synthetic",
        [new("a1", "image/jpeg", 640, 480, false), new("a2", "audio/amr", 0, 0, true)]);
    var opaqueAvatar = "avatar:" + new string('a', 64);
    var chat = new MessageLink.App.Services.GoogleVoice.VoiceChat("t1", "", [new("+15550000001", "Synthetic Person", false, opaqueAvatar)], true, 2_000, incoming, false, true, false);
    var summary = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, chat);
    Check(summary.Id == "gvoice:" + key + ":t1" && summary.AccountId == "gvoice:" + key && summary.Network == "Google Voice");
    Check(summary.Title == "Google Voice conversation" && summary.UnreadCount == 1 && summary.IsArchived && summary.Type == "single");
    Check(summary.Preview?.SenderName == "Synthetic Person" && summary.LastActivity == DateTimeOffset.FromUnixTimeMilliseconds(2_000));
    Check(summary.AvatarUrl == "gvoice-media:" + key + ":" + opaqueAvatar && summary.Participants.Single().AvatarUrl == summary.AvatarUrl);
    Check(summary.Participants.Single().Phone == "+15550000001" && MessageLink.Presentation.Services.ConversationHeaderText.Subtitle(summary, null) == "(555) 000-0001");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.AvatarForContact(key, "avatar:" + new string('A', 64)) is null);
    Check(summary.Preview!.Attachments.Count == 1 && summary.Preview.Attachments[0].Type == "img" && summary.Preview.Attachments[0].Id == "gvoice-media:" + key + ":a1");
    Check(!summary.Preview.IsOutgoing && summary.Preview.Delivery.SendState is null);
    Check(!summary.IsSpam && MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, chat with { Spam = true }).IsSpam);
    var answered = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, chat with { Preview = incoming with { Outgoing = true } });
    Check(answered.UnreadCount == 0 && answered.Preview!.SenderName == "You" && answered.Preview.Delivery.SendState == "SUCCESS");

    // A thread that lists this account as well is still a conversation with one person: the account is marked, left out
    // of the name, and the conversation keeps the other person's picture instead of composing a group of two.
    var withSelf = chat with { Title = "Synthetic Person, Me", Group = true,
        Participants = [new("+15550000001", "Synthetic Person", false, opaqueAvatar), new("+15550009999", "Me", false, null)] };
    var direct = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, withSelf, "(555) 000-9999");
    Check(direct.Type == "single" && direct.Title == "Synthetic Person" && direct.ParticipantCount == 2);
    Check(direct.AvatarUrl == "gvoice-media:" + key + ":" + opaqueAvatar);
    Check(direct.Participants.Count(person => person.IsSelf == true) == 1);
    Check(MessageLink.Presentation.Services.AvatarComposite.Members(direct.Participants, isGroup: false).Count == 0);
    // Three people, one of them this account, is a group of the two it is with.
    var trio = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, withSelf with {
        Participants = [.. withSelf.Participants!, new("+15550000002", "Second Person", false, null)] }, "+15550009999");
    Check(trio.Type == "group" && trio.Title == "Synthetic Person, Second Person" && trio.AvatarUrl is null);
    Check(MessageLink.Presentation.Services.AvatarComposite.Members(trio.Participants, isGroup: true).Count == 2);
    // Without the account's own number nothing is marked, and the thread maps as the helper described it.
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, withSelf).Title == "Synthetic Person, Me");

    var call = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, incoming with { Kind = "call", CallKind = "missed", Text = "Missed call", Attachments = null });
    Check(call.Type == "system" && call.CallKind == "missed" && call.Text == "Missed call" && call.ChatId == summary.Id && call.SenderName == "+15550000001");
    var unsupported = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, incoming with { Kind = "unsupported", Text = null, Attachments = [new("a3", "audio/amr", 0, 0, true)] });
    Check(unsupported.Type == "text" && unsupported.Text == "This Google Voice item can't be shown here." && unsupported.Attachments.Count == 0);
    // A picture message whose part Google marks not supported (the shape a voice message texted to a Voice number
    // takes) says so rather than drawing an empty bubble, with or without its own text; audio Google does carry plays
    // in place.
    var voiceClip = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, incoming with { Text = "", Attachments = [new("a4", "audio/mp4", 0, 0, true)] });
    Check(voiceClip.Type == "text" && voiceClip.Attachments.Count == 0 && voiceClip.Text == MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.UnsupportedNote(1));
    var captioned = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, incoming with { Text = "hello", Attachments = [new("a5", "audio/amr", 0, 0, true), new("a6", "video/3gpp", 0, 0, true)] });
    Check(captioned.Text == "hello\n\n" + MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.UnsupportedNote(2) && captioned.Text!.Contains("2 attachments", StringComparison.Ordinal));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.UnsupportedNote(0) is null &&
        MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, incoming with { Attachments = [new("a1", "image/jpeg", 640, 480, false)] }).Text == "synthetic");
    var playable = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, incoming with { Text = "", Attachments = [new("a7", "audio/mp4", 0, 0, false)] });
    Check(playable.Attachments.Single() is { Type: "audio", IsVoiceNote: false, MimeType: "audio/mp4" } clip && clip.Id == "gvoice-media:" + key + ":a7" && playable.Text == "");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, incoming with { Attachments = [new("a8", "application/pdf", 0, 0, false)] }).Attachments.Single().Type == "file");
    // Nothing audio reaches Voice's send call: a recording, or a chosen audio file, is refused before anything is
    // staged.
    var recordingFile = MessageLink.Presentation.Services.VoiceNoteRules.File([1, 2, 3], TimeSpan.FromSeconds(3));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoicePhotos.Refusal(recordingFile) == MessageLink.App.Services.GoogleVoice.GoogleVoicePhotos.PhotosOnly);
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoicePhotos.Refusal(recordingFile with { MimeType = "audio/mpeg", IsVoiceNote = false }) == MessageLink.App.Services.GoogleVoice.GoogleVoicePhotos.PhotosOnly);
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoicePhotos.Refusal(recordingFile with { MimeType = "image/jpeg", IsVoiceNote = false }) is null);
    Check(string.CompareOrdinal(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, incoming with { Timestamp = 10_000 }).SortKey, call.SortKey) > 0);
    var voicemail = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, incoming with { Id = "vm1", Kind = "voicemail", CallKind = "voicemail", Text = "Voicemail: synthetic",
        Attachments = [new("voicemail:vm1", null, 0, 0, false, true, 23)] });
    Check(voicemail.Type == "text" && voicemail.CallKind == "voicemail" && voicemail.Text == "Voicemail: synthetic" && voicemail.Attachments.Count == 1);
    var voicemailRow = new MessageLink.Presentation.ViewModels.ChatItemViewModel(summary with { Preview = voicemail });
    var missedCallRow = new MessageLink.Presentation.ViewModels.ChatItemViewModel(summary with { Preview = call });
    Check(voicemailRow.IsVoicemail && !voicemailRow.IsMissedCall && !voicemailRow.IsOtherPhoneCall && voicemailRow.CallIndicatorLabel == "Voicemail");
    Check(missedCallRow.IsMissedCall && !missedCallRow.IsVoicemail && !missedCallRow.IsOtherPhoneCall && missedCallRow.CallIndicatorLabel == "Missed call");
    Check(voicemail.Attachments[0] is { Type: "audio", IsVoiceNote: true, MimeType: "audio/mpeg", DurationSeconds: 23 } recording &&
        recording.Name == MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.VoicemailFileName("+15550000001", 2_000, "audio/mpeg") && recording.Name.StartsWith("+15550000001 voicemail ", StringComparison.Ordinal) && recording.Name.EndsWith(".mp3", StringComparison.Ordinal) &&
        MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.ParseMedia(recording.Id) == (key, "voicemail:vm1"));
    var callHistory = summary with { Id = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Qualify(key, "call-1") };
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.CallHistoryOnly(callHistory));
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.ParticipantNumber(callHistory) == "+15550000001");
    Check(!MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.CallHistoryOnly(summary with { Id = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Qualify(key, "t.+15550000001") }));
    Check(!MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.CallHistoryOnly(callHistory with { Participants = [] }));

    // Texting from a call or voicemail can go out over the Voice number or the phone's own number, so the card offers
    // both routes and the Voice account it came from leads. Each carries the same number under its own account, and
    // the Google Messages directory must accept the number exactly as Voice normalized it or that route would be
    // offered and then refused.
    var routes = MessageLink.App.Services.DirectTextRoutes.Candidates(callHistory);
    Check(routes.Count == 2 && routes[0].Network == "Google Voice" && routes[1].Network == "Google Messages");
    Check(routes[0].AccountId == callHistory.AccountId && routes[1].AccountId == MessageLink.App.Services.GoogleMessages.GoogleModels.Account);
    Check(routes.All(r => r.Person.AccountId == r.AccountId && r.Person.Phone == "+15550000001" && r.Person.Name == "Synthetic Person" && !r.Person.CannotMessage));
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.Phone(routes[1].Person.Phone) is not null);
    // A conversation with nobody to text, or none at all, offers nothing rather than a route that cannot be taken.
    Check(MessageLink.App.Services.DirectTextRoutes.Candidates(callHistory with { Participants = [] }).Count == 0);
    Check(MessageLink.App.Services.DirectTextRoutes.Candidates(null).Count == 0);
    // A person with no saved name is still reachable, under the number itself.
    Check(MessageLink.App.Services.DirectTextRoutes.Candidates(callHistory with { Participants = [new(callHistory.Participants[0].Id, "  ")] })[0].Person.Name == "+15550000001");
    return Task.CompletedTask;
});
await Test("A tinted card stays dark in the dark theme and light in the light one", () =>
{
    var tint = typeof(MessageLink.Presentation.Services.CardTinting);
    Rgba Flatten(Rgba over, Rgba under) => MessageLink.Presentation.Services.CardTinting.Flatten(over, under);
    Rgba Mix(Rgba colour, Rgba onto, double amount) => MessageLink.Presentation.Services.CardTinting.Mix(colour, onto, amount);
    bool DarkInk(Rgba colour) => MessageLink.Presentation.Services.CardTinting.PrefersDarkInk(colour);

    // The dark theme's card fill is white at about 5%, over a near-black window. Treated as opaque white, it makes a
    // near-white card carrying the theme's near-white text, so this is the check that matters.
    var darkBase = new Rgba(32, 32, 32);
    var darkCard = Flatten(new Rgba(255, 255, 255, 13), darkBase);
    Check(!DarkInk(darkCard) && MessageLink.Presentation.Services.CardTinting.Lightness(darkCard) < 60);
    // The card's three state colours, fixed rather than borrowed from the system accent or the theme's critical fill.
    foreach (var accent in new[] { new Rgba(0xE5, 0x48, 0x4D), new Rgba(0x2F, 0x80, 0xED), new Rgba(0x2F, 0x9E, 0x44) })
    {
        // The tint is the card's own background; light text has to survive every state's colour at every stop.
        Check(!DarkInk(Mix(accent, darkCard, 0.16)) && !DarkInk(Mix(accent, darkCard, 0.04)));
        // The medallion is mostly accent, so its ink follows the accent rather than the theme.
        Check(DarkInk(Mix(accent, darkCard, 0.82)) == DarkInk(accent));
    }

    // The light theme's card fill is white at about 70% over a light window: still light, and it must stay that way.
    var lightCard = Flatten(new Rgba(255, 255, 255, 179), new Rgba(243, 243, 243));
    Check(DarkInk(lightCard) && DarkInk(Mix(new Rgba(0xE5, 0x48, 0x4D), lightCard, 0.16)));

    // An opaque surface passes through untouched, and mixing is bounded at both ends.
    Check(Flatten(new Rgba(10, 20, 30), darkBase) == new Rgba(10, 20, 30));
    Check(Mix(new Rgba(255, 0, 0), darkBase, 0) == darkBase && Mix(new Rgba(255, 0, 0), darkBase, 1) == new Rgba(255, 0, 0));
    Check(Mix(new Rgba(255, 0, 0), darkBase, 5) == new Rgba(255, 0, 0) && Mix(new Rgba(255, 0, 0), darkBase, -2) == darkBase && tint.IsAbstract);
    return Task.CompletedTask;
});
await Test("The log viewer names its sources, stays inside the app's own logs and bounds what it reads", async () =>
{
    var sources = MessageLink.App.Services.DiagnosticLogs.Sources;
    // A fixed list, not a folder scan: the same data folder holds WebView2 profiles, protected sessions and caches
    // whose own .log files are full of exactly what must never be shown.
    Check(sources.Count == 13 && sources.Select(s => s.Name).Distinct().Count() == 13);
    // The application writes its own log beside the providers: how the interface behaved, in durations and counts.
    Check(sources.Single(s => s.Name == "Message Link").Path == MessageLink.App.Services.AppLog.FilePath);
    Check(sources.All(s => s.Path is not null && s.Path.StartsWith(MessageLink.App.Services.AppPaths.DataRoot, StringComparison.OrdinalIgnoreCase)));
    // The Google Messages sign-in history is the one log kept across runs (seven days, 1 MB), written only from
    // app.log's lines.
    Check(sources.All(s => Path.GetFileName(s.Path) is "app.log" or "helper.log" or "app.log.previous" or "helper.log.previous" or "sign-in-history.log"));
    Check(sources.All(s => !s.Path!.Contains("WebView", StringComparison.OrdinalIgnoreCase)));
    Check(sources.Single(s => s.Name == "Google Messages").Path!.EndsWith(Path.Combine("GoogleMessages", "app.log"), StringComparison.OrdinalIgnoreCase));
    Check((await MessageLink.App.Services.DiagnosticLogs.ReadAsync(new("Absent", "", Path.Combine(Path.GetTempPath(), "messagelink-absent-" + Guid.NewGuid().ToString("N") + ".log"))))
        .StartsWith("No log yet", StringComparison.Ordinal));

    // A long log is read from its end, keeps whole lines and says that it was cut.
    var temporary = Path.Combine(Path.GetTempPath(), "messagelink-log-" + Guid.NewGuid().ToString("N") + ".log");
    try
    {
        await File.WriteAllTextAsync(temporary, string.Join("\n", Enumerable.Range(0, 60_000).Select(i => $"{i:D6} synthetic step")));
        var read = await MessageLink.App.Services.DiagnosticLogs.ReadAsync(new("Long", "", temporary));
        var lines = read.Split('\n').Where(l => l.Length > 0 && char.IsAsciiDigit(l[0])).ToArray();
        Check(read.Contains("earlier lines not shown", StringComparison.Ordinal));
        Check(lines.Length <= MessageLink.App.Services.DiagnosticLogs.MaxLines && lines.Length > 0);
        Check(lines[^1] == "059999 synthetic step" && lines.All(l => l.EndsWith(" synthetic step", StringComparison.Ordinal)));
        // Reading must never lock out the provider that is still writing.
        await using (new FileStream(temporary, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            Check((await MessageLink.App.Services.DiagnosticLogs.ReadAsync(new("Busy", "", temporary))).Length > 0);
        await File.WriteAllTextAsync(temporary, "   \n \n");
        Check((await MessageLink.App.Services.DiagnosticLogs.ReadAsync(new("Empty", "", temporary))).StartsWith("This log is empty", StringComparison.Ordinal));
        // Every log is replaced at startup and kept to its own cap, so what the viewer promises about disk use has to
        // stay within what a single read can even produce from all of them at once.
        Check(MessageLink.App.Services.DiagnosticLogs.MaxTotalBytes >= MessageLink.App.Services.DiagnosticLogs.Sources.Count * MessageLink.App.Services.DiagnosticLogs.MaxBytes);
        Check(MessageLink.App.Services.DiagnosticLogs.RetentionSummary.Contains("23 MB", StringComparison.Ordinal));

        // A new run keeps the one before it, and only that one: a restart keeps what explains it.
        await File.WriteAllTextAsync(temporary, "first run\n");
        MessageLink.App.Services.LogRotation.StartFresh(temporary);
        var previous = MessageLink.App.Services.LogRotation.PreviousPath(temporary);
        Check(await File.ReadAllTextAsync(previous) == "first run\n" && (await File.ReadAllTextAsync(temporary)).EndsWith(" app started\n", StringComparison.Ordinal));
        await File.AppendAllTextAsync(temporary, "second run\n");
        MessageLink.App.Services.LogRotation.StartFresh(temporary);
        Check((await File.ReadAllTextAsync(previous)).Contains("second run", StringComparison.Ordinal) && !(await File.ReadAllTextAsync(previous)).Contains("first run", StringComparison.Ordinal));
        File.Delete(previous);
    }
    finally { try { File.Delete(temporary); File.Delete(temporary + ".previous"); } catch (IOException) { } }
});
await Test("The app's own log rolls at its cap, keeping its start and its latest lines within the same bound", async () =>
{
    var temporary = Path.Combine(Path.GetTempPath(), $"messagelink-roll-{Guid.NewGuid():N}.log");
    try
    {
        // Two rolls of a file of numbered lines: the same start both times, one roll line, and the newest lines whole.
        await File.WriteAllTextAsync(temporary, string.Concat(Enumerable.Range(0, 3000).Select(i => $"{i:D6} first part\n")));
        long head = -1;
        var length = MessageLink.App.Services.AppLog.Roll(temporary, ref head, 1000, 2000);
        var text = await File.ReadAllTextAsync(temporary);
        Check(length == new FileInfo(temporary).Length && length < 1000 + 2000 + 100 && head is > 0 and <= 1000);
        Check(text.StartsWith("000000 first part\n", StringComparison.Ordinal) && text.EndsWith("002999 first part\n", StringComparison.Ordinal));
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check(lines.Count(line => line.Contains(" log rolled kept_kb=", StringComparison.Ordinal)) == 1);
        Check(lines.All(line => line.EndsWith(" first part", StringComparison.Ordinal) || line.Contains(" log rolled ", StringComparison.Ordinal)));
        var kept = text[..(int)head];
        await File.AppendAllTextAsync(temporary, string.Concat(Enumerable.Range(0, 500).Select(i => $"{i:D6} second part\n")));
        MessageLink.App.Services.AppLog.Roll(temporary, ref head, 1000, 2000);
        text = await File.ReadAllTextAsync(temporary);
        Check(text.StartsWith(kept, StringComparison.Ordinal) && text.EndsWith("000499 second part\n", StringComparison.Ordinal));
        Check(text.Split('\n').Count(line => line.Contains(" log rolled ", StringComparison.Ordinal)) == 1 && !text.Contains("002999 first part", StringComparison.Ordinal));
    }
    finally { try { File.Delete(temporary); } catch (IOException) { } }

    // The app's log itself, through its queue: well past its cap it still holds its first line and its newest, and
    // stays within the cap the viewer's total promises (DiagnosticLogs.MaxTotalBytes counts 1 MB for it).
    if (!MessageLink.App.Services.AppPaths.IsIsolated) return;
    var marker = Guid.NewGuid().ToString("N");
    for (var i = 0; i < 16_000; i++) MessageLink.App.Services.AppLog.Write($"contract roll {marker} line={i:D5} padding={new string('x', 40)}");
    MessageLink.App.Services.AppLog.Flush();
    var log = await File.ReadAllTextAsync(MessageLink.App.Services.AppLog.FilePath);
    Check(new FileInfo(MessageLink.App.Services.AppLog.FilePath).Length <= 1 << 20);
    Check(log.Split('\n', 2)[0].EndsWith(" app started", StringComparison.Ordinal) && log.Contains(" log rolled ", StringComparison.Ordinal));
    Check(log.Contains($"contract roll {marker} line=15999 ", StringComparison.Ordinal) && !log.Contains($"contract roll {marker} line=05000 ", StringComparison.Ordinal));
});
await Test("Google Messages diagnostics reduce operations, failures and identities to safe fixed fields", () =>
{
    var log = typeof(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog);
    var tag = MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Tag("google-direct:private-provider-id");
    Check(log.IsAbstract && tag.Length == 6 && tag == MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Tag("private-provider-id") && !tag.Contains("private", StringComparison.Ordinal));
    Check(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Operation("ui.messagePage") == "message_page");
    Check(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Operation("dynamic/private/value") == "other");
    Check(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Reason(new InvalidOperationException("authentication_required")) == "authentication_required");
    Check(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Reason(new InvalidOperationException("private_identifier")) == "InvalidOperationException");
    Check(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Reason(new InvalidOperationException("private value!")) == "InvalidOperationException");
    return Task.CompletedTask;
});
await Test("Turning diagnostics off stops every log writing, and turning it back on resumes", async () =>
{
    // Each log appends on a background drain rather than on the thread that logged. An append on the interface
    // thread opens, writes, flushes and closes a file there, which costs nothing measurable and allocates nothing —
    // so it leaves no counter, no allocation and no collection behind it, and the responsiveness log can only record
    // that the thread was gone. The switch lets that be ruled in or out without a rebuild.
    var logs = new[]
    {
        typeof(MessageLink.App.Services.AppLog),
        typeof(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog),
        typeof(MessageLink.App.Services.GoogleVoice.GoogleVoiceLog),
        typeof(MessageLink.App.Services.Instagram.InstagramLog),
    };
    foreach (var log in logs)
    {
        var write = log.GetMethod("Write", [typeof(string)]);
        Check(write is not null && log.GetMethod("Drain", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static) is not null);
    }
    // Against the harness's own log (HarnessIsolation), which nothing else writes. On the real one, any Message Link
    // copy appending between the two reads would fail this check. The first half proves the drain writes at all, so
    // the second half's unchanged length means the switch held, not that nothing was ever going to arrive.
    var recording = MessageLink.App.Services.Diagnostics.Recording;
    var file = MessageLink.App.Services.AppLog.FilePath;
    static long Length(string path) { try { return new FileInfo(path).Length; } catch (FileNotFoundException) { return 0; } }
    try
    {
        MessageLink.App.Services.Diagnostics.Recording = true;
        var start = Length(file);
        MessageLink.App.Services.AppLog.Write("contract check line");
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (Length(file) == start && waited.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
        Check(Length(file) > start);
        MessageLink.App.Services.Diagnostics.Recording = false;
        var before = Length(file);
        for (var i = 0; i < 50; i++) MessageLink.App.Services.AppLog.Write("contract check line");
        await Task.Delay(200);
        Check(Length(file) == before);
    }
    finally { MessageLink.App.Services.Diagnostics.Recording = recording; }
});
await Test("Messenger helper failures keep their fixed codes and definite refusals stay retry-safe", () =>
{
    foreach (var code in new[] { "e2ee_offline", "upload_failed", "reply_unavailable", "reaction_unavailable", "read_only" })
        Check(MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize(code) == code && !MessageLink.App.Services.Messenger.MessengerFailure.IsUnknown(code));
    Check(MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize("private upstream text") == "Helper request failed.");
    Check(MessageLink.App.Services.Messenger.MessengerFailure.IsUnknown("send_failed"));
    return Task.CompletedTask;
});
await Test("Every fixed helper code the app matches crosses the pipe intact, and nothing else does", () =>
{
    // Each of these is matched by name somewhere in the app; a code the allowlist drops leaves that branch dead.
    foreach (var code in new[] { "chat_not_started", "chat_is_self", "chat_not_writable", "invalid_params", "read_only",
                 "send_uncertain", "group_uncertain", "connection_failed", "request_timeout", "account_suspended",
                 "identity_mismatch", "session_failed", "internal_error", "invalid_response", "resnapshot_required",
                 "invalid_cookies", "pairing_lost", "delete_everyone_unsupported", "start_uncertain",
                 "update_unconfirmed", "pair_refused_3_32", "pair_no_devices", "pair_start_google_5" })
        Check(MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize(code) == code);
    foreach (var text in new[] { "pair_x; private 12345678", "pair_refused_3_32_7", "Pair_no_devices", "", "pair_" + new string('a', 40) })
        Check(MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize(text) == "Helper request failed.");
    Check(MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize(null) == "Helper request failed.");
    // The pipe's pairing shape and the app's pairing explanations must agree on what a pairing code is.
    foreach (var code in new[] { "pair_refused_3_32", "pair_no_devices", "pair_start_google_5", "pair_x; private", "pair_refused_3_32_7" })
        Check(MessageLink.App.Services.Helpers.HelperErrorCodes.IsKnown(code) ==
              MessageLink.App.Services.GoogleMessages.GooglePairingFailure.IsCode(code));
    return Task.CompletedTask;
});
await Test("Google Voice diagnostics keep only fixed fields, statuses and plain cookie names", () =>
{
    using var data = System.Text.Json.JsonDocument.Parse("""
        {"login":"saved","status":401,"removed":["SIDCC","__Secure-1PSIDTS","value with spaces"],"cookies":["SID","x=y"],"number":"+15550000001","changed":"synthetic value;"}
        """);
    var line = MessageLink.App.Services.GoogleVoice.GoogleVoiceLog.Fields(data.RootElement);
    Check(line == "login=saved status=401 removed=[SIDCC,__Secure-1PSIDTS,?] cookies=[SID,?] changed=?");
    Check(!line.Contains("555") && !line.Contains("synthetic"));
    using var empty = System.Text.Json.JsonDocument.Parse("""{"text":"hello"}""");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceLog.Fields(empty.RootElement) == "diagnostic=empty");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceLog.Reason(new InvalidOperationException("auth_required")) == "auth_required");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceLog.Reason(new InvalidOperationException("Google said: no")) == "InvalidOperationException");
    Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceLog.Tag("a5bc6327f6f31331") == "a5bc");
    return Task.CompletedTask;
});
await Test("Chat list cursors page Google Voice accounts with Google Messages and leave Google's own cursor unchanged", () =>
{
    var none = new Dictionary<string, string>();
    Check(MessageLink.App.Services.Messenger.CombinedChatCursor.Next("google-cursor", true, none) == "google-cursor");
    Check(MessageLink.App.Services.Messenger.CombinedChatCursor.Next(null, false, none) is null);
    var voice = new Dictionary<string, string> { ["0123456789abcdef"] = "page+2/=" };
    var next = MessageLink.App.Services.Messenger.CombinedChatCursor.Next("google-cursor", true, voice);
    Check(MessageLink.App.Services.Messenger.CombinedChatCursor.IsCombined(next) && !next!.Contains("page"));
    var decoded = MessageLink.App.Services.Messenger.CombinedChatCursor.Decode(next);
    Check(decoded is { Google: "google-cursor" } && decoded.Voice["0123456789abcdef"] == "page+2/=");
    var retry = MessageLink.App.Services.Messenger.CombinedChatCursor.Next("google-cursor", true, voice, 1);
    Check(retry != next && MessageLink.App.Services.Messenger.CombinedChatCursor.Decode(retry) is { Retry: 1 });
    Check(MessageLink.App.Services.Messenger.CombinedChatCursor.Decode(MessageLink.App.Services.Messenger.CombinedChatCursor.Next("done", false, voice)) is { Google: null });
    foreach (var bad in new[] { null, "google-cursor", "multi:", "multi:!!!", "multi:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"V":{"not-a-key":"x"}}""")),
        "multi:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"V":{"0123456789abcdef":""}}""")) })
        Check(MessageLink.App.Services.Messenger.CombinedChatCursor.Decode(bad) is null);
    return Task.CompletedTask;
});
await Test("An added account whose page keeps failing moves the list's position on, so Load more retries it rather than starting over", async () =>
{
    var key = new string('a', 32);
    var position = "accounts-page-2";
    var legacy = new MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatSummary>([], true, "legacy-page-2", null);
    // The page the router hands back for an account that could not be read: the position it was asked for, and its
    // scope.
    async Task<(string, MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatSummary>)> Failing() => (key, await MessageLink.Presentation.Services.PartialChatPages.ReadAsync(
        () => Task.FromException<MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatSummary>>(new InvalidOperationException("not_connected")), "messenger:account:" + key + ":", "Messenger", position, default));
    var first = MessageLink.App.Services.Messenger.AccountsChatCursor.Next([("legacy", legacy), await Failing()], null)!;
    var decoded = MessageLink.App.Services.Messenger.AccountsChatCursor.Decode(first);
    var second = MessageLink.App.Services.Messenger.AccountsChatCursor.Next([await Failing()], decoded)!;
    // The list flags a cursor it has seen before as paging that stopped (ChatListViewModel's repeated) and starts over.
    Check(second != first && MessageLink.App.Services.Messenger.AccountsChatCursor.Decode(second) is { Retry: 2 } again && again.Positions[key] == position);
    Check(decoded.Positions["legacy"] == "legacy-page-2" && decoded.Positions[key] == position);
    // Read again, the count goes back to none, and nothing more is no cursor at all.
    var read = new MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatSummary>([], true, "accounts-page-3", null);
    Check(MessageLink.App.Services.Messenger.AccountsChatCursor.Decode(MessageLink.App.Services.Messenger.AccountsChatCursor.Next([(key, read)], decoded)!) is { Retry: 0 });
    Check(MessageLink.App.Services.Messenger.AccountsChatCursor.Next([(key, new MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatSummary>([], false, null, null))], decoded) is null);
    foreach (var bad in new[] { "accounts:", "accounts:!!!", "accounts:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"P":{"not-a-key":"x"}}""")),
        "accounts:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"P":{},"R":-1}""")) })
    {
        try { MessageLink.App.Services.Messenger.AccountsChatCursor.Decode(bad); throw new Exception("A damaged list position was accepted."); }
        catch (ArgumentException) { }
    }
});
await Test("Google Voice New chat accepts a US number or a full international one and nothing else", () =>
{
    foreach (var (typed, expected) in new (string?, string?)[] {
        ("(555) 010-0007", "+15550100007"), ("1-555-010-0007", "+15550100007"), ("+44 20 7946 0000", "+442079460000"), ("555.010.0007", "+15550100007"),
        ("898287", null), ("12345", null), ("+1234567", null), ("555-010-000x", null), ("", null), (null, null), ("++15550100007", null), ("5550+100007", null) })
        Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Number(typed) == expected);
    return Task.CompletedTask;
});
await Test("Google sign-in accepts only its completion origin and declared cookie domains", () =>
{
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.IsCompletionUrl("https://messages.google.com/web/config"));
    foreach(var url in new[] {"http://messages.google.com/web/config","https://messages.google.com.evil.test/web/config","https://evil@messages.google.com/web/config","https://messages.google.com:8443/web/config","https://messages.google.com/web/conversations"})
        Check(!MessageLink.App.Services.GoogleMessages.GoogleSignInRules.IsCompletionUrl(url));
    using var valid=System.Text.Json.JsonDocument.Parse("""{"name":"SID","domain":".google.com","value":{"type":"string","value":"synthetic"}}""");
    using var foreign=System.Text.Json.JsonDocument.Parse("""{"name":"SID","domain":"accounts.example.test","value":{"type":"string","value":"synthetic"}}""");
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.ReadCookie(valid.RootElement,"SID")=="synthetic");
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.ReadCookie(foreign.RootElement,"SID") is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.ReadCookie(valid.RootElement,"OSID") is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.ReadCookie("SID", ".google.com", "synthetic") == "synthetic");
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.ReadCookie("OSID", "messages.google.com", "synthetic") == "synthetic");
    // The long-lived cookie that lets the helper renew the short-lived one is kept, on Google's own domain only.
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.ReadCookie("__Secure-1PSID", ".google.com", "synthetic") == "synthetic");
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.ReadCookie("__Secure-1PSID", "messages.google.com", "synthetic") is null);
    // Silent recovery loads the configuration address, may pass through Google's account host, and goes nowhere else.
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.IsCompletionUrl(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.RecoveryUrl));
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.IsRecoveryNavigation("https://accounts.google.com/ServiceLogin?passive=true"));
    foreach (var url in new[] { "https://messages.google.com.evil.test/web/config", "https://evil.test/", "http://messages.google.com/web/config", "https://user@accounts.google.com/", "https://accounts.google.com:8443/" })
        Check(!MessageLink.App.Services.GoogleMessages.GoogleSignInRules.IsRecoveryNavigation(url));
    foreach (var (name, domain, value) in new[] { ("SID", ".google.com.evil.test", "synthetic"), ("OSID", ".google.com", "synthetic"), ("other", ".google.com", "synthetic"), ("SID", ".google.com", ""), ("SID", ".google.com", new string('x', 32768)) })
        Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.ReadCookie(name, domain, value) is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleSignInRules.IsLoginNavigation("https://accounts.google.com/"));
    foreach (var url in new[] { "http://accounts.google.com/", "file:///C:/test", "javascript:alert(1)", "https://user@accounts.google.com/", "https://accounts.google.com:8443/" })
        Check(!MessageLink.App.Services.GoogleMessages.GoogleSignInRules.IsLoginNavigation(url));
    return Task.CompletedTask;
});
await Test("Google directory preserves recipients and isolates local search", () =>
{
    var people = MessageLink.App.Services.GoogleMessages.GoogleDirectory.Find(
        [new("1", "Alice", "+12025550100"), new("2", "Alice", "+12025550100")], "alice");
    Check(people.Count == 1 && people[0].Phone == "+12025550100");
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.Phone("202-555-0100 ext 9") is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.Phone("202-555-0100") == "2025550100");
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.Find([], "+1 (202) 555-0100").Single().Phone == "+12025550100");
    var now = DateTimeOffset.UtcNow;
    var chat = new MessageLink.App.Services.GoogleMessages.GoogleChat("a", "Alice", [], "", now, false, false);
    var outgoingChat=MessageLink.App.Services.GoogleMessages.GoogleModels.Map(chat with { Preview="hello", PreviewOutgoing=true, Unread=true });
    Check(new MessageLink.Presentation.ViewModels.ChatItemViewModel(outgoingChat).Preview=="You: hello" && outgoingChat.UnreadCount == 0);
    Check(MessageLink.Presentation.Services.ChatPreviewText.Format(true, "😂 to \" Unfortunate looking \"") == "You reacted 😂 to “Unfortunate looking”");
    Check(MessageLink.Presentation.Services.ChatPreviewText.Format(false, "👍 to “we'll need a resolution”") == "Reacted 👍 to “we'll need a resolution”");
    Check(MessageLink.Presentation.Services.ChatPreviewText.Format(true, "Meet Bob to \"see\"") == "You: Meet Bob to \"see\"" && MessageLink.Presentation.Services.ChatPreviewText.Format(false, "Thanks!") == "Thanks!");
    Check(MessageLink.Presentation.Services.ChatPreviewText.Format(false, "Thanks!", "Sam") == "Sam: Thanks!" && MessageLink.Presentation.Services.ChatPreviewText.Format(false, "👍 to “ok”", "Sam") == "Sam reacted 👍 to “ok”");
    Check(MessageLink.Presentation.Services.ChatPreviewText.Sender("Sam Rivera", ["Alex Moore", "Sam Rivera"]) == "Sam"
        && MessageLink.Presentation.Services.ChatPreviewText.Sender("Alex Moore", ["Alex Moore", "Alex Chen"]) == "Alex Moore"
        && MessageLink.Presentation.Services.ChatPreviewText.Sender("(202) 555-0147", []) == "(202) 555-0147" && MessageLink.Presentation.Services.ChatPreviewText.Sender(" ", []) is null);
    var groupPreview = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(chat with { Group = true, Preview = "woods", PreviewSender = "Sam Rivera", Participants = [] });
    Check(new MessageLink.Presentation.ViewModels.ChatItemViewModel(groupPreview).Preview == "Sam: woods"
        && new MessageLink.Presentation.ViewModels.ChatItemViewModel(groupPreview with { Type = "single" }).Preview == "woods");
    Check(MessageLink.Presentation.Services.AvatarText.Initials("Todd West") == "T" && MessageLink.Presentation.Services.AvatarText.Initials("mom") == "M" && MessageLink.Presentation.Services.AvatarText.Initials("(202) 555-0147") == "");
    Check(MessageLink.Presentation.Services.AvatarText.Color("#1A73E8", "x") == (0x1A, 0x73, 0xE8) && MessageLink.Presentation.Services.AvatarText.Color("#FF188038", "x") == (0x18, 0x80, 0x38));
    Check(MessageLink.Presentation.Services.AvatarText.Color("blue", "chat-1") == MessageLink.Presentation.Services.AvatarText.Color(null, "chat-1"));
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.Find([new("a","Alice Smith","+1 (202) 555-0100")],"smith ali").Count==1);
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.Find([new("a","Alice Smith","+1 (202) 555-0100")],"55501").Any(p=>p.Name=="Alice Smith"));
    var message = new MessageLink.App.Services.GoogleMessages.GoogleMessage("1", "a", "p", "Find THIS", now, "INCOMING_COMPLETE");
    var items = new[] { message, message with { Id = "2", Status = "INCOMING_DELETED" }, message with { Id = "3", Status = "OUTGOING_DRAFT" }, message with { Id = "4", ChatId = "other" } };
    var hits = MessageLink.App.Services.GoogleMessages.GoogleDirectory.Search([chat], items, new("this", SearchKind.Messages));
    Check(hits.Count == 1 && hits[0].Message!.Id == "google-direct:1");
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.Search([chat], items, new("this", SearchKind.Messages, "google-direct:other")).Count == 0);
    return Task.CompletedTask;
});
await Test("Google conversation paging advances either inbox or archive without cycling", () =>
{
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.NextConversationCount(100, 100, 12, true) == 200);
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.NextConversationCount(100, 12, 100, true) == 200);
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.NextConversationCount(100, 12, 13, true) is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.NextConversationCount(100, 100, 100, false) is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.NextConversationCount(1600, 1600, 0, true) ==
        MessageLink.App.Services.GoogleMessages.GoogleDirectory.MaximumConversationCount);
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.NextConversationCount(
        MessageLink.App.Services.GoogleMessages.GoogleDirectory.MaximumConversationCount, 2000, 2000, true) is null);
    return Task.CompletedTask;
});
await Test("Google archive folder wins a transient inbox overlap", () =>
{
    var now = DateTimeOffset.UtcNow;
    var inbox = new MessageLink.App.Services.GoogleMessages.GoogleChat("overlap", "Inbox copy", [], "", now, false, false);
    var archived = inbox with { Title = "Archive copy", Archived = false };
    var hidden = inbox with { Id = "hidden", Hidden = true };
    var merged = MessageLink.App.Services.GoogleMessages.GoogleDirectory.MergeConversations(
        [inbox, hidden with { Hidden = false }], [archived, hidden]);
    Check(merged.Length == 1 && merged[0].Id == "overlap" && merged[0].Archived && merged[0].Title == "Archive copy");
    return Task.CompletedTask;
});
await Test("Google spam folder wins the inbox and archive, and deleted wins all three", () =>
{
    var now = DateTimeOffset.UtcNow;
    var row = new MessageLink.App.Services.GoogleMessages.GoogleChat("filed", "Stranger", [], "", now, true, false);
    var gone = row with { Id = "gone" };
    var merged = MessageLink.App.Services.GoogleMessages.GoogleDirectory.MergeConversations(
        [row, gone], [row with { Archived = true }], [row, gone with { Hidden = true }]);
    Check(merged.Length == 1 && merged[0].Id == "filed" && merged[0].Spam && !merged[0].Archived);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(merged[0]).IsSpam);
    return Task.CompletedTask;
});
await Test("Google answers a resync moments after a whole list from that list, as events have left it", () =>
{
    // Without it, a resync from any service's connection reads Google's two folders again (three times in six seconds).
    var reuse = MessageLink.App.Services.GoogleMessages.GoogleDirectory.ListReuse;
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.CanReuseList(false, 3, 3, 200, 200, TimeSpan.FromSeconds(4)));
    Check(!MessageLink.App.Services.GoogleMessages.GoogleDirectory.CanReuseList(true, 3, 3, 200, 200, TimeSpan.FromSeconds(4)));
    Check(!MessageLink.App.Services.GoogleMessages.GoogleDirectory.CanReuseList(false, 3, 4, 200, 200, TimeSpan.FromSeconds(4)));
    Check(!MessageLink.App.Services.GoogleMessages.GoogleDirectory.CanReuseList(false, 3, 3, 200, 300, TimeSpan.FromSeconds(4)));
    Check(!MessageLink.App.Services.GoogleMessages.GoogleDirectory.CanReuseList(false, 3, 3, 200, 200, reuse));
    // Past that, the held list still answers at once on its connection (the phone read again behind it), up to
    // ListHeldAnswer.
    var heldFor = MessageLink.App.Services.GoogleMessages.GoogleDirectory.ListHeldAnswer;
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.CanAnswerHeld(false, 3, 3, 200, 200, reuse + TimeSpan.FromMinutes(5)));
    Check(!MessageLink.App.Services.GoogleMessages.GoogleDirectory.CanAnswerHeld(false, 3, 3, 200, 200, heldFor));
    Check(!MessageLink.App.Services.GoogleMessages.GoogleDirectory.CanAnswerHeld(false, 3, 4, 200, 200, TimeSpan.FromMinutes(1)));
    Check(!MessageLink.App.Services.GoogleMessages.GoogleDirectory.CanAnswerHeld(true, 3, 3, 200, 200, TimeSpan.FromMinutes(1)));
    var now = DateTimeOffset.UtcNow;
    MessageLink.App.Services.GoogleMessages.GoogleChat Chat(string id) => new(id, "Synthetic " + id, [], "", now, false, false);
    var current = new Dictionary<string, MessageLink.App.Services.GoogleMessages.GoogleChat>
    {
        ["kept"] = Chat("kept") with { Preview = "newer", Unread = true },
        ["arrived"] = Chat("arrived"),
        ["older"] = Chat("older"),
        ["hidden"] = Chat("hidden") with { Hidden = true },
    };
    var held = MessageLink.App.Services.GoogleMessages.GoogleDirectory.HeldList(["kept", "deleted", "hidden"], current,
        new HashSet<string>(["kept", "deleted", "hidden", "older"]));
    // The current copy of each listed conversation, one an event brought in, none deleted or hidden since, and nothing
    // that was known before and not in the list.
    Check(held.Select(c => c.Id).Order().SequenceEqual(["arrived", "kept"]) && held.Single(c => c.Id == "kept").Unread);
    // A new group the phone's list leaves out stays; one listed before, one hidden since, or one older than the list
    // does not.
    var listed = new[] { Chat("kept") with { At = now.AddHours(-1) }, Chat("oldest") with { At = now.AddDays(-30) } };
    var live = new[] { Chat("group"), Chat("dropped"), Chat("spam") with { Hidden = true }, Chat("ancient") with { At = now.AddDays(-60) } };
    var whole = MessageLink.App.Services.GoogleMessages.GoogleDirectory.KeepUnlisted(listed, live, new HashSet<string>(["dropped"]));
    Check(whole.Select(c => c.Id).SequenceEqual(["group", "kept", "oldest"]));
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.KeepUnlisted([], live, new HashSet<string>()).Length == 0);
    // A list asked for before a conversation was read, and answered after, does not put it back unread; one deleted
    // meanwhile stays gone; one written before the list was asked for takes the list's copy.
    var fromList = new[] { Chat("read") with { Unread = true }, Chat("gone"), Chat("before") with { Unread = true }, Chat("untouched") };
    var written = new Dictionary<string, long> { ["read"] = 20, ["gone"] = 20, ["before"] = 5 };
    var since = new Dictionary<string, MessageLink.App.Services.GoogleMessages.GoogleChat> { ["read"] = Chat("read"), ["before"] = Chat("before") };
    var newer = MessageLink.App.Services.GoogleMessages.GoogleDirectory.KeepNewer(fromList, asked: 10, written, since);
    Check(newer.Select(c => c.Id).SequenceEqual(["read", "before", "untouched"]) && !newer[0].Unread && newer[1].Unread);
    // A group message's first stop while it downloaded, left with only its "conversation created" marker, is a
    // placeholder; one the list carried, or that still holds a real message, is not.
    var heldMessages = new MessageLink.App.Services.GoogleMessages.GoogleMessage[]
    {
        new("marker", "stop", "p", "", now, "TOMBSTONE_ONE_ON_ONE_SMS_CREATED"),
        new("moved", "group", "p", "", now, "INCOMING_COMPLETE"),
        new("real", "person", "p", "", now, "INCOMING_COMPLETE"),
    };
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.IsLeftPlaceholder("stop", everListed: false, heldMessages));
    Check(!MessageLink.App.Services.GoogleMessages.GoogleDirectory.IsLeftPlaceholder("stop", everListed: true, heldMessages));
    Check(!MessageLink.App.Services.GoogleMessages.GoogleDirectory.IsLeftPlaceholder("person", everListed: false, heldMessages));
    // What joined and left the phone's list is said by tag with its place, kind and what is held of it; nothing when
    // nothing changed.
    var tagOf = MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Tag;
    var changes = MessageLink.App.Services.GoogleMessages.GoogleDirectory.ListChanges(["kept", "gone"],
        [Chat("kept"), Chat("stop") with { Participants = [new("p", "Someone", false, "n")] }], heldMessages);
    Check(changes == $"joined={tagOf("stop")}(place=1 group=no people=1 held=markers) left={tagOf("gone")}");
    Check(MessageLink.App.Services.GoogleMessages.GoogleDirectory.ListChanges(["kept"], [Chat("kept")], heldMessages) == "");
    Check(!changes.Contains("stop", StringComparison.Ordinal) && !changes.Contains("gone", StringComparison.Ordinal));
    // A new conversation's unsettled first message is held: published in order once released, never if discarded, and a
    // limit set for an earlier hold does not cut a later one short. Other conversations pass straight through.
    var published = new List<RealtimeEvent>();
    var hold = new MessageLink.App.Services.GoogleMessages.GoogleArrivalHold(published.Add);
    Check(MessageLink.App.Services.GoogleMessages.GoogleArrivalHold.Unsettled(heldMessages[0]) &&
        MessageLink.App.Services.GoogleMessages.GoogleArrivalHold.Unsettled(heldMessages[0] with { Status = "INCOMING_AUTO_DOWNLOADING" }) &&
        !MessageLink.App.Services.GoogleMessages.GoogleArrivalHold.Unsettled(heldMessages[2]));
    var first = hold.Begin("new");
    Check(first is not null && hold.Begin("new") is null && hold.IsHeld("new"));
    hold.Deliver("new", new(RealtimeKind.MessageChanged, "new", ["downloading"]));
    hold.Deliver("other", new(RealtimeKind.MessageChanged, "other"));
    hold.Deliver("new", new(RealtimeKind.ChatChanged, "new"));
    Check(published.Select(e => e.ChatId).SequenceEqual(["other"]));
    Check(hold.Release("new") == 2 && published.Select(e => e.Kind).SequenceEqual([RealtimeKind.MessageChanged, RealtimeKind.MessageChanged, RealtimeKind.ChatChanged]) && !hold.IsHeld("new"));
    var stale = first!.Value;
    var again = hold.Begin("new");
    Check(hold.Expire("new", stale) == -1 && hold.IsHeld("new") && hold.Expire("new", again!.Value) == 0 && !hold.IsHeld("new"));
    published.Clear();
    hold.Begin("stop");
    hold.Deliver("stop", new(RealtimeKind.MessageChanged, "stop"));
    Check(hold.Discard("stop") == 1 && published.Count == 0 && hold.Release("stop") == -1);
    return Task.CompletedTask;
});
await Test("Outgoing typing is throttled per chat and requires fresh activity", () =>
{
    var throttle = new MessageLink.Presentation.Services.OutgoingTypingThrottle();
    var now = DateTimeOffset.UtcNow;
    Check(throttle.TryAcquire("a",now));
    Check(!throttle.TryAcquire("a",now.AddSeconds(1)));
    Check(throttle.TryAcquire("b",now.AddSeconds(1)));
    Check(!throttle.TryAcquire("a",now.AddSeconds(4)));
    Check(throttle.TryAcquire("a",now.AddSeconds(5)));
    return Task.CompletedTask;
});
await Test("Direct Google mapping isolates IDs and distinguishes sent, delivered and read", () =>
{
    var now = DateTimeOffset.UtcNow;
    var chat = new MessageLink.App.Services.GoogleMessages.GoogleChat("42", "Test", [new("self", "Me", true, "native-self")], "Preview", now, true, false);
    var mapped = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(chat);
    Check(mapped.Id == "google-direct:42" && mapped.IsReadOnly && mapped.Preview?.Text == "Preview");
    var message = new MessageLink.App.Services.GoogleMessages.GoogleMessage("7", "42", "native-self", "Hello", now, "OUTGOING_COMPLETE");
    var sent = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message, chat);
    Check(mapped.AvatarUrl=="google-avatar:42");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message with {ReplyTo="quoted"},chat).ReplyToId=="google-direct:quoted");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.MergeUpdate(message with {ReplyTo="quoted"},message).ReplyTo=="quoted");
    Check(sent.Id == "google-direct:7" && sent.ChatId == mapped.Id && sent.IsOutgoing);
    Check(sent.Delivery.SendState == "SUCCESS" && sent.Delivery.Seen != true && sent.Delivery.DeliveredParticipantCount is null);
    // Conversation events from the phone (sent by the self participant) are system notes, never outgoing sends.
    var switchNote=MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message with {Id="event",Text="RCS chat with Vic",Status="TOMBSTONE_PROTOCOL_SWITCH_TO_RCS"},chat);
    Check(switchNote.Type=="system" && !switchNote.IsOutgoing && !switchNote.IsHidden && switchNote.Delivery.SendState is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message with {Id="silent",Text="",Status="TOMBSTONE_SHOW_LINK_PREVIEWS"},chat).IsHidden);
    var switchRow=new MessageLink.Presentation.ViewModels.MessageItemViewModel(switchNote,null,mapped,new Dictionary<string,MessageLink.Core.Messaging.ChatMessage>());
    Check(switchRow.IsSystem && !switchRow.ShowHeader && switchRow.ReceiptStage=="");
    var nextInGroup=sent with {Id="next",Timestamp=sent.Timestamp.AddSeconds(10)};
    var noHistory=new Dictionary<string,MessageLink.Core.Messaging.ChatMessage>();
    MessageLink.Presentation.ViewModels.MessageItemViewModel DetailRow(MessageLink.Core.Messaging.ChatMessage item, MessageLink.Core.Messaging.ChatMessage? before=null, MessageLink.Core.Messaging.ChatMessage? after=null, bool latest=false, MessageLink.Core.Messaging.ChatSummary? inChat=null)
        => new(item,before,inChat??mapped,noHistory,latest);
    var olderDetails=DetailRow(sent,after:nextInGroup);
    Check(olderDetails.ShowHeader && !olderDetails.HasHeaderName && !olderDetails.ShowReceipt && olderDetails.ReceiptStage=="sent");
    var latestDetails=DetailRow(nextInGroup,sent,latest:true);
    Check(!latestDetails.ShowHeader && latestDetails.ShowReceipt);
    var pendingDetails=DetailRow(sent with {Delivery=sent.Delivery with {SendState="PENDING"}},after:nextInGroup);
    // Still sending, but not the newest: the newest carries the mark (else photos sent one at a time would each lose
    // theirs as it is confirmed).
    Check(!pendingDetails.ShowReceipt && pendingDetails.ReceiptStage=="sending");
    Check(DetailRow(sent with {Delivery=sent.Delivery with {DeliveredParticipantCount=1}}).ReceiptStage=="delivered" && DetailRow(sent with {Delivery=sent.Delivery with {Seen=true}}).ReceiptStage=="read");
    Check(DetailRow(sent with {Delivery=sent.Delivery with {Local=new(MessageLink.Core.Messaging.LocalSendState.Unknown)}}).ReceiptStage=="unknown" && DetailRow(sent with {Delivery=sent.Delivery with {SendState="FAIL_PERMANENT"}}).ReceiptStage=="failed");
    var incomingRow=sent with {Id="in",IsOutgoing=false,SenderId="p1",SenderName="Lauren"};
    Check(DetailRow(incomingRow,inChat:mapped with {Type="group"}).HeaderName=="Lauren" && DetailRow(incomingRow).HeaderName=="" && DetailRow(incomingRow).ReceiptStage=="");
    var noon=new DateTimeOffset(DateTime.Today.AddHours(12));
    var groupEnd=DetailRow(sent with {Timestamp=noon},after:sent with {Id="reply",IsOutgoing=false,SenderId="other",Timestamp=noon.AddMinutes(1)},latest:true);
    Check(groupEnd.ShowHeader && groupEnd.ShowReceipt && groupEnd.ShowDivider && groupEnd.DividerText==groupEnd.DateLabel);
    var shortGap=DetailRow(sent with {Id="soon",Timestamp=noon.AddMinutes(3)},sent with {Timestamp=noon});
    var longGap=DetailRow(sent with {Id="later",Timestamp=noon.AddHours(2)},sent with {Timestamp=noon});
    Check(!shortGap.ShowDivider && !shortGap.ShowHeader && !longGap.ShowDivider && longGap.ShowHeader);
    // A time only after ten quiet minutes or on a new day, whoever writes: a reply within them has no line at all in a
    // conversation of two, and in a group only the new sender's name.
    var answer=DetailRow(incomingRow with {Timestamp=noon.AddMinutes(1)},sent with {Timestamp=noon});
    Check(!answer.ShowHeader && !answer.ShowTime && DetailRow(sent with {Id="tenth",Timestamp=noon.AddMinutes(10)},sent with {Timestamp=noon}).ShowTime);
    var groupAnswer=DetailRow(incomingRow with {Timestamp=noon.AddMinutes(1)},sent with {Timestamp=noon},inChat:mapped with {Type="group"});
    Check(groupAnswer.ShowHeader && !groupAnswer.ShowTime && groupAnswer.HeaderName=="Lauren" && longGap.ShowTime && groupEnd.ShowTime);
    MessageLink.Core.Messaging.ChatMessage At(string id, int minute) => sent with { Id = id, Timestamp = noon.AddMinutes(minute), SortKey = minute.ToString("D4") };
    var savedHistory=new MessageLink.Presentation.Services.HistorySnapshot(mapped,[At("m1",1),At("m2",2),At("m3",3),At("m4",4),At("m5",5)],"older-cursor",true,new HashSet<string>{"older-cursor"});
    var freshHistory=new MessageLink.Presentation.Services.HistorySnapshot(mapped,[At("m5",5),At("m6",6)],"newest-cursor",true,new HashSet<string>{"newest-cursor"});
    var kept=MessageLink.Presentation.Services.HistoryMerge.KeepOlder(savedHistory,freshHistory,true);
    Check(kept.Messages.Select(m=>m.Id).SequenceEqual(["m1","m2","m3","m4","m5","m6"]) && kept.Cursor=="older-cursor" && kept.HasMore);
    var withDeleted=MessageLink.Presentation.Services.HistoryMerge.KeepOlder(savedHistory with {Messages=[At("m1",1),At("m4",4),At("gone",5),At("m5",5)]},freshHistory with {Messages=[At("m4",4),At("m5",5),At("m6",6)]},true);
    Check(withDeleted.Messages.Select(m=>m.Id).SequenceEqual(["m1","m4","m5","m6"]));
    var gapHistory=freshHistory with {Messages=[At("m9",9),At("m10",10)]};
    Check(ReferenceEquals(MessageLink.Presentation.Services.HistoryMerge.KeepOlder(savedHistory,gapHistory,true),gapHistory));
    Check(ReferenceEquals(MessageLink.Presentation.Services.HistoryMerge.KeepOlder(savedHistory,freshHistory,false),freshHistory));
    var launchOpen=MessageLink.Presentation.Services.LaunchCommand.Parse(["C:\\Program Files\\Message Link\\MessageLink.exe", "--open-chat=google-direct:42"]);
    Check(launchOpen is {Action:MessageLink.Presentation.Services.LaunchAction.OpenChat,ChatId:"google-direct:42"});
    Check(MessageLink.Presentation.Services.LaunchCommand.Parse(["--new-chat"])?.Action==MessageLink.Presentation.Services.LaunchAction.NewChat);
    Check(MessageLink.Presentation.Services.LaunchCommand.Parse([MessageLink.Presentation.Services.LaunchCommand.OpenChatArgument("google-direct:7")])?.ChatId=="google-direct:7");
    Check(MessageLink.Presentation.Services.LaunchCommand.Parse(["app.exe", "--open-chat="]) is null && MessageLink.Presentation.Services.LaunchCommand.Parse([]) is null && MessageLink.Presentation.Services.LaunchCommand.Parse(["app.exe", "-Embedding"]) is null);
    var delivered = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message with { Status = "OUTGOING_DELIVERED" }, chat);
    Check(delivered.Delivery.DeliveredParticipantCount == 1 && delivered.Delivery.Seen != true);
    var read = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message with { Status = "OUTGOING_DISPLAYED" }, chat);
    Check(read.Delivery.Seen == true);
    var group = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message with { Status = "OUTGOING_DELIVERED" }, chat with { Group = true });
    Check(group.Delivery.DeliveredParticipantCount == 1);
    var pending = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message with { Status = "OUTGOING_SENDING" }, chat);
    Check(pending.Delivery.SendState == "PENDING" && pending.Delivery.Seen != true);
    var failed = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message with { Status = "OUTGOING_FAILED" }, chat);
    Check(failed.Delivery.SendState == "FAIL_PERMANENT");
    var echo = message with { TmpId = "txn", Id = "confirmed" };
    var candidates = new[] { echo with { ChatId = "wrong" }, echo with { Status = "INCOMING_COMPLETE" }, echo with { TmpId = "other" }, echo };
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.FindEcho(candidates, "42", "txn") == echo);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.FindEcho(candidates, "42", "missing") is null);
    // A sending echo may contain the transaction only once. Later status/history
    // snapshots still need to resolve that exact send, without a text-based guess.
    var sendingEcho = echo with { Status = "OUTGOING_SENDING" };
    var confirmedUpdate = MessageLink.App.Services.GoogleMessages.GoogleModels.MergeUpdate(sendingEcho, echo with { TmpId = null });
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.FindEcho([confirmedUpdate], "42", "txn") == confirmedUpdate);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(confirmedUpdate, chat).Delivery.SendState == "SUCCESS");
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Map(confirmedUpdate, chat).Delivery.Seen != true);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.MergeUpdate(sendingEcho, echo with { Id = "different", TmpId = null }).TmpId is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.MergeUpdate(sendingEcho, echo with { ChatId = "different", TmpId = null }).TmpId is null);
    Check(MessageLink.App.Services.GoogleMessages.GoogleModels.MergeUpdate(sendingEcho, echo with { TmpId = "different" }).TmpId == "different");
    var mediaMessage = message with { Text = "Caption", Media = [new("media-id", "photo.png", "image/png", 123, 640, 480), new("video-id", "clip.mp4", "video/mp4", 456, 1920, 1080, true)] };
    var mediaMapped = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(mediaMessage, chat);
    Check(mediaMapped.Text == "Caption" && mediaMapped.Attachments.Count == 2);
    Check(mediaMapped.Attachments[0].Type == "img" && mediaMapped.Attachments[0].Width == 640 && mediaMapped.Attachments[0].Id == "google-media:media-id");
    Check(mediaMapped.Attachments[1].Type == "video" && mediaMapped.Attachments[1].SourceUrl == "google-preview:video-id");
    var reacted = MessageLink.App.Services.GoogleMessages.GoogleModels.Map(message with { Reactions = [new("👍", "native-self"),new("👍", "native-self")] },chat);
    Check(reacted.Reactions.Count == 1 && reacted.Reactions[0].ParticipantId == "self");
    return Task.CompletedTask;
});
await Test("Direct typing isolates chats and participants, stops and expires", () =>
{
    var now = DateTimeOffset.UtcNow;
    var state = new MessageLink.Presentation.Services.DirectTypingState();
    state.Apply("a", "one", true, now.AddMinutes(5), now);
    Check(state.ExpiresAt("a", "one") == now.AddSeconds(15));
    state.Apply("a", "two", true, now.AddSeconds(10), now);
    state.Apply("b", "one", true, now.AddSeconds(10), now);
    Check(state.Active("a", now).Count == 2 && state.Active("b", now).Count == 1);
    state.Apply("a", "one", false, now, now);
    Check(state.Active("a", now).Single() == "two" && state.Active("b", now).Count == 1);
    Check(state.Active("a", now.AddSeconds(11)).Count == 0);
    state.Apply("a", "one", true, now.AddMinutes(5), now);
    Check(state.Active("a", now.AddSeconds(16)).Count == 0);
    state.Clear(); Check(state.Active("b", now).Count == 0);
    return Task.CompletedTask;
});
await Test("Pairing parser reads cookies without executing copied shell text", () =>
{
    const string cookie = "SID=a; HSID=b; SSID=c; OSID=d; APISID=e; SAPISID=f==";
    var parsed = PairingInput.Parse("curl 'https://messages.google.com/web/config' -b '" + cookie + "' --data-raw '$(do-not-run)' ; echo ignored");
    Check(parsed.Count == 6 && parsed["SAPISID"] == "f==");
    Check(PairingInput.Parse("curl 'https://messages.google.com/web/config' -H 'Cookie: " + cookie + "'").Count == 6);
    Check(PairingInput.Parse(System.Text.Json.JsonSerializer.Serialize(parsed)).Count == 6);
    foreach (var input in new[] { "secret-private-invalid", "{}", "curl 'https://example.com' -b '" + cookie + "'", "curl 'https://messages.google.com/web/config' -b '" + cookie + "; SID=duplicate'" })
    {
        try { PairingInput.Parse(input); Check(false); }
        catch (InvalidOperationException ex) { Check(!ex.Message.Contains("secret-private-invalid")); }
    }
    return Task.CompletedTask;
});
if (!Only.Active) Console.WriteLine($"{passed} contract checks passed.");
await Suite.Run(MessagingChecks.RunAsync);
await Suite.Run(HelperConcurrencyChecks.RunAsync);
await Suite.Run(LaunchWaitingChecks.RunAsync);
await Suite.Run(SendingChecks.RunAsync);
await Suite.Run(SyncChecks.RunAsync);
await Suite.Run(OptimizationChecks.RunAsync);
await Suite.Run(ConversationOpenChecks.RunAsync);
await Suite.Run(KeptReceiptWindowChecks.RunAsync);
await Suite.Run(ShellNoticeChecks.Run);
await Suite.Run(ConnectionWarningChecks.RunAsync);
await Suite.Run(NotificationChecks.RunAsync);
await Suite.Run(IncomingArchiveChecks.RunAsync);
await Suite.Run(MediaChecks.RunAsync);
await Suite.Run(MessageTextChecks.Run);
await Suite.Run(UntrustedContentChecks.RunAsync);
await Suite.Run(FileTypeChecks.Run);
await Suite.Run(FileCardChecks.Run);
await Suite.Run(BubbleColourChecks.Run);
await Suite.Run(DarkBackgroundChecks.Run);
await Suite.Run(JumpListChecks.Run);
await Suite.Run(LaunchPlanChecks.Run);
await Suite.Run(AttachmentChecks.RunAsync);
await Suite.Run(MessageActionChecks.RunAsync);
await Suite.Run(SearchChecks.RunAsync);
await Suite.Run(SharedContentChecks.RunAsync);
await Suite.Run(SharedLinkChecks.RunAsync);
await Suite.Run(StartupConversationChecks.RunAsync);
await Suite.Run(ContactChecks.RunAsync);
await Suite.Run(LocalPreferenceChecks.RunAsync);
await Suite.Run(AvatarChecks.RunAsync);
await Suite.Run(ReadReceiptChecks.RunAsync);
await Suite.Run(ReceiptRuleChecks.RunAsync);
await Suite.Run(InstagramReceiptChecks.RunAsync);
await Suite.Run(GoogleReceiptChecks.RunAsync);
await Suite.Run(GooglePlaceholderChecks.RunAsync);
await Suite.Run(ReceiptPlacementChecks.RunAsync);
await Suite.Run(MessageRowChecks.RunAsync);
await Suite.Run(EncryptionLockChecks.RunAsync);
await Suite.Run(GoogleEncryptionChecks.RunAsync);
await Suite.Run(GoogleMediaRelearnChecks.RunAsync);
await Suite.Run(GooglePairingChecks.RunAsync);
await Suite.Run(SendEchoChecks.RunAsync);
await Suite.Run(MessengerReaderChecks.RunAsync);
await Suite.Run(MessengerIdentityChecks.RunAsync);
await Suite.Run(MessengerHistoryBackupChecks.RunAsync);
await Suite.Run(BackupChecks.RunAsync);
await Suite.Run(ChatFilterChecks.RunAsync);
await Suite.Run(LabelChecks.RunAsync);
await Suite.Run(AccountIdentityChecks.RunAsync);
await Suite.Run(ChatPreviewChecks.RunAsync);
await Suite.Run(LinkPreviewChecks.RunAsync);
await Suite.Run(StorageChecks.RunAsync);
await Suite.Run(ArchiveChecks.RunAsync);
await Suite.Run(InstagramStorageChecks.RunAsync);
await Suite.Run(InstagramIdentityChecks.RunAsync);
await Suite.Run(NewChatDirectoryChecks.RunAsync);
await Suite.Run(NewChatGroupChecks.RunAsync);
await Suite.Run(ContactNameChecks.RunAsync);
await Suite.Run(OpenChatDetailsChecks.RunAsync);
await Suite.Run(SavedMessageChecks.RunAsync);
await Suite.Run(HistoryRenderingChecks.RunAsync);
await Suite.Run(MergedConversationChecks.RunAsync);
await Suite.Run(MergedMembershipChecks.RunAsync);
await Suite.Run(HistoryReadAheadChecks.RunAsync);
await Suite.Run(KeptHistoryChecks.RunAsync);
await Suite.Run(GoogleResetChecks.RunAsync);
await Suite.Run(MessageDetailsChecks.Run);
await Suite.Run(PendingRowsChecks.Run);
await Suite.Run(ConversationReadingChecks.RunAsync);
await Suite.Run(ComposerPolishChecks.RunAsync);
await Suite.Run(GifCatalogChecks.RunAsync);
await Suite.Run(PhotoOpenChecks.RunAsync);
await Suite.Run(EmojiCatalogChecks.RunAsync);
await Suite.Run(LocalStoreChecks.RunAsync);
await Suite.Run(HelperLifecycleChecks.RunAsync);
await Suite.Run(LifecycleProbeChecks.RunAsync);
await Suite.Run(MessengerFixChecks.RunAsync);
await Suite.Run(GoogleFixChecks.RunAsync);
await Suite.Run(GoogleListReadChecks.RunAsync);
await Suite.Run(GoogleStartupSignInChecks.RunAsync);
await Suite.Run(GoogleSignInLifetimeChecks.RunAsync);
await Suite.Run(GoogleRepairChecks.RunAsync);
await Suite.Run(GoogleRemoveChecks.RunAsync);
await Suite.Run(FirstRunChecks.RunAsync);
await Suite.Run(InstagramPollChecks.RunAsync);
await Suite.Run(InstagramReadMarkerChecks.RunAsync);
await Suite.Run(InstagramRestoreChecks.RunAsync);
await Suite.Run(InstagramSendSafetyChecks.RunAsync);
await Suite.Run(LaunchRestoreChecks.RunAsync);
await Suite.Run(TypingChecks.RunAsync);
await Suite.Run(TypingChannelChecks.RunAsync);
await Suite.Run(ConversationOwnersChecks.RunAsync);
await Suite.Run(ConversationActionsChecks.RunAsync);
await Suite.Run(ConversationPreferencesChecks.RunAsync);
await Suite.Run(ConversationMenuChecks.RunAsync);
await Suite.Run(ServerStandingChecks.RunAsync);
await Suite.Run(ConnectionRowChecks.RunAsync);
await Suite.Run(ViewModelFixChecks.RunAsync);
await Suite.Run(ViewFixChecks.RunAsync);
await Suite.Run(ServerHostChecks.RunAsync);
await Suite.Run(WindowsServerChecks.RunAsync);
await Suite.Run(ServerSignInChecks.RunAsync);
await Suite.Run(ServerPipeChecks.RunAsync);
await Suite.Run(ServerLocalFixChecks.RunAsync);
await Suite.Run(FileKeyStateProtectorChecks.RunAsync);
await Suite.Run(LinuxServerChecks.RunAsync);
await Suite.Run(LinuxInstagramChecks.RunAsync);
await Suite.Run(PhotoReencoderChecks.RunAsync);
await Suite.Run(PhotoMetadataChecks.RunAsync);
await Suite.Run(ChromiumGoogleBrowserChecks.RunAsync);
await Suite.Run(RemoteSignInChecks.RunAsync);
await Suite.Run(SignInReviewChecks.RunAsync);
await Suite.Run(ChromeServerChecks.RunAsync);
await Suite.Run(ServerWorkflowChecks.Run);
await Suite.Run(SecurityPageChecks.Run);
await Suite.Run(VoiceServerChecks.RunAsync);
await Suite.Run(MetaServerSignInChecks.RunAsync);
await Suite.Run(GoogleProfileCookieChecks.RunAsync);
await Suite.Run(RealtimeBufferChecks.RunAsync);
await Suite.Run(ProtocolChecks.RunAsync);
await Suite.Run(ProtocolTransportChecks.RunAsync);
await Suite.Run(ProtocolMutationChecks.RunAsync);
await Suite.Run(ProtocolEventChecks.RunAsync);
await Suite.Run(ProtocolMediaChecks.RunAsync);
await Suite.Run(ProtocolStateChecks.RunAsync);
await Suite.Run(ProtocolAccountChecks.RunAsync);
await Suite.Run(PushedAccountStateChecks.RunAsync);
await Suite.Run(ProtocolReadingChecks.RunAsync);
await Suite.Run(ProtocolDiagnosticsChecks.RunAsync);
await Suite.Run(ProtocolKeptHistoryChecks.RunAsync);
await Suite.Run(ProtocolIncomingChecks.RunAsync);
await Suite.Run(ProtocolClientStateChecks.RunAsync);
await Suite.Run(ProtocolShutdownChecks.RunAsync);
await Suite.Run(ProtocolReconnectChecks.RunAsync);
await Suite.Run(ConversationSyncChecks.RunAsync);
await Suite.Run(HistoryRevisionChecks.RunAsync);
await Suite.Run(WholeHistoryChecks.RunAsync);
await Suite.Run(WholeHistoryChecks.IndexAsync);
await Suite.Run(WholeHistoryChecks.TimestampsAsync);
await Suite.Run(WholeHistoryChecks.ClientAsync);
await Suite.Run(WholeHistoryChecks.ClientOlderRaceAsync);
await Suite.Run(WholeHistoryChecks.MirrorAsync);
await Suite.Run(WholeHistoryChecks.ListPacingAsync);
await Suite.Run(WholeHistoryChecks.StaleRowsAsync);
await Suite.Run(WholeHistoryChecks.HermesAsync);
await Suite.Run(WholeHistoryChecks.HermesMissedChangeAsync);
await Suite.Run(WholeHistoryChecks.HermesOlderDuringWholeReadAsync);
await Suite.Run(WholeHistoryChecks.OlderWhileForgottenAsync);
await Suite.Run(WholeHistoryChecks.RefusedForgetAsync);
await Suite.Run(RefusedChatChecks.RunAsync);
await Suite.Run(WholeHistoryChecks.ExportAsync);
await Suite.Run(WholeHistoryChecks.HeldSyncAsync);
await Suite.Run(ProtocolSharedStateChecks.RunAsync);
await Suite.Run(ProtocolSpaceKeyChecks.RunAsync);
await Suite.Run(ReadingDefaultsChecks.RunAsync);
await Suite.Run(ProtocolSharedPreferenceChecks.RunAsync);
await Suite.Run(ServerViewFixtureChecks.RunAsync);
await Suite.Run(PrivateStateFileChecks.RunAsync);
await Suite.Run(ProtocolSharedListChecks.RunAsync);
await Suite.Run(ProtocolSharedMergeChecks.RunAsync);
await Suite.Run(SharedRowConvergenceChecks.RunAsync);
await Suite.Run(SharedRowWireChecks.RunAsync);
await Suite.Run(ProtocolSharedDraftChecks.RunAsync);
await Suite.Run(ProtocolSharedReadChecks.RunAsync);
await Suite.Run(ProtocolSharedSavedChecks.RunAsync);
await Suite.Run(ServerUnarchiveChecks.RunAsync);
await Suite.Run(ServerMarketplaceLabelChecks.RunAsync);
await Suite.Run(SharedSpaceViewChecks.RunAsync);
await Suite.Run(SendExceptionSentenceChecks.Run);
await Suite.Run(ProtocolJournalChecks.RunAsync);
await Suite.Run(ProtocolPipeChecks.RunAsync);
await Suite.Run(DoorAdmissionChecks.Run);
await Suite.Run(ProtocolNetworkChecks.RunAsync);
await Suite.Run(TailnetDoorChecks.RunAsync);
await Suite.Run(ServerRouteChecks.RunAsync);
await Suite.Run(PcTailnetChecks.RunAsync);
await Suite.Run(SampleServerChecks.RunAsync);
await Suite.Run(AndroidSharedRowsChecks.RunAsync);
await Suite.Run(PushCryptoChecks.Run);
await Suite.Run(PushChecks.RunAsync);
await Suite.Run(PhoneContactsChecks.RunAsync);
await Suite.Run(ServerLimitsChecks.RunAsync);
await Suite.Run(CommunityApplicationsChecks.RunAsync);
await Suite.Run(InstagramGuardChecks.RunAsync);
await Suite.Run(MergeSuggestionChecks.RunAsync);
await Suite.Run(MergeJoinChecks.RunAsync);
await Suite.Run(ShellChecks.RunAsync);
await Suite.Run(ShellFoundationChecks.RunAsync);
await Suite.Run(NavigationChecks.RunAsync);
await Suite.Run(ActivityStreamChecks.RunAsync);
await Suite.Run(IncomingPhotoChecks.RunAsync);
await Suite.Run(PictureWaitChecks.RunAsync);
await Suite.Run(MediaTileChecks.RunAsync);
await Suite.Run(VideoStillChecks.RunAsync);
await Suite.Run(SessionEndChecks.RunAsync);
await Suite.Run(StoreUpdateChecks.RunAsync);
await Suite.Run(LeaveChecks.RunAsync);
await Suite.Run(AccountLockChecks.RunAsync);
await Suite.Run(ServerCompositionChecks.RunAsync);
await Suite.Run(StartupPauseChecks.RunAsync);
await Suite.Run(TrayChecks.RunAsync);
await Suite.Run(ConsoleTargetChecks.RunAsync);
await Suite.Run(MergedRouteChecks.RunAsync);
await Suite.Run(RouteConfirmationChecks.RunAsync);
await Suite.Run(VisibleReadChecks.RunAsync);
await Suite.Run(ChatConsoleChecks.RunAsync);
await Suite.Run(MlinkTerminalChecks.RunAsync);
await Suite.Run(MlinkConnectionChecks.RunAsync);
await Suite.Run(MlinkSessionChecks.RunAsync);
await Suite.Run(MlinkFixtureChecks.RunAsync);
await Suite.Run(RepeatRowsChecks.RunAsync);
await Suite.Run(MlinkPackagingChecks.RunAsync);
await Suite.Run(HelpGuideChecks.RunAsync);
await Suite.Run(RepositoryHygieneChecks.Run);
await Suite.Run(ListRowChecks.RunAsync);
await Suite.Run(OneTimeCodeChecks.RunAsync);
await Suite.Run(NotificationOptionChecks.RunAsync);
await Suite.Run(MergeEditChecks.RunAsync);
await Suite.Run(TranscriptChecks.RunAsync);
await Suite.Run(HelperStatusChecks.RunAsync);
await Suite.Run(BackupVerifyChecks.RunAsync);
await Suite.Run(ServerBackupChecks.RunAsync);
await Suite.Run(MultipleAccountChecks.RunAsync);
await Suite.Run(StorageUsageChecks.RunAsync);
await Suite.Run(EndedAccountChecks.Run);
await Suite.Run(SavedPhotoChecks.RunAsync);
await Suite.Run(RecentPhotoChecks.RunAsync);
await Suite.Run(HistoryPolishChecks.RunAsync);
await Suite.Run(LocalPreferenceExtraChecks.RunAsync);
await Suite.Run(ComposerExtrasChecks.RunAsync);
await Suite.Run(ComposerKeysChecks.Run);
await Suite.Run(UpToEditChecks.RunAsync);
await Suite.Run(PhoneLinkStatusChecks.RunAsync);
await Suite.Run(DraftOwnerChecks.RunAsync);
await Suite.Run(DraftOwnerChecks.RunBookAsync);
await Suite.Run(UnreadDividerChecks.RunAsync);
await Suite.Run(UndoSendChecks.RunAsync);
await Suite.Run(ComposerSendingChecks.RunAsync);
await Suite.Run(InstagramLogChecks.RunAsync);
await Suite.Run(StagedPhotoOrderChecks.RunAsync);
await Suite.Run(PictureSizingChecks.Run);
await Suite.Run(AttachmentHoldsChecks.RunAsync);
await Suite.Run(ComposerWindowChecks.RunAsync);
await Suite.Run(AttachmentSendChecks.RunAsync);
await Suite.Run(SendPlanChecks.Run);
await Suite.Run(ConversationWindowRestoreChecks.RunAsync);
await Suite.Run(LocalDataHygieneChecks.RunAsync);
await Suite.Run(MessengerHistorySearchChecks.RunAsync);
await Suite.Run(HistoryWindowChecks.RunAsync);
await Suite.Run(ScheduledSendChecks.RunAsync);
await Suite.Run(ScheduledModuleChecks.RunAsync);
await Suite.Run(ProfileEpochChecks.RunAsync);
await Suite.Run(ScheduledProfileChecks.RunAsync);
await Suite.Run(ScheduledTransitionChecks.RunAsync);
await Suite.Run(ScheduledSendTraceChecks.RunAsync);
await Suite.Run(ScheduledSendEngineChecks.RunAsync);
await Suite.Run(ServerScheduledChecks.RunAsync);
await Suite.Run(HermesChecks.RunAsync);
await Suite.Run(HermesThreadCommitChecks.RunAsync);
await Suite.Run(HermesApprovalChecks.RunAsync);
await Suite.Run(HermesRepeatChecks.RunAsync);
await Suite.Run(HermesClientChecks.Run);
await Suite.Run(HermesMarkdownChecks.Run);
await Suite.Run(HermesReportChecks.RunAsync);
await Suite.Run(HermesTurnReportChecks.RunAsync);
await Suite.Run(HermesTurnChecks.Run);
await Suite.Run(HermesRunChecks.RunAsync);
await Suite.Run(HermesReportScriptChecks.RunAsync);
await Suite.Run(HermesPluginChecks.RunAsync);
await Suite.Run(HermesSetupChecks.RunAsync);
await Suite.Run(HermesSetupScriptChecks.RunAsync);
await Suite.Run(HermesAddChecks.RunAsync);
await Suite.Run(HermesAccessChecks.RunAsync);
await Suite.Run(TryPacingChecks.Run);
await Suite.Run(MoveMarkerChecks.RunAsync);
await Suite.Run(StateImportChecks.RunAsync);
await Suite.Run(SpaceResetChecks.RunAsync);
await Suite.Run(RefusedRenameChecks.RunAsync);
await Suite.Run(SavedScopeChecks.RunAsync);
await Suite.Run(ServerLogChecks.RunAsync);
await Suite.Run(ProtocolSupportWindowChecks.RunAsync);
await Suite.Run(ServerAdminChecks.RunAsync);
await Suite.Run(ServerAdminReviewChecks.RunAsync);
await Suite.Run(ServerPageChecks.RunAsync);
await Suite.Run(ServerFirstRunChecks.RunAsync);
await Suite.Run(SetupProgressChecks.Run);
await Suite.Run(ServerAttentionChecks.Run);
await Suite.Run(SignInOffersChecks.Run);
await Suite.Run(ServerPageSignInChecks.RunAsync);
await Suite.Run(PageGrantsChecks.RunAsync);
await Suite.Run(ServerPageThemeChecks.RunAsync);
await Suite.Run(ServerPageCertificateChecks.RunAsync);
await Suite.Run(ServerSetupChecks.RunAsync);
await Suite.Run(ReminderScheduleChecks.RunAsync);
await Suite.Run(VoiceNoteChecks.RunAsync);
await Suite.Run(VoiceTextRouteChecks.RunAsync);
await Suite.Run(QuietCallChecks.RunAsync);
await Suite.Run(ShownUnreadChecks.RunAsync);
await Suite.Run(SharedFileChecks.RunAsync);
await Suite.Run(HelperRestartChecks.RunAsync);
await Suite.Run(HelperSlotChecks.RunAsync);
await Suite.Run(SignInStopChecks.RunAsync);
await Suite.Run(VoiceSignOutChecks.RunAsync);
await Suite.Run(VoiceSignInRenewalChecks.RunAsync);
await Suite.Run(MessengerHistoryRecoveryChecks.RunAsync);
await Suite.Run(GoogleDefaultSmsFrequentChecks.RunAsync);
await Suite.Run(NewChatTextingChecks.RunAsync);
await Suite.Run(InstagramLighterPollChecks.RunAsync);
await Suite.Run(InstagramNewestReadsChecks.RunAsync);
await Suite.Run(PrivateReadingChecks.RunAsync);
await Suite.Run(ReadDriftChecks.RunAsync);
await Suite.Run(MergedSourceChecks.RunAsync);
await Suite.Run(MessagesNameChecks.RunAsync);
await Suite.Run(NewcomerSignInChecks.RunAsync);
await Suite.Run(MessengerGroupChecks.RunAsync);
await Suite.Run(FirstUseChecks.RunAsync);
await Suite.Run(StartupProgressChecks.RunAsync);
await Suite.Run(ProgressIndicatorChecks.RunAsync);
await Suite.Run(GoogleSimChecks.RunAsync);
await Suite.Run(VoiceDeleteChecks.RunAsync);
await Suite.Run(ProtocolIdentityChecks.RunAsync);
await Suite.Run(ProtocolLocalChecks.RunAsync);
await Suite.Run(SampleCompositionChecks.RunAsync);
await Suite.Run(CompositionFixtureChecks.RunAsync);
await Suite.Run(WindowPortChecks.Run);
await Test("Source code links name the build's own commit or release tag in the public repository", () =>
{
    const string commit = "0123456789abcdef0123456789abcdef01234567";
    Check(MessageLink.Core.Services.SourceCode.For("0.1.500", commit) == "https://github.com/wrenchware/message-link/tree/" + commit);
    Check(MessageLink.Core.Services.SourceCode.For("0.1.500") == "https://github.com/wrenchware/message-link/tree/v0.1.500");
    Check(MessageLink.Core.Services.SourceCode.For("0.1", "not-a-commit") == "https://github.com/wrenchware/message-link");
    Check(MessageLink.Core.Services.SourceCode.For() == MessageLink.Core.Services.SourceCode.Repository);
    return Task.CompletedTask;
});
await Suite.Run(ProvenanceChecks.Run);

// A failed check names itself and the run goes on, so one failure never hides the checks after it. A suite that fails
// is named the same way by Suite.Run and the suites after it still run; either way the process exits non-zero.
async Task Test(string name, Func<Task> action)
{
    if (!Only.Runs(name)) return;
    var started = Suite.Wall.Elapsed;
    try { await action(); passed++; Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failed.Add(name); Console.WriteLine($"FAIL {name}: {ex.GetType().Name} {HarnessIsolation.Where(ex)}"); }
    finally { Suite.Timings.Add((name.Length > 60 ? name[..57] + "..." : name, Suite.Wall.Elapsed - started)); }
}
static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { if (!value) throw new Exception($"Assertion failed at Program.cs:{line}"); }
// Every registered suite has run by this point, which is why the run's end sits among the helpers rather than after the
// suite list. Logs are flushed and the root removed, retried while a background drain still holds a file there.
await HarnessIsolation.RemoveAsync();
// `--times` lists every suite and top-level check by how long it took; every run names the slowest few.
if (args.Contains("--times"))
    foreach (var (name, took) in Suite.Timings.OrderByDescending(timing => timing.Took)) Console.WriteLine($"TIME {took.TotalSeconds,6:0.00} s {name}");
Console.WriteLine(Suite.Summary());
// A check over the budget fails the run as a failed check does (PassCounter says why), each named with what it took.
var slow = HarnessIsolation.Passes.Slow;
foreach (var (line, took) in slow) Console.WriteLine($"SLOW {took.TotalSeconds:0.0} s up to: {line}");
var failures = failed.Concat(Suite.Failed).ToList();
if (failures.Count > 0) Console.WriteLine($"{failures.Count} FAILED, first: {failures[0]}");
if (slow.Count > 0) Console.WriteLine($"{slow.Count} SLOW: no check may take over {PassCounter.Budget.TotalSeconds:0} s (PassCounter names the few allowed longer); set the app timer it waits on short (Quick.cs).");
if (failures.Count > 0 || slow.Count > 0) return 1;
if (Only.Active)
{
    if (Only.Matched.Count == 0) { Console.WriteLine($"ONLY {string.Join(",", Only.Words)} matched no suite or check."); return 2; }
    Console.WriteLine($"ONLY {HarnessIsolation.Passes.Count} checks passed in {Only.Matched.Count} matched " +
        $"({string.Join(", ", Only.Matched.Select(name => name.Replace(".RunAsync", "")).Take(8))}{(Only.Matched.Count > 8 ? ", ..." : "")}); not a full run.");
    return 0;
}
// Every PASS line the run printed, the suites' own included; reaching this line also means every suite ran.
var allPassed = $"ALL {HarnessIsolation.Passes.Count} checks passed ({passed} top-level, every suite ran).";
Console.WriteLine(allPassed);
HarnessPassRecord.Write(allPassed);
return 0;
sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> action) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(action(request)); }
}
