using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using Door = HermesReportChecks.Door;
using Rig = HermesReportChecks.Rig;

// The setup command's two halves run for real against a loopback server (HermesReportChecks' door over a fake Hermes):
// install.py, as the server serves it, with the real CPython against a scratch Hermes home and a stand-in `hermes`
// command that only records what it was asked; and the command itself, in PowerShell with curl.exe (the Windows
// server's) and in Git's sh with its curl (the Linux one's, which here stops where it would look for Hermes, as this PC
// has none). Nothing here reaches a real Hermes, a real profile or Docker: the PATH each child gets holds only the
// stand-in, Python and the system's own tools.
internal static class HermesSetupScriptChecks
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(4);
    private const string Profile = "mltest";
    // The server gateway that serves every profile, without --yes so Hermes refuses while a chat runs (install.py,
    // restart_hermes).
    private const string RestartCall = "-p default gateway restart --all --detach\n";

    private const string FakeHermes = """
import os, sys
here = os.path.dirname(os.path.abspath(__file__))
with open(os.path.join(here, "calls.txt"), "a", encoding="utf-8") as f:
    f.write(" ".join(sys.argv[1:]) + ("  MLSETUP" if "MLSETUP" in os.environ else "") + "\n")
restart = "gateway" in sys.argv
exit_file = os.path.join(here, "exit-restart.txt" if restart else "exit.txt")
code = int(open(exit_file).read()) if os.path.exists(exit_file) else 0
if restart and code == 1:
    # As Hermes refuses: it names the running work, which the installer must never show.
    print("Refusing to restart the gateway: 1 live session(s) would be interrupted.")
    print("  - background task: private goal text for a test")
    sys.exit(1)
if restart and code == 9:
    # As Hermes under s6 when a gateway won't restart: a line marked U+2717, and exit 0.
    sys.stdout.buffer.write("\x1b[31m✗ Could not restart gateway-default: test\x1b[0m\n".encode("utf-8"))
    sys.exit(0)
if code:
    print("plugin enable failed for a test")
sys.exit(code)
""";

    private const string Config = "# Hermes settings for this profile\nmodel: test-model  # the model\n\nterminal:\n  backend: local   # where commands run\n"
        + "  env_passthrough:\n    - GITHUB_TOKEN  # for git\n# kept between blocks\ncron:\n  wrap_response: true\n";

    public static async Task RunAsync()
    {
        var root = HermesReportScriptChecks.RepositoryRoot();
        var python = HermesReportScriptChecks.FindPython(root);
        if (python is null)
        {
            if (Environment.GetEnvironmentVariable("MESSAGELINK_REQUIRE_PYTHON") == "1")
                throw new Exception("Python is required (MESSAGELINK_REQUIRE_PYTHON=1) and none is under .local\\toolchains\\python");
            Console.WriteLine("SKIP The reports' setup installer against a scratch Hermes (no Python under .local\\toolchains\\python)");
            return;
        }
        await SelfTestAsync(python, root);
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        // Each scenario a minute later on the backend's clock, so the checks each run makes keep within the profile's
        // minute allowance.
        foreach (var scenario in new Func<string, Rig, Door, Task>[] { FullRunAsync, RefusalsAsync, AddressesAsync, LostAnswerAsync, DefaultProfileAsync, AddAsync, AddDefaultAsync })
        {
            rig.Clock.Now += TimeSpan.FromMinutes(1);
            await scenario(python, rig, door);
        }
        await PowerShellAsync(python, rig);
        await ShellAsync(root, python);
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesSetupScriptChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // ---- A scratch Hermes ----

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-setup-" + Guid.NewGuid().ToString("N")[..12]);
        public string Home => Path.Combine(Root, "hermes");
        public string Bin => Path.Combine(Root, "bin");
        public string Hermes => Path.Combine(Bin, "hermes.cmd");
        public string Installer => Path.Combine(Root, "installer", "install.py");
        public string Folder(string profile = Profile) => profile == "default" ? Home : Path.Combine(Home, "profiles", profile);
        public string Calls => File.Exists(Path.Combine(Bin, "calls.txt")) ? File.ReadAllText(Path.Combine(Bin, "calls.txt")).Replace("\r\n", "\n", StringComparison.Ordinal) : "";

        public Scratch(string python, string? config = Config, string? env = "OPENAI_API_KEY=sk-test-not-real\nMESSAGE_LINK_REPORTS=mlrc1.old\n")
        {
            Directory.CreateDirectory(Folder());
            if (config is not null) File.WriteAllText(Path.Combine(Folder(), "config.yaml"), config);
            if (env is not null) File.WriteAllText(Path.Combine(Folder(), ".env"), env);
            Directory.CreateDirectory(Bin);
            File.WriteAllText(Path.Combine(Bin, "fake_hermes.py"), FakeHermes);
            File.WriteAllText(Hermes, $"@\"{python}\" -I -B \"{Path.Combine(Bin, "fake_hermes.py")}\" %*\r\n");
            // The installer as the server serves it, in a folder of its own.
            Directory.CreateDirectory(Path.GetDirectoryName(Installer)!);
            File.WriteAllBytes(Installer, ReportInstaller.Python);
        }

        public string Read(string relative, string profile = Profile) => File.ReadAllText(Path.Combine(Folder(profile), relative));
        public bool Has(string relative, string profile = Profile) => File.Exists(Path.Combine(Folder(profile), relative));

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record Ran(int Exit, string Out, string Err, ProcessStartInfo Start);

    private static async Task<Ran> StartAsync(string file, IEnumerable<string> args, IDictionary<string, string?> environment, string? stdin = null, TimeSpan? deadline = null)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var name in new[] { "MLSETUP", "HERMES_HOME", "MESSAGELINK_CODE", "MESSAGE_LINK_REPORTS", "API_SERVER_KEY", "API_SERVER_HOST", "API_SERVER_PORT" }) start.Environment.Remove(name);
        foreach (var (name, value) in environment) start.Environment[name] = value;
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
        using var timer = new CancellationTokenSource(deadline ?? Deadline);
        try { await process.WaitForExitAsync(timer.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new Exception($"{Path.GetFileName(file)} ran past {(deadline ?? Deadline).TotalSeconds:0} s and was stopped: {await output} {await error}");
        }
        var ran = new Ran(process.ExitCode, await output, await error, start);
        // No code, token or connection code is ever printed, and none is ever in a command line.
        foreach (var secret in new[] { "mls1_", "mlr1_", "mlrc1." })
        {
            Check(!ran.Out.Contains(secret, StringComparison.Ordinal) && !ran.Err.Contains(secret, StringComparison.Ordinal), secret + " printed: " + ran.Out + ran.Err);
            Check(start.ArgumentList.All(arg => !arg.Contains(secret, StringComparison.Ordinal)), secret + " in a command line");
        }
        Check(!ran.Out.Contains("Traceback", StringComparison.Ordinal) && !ran.Err.Contains("Traceback", StringComparison.Ordinal), "a Python traceback: " + ran.Out + ran.Err);
        return ran;
    }

    private static Task<Ran> InstallAsync(string python, Scratch scratch, string code, Door door, params string[] addresses) =>
        StartAsync(python, ["-I", "-B", scratch.Installer, "--hermes", scratch.Hermes, Profile, door.Host.Fingerprint, .. addresses.Length > 0 ? addresses : [$"127.0.0.1:{door.Host.Port}"]],
            new Dictionary<string, string?> { ["MLSETUP"] = code, ["HERMES_HOME"] = scratch.Home });

    // The connection code in a profile's .env: one line, under the one name.
    private static (Uri Url, string Sha256, string Token) EnvCode(Scratch scratch, string profile = Profile)
    {
        // The same code under two names: the plugin's (a platform secret Hermes keeps from commands) and the one
        // commands get.
        var lines = scratch.Read(".env", profile).Split('\n').Where(line => line.Contains("MESSAGELINK_CODE=", StringComparison.Ordinal) || line.Contains("MESSAGE_LINK_REPORTS=", StringComparison.Ordinal)).ToArray();
        Check(lines.Length == 2 && lines[0].StartsWith("MESSAGELINK_CODE=mlrc1.", StringComparison.Ordinal) && lines[1] == "MESSAGE_LINK_REPORTS=" + lines[0]["MESSAGELINK_CODE=".Length..],
            ".env's code lines: " + lines.Length);
        return AgentReportCode.Read(lines[0]["MESSAGELINK_CODE=".Length..]) ?? throw new Exception("The code in .env isn't one the server's reader takes");
    }

    // Nowhere in the profile is the setup code written.
    private static void NoSetupCode(Scratch scratch)
    {
        foreach (var file in Directory.GetFiles(scratch.Home, "*", SearchOption.AllDirectories))
            Check(!File.ReadAllText(file).Contains("mls1_", StringComparison.Ordinal), "the setup code in " + Path.GetFileName(file));
    }

    // ---- install.py ----

    private static async Task FullRunAsync(string python, Rig rig, Door door)
    {
        using var scratch = new Scratch(python);
        var issued = rig.Backend.IssueSetupCode(Profile);
        var run = await InstallAsync(python, scratch, issued.Code, door);
        Check(run.Exit == 0 && run.Out.TrimEnd().EndsWith("Done. mltest can now message you first.", StringComparison.Ordinal), $"exit {run.Exit}: {run.Out}");
        Check(run.Out.Contains("Hermes reaches the server at 127.0.0.1:" + door.Host.Port, StringComparison.Ordinal) && run.Out.Contains("Hermes restarted.", StringComparison.Ordinal), run.Out);
        foreach (var place in new[] { "scripts/ml-report", "scripts/mlreport_client.py", "skills/message-link-reports/SKILL.md", "plugins/messagelink/plugin.yaml", "plugins/messagelink/__init__.py",
            "plugins/messagelink/adapter.py", "plugins/messagelink/mlreport_client.py", "plugins/messagelink/README.md", "plugins/messagelink/LICENSE" })
            Check(scratch.Has(place), place);
        Check(scratch.Read("scripts/ml-report") == File.ReadAllText(Path.Combine(HermesReportScriptChecks.RepositoryRoot(), "integrations", "hermes-messagelink", "ml-report")), "ml-report as in the repository");
        var env = scratch.Read(".env");
        Check(env.StartsWith("OPENAI_API_KEY=sk-test-not-real\n", StringComparison.Ordinal) && !env.Contains("mlrc1.old", StringComparison.Ordinal), ".env's other lines kept, the old code gone: " + env.Length);
        var (url, sha, token) = EnvCode(scratch);
        Check(url.AbsoluteUri == $"https://127.0.0.1:{door.Host.Port}/v1/reports" && sha == door.Host.Fingerprint, "the code's address and pin");
        Check((await door.CheckAsync(token)).Status == HttpStatusCode.NoContent && rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Done, "the token is the server's");
        var config = scratch.Read("config.yaml");
        Check(config.StartsWith(Config.Replace("    - GITHUB_TOKEN  # for git\n", "    - GITHUB_TOKEN  # for git\n    - MESSAGE_LINK_REPORTS\n", StringComparison.Ordinal), StringComparison.Ordinal)
            && config.EndsWith("\nmessagelink:\n  gateway_restart_notification: false\n", StringComparison.Ordinal), "config.yaml kept its comments: " + config);
        Check(scratch.Calls == "-p mltest plugins enable messagelink\n" + RestartCall, "the plugin enabled and Hermes restarted, without the setup code: " + scratch.Calls);
        Check(!scratch.Has(".messagelink-setup"), "the setup's own file removed");
        NoSetupCode(scratch);
        Console.WriteLine("PASS Hermes setup installer: one run places the files, sets the code as MESSAGELINK_CODE and MESSAGE_LINK_REPORTS (other lines kept), enables the plugin, edits config.yaml keeping its comments, checks the server's token and restarts Hermes");

        // Again with a new code: the code changes, nothing else does.
        var configBefore = scratch.Read("config.yaml");
        var second = rig.Backend.IssueSetupCode(Profile).Code;
        var again = await InstallAsync(python, scratch, second, door);
        Check(again.Exit == 0 && again.Out.Contains("config.yaml: already set.", StringComparison.Ordinal), $"again: {again.Exit} {again.Out}");
        var (_, _, token2) = EnvCode(scratch);
        Check(token2 != token && scratch.Read("config.yaml") == configBefore, "a new token, config.yaml unchanged");
        Check((await door.CheckAsync(token)).Refused && (await door.CheckAsync(token2)).Status == HttpStatusCode.NoContent, "the old token stopped");
        // The same command once more: already used, and the profile keeps its working code. A command replaced since is
        // one the server no longer knows.
        var used = await InstallAsync(python, scratch, second, door);
        Check(used.Exit == 1 && used.Out.Contains("already used", StringComparison.Ordinal) && EnvCode(scratch).Token == token2, $"a used command: {used.Exit} {used.Out}");
        var replaced = await InstallAsync(python, scratch, issued.Code, door);
        Check(replaced.Exit == 2 && replaced.Out.Contains("or the command has expired or was replaced", StringComparison.Ordinal) && EnvCode(scratch).Token == token2, $"a replaced command: {replaced.Exit} {replaced.Out}");
        Console.WriteLine("PASS Hermes setup installer: run again with a new code it replaces only the code; a used or replaced command is refused and changes nothing");

        // A profile set up with one name (research): MESSAGELINK_CODE alone in .env and in env_passthrough, where
        // Hermes refuses it. New code adds the name commands get, takes the refused one out of the passthrough, and
        // restarts Hermes.
        using (var earlier = new Scratch(python, config: "terminal:\n  env_passthrough:\n    - MESSAGELINK_CODE\nmessagelink:\n  gateway_restart_notification: false\n",
            env: "MESSAGELINK_CODE=mlrc1.earlier\n"))
        {
            var upgraded = await InstallAsync(python, earlier, rig.Backend.IssueSetupCode(Profile).Code, door);
            Check(upgraded.Exit == 0 && upgraded.Out.TrimEnd().EndsWith("Done. mltest can now message you first.", StringComparison.Ordinal), $"an earlier setup: {upgraded.Exit} {upgraded.Out}");
            Check(earlier.Read("config.yaml") == "terminal:\n  env_passthrough:\n    - MESSAGE_LINK_REPORTS\nmessagelink:\n  gateway_restart_notification: false\n", "the passthrough: " + earlier.Read("config.yaml"));
            Check((await door.CheckAsync(EnvCode(earlier).Token)).Status == HttpStatusCode.NoContent && earlier.Calls.EndsWith(RestartCall, StringComparison.Ordinal), "both names, Hermes restarted");
        }
        Console.WriteLine("PASS Hermes setup installer: a profile set up with MESSAGELINK_CODE alone gets MESSAGE_LINK_REPORTS for commands, and the refused name leaves env_passthrough");
    }

    private static async Task RefusalsAsync(string python, Rig rig, Door door)
    {
        // config.yaml it can't edit with certainty: refused before anything changes, and the code still waits.
        using (var scratch = new Scratch(python, config: "terminal:\n\tbackend: local\n"))
        {
            // A profile whose reports already work keeps its code through a refusal.
            var working = await rig.Backend.IssueReportTokenAsync(Profile);
            var envBefore = scratch.Read(".env");
            var issued = rig.Backend.IssueSetupCode(Profile);
            var run = await InstallAsync(python, scratch, issued.Code, door);
            Check(run.Exit == 2 && run.Out.Contains("config.yaml wasn't changed: it uses tabs for indentation", StringComparison.Ordinal) && run.Out.Contains("gateway_restart_notification: false", StringComparison.Ordinal),
                $"tabs: {run.Exit} {run.Out}");
            Check(scratch.Read(".env") == envBefore && !scratch.Has("scripts/ml-report") && scratch.Calls.Length == 0 && rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Waiting
                && (await door.CheckAsync(working)).Status == HttpStatusCode.NoContent, "nothing changed, the code still waits, the working code still works");
            File.WriteAllText(Path.Combine(scratch.Folder(), "config.yaml"), "terminal:\n  a: 1\nterminal:\n  b: 2\n");
            var twice = await InstallAsync(python, scratch, issued.Code, door);
            Check(twice.Exit == 2 && twice.Out.Contains("appears twice", StringComparison.Ordinal), "a key twice: " + twice.Out);
            // .env it can't rewrite with certainty, too.
            File.WriteAllText(Path.Combine(scratch.Folder(), "config.yaml"), Config);
            File.WriteAllText(Path.Combine(scratch.Folder(), ".env"), "KEY=\"never closed\nOTHER=1\n");
            var quoted = await InstallAsync(python, scratch, issued.Code, door);
            Check(quoted.Exit == 2 && quoted.Out.Contains(".env has a quoted value that isn't closed", StringComparison.Ordinal) && scratch.Calls.Length == 0, "an unclosed quote in .env: " + quoted.Out);
        }
        Console.WriteLine("PASS Hermes setup installer: config.yaml or .env it can't edit with certainty is refused before anything changes, and a working code keeps working");

        // Hermes can't enable the plugin: it stops there and says so, with the settings already in place; the same
        // command then finishes.
        using (var scratch = new Scratch(python))
        {
            File.WriteAllText(Path.Combine(scratch.Bin, "exit.txt"), "3");
            var issued = rig.Backend.IssueSetupCode(Profile);
            var run = await InstallAsync(python, scratch, issued.Code, door);
            Check(run.Exit == 1 && run.Out.Contains("Hermes couldn't enable the plugin (exit 3)", StringComparison.Ordinal) && run.Out.Contains("plugin enable failed for a test", StringComparison.Ordinal)
                && run.Out.Contains("run the same command again to finish", StringComparison.Ordinal), $"enable failed: {run.Exit} {run.Out}");
            Check(scratch.Read("config.yaml").Contains("gateway_restart_notification: false", StringComparison.Ordinal) && scratch.Has(".messagelink-setup")
                && !run.Out.Contains("can now message you first", StringComparison.Ordinal) && !run.Out.Contains("Check passed", StringComparison.Ordinal), "stopped at the plugin, notices already off");
            var token = EnvCode(scratch).Token;
            File.Delete(Path.Combine(scratch.Bin, "exit.txt"));
            var again = await InstallAsync(python, scratch, issued.Code, door);
            Check(again.Exit == 0 && EnvCode(scratch).Token == token && !scratch.Has(".messagelink-setup") && (await door.CheckAsync(token)).Status == HttpStatusCode.NoContent,
                $"finished by the same command: {again.Exit} {again.Out}");
        }
        Console.WriteLine("PASS Hermes setup installer: when Hermes can't enable the plugin it stops there, with Hermes's own words and the notices already off, and the same command finishes it");

        // Hermes refuses the restart while a chat runs: the setup is done and kept, Hermes's words are shown, and the
        // output says to restart Hermes.
        using (var scratch = new Scratch(python))
        {
            File.WriteAllText(Path.Combine(scratch.Bin, "exit-restart.txt"), "1");
            var issued = rig.Backend.IssueSetupCode(Profile);
            var run = await InstallAsync(python, scratch, issued.Code, door);
            Check(run.Exit == 0 && run.Out.Contains("Hermes didn't restart: a chat or job is running in it.", StringComparison.Ordinal)
                && !run.Out.Contains("private goal text", StringComparison.Ordinal) && !run.Out.Contains("Refusing", StringComparison.Ordinal)
                && run.Out.TrimEnd().EndsWith("Until then, mltest can't message you first.", StringComparison.Ordinal) && !run.Out.Contains("can now message you first", StringComparison.Ordinal),
                $"restart refused: {run.Exit} {run.Out}");
            Check(!scratch.Has(".messagelink-setup") && scratch.Calls == "-p mltest plugins enable messagelink\n" + RestartCall
                && (await door.CheckAsync(EnvCode(scratch).Token)).Status == HttpStatusCode.NoContent, "set up all the same: " + scratch.Calls);

            // Under s6 Hermes reports a gateway it couldn't restart and still exits 0: not taken for a restart.
            File.WriteAllText(Path.Combine(scratch.Bin, "exit-restart.txt"), "9");
            var quiet = await InstallAsync(python, scratch, rig.Backend.IssueSetupCode(Profile).Code, door);
            Check(quiet.Exit == 0 && quiet.Out.Contains("Hermes didn't restart (exit 0).", StringComparison.Ordinal) && !quiet.Out.Contains("Could not restart", StringComparison.Ordinal)
                && !quiet.Out.Contains("Hermes restarted.", StringComparison.Ordinal) && quiet.Out.TrimEnd().EndsWith("Until then, mltest can't message you first.", StringComparison.Ordinal),
                $"a failure reported with exit 0: {quiet.Exit} {quiet.Out}");
        }
        Console.WriteLine("PASS Hermes setup installer: when Hermes won't restart (a chat is running, or a failure it reports with exit 0) the setup stays done, says to restart Hermes, and never shows what Hermes said about the running work");

        // One setup at a time for a profile. (Windows's byte-range lock here and the installer's are the same kind; on
        // Linux, the self-test checks flock.)
        if (!OperatingSystem.IsWindows()) return;
        using (var scratch = new Scratch(python))
        {
            using var held = new FileStream(Path.Combine(scratch.Folder(), ".messagelink-setup.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            held.Lock(0, 1);
            var issued = rig.Backend.IssueSetupCode(Profile);
            var run = await InstallAsync(python, scratch, issued.Code, door);
            Check(run.Exit == 1 && run.Out.Contains("Another setup is running for this profile", StringComparison.Ordinal) && !scratch.Has("scripts/ml-report")
                && rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Waiting, $"while another runs: {run.Exit} {run.Out}");
        }
        Console.WriteLine("PASS Hermes setup installer: a second setup of the same profile at once is refused before anything changes");
    }

    private static async Task AddressesAsync(string python, Rig rig, Door door)
    {
        // Every address refused or unreachable: the fix named, nothing changed, the code not used.
        await using var away = await Door.StartAsync(rig, home: _ => false);
        // An address where nothing answers: a listener that hangs up at once (a closed loopback port takes Windows
        // about 2 s to refuse).
        using var hangUp = new TcpListener(IPAddress.Loopback, 0);
        hangUp.Start();
        using var stopHangUp = new CancellationTokenSource();
        var hanging = Task.Run(async () =>
        {
            while (!stopHangUp.IsCancellationRequested)
                try { (await hangUp.AcceptTcpClientAsync(stopHangUp.Token)).Dispose(); }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
        });
        var dead = "127.0.0.1:" + ((IPEndPoint)hangUp.LocalEndpoint).Port;
        using var scratch = new Scratch(python, env: null);
        var issued = rig.Backend.IssueSetupCode(Profile);
        // Pinned to the away door's certificate: it answers and refuses; the main door, with another certificate, is
        // passed over before a byte is sent.
        var run = await StartAsync(python, ["-I", "-B", scratch.Installer, "--hermes", scratch.Hermes, Profile, away.Host.Fingerprint, $"127.0.0.1:{away.Host.Port}", $"127.0.0.1:{door.Host.Port}", dead],
            new Dictionary<string, string?> { ["MLSETUP"] = issued.Code, ["HERMES_HOME"] = scratch.Home });
        Check(run.Exit == 2 && run.Out.Contains($"127.0.0.1:{away.Host.Port}: the server answered but refused this connection.", StringComparison.Ordinal)
            && run.Out.Contains($"127.0.0.1:{door.Host.Port}: another server answered.", StringComparison.Ordinal)
            && run.Out.Contains(dead + ": can't connect", StringComparison.Ordinal) && run.Out.Contains("put both containers on one Docker network", StringComparison.Ordinal), $"no address: {run.Exit} {run.Out}");
        Check(!scratch.Has(".env") && !scratch.Has("scripts/ml-report") && rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Waiting, "nothing changed");
        var unshared = await StartAsync(python, ["-I", "-B", scratch.Installer, "--hermes", scratch.Hermes, "--no-shared-network", Profile, door.Host.Fingerprint, dead],
            new Dictionary<string, string?> { ["MLSETUP"] = issued.Code, ["HERMES_HOME"] = scratch.Home });
        Check(unshared.Exit == 2 && unshared.Out.Contains("don't share a Docker network", StringComparison.Ordinal), "the host's finding: " + unshared.Out);
        // The address the profile's current code names is tried first, before the command's.
        File.WriteAllText(Path.Combine(scratch.Folder(), ".env"), "MESSAGELINK_CODE=" + AgentReportCode.Build(new Uri($"https://127.0.0.1:{door.Host.Port}/v1/reports"), door.Host.Fingerprint, AgentReportRules.NewToken()) + "\n");
        var kept = await InstallAsync(python, scratch, issued.Code, door, dead);
        Check(kept.Exit == 0 && kept.Out.Contains("Hermes reaches the server at 127.0.0.1:" + door.Host.Port, StringComparison.Ordinal) && !kept.Out.Contains(dead + ":", StringComparison.Ordinal),
            $"the current code's address first: {kept.Exit} {kept.Out}");
        stopHangUp.Cancel();
        hangUp.Stop();
        await hanging;

        using var fresh = new Scratch(python, env: null);
        // A server with another certificate gets no request byte; a redirect is an answer, never followed.
        using (var otherCertificate = HermesReportScriptChecks.Certificate("someone-else"))
        await using (var stranger = new HermesReportScriptChecks.Door(otherCertificate, new HermesReportScriptChecks.Answer(204, "")))
        {
            var passedOver = await StartAsync(python, ["-I", "-B", fresh.Installer, "--hermes", fresh.Hermes, Profile, door.Host.Fingerprint, $"127.0.0.1:{stranger.Port}"],
                new Dictionary<string, string?> { ["MLSETUP"] = rig.Backend.IssueSetupCode(Profile).Code, ["HERMES_HOME"] = fresh.Home });
            await stranger.SettledAsync();
            Check(passedOver.Exit == 2 && passedOver.Out.Contains("another server answered", StringComparison.Ordinal) && stranger.Accepted == 1 && stranger.Requests == 0
                && stranger.BytesAfterHandshake == 0, $"another certificate: {passedOver.Out} accepted={stranger.Accepted} requests={stranger.Requests} bytes={stranger.BytesAfterHandshake}");
        }
        using (var redirectingCertificate = HermesReportScriptChecks.Certificate("redirecting"))
        await using (var redirecting = new HermesReportScriptChecks.Door(redirectingCertificate,
            new HermesReportScriptChecks.Answer(302, "", ("Location", $"https://127.0.0.1:{door.Host.Port}{NetworkServer.SetupProbePath}"))))
        {
            var redirected = await StartAsync(python, ["-I", "-B", fresh.Installer, "--hermes", fresh.Hermes, Profile,
                Convert.ToHexStringLower(redirectingCertificate.GetCertHash(HashAlgorithmName.SHA256)), $"127.0.0.1:{redirecting.Port}"],
                new Dictionary<string, string?> { ["MLSETUP"] = rig.Backend.IssueSetupCode(Profile).Code, ["HERMES_HOME"] = fresh.Home });
            await redirecting.SettledAsync();
            Check(redirected.Exit == 2 && redirected.Out.Contains("the server answered 302", StringComparison.Ordinal) && redirecting.Requests == 1, "a redirect: " + redirected.Out);
        }
        Console.WriteLine("PASS Hermes setup installer: with no address working it names the fix (one Docker network, and the host's finding), changing nothing; the current code's address is tried first");
    }

    private static async Task LostAnswerAsync(string python, Rig rig, Door door)
    {
        // The redemption's answer is lost on the way back, after the server took the token: the installer asks again
        // with the same token's hash, and the server finishes the same setup.
        var lost = 0;
        await using var losing = await Door.StartAsync(rig, loseRedeem: () => Interlocked.Increment(ref lost) == 1);
        using var scratch = new Scratch(python, env: null);
        var run = await InstallAsync(python, scratch, rig.Backend.IssueSetupCode(Profile).Code, losing);
        Check(run.Exit == 0 && lost == 2, $"after a lost answer: {run.Exit} {lost} {run.Out}");
        Check((await door.CheckAsync(EnvCode(scratch).Token)).Status == HttpStatusCode.NoContent && rig.AllLogs().Contains("hermes setup outcome=repeat", StringComparison.Ordinal),
            "the same setup finished");
        Console.WriteLine("PASS Hermes setup installer: a redemption whose answer was lost is asked again with the same token's hash and finishes");

        // A run that stopped after the server took its token (the window closed) is finished by the same command: the
        // token waits in the profile.
        using var crashed = new Scratch(python, env: null);
        var issued = rig.Backend.IssueSetupCode(Profile);
        var token = AgentReportRules.NewToken();
        var setupHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(issued.Code)));
        File.WriteAllText(Path.Combine(crashed.Folder(), ".messagelink-setup"), JsonSerializer.Serialize(new { setup = setupHash, token }));
        Check((await HermesSetupChecks.RedeemAsync(door, issued.Code, token, $"127.0.0.1:{door.Host.Port}")).Status == HttpStatusCode.OK, "the server took the token");
        var finished = await InstallAsync(python, crashed, issued.Code, door);
        Check(finished.Exit == 0 && EnvCode(crashed).Token == token && !crashed.Has(".messagelink-setup"), $"finished by the same command: {finished.Exit} {finished.Out}");
        Console.WriteLine("PASS Hermes setup installer: a run stopped after the server took its token is finished by the same command, with the same token");
    }

    private static async Task DefaultProfileAsync(string python, Rig rig, Door door)
    {
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new(Profile, "key-one"), new("default", "key-default")]);
        using var scratch = new Scratch(python, env: null);
        Directory.CreateDirectory(scratch.Home);
        var run = await StartAsync(python, ["-I", "-B", scratch.Installer, "--hermes", scratch.Hermes, "default", door.Host.Fingerprint, $"127.0.0.1:{door.Host.Port}"],
            new Dictionary<string, string?> { ["MLSETUP"] = rig.Backend.IssueSetupCode("default").Code, ["HERMES_HOME"] = scratch.Home });
        Check(run.Exit == 0 && run.Out.Contains("Hermes restarted.", StringComparison.Ordinal)
            && run.Out.TrimEnd().EndsWith("Done. default can now message you first.", StringComparison.Ordinal), $"default: {run.Exit} {run.Out}");
        // Named even for default: a plain `hermes` follows the profile last chosen with `hermes profile use`.
        Check(scratch.Calls == "-p default plugins enable messagelink\n" + RestartCall && File.Exists(Path.Combine(scratch.Home, ".env")) && File.Exists(Path.Combine(scratch.Home, "scripts", "ml-report")),
            "the default profile is Hermes's home itself: " + scratch.Calls);
        Check(rig.Backend.ReportsState.Single(s => s.Profile == "default").On && rig.Backend.ReportsState.Single(s => s.Profile == Profile).On, "each profile its own");
        Console.WriteLine("PASS Hermes setup installer: the default profile is set up in Hermes's home, enabled with -p default, and Hermes restarted");

        // Without HERMES_HOME, Windows's own default: hermes in %LOCALAPPDATA%.
        if (OperatingSystem.IsWindows())
        {
            using var native = new Scratch(python, env: null);
            var found = await StartAsync(python, ["-I", "-B", native.Installer, "--hermes", native.Hermes, Profile, door.Host.Fingerprint, $"127.0.0.1:{door.Host.Port}"],
                new Dictionary<string, string?> { ["MLSETUP"] = rig.Backend.IssueSetupCode(Profile).Code, ["LOCALAPPDATA"] = native.Root });
            Check(found.Exit == 0 && File.Exists(Path.Combine(native.Folder(), ".env")), $"Windows's default home: {found.Exit} {found.Out}");
            Console.WriteLine("PASS Hermes setup installer: on Windows without HERMES_HOME, the profile is found in Hermes's own default, hermes in %LOCALAPPDATA%");
        }
    }

    // ---- Add an assistant (--add) ----

    /// <summary>Hermes's API server on this computer, as the installer asks it: a profile's key read from its .env on
    /// every request, as Hermes reads a named profile's; a key under 16 characters counts as none; a profile with no
    /// folder is unknown (404).</summary>
    private sealed class LocalApi : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;
        private readonly Func<string, string?> keyOf;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public LocalApi(Func<string, string?> keyOf)
        {
            this.keyOf = keyOf;
            listener.Start();
            loop = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                    catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
                    _ = Task.Run(() => ServeAsync(client));
                }
            });
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    var first = await reader.ReadLineAsync() ?? "";
                    string? presented = null;
                    for (var line = await reader.ReadLineAsync(); !string.IsNullOrEmpty(line); line = await reader.ReadLineAsync())
                        if (line.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase)) presented = line[22..];
                    var path = first.Split(' ') is { Length: >= 2 } parts ? parts[1] : "";
                    var profile = path.StartsWith("/p/", StringComparison.Ordinal) ? path.Split('/')[2] : "default";
                    var key = keyOf(profile);
                    // Without a usable default key Hermes's API server doesn't run at all: nothing answers.
                    if (profile == "default" && key is { Length: > 0 } && key[0] == '\0') return;
                    var (status, body) = key is null ? (404, "{\"error\": \"Unknown or unconfigured profile\"}")
                        : presented == key ? (200, "{\"object\":\"list\",\"data\":[{\"id\":\"" + profile + "\"}]}")
                        : (401, "{\"error\": {\"code\": \"gateway_auth_failed\"}}");
                    var bytes = Encoding.UTF8.GetBytes(body);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
                    await stream.WriteAsync(bytes);
                }
                catch (IOException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            try { await loop; } catch (OperationCanceledException) { }
        }
    }

    // A profile's key as Hermes takes it: API_SERVER_KEY in its .env, 16 characters or more; null when the profile has
    // no folder.
    private static string? KeyIn(Scratch scratch, string profile)
    {
        var folder = scratch.Folder(profile);
        if (!Directory.Exists(folder)) return null;
        var env = Path.Combine(folder, ".env");
        var found = File.Exists(env) ? Regex.Match(File.ReadAllText(env), "^API_SERVER_KEY=(.*?)\r?$", RegexOptions.Multiline) : Match.Empty;
        // As python-dotenv reads it: a quoted value ends at its quote, an unquoted one at whitespace before a #.
        var value = !found.Success ? "" : Regex.Match(found.Groups[1].Value, "^\"([^\"]*)\"|^'([^']*)'") is { Success: true } quoted
            ? quoted.Groups[1].Success ? quoted.Groups[1].Value : quoted.Groups[2].Value
            : Regex.Replace(found.Groups[1].Value, @"\s+#.*", "").Trim();
        return value.Length >= 16 ? value : "\0no usable key";
    }

    // Runs install.py --add as install.sh would hand it the server's address: from its file (it asks on standard input,
    // which gets `answer`), or from standard input itself, as install.sh runs it (it can't ask then). Its output has
    // Python's own line ends, as on Linux, so a list reads the same here.
    private static async Task<Ran> AddRunAsync(string python, Scratch scratch, Door door, string code, int apiPort, string? answer = null, string? environmentKey = null,
        bool fromStdin = false, params string[] extra)
    {
        var ran = await StartAsync(python, [.. fromStdin ? new[] { "-I", "-B", "-" } : ["-I", "-B", scratch.Installer], "--hermes", scratch.Hermes, "--add", .. extra, door.Host.Fingerprint, $"127.0.0.1:{door.Host.Port}"],
            new Dictionary<string, string?> { ["MLSETUP"] = code, ["HERMES_HOME"] = scratch.Home, ["API_SERVER_PORT"] = apiPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["API_SERVER_KEY"] = environmentKey },
            fromStdin ? Encoding.UTF8.GetString(ReportInstaller.Python) : answer);
        return ran with { Out = ran.Out.Replace("\r\n", "\n", StringComparison.Ordinal) };
    }

    private static void MakeProfile(Scratch scratch, string profile, string env)
    {
        Directory.CreateDirectory(scratch.Folder(profile));
        File.WriteAllText(Path.Combine(scratch.Folder(profile), "config.yaml"), Config);
        File.WriteAllText(Path.Combine(scratch.Folder(profile), ".env"), env);
    }

    private static async Task AddAsync(string python, Rig rig, Door door)
    {
        // The server has mltest and default; each scratch Hermes has those two and the profiles made in it.
        string[] Agents() => [.. rig.Backend.State.Agents.Select(a => a.Name)];
        // Hermes (the server's view of it) reads the scratch's .env files; the profile "elsewhere" is another Hermes's,
        // with another key.
        LocalApi Serve(Scratch scratch)
        {
            rig.Hermes.KeyOf = profile => profile == "elsewhere" ? "another-hermes-key-0123" : KeyIn(scratch, profile);
            return new LocalApi(profile => KeyIn(scratch, profile));
        }
        try
        {
            // One profile left: added without asking. A profile without a key gets one in its .env (its other lines
            // kept), Hermes takes it, the server adds the profile and turns reports on, and Hermes restarts once.
            using (var one = new Scratch(python))
            {
                MakeProfile(one, "addtest", "OPENAI_API_KEY=sk-test-not-real\n");
                await using var api = Serve(one);
                var issued = rig.Backend.IssueAddCode();
                var run = await AddRunAsync(python, one, door, issued.Code, api.Port);
                Check(run.Exit == 0 && run.Out.TrimEnd().EndsWith("Done. addtest is ready in Message Link and can message you first.", StringComparison.Ordinal)
                    && run.Out.Contains("Adding addtest to Message Link.", StringComparison.Ordinal) && !run.Out.Contains(PromptText, StringComparison.Ordinal)
                    && run.Out.Contains("addtest: .env: API_SERVER_KEY set to a new key.", StringComparison.Ordinal)
                    && run.Out.Contains("Message Link added addtest and reaches Hermes at http://hermes.test:8642/", StringComparison.Ordinal), $"one left: {run.Exit} {run.Out}");
                var env = one.Read(".env", "addtest");
                var key = Regex.Match(env, "^API_SERVER_KEY=([0-9a-f]{64})$", RegexOptions.Multiline).Groups[1].Value;
                Check(key.Length == 64 && env.StartsWith("OPENAI_API_KEY=sk-test-not-real\nAPI_SERVER_KEY=", StringComparison.Ordinal) && !run.Out.Contains(key, StringComparison.Ordinal), "the new key in .env, never printed");
                Check(rig.Backend.State.Agents.Single(a => a.Name == "addtest") is { HasKey: true, Title: "Addtest" } && rig.Backend.ReportsState.Single(s => s.Profile == "addtest").On
                    && (await door.CheckAsync(EnvCode(one, "addtest").Token)).Status == HttpStatusCode.NoContent && rig.Backend.SetupState(issued.Id)?.Profiles?.SequenceEqual(["addtest"]) == true,
                    "added, reports on");
                Check(one.Calls == "-p addtest plugins enable messagelink\n" + RestartCall && !one.Has(".messagelink-setup", "addtest"), "one restart: " + one.Calls);
                Console.WriteLine("PASS Hermes add installer: the one profile not in Message Link is added without asking: a key made in its .env, Hermes takes it, reports on, one restart");
            }

            // Several left: it lists them and asks. A number not listed changes nothing; the chosen ones are added (a key
            // a profile has is kept, one Hermes can't use replaced), the other is left as it was, and Hermes restarts once.
            using (var several = new Scratch(python))
            {
                MakeProfile(several, "keeper", "API_SERVER_KEY=existing-key-0123456789\n");
                MakeProfile(several, "short", "API_SERVER_KEY=tooshort\n");
                MakeProfile(several, "unpicked", "");
                await using var api = Serve(several);
                var issued = rig.Backend.IssueAddCode();
                var stray = await AddRunAsync(python, several, door, issued.Code, api.Port, "9\n");
                Check(stray.Exit == 2 && stray.Out.Contains("That isn't one of the numbers. Nothing changed.", StringComparison.Ordinal) && several.Read(".env", "short") == "API_SERVER_KEY=tooshort\n"
                    && several.Calls.Length == 0, $"a number not listed: {stray.Exit} {stray.Out}");
                var run = await AddRunAsync(python, several, door, issued.Code, api.Port, "1, 2\n");
                Check(run.Exit == 0 && run.Out.Contains("aren't in Message Link yet:\n  1. keeper\n  2. short\n  3. unpicked\n" + PromptText, StringComparison.Ordinal)
                    && run.Out.Contains("Adding keeper and short to Message Link.", StringComparison.Ordinal)
                    && run.Out.TrimEnd().EndsWith("Done. keeper and short are ready in Message Link and can message you first.", StringComparison.Ordinal), $"two chosen: {run.Exit} {run.Out}");
                Check(run.Out.Contains("keeper: it already has an API key; it is kept.", StringComparison.Ordinal) && several.Read(".env", "keeper").StartsWith("API_SERVER_KEY=existing-key-0123456789\n", StringComparison.Ordinal)
                    && run.Out.Contains("short: its API key is one Hermes can't use", StringComparison.Ordinal) && !several.Read(".env", "short").Contains("tooshort", StringComparison.Ordinal), "keys kept or replaced");
                Check(Agents().Contains("keeper") && Agents().Contains("short") && !Agents().Contains("unpicked") && several.Read(".env", "unpicked") == "" && !several.Has("scripts/ml-report", "unpicked")
                    && several.Calls == "-p keeper plugins enable messagelink\n-p short plugins enable messagelink\n" + RestartCall, "only the chosen, one restart: " + several.Calls);

                // `all` adds every one left.
                MakeProfile(several, "extra", "");
                var all = await AddRunAsync(python, several, door, rig.Backend.IssueAddCode().Code, api.Port, "all\n");
                Check(all.Exit == 0 && all.Out.Contains("  1. extra\n  2. unpicked\n", StringComparison.Ordinal) && all.Out.Contains("Done. extra and unpicked are ready", StringComparison.Ordinal)
                    && Agents().Contains("extra") && Agents().Contains("unpicked"), $"all: {all.Exit} {all.Out}");

                // None left: nothing changes.
                var calls = several.Calls;
                var none = await AddRunAsync(python, several, door, rig.Backend.IssueAddCode().Code, api.Port);
                Check(none.Exit == 0 && none.Out.TrimEnd().EndsWith("Every Hermes profile here is already in Message Link. Nothing changed.", StringComparison.Ordinal) && several.Calls == calls,
                    $"none left: {none.Exit} {none.Out}");
            }
            Console.WriteLine("PASS Hermes add installer: several profiles left are listed and asked for; the numbers chosen, or all, are added with one restart; a number not listed or none left changes nothing");

            // Run from standard input, as install.sh runs it: it lists the profiles and exits 3, changing nothing, and
            // takes the person's answer from --choice on the next run.
            using (var piped = new Scratch(python))
            {
                MakeProfile(piped, "first", "");
                MakeProfile(piped, "second", "");
                await using var api = Serve(piped);
                var issued = rig.Backend.IssueAddCode();
                var asked = await AddRunAsync(python, piped, door, issued.Code, api.Port, fromStdin: true);
                Check(asked.Exit == 3 && asked.Out.TrimEnd().EndsWith("  1. first\n  2. second", StringComparison.Ordinal) && asked.Err.TrimEnd() == "ML_OFFER first,second"
                    && piped.Read(".env", "first") == "" && piped.Calls.Length == 0, $"asks through install.sh: {asked.Exit} {asked.Out}");
                // The numbers mean the list install.sh was shown: one naming a profile no longer left changes nothing.
                var stale = await AddRunAsync(python, piped, door, issued.Code, api.Port, fromStdin: true, extra: ["--choice", "1", "--offered", "gone,first,second"]);
                Check(stale.Exit == 2 && stale.Out.Contains("The profiles changed while you chose. Run the command again. Nothing changed.", StringComparison.Ordinal)
                    && piped.Read(".env", "first") == "" && piped.Calls.Length == 0, $"a list that changed: {stale.Exit} {stale.Out}");
                var chosen = await AddRunAsync(python, piped, door, issued.Code, api.Port, fromStdin: true, extra: ["--choice", "3", "--offered", "gone,first,second"]);
                Check(chosen.Exit == 0 && chosen.Out.Contains("Done. second is ready", StringComparison.Ordinal) && Agents().Contains("second") && !Agents().Contains("first"),
                    $"the answer from install.sh: {chosen.Exit} {chosen.Out}");
            }
            Console.WriteLine("PASS Hermes add installer: run from standard input it lists the profiles and exits 3 with nothing changed, then adds those --choice names from the list shown; a choice no longer left changes nothing");

            // The server adds the profile but can't save its token (503): the tokens stay where Hermes runs, and the same
            // command finishes the same profile.
            using (var unsaved = new Scratch(python))
            {
                MakeProfile(unsaved, "unsaved", "");
                await using var api = Serve(unsaved);
                var issued = rig.Backend.IssueAddCode();
                var blocker = Path.Combine(rig.Root, "reports.protected.tmp");
                Directory.CreateDirectory(blocker);
                Ran failed;
                try { failed = await AddRunAsync(python, unsaved, door, issued.Code, api.Port); }
                finally { Directory.Delete(blocker); }
                Check(failed.Exit == 1 && failed.Out.Contains("The server isn't ready", StringComparison.Ordinal) && unsaved.Has(".messagelink-setup", "unsaved"),
                    $"a token the server couldn't save: {failed.Exit} {failed.Out}");
                var again = await AddRunAsync(python, unsaved, door, issued.Code, api.Port);
                Check(again.Exit == 0 && again.Out.Contains("Finishing this command's earlier run for unsaved.", StringComparison.Ordinal)
                    && again.Out.TrimEnd().EndsWith("Done. unsaved is ready in Message Link and can message you first.", StringComparison.Ordinal)
                    && rig.Backend.ReportsState.Single(s => s.Profile == "unsaved").On, $"finished by the same command: {again.Exit} {again.Out}");
            }
            Console.WriteLine("PASS Hermes add installer: when the server can't save the tokens, they stay, and the same command finishes the same profiles");

            // A quoted key with a comment after a tab is read as Hermes reads it, and kept.
            using (var commented = new Scratch(python))
            {
                MakeProfile(commented, "commented", "API_SERVER_KEY=\"existing-key-0123456789\"\t# for the phone\n");
                await using var api = Serve(commented);
                var run = await AddRunAsync(python, commented, door, rig.Backend.IssueAddCode().Code, api.Port);
                Check(run.Exit == 0 && run.Out.Contains("commented: it already has an API key; it is kept", StringComparison.Ordinal)
                    && commented.Read(".env", "commented").StartsWith("API_SERVER_KEY=\"existing-key-0123456789\"\t# for the phone\n", StringComparison.Ordinal),
                    $"a quoted key with a comment: {run.Exit} {run.Out}");
            }
            // A key Hermes takes but Message Link can't send (a space in it): never replaced, and nothing changes.
            using (var spacedScratch = new Scratch(python))
            {
                MakeProfile(spacedScratch, "spaced", "API_SERVER_KEY=a passphrase with spaces 0123\n");
                await using var api = Serve(spacedScratch);
                var spacedCode = rig.Backend.IssueAddCode();
                var spaced = await AddRunAsync(python, spacedScratch, door, spacedCode.Code, api.Port);
                Check(spaced.Exit == 2 && spaced.Out.Contains("spaces or other characters Message Link can't send", StringComparison.Ordinal)
                    && spacedScratch.Read(".env", "spaced") == "API_SERVER_KEY=a passphrase with spaces 0123\n" && rig.Backend.SetupState(spacedCode.Id)?.Phase == AgentSetupPhase.Waiting,
                    $"a key with spaces: {spaced.Exit} {spaced.Out}");
            }
            Console.WriteLine("PASS Hermes add installer: a key the profile has is kept, read as Hermes reads .env; one Message Link can't send stops with nothing changed");

            // Hermes's API server not answering here: it says so, and the server adds nothing.
            using (var quietScratch = new Scratch(python))
            {
                MakeProfile(quietScratch, "quiet", "");
                using var hangUp = new TcpListener(IPAddress.Loopback, 0);
                hangUp.Start();
                using var stopHangUp = new CancellationTokenSource();
                var hanging = Task.Run(async () =>
                {
                    while (!stopHangUp.IsCancellationRequested)
                        try { (await hangUp.AcceptTcpClientAsync(stopHangUp.Token)).Dispose(); }
                        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
                });
                var quietCode = rig.Backend.IssueAddCode();
                var quiet = await AddRunAsync(python, quietScratch, door, quietCode.Code, ((IPEndPoint)hangUp.LocalEndpoint).Port);
                stopHangUp.Cancel();
                hangUp.Stop();
                await hanging;
                Check(quiet.Exit == 2 && quiet.Out.Contains("isn't answering on port", StringComparison.Ordinal) && quiet.Out.Contains("Check that Hermes is running", StringComparison.Ordinal)
                    && rig.Backend.SetupState(quietCode.Id)?.Phase == AgentSetupPhase.Waiting && !quietScratch.Has("scripts/ml-report", "quiet"), $"no API server: {quiet.Exit} {quiet.Out}");
            }

            // The server reaches a Hermes that refuses the key: it says what to change, nothing is added or placed, and
            // the next run asks again rather than finishing this one.
            using (var elsewhereScratch = new Scratch(python))
            {
                MakeProfile(elsewhereScratch, "elsewhere", "");
                await using var api = Serve(elsewhereScratch);
                var elsewhere = await AddRunAsync(python, elsewhereScratch, door, rig.Backend.IssueAddCode().Code, api.Port);
                Check(elsewhere.Exit == 2 && elsewhere.Out.Contains("Hermes there refused the API key of elsewhere", StringComparison.Ordinal) && elsewhere.Out.Contains("hermes.test:8642", StringComparison.Ordinal)
                    && !Agents().Contains("elsewhere") && !elsewhereScratch.Has("scripts/ml-report", "elsewhere") && !elsewhereScratch.Has(".messagelink-setup", "elsewhere"),
                    $"refused by the server's Hermes: {elsewhere.Exit} {elsewhere.Out}");
            }

            // No Hermes home here at all.
            using (var empty = new Scratch(python))
            {
                Directory.Delete(empty.Home, true);
                var nothing = await AddRunAsync(python, empty, door, rig.Backend.IssueAddCode().Code, 1);
                Check(nothing.Exit == 2 && nothing.Out.Contains("Hermes has no profiles here", StringComparison.Ordinal), $"no Hermes home: {nothing.Exit} {nothing.Out}");
            }
            Console.WriteLine("PASS Hermes add installer: no API server here, a Hermes at the server's address refusing the key, or no Hermes home stops with what to change and adds nothing");
        }
        finally { rig.Hermes.KeyOf = null; }
    }

    private const string PromptText = "Enter one or more numbers, or all: ";

    private static async Task AddDefaultAsync(string python, Rig rig, Door door)
    {
        // The default profile's key is read when Hermes starts: a new one restarts Hermes before it is checked. (The
        // default profile was set up above, so it goes first.)
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [.. rig.Backend.State.Agents.Where(a => a.Name != "default").Select(a => new HermesProfileInput(a.Name, null))]);
        using var scratch = new Scratch(python, env: null);
        rig.Hermes.KeyOf = profile => profile == "default" ? KeyIn(scratch, "default") : null;
        await using var api = new LocalApi(profile => profile == "default" ? KeyIn(scratch, "default") : null);
        try
        {
            File.WriteAllText(Path.Combine(scratch.Home, "config.yaml"), Config);
            var run = await AddRunAsync(python, scratch, door, rig.Backend.IssueAddCode().Code, api.Port);
            Check(run.Exit == 0 && run.Out.Contains("Restarting Hermes so its API server uses the default profile's key.", StringComparison.Ordinal)
                && run.Out.TrimEnd().EndsWith("Done. default is ready in Message Link and can message you first.", StringComparison.Ordinal), $"default: {run.Exit} {run.Out}");
            Check(scratch.Calls == RestartCall + "-p default plugins enable messagelink\n" + RestartCall && KeyIn(scratch, "default")!.Length == 64
                && rig.Backend.State.Agents.Any(a => a.Name == "default"), "restarted for the key, then for the reports: " + scratch.Calls);

            // A key in Hermes's environment (a Docker template's) is the default profile's when its .env has none:
            // kept, and no restart for it.
            await rig.Backend.ConfigureAsync("http://hermes.test:8642", [.. rig.Backend.State.Agents.Where(a => a.Name != "default").Select(a => new HermesProfileInput(a.Name, null))]);
            using var templated = new Scratch(python, env: null);
            File.WriteAllText(Path.Combine(templated.Home, "config.yaml"), Config);
            const string templateKey = "template-key-0123456789abcdef";
            rig.Hermes.KeyOf = profile => profile == "default" ? templateKey : null;
            await using var templateApi = new LocalApi(profile => profile == "default" ? templateKey : null);
            var fromEnvironment = await AddRunAsync(python, templated, door, rig.Backend.IssueAddCode().Code, templateApi.Port, environmentKey: templateKey);
            Check(fromEnvironment.Exit == 0 && fromEnvironment.Out.Contains("already has an API key; it is kept", StringComparison.Ordinal)
                && templated.Calls == "-p default plugins enable messagelink\n" + RestartCall && !templated.Read(".env", "default").Contains("API_SERVER_KEY", StringComparison.Ordinal),
                $"the environment's key: {fromEnvironment.Exit} {fromEnvironment.Out} {templated.Calls}");
            // Hermes runs with a default key this command can't see (from the service that starts it): it stops, and
            // writes no key that would win over it.
            await rig.Backend.ConfigureAsync("http://hermes.test:8642", [.. rig.Backend.State.Agents.Where(a => a.Name != "default").Select(a => new HermesProfileInput(a.Name, null))]);
            using var hidden = new Scratch(python, env: null);
            File.WriteAllText(Path.Combine(hidden.Home, "config.yaml"), Config);
            await using var hiddenApi = new LocalApi(profile => profile == "default" ? "service-key-0123456789abcdef" : null);
            var unseen = await AddRunAsync(python, hidden, door, rig.Backend.IssueAddCode().Code, hiddenApi.Port);
            Check(unseen.Exit == 2 && unseen.Out.Contains("running with an API key this command can't see", StringComparison.Ordinal) && !File.Exists(Path.Combine(hidden.Home, ".env"))
                && hidden.Calls.Length == 0, $"a key it can't see: {unseen.Exit} {unseen.Out}");
            Console.WriteLine("PASS Hermes add installer: the default profile gets a key and Hermes restarts before it is checked; a key in Hermes's environment is kept with no extra restart; one it can't see stops it");
        }
        finally { rig.Hermes.KeyOf = null; }
    }

    private static async Task SelfTestAsync(string python, string root)
    {
        var run = await StartAsync(python, ["-B", Path.Combine(root, "integrations", "hermes-messagelink", "tests", "setup_selftest.py")], new Dictionary<string, string?>());
        Check(run.Exit == 0 && run.Err.Contains("\nOK", StringComparison.Ordinal), "the installer's self-test: " + run.Err);
        Console.WriteLine("PASS Hermes setup installer's self-test: .env and config.yaml edits (multi-line values, keys twice, merge keys refused), install.sh parsing; Unix modes, links and locks run on Linux");
    }

    // ---- The commands ----

    private static async Task PowerShellAsync(string python, Rig rig)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP The Windows server's setup command (not Windows)");
            return;
        }
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var shell = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
        await using var desktop = await Door.StartAsync(rig, page: true, desktop: true);
        var (cookie, form) = await HermesSetupChecks.SignInAsync(desktop);
        using var other = HermesReportScriptChecks.Certificate("someone-else");
        var otherPin = ReportInstaller.PublicKeyPin(other);

        async Task<(Ran Run, Scratch Scratch)> Run(Func<string, string> edit) => await RunCommand(edit((await HermesSetupChecks.CommandAsync(desktop, cookie, form)).Command));
        async Task<(Ran Run, Scratch Scratch)> RunCommand(string command)
        {
            var scratch = new Scratch(python);
            // Only the stand-in, Python and the system's own tools: a real hermes on this PC is never found.
            var path = string.Join(';', scratch.Bin, Path.GetDirectoryName(python)!, system, Path.GetDirectoryName(shell)!);
            var run = await StartAsync(shell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "-"],
                new Dictionary<string, string?> { ["PATH"] = path, ["HERMES_HOME"] = scratch.Home, ["PSModulePath"] = null }, command + "\r\nexit $LASTEXITCODE\r\n", TimeSpan.FromSeconds(4.5));
            return (run, scratch);
        }

        var (good, set) = await Run(command => command);
        using (set)
        {
            Check(good.Out.Contains("Done. mltest can now message you first.", StringComparison.Ordinal) && set.Calls == "-p mltest plugins enable messagelink\n" + RestartCall, "PowerShell: " + good.Out + good.Err);
            Check((await desktop.CheckAsync(EnvCode(set).Token)).Status == HttpStatusCode.NoContent, "the token works");
            Check(!Directory.EnumerateFiles(Path.GetTempPath(), "ml-setup-*.py").Any(file => File.GetLastWriteTimeUtc(file) > DateTime.UtcNow.AddMinutes(-1)), "the downloaded installer removed");
        }
        Console.WriteLine("PASS Hermes setup command (Windows): PowerShell downloads install.py pinned to the server's key, checks its SHA-256, runs it with the Python beside hermes or on the PATH, and cleans up");

        // Hermes on Windows with the Linux server: the PowerShell command from its page, at the server's own addresses
        // (no container name), sets up the same way.
        rig.Clock.Now += TimeSpan.FromMinutes(1);
        await using var linux = await Door.StartAsync(rig, page: true, container: true);
        var (linuxCookie, linuxForm) = await HermesSetupChecks.SignInAsync(linux);
        var (fromLinux, linuxSet) = await RunCommand((await HermesSetupChecks.CommandAsync(linux, linuxCookie, linuxForm, system: "windows")).Command);
        using (linuxSet)
        {
            Check(fromLinux.Out.Contains("Done. mltest can now message you first.", StringComparison.Ordinal) && EnvCode(linuxSet).Url.AbsoluteUri == $"https://127.0.0.1:{linux.Host.Port}/v1/reports"
                && (await linux.CheckAsync(EnvCode(linuxSet).Token)).Status == HttpStatusCode.NoContent, "PowerShell from the Linux server: " + fromLinux.Out + fromLinux.Err);
        }
        Console.WriteLine("PASS Hermes setup command (Windows, Linux server): the Linux server's PowerShell command sets up a Hermes on Windows at the server's own address");

        var (tampered, untouched) = await Run(command => Regex.Replace(command, "-ne '[0-9a-f]{64}'", "-ne '" + new string('0', 64) + "'"));
        using (untouched)
        {
            Check(tampered.Out.Contains("The download does not match this server. Nothing changed.", StringComparison.Ordinal) && untouched.Calls.Length == 0
                && untouched.Read(".env").Contains("mlrc1.old", StringComparison.Ordinal) && !untouched.Has("scripts/ml-report"), "a digest that doesn't match: " + tampered.Out);
        }
        Console.WriteLine("PASS Hermes setup command (Windows): an installer whose SHA-256 doesn't match runs nothing");
        var (pinned, alone) = await Run(command => command.Replace(desktop.Host.PublicKeyPin, otherPin, StringComparison.Ordinal));
        using (alone)
        {
            Check(pinned.Out.Contains("The download failed. Nothing changed.", StringComparison.Ordinal) && alone.Calls.Length == 0 && !alone.Has("scripts/ml-report"), "another key: " + pinned.Out);
        }
        Console.WriteLine("PASS Hermes setup command (Windows): a server with another key runs nothing");
    }

    private static async Task ShellAsync(string root, string python)
    {
        var git = new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramW6432") }
            .Where(folder => folder is not null).Select(folder => Path.Combine(folder!, "Git")).FirstOrDefault(folder => File.Exists(Path.Combine(folder, "usr", "bin", "sh.exe")));
        if (!OperatingSystem.IsWindows() || git is null)
        {
            Console.WriteLine("SKIP The Linux setup command in sh (no Git sh here)");
            return;
        }
        var sh = Path.Combine(git, "usr", "bin", "sh.exe");
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        // Git's own tools only: no docker, no hermes, no Python.
        var path = string.Join(';', Path.Combine(git, "usr", "bin"), Path.Combine(git, "mingw64", "bin"), system);
        var syntax = await StartAsync(sh, ["-n", Path.Combine(root, "integrations", "hermes-messagelink", "setup", "install.sh")], new Dictionary<string, string?> { ["PATH"] = path });
        Check(syntax.Exit == 0, "install.sh's syntax: " + syntax.Err);

        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig, page: true);
        var (cookie, form) = await HermesSetupChecks.SignInAsync(door);
        using var other = HermesReportScriptChecks.Certificate("someone-else");
        async Task<Ran> Run(Func<string, string> edit)
        {
            var (command, _, _) = await HermesSetupChecks.CommandAsync(door, cookie, form);
            return await StartAsync(sh, [], new Dictionary<string, string?> { ["PATH"] = path }, edit(command) + "\n", TimeSpan.FromSeconds(4.5));
        }
        // Checked and run: install.sh starts and, with no Docker and no hermes here, stops where it would look for
        // Hermes.
        var good = await Run(command => command);
        Check(good.Exit == 2 && good.Err.Contains("No Hermes found here", StringComparison.Ordinal), $"sh: {good.Exit} {good.Out} {good.Err}");
        Console.WriteLine("PASS Hermes setup command (sh): curl downloads install.sh pinned to the server's key, its SHA-256 checks out, and it runs");
        var tampered = await Run(command => Regex.Replace(command, "= [0-9a-f]{64} \\]", "= " + new string('0', 64) + " ]"));
        Check(tampered.Exit == 1 && tampered.Err.Contains("The download does not match this server. Nothing changed.", StringComparison.Ordinal) && !tampered.Err.Contains("No Hermes", StringComparison.Ordinal),
            $"a digest that doesn't match: {tampered.Exit} {tampered.Err}");
        var pinned = await Run(command => command.Replace(door.Host.PublicKeyPin, ReportInstaller.PublicKeyPin(other), StringComparison.Ordinal));
        Check(pinned.Exit == 90 && !pinned.Err.Contains("No Hermes", StringComparison.Ordinal), $"another key: {pinned.Exit} {pinned.Err}");
        Console.WriteLine("PASS Hermes setup command (sh): an installer whose SHA-256 doesn't match, or a server with another key, runs nothing");

        // Hermes in Docker: a stand-in docker lists a Hermes container and Message Link's beside it, and runs what
        // install.sh would run in the container here, against a scratch Hermes home. It records every command line it
        // is given.
        async Task<(Ran Run, Scratch Scratch, string Calls)> InDocker(bool shared)
        {
            var scratch = new Scratch(python);
            File.WriteAllText(Path.Combine(scratch.Bin, "docker"), FakeDocker.Replace("\r\n", "\n", StringComparison.Ordinal));
            // As in Hermes's image: hermes is a sh wrapper, and HERMES_PYTHON names the venv's Python.
            File.WriteAllText(Path.Combine(scratch.Bin, "hermes"), "#!/bin/sh\nexec /opt/hermes/.venv/bin/hermes \"$@\"\n");
            var log = Path.Combine(scratch.Bin, "docker.txt").Replace('\\', '/');
            var (command, _, _) = await HermesSetupChecks.CommandAsync(door, cookie, form);
            var run = await StartAsync(sh, [], new Dictionary<string, string?>
            {
                ["PATH"] = string.Join(';', scratch.Bin, Path.GetDirectoryName(python)!, path), ["HERMES_HOME"] = scratch.Home.Replace('\\', '/'),
                ["FAKE_DOCKER_LOG"] = log, ["FAKE_SHARED"] = shared ? "1" : "0", ["HERMES_PYTHON"] = python.Replace('\\', '/'),
            }, command + "\n", TimeSpan.FromSeconds(4.5));
            return (run, scratch, File.Exists(log) ? File.ReadAllText(log) : "");
        }
        var (inDocker, dockerScratch, calls) = await InDocker(shared: true);
        using (dockerScratch)
        {
            Check(inDocker.Exit == 0 && inDocker.Out.Contains("Hermes container: hermes-agent", StringComparison.Ordinal) && inDocker.Out.TrimEnd().EndsWith("Done. mltest can now message you first.", StringComparison.Ordinal),
                $"in Docker: {inDocker.Exit} {inDocker.Out} {inDocker.Err}");
            // The address found from Docker (the server's container on the shared network, at the server's own port)
            // comes before the page's.
            Check(Regex.IsMatch(calls, $@"^exec -i -u \S+ -e MLSETUP -e HERMES_HOME=\S+ hermes-agent .*python\S* -I - --hermes \S+ --container mltest {door.Host.Fingerprint} 127\.0\.0\.1:{door.Host.Port} 127\.0\.0\.1:{door.Host.Port}$", RegexOptions.Multiline),
                "the container's command line: " + calls);
            Check(!calls.Contains("mls1_", StringComparison.Ordinal) && dockerScratch.Calls == "-p mltest plugins enable messagelink\n" + RestartCall &&(await door.CheckAsync(EnvCode(dockerScratch).Token)).Status == HttpStatusCode.NoContent,
                "set up through Docker, the code never on a command line");
        }
        Console.WriteLine("PASS Hermes setup command (sh, Docker): install.sh finds the Hermes container, tries the server's container name on their shared network first, and runs the installer inside it with the code only in its environment");
        var (unshared, unsharedScratch, unsharedCalls) = await InDocker(shared: false);
        using (unsharedScratch)
            Check(unshared.Exit == 0 && Regex.IsMatch(unsharedCalls, $@" --container --no-shared-network mltest {door.Host.Fingerprint} 127\.0\.0\.1:{door.Host.Port}$", RegexOptions.Multiline),
                $"no shared network: {unshared.Exit} {unsharedCalls}");
        Console.WriteLine("PASS Hermes setup command (sh, Docker): with no network shared by the two containers, the installer is told so, to name it if no address works");

        // Add an assistant through Docker: install.sh tells the installer where the server might reach Hermes's API
        // server: by Hermes's container name on the network both share, at the API port inside it; otherwise at the
        // port Docker publishes it on. The server has the profiles mltest and default, so each scratch Hermes has one
        // profile left, added without asking.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new(Profile, "key-one"), new("default", "key-default")]);
        async Task<(Ran Run, string Calls, int Port)> AddInDocker(bool shared, string profile, bool portInEnv = false, bool published = true, string? another = null)
        {
            using var scratch = new Scratch(python);
            MakeProfile(scratch, profile, "");
            if (another is not null) MakeProfile(scratch, another, "");
            rig.Hermes.KeyOf = name => name == profile ? KeyIn(scratch, name) : null;
            await using var api = new LocalApi(name => KeyIn(scratch, name));
            // The port in Hermes's own .env wins over the environment's, as when Hermes starts.
            if (portInEnv) File.WriteAllText(Path.Combine(scratch.Home, ".env"), "API_SERVER_PORT=" + api.Port + "\n");
            File.WriteAllText(Path.Combine(scratch.Bin, "docker"), FakeDocker.Replace("\r\n", "\n", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(scratch.Bin, "hermes"), "#!/bin/sh\nexec /opt/hermes/.venv/bin/hermes \"$@\"\n");
            var log = Path.Combine(scratch.Bin, "docker.txt").Replace('\\', '/');
            door.PageClock.Now += PairingCodes.LongestWait;
            var (_, body) = await HermesReportChecks.PostFormAsync(door, ServerPage.AddPath,
                new() { ["form"] = form, ["system"] = "unix", ["password"] = HermesReportChecks.Password }, cookie);
            var command = WebUtility.HtmlDecode(Regex.Match(body, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);
            var run = await StartAsync(sh, [], new Dictionary<string, string?>
            {
                ["PATH"] = string.Join(';', scratch.Bin, Path.GetDirectoryName(python)!, path), ["HERMES_HOME"] = scratch.Home.Replace('\\', '/'),
                ["FAKE_DOCKER_LOG"] = log, ["FAKE_SHARED"] = shared ? "1" : "0", ["HERMES_PYTHON"] = python.Replace('\\', '/'),
                ["API_SERVER_PORT"] = portInEnv ? "1" : api.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), ["FAKE_NOPUBLISH"] = published ? "0" : "1",
            }, command + "\n", TimeSpan.FromSeconds(4.5));
            rig.Hermes.KeyOf = null;
            var calls = File.Exists(log) ? File.ReadAllText(log) : "";
            if (another is null)
                Check(run.Exit == 0 && run.Out.TrimEnd().EndsWith($"Done. {profile} is ready in Message Link and can message you first.", StringComparison.Ordinal)
                    && rig.Backend.State.Agents.Any(a => a.Name == profile), $"added through Docker: {run.Exit} {run.Out} {run.Err}");
            return (run, calls, api.Port);
        }
        var (_, sharedCalls, sharedPort) = await AddInDocker(shared: true, "indocker", portInEnv: true);
        Check(Regex.IsMatch(sharedCalls, $@" --container --add --reach hermes-agent:{sharedPort} {door.Host.Fingerprint} ", RegexOptions.Multiline) && !sharedCalls.Contains("port hermes-agent", StringComparison.Ordinal),
            "by name on the shared network: " + sharedCalls);
        var (_, publishedCalls, _) = await AddInDocker(shared: false, "published");
        Check(Regex.IsMatch(publishedCalls, @"^port hermes-agent \d+/tcp$", RegexOptions.Multiline) && Regex.IsMatch(publishedCalls, $" --container --no-shared-network --add --published 18642 {door.Host.Fingerprint} ", RegexOptions.Multiline),
            "at the published port: " + publishedCalls);
        var (_, unpublishedCalls, _) = await AddInDocker(shared: false, "unpublished", published: false);
        Check(Regex.IsMatch(unpublishedCalls, $" --add --published 0 {door.Host.Fingerprint} ", RegexOptions.Multiline), "published nowhere: " + unpublishedCalls);
        Console.WriteLine("PASS Hermes setup command (sh, Docker): Add an assistant names Hermes's container on a shared network at the API port Hermes takes (its .env over the environment), or the port Docker publishes, or that it publishes none");
        // Two left: the installer in the container lists them and can't ask (its standard input is itself); install.sh
        // asks in its terminal, and without one says so, with nothing changed.
        var (several, severalCalls, _) = await AddInDocker(shared: true, "pickone", another: "picktwo");
        Check(several.Exit == 2 && several.Out.Replace("\r\n", "\n", StringComparison.Ordinal).Contains("  1. pickone\n  2. picktwo", StringComparison.Ordinal)
            && several.Err.Contains("Run the command in a terminal to choose the profiles. Nothing changed.", StringComparison.Ordinal) && !several.Err.Contains("ML_OFFER", StringComparison.Ordinal)
            && !severalCalls.Contains("--choice", StringComparison.Ordinal) && !rig.Backend.State.Agents.Any(a => a.Name is "pickone" or "picktwo"),
            $"several left, no terminal: {several.Exit} {several.Out} {several.Err} {severalCalls}");
        Console.WriteLine("PASS Hermes setup command (sh, Docker): Add an assistant with two profiles left and no terminal to ask in says to run it in one, and changes nothing");
    }

    // Stands in for docker on a host running Hermes and Message Link: `ps` lists both (the server's container named so
    // that its name reaches the test's server), `inspect` gives their networks, and `exec` runs the command here with
    // the -e settings it was given, the container's hermes being the scratch's stand-in. Every command line goes in
    // FAKE_DOCKER_LOG.
    private const string FakeDocker = """
#!/bin/sh
printf '%s\n' "$*" >> "$FAKE_DOCKER_LOG"
case $1 in
ps) printf 'hermes-agent\tnousresearch/hermes-agent:v0.23.1\n127.0.0.1\tghcr.io/wrenchware/messages-server:nightly\nweb\tnginx:latest\n' ;;
port) if [ "$FAKE_NOPUBLISH" != 1 ]; then printf '0.0.0.0:18642\n[::]:18642\n'; fi ;;
inspect)
    eval "name=\${$#}"
    if [ "$name" = hermes-agent ]; then echo "bridge messagelink "; elif [ "$FAKE_SHARED" = 1 ]; then echo "messagelink "; else echo "other "; fi ;;
exec)
    shift
    while [ $# -gt 0 ]; do
        case $1 in
        -i) shift ;;
        -u) shift 2 ;;
        -e) case $2 in *=*) export "$2" ;; esac; shift 2 ;;
        *) break ;;
        esac
    done
    shift
    if [ "$1" = sh ]; then exec "$@"; fi
    python=$1
    shift
    count=$#
    previous=
    while [ "$count" -gt 0 ]; do
        word=$1
        shift
        if [ "$previous" = --hermes ]; then word=$word.cmd; fi
        previous=$word
        set -- "$@" "$word"
        count=$((count - 1))
    done
    exec "$python" "$@" ;;
esac
""";
}
