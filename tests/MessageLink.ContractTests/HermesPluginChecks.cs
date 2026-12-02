using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageLink.Server.Network;
using Answer = HermesReportScriptChecks.Answer;
using Door = HermesReportScriptChecks.Door;
using Seen = HermesReportScriptChecks.Seen;

// The Hermes delivery plugin (integrations/hermes-messagelink: plugin.yaml, __init__.py, adapter.py over the shared
// mlreport_client.py), run with the real CPython the way Hermes loads
// it, against a stand-in for the Hermes gateway modules it imports (HermesPlugin/gateway, beside the driver that loads
// it), so no Hermes is needed. The stand-in records what register(ctx) passes and holds the profile's settings in its
// scoped-secret store; the child's own environment carries decoy MESSAGELINK_* values pointing at a door of their own,
// which must never be reached. Each scenario has its own loopback TLS door; each child has 3 s and is killed and reaped
// past it. The page's downloads are checked against the repository's files byte for byte. Without Python the plugin
// scenarios are a SKIP, which MESSAGELINK_REQUIRE_PYTHON=1 (the release path) turns into a failure.
internal static class HermesPluginChecks
{
    private const string Folder = "integrations/hermes-messagelink";
    private const string StandIn = "tests/MessageLink.ContractTests/HermesPlugin";
    private const string CodeEnv = "MESSAGELINK_CODE", HomeEnv = "MESSAGELINK_HOME_CHANNEL";

    public static async Task RunAsync()
    {
        var root = HermesReportScriptChecks.RepositoryRoot();
        Sources(root);
        await DownloadsAsync(root);
        var python = HermesReportScriptChecks.FindPython(root);
        if (python is null)
        {
            if (Environment.GetEnvironmentVariable("MESSAGELINK_REQUIRE_PYTHON") == "1")
                throw new Exception("Python is required (MESSAGELINK_REQUIRE_PYTHON=1) and none is under .local\\toolchains\\python");
            Console.WriteLine("SKIP The Hermes plugin against a stand-in Hermes and a loopback server (no Python under .local\\toolchains\\python)");
            return;
        }
        // The stand-in and its driver run from a temporary copy, so nothing is written beside the repository's files.
        var work = Path.Combine(Path.GetTempPath(), "messages-hermesplugin-" + Guid.NewGuid().ToString("N")[..12]);
        CopyFolder(Path.Combine(root, StandIn), work);
        try
        {
            var rig = new Rig(python, Path.Combine(root, Folder), work);
            using var certificate = HermesReportScriptChecks.Certificate("report-door");
            using var other = HermesReportScriptChecks.Certificate("someone-else");
            var pin = Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));
            var otherPin = Convert.ToHexStringLower(other.GetCertHash(HashAlgorithmName.SHA256));
            await RegistersAsync(rig, certificate, pin);
            await DeliversAsync(rig, certificate, pin);
            await WrongPinAsync(rig, certificate, pin, otherPin);
            await ConnectsAsync(rig, certificate, pin, otherPin);
            await RateLimitedAsync(rig, certificate, pin);
            await ScheduledAsync(rig, certificate, pin);
            await WholeMessageAsync(rig, certificate, pin);
            await ResendingCallersAsync(rig, certificate, pin);
            var media = Directory.CreateDirectory(Path.Combine(work, "media")).FullName;
            await NativeFilesAsync(rig, certificate, pin, media);
            await StandaloneFilesAsync(rig, certificate, pin, media);
            await FilesThroughHermesAsync(rig, certificate, pin, media);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesPluginChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string Code(Door door, string pin) => HermesReportScriptChecks.Code(door.Url, pin);

    private static readonly Answer Delivered = new(202, """{"id":"m-1","status":"delivered"}""");

    // A door that passes /v1/reports/check and delivers reports, as a working server does.
    private static Door Working(X509Certificate2 certificate, Answer? report = null) =>
        new(certificate, seen => seen.Path == "/v1/reports/check" ? new Answer(204, "") : report ?? Delivered);

    // A working door whose reports get these answers in turn, the last one from then on. Status 0 is an answer lost.
    private static Door Answers(X509Certificate2 certificate, params Answer[] reports)
    {
        var count = 0;
        return new(certificate, seen => seen.Path == "/v1/reports/check" ? new Answer(204, "")
            : reports[Math.Min(Interlocked.Increment(ref count), reports.Length) - 1]);
    }

    private static readonly Answer Lost = new(0, ""), NotReady = new(503, "");

    // Words of five characters and a space, cut to a length.
    private static string Words(int length) =>
        string.Join(' ', Enumerable.Range(0, length / 6 + 1).Select(i => $"w{i % 10000:0000}"))[..length].TrimEnd();

    private static string[] Posts(Door door) => door.Seen.Where(request => request.Method == "POST").Select(request => request.Body).ToArray();

    private static string[] Strings(JsonNode? node) => node!.AsArray().Select(item => item!.ToString()).ToArray();

    // ---- The files ----

