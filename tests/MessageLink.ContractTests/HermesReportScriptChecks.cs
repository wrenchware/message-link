using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// The report client a Hermes profile runs (integrations/hermes-messagelink: ml-report and mlreport_client.py), run with
// the real CPython against a loopback TLS door per scenario: it pins the certificate before sending a byte, refuses a
// malformed connection code before connecting, never follows a redirect, maps the answers to exit codes, and never puts
// the code on a command line or in its output. Python is the one under the main checkout's .local\toolchains\python; without it the scenarios are a SKIP,
// which MESSAGELINK_REQUIRE_PYTHON=1 (the release path) turns into a failure.
internal static class HermesReportScriptChecks
{
    internal const string Folder = "integrations/hermes-messagelink";
    // Env is the name Hermes passes to commands; PluginEnv the plugin's, which Hermes keeps from them (a platform
    // secret).
    private const string Env = "MESSAGE_LINK_REPORTS", PluginEnv = "MESSAGELINK_CODE";
    internal static readonly TimeSpan Deadline = Patience;
    // Made up for the checks: 32 fixed bytes, never a real server's token.
    internal static readonly string Token = "mlr1_" + System.Buffers.Text.Base64Url.EncodeToString(Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray());

    public static async Task RunAsync()
    {
        var root = RepositoryRoot();
        Published(root);
        var python = FindPython(root);
        if (python is null)
        {
            if (Environment.GetEnvironmentVariable("MESSAGELINK_REQUIRE_PYTHON") == "1")
                throw new Exception("Python is required (MESSAGELINK_REQUIRE_PYTHON=1) and none is under .local\\toolchains\\python");
            Console.WriteLine("SKIP The report script against a loopback server (no Python under .local\\toolchains\\python)");
            return;
        }
        var script = Path.Combine(root, Folder, "ml-report");
        using var certificate = Certificate("report-door");
        using var other = Certificate("someone-else");
        var pin = Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));

        await Delivered(python, script, certificate, pin);
        await Duplicate(python, script, certificate, pin);
        await WrongPin(python, script, certificate, other);
        await Malformed(python, script, certificate, pin);
        await Answers(python, script, certificate, pin);
        await Checks(python, script, certificate, pin);
        await Files(python, script, certificate, pin);
        await Gets(python, script, certificate, pin);
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesReportScriptChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // The folder holds every file the server serves, under MIT, with no token in any of them.
    private static void Published(string root)
    {
        var files = Directory.GetFiles(Path.Combine(root, Folder), "*", SearchOption.AllDirectories)
            .Where(file => !file.Contains("__pycache__", StringComparison.Ordinal)).ToArray();
        foreach (var name in new[] { "ml-report", "mlreport_client.py", "SKILL.md", "README.md", "LICENSE", "plugin.yaml", "adapter.py", "__init__.py" })
            Check(files.Any(file => Path.GetFileName(file) == name), name);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Check(!text.Contains(Token, StringComparison.Ordinal) && !Regex.IsMatch(text, "mlr1_[A-Za-z0-9_-]{43}"), Path.GetFileName(file) + " holds a token");
        }
        Check(File.ReadAllText(Path.Combine(root, Folder, "LICENSE")).StartsWith("MIT License", StringComparison.Ordinal), "MIT");
        Check(File.ReadAllText(Path.Combine(root, Folder, "ml-report")).StartsWith("#!/usr/bin/env python3\n", StringComparison.Ordinal), "shebang, LF");
        Console.WriteLine("PASS Report script files: all present, MIT, and holding no token");
    }

    private static async Task Delivered(string python, string script, X509Certificate2 certificate, string pin)
    {
        await using (var door = new Door(certificate, new Answer(202, """{"id":"m-1","status":"delivered"}""")))
        {
            var code = Code(door.Url, pin);
            var run = await MlReport(python, script, code, null, "Backup finished.", "3 files.");
            Check(run.Exit == 0, $"exit {run.Exit}");
            door.Seen.TryDequeue(out var seen);
            Check(door.Requests == 1 && seen is not null, "one request");
            Check(seen!.Method == "POST" && seen.Path == "/v1/reports", "route");
            Check(seen.Header("authorization") == "Bearer " + Token, "token header");
            Check(seen.Header("content-type") == "text/plain; charset=utf-8", "content type");
            Check(seen.Header("host") == "127.0.0.1:" + door.Port, "host header");
            Check(seen.Header("idempotency-key") is null, "no key unless asked");
            Check(seen.Body == "Backup finished. 3 files.", "text");
            // The code goes in the environment, never the arguments, so it stays out of process listings.
            Check(run.Start.ArgumentList.All(arg => !arg.Contains("mlrc1.", StringComparison.Ordinal) && !arg.Contains("mlr1_", StringComparison.Ordinal)), "arguments");
            Check(run.Start.Environment[Env] == code, "environment");
        }
        // The plugin's name is read too, where ml-report runs outside Hermes.
        await using (var door = new Door(certificate, new Answer(202, """{"id":"m-3","status":"delivered"}""")))
        {
            var run = await MlReportAs(PluginEnv, python, script, Code(door.Url, pin), null, null, "plugin name");
            Check(run.Exit == 0 && door.Seen.TryDequeue(out var seen) && seen.Body == "plugin name", "the plugin's name: " + run.Err);
        }
        await using (var door = new Door(certificate, new Answer(202, """{"id":"m-2","status":"delivered"}""")))
        {
            var text = "Line one\nLine two, ünïcode ✓\n";
            var run = await MlReport(python, script, Code(door.Url, pin), text);
            Check(run.Exit == 0 && door.Seen.TryDequeue(out var seen) && seen.Body == text, "standard input");
        }
        await using (var door = new Door(certificate, new Answer(202, "{}")))
        {
            var run = await MlReport(python, script, null, null, "text");
            Check(run.Exit == 2 && run.Err.Contains(Env + " isn't set", StringComparison.Ordinal), "no code: setup problem");
            var empty = await MlReport(python, script, Code(door.Url, pin), null, "   ");
            Check(empty.Exit == 1 && empty.Err.Contains("empty", StringComparison.Ordinal), "empty text");
            var big = await MlReport(python, script, Code(door.Url, pin), new string('x', 8001));
            Check(big.Exit == 1 && big.Err.Contains("8000", StringComparison.Ordinal), "over 8000 characters");
            var badKey = await MlReport(python, script, Code(door.Url, pin), null, "--key", "has space", "text");
            Check(badKey.Exit == 2, "invalid key");
            await door.SettledAsync();
            Check(door.Accepted == 0, "refused before connecting");
        }
        Console.WriteLine("PASS Report script delivers: 202 is exit 0, with the bearer token, text/plain and the text from arguments or standard input; the code only in the environment; no code, empty or long text or a bad key refused before connecting");
    }

    private static async Task Duplicate(string python, string script, X509Certificate2 certificate, string pin)
    {
        await using var door = new Door(certificate, new Answer(200, """{"id":"m-1","status":"duplicate"}"""));
        var run = await MlReport(python, script, Code(door.Url, pin), null, "--key", "nightly-2026.11_15", "Nightly passed.");
        Check(run.Exit == 0 && run.Err.Contains("already delivered", StringComparison.Ordinal), $"exit {run.Exit}");
        Check(door.Seen.TryDequeue(out var seen) && seen.Header("idempotency-key") == "nightly-2026.11_15", "key header");
        Console.WriteLine("PASS Report script: a duplicate (200) is success, and the idempotency key is sent as given");
    }

    private static async Task WrongPin(string python, string script, X509Certificate2 certificate, X509Certificate2 other)
    {
        await using var door = new Door(certificate, new Answer(202, "{}"));
        var otherPin = Convert.ToHexStringLower(other.GetCertHash(HashAlgorithmName.SHA256));
        var run = await MlReport(python, script, Code(door.Url, otherPin), null, "secret report");
        Check(run.Exit == 2 && run.Err.Contains("certificate doesn't match", StringComparison.Ordinal), $"exit {run.Exit}");
        await door.SettledAsync();
        Check(door.Accepted == 1, "it did connect");
        Check(door.Requests == 0 && door.BytesAfterHandshake == 0, "but sent nothing");
        Console.WriteLine("PASS Report script: a certificate other than the pinned one is exit 2, with no request byte sent after the handshake");
    }

    private static async Task Malformed(string python, string script, X509Certificate2 certificate, string pin)
    {
        var good = $"https://127.0.0.1:{{0}}/v1/reports";
        var cases = new (string Name, Func<int, string> Code)[]
        {
            ("v 2", port => Encode(Json(string.Format(good, port), pin, Token, "2"))),
            ("v true", port => Encode(Json(string.Format(good, port), pin, Token, "true"))),
            ("v 1.0", port => Encode(Json(string.Format(good, port), pin, Token, "1.0"))),
            ("v \"1\"", port => Encode(Json(string.Format(good, port), pin, Token, "\"1\""))),
            ("http", port => Encode(Json($"http://127.0.0.1:{port}/v1/reports", pin, Token))),
            ("other path", port => Encode(Json($"https://127.0.0.1:{port}/v1/reports/x", pin, Token))),
            ("userinfo", port => Encode(Json($"https://user@127.0.0.1:{port}/v1/reports", pin, Token))),
            ("query", port => Encode(Json($"https://127.0.0.1:{port}/v1/reports?a=1", pin, Token))),
            ("empty query", port => Encode(Json($"https://127.0.0.1:{port}/v1/reports?", pin, Token))),
            ("fragment", port => Encode(Json($"https://127.0.0.1:{port}/v1/reports#x", pin, Token))),
            ("broken bracketed host", port => Encode(Json($"https://[broken:{port}/v1/reports", pin, Token))),
            ("empty fragment", port => Encode(Json($"https://127.0.0.1:{port}/v1/reports#", pin, Token))),
            ("63 hex", port => Encode(Json(string.Format(good, port), pin[..63], Token))),
            ("uppercase hex", port => Encode(Json(string.Format(good, port), pin.ToUpperInvariant(), Token))),
            ("short token", port => Encode(Json(string.Format(good, port), pin, Token[..^1]))),
            ("padding", port => Code(string.Format(good, port), pin) + "="),
            ("not an object", port => "mlrc1." + System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"[\"https://127.0.0.1:{port}/v1/reports\"]"))),
            ("prefix", port => Code(string.Format(good, port), pin).Replace("mlrc1.", "mlrc2.", StringComparison.Ordinal)),
        };
        // Each against a door of its own, side by side: every one must be refused before it connects.
        var results = await Task.WhenAll(cases.Select(async item =>
        {
            await using var door = new Door(certificate, new Answer(202, "{}"));
            var run = await MlReport(python, script, item.Code(door.Port), null, "report");
            await door.SettledAsync();
            return (item.Name, run.Exit, run.Err, door.Accepted);
        }));
        foreach (var (name, exit, err, accepted) in results)
            Check(exit == 2 && accepted == 0 && err.Contains("connection code", StringComparison.Ordinal), $"{name}: exit {exit}, {accepted} connection(s), {err.Trim()}");
        Console.WriteLine($"PASS Report script refuses {cases.Length} malformed connection codes, one per rule, with exit 2 before connecting");
    }

    private static async Task Answers(string python, string script, X509Certificate2 certificate, string pin)
    {
        await using (var door = new Door(certificate, new Answer(302, "", ("Location", "https://127.0.0.1:1/v1/reports"))))
        {
            var run = await MlReport(python, script, Code(door.Url, pin), null, "report");
            Check(run.Exit == 1 && run.Err.Contains("redirect", StringComparison.Ordinal), $"302: exit {run.Exit}");
            await door.SettledAsync();
            Check(door.Requests == 1 && door.Accepted == 1, "302 is not followed");
        }
        await using (var door = new Door(certificate, new Answer(409, """{"error":"key_reused"}""")))
        {
            var run = await MlReport(python, script, Code(door.Url, pin), null, "--key", "k1", "report");
            Check(run.Exit == 1 && run.Err.Contains("key_reused", StringComparison.Ordinal), $"409: exit {run.Exit}");
        }
        await using (var door = new Door(certificate, new Answer(429, """{"error":"rate_limited"}""", ("Retry-After", "30"))))
        {
            var run = await MlReport(python, script, Code(door.Url, pin), null, "report");
            Check(run.Exit == 1 && run.Err.Contains("rate_limited", StringComparison.Ordinal) && run.Err.Contains("30 seconds", StringComparison.Ordinal), $"429: exit {run.Exit}");
            Check(door.Requests == 1, "no retry");
        }
        await using (var door = new Door(certificate, new Answer(400, """{"error":"invalid_text"}""")))
        {
            var run = await MlReport(python, script, Code(door.Url, pin), null, "report");
            Check(run.Exit == 1 && run.Err.Contains("invalid_text", StringComparison.Ordinal), $"400: exit {run.Exit}");
        }
        await using (var door = new Door(certificate, new Answer(503, "")))
        {
            var run = await MlReport(python, script, Code(door.Url, pin), null, "report");
            Check(run.Exit == 1 && run.Err.Contains("isn't ready", StringComparison.Ordinal), $"503: exit {run.Exit}");
        }
        Console.WriteLine("PASS Report script answers: a 302 is a failure with one request and no follow; 409, 429 (with its wait), 400 and 503 are exit 1 with the reason");
    }

    // ml-report --file: the multipart upload to /v1/reports/files, parsed here as the server reads it, and its answers.
    private static async Task Files(string python, string script, X509Certificate2 certificate, string pin)
    {
        var folder = Directory.CreateTempSubdirectory("messages-mlreport-files-").FullName;
        try
        {
            const string name = "rapport été ✓ 😀.pdf";
            var bytes = RandomNumberGenerator.GetBytes(300_000);
            var pdf = Path.Combine(folder, name);
            File.WriteAllBytes(pdf, bytes);
            var plain = Path.Combine(folder, "notes");
            File.WriteAllBytes(plain, "plain notes"u8.ToArray());
            var empty = Path.Combine(folder, "empty.txt");
            File.WriteAllBytes(empty, []);
            var large = Path.Combine(folder, "large.bin");
            using (var stream = new FileStream(large, FileMode.CreateNew)) stream.SetLength(100L * 1024 * 1024 + 1);

            await using var delivered = new Door(certificate, new Answer(202, """{"id":"m-1","status":"delivered"}"""));
            await using var bare = new Door(certificate, new Answer(202, """{"id":"m-2","status":"delivered"}"""));
            await using var duplicate = new Door(certificate, new Answer(200, """{"id":"m-1","status":"duplicate"}"""));
            var runs = await Task.WhenAll(
                MlReport(python, script, Code(delivered.Url, pin), null, "--file", pdf, "Here's", "the summary ✓"),
                MlReport(python, script, Code(bare.Url, pin), null, "--file=" + plain),
                MlReport(python, script, Code(duplicate.Url, pin), null, "--key", "k-1", "--file", plain, "again"));
            Check(runs[0].Exit == 0 && runs[0].Err.Contains("delivered.", StringComparison.Ordinal), $"202: exit {runs[0].Exit} {runs[0].Err.Trim()}");
            delivered.Seen.TryDequeue(out var seen);
            Check(delivered.Requests == 1 && seen is not null, "one request");
            Check(seen!.Method == "POST" && seen.Path == "/v1/reports/files" && seen.Header("authorization") == "Bearer " + Token && seen.Header("host") == "127.0.0.1:" + delivered.Port, "route and token");
            Check(seen.Header("content-length") == seen.Raw.Length.ToString() && seen.Header("transfer-encoding") is null && seen.Header("origin") is null && seen.Header("idempotency-key") is null, "length given, not chunked, no origin, no key");
            var parts = seen.Parts();
            Check(parts.Count == 2, $"{parts.Count} parts");
            Check(parts[0].Headers["content-disposition"] == "form-data; name=\"caption\"" && parts[0].Headers["content-type"] == "text/plain; charset=utf-8"
                && Encoding.UTF8.GetString(parts[0].Content) == "Here's the summary ✓", "the caption part first");
            Check(FileName(parts[1]) == name && parts[1].Headers["content-type"] == "application/pdf" && parts[1].Content.AsSpan().SequenceEqual(bytes), "the file part: its name, type and bytes");

            bare.Seen.TryDequeue(out var alone);
            Check(runs[1].Exit == 0 && alone is not null, "no caption");
            var only = alone!.Parts();
            Check(only.Count == 1 && FileName(only[0]) == "notes" && only[0].Headers["content-type"] == "application/octet-stream" && Encoding.UTF8.GetString(only[0].Content) == "plain notes", "the file part alone, a type it can't guess");
            Check(runs[2].Exit == 0 && runs[2].Err.Contains("already delivered", StringComparison.Ordinal), "200: duplicate");
            Check(duplicate.Seen.TryDequeue(out var keyed) && keyed.Header("idempotency-key") == "k-1", "the key header");
            Console.WriteLine("PASS Report script --file: one multipart POST to /v1/reports/files with its length, the bearer token, the caption part then the file part (a non-ASCII name as filename*, the type from the name, the bytes); without a caption the file part alone; a duplicate (200) with its key is exit 0");

            var limited = new Answer(429, """{"error":"rate_limited"}""", ("Retry-After", "30"));
            var answers = new (string Name, Answer Answer, string Says)[]
            {
                ("413", new(413, """{"error":"file_too_large"}"""), "file_too_large"),
                ("507", new(507, """{"error":"space_full"}"""), "Message Link's space for Hermes files is full"),
                ("400 too_slow", new(400, """{"error":"too_slow"}"""), "arrived too slowly"),
                ("429", limited, "30 seconds"),
                ("404", new(404, ""), "doesn't know this code"),
                ("lost", new(0, ""), "may or may not have arrived"),
            };
            var answered = await Task.WhenAll(answers.Select(async item =>
            {
                await using var door = new Door(certificate, item.Answer);
                var run = await MlReport(python, script, Code(door.Url, pin), null, "--file", plain, "caption");
                await door.SettledAsync();
                return (item.Name, item.Says, run, door.Requests);
            }));
            foreach (var (answer, says, run, requests) in answered)
                Check(run.Exit == 1 && run.Err.Contains(says, StringComparison.Ordinal) && requests == 1, $"{answer}: exit {run.Exit}, {requests} request(s), {run.Err.Trim()}");
            Check(answered[1].run.Err.Contains("delete files on the server's page", StringComparison.Ordinal), "space full says how to make room");

            await using var local = new Door(certificate, new Answer(202, "{}"));
            var refused = await Task.WhenAll(
                MlReport(python, script, Code(local.Url, pin), null, "--file", large),
                MlReport(python, script, Code(local.Url, pin), null, "--file", empty),
                MlReport(python, script, Code(local.Url, pin), null, "--file", Path.Combine(folder, "missing.pdf")),
                MlReport(python, script, Code(local.Url, pin), null, "--file", plain, new string('x', 8001)),
                MlReport(python, script, Code(local.Url, pin), null, "--file"));
            Check(refused[0].Exit == 1 && refused[0].Err.Contains("100 MB", StringComparison.Ordinal), "over 100 MB: " + refused[0].Err.Trim());
            Check(refused[1].Exit == 1 && refused[1].Err.Contains("empty", StringComparison.Ordinal), "empty: " + refused[1].Err.Trim());
            Check(refused[2].Exit == 1 && refused[2].Err.Contains("missing.pdf", StringComparison.Ordinal), "missing: " + refused[2].Err.Trim());
            Check(refused[3].Exit == 1 && refused[3].Err.Contains("8000", StringComparison.Ordinal), "a caption over 8,000 characters: " + refused[3].Err.Trim());
            Check(refused[4].Exit == 2 && refused[4].Err.Contains("--file needs a value", StringComparison.Ordinal), "--file with no path");
            // A message names a file by its base name, never the folder it is in.
            Check(refused.All(run => !run.Err.Contains(folder, StringComparison.OrdinalIgnoreCase)), "a folder in a message");
            await local.SettledAsync();
            Check(local.Accepted == 0, "refused before connecting");
            Console.WriteLine("PASS Report script --file answers: 413 (too large), 507 (space full, with how to make room), 400 too_slow, 429 (with its wait), 404 and a lost answer are exit 1 after one request; a file over 100 MB, empty or missing, or a caption over 8,000 characters is exit 1 before connecting, naming no folder");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // ml-report --get: GET /v1/reports/files/<id>, streamed into the profile's downloads (or --to), the path alone on
    // standard output; anything short of a whole file leaves nothing behind.
    private static async Task Gets(string python, string script, X509Certificate2 certificate, string pin)
    {
        var scratch = Directory.CreateTempSubdirectory("messages-mlreport-get-").FullName;
        try
        {
            const string id = "0123456789abcdef0123456789abcdef";
            const string name = "rapport été ✓ 😀.pdf";
            var bytes = RandomNumberGenerator.GetBytes(600_000);
            var home = Path.Combine(scratch, "home");
            var downloads = Path.Combine(home, "downloads", "message-link");
            var elsewhere = Path.Combine(scratch, "elsewhere", "nested");

            await using (var door = new Door(certificate, FileAnswer(bytes, name)))
            {
                var code = Code(door.Url, pin);
                var first = await MlReportGet(python, script, code, home, "--get", id);
                Check(first.Exit == 0 && first.Err.Contains("saved.", StringComparison.Ordinal), $"saved: exit {first.Exit} {first.Err.Trim()}");
                Check(first.Out == Path.Combine(downloads, name) + "\n", "the path alone on standard output: " + first.Out);
                Check(File.ReadAllBytes(Path.Combine(downloads, name)).AsSpan().SequenceEqual(bytes), "the file whole");
                door.Seen.TryDequeue(out var seen);
                Check(door.Requests == 1 && seen is not null, "one request");
                Check(seen!.Method == "GET" && seen.Path == "/v1/reports/files/" + id && seen.Header("authorization") == "Bearer " + Token
                    && seen.Header("host") == "127.0.0.1:" + door.Port && seen.Header("connection") == "close", "route, token and Connection: close");
                Check(seen.Header("origin") is null && seen.Header("content-length") is null && seen.Raw.Length == 0, "no origin, no body");

                var again = await MlReportGet(python, script, code, home, "--get", id);
                var second = Path.Combine(downloads, "rapport été ✓ 😀 (2).pdf");
                Check(again.Exit == 0 && again.Out == second + "\n", "the same name again: " + again.Out + again.Err);
                Check(File.ReadAllBytes(Path.Combine(downloads, name)).Length == bytes.Length && File.ReadAllBytes(second).AsSpan().SequenceEqual(bytes), "never over the first");

                var moved = await MlReportGet(python, script, code, home, "--get", id, "--to", elsewhere);
                Check(moved.Exit == 0 && moved.Out == Path.Combine(elsewhere, name) + "\n" && File.ReadAllBytes(Path.Combine(elsewhere, name)).AsSpan().SequenceEqual(bytes), "--to: " + moved.Out + moved.Err);
                Check(Directory.GetFiles(downloads).Length == 2 && Directory.GetFiles(elsewhere).Length == 1, "no temporary file left");
            }
            Console.WriteLine("PASS Report script get: GET /v1/reports/files/<id> with the bearer token and Connection: close saves the file whole under $HERMES_HOME/downloads/message-link (or --to, made if missing) by its non-ASCII name, adds \" (2)\" rather than replace a file, and prints the path alone on standard output");

            var cut = new Answer(200, "", ("Content-Disposition", "attachment; filename=\"cut.bin\"")) { Bytes = bytes[..250_000], Length = bytes.Length };
            var cases = new (string Name, Answer Answer, string[] Args, int Exit, string Says)[]
            {
                ("404", new(404, ""), ["--get", id], 1, "isn't there for this profile"),
                ("503", new(503, ""), ["--get", id], 1, "run the command again"),
                ("cut short", cut, ["--get", id], 1, "nothing was saved"),
                ("no length", FileAnswer(bytes[..10], "a.txt") with { Length = null, Headers = [("Content-Disposition", "attachment; filename=\"a.txt\""), ("Transfer-Encoding", "chunked")] }, ["--get", id], 1, "how large"),
                ("uppercase id", new(200, ""), ["--get", id.ToUpperInvariant()], 2, "32 lowercase hex"),
                ("short id", new(200, ""), ["--get", id[..31]], 2, "32 lowercase hex"),
                ("a path for an id", new(200, ""), ["--get", "../" + id[..29]], 2, "32 lowercase hex"),
                ("no id", new(200, ""), ["--get"], 2, "no file id"),
            };
            var results = await Task.WhenAll(cases.Select(async (item, index) =>
            {
                await using var door = new Door(certificate, item.Answer);
                var caseHome = Path.Combine(scratch, "case-" + index);
                var run = await MlReportGet(python, script, Code(door.Url, pin), caseHome, item.Args);
                await door.SettledAsync();
                var left = Directory.Exists(caseHome) ? Directory.GetFileSystemEntries(caseHome, "*", SearchOption.AllDirectories).Where(File.Exists).ToArray() : [];
                return (item, run, door.Accepted, left);
            }));
            foreach (var (item, run, accepted, left) in results)
            {
                Check(run.Exit == item.Exit && run.Err.Contains(item.Says, StringComparison.Ordinal) && run.Out.Length == 0 && left.Length == 0,
                    $"{item.Name}: exit {run.Exit}, {left.Length} file(s) left, out '{run.Out.Trim()}', {run.Err.Trim()}");
                Check(item.Exit != 2 || accepted == 0, item.Name + ": refused before connecting");
            }
            Console.WriteLine($"PASS Report script get refusals: 404 (not there for this profile), 503, a body cut short and one with no length are exit 1 leaving no file, not even a temporary one; a bad or missing id is exit 2 before connecting");
        }
        finally
        {
            try { Directory.Delete(scratch, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static Answer FileAnswer(byte[] bytes, string name) =>
        new(200, "", ("Content-Type", "application/octet-stream"),
            ("Content-Disposition", $"attachment; filename=\"{new string(name.Select(c => c is >= ' ' and < (char)0x7F and not '"' and not '\\' ? c : '_').ToArray())}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}"))
        { Bytes = bytes };

    // A file part's name: form-data; name="file"; filename*=UTF-8''<percent-encoded>, decoded.
    internal static string FileName(Part part)
    {
        const string prefix = "form-data; name=\"file\"; filename*=UTF-8''";
        var disposition = part.Headers["content-disposition"];
        Check(disposition.StartsWith(prefix, StringComparison.Ordinal) && Regex.IsMatch(disposition[prefix.Length..], "^[A-Za-z0-9%._~-]+$"), "the file part's disposition: " + disposition);
        return Uri.UnescapeDataString(disposition[prefix.Length..]);
    }

    private static async Task Checks(string python, string script, X509Certificate2 certificate, string pin)
    {
        await using (var door = new Door(certificate, new Answer(204, "")))
        {
            var run = await MlReport(python, script, Code(door.Url, pin), null, "check");
            Check(run.Exit == 0 && run.Err.Contains("works", StringComparison.Ordinal), $"204: exit {run.Exit}");
            Check(door.Seen.TryDequeue(out var seen) && seen.Method == "GET" && seen.Path == "/v1/reports/check" && seen.Header("authorization") == "Bearer " + Token, "check route");
        }
        await using (var door = new Door(certificate, new Answer(404, "")))
        {
            var run = await MlReport(python, script, Code(door.Url, pin), null, "check");
            Check(run.Exit == 1 && run.Err.Contains("doesn't know this code", StringComparison.Ordinal), $"404: exit {run.Exit}");
        }
        // Something that hangs up before TLS: a setup problem. (Not a closed port: Windows retries a refused loopback
        // connect for about 2 s, too near the child's deadline.)
        var hangUp = new TcpListener(IPAddress.Loopback, 0);
        hangUp.Start();
        var closer = Task.Run(async () => { try { using var client = await hangUp.AcceptTcpClientAsync(); client.Client.Close(0); } catch (Exception) { } });
        try
        {
            var unreachable = await MlReport(python, script, Code($"https://127.0.0.1:{((IPEndPoint)hangUp.LocalEndpoint).Port}/v1/reports", pin), null, "check");
            Check(unreachable.Exit == 2 && unreachable.Err.Contains("can't open a secure connection", StringComparison.Ordinal), $"no TLS: exit {unreachable.Exit} {unreachable.Err.Trim()}");
        }
        finally { hangUp.Stop(); await closer; }
        Console.WriteLine("PASS Report script check: 204 is exit 0 over GET /v1/reports/check, 404 says the server doesn't know the code (exit 1), a server that hangs up is exit 2");
    }

    // ---- Running the script ----

    internal sealed record Ran(int Exit, string Out, string Err, ProcessStartInfo Start);

    internal static Task<Ran> MlReport(string python, string script, string? code, string? stdin, params string[] args) => MlReportAs(Env, python, script, code, stdin, null, args);

    // ml-report --get, with HERMES_HOME always set to a scratch folder so no run can save into a real profile.
    internal static Task<Ran> MlReportGet(string python, string script, string code, string hermesHome, params string[] args) => MlReportAs(Env, python, script, code, null, hermesHome, args);

    private static async Task<Ran> MlReportAs(string env, string python, string script, string? code, string? stdin, string? hermesHome, params string[] args)
    {
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        // -B: no __pycache__ beside the published files.
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add(script);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment.Remove(Env);
        start.Environment.Remove(PluginEnv);
        if (code is not null) start.Environment[env] = code;
        start.Environment.Remove("HERMES_HOME");
        if (hermesHome is not null) start.Environment["HERMES_HOME"] = hermesHome;
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            if (stdin is not null) await process.StandardInput.WriteAsync(stdin);
            process.StandardInput.Close();
        }
        catch (IOException) { }
        using var deadline = new CancellationTokenSource(Deadline);
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new Exception($"ml-report {string.Join(' ', args.Take(1))} ran past {Deadline.TotalSeconds:0} s and was stopped");
        }
        var ran = new Ran(process.ExitCode, await output, await error, start);
        // Neither the code nor its token is ever printed.
        Check(!ran.Out.Contains("mlr1_", StringComparison.Ordinal) && !ran.Err.Contains("mlr1_", StringComparison.Ordinal)
            && !ran.Out.Contains("mlrc1.", StringComparison.Ordinal) && !ran.Err.Contains("mlrc1.", StringComparison.Ordinal), "the code or token was printed");
        Check(!ran.Err.Contains("Traceback", StringComparison.Ordinal), "a Python traceback: " + ran.Err.Trim());
        return ran;
    }

    internal static string Json(string url, string sha256, string token, string version = "1") =>
        $"{{\"v\":{version},\"url\":{JsonSerializer.Serialize(url)},\"sha256\":\"{sha256}\",\"token\":\"{token}\",\"later\":\"ignored\"}}";

    internal static string Encode(string json) => "mlrc1." + System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));

    internal static string Code(string url, string pin) => Encode(Json(url, pin, Token));

    // ---- Where things are ----

    internal static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    // A worktree has no .local of its own: the toolchains are the main checkout's, found through git's common folder.
    internal static string? FindPython(string root)
    {
        var roots = new List<string> { root };
        try
        {
            var git = Process.Start(new ProcessStartInfo("git") { ArgumentList = { "-C", root, "rev-parse", "--path-format=absolute", "--git-common-dir" }, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var common = git.StandardOutput.ReadToEnd().Trim();
            git.WaitForExit(3000);
            if (git.ExitCode == 0 && Path.GetDirectoryName(common.TrimEnd('/', '\\')) is { } main) roots.Add(main);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        return roots.Select(r => Path.Combine(r, ".local", "toolchains", "python", OperatingSystem.IsWindows() ? "python.exe" : "bin/python3")).FirstOrDefault(File.Exists);
    }

    internal static X509Certificate2 Certificate(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        // Through PKCS#12, so SChannel can use the key on the server side.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    // ---- The door ----

    /// <summary>An answer: a JSON body, or <see cref="Bytes"/> sent as they are. <see cref="Length"/> declares another
    /// Content-Length than the body has, so a body can be cut short.</summary>
    internal sealed record Answer(int Status, string Body, params (string Name, string Value)[] Headers)
    {
        public byte[]? Bytes { get; init; }
        public long? Length { get; init; }
    }

    internal sealed record Seen(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body)
    {
        public byte[] Raw { get; init; } = [];

        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

        /// <summary>The parts of a multipart/form-data body, in order, each with its headers (lowercase names) and bytes;
        /// throws on anything not laid out as the server reads it.</summary>
        public IReadOnlyList<Part> Parts()
        {
            var type = Header("content-type") ?? "";
            const string prefix = "multipart/form-data; boundary=";
            if (!type.StartsWith(prefix, StringComparison.Ordinal)) throw new Exception("not multipart/form-data: " + type);
            var delimiter = Encoding.ASCII.GetBytes("--" + type[prefix.Length..]);
            var parts = new List<Part>();
            ReadOnlySpan<byte> rest = Raw;
            if (!rest.StartsWith(delimiter)) throw new Exception("the body doesn't start with the boundary");
            rest = rest[delimiter.Length..];
            while (!rest.StartsWith("--\r\n"u8))
            {
                if (!rest.StartsWith("\r\n"u8)) throw new Exception("a boundary not followed by CRLF");
                rest = rest[2..];
                var headEnd = rest.IndexOf("\r\n\r\n"u8);
                var headers = Encoding.UTF8.GetString(rest[..headEnd]).Split("\r\n")
                    .Select(line => line.Split(':', 2)).ToDictionary(pair => pair[0].Trim().ToLowerInvariant(), pair => pair[1].Trim());
                rest = rest[(headEnd + 4)..];
                var end = rest.IndexOf([.. "\r\n"u8, .. delimiter]);
                if (end < 0) throw new Exception("a part with no closing boundary");
                parts.Add(new Part(headers, rest[..end].ToArray()));
                rest = rest[(end + 2 + delimiter.Length)..];
            }
            if (rest.Length != 4) throw new Exception("bytes after the closing boundary");
            return parts;
        }
    }

    internal sealed record Part(IReadOnlyDictionary<string, string> Headers, byte[] Content);

    // A one-answer HTTPS server on 127.0.0.1 that counts connections, complete requests and any byte a client writes
    // after its handshake.
    internal sealed class Door : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly X509Certificate2 certificate;
        private readonly Func<Seen, Answer> answerFor;
        private readonly Task loop;
        private int accepted, finished, requests, bytesAfter;
        public readonly ConcurrentQueue<Seen> Seen = new();
        public int Accepted => Volatile.Read(ref accepted);
        public int Requests => Volatile.Read(ref requests);
        public int BytesAfterHandshake => Volatile.Read(ref bytesAfter);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public string Url => $"https://127.0.0.1:{Port}/v1/reports";

        public Door(X509Certificate2 certificate, Answer answer) : this(certificate, _ => answer) { }

        /// <summary>A door that answers each request by what it asked (a check and a report on one connection
        /// code).</summary>
        public Door(X509Certificate2 certificate, Func<Seen, Answer> answerFor)
        {
            this.certificate = certificate;
            this.answerFor = answerFor;
            listener.Start();
            loop = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch (Exception) { return; }
                Interlocked.Increment(ref accepted);
                _ = ServeAsync(client);
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using (client)
                await using (var tls = new SslStream(client.GetStream()))
                {
                    using var bound = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    bound.CancelAfter(Deadline);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, bound.Token);
                    var buffer = new byte[16 * 1024 + 4096];
                    var length = 0;
                    var headEnd = -1;
                    while (headEnd < 0)
                    {
                        var read = await tls.ReadAsync(buffer.AsMemory(length), bound.Token);
                        if (read == 0) return;
                        Interlocked.Add(ref bytesAfter, read);
                        length += read;
                        headEnd = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
                    }
                    var lines = Encoding.ASCII.GetString(buffer, 0, headEnd).Split("\r\n");
                    var first = lines[0].Split(' ');
                    var headers = lines.Skip(1).Select(line => line.Split(':', 2))
                        .ToDictionary(pair => pair[0].Trim().ToLowerInvariant(), pair => pair[1].Trim());
                    var bodyLength = headers.TryGetValue("content-length", out var declared) ? int.Parse(declared) : 0;
                    // The body in an array of its own, so a file's upload fits (the checks send a few hundred KB at
                    // most).
                    var raw = new byte[bodyLength];
                    var have = Math.Min(length - (headEnd + 4), bodyLength);
                    buffer.AsSpan(headEnd + 4, have).CopyTo(raw);
                    while (have < bodyLength)
                    {
                        var read = await tls.ReadAsync(raw.AsMemory(have), bound.Token);
                        if (read == 0) return;
                        Interlocked.Add(ref bytesAfter, read);
                        have += read;
                    }
                    var seen = new Seen(first[0], first[1], headers, Encoding.UTF8.GetString(raw)) { Raw = raw };
                    Seen.Enqueue(seen);
                    Interlocked.Increment(ref requests);
                    var answer = answerFor(seen);
                    // Status 0: the request was taken in and the connection closed with no answer, an answer lost.
                    if (answer.Status == 0) return;
                    var body = answer.Bytes ?? Encoding.UTF8.GetBytes(answer.Body);
                    var head = new StringBuilder($"HTTP/1.1 {answer.Status} {Reason(answer.Status)}\r\nContent-Length: {answer.Length ?? body.Length}\r\nConnection: close\r\n");
                    if (body.Length > 0 && answer.Bytes is null) head.Append("Content-Type: application/json\r\n");
                    foreach (var (name, value) in answer.Headers) head.Append($"{name}: {value}\r\n");
                    head.Append("\r\n");
                    await tls.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), bound.Token);
                    await tls.WriteAsync(body, bound.Token);
                    await tls.FlushAsync(bound.Token);
                }
            }
            catch (Exception) { }
            finally { Interlocked.Increment(ref finished); }
        }

        private static string Reason(int status) => status switch
        {
            200 => "OK", 202 => "Accepted", 204 => "No Content", 302 => "Found", 400 => "Bad Request", 404 => "Not Found",
            409 => "Conflict", 429 => "Too Many Requests", 503 => "Service Unavailable", _ => "Status",
        };

        // Every accepted connection has been served or closed; a connection still in the backlog shows as accepted
        // after a moment, so this waits that moment too.
        public async Task SettledAsync()
        {
            // Fixed: a connection still in the listener's backlog is not counted as accepted yet, and nothing signals it.
            await Task.Delay(30);
            await Until(() => Volatile.Read(ref finished) >= Accepted, "the door's connections to be served or closed");
            Check(Volatile.Read(ref finished) == Accepted, "the door's connections settled");
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            try { await loop; } catch (Exception) { }
            stop.Dispose();
        }
    }
}
