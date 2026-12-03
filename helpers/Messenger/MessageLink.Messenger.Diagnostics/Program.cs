using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.WindowsPlatform;
using MessageLink.GoogleMessages.Spike; // PairingClipboard and the helper transport
using MessageLink.Messenger.Spike;

// Messenger connection spike: proves login, the event socket and session reuse without printing account content.
// --mutate, --delete-chat and --test-receipt act only on an explicitly designated test conversation.
// --observe-receipts receives encrypted events with existing-device/no-registration guards and no read markers.
if (args.Length is < 2 or > 4 || args[0] is not ("--check" or "--login" or "--listen" or "--history" or "--media-check" or "--observe-receipts" or "--test-receipt" or "--mutate" or "--delete-chat"))
{
    Console.WriteLine("Usage: --check|--login|--listen|--history|--observe-receipts <absolute helper executable path> [seconds]. Login must be performed interactively; never pass cookies as arguments.");
    Console.WriteLine("       --media-check <absolute helper executable path> <six-character media diagnostic tag> downloads one ordinary attachment and reports byte counts; no messages or read markers are sent.");
    Console.WriteLine("       --mutate <absolute helper executable path> <exact test conversation title> [six-character tag] sends, edits and takes back one marker message. Without the tag it only prints the tag of the conversation with that exact title.");
    return 2;
}
if (args[0] == "--test-receipt" && (args.Length != 4 || args[3] is not ("single" or "device" or "batch" or "thread" or "app")) ||
    args[0] is not ("--test-receipt" or "--mutate" or "--delete-chat") && args.Length > 3)
{
    Console.WriteLine("Usage: --test-receipt <helper> <exact designated test conversation name> single|device|batch|thread|app. Sends one read-receipt attempt; requires explicit test authorization.");
    return 2;
}
if (args[0] is "--mutate" or "--delete-chat" && (args.Length is not (3 or 4) ||
    args.Length == 4 && !System.Text.RegularExpressions.Regex.IsMatch(args[3], "^[0-9a-f]{6}$")))
{
    Console.WriteLine($"{args[0]} needs the exact title of the conversation the user has designated for testing, then its six-character tag.");
    return 2;
}
var testTag = args[0] is "--mutate" or "--delete-chat" && args.Length == 4 ? args[3] : null;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
if (args[0] == "--media-check")
{
    if (args.Length != 3 || !System.Text.RegularExpressions.Regex.IsMatch(args[2], "^[0-9a-f]{6}$"))
    {
        Console.WriteLine("Usage: --media-check <helper> <six-character media diagnostic tag>. Downloads one ordinary attachment; reports counts only.");
        return 2;
    }
    if (new[] { "MessageLink", "Messages", "MessageLinkServer", "MessagesServer", "messenger-helper" }.Any(name => System.Diagnostics.Process.GetProcessesByName(name).Length > 0))
    {
        Console.WriteLine("Close Message Link completely before checking its ordinary attachment.");
        return 2;
    }
    Environment.SetEnvironmentVariable("MESSAGELINK_MESSENGER_MEDIA_CHECK", "1");
}
if (args[0] is "--observe-receipts" or "--test-receipt")
{
    // The program is MessageLink.exe, or Messages.exe in an install under the earlier name; either may be the one running.
    if (System.Diagnostics.Process.GetProcessesByName("MessageLink").Length + System.Diagnostics.Process.GetProcessesByName("Messages").Length > 0)
    {
        Console.WriteLine("Close Message Link completely before observing its existing encrypted device.");
        return 2;
    }
    Environment.SetEnvironmentVariable("MESSAGELINK_MESSENGER_OBSERVE_RECEIPTS", "1");
    Environment.SetEnvironmentVariable("MESSAGELINK_MESSENGER_TEST_RECEIPT", args[0] == "--test-receipt" ? "1" : null);
}
Console.CancelKeyPress += (_, e) => { e.Cancel = true; deadline.Cancel(); };
// The app's data folder as the app would choose it (AppPaths). The helper is told the same folder, or it would keep its
// history and log somewhere else (HelperConnection.DataRoot).
HelperConnection.DataRoot = AppPaths.DataRoot;
var folder = AppPaths.Combine("MessengerSpike");
var sessionPath = Path.Combine(folder, "session.protected");
var protector = new WindowsStateProtector();
async Task SaveAsync(JsonElement session)
{
    var plain = Encoding.UTF8.GetBytes(session.GetRawText());
    try
    {
        var encrypted = await protector.ProtectAsync(plain);
        Directory.CreateDirectory(folder);
        var temporary = sessionPath + ".tmp";
        await File.WriteAllBytesAsync(temporary, encrypted);
        File.Move(temporary, sessionPath, true);
    }
    finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
}
static void PrintCounts(JsonElement counts)
{
    // Counts only; the helper never returns names or message text.
    Console.WriteLine($"Conversations: {counts.GetProperty("threads").GetInt32()}, message rows: {counts.GetProperty("messages").GetInt32()}, contact rows: {counts.GetProperty("contacts").GetInt32()}.");
}
try
{
    await using var helper = new HelperConnection(args[1]);
    var hello = await helper.CallAsync("hello", null, deadline.Token);
    if (hello.GetProperty("protocol").GetInt32() != 4) throw new InvalidOperationException("Unsupported helper protocol.");
    Console.WriteLine($"Messenger helper connected: protocol 4; {hello.GetProperty("library").GetString()}." +
        (args[0] == "--mutate" ? " --mutate sends one marker message into the named conversation and takes it back." : " This diagnostic never sends messages."));
    if (args[0] == "--check")
    {
        try { await helper.CallAsync("session", null, deadline.Token); throw new IOException("Authentication guard failed."); }
        catch (InvalidOperationException ex) when (ex.Message == "login_required") { Console.WriteLine("Authentication guard passed. No Facebook connection attempted."); }
        var synthetic = Encoding.UTF8.GetBytes("synthetic-session-check");
        var protectedBytes = await protector.ProtectAsync(synthetic);
        var restored = await protector.UnprotectAsync(protectedBytes);
        if (!restored.SequenceEqual(synthetic) || protectedBytes.SequenceEqual(synthetic)) throw new IOException("Protection check failed.");
        Console.WriteLine("Windows user-bound protection round-trip passed.");
        return 0;
    }
    var events = new Dictionary<string, int>(StringComparer.Ordinal);
    helper.Received += (kind, _) => { lock (events) events[kind] = events.GetValueOrDefault(kind) + 1; };
    Dictionary<string, string> cookies;
    // These modes reuse the app's session internally and never write that session file.
    // Only explicitly selected test modes perform user-visible actions.
    if (args[0] is "--history" or "--media-check" or "--observe-receipts" or "--test-receipt" or "--mutate" or "--delete-chat")
    {
        var appSession = AppPaths.Combine("Messenger", "session.protected");
        if (!File.Exists(appSession)) throw new InvalidOperationException("No saved Messenger session. Connect Messenger in the app first.");
        var stored = await protector.UnprotectAsync(await File.ReadAllBytesAsync(appSession));
        Dictionary<string, string> saved;
        try
        {
            using var document = JsonDocument.Parse(stored);
            saved = document.RootElement.GetProperty("cookies").Deserialize<Dictionary<string, string>>()
                ?? throw new InvalidOperationException("Saved session is unreadable.");
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(stored); }
        await helper.CallAsync("login", new { cookies = saved, platform = "facebook" }, deadline.Token);
        await helper.CallAsync("connect", null, deadline.Token);
        if (args[0] == "--media-check")
        {
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            ready.CancelAfter(TimeSpan.FromSeconds(15));
            bool Synced() { lock (events) return events.GetValueOrDefault("connected") > 0; }
            while (!Synced())
                await Task.Delay(100, ready.Token);
            try
            {
                var result = await helper.CallAsync("probe.media", new { tag = args[2] }, deadline.Token);
                Console.WriteLine($"Media fetched: total={result.GetProperty("total").GetInt32()} first_chunk={result.GetProperty("chunk").GetInt32()}.");
                return 0;
            }
            catch (InvalidOperationException failure)
            {
                Console.WriteLine($"Media refused: {failure.Message}");
                return 1;
            }
            finally { await helper.CallAsync("disconnect", null, deadline.Token); }
        }
        if (args[0] == "--test-receipt")
        {
            await helper.CallAsync("ui.encrypted", null, deadline.Token);
            Console.WriteLine("Test receipt mode: one fresh incoming message in the exactly named encrypted DM. No message sends, typing, registration or session writes. Other conversations cannot be marked read.");
            using var testDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            testDeadline.CancelAfter(TimeSpan.FromMinutes(4));
            while (true)
            {
                var result = await helper.CallAsync("probe.receipt", new { name = args[2], mode = args[3] }, testDeadline.Token);
                var state = result.GetProperty("state").GetString();
                if (state == "armed") Console.WriteLine($"Ready: chat={result.GetProperty("chat").GetString()}, mode={args[3]}. Send one fresh message from the test account; leave the phone outside the chat.");
                if (state == "written")
                {
                    Console.WriteLine($"Receipt written once: chat={result.GetProperty("chat").GetString()}, message={result.GetProperty("message").GetString()}, mode={args[3]}. Recipient-side Seen must be checked separately.");
                    await Task.Delay(TimeSpan.FromSeconds(10), testDeadline.Token);
                    await helper.CallAsync("disconnect", null, deadline.Token);
                    Console.WriteLine("Test complete; no session file written.");
                    return 0;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), testDeadline.Token);
            }
        }
        if (args[0] == "--observe-receipts")
        {
            await helper.CallAsync("ui.encrypted", null, deadline.Token);
            var observeSeconds = args.Length == 3 && int.TryParse(args[2], out var requestedSeconds) ? Math.Clamp(requestedSeconds, 10, 300) : 120;
            Console.WriteLine($"Observing the existing encrypted device for {observeSeconds}s. No messages, typing, read markers, presence updates or registration requests will be sent. Normal protocol acknowledgements and message archival remain enabled.");
            await Task.Delay(TimeSpan.FromSeconds(observeSeconds), deadline.Token);
            await helper.CallAsync("disconnect", null, deadline.Token);
            Console.WriteLine("Observation complete; no session file written.");
            return 0;
        }
        var settle = args[0] is not ("--mutate" or "--delete-chat") && args.Length == 3 && int.TryParse(args[2], out var wait) ? Math.Clamp(wait, 5, 120) : args[0] is "--mutate" or "--delete-chat" ? 25 : 20;
        Console.WriteLine($"Connected. Letting the first sync land for {settle}s…");
        await Task.Delay(TimeSpan.FromSeconds(settle), deadline.Token);
        if (args[0] == "--delete-chat")
        {
            var deleted = await MessageLink.Messenger.Spike.ChatDeletion.RunAsync(helper, args[2], testTag, deadline.Token);
            await helper.CallAsync("disconnect", null, deadline.Token);
            return deleted;
        }
        if (args[0] == "--mutate")
        {
            // The designated test conversation is end-to-end encrypted, so that connection has to be up or nothing can
            // be changed in it. This reuses the device the app already registered — it never registers another, which
            // would add a device to the account.
            try { await helper.CallAsync("ui.encrypted", null, deadline.Token); }
            catch (InvalidOperationException failure) { Console.WriteLine($"Encrypted connection unavailable: {failure.Message}"); }
            await Task.Delay(TimeSpan.FromSeconds(10), deadline.Token);
            var outcome = await MessageLink.Messenger.Spike.Mutations.RunAsync(helper, args[2], testTag, deadline.Token);
            await helper.CallAsync("disconnect", null, deadline.Token);
            return outcome;
        }
        var list = await helper.CallAsync("ui.chats", new { count = 200 }, deadline.Token);
        var conversations = list.EnumerateArray().Select(chat => chat.GetProperty("id").GetString()!).ToArray();
        Console.WriteLine($"{conversations.Length} conversations.");
        // Where a conversation's picture would come from: its own, or its participants'. Counts only.
        var noFace = 0;
        foreach (var chat in list.EnumerateArray())
        {
            var ownPicture = chat.TryGetProperty("avatarUrl", out var avatar) && !string.IsNullOrEmpty(avatar.GetString());
            var people = chat.TryGetProperty("participants", out var participants) && participants.ValueKind == JsonValueKind.Array
                ? participants.EnumerateArray().ToArray() : [];
            var others = people.Where(person => !(person.TryGetProperty("self", out var self) && self.GetBoolean())).ToArray();
            var faces = others.Count(person => person.TryGetProperty("avatarUrl", out var url) && !string.IsNullOrEmpty(url.GetString()));
            if (!ownPicture && faces == 0) noFace++;
        }
        Console.WriteLine($"{noFace} of them have no picture of their own and no participant picture.");
        // And whether those pictures actually fetch: the app asks for them exactly this way.
        var fetched = 0; var refused = 0;
        foreach (var chat in list.EnumerateArray().Take(12))
        {
            var id = chat.TryGetProperty("avatarUrl", out var own) && !string.IsNullOrEmpty(own.GetString()) ? own.GetString()! : null;
            if (id is null && chat.TryGetProperty("participants", out var people) && people.ValueKind == JsonValueKind.Array)
                id = people.EnumerateArray()
                    .Where(person => !(person.TryGetProperty("self", out var self) && self.GetBoolean()))
                    .Select(person => person.TryGetProperty("avatarUrl", out var url) ? url.GetString() : null)
                    .FirstOrDefault(url => !string.IsNullOrEmpty(url));
            if (id is null) continue;
            try
            {
                var media = await helper.CallAsync("ui.mediaRead", new { id, offset = 0 }, deadline.Token);
                var total = media.GetProperty("total").GetInt32();
                if (total > 0) fetched++; else refused++;
            }
            catch (InvalidOperationException reason) { refused++; Console.WriteLine($"  picture refused: {reason.Message}"); }
        }
        Console.WriteLine($"pictures: {fetched} fetched, {refused} refused.");
        var empty = 0;
        // Identities are hashed the same way the helper's log hashes them, so a conversation can be followed there.
        static string Tag(string id) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes("messenger-helper:" + id)).AsSpan(0, 3)).ToLowerInvariant();
        foreach (var id in conversations.Take(12))
        {
            var page = await helper.CallAsync("ui.messages", new { chatId = id, count = 25, before = "" }, deadline.Token);
            var got = page.ValueKind == JsonValueKind.Array ? page.GetArrayLength() : 0;
            if (got == 0) empty++;
            // How many of them would draw something: text length and attachment count, never the content itself.
            var withText = 0; var withMedia = 0; var outgoing = 0; var withReaders = 0; var readers = 0;
            if (got > 0)
                foreach (var message in page.EnumerateArray())
                {
                    if (message.TryGetProperty("text", out var text) && !string.IsNullOrEmpty(text.GetString())) withText++;
                    if (message.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Array && media.GetArrayLength() > 0) withMedia++;
                    if (message.TryGetProperty("outgoing", out var own) && own.GetBoolean()) outgoing++;
                    // How many people have read each message, never who: this is what draws the reader faces.
                    if (message.TryGetProperty("seenBy", out var seen) && seen.ValueKind == JsonValueKind.Array && seen.GetArrayLength() > 0)
                    { withReaders++; readers = Math.Max(readers, seen.GetArrayLength()); }
                }
            Console.WriteLine($"  chat={Tag(id)} messages={got} withText={withText} withMedia={withMedia} outgoing={outgoing} withReaders={withReaders} mostReaders={readers}");
        }
        Console.WriteLine($"{empty} of the first 12 have no history.");
        // Read receipts arrive well after the first sync — often a minute or two later — so the same conversations are
        // asked again at the end. Reading them once up front says nothing about whether anyone has read them.
        Console.WriteLine("Waiting for read receipts to land…");
        await Task.Delay(TimeSpan.FromSeconds(settle), deadline.Token);
        var groups = 0; var groupsWithReaders = 0;
        foreach (var chat in list.EnumerateArray().Take(40))
        {
            if (!(chat.TryGetProperty("group", out var isGroup) && isGroup.GetBoolean())) continue;
            groups++;
            var chatId = chat.GetProperty("id").GetString()!;
            var page = await helper.CallAsync("ui.messages", new { chatId, count = 25, before = "" }, deadline.Token);
            if (page.ValueKind != JsonValueKind.Array) continue;
            var withReaders = 0; var most = 0;
            var rows = page.EnumerateArray().ToArray();
            // How many faces the conversation would actually draw. A reader belongs on the last message they have read
            // that the one after it has not been read by, and never on a message they sent themselves — so this counts
            // the same thing the row does, straight from the helper's own answer.
            var faces = 0;
            for (var r = 0; r < rows.Length; r++)
            {
                var seenHere = rows[r].TryGetProperty("seenBy", out var seen) && seen.ValueKind == JsonValueKind.Array
                    ? seen.EnumerateArray().Select(v => v.GetString()!).ToArray() : [];
                if (seenHere.Length > 0) { withReaders++; most = Math.Max(most, seenHere.Length); }
                var later = r + 1 < rows.Length && rows[r + 1].TryGetProperty("seenBy", out var nextSeen) && nextSeen.ValueKind == JsonValueKind.Array
                    ? nextSeen.EnumerateArray().Select(v => v.GetString()!).ToHashSet() : [];
                var sender = rows[r].TryGetProperty("sender", out var who) ? who.GetString() : null;
                faces += seenHere.Count(person => person != sender && (r + 1 >= rows.Length || !later.Contains(person)));
            }
            if (withReaders > 0) groupsWithReaders++;
            var encrypted = chat.TryGetProperty("encrypted", out var secure) && secure.GetBoolean();
            Console.WriteLine($"  group={Tag(chatId)} encrypted={encrypted} messages={rows.Length} withReaders={withReaders} mostReaders={most} facesToDraw={faces}");
        }
        Console.WriteLine($"{groupsWithReaders} of {groups} groups report anyone having read them.");
        await helper.CallAsync("disconnect", null, deadline.Token);
        return 0;
    }
    if (args[0] == "--login")
    {
        if (Console.IsInputRedirected) throw new InvalidOperationException("Login requires an interactive local console.");
        if (File.Exists(sessionPath)) throw new InvalidOperationException("A spike session already exists; use --listen. Delete it deliberately to log in again.");
        Console.WriteLine("This connects to Facebook as an unofficial client, which Meta's terms do not allow. Your account may be asked to re-verify. Prefer a secondary account.");
        Console.WriteLine("1. In a private browser window, sign in at https://www.facebook.com/");
        Console.WriteLine("2. Open DevTools > Network, reload, pick any facebook.com request and Copy as cURL (bash). Do not execute it or paste it into chat.");
        Console.WriteLine("3. Return here and press L to read that copied text privately. Escape cancels. No Facebook request begins until then.");
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Escape) return 2;
            if (key.Key != ConsoleKey.L) continue;
            try { cookies = MessengerCookies.Parse(PairingClipboard.ReadText()); break; }
            catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); Console.WriteLine("Copy again and press L to retry, or Escape to cancel."); }
        }
        Console.WriteLine("Login input accepted. Loading the inbox…");
    }
    else
    {
        if (!File.Exists(sessionPath)) throw new InvalidOperationException("No saved spike session. Run --login first.");
        var decrypted = await protector.UnprotectAsync(await File.ReadAllBytesAsync(sessionPath));
        try
        {
            using var saved = JsonDocument.Parse(decrypted);
            cookies = saved.RootElement.GetProperty("cookies").Deserialize<Dictionary<string, string>>() ?? throw new InvalidOperationException("Saved session is unreadable.");
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(decrypted); }
        Console.WriteLine("Saved session loaded. Reusing it without a new login…");
    }
    var login = await helper.CallAsync("login", new { cookies, platform = "facebook" }, deadline.Token);
    Console.WriteLine("Login accepted by Facebook.");
    PrintCounts(login.GetProperty("counts"));
    await SaveAsync(await helper.CallAsync("session", null, deadline.Token));
    Console.WriteLine("Session saved with Windows user protection.");
    if (args[0] == "--login") { Console.WriteLine("Run --listen next to test the live socket."); return 0; }
    var seconds = args.Length == 3 && int.TryParse(args[2], out var requested) ? Math.Clamp(requested, 5, 300) : 60;
    await helper.CallAsync("connect", null, deadline.Token);
    Console.WriteLine($"Socket connected. Listening for {seconds} seconds; nothing is sent.");
    await Task.Delay(TimeSpan.FromSeconds(seconds), deadline.Token);
    var totals = await helper.CallAsync("counts", null, deadline.Token);
    PrintCounts(totals.GetProperty("totals"));
    lock (events) Console.WriteLine("Events: " + (events.Count == 0 ? "none" : string.Join(", ", events.Select(pair => $"{pair.Key}={pair.Value}"))));
    await helper.CallAsync("disconnect", null, deadline.Token);
    await SaveAsync(await helper.CallAsync("session", null, deadline.Token));
    Console.WriteLine("Disconnected; refreshed session saved.");
    return 0;
}
catch (OperationCanceledException) { Console.WriteLine("Stopped or timed out."); return 2; }
catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); return 1; }
catch (Exception) { Console.WriteLine("Spike failed; private error details omitted."); return 1; }