    // The plugin reads its settings only through Hermes's scoped reader; nothing in what it imports reads the process
    // environment (ml-report, the script, is the one file that does, for MESSAGELINK_CODE).
    private static void Sources(string root)
    {
        foreach (var name in new[] { "__init__.py", "adapter.py", "mlreport_client.py" })
        {
            var text = File.ReadAllText(Path.Combine(root, Folder, name));
            Check(!text.Contains("getenv", StringComparison.Ordinal) && !text.Contains("os.environ", StringComparison.Ordinal) && !text.Contains("import os", StringComparison.Ordinal),
                name + " reads the process environment");
        }
        var adapter = File.ReadAllText(Path.Combine(root, Folder, "adapter.py"));
        Check(adapter.Contains("from . import mlreport_client", StringComparison.Ordinal), "the plugin imports the shared module from its own folder");
        Check(!adapter.Contains("Idempotency-Key", StringComparison.Ordinal) && !adapter.Contains("hashlib", StringComparison.Ordinal) && !adapter.Contains("key=", StringComparison.Ordinal),
            "the plugin makes an idempotency key");
        var manifest = File.ReadAllText(Path.Combine(root, Folder, "plugin.yaml"));
        Check(manifest.StartsWith("name: messagelink\n", StringComparison.Ordinal) && manifest.Contains("\nkind: platform\n", StringComparison.Ordinal), "the manifest's name and kind");
        // Everything the package imports goes in its zip, and nothing of the self-test does.
        Check(new[] { "plugin.yaml", "__init__.py", "adapter.py", "mlreport_client.py", "LICENSE" }.All(ServerPage.PluginFiles.Contains), "the plugin zip's file list");
        Check(!ServerPage.PluginFiles.Concat(ServerPage.ReportScriptFiles).Any(name => name.Contains("test", StringComparison.OrdinalIgnoreCase)), "a self-test in a zip");
        Console.WriteLine("PASS Hermes plugin files: settings only through Hermes's scoped reader, the shared module from its own folder, no idempotency key made, manifest messagelink of kind platform");
    }

