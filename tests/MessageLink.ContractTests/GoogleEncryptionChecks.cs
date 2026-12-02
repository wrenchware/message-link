using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// Where a Google conversation's encryption comes from outside its loaded page: its type and send mode, which can rule
// it out, and the switch lines saved in the search archive. Plus what the lock itself rests on: the per-message mark.
internal static class GoogleEncryptionChecks
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        TextRoutes();
        await SavedSwitchesAsync();
        LockEvidence();
    }

    private static GoogleChat Rcs(string id = "g") => new(id, "Synthetic", [new("+15550000", "Me", true, "p0"), new("+15550001", "Ann", false, "p1")],
        "", Now, false, false, false, Transport: "RCS", OutgoingId: "p0", ExpectedTransport: "RCS");

    // A conversation Google keeps as SMS, or one set to send by SMS or MMS, is known not to be encrypting; an RCS one
    // is left to its switch lines.
    private static void TextRoutes()
    {
        Check(GoogleModels.Map(Rcs()).IsEncrypted is null);
        Check(GoogleModels.Map(Rcs() with { ExpectedTransport = null }).IsEncrypted is null);
        Check(GoogleModels.Map(Rcs() with { Transport = "SMS", ExpectedTransport = null }).IsEncrypted == false);
        Check(GoogleModels.Map(Rcs() with { ExpectedTransport = "SMS" }).IsEncrypted == false);
        Check(GoogleModels.Map(Rcs() with { ExpectedTransport = "SMS/MMS" }).IsEncrypted == false);
        // Neither a saved switch on nor a loaded one brings the lock back while it sends by text.
        var sms = GoogleModels.Map(Rcs() with { ExpectedTransport = "SMS" }) with { SavedSwitch = new(true, Now.AddDays(-2), Now) };
        var line = GoogleModels.Map(new GoogleMessage("s", "g", "p1", "Chats are now end-to-end encrypted", Now.AddDays(-1), "MESSAGE_STATUS_TOMBSTONE_PROTOCOL_SWITCH_RCS_TO_E2EE"), Rcs());
        var rcs = GoogleModels.Map(new GoogleMessage("m", "g", "p1", "Synthetic", Now, "INCOMING_COMPLETE", Transport: "RCS", Encrypted: true), Rcs());
        Check(line.EncryptionSwitch == true && rcs.Transport == "RCS" && rcs.IsEncrypted == true);
        Check(ConversationEncryption.Decide(sms, [line, rcs]) == new EncryptionDecision(false, EncryptionEvidence.Network));
        // The lock belongs to the message: one Google marked encrypted keeps it though the conversation now sends by
        // text, and an unmarked RCS message gets none in either conversation.
        var unmarked = rcs with { IsEncrypted = null };
        Check(ConversationEncryption.LockAllowed(rcs, sms with { IsEncrypted = false }) && !ConversationEncryption.LockAllowed(unmarked, sms with { IsEncrypted = false }));
        var open = GoogleModels.Map(Rcs());
        Check(ConversationEncryption.Decide(open, [line, rcs]) == new EncryptionDecision(true, EncryptionEvidence.Message));
        Check(ConversationEncryption.LockAllowed(rcs, open) && !ConversationEncryption.LockAllowed(unmarked, open with { IsEncrypted = true }));
        // The MLS line maps to no switch at all.
        Check(GoogleModels.Map(new GoogleMessage("mls", "g", "p1", "Synthetic", Now, "MESSAGE_STATUS_TOMBSTONE_MLS"), Rcs()).EncryptionSwitch is null);
        Console.WriteLine("PASS A Google conversation of type SMS, or set to send by SMS or MMS, is never encrypted whatever its switch lines say");
    }

    private static async Task SavedSwitchesAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-encryption-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "google-archive.db");
            var protector = new Protector();
            var archive = new GoogleArchive(new MessageArchive(path, protector));
            // Mid-load, a newer line the other way may still be on disk, so nothing is said until everything is read.
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loading = archive.LoadAsync("account", async () => { paused.TrySetResult(); await resume.Task; });
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            archive.RememberChats("account", [Rcs("on"), Rcs("mls"), Rcs("tie"), Rcs("live")]);
            archive.RememberMessages("account", [
                new("on-1", "on", "p1", "Synthetic", Now.AddDays(-9), "INCOMING_COMPLETE"),
                new("on-switch", "on", "p1", "Synthetic", Now.AddDays(-8), "TOMBSTONE_PROTOCOL_SWITCH_TO_ENCRYPTED_RCS"),
                new("on-head", "on", "p1", "Synthetic", Now.AddDays(-2), "INCOMING_COMPLETE"),
                new("mls-line", "mls", "p1", "Synthetic", Now.AddDays(-3), "MESSAGE_STATUS_TOMBSTONE_MLS"),
                new("tie-on", "tie", "p1", "Synthetic", Now.AddDays(-4), "MESSAGE_STATUS_TOMBSTONE_PROTOCOL_SWITCH_RCS_TO_E2EE"),
                new("tie-off", "tie", "p1", "Synthetic", Now.AddDays(-4), "MESSAGE_STATUS_TOMBSTONE_PROTOCOL_SWITCH_E2EE_TO_RCS"),
                new("live-switch", "live", "p1", "Synthetic", Now.AddDays(-1), "MESSAGE_STATUS_TOMBSTONE_PROTOCOL_SWITCH_TEXT_TO_E2EE")]);
            Check(archive.Switch("on") is null && !archive.IsLoaded);
            resume.SetResult();
            Check(await loading.WaitAsync(TimeSpan.FromSeconds(5)) && archive.IsLoaded);
            // Without a finished crawl, only the line itself is known.
            Check(archive.Switch("on") == new SavedEncryptionSwitch(true, Now.AddDays(-8)));
            // A finished crawl vouches for everything up to its boundary.
            archive.SetCrawlState("account", new("on", null, true, 3, 3, Now, NewestBoundary: "on-head"));
            Check(archive.Switch("on") == new SavedEncryptionSwitch(true, Now.AddDays(-8), Now.AddDays(-2)));
            // A boundary older than the line vouches for nothing past the line.
            archive.SetCrawlState("account", new("live", null, true, 1, 1, Now, NewestBoundary: "on-1"));
            Check(archive.Switch("live") == new SavedEncryptionSwitch(true, Now.AddDays(-1)));
            Check(archive.Switch("mls") is null && archive.Switch("nothing") is null);
            // Two lines at one moment that disagree leave it off.
            Check(archive.Switch("tie") == new SavedEncryptionSwitch(false, Now.AddDays(-4)));
            // A newer switch off replaces it; an older one does not.
            archive.RememberMessages("account", [new("on-off", "on", "p1", "Synthetic", Now.AddDays(-1), "MESSAGE_STATUS_TOMBSTONE_PROTOCOL_SWITCH_E2EE_TO_TEXT"),
                new("on-older", "on", "p1", "Synthetic", Now.AddDays(-20), "MESSAGE_STATUS_TOMBSTONE_PROTOCOL_SWITCH_TEXT_TO_E2EE")]);
            Check(archive.Switch("on") == new SavedEncryptionSwitch(false, Now.AddDays(-1)));
            await archive.FlushAsync();

            // Read back from disk, the same answers come from the saved messages alone.
            var reopened = new GoogleArchive(new MessageArchive(path, protector));
            Check(await reopened.LoadAsync("account"));
            Check(reopened.Switch("on") == new SavedEncryptionSwitch(false, Now.AddDays(-1)) && reopened.Switch("tie")?.Encrypted == false &&
                reopened.Switch("live") == new SavedEncryptionSwitch(true, Now.AddDays(-1)) && reopened.Switch("mls") is null);
            Console.WriteLine("PASS The search archive keeps each conversation's newest switch line, and how far its saved history runs without a gap");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    // What a Google conversation's lock rests on, end to end from the helper's records: the conversation's answer comes
    // from the rule named, and the newest message gets the lock only when Google marked it encrypted.
    private static void LockEvidence()
    {
        var chat = Rcs("lock");
        var saved = new SavedEncryptionSwitch(true, Now.AddDays(-3), Now.AddDays(-1));
        var older = new GoogleMessage("d0", "lock", "p1", "Synthetic", Now.AddDays(-2), "INCOMING_COMPLETE", Transport: "RCS");
        var rcs = new GoogleMessage("d1", "lock", "p1", "Synthetic", Now, "INCOMING_COMPLETE", Transport: "RCS");
        // Saved history says encrypted, but the newest message is not marked: the conversation's answer stands, the
        // lock does not.
        Check(Lock(chat, saved, older, rcs) == (new EncryptionDecision(true, EncryptionEvidence.SavedHistory), false));
        Check(Lock(chat, saved, older, rcs with { Encrypted = true }) == (new EncryptionDecision(true, EncryptionEvidence.Message), true));
        // Nothing loaded yet: the saved switch cannot be vouched for.
        Check(Lock(chat, saved) == (new EncryptionDecision(null, EncryptionEvidence.None), false));
        // Encrypted, but the newest message went by SMS.
        Check(Lock(chat, saved, older, rcs, rcs with { Id = "d2", At = Now.AddMinutes(1), Transport = "SMS" }) is ({ Encrypted: true }, false));
        // A conversation that sends by text rests on that, not on its lines; a loaded switch line is named as such.
        Check(Lock(chat with { ExpectedTransport = "SMS" }, saved, older, rcs) == (new EncryptionDecision(false, EncryptionEvidence.Network), false));
        Check(Lock(chat, null, new("d-line", "lock", "p1", "Synthetic", Now.AddDays(-5), "TOMBSTONE_PROTOCOL_SWITCH_TO_ENCRYPTED_RCS"), rcs) ==
            (new EncryptionDecision(true, EncryptionEvidence.SwitchLine), false));

        // Message details says each message's own encryption: marked, by text (never), or nothing when unmarked.
        var sent = new GoogleMessage("m1", "lock", "p0", "Synthetic words", Now, "OUTGOING_DELIVERED", Transport: "RCS");
        string? Encryption(GoogleMessage m) => MessageDetails.Create(GoogleModels.Map(m, chat), GoogleModels.Map(chat)).Fields.FirstOrDefault(d => d.Name == "Encryption")?.Value;
        Check(Encryption(sent with { Encrypted = true }) == "End-to-end encrypted" && Encryption(sent) is null &&
            Encryption(sent with { Transport = "SMS", Encrypted = false }) == "Not end-to-end encrypted");
        Console.WriteLine("PASS A Google conversation's lock rests on the rule named, and only a message Google marked encrypted carries it");
    }

    // As the conversation view decides it: the lock goes under the newest message that shows.
    private static (EncryptionDecision Decision, bool Locked) Lock(GoogleChat chat, SavedEncryptionSwitch? saved, params GoogleMessage[] loaded)
    {
        var summary = GoogleModels.Map(chat) with { SavedSwitch = saved };
        var mapped = loaded.Select(m => GoogleModels.Map(m, chat)).ToArray();
        var decision = ConversationEncryption.Decide(summary, mapped);
        var newest = mapped.Where(m => !m.IsHidden && !m.IsDeleted && m.Type != "system").MaxBy(m => m.Timestamp);
        return (decision, newest is not null && ConversationEncryption.LockAllowed(newest, summary with { IsEncrypted = decision.Encrypted }));
    }

    private static void Check(bool value) { if (!value) throw new Exception("Google encryption assertion failed"); }

    private sealed class Protector : IStateProtector
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            var output = new byte[value.Length + 28]; RandomNumberGenerator.Fill(output.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16); aes.Encrypt(output.AsSpan(0, 12), value, output.AsSpan(28), output.AsSpan(12, 16)); return Task.FromResult(output);
        }
        public Task<byte[]> UnprotectAsync(byte[] value)
        {
            var output = new byte[value.Length - 28]; using var aes = new AesGcm(key, 16);
            aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), output); return Task.FromResult(output);
        }
    }
}
