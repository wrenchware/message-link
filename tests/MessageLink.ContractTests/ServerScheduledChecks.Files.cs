using System.Text;
using System.Text.RegularExpressions;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using static SharedRig;

// Send later with photos and files (protocol 37): the server claims a create's uploads and keeps them sealed until the
// message leaves its schedule, sends them at the time as Send would (a captioned file, an album, the words after), each
// piece once, keeps a partly sent message as not sent with only what is left, serves the files to its clients by id,
// and refuses an older client's edit of such a message. Over the same server and fake provider as the rest of these
// checks.
internal static partial class ServerScheduledChecks
{
    private static async Task FilesAsync()
    {
        await FilesKeptAndSentAsAlbumAsync();
        await FileCarriesTheWordsAsync();
        await FilesLimitsAsync();
        await FilesPartlySentAsync();
        await FilesUnknownPieceIsNeverSentAgainAsync();
        await FilesFollowTheRowAsync();
        await FilesReadAndEditByVersionAsync();
        await FilesRestartMidMessageAsync();
        await FilesAccountChangesMidMessageAsync();
        await FilesCapacityHeldAcrossCreatesAsync();
        await FilesGoWithTheirAccountAsync();
        await FilesScheduledFromADeviceAsync();
    }

    // Send later with photos and files from a PC. The device uploads what was staged and the create names it: the
    // server keeps each file as it was staged, in order and with the photo's size, and nothing is left uploaded. A file
    // that cannot be read leaves nothing scheduled or uploaded; a device of 36 is told to update before a byte goes up.
    private static async Task FilesScheduledFromADeviceAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync();
        static ScheduledAttachment Staged(int index) =>
            new(new AttachmentFile($"photo-{index}.jpg", "image/jpeg", Bytes(index).Length, _ => Task.FromResult<Stream>(new MemoryStream(Bytes(index), false))), 40, 30);
        var item = await device.Sends.ScheduleAsync(Chat, "", Start.AddHours(1), files: [Staged(0), Staged(1)]);
        var (row, _) = await host.RowAsync(item.Id);
        Check(row is { Text: "", Files: [{ Name: "photo-0.jpg", MimeType: "image/jpeg", Length: 300, Width: 40, Height: 30 }, { Name: "photo-1.jpg" }] }, "the row does not name the staged files");
        Check(await host.Scheduled.ReadFileAsync(item.Id, 1) is { } second && second.AsSpan().SequenceEqual(Bytes(1)), "a file kept is not what was staged");
        Check(host.Uploads.Count == 0, "an upload was left behind");
        await Until(() => device.Sends.Find(item.Id) is { Files.Count: 2 }, "the device to draw the row with its files");
        var unreadable = new ScheduledAttachment(new AttachmentFile("gone.jpg", "image/jpeg", 10, _ => throw new IOException("synthetic unreadable file")));
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1), files: [Staged(2), unreadable]));
        Check(failed.Message == ScheduledServerLink.UploadFailedSentence && (await host.RowsAsync()).Length == 1 && host.Uploads.Count == 0, failed.Message);
        using var older = new Device(host, ProtocolVersion.ScheduledFiles - 1);
        await older.ReadyAsync();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => older.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1), files: [new ScheduledAttachment(
            new AttachmentFile("never.jpg", "image/jpeg", 3, _ => throw new InvalidOperationException("a device of 36 read its file")))]));
        Check(refused.Message == ScheduledSends.FilesNeedServerSentence && (await host.RowsAsync()).Length == 1 && host.Uploads.Count == 0, refused.Message);
        Console.WriteLine("PASS Scheduled files: a device's Send later uploads its staged files and the server keeps them as staged; an unreadable file schedules and leaves nothing; a device of 36 is told to update first");
    }

    // An account removed from the server takes its scheduled messages and their files with it, as its conversations'
    // copies go; another service's stay.
    private static async Task FilesGoWithTheirAccountAsync()
    {
        using var host = new Host();
        const string MessengerChat = "messenger:thread";
        host.Scopes = () => [new AccountScope("account", "messenger:" + NotificationIdentity.Hash("me"))];
        host.Provider.Chats[MessengerChat] = new ChatSummary(MessengerChat, "account", "Synthetic", "Messenger", "single", Start, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new ChatParticipant("person", "Person")], 2);
        await host.Scheduled!.StartAsync();
        var ended = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-ended", MessengerChat, Words, Start.AddMinutes(5), Files: await PhotosAsync(host, 2)));
        var kept = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-kept", Chat, Words, Start.AddMinutes(5), Files: await PhotosAsync(host, 1)));
        Check(ended.Status == ScheduledStatuses.Done && kept.Status == ScheduledStatuses.Done, ended.Message ?? kept.Message);
        Check(await HeldFilesAsync(host) == 2, "both messages' files to be kept");
        // An end that began before a message was made keeps it (a Voice sign-out's): one made while the account was
        // being removed is no part of it.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var began = host.Scheduled.Now;
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var later = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-later", MessengerChat, Words, Start.AddMinutes(5)));
        await host.Scheduled.Ended("messenger", null, began);
        Check((await host.RowsAsync()).Select(row => row.Id).Order().SequenceEqual(new[] { kept.Id!, later.Id! }.Order()), "a message made after the end began went with it, or one made before stayed");
        await host.Scheduled.Ended("messenger", null);
        await UntilAsync(async () => (await host.RowsAsync()) is [{ } left] && left.Id == kept.Id, "the removed account's message to go");
        await UntilAsync(async () => (await host.Files.HeldAsync()) is [{ } held] && held.Id == kept.Id, "its files to go with it");
        await host.MoveAsync(TimeSpan.FromMinutes(5));
        lock (host.Provider.Frames) Check(!host.Provider.Frames.Any(frame => frame.Chat == MessengerChat),"a message of the removed account went");
        Console.WriteLine("PASS Scheduled files: an account removed from the server takes its scheduled messages and their files with it; another service's stay");
    }

    // A server that stops between pieces keeps what it never asked, and never asks again what it may have sent.
    private static async Task FilesRestartMidMessageAsync()
    {
        using var host = new Host();
        host.Provider.Albums = false;
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-restart", Chat, Words, Start.AddMinutes(1), Files: await PhotosAsync(host, 3)));
        // The first photo goes; the second is being asked when the server dies.
        host.Provider.Hold = 2;
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Provider.Sends == 2, "the second photo to be asked");
        await host.CrashAsync();
        await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Closed, SentFiles: 2, TextSent: false }],
            "what was never asked to be kept as not sent");
        await UntilAsync(async () => (await Unsettled(host)).Any(record => record.ScheduledId == created.Id), "the interrupted attempt's record");
        Check(await HeldFilesAsync(host) == 1, "the files of a message with something left went");
        var kept = await host.RowAsync(created.Id!);
        host.Provider.Hold = 0;
        Check((await host.Scheduled!.SendNowAsync(new ScheduledCommandParams("n-restart", created.Id!, kept.Rev))).Status == ScheduledStatuses.Done);
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the rest to go");
        // Two before the stop, then the third photo with the words as its caption: nothing asked twice.
        lock (host.Provider.Frames) Check(host.Provider.Frames.Count == 3 && host.Provider.Frames[^1] == (Chat, Words, null), string.Join(" / ", host.Provider.Frames.Select(frame => frame.Text)));
        Console.WriteLine("PASS Scheduled files: a server that stops mid-message keeps what it never asked as not sent, records the attempt, and Send now sends only that");
    }

    // The account is asked again before each later piece, so the rest never goes from another account signed in
    // meanwhile.
    private static async Task FilesAccountChangesMidMessageAsync()
    {
        using var host = new Host();
        host.Provider.Albums = false;
        const string MessengerChat = "messenger:thread";
        var scope = "messenger:" + NotificationIdentity.Hash("me");
        host.Scopes = () => [new AccountScope("account", scope)];
        host.Provider.Chats[MessengerChat] = new ChatSummary(MessengerChat, "account", "Synthetic", "Messenger", "single", Start, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new ChatParticipant("person", "Person")], 2);
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-account", MessengerChat, Words, Start.AddMinutes(1), Files: await PhotosAsync(host, 2)));
        Check(created.Status == ScheduledStatuses.Done, created.Message);
        host.Provider.Hold = 1;
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Provider.Sends == 1, "the first photo");
        host.Scopes = () => [new AccountScope("account", "messenger:" + NotificationIdentity.Hash("someone else"))];
        host.Provider.Hold = 0;
        await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Account, SentFiles: 1 }], "the rest to be held");
        await host.MoveAsync(TimeSpan.FromHours(1));
        Check(host.Provider.Sends == 1, "a piece went from another account");
        Console.WriteLine("PASS Scheduled files: a message whose account changes between pieces holds the rest as not sent, never sending it from the other account");
        await FilesAccountChangesWhileProgressSavesAsync();
    }

    // The account is asked once the piece's progress is saved, not before: one that changes while that save waits holds
    // the piece, never sends it from the other account.
    private static async Task FilesAccountChangesWhileProgressSavesAsync()
    {
        using var host = new Host();
        host.Provider.Albums = false;
        const string MessengerChat = "messenger:thread";
        var scope = "messenger:" + NotificationIdentity.Hash("me");
        host.Scopes = () => [new AccountScope("account", scope)];
        host.Provider.Chats[MessengerChat] = new ChatSummary(MessengerChat, "account", "Synthetic", "Messenger", "single", Start, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new ChatParticipant("person", "Person")], 2);
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-account-save", MessengerChat, Words, Start.AddMinutes(1), Files: await PhotosAsync(host, 2)));
        Check(created.Status == ScheduledStatuses.Done, created.Message);
        host.Provider.Hold = 1;
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Provider.Sends == 1, "the first photo");
        // The next read of the key is the second photo's progress save: held there while the account changes.
        TaskCompletionSource? save = null;
        host.LiveKey = () => { save ??= host.HoldKey(); return LocalKey; };
        host.Provider.Hold = 0;
        await Until(() => save is not null && host.KeyHoldReached, "the second photo's progress save");
        host.LiveKey = () => LocalKey;
        host.Scopes = () => [new AccountScope("account", "messenger:" + NotificationIdentity.Hash("someone else"))];
        save!.SetResult();
        await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Account, SentFiles: 1 }], "the rest to be held");
        await host.MoveAsync(TimeSpan.FromHours(1));
        Check(host.Provider.Sends == 1, "a piece went from the account signed in while its progress was saved");
        Console.WriteLine("PASS Scheduled files: an account that changes while a piece's progress is saved holds that piece, never sending it from the other account");
        await FilesStopBeforeAPieceIsAskedAsync();
    }

    // A server that stops once a piece's progress is saved, before the piece is asked (here at the account check after
    // the save, where a refusal's correction is one more save), finds from its journal that the piece never went: it is
    // still to go, held as not sent, and nothing is recorded as may not have gone. Counted as gone, it was lost.
    private static async Task FilesStopBeforeAPieceIsAskedAsync()
    {
        using var host = new Host();
        host.Provider.Albums = false;
        const string MessengerChat = "messenger:thread";
        host.Scopes = () => [new AccountScope("account", "messenger:" + NotificationIdentity.Hash("me"))];
        host.Provider.Chats[MessengerChat] = new ChatSummary(MessengerChat, "account", "Synthetic", "Messenger", "single", Start, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new ChatParticipant("person", "Person")], 2);
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-unasked-piece", MessengerChat, Words, Start.AddMinutes(1), Files: await PhotosAsync(host, 2)));
        Check(created.Status == ScheduledStatuses.Done, created.Message);
        host.Provider.Hold = 1;
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Provider.Sends == 1, "the first photo");
        TaskCompletionSource? save = null;
        host.LiveKey = () => { save ??= host.HoldKey(); return LocalKey; };
        host.Provider.Hold = 0;
        await Until(() => save is not null && host.KeyHoldReached, "the second photo's progress save");
        host.LiveKey = () => LocalKey;
        // The second photo (the words follow it on their own): saved as gone, and then the server stops at the account
        // check that follows the save.
        var account = new TaskCompletionSource();
        host.Provider.ChatGate = account;
        var reads = Volatile.Read(ref host.Provider.ChatReads);
        save!.SetResult();
        await Until(() => Volatile.Read(ref host.Provider.ChatReads) > reads, "the account check after the save");
        Check((await host.RowsAsync()) is [{ State: ScheduledSendState.Sending, SentFiles: 2, TextSent: false, Asking: { Number: 1, Files: 1, Words: false } }]);
        host.Provider.ChatGate = null;
        await host.CrashAsync();
        await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Closed, SentFiles: 1, TextSent: false, Asking: null }],
            "the photo never asked to be still to go");
        Check((await Unsettled(host)).Length == 0 && host.Provider.Sends == 1, "a piece never asked was recorded as one that may have gone");
        var kept = await host.RowAsync(created.Id!);
        Check((await host.Scheduled!.SendNowAsync(new ScheduledCommandParams("n-unasked-piece", created.Id!, kept.Rev))).Status == ScheduledStatuses.Done);
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the rest to go");
        lock (host.Provider.Frames) Check(host.Provider.Frames.Count == 2 && host.Provider.Frames[^1] == (MessengerChat, Words, null), string.Join(" / ", host.Provider.Frames.Select(frame => frame.Text)));
        account.SetResult();
        Console.WriteLine("PASS Scheduled files: a server that stops after a piece's progress is saved, before the piece is asked, keeps that piece still to go and sends it once");
        await FilesStopAfterARefusalIsRecordedAsync();
    }

    // A piece the service refused, its refusal on disk in the journal, and the server stops before the engine keeps
    // what is left: the next start reads the refusal and keeps the piece still to go, held as refused, with nothing
    // recorded as may not have gone. Counted as gone, the refused photo was lost.
    private static async Task FilesStopAfterARefusalIsRecordedAsync()
    {
        using var host = new Host();
        host.Provider.Albums = false;
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-refused-recorded", Chat, Words, Start.AddMinutes(1), Files: await PhotosAsync(host, 3)));
        host.Provider.Fail = number => number == 2 ? new BackendException(BackendFailure.Forbidden, "The service refused it.") : null;
        // The first save that reads the key once the second photo was asked is the correction's: held there, never
        // kept.
        TaskCompletionSource? correction = null;
        host.LiveKey = () => { if (host.Provider.Sends == 2) correction ??= host.HoldKey(); return LocalKey; };
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        var piece = Regex.Escape(ServerScheduledSendsPieceId(created.Id!, 1, 1));
        await Until(() => correction is not null && host.KeyHoldReached
            && host.JournalBlob is { } blob && Regex.IsMatch(Encoding.UTF8.GetString(blob), $"\"id\":\"{piece}\",\"fp\":\"[0-9A-F]+\",\"state\":\"failed\""), "the refusal on disk and the correction held");
        host.LiveKey = () => LocalKey;
        await host.CrashAsync();
        await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Refused, SentFiles: 1, TextSent: false, Asking: null }],
            "the refused photo to be still to go");
        Check((await Unsettled(host)).Length == 0 && host.Provider.Sends == 2, "a refused piece was recorded as one that may have gone, or something was sent again");
        // Told as the live refusal is: no hold notice (a push to the phones).
        var told = 0;
        host.Scheduled!.OnHeld(_ => told++);
        Check(told == 0, "a refusal found at the start was told as a hold");
        correction!.SetResult();
        Console.WriteLine("PASS Scheduled files: a server that stops after a piece's refusal is recorded keeps the refused piece still to go, held as refused");
    }

    // Creates of different messages run between each other's awaits, and each counts the other's files against
    // the capacity.
    private static async Task FilesCapacityHeldAcrossCreatesAsync()
    {
        using var host = new Host(filesCapacity: 500);
        await host.Scheduled!.StartAsync();
        var first = await UploadAsync(host, "a.jpg", Bytes(1));
        var second = await UploadAsync(host, "b.jpg", Bytes(2));
        var answers = await Task.WhenAll(
            host.Scheduled.CreateAsync(new ScheduledCreateParams("op-race-1", Chat, Words, Start.AddMinutes(5), Files: [first])),
            host.Scheduled.CreateAsync(new ScheduledCreateParams("op-race-2", Chat, Words, Start.AddMinutes(5), Files: [second])));
        Check(answers.Count(answer => answer.Status == ScheduledStatuses.Done) == 1 && answers.Count(answer => answer.Message == ServerScheduledSends.FilesFullSentence) == 1,
            string.Join(" / ", answers.Select(answer => answer.Status)));
        Check(await host.Files.UsedAsync() <= 500);
        Console.WriteLine("PASS Scheduled files: two creates at once never keep more than the server's capacity between them");
    }

    // A protector that changes every byte, so a file kept unsealed shows in the store's own bytes.
    private sealed class FileSeal : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => ProtectAsync(value);
    }

    private static byte[] Bytes(int seed, int length = 300) => [.. Enumerable.Range(0, length).Select(index => (byte)(index * 7 + seed))];

    // A finished upload, as media.upload* leaves one for a send to claim.
    private static async Task<ScheduledUpload> UploadAsync(Host host, string name, byte[] bytes, string type = "image/jpeg")
    {
        var id = host.Uploads.Begin(type, bytes.Length);
        await host.Uploads.AppendAsync(id, 0, bytes);
        await host.Uploads.EndAsync(id);
        return new ScheduledUpload(new UploadRef(id, name, type, bytes.Length), 40, 30);
    }

    private static async Task<IReadOnlyList<ScheduledUpload>> PhotosAsync(Host host, int count) =>
        [.. await Task.WhenAll(Enumerable.Range(0, count).Select(index => UploadAsync(host, $"photo-{index}.jpg", Bytes(index))))];

    private static async Task<int> HeldFilesAsync(Host host) => (await host.Files.HeldAsync()).Count;

    private static async Task FilesKeptAndSentAsAlbumAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var photos = await PhotosAsync(host, 3);
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-album", Chat, Words, Start.AddMinutes(5), Files: photos));
        Check(created.Status == ScheduledStatuses.Done, created.Message);
        var (row, _) = await host.RowAsync(created.Id!);
        Check(row.Files is { Count: 3 } files && files[1] is { Name: "photo-1.jpg", MimeType: "image/jpeg", Length: 300, Width: 40, Height: 30 }, "the row names its files");
        // Claimed: the uploads are gone, and the files are the schedule's, sealed and readable by id.
        Check(host.Uploads.Count == 0, "the claimed uploads were kept");
        Check(await host.Scheduled.ReadFileAsync(created.Id!, 2) is { } third && third.AsSpan().SequenceEqual(Bytes(2)), "a kept file reads back as it was sent up");
        Check(File.ReadAllBytes(Path.Combine(host.Root, "scheduled-files.db")).AsSpan().IndexOf(Bytes(2).AsSpan(0, 64)) < 0, "a file is kept in the clear");
        await host.MoveAsync(TimeSpan.FromMinutes(5));
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the message to go");
        // An album, then the words as their own message (an album carries no caption), each under its own piece id.
        lock (host.Provider.Frames) Check(host.Provider.Frames is [(Chat, "Synthetic album", null), (Chat, Words, null)], "the pieces went as Send sends them");
        Check(host.Journal.Lookup(ServerScheduledSendsPieceId(created.Id!, 1, 0)).State == OpState.Done && host.Journal.Lookup(ServerScheduledSendsPieceId(created.Id!, 1, 1)).State == OpState.Done);
        await UntilAsync(async () => await HeldFilesAsync(host) == 0, "the files to go with the message");
        Check(await host.Scheduled.ReadFileAsync(created.Id!, 0) is null);
        await host.MoveAsync(TimeSpan.FromHours(6));
        Check(host.Provider.Sends == 2, "a piece went again");
        Console.WriteLine("PASS Scheduled files: a create's uploads are claimed and kept sealed on the server, readable by id, and at the time go as an album then the words, each piece once; the files go with the message");
    }

    // The fixed id of one piece, as the outlet names it.
    private static string ServerScheduledSendsPieceId(string id, int attempt, int piece) => $"sched:{id}:{attempt}:{piece}";

    // Asks the journal again for one file's piece, under its id, with the request it was sent as (the message, the
    // place it sends, the caption it carried): answered from the journal without running anything, or refused as a
    // different request if the outlet named the piece otherwise.
    private static async Task RepeatPieceAsync(Host host, string id, int attempt, int number, int place, string? caption)
    {
        var piece = new System.Text.Json.Nodes.JsonObject { ["message"] = id, ["places"] = new System.Text.Json.Nodes.JsonArray(place) };
        if (caption is not null) piece["caption"] = caption;
        using var request = System.Text.Json.JsonDocument.Parse(piece.ToJsonString());
        await host.Journal.ExecuteAsync(ServerScheduledSendsPieceId(id, attempt, number), OperationJournal.Fingerprint(ProtocolMethods.AttachmentsSend, request.RootElement),
            _ => throw new InvalidOperationException("The piece ran again."), CancellationToken.None);
    }

    private static async Task FileCarriesTheWordsAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-caption", Chat, Words, Start.AddMinutes(5), Files: [await UploadAsync(host, "one.jpg", Bytes(9))]));
        // A reply never rides on a file: the file goes, then the words as the reply.
        var reply = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-reply", Chat, Words, Start.AddMinutes(6), "quoted", "Quoted preview",
            Files: [await UploadAsync(host, "two.pdf", Bytes(3), "application/pdf")]));
        // Files with no words: just the file.
        var bare = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-bare", Chat, "", Start.AddMinutes(7), Files: [await UploadAsync(host, "three.jpg", Bytes(4))]));
        Check(created.Status == reply.Status && bare.Status == ScheduledStatuses.Done, bare.Message);
        Check((await host.RowAsync(bare.Id!)).Item is { Text: "", Files.Count: 1 });
        // One at a time, so the frames come in the messages' order (messages due together go side by side).
        foreach (var minutes in new[] { 5, 1, 1 })
        {
            var left = (await host.RowsAsync()).Length - 1;
            await host.MoveAsync(TimeSpan.FromMinutes(minutes));
            await UntilAsync(async () => (await host.RowsAsync()).Length == left, "the message to go");
        }
        lock (host.Provider.Frames)
            Check(host.Provider.Frames is [(Chat, Words, null), (Chat, "Synthetic attachment", null), (Chat, Words, "quoted"), (Chat, "Synthetic attachment", null)],
                "one file carries the words as its caption, a reply's words follow its file, and a file alone goes alone");
        // The captioned piece's request names its caption.
        await RepeatPieceAsync(host, created.Id!, 1, 0, 0, Words);
        Console.WriteLine("PASS Scheduled files: one file carries the words as its caption where the service takes one, a reply's words follow the file as the reply, and files alone go alone");
    }

    private static async Task FilesLimitsAsync()
    {
        using var host = new Host(filesCapacity: 1000);
        await host.Scheduled!.StartAsync();
        var eleven = await PhotosAsync(host, 11);
        var tooMany = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-eleven", Chat, Words, Start.AddMinutes(5), Files: eleven));
        Check(tooMany is { Status: ScheduledStatuses.Refused, Message: "Attach up to 10 photos at a time." }, tooMany.Message);
        var mixed = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-mixed", Chat, Words, Start.AddMinutes(5),
            Files: [await UploadAsync(host, "a.jpg", Bytes(1)), await UploadAsync(host, "b.pdf", Bytes(2), "application/pdf")]));
        Check(mixed is { Status: ScheduledStatuses.Refused, Message: "Choose photos for multiple selection. Other files can be sent one at a time." }, mixed.Message);
        // Past the store's capacity (1,000 bytes here, 1 GB on a server): a sentence for the server's owner, and
        // nothing kept.
        var first = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-fits", Chat, Words, Start.AddMinutes(5), Files: await PhotosAsync(host, 3)));
        var full = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-full", Chat, Words, Start.AddMinutes(5), Files: await PhotosAsync(host, 1)));
        Check(first.Status == ScheduledStatuses.Done && full is { Status: ScheduledStatuses.Refused } && full.Message == ServerScheduledSends.FilesFullSentence, full.Message);
        Check((await host.RowsAsync()).Length == 1 && await HeldFilesAsync(host) == 1, "a refused create kept something");
        // An upload the server does not hold is no file: refused before anything is made.
        var unknown = new ScheduledUpload(new UploadRef("no-such-upload", "x.jpg", "image/jpeg", 10));
        var missing = await Refusal(() => host.Scheduled.CreateAsync(new ScheduledCreateParams("op-missing", Chat, Words, Start.AddMinutes(5), Files: [unknown])));
        Check(missing == ProtocolErrorCodes.InvalidRequest && (await host.RowsAsync()).Length == 1, missing);
        // A server that keeps no files refuses them rather than dropping them.
        using var bare = new Host();
        var noFiles = new ServerScheduledSends(bare.Store, bare.Provider, bare.Provider, bare.Provider, null, bare.Journal, bare.Unsettled, new ServerScheduled(bare.Clock), _ => { });
        var refused = await noFiles.CreateAsync(new ScheduledCreateParams("op-none", Chat, Words, Start.AddMinutes(5), Files: await PhotosAsync(bare, 1)));
        noFiles.Dispose();
        Check(refused is { Status: ScheduledStatuses.Refused, Message: "This server can't keep photos or files for later." }, refused.Message);
        Console.WriteLine("PASS Scheduled files: more than ten files, a mix of photos and files, files past the server's capacity (a sentence for the server's owner) and unknown uploads are refused, keeping nothing");
    }

    private static async Task<string?> Refusal(Func<Task> act)
    {
        try { await act(); return null; }
        catch (ProtocolException failure) { return failure.Error.Code; }
    }

    private static async Task FilesPartlySentAsync()
    {
        using var host = new Host();
        host.Provider.Albums = false;
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-partly", Chat, Words, Start.AddMinutes(1), Files: await PhotosAsync(host, 3)));
        // The second photo is refused: the first went, the rest did not.
        host.Provider.Fail = number => number == 2 ? new BackendException(BackendFailure.Forbidden, "The service refused it.") : null;
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Refused, SentFiles: 1, TextSent: false }],
            "the message to be kept with what is left");
        var kept = await host.RowAsync(created.Id!);
        Check(kept.Item.FilesLeft.Select(left => left.Place).SequenceEqual([1, 2]) && kept.Item.Attachments.Count == 2, "what is left is not the files that did not go");
        await host.MoveAsync(TimeSpan.FromHours(1));
        Check(host.Provider.Sends == 2, "a partly sent message went on by itself");
        // Send now sends only what did not go, under the next attempt's ids.
        host.Provider.Fail = null;
        var now = await host.Scheduled.SendNowAsync(new ScheduledCommandParams("n-partly", created.Id!, kept.Rev));
        Check(now.Status == ScheduledStatuses.Done);
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the rest to go");
        lock (host.Provider.Frames) Check(host.Provider.Frames.Count == 5 && host.Provider.Frames[^1] == (Chat, Words, null), "Send now sent again what had gone");
        Check(host.Journal.Lookup(ServerScheduledSendsPieceId(created.Id!, 1, 1)).State == OpState.Failed && host.Journal.Lookup(ServerScheduledSendsPieceId(created.Id!, 2, 0)).State == OpState.Done);
        // A piece's request names the place it sends, not its position among what was left, so a server that stops
        // mid-piece and starts on newer code repeats the same request under its id: the journal answers that repeat,
        // and would refuse any other request.
        await RepeatPieceAsync(host, created.Id!, 2, 0, 1, null);
        await UntilAsync(async () => await HeldFilesAsync(host) == 0, "the files to go");
        Console.WriteLine("PASS Scheduled files: a message sent part of the way is kept as not sent with only what is left, never goes on by itself, and Send now sends only that, under new ids");
    }

    private static async Task FilesUnknownPieceIsNeverSentAgainAsync()
    {
        using var host = new Host();
        host.Provider.Albums = false;
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-unknown-piece", Chat, Words, Start.AddMinutes(1), Files: await PhotosAsync(host, 2)));
        host.Provider.Fail = number => number == 1 ? new SendException(true, "The service did not say.") : null;
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        // The first photo's outcome is unknown: recorded, counted as gone, and the second photo and the words wait as
        // not sent.
        await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, SentFiles: 1 }], "the rest to be kept");
        await UntilAsync(async () => (await Unsettled(host)).Any(record => record.OperationId == ServerScheduledSendsPieceId(created.Id!, 1, 0)), "the unknown piece's record");
        host.Provider.Fail = null;
        var kept = await host.RowAsync(created.Id!);
        Check((await host.Scheduled.SendNowAsync(new ScheduledCommandParams("n-unknown", created.Id!, kept.Rev))).Status == ScheduledStatuses.Done);
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the rest to go");
        // The one photo left carries the words as its caption: two frames in all.
        lock (host.Provider.Frames) Check(host.Provider.Frames is [_, (Chat, Words, null)], "the piece of unknown outcome was sent again: " + string.Join(" / ", host.Provider.Frames.Select(frame => frame.Text)));
        Console.WriteLine("PASS Scheduled files: a piece of unknown outcome is recorded and counted as gone, never sent again; what follows it waits as not sent for Send now");
    }

    private static async Task FilesFollowTheRowAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var cancelled = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-cancel", Chat, Words, Start.AddHours(1), Files: await PhotosAsync(host, 2)));
        var crashed = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-crash", Chat, Words, Start.AddMinutes(1), Files: await PhotosAsync(host, 1)));
        Check(await HeldFilesAsync(host) == 2 && (await host.Files.HeldAsync()).All(held => !held.Pending), "a made message's files were left pending");
        Check((await host.CancelNowAsync(cancelled.Id!)).Status == ScheduledStatuses.Done);
        await UntilAsync(async () => await HeldFilesAsync(host) == 1, "a cancelled message's files to go");
        // A server that dies mid-send: the message is carried as interrupted, never sent, and its files go with its
        // row.
        host.Provider.SendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Provider.Sends == 1, "the send to begin");
        // Files a create kept just before the server died, for a message it never made: removed at the next start.
        await host.Files.PutAsync("host:scheduled:never-made", [Bytes(5)]);
        await host.CrashAsync();
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the interrupted message to leave");
        await UntilAsync(async () => await HeldFilesAsync(host) == 0, "the files of an interrupted message and of one never made to go");
        Check(host.Provider.Sends == 1);
        Console.WriteLine("PASS Scheduled files: a message's files go with its row (cancelled, interrupted), and files kept for a message the server never made are removed at its next start");
    }

    private static async Task FilesReadAndEditByVersionAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-edit", Chat, Words, Start.AddHours(1), "quoted", "Quoted preview", Files: await PhotosAsync(host, 2)));
        // A client of 37 reads a file through media.read by its id, as it draws any attachment.
        using var current = new Device(host);
        await current.ReadyAsync();
        await Until(() => current.Sends.Find(created.Id!) is { Files.Count: 2 }, "the row with its files");
        var drawn = current.Sends.Find(created.Id!)!.Attachments[1];
        Check(drawn is { Type: "image", Name: "photo-1.jpg", Width: 40, Height: 30 } && drawn.Id == ScheduledFiles.IdOf(created.Id!, 1));
        var read = await MediaTransfer.ReadAsync(current.Client, drawn, inline: false, CancellationToken.None);
        Check(read.AsSpan().SequenceEqual(Bytes(1)), "a scheduled file read through media.read is not what was sent up");
        // A client of 36 cannot hold files: its edit is refused, and the message stays whole; its Send now would send
        // it all.
        using var older = new Device(host, ProtocolVersion.ScheduledFiles - 1);
        await older.ReadyAsync();
        var rev = (await host.RowAsync(created.Id!)).Rev;
        var refused = await older.Client.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledEdit, new(ProtocolClient.NewOperationId(), created.Id!, rev));
        Check(refused is { Status: ScheduledStatuses.Refused, Message: ScheduledClientLimits.FilesRefusal, Text: null }, refused.Message);
        Check((await host.RowsAsync()).Length == 1 && await HeldFilesAsync(host) == 1);
        // A client of 37 takes it back: the words, the reply and the files still to go, by place; the server keeps
        // nothing of it.
        var taken = await current.Client.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledEdit, new(ProtocolClient.NewOperationId(), created.Id!, rev));
        Check(taken is { Status: ScheduledStatuses.Done, Text: { Text: Words, ReplyToId: "quoted", Files: [{ Place: 0 }, { Place: 1, File.Name: "photo-1.jpg" }] } }, taken.Message);
        await UntilAsync(async () => await HeldFilesAsync(host) == 0, "the files of a message taken back to go");
        Check(await host.Scheduled.ReadFileAsync(created.Id!, 0) is null);
        Console.WriteLine("PASS Scheduled files: a client reads a scheduled file by its id through media.read; a client of 36's edit of a message with files is refused, and one of 37's hands back the words, reply and files by place");
    }
}
