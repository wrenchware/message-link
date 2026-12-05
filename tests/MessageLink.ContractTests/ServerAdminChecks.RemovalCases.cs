using MessageLink.Protocol;
using MessageLink.Server;

// One removal for both hosts (ServerAdmin), a row per service and host: what is removed, which account signs out, what
// the server is told to forget, and where Messenger's device is after. The PC keeps the device where it is, and the
// Linux image sets it aside; nothing else differs. Run from RunAsync.
internal static partial class ServerAdminChecks
{
    private sealed record RemovalCase(string Host, string Provider, string? Key, string Saved, string Outcome, string SignedOut, string Told, string Device);

    private const string Pc = "pc", Image = "image";

    // Saved: what the server holds before the removal (messenger, messenger-device, instagram, google, voice or none).
    // SignedOut: whose sign-out ran, the first account's always. Told: what the server is told to forget, by word and
    // key. Device: where Messenger's device folder is after (in_place, set_aside, or none when there was none).
    private static readonly RemovalCase[] RemovalCases =
    [
        new(Pc, ServerAccountProviders.GoogleMessages, null, "google", "removed", "google", "google-reset:", "none"),
        new(Image, ServerAccountProviders.GoogleMessages, null, "google", "removed", "google", "google-reset:", "none"),
        new(Pc, ServerAccountProviders.GoogleMessages, null, "none", "none", "", "", "none"),
        new(Image, ServerAccountProviders.GoogleMessages, null, "none", "none", "", "", "none"),
        new(Pc, ServerAccountProviders.Messenger, null, "messenger", "removed", "messenger", "messenger:", "in_place"),
        new(Image, ServerAccountProviders.Messenger, null, "messenger", "removed", "messenger", "messenger:", "set_aside"),
        // Signed out already, its device left behind: the PC keeps it for a later sign-in, the image still sets it aside.
        new(Pc, ServerAccountProviders.Messenger, null, "messenger-device", "none", "", "", "in_place"),
        new(Image, ServerAccountProviders.Messenger, null, "messenger-device", "removed", "messenger", "messenger:", "set_aside"),
        new(Pc, ServerAccountProviders.Messenger, null, "none", "none", "", "", "none"),
        new(Image, ServerAccountProviders.Messenger, null, "none", "none", "", "", "none"),
        new(Pc, ServerAccountProviders.Instagram, null, "instagram", "removed", "instagram", "instagram:", "none"),
        new(Image, ServerAccountProviders.Instagram, null, "instagram", "removed", "instagram", "instagram:", "none"),
        new(Pc, ServerAccountProviders.Instagram, null, "none", "none", "", "", "none"),
        new(Image, ServerAccountProviders.Instagram, null, "none", "none", "", "", "none"),
        // A Voice number's sign-out forgets what the server kept of it itself, so the server is told nothing.
        new(Pc, ServerAccountProviders.GoogleVoice, VoiceKey, "voice", "removed", "voice:" + VoiceKey, "", "none"),
        new(Image, ServerAccountProviders.GoogleVoice, VoiceKey, "voice", "removed", "voice:" + VoiceKey, "", "none"),
        new(Pc, ServerAccountProviders.GoogleVoice, VoiceKey, "none", "none", "", "", "none"),
        new(Image, ServerAccountProviders.GoogleVoice, VoiceKey, "none", "none", "", "", "none"),
        new(Pc, ServerAccountProviders.GoogleVoice, null, "voice", "refused:" + AccountRemoveWords.Unknown, "", "", "none"),
        new(Image, ServerAccountProviders.GoogleVoice, null, "voice", "refused:" + AccountRemoveWords.Unknown, "", "", "none"),
        new(Pc, "madeup", null, "messenger", "refused:" + AccountRemoveWords.Unknown, "", "", "in_place"),
        new(Image, "madeup", null, "messenger", "refused:" + AccountRemoveWords.Unknown, "", "", "in_place"),
    ];

    private static async Task RemovalCasesAsync()
    {
        foreach (var row in RemovalCases)
        {
            using var rig = new Rig();
            var signedOut = new List<string>();
            var flag = Path.Combine(rig.Keys, "encrypted.on");
            var device = row.Saved is "messenger" or "messenger-device" ? rig.Device(MessengerKey) : null;
            if (device is not null) File.WriteAllText(flag, "");
            rig.Messenger.Saved = row.Saved == "messenger";
            rig.Instagram.Saved = row.Saved == "instagram";
            rig.GooglePaired = row.Saved == "google";
            if (row.Saved == "voice") rig.Voice.Saved.Add(VoiceKey);
            // Messenger and Instagram sign out under their own lifecycle lock, the one the start's restore takes.
            rig.Messenger.OnSignOut = () => { Check(!rig.MessengerLogin.Wait(0), $"{row}: Messenger signed out outside its lock"); signedOut.Add("messenger"); return Task.CompletedTask; };
            var told = new List<string>();
            var admin = rig.With(parts => parts with
            {
                Host = row.Host == Pc ? ServerAdminHost.Windows(DateTimeOffset.UnixEpoch) : parts.Host with { SetAside = parts.Host.SetAside! with { EncryptedFlag = flag } },
                GoogleRemove = _ => { signedOut.Add("google"); rig.GooglePaired = false; return Task.FromResult("unpaired"); },
            });
            admin.Ended = (account, key) => told.Add(account + ":" + key);
            string outcome;
            try { outcome = (await admin.RemoveAccountAsync(row.Provider, row.Key)).Removed ? "removed" : "none"; }
            catch (InvalidOperationException refused) { outcome = "refused:" + refused.Message; }
            if (rig.Instagram.SignOuts > 0) signedOut.Add("instagram");
            signedOut.AddRange(rig.Voice.SignedOut.Select(key => "voice:" + key));
            var aside = Path.Combine(rig.Keys, "set-aside", $"{MessengerKey}-removed-{rig.Clock.Now.ToUnixTimeMilliseconds()}");
            var where = device is null ? "none" : Directory.Exists(device) && File.Exists(Path.Combine(device, "e2ee.db")) ? "in_place"
                : File.Exists(Path.Combine(aside, "e2ee.db")) && File.Exists(Path.Combine(aside, "encrypted.on")) && !File.Exists(flag) ? "set_aside" : "lost";
            var seen = row with { Outcome = outcome, SignedOut = string.Join(",", signedOut), Told = string.Join(",", told), Device = where };
            Check(seen == row, $"expected {row}, saw {seen}");
            Check(rig.MessengerLogin.CurrentCount == 1 && rig.InstagramLogin.CurrentCount == 1, $"{row}: a lifecycle lock was left held");
            Check(!rig.Lines.All.Any(line => line.Contains(MessengerKey, StringComparison.Ordinal) || line.Contains(VoiceKey, StringComparison.Ordinal)), $"{row}: a key reached the log");
        }
        Console.WriteLine("PASS Each service's removal is the same on the PC and the Linux image: the first account signs out under its lock, the server forgets what it kept, and only Messenger's device differs (kept in place, or set aside)");
    }
}