    // The page's two downloads hold exactly the repository's files: the plugin in messagelink/, the scripts at the top.
    private static async Task DownloadsAsync(string root)
    {
        await using var rig = await HermesReportChecks.Rig.StartAsync();
        await using var door = await HermesReportChecks.Door.StartAsync(rig, page: true);
        door.PageClock.Now += PairingCodes.LongestWait;
        var (signed, _) = await HermesReportChecks.PostFormAsync(door, "/login", new() { ["password"] = HermesReportChecks.Password }, null);
        var cookie = HermesReportChecks.CookieOf(signed) ?? throw new Exception("No cookie: " + signed.StatusCode);

        async Task Same(string path, string[] names, string folder)
        {
            var (response, _) = await HermesReportChecks.GetAsync(door, path, cookie);
            Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "application/zip", path + ": " + response.StatusCode);
            using var archive = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
            Check(archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).SequenceEqual(names.Select(name => folder + name).Order(StringComparer.Ordinal)), path + "'s files");
            foreach (var entry in archive.Entries)
            {
                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                Check(copy.ToArray().AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(root, Folder, entry.FullName[folder.Length..]))), path + ": " + entry.FullName + " differs from the repository's");
            }
        }
        await Same(ServerPage.PluginPath, ServerPage.PluginFiles, "messagelink/");
        await Same(ServerPage.ReportScriptPath, ServerPage.ReportScriptFiles, "");

        var (signedOut, signedOutBody) = await HermesReportChecks.GetAsync(door, ServerPage.PluginPath, null);
        Check(signedOut.StatusCode != HttpStatusCode.OK && !signedOutBody.StartsWith("PK", StringComparison.Ordinal), "the plugin without a sign-in: " + signedOut.StatusCode);
        var (posted, _) = await HermesReportChecks.PostFormAsync(door, ServerPage.PluginPath, new() { ["x"] = "y" }, cookie);
        Check(posted.StatusCode == HttpStatusCode.MethodNotAllowed, "the plugin by POST: " + posted.StatusCode);
        Console.WriteLine("PASS Hermes plugin download: /hermes/plugin.zip (messagelink/) and /hermes/ml-report.zip hold the repository's files byte for byte, signed in and by GET only");
    }

    // ---- The scenarios ----

    private static async Task RegistersAsync(Rig rig, X509Certificate2 certificate, string pin)
    {
        await using var decoy = new Door(certificate, Delivered);
        var secrets = new JsonObject { [CodeEnv] = HermesReportScriptChecks.Code("https://127.0.0.1:1/v1/reports", pin) };
        var runs = await Task.WhenAll(
            rig.RunAsync("register", secrets, null, decoy, pin),
            rig.RunAsync("register", secrets, new JsonObject { ["old_core"] = true }, decoy, pin));
        var (now, old) = (runs[0]["kwargs"]!.AsObject(), runs[1]["kwargs"]!.AsObject());
        string? Value(JsonObject kwargs, string key) => kwargs[key]?.ToString();
        Check(Value(now, "name") == "messagelink" && Value(now, "label") == "Message Link", "name and label");
        // No length: Hermes would split before calling the plugin, one call per piece, past the plugin's five-report
        // cap.
        Check(Value(now, "cron_deliver_env_var") == HomeEnv && Value(now, "max_message_length") == "0", "cron variable and length");
        // Sends with files go to the out-of-process sender: Hermes's generic route is text only and refuses a send of
        // files alone.
        Check(now["standalone_send"]?["media"]?.GetValue<bool>() == true && now["standalone_send"]?["all_sends"]?.GetValue<bool>() == false, "the media policy: " + now.ToJsonString());
        Check(Value(now, "standalone_sender_fn") == "async" && new[] { "adapter_factory", "check_fn", "validate_config", "env_enablement_fn", "is_connected" }.All(key => Value(now, key) == "callable"),
            "the callables: " + now.ToJsonString());
        // Send only: nothing that lets someone talk to the agent through this platform.
        Check(!now.ContainsKey("allowed_users_env") && !now.ContainsKey("allow_all_env") && !now.ContainsKey("platform_hint") && Value(now, "allow_update_command") == "false", "inbound settings");
        // An older core gets only the fields it has, and still loads.
        Check(Value(old, "name") == "messagelink" && Value(old, "max_message_length") == "0"
            && !old.ContainsKey("standalone_sender_fn") && !old.ContainsKey("standalone_send") && !old.ContainsKey("env_enablement_fn") && !old.ContainsKey("cron_deliver_env_var") && !old.ContainsKey("is_connected"), "an older core: " + old.ToJsonString());
        Check(runs.All(run => run["scoped_reads"]!.AsArray().Count == 0), "settings read while registering");
        await decoy.SettledAsync();
        Check(decoy.Accepted == 0, "the decoy was reached");
        Console.WriteLine("PASS Hermes plugin registers messagelink (Message Link): cron variable MESSAGELINK_HOME_CHANNEL, no length for Hermes to split at, an async out-of-process sender, env enablement; no inbound settings; an older core gets only the fields it knows");
    }

    private static async Task DeliversAsync(Rig rig, X509Certificate2 certificate, string pin)
    {
        await using var door = new Door(certificate, Delivered);
        await using var decoy = new Door(certificate, Delivered);
        const string text = "Backup finished.\nAll 3 files, ünïcode ✓";
        var delivered = rig.RunAsync("standalone", new JsonObject { [CodeEnv] = Code(door, pin), [HomeEnv] = "home" }, new JsonObject { ["text"] = text }, decoy, pin);
        // A profile without a code sends nothing, whatever the process environment holds.
        var none = rig.RunAsync("standalone", new JsonObject(), new JsonObject { ["text"] = "report" }, decoy, pin);
        var (sent, unset) = (await delivered, await none);

        var result = sent["result"]!.AsObject();
        Check(result["success"]?.GetValue<bool>() == true && result["message_id"]?.ToString() == "m-1" && result["platform"]?.ToString() == "messagelink" && result["chat_id"]?.ToString() == "home",
            "delivered: " + result.ToJsonString());
        Check(door.Requests == 1 && door.Seen.TryPeek(out _), "one request");
        door.Seen.TryDequeue(out var seen);
        Check(seen!.Method == "POST" && seen.Path == "/v1/reports" && seen.Header("authorization") == "Bearer " + HermesReportScriptChecks.Token && seen.Header("content-type") == "text/plain; charset=utf-8", "the request");
        Check(seen.Header("idempotency-key") is null, "an idempotency key without a delivery id");
        Check(seen.Body == text, "the text");
        // The profile's values came through the scoped reader; the decoy environment was neither read nor reached.
        Check(sent["extra_keys"]!.AsArray().Select(key => key!.ToString()).SequenceEqual(["code", "home_channel"]) && sent["home_channel"]?["chat_id"]?.ToString() == "home", "seeded extra: " + sent.ToJsonString());
        Check(sent["scoped_reads"]!.AsArray().Any(name => name!.ToString() == CodeEnv), "the code read through the scoped reader");
        Check(unset["result"]?["error"]?.ToString()?.Contains(CodeEnv + " isn't set", StringComparison.Ordinal) == true && unset["extra_keys"]!.AsArray().Count == 0, "no code: " + unset.ToJsonString());
        await decoy.SettledAsync();
        Check(decoy.Accepted == 0, "the process environment's code was used");
        Console.WriteLine("PASS Hermes plugin delivers through its out-of-process sender: one POST with the bearer token and the text, no idempotency key; the code and home channel come from the profile's scoped settings, never the process environment's decoy");
    }

    private static async Task WrongPinAsync(Rig rig, X509Certificate2 certificate, string pin, string otherPin)
    {
        await using var door = new Door(certificate, Delivered);
        await using var decoy = new Door(certificate, Delivered);
        var run = await rig.RunAsync("standalone", new JsonObject { [CodeEnv] = Code(door, otherPin) }, new JsonObject { ["text"] = "secret report" }, decoy, pin);
        Check(run["result"]?["error"]?.ToString()?.Contains("certificate doesn't match", StringComparison.Ordinal) == true, "wrong pin: " + run.ToJsonString());
        await door.SettledAsync();
        Check(door.Accepted == 1 && door.Requests == 0 && door.BytesAfterHandshake == 0, "a byte sent after the handshake");
        Console.WriteLine("PASS Hermes plugin: a certificate other than the pinned one is an error, with no request byte sent after the handshake");
    }

    private static async Task ConnectsAsync(Rig rig, X509Certificate2 certificate, string pin, string otherPin)
    {
        await using var decoy = new Door(certificate, Delivered);
        await using var good = Working(certificate);
        await using var malformed = Working(certificate);
        await using var pinned = Working(certificate);
        await using var split = Working(certificate);
        // Words of five letters, 9,000 characters: more than one report.
        var longText = string.Join(' ', Enumerable.Range(0, 1600).Select(i => $"w{i % 10000:0000}"))[..9000].TrimEnd();
        var runs = await Task.WhenAll(
            rig.RunAsync("connect", new JsonObject { [CodeEnv] = Code(good, pin) },
                new JsonObject { ["text"] = "Nightly job done.", ["metadata"] = new JsonObject { ["job_id"] = "j-1", ["notify"] = true } }, decoy, pin),
            // Well formed but for v: refused before connecting, though its address is a working door.
            rig.RunAsync("connect", new JsonObject { [CodeEnv] = HermesReportScriptChecks.Encode(HermesReportScriptChecks.Json(malformed.Url, pin, HermesReportScriptChecks.Token, "2")) },
                new JsonObject { ["text"] = "report" }, decoy, pin),
            rig.RunAsync("connect", new JsonObject { [CodeEnv] = Code(pinned, otherPin) }, null, decoy, pin),
            rig.RunAsync("connect", new JsonObject { [CodeEnv] = Code(split, pin) }, new JsonObject { ["text"] = longText }, decoy, pin));
        var (sent, refused, wrongPin, parts) = (runs[0], runs[1], runs[2], runs[3]);

        Check(sent["connected"]?.GetValue<bool>() == true && sent["running"]?.GetValue<bool>() == true && sent["running_after"]?.GetValue<bool>() == false, "connected: " + sent.ToJsonString());
        Check(sent["send"]?["success"]?.GetValue<bool>() == true && sent["send"]?["message_id"]?.ToString() == "m-1", "the adapter's send: " + sent.ToJsonString());
        var seen = good.Seen.ToArray();
        Check(seen.Length == 2 && seen[0].Method == "GET" && seen[0].Path == "/v1/reports/check" && seen[1].Method == "POST" && seen[1].Body == "Nightly job done.", "check, then the report");
        // A scheduled job's metadata carries its job id, the same on every run: never an idempotency key.
        Check(seen[1].Header("idempotency-key") is null, "a key from the job id");

        Check(refused["connected"]?.GetValue<bool>() == false && refused["fatal"]?[0]?.ToString() == "messagelink_code" && refused["fatal"]?[1]?.GetValue<bool>() == false, "malformed: " + refused.ToJsonString());
        Check(wrongPin["connected"]?.GetValue<bool>() == false && wrongPin["fatal"]?[0]?.ToString() == "messagelink_pin", "wrong pin at connect: " + wrongPin.ToJsonString());

        Check(parts["send"]?["success"]?.GetValue<bool>() == true, "a long message: " + parts.ToJsonString());
        var posts = split.Seen.Where(request => request.Method == "POST").Select(request => request.Body).ToArray();
        Check(posts.Length == 2 && posts.All(body => body.Length <= 8000) && string.Join(' ', posts) == longText, $"split at a space into reports of 8,000 or fewer: {posts.Length}");

        foreach (var door in new[] { malformed, pinned, decoy }) await door.SettledAsync();
        Check(malformed.Accepted == 0, "a malformed code connected");
        Check(pinned.Accepted == 1 && pinned.Requests == 0 && pinned.BytesAfterHandshake == 0, "wrong pin sent a byte");
        Check(decoy.Accepted == 0, "the decoy was reached");
        Console.WriteLine("PASS Hermes plugin adapter: connect() checks the code against its server, then sends with no key from the job id; a malformed code is refused at connect() before connecting and a wrong pin stops it; a long message goes as reports of 8,000 or fewer, cut at a space");
    }

    private static async Task RateLimitedAsync(Rig rig, X509Certificate2 certificate, string pin)
    {
        var limited = new Answer(429, """{"error":"rate_limited"}""", ("Retry-After", "30"));
        await using var decoy = new Door(certificate, Delivered);
        await using var standalone = new Door(certificate, limited);
        await using var adapter = Working(certificate, limited);
        var runs = await Task.WhenAll(
            rig.RunAsync("standalone", new JsonObject { [CodeEnv] = Code(standalone, pin) }, new JsonObject { ["text"] = "report" }, decoy, pin),
            rig.RunAsync("connect", new JsonObject { [CodeEnv] = Code(adapter, pin) }, new JsonObject { ["text"] = "report" }, decoy, pin));
        var error = runs[0]["result"]?["error"]?.ToString() ?? "";
        Check(error.Contains("rate_limited", StringComparison.Ordinal) && error.Contains("30 seconds", StringComparison.Ordinal) && runs[0]["result"]?["success"] is null, "429 from the sender: " + runs[0].ToJsonString());
        var send = runs[1]["send"]!;
        Check(send["success"]?.GetValue<bool>() == false && send["error"]?.ToString()?.Contains("rate_limited", StringComparison.Ordinal) == true
            && send["retryable"]?.GetValue<bool>() == false && send["final"]?.GetValue<bool>() == true, "429 from the adapter: " + runs[1].ToJsonString());
        foreach (var door in new[] { standalone, adapter, decoy }) await door.SettledAsync();
        Check(standalone.Requests == 1, $"the sender retried: {standalone.Requests} requests");
        Check(adapter.Seen.Count(request => request.Method == "POST") == 1, "the adapter retried");
        Console.WriteLine("PASS Hermes plugin: a 429 is a failure with its wait, after exactly one request, from the sender and the adapter alike; the adapter marks it final, so Hermes's own retry doesn't send it again");
    }

    // A scheduled job's delivery the way Hermes v0.23.1 runs it (the stand-in's cron and router): the live adapter, and
    // the out-of-process sender only when the live one failed. Whatever may have arrived is never sent again by either;
    // a failure that left nothing behind may be tried once more by the fallback. Long output arrives whole, not cut at
    // 4,000.
    private static async Task ScheduledAsync(Rig rig, X509Certificate2 certificate, string pin)
    {
        await using var decoy = new Door(certificate, Delivered);
        await using var lost = Answers(certificate, Lost);
        await using var lostSecond = Answers(certificate, Delivered, Lost);
        await using var failedSecond = Answers(certificate, Delivered, NotReady);
        await using var notReady = Answers(certificate, NotReady);
        await using var whole = Working(certificate);
        var longText = Words(9000);
        JsonObject Live(string text) => new() { ["text"] = text, ["live"] = true };
        var runs = await Task.WhenAll(
            rig.RunAsync("cron", new JsonObject { [CodeEnv] = Code(lost, pin) }, Live("Nightly job done."), decoy, pin),
            rig.RunAsync("cron", new JsonObject { [CodeEnv] = Code(lostSecond, pin) }, Live(longText), decoy, pin),
            rig.RunAsync("cron", new JsonObject { [CodeEnv] = Code(failedSecond, pin) }, Live(longText), decoy, pin),
            rig.RunAsync("cron", new JsonObject { [CodeEnv] = Code(notReady, pin) }, Live("Nightly job done."), decoy, pin),
            rig.RunAsync("cron", new JsonObject { [CodeEnv] = Code(whole, pin) }, Live(longText), decoy, pin));
        foreach (var door in new[] { lost, lostSecond, failedSecond, notReady, whole, decoy }) await door.SettledAsync();

        // The server stored the report and its answer was lost: one POST, and no fallback send.
        var (errors, lanes) = (Strings(runs[0]["errors"]), Strings(runs[0]["lanes"]));
        Check(runs[0]["connected"]?.GetValue<bool>() == true && Posts(lost).Length == 1 && lanes.SequenceEqual(["live"])
            && errors.Length == 1 && errors[0].Contains("delivered 0 of 1", StringComparison.Ordinal) && errors[0].Contains("may or may not have arrived", StringComparison.Ordinal),
            "an answer lost: " + runs[0].ToJsonString());
        // A later part lost or refused after the first arrived: two POSTs, the first never sent again.
        foreach (var (run, door, words) in new[] { (runs[1], lostSecond, "may not have been delivered"), (runs[2], failedSecond, "wasn't delivered") })
        {
            errors = Strings(run["errors"]);
            Check(Posts(door).Length == 2 && Strings(run["lanes"]).SequenceEqual(["live"]) && errors.Length == 1
                && errors[0].Contains("delivered 1 of 2", StringComparison.Ordinal) && errors[0].Contains("part 2 of 2 " + words, StringComparison.Ordinal),
                "a later part: " + run.ToJsonString());
        }
        // Refused with nothing stored: the fallback tries once more, which can't duplicate anything.
        Check(Posts(notReady).Length == 2 && Strings(runs[3]["lanes"]).SequenceEqual(["live", "standalone"]) && Strings(runs[3]["errors"]).Length == 2,
            "refused, nothing stored: " + runs[3].ToJsonString());
        // 9,000 characters arrive whole, as two reports, not cut at 4,000 by Hermes's router.
        Check(Strings(runs[4]["errors"]).Length == 0 && Strings(runs[4]["lanes"]).SequenceEqual(["live"]) && string.Join(' ', Posts(whole)) == longText,
            "long output: " + runs[4].ToJsonString());
        Check(decoy.Accepted == 0, "the decoy was reached");
        Console.WriteLine("PASS Hermes plugin in a scheduled job (Hermes v0.23.1's cron and router): a report whose answer was lost, or a message whose later part failed, is never sent again by the fallback sender; a refusal that stored nothing is tried once more; 9,000 characters arrive whole, not cut at 4,000");
    }

    // A message too long for five reports is refused whole, before anything is sent, on every path: hermes send through
    // the live adapter or the out-of-process sender, and a scheduled job. Hermes hands it over in one call.
    private static async Task WholeMessageAsync(Rig rig, X509Certificate2 certificate, string pin)
    {
        await using var decoy = new Door(certificate, Delivered);
        await using var standalone = Working(certificate);
        await using var live = Working(certificate);
        await using var scheduled = Working(certificate);
        var text = Words(50_000);
        var runs = await Task.WhenAll(
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(standalone, pin) }, new JsonObject { ["text"] = text }, decoy, pin),
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(live, pin) }, new JsonObject { ["text"] = text, ["live"] = true }, decoy, pin),
            rig.RunAsync("cron", new JsonObject { [CodeEnv] = Code(scheduled, pin) }, new JsonObject { ["text"] = text, ["live"] = true }, decoy, pin));
        foreach (var door in new[] { standalone, live, scheduled, decoy }) await door.SettledAsync();
        foreach (var run in runs.Take(2))
            Check(run["result"]?["error"]?.ToString()?.Contains("the most is 5", StringComparison.Ordinal) == true && Strings(run["calls"]).SequenceEqual([text.Length.ToString()]),
                "50,000 characters by hermes send: " + run.ToJsonString());
        Check(runs[1]["connected"]?.GetValue<bool>() == true && Strings(runs[2]["errors"]).Length == 2
            && Strings(runs[2]["errors"]).All(error => error.Contains("the most is 5", StringComparison.Ordinal)), "50,000 characters in a scheduled job: " + runs[2].ToJsonString());
        Check(new[] { standalone, live, scheduled }.All(door => Posts(door).Length == 0), "a part of a message too long was sent");
        Check(decoy.Accepted == 0, "the decoy was reached");
        Console.WriteLine("PASS Hermes plugin: 50,000 characters reach the plugin in one call and are refused whole, with nothing sent, by hermes send (live or out of process) and by a scheduled job");
    }

    // Hermes v0.23.1's senders that resend a failed result later without reading the partly-delivered mark (the
    // stand-in's run_notifications and kanban_watchers_notifier): the planned-restart "gateway online" notice keeps a
    // home channel pending until a send succeeds and replays it on every reconnect; a kanban subscription rewinds and
    // resends.
    private static async Task ResendingCallersAsync(Rig rig, X509Certificate2 certificate, string pin)
    {
        await using var decoy = new Door(certificate, Delivered);
        await using var off = Working(certificate);
        await using var noticeLost = Answers(certificate, Lost);
        await using var kanbanLost = Answers(certificate, Lost);
        await using var kanbanRefused = Answers(certificate, NotReady);
        var runs = await Task.WhenAll(
            rig.RunAsync("notices", new JsonObject { [CodeEnv] = Code(off, pin) }, null, decoy, pin),
            rig.RunAsync("notices", new JsonObject { [CodeEnv] = Code(noticeLost, pin) }, new JsonObject { ["notices_on"] = true }, decoy, pin),
            rig.RunAsync("kanban", new JsonObject { [CodeEnv] = Code(kanbanLost, pin) }, new JsonObject { ["text"] = "Task done." }, decoy, pin),
            rig.RunAsync("kanban", new JsonObject { [CodeEnv] = Code(kanbanRefused, pin) }, new JsonObject { ["text"] = "Task done." }, decoy, pin));
        foreach (var door in new[] { off, noticeLost, kanbanLost, kanbanRefused, decoy }) await door.SettledAsync();
        bool Bool(JsonObject run, string key) => run[key]?.GetValue<bool>() == true;

        // The adapter turns the platform's restart notices off: nothing is owed or sent, and the marker clears.
        Check(runs.All(run => run["restart_notification"]?.GetValue<bool>() == false) && Bool(runs[0], "connected")
            && !Bool(runs[0], "pending_after_boot") && Posts(off).Length == 0, "notices off: " + runs[0].ToJsonString());
        // Turned back on, a notice whose answer was lost counts as sent: one POST, and the reconnect replays nothing.
        Check(Bool(runs[1], "connected") && !Bool(runs[1], "pending_after_boot") && !Bool(runs[1], "pending_after_reconnect") && Posts(noticeLost).Length == 1,
            "a notice whose answer was lost: " + runs[1].ToJsonString());
        // A kanban notification whose answer was lost isn't rewound and sent again on the next tick.
        Check(Strings(runs[2]["ticks"]).SequenceEqual(["true", "true"]) && runs[2]["sent"]?.GetValue<int>() == 1 && Posts(kanbanLost).Length == 1,
            "kanban, answer lost: " + runs[2].ToJsonString());
        // A refusal that stored nothing stays a failure, so kanban tries it again, which can't duplicate anything.
        Check(Strings(runs[3]["ticks"]).SequenceEqual(["false", "false"]) && Posts(kanbanRefused).Length == 2, "kanban, refused: " + runs[3].ToJsonString());
        Check(decoy.Accepted == 0, "the decoy was reached");
        Console.WriteLine("PASS Hermes plugin against Hermes v0.23.1's resending senders: restart notices are off for the platform; a restart notice or kanban notification whose answer was lost is one POST, counted as sent, and not sent again after a reconnect or on the next tick; a refusal that stored nothing is still retried");
    }

    // ---- Files ----

    private static readonly Answer SpaceFull = new(507, """{"error":"space_full"}""");

    private static string MediaFile(string folder, string name, int size)
    {
        var path = Path.Combine(folder, name);
        if (!File.Exists(path)) File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(size));
        return path;
    }

    private static Seen[] Uploads(Door door) => door.Seen.Where(request => request.Method == "POST" && request.Path == "/v1/reports/files").ToArray();

    // One upload's parts: its caption (or null), the file's name, type and bytes.
    private static (string? Caption, string Name, string Type, byte[] Bytes) Upload(Seen seen)
    {
        Check(seen.Header("idempotency-key") is null && seen.Header("content-length") == seen.Raw.Length.ToString(), "an upload's key or length");
        var parts = seen.Parts();
        var caption = parts.Count == 2 && parts[0].Headers["content-disposition"] == "form-data; name=\"caption\"" ? Encoding.UTF8.GetString(parts[0].Content) : null;
        Check(parts.Count == (caption is null ? 1 : 2), $"an upload's {parts.Count} parts");
        return (caption, HermesReportScriptChecks.FileName(parts[^1]), parts[^1].Headers["content-type"], parts[^1].Content);
    }

    private static JsonArray Media(params (string Path, bool Voice)[] files) => new(files.Select(file => (JsonNode)new JsonArray(file.Path, file.Voice)).ToArray());

    // The adapter's four native file sends, as Hermes's send_message and cron call them: each one upload, with its
    // caption and (for a document) the name Hermes gives it. An upload whose answer was lost is success marked
    // ambiguous, Hermes's contract for "may have arrived, don't resend"; a refusal that stored nothing is a failure.
    private static async Task NativeFilesAsync(Rig rig, X509Certificate2 certificate, string pin, string folder)
    {
        var (pdf, png, mp4, ogg) = (MediaFile(folder, "report.pdf", 40_000), MediaFile(folder, "chart.png", 3_000), MediaFile(folder, "clip.mp4", 9_000), MediaFile(folder, "note.ogg", 2_000));
        await using var decoy = new Door(certificate, Delivered);
        await using var all = Working(certificate);
        await using var lost = Answers(certificate, Lost);
        await using var full = Answers(certificate, SpaceFull);
        await using var none = Working(certificate);
        JsonObject Item(string method, string pathKey, string path, string? caption = null) =>
            new() { ["method"] = method, [pathKey] = path, ["caption"] = caption };
        var four = new JsonArray(
            new JsonObject { ["method"] = "send_document", ["file_path"] = pdf, ["caption"] = "The summary", ["file_name"] = "Summary ✓.pdf" },
            Item("send_image_file", "image_path", png), Item("send_video", "video_path", mp4),
            new JsonObject { ["method"] = "send_voice", ["audio_path"] = ogg, ["is_voice"] = true });
        var runs = await Task.WhenAll(
            rig.RunAsync("files", new JsonObject { [CodeEnv] = Code(all, pin) }, new JsonObject { ["files"] = four }, decoy, pin),
            rig.RunAsync("files", new JsonObject { [CodeEnv] = Code(lost, pin) }, new JsonObject { ["files"] = new JsonArray(Item("send_document", "file_path", pdf)) }, decoy, pin),
            rig.RunAsync("files", new JsonObject { [CodeEnv] = Code(full, pin) }, new JsonObject { ["files"] = new JsonArray(Item("send_image_file", "image_path", png, "A chart")) }, decoy, pin),
            rig.RunAsync("files", new JsonObject { [CodeEnv] = Code(none, pin) }, new JsonObject { ["files"] = new JsonArray(Item("send_document", "file_path", Path.Combine(folder, "gone.pdf"))) }, decoy, pin));
        foreach (var door in new[] { all, lost, full, none, decoy }) await door.SettledAsync();
        JsonObject Send(int run, int index) => runs[run]["sends"]![index]!.AsObject();
        bool Succeeded(JsonObject send) => send["success"]?.GetValue<bool>() == true;

        Check(runs.All(run => run["connected"]?.GetValue<bool>() == true), "connected");
        Check(Enumerable.Range(0, 4).All(index => Succeeded(Send(0, index)) && Send(0, index)["message_id"]?.ToString() == "m-1"), "the four sends: " + runs[0].ToJsonString());
        var uploads = Uploads(all).Select(Upload).ToArray();
        Check(uploads.Length == 4 && Posts(all).Length == 4, $"{uploads.Length} uploads");
        Check(uploads[0] is { Caption: "The summary", Name: "Summary ✓.pdf", Type: "application/pdf" } && uploads[0].Bytes.AsSpan().SequenceEqual(File.ReadAllBytes(pdf)), "send_document: caption, the name Hermes gave it, type, bytes");
        Check(uploads[1] is { Caption: null, Name: "chart.png", Type: "image/png" } && uploads[1].Bytes.AsSpan().SequenceEqual(File.ReadAllBytes(png)), "send_image_file");
        Check(uploads[2] is { Caption: null, Name: "clip.mp4", Type: "video/mp4" } && uploads[3] is { Caption: null, Name: "note.ogg", Type: "audio/ogg" }, "send_video and send_voice");

        var ambiguous = Send(1, 0);
        Check(Succeeded(ambiguous) && ambiguous["raw"]?["ambiguous"]?.GetValue<bool>() == true && Uploads(lost).Length == 1, "an answer lost: " + runs[1].ToJsonString());
        var refused = Send(2, 0);
        Check(!Succeeded(refused) && refused["error"]?.ToString()?.Contains("space for Hermes files is full", StringComparison.Ordinal) == true
            && refused["raw"] is null && Uploads(full).Length == 1, "space full: " + runs[2].ToJsonString());
        var missing = Send(3, 0);
        Check(!Succeeded(missing) && missing["error"]?.ToString()?.Contains("gone.pdf", StringComparison.Ordinal) == true
            && !missing["error"]!.ToString().Contains(folder, StringComparison.OrdinalIgnoreCase) && Posts(none).Length == 0, "a missing file: " + runs[3].ToJsonString());
        Check(decoy.Accepted == 0, "the decoy was reached");
        Console.WriteLine("PASS Hermes plugin's native file sends: send_document (with its caption and the name Hermes gives it), send_image_file, send_video and send_voice are each one upload with the type from the name; a lost answer is success marked ambiguous after one upload; space full is a failure; a missing file is refused before connecting, naming no folder");
    }

    // The out-of-process sender with media_files (hermes send with MEDIA: files and no gateway running): text first, as
    // the first file's caption when it fits one report, then each file in order, stopping at the first failure; every
    // file is checked before anything is sent; whatever may have arrived is never sent again.
    private static async Task StandaloneFilesAsync(Rig rig, X509Certificate2 certificate, string pin, string folder)
    {
        var (pdf, png, ogg) = (MediaFile(folder, "report.pdf", 40_000), MediaFile(folder, "chart.png", 3_000), MediaFile(folder, "note.ogg", 2_000));
        await using var decoy = new Door(certificate, Delivered);
        await using var two = Working(certificate);
        await using var longer = Working(certificate);
        await using var lostSecond = Answers(certificate, Delivered, Lost);
        await using var missing = Working(certificate);
        await using var full = Answers(certificate, SpaceFull);
        await using var many = Working(certificate);
        var longText = Words(9000);
        JsonObject Input(string text, params (string, bool)[] files) => new() { ["text"] = text, ["media"] = Media(files) };
        var runs = await Task.WhenAll(
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(two, pin) }, Input("Here's the report.", (pdf, false), (ogg, true)), decoy, pin),
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(longer, pin) }, Input(longText, (pdf, false)), decoy, pin),
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(lostSecond, pin) }, Input("Two files.", (pdf, false), (png, false)), decoy, pin),
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(missing, pin) }, Input("Two files.", (pdf, false), (Path.Combine(folder, "gone.png"), false)), decoy, pin),
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(full, pin) }, Input("A file.", (pdf, false)), decoy, pin),
            // Four reports of text and two files: six, over the five a message may be, refused whole.
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(many, pin) }, Input(Words(30000), (pdf, false), (png, false)), decoy, pin));
        foreach (var door in new[] { two, longer, lostSecond, missing, full, many, decoy }) await door.SettledAsync();
        string? Error(int run) => runs[run]["result"]?["error"]?.ToString();

        Check(runs[0]["result"]?["success"]?.GetValue<bool>() == true && Posts(two).Length == 2, "text and two files: " + runs[0].ToJsonString());
        var uploads = Uploads(two).Select(Upload).ToArray();
        Check(uploads.Length == 2 && uploads[0] is { Caption: "Here's the report.", Name: "report.pdf" } && uploads[1] is { Caption: null, Name: "note.ogg", Type: "audio/ogg" }, "the text as the first file's caption, then the second file");
        var sent = longer.Seen.Where(request => request.Method == "POST").ToArray();
        Check(runs[1]["result"]?["success"]?.GetValue<bool>() == true && sent.Length == 3 && sent[0].Path == "/v1/reports" && sent[1].Path == "/v1/reports"
            && sent[0].Body + " " + sent[1].Body == longText && Upload(sent[2]).Caption is null, "text too long for a caption goes ahead as reports: " + runs[1].ToJsonString());
        Check(runs[2]["result"]?["success"]?.GetValue<bool>() == true
            && runs[2]["result"]?["delivery_unconfirmed"]?.GetValue<string>().Contains("part 2 of 2 may not have been delivered", StringComparison.Ordinal) == true
            && Uploads(lostSecond).Length == 2, "the second file's answer lost: unconfirmed, as Hermes calls media that may have arrived: " + runs[2].ToJsonString());
        Check(Error(3)?.Contains("gone.png", StringComparison.Ordinal) == true && Posts(missing).Length == 0, "a missing second file: nothing sent: " + runs[3].ToJsonString());
        Check(Error(4)?.Contains("space for Hermes files is full", StringComparison.Ordinal) == true && Posts(full).Length == 1, "space full: " + runs[4].ToJsonString());
        Check(Error(5)?.Contains("the most is 5", StringComparison.Ordinal) == true && Posts(many).Length == 0, "files count toward the five, refused before anything is sent: " + runs[5].ToJsonString());
        Check(decoy.Accepted == 0, "the decoy was reached");
        Console.WriteLine("PASS Hermes plugin's out-of-process sender with media_files: the text as the first file's caption, or ahead as reports when too long for one, then each file in order; a lost answer stops it as unconfirmed, with nothing sent again; a missing file refuses the whole message before anything is sent; space full is an error");
    }

    // Hermes v0.23.1's own media paths into the live adapter (the stand-in's send_message and cron): hermes send puts a
    // short text on a single file as its caption, and a file whose answer was lost is delivered but unconfirmed; a
    // scheduled job sends its text, then its files without a caption, and neither a lost answer nor a refusal is sent
    // again.
    private static async Task FilesThroughHermesAsync(Rig rig, X509Certificate2 certificate, string pin, string folder)
    {
        var pdf = MediaFile(folder, "report.pdf", 40_000);
        await using var decoy = new Door(certificate, Delivered);
        await using var captioned = Working(certificate);
        await using var unconfirmed = Answers(certificate, Lost);
        await using var cronLost = Answers(certificate, Delivered, Lost);
        await using var cronFull = Answers(certificate, Delivered, SpaceFull);
        JsonObject Live(string text) => new() { ["text"] = text, ["live"] = true, ["media"] = Media((pdf, false)) };
        var runs = await Task.WhenAll(
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(captioned, pin) }, Live("Here's the report."), decoy, pin),
            rig.RunAsync("tool", new JsonObject { [CodeEnv] = Code(unconfirmed, pin) }, Live("Here's the report."), decoy, pin),
            rig.RunAsync("cron", new JsonObject { [CodeEnv] = Code(cronLost, pin) }, Live("Nightly report."), decoy, pin),
            rig.RunAsync("cron", new JsonObject { [CodeEnv] = Code(cronFull, pin) }, Live("Nightly report."), decoy, pin));
        foreach (var door in new[] { captioned, unconfirmed, cronLost, cronFull, decoy }) await door.SettledAsync();

        Check(runs[0]["result"]?["success"]?.GetValue<bool>() == true && Posts(captioned).Length == 1 && Upload(Uploads(captioned)[0]) is { Caption: "Here's the report.", Name: "report.pdf" }, "hermes send, live: " + runs[0].ToJsonString());
        Check(runs[1]["result"]?["success"]?.GetValue<bool>() == true && runs[1]["result"]?["delivery_unconfirmed"] is not null && Posts(unconfirmed).Length == 1, "hermes send, answer lost: " + runs[1].ToJsonString());
        var cronPosts = cronLost.Seen.Where(request => request.Method == "POST").ToArray();
        Check(Strings(runs[2]["errors"]).Length == 0 && Strings(runs[2]["lanes"]).SequenceEqual(["live"]) && Strings(runs[2]["unverified"]).SequenceEqual(["report.pdf"])
            && cronPosts.Length == 2 && cronPosts[0].Body == "Nightly report." && Upload(cronPosts[1]).Caption is null, "a scheduled job, the file's answer lost: " + runs[2].ToJsonString());
        var errors = Strings(runs[3]["errors"]);
        Check(errors.Length == 1 && errors[0].Contains("space for Hermes files is full", StringComparison.Ordinal) && Strings(runs[3]["lanes"]).SequenceEqual(["live"]) && Posts(cronFull).Length == 2,
            "a scheduled job, space full: " + runs[3].ToJsonString());
        Check(decoy.Accepted == 0, "the decoy was reached");
        Console.WriteLine("PASS Hermes plugin's files through Hermes v0.23.1: hermes send puts its text on the file as a caption, and a lost answer is delivered but unconfirmed; a scheduled job sends its text then the file, and a lost answer (unverified) or space full is recorded, never sent again");
    }

    // ---- Running the driver ----

    private sealed class Rig(string python, string plugin, string work)
    {
        /// <summary>Runs one scenario. The profile's settings go to the stand-in's scoped store through a file; the
        /// child's environment gets the decoy door's code and a decoy home channel instead.</summary>
        public async Task<JsonObject> RunAsync(string scenario, JsonObject secrets, JsonObject? input, Door decoy, string pin)
        {
            var given = input?.DeepClone().AsObject() ?? new JsonObject();
            given["secrets"] = secrets.DeepClone();
            var file = Path.Combine(work, "input-" + Guid.NewGuid().ToString("N")[..12] + ".json");
            await File.WriteAllTextAsync(file, given.ToJsonString());
            try
            {
                var start = new ProcessStartInfo(python)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                // -B: no __pycache__ beside the repository's files.
                foreach (var arg in new[] { "-B", Path.Combine(work, "driver.py"), plugin, scenario, file }) start.ArgumentList.Add(arg);
                foreach (var name in start.Environment.Keys.Where(key => key.StartsWith("MESSAGELINK", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(name);
                start.Environment[CodeEnv] = Code(decoy, pin);
                start.Environment[HomeEnv] = "decoy";
                start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
                start.Environment["PYTHONIOENCODING"] = "utf-8";
                using var process = Process.Start(start)!;
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                using var deadline = new CancellationTokenSource(HermesReportScriptChecks.Deadline);
                try { await process.WaitForExitAsync(deadline.Token); }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                    throw new Exception($"The plugin's {scenario} scenario ran past {HermesReportScriptChecks.Deadline.TotalSeconds:0} s and was stopped");
                }
                var (stdout, stderr) = (await output, await error);
                // Neither a code nor a token is ever printed or logged.
                Check(!stdout.Contains("mlr1_", StringComparison.Ordinal) && !stderr.Contains("mlr1_", StringComparison.Ordinal)
                    && !stdout.Contains("mlrc1.", StringComparison.Ordinal) && !stderr.Contains("mlrc1.", StringComparison.Ordinal), "the code or token was printed");
                Check(process.ExitCode == 0 && !stderr.Contains("Traceback", StringComparison.Ordinal), $"{scenario}: exit {process.ExitCode} {stderr.Trim()}");
                var result = JsonNode.Parse(stdout)!.AsObject();
                // The plugin's shared module is its own folder's, imported as a submodule of the plugin's package.
                Check(result["client_module"]!.AsArray().Select(name => name!.ToString()).SequenceEqual(["hermes_plugins.messagelink.mlreport_client"]), "the shared module: " + result["client_module"]!.ToJsonString());
                Check(result["environ_reads"]!.AsArray().Count == 0, "the plugin read the process environment: " + result["environ_reads"]!.ToJsonString());
                return result;
            }
            finally { File.Delete(file); }
        }
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            if (file.Contains("__pycache__", StringComparison.Ordinal)) continue;
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
