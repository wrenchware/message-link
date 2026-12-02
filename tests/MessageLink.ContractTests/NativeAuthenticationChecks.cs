using System.IO.Pipes;
using MessageLink.App.Services;

internal static class NativeAuthenticationChecks
{
    internal static async Task RunAsync()
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "MessageLink.slnx"))) repository = repository.Parent;
        var program = File.ReadAllText(Path.Combine(repository!.FullName, "src/MessageLink.App/Program.cs"));
        var branch = program[program.IndexOf("if (Environment.GetCommandLineArgs() is [_, var authentication]", StringComparison.Ordinal)..program.IndexOf("// The layout file seals the ids", StringComparison.Ordinal)];
        if (!branch.Contains("authentication.StartsWith(\"--server-auth=\", StringComparison.Ordinal)", StringComparison.Ordinal)
            || !branch.Contains("if (!MessageLink.Core.Messaging.AccountNamespace.ValidKey(id)) return 1;", StringComparison.Ordinal)
            || !branch.Contains("new ServerAuthenticationApp(id)", StringComparison.Ordinal)
            || !branch.Contains("return Environment.ExitCode;", StringComparison.Ordinal)
            || new[] { "AppPaths.Settle(", "new Mutex(", "AppInstance.", "new App(", "MainWindow", "ProtocolMode.Settle(", "ShellLayoutStore" }.Any(word => branch.Contains(word, StringComparison.Ordinal)))
            throw new Exception("Dedicated authentication entered normal application startup.");
        Console.WriteLine("PASS The exact server-auth argument starts only its dedicated authentication application, before normal paths, locks and inbox activation");
        var root = Path.Combine(Path.GetTempPath(), "messages-auth-contract-" + Guid.NewGuid().ToString("N"));
        var protector = new StateImportChecks.Protector();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var ct = timeout.Token;
        string? locator = null;
        var completions = new List<string>();
        var cleanups = 0;
        var logged = new List<string>();
        var handoff = new NativeAuthenticationHandoff(root, protector, id => { locator = id; return true; }, line => { lock (logged) logged.Add(line); }, ct);
        var slot = new string('a', 32);
        var valid = true;
        var authorized = true;
        Task<NativeAuthenticationTarget> Select(CancellationToken _) => Task.FromResult(new NativeAuthenticationTarget("messenger", slot, () => valid,
            (packet, progress, token) => { completions.Add(packet.Slot!); return Task.CompletedTask; }, End: () => { cleanups++; return Task.CompletedTask; }));
        void Check(bool value, string? what = null) { if (!value) throw new Exception("Native authentication isolation contract failed." + (what is null ? "" : " " + what)); }
        async Task<NamedPipeClientStream> Claim()
        {
            var ticket = await NativeAuthenticationWire.TakeTicketAsync(root, locator!, protector, ct);
            Check(!File.Exists(NativeAuthenticationWire.TicketPath(root, locator!)));
            try { await NativeAuthenticationWire.TakeTicketAsync(root, locator!, protector, ct); throw new Exception("Ticket replay accepted."); }
            catch (FileNotFoundException) { }
            var pipe = new NamedPipeClientStream(".", ticket.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(ct);
            await NativeAuthenticationWire.WriteAsync(pipe, new("claim", Secret: ticket.Secret), ct);
            var ready = await NativeAuthenticationWire.ReadAsync(pipe, ct);
            Check(ready.Kind == "ready" && ready.Service == "messenger" && ready.Slot == slot);
            return pipe;
        }
        Check(await handoff.StartAsync(Select, () => false) == NativeAuthenticationStart.Refused);
        foreach (var wrong in new[] { "provider", "slot", "profile", "none" })
        {
            Check(await handoff.StartAsync(Select, () => authorized) == NativeAuthenticationStart.Started);
            var firstLocator = locator;
            Check(await handoff.StartAsync(Select, () => authorized) == NativeAuthenticationStart.Busy && firstLocator == locator);
            using var pipe = await Claim();
            await NativeAuthenticationWire.WriteAsync(pipe, new("complete", wrong == "provider" ? "instagram" : "messenger",
                wrong == "slot" ? new string('b', 32) : slot, Cookies: new() { ["fake"] = "synthetic-only" }, Profile: wrong == "profile" ? "unexpected" : null), ct);
            Check((await NativeAuthenticationWire.ReadAsync(pipe, ct)).Kind == (wrong == "none" ? "done" : "failed"));
            await handoff.Finished.WaitAsync(ct);
            Check(completions.Count == (wrong == "none" ? 1 : 0));
        }
        foreach (var revokeSlot in new[] { true, false })
        {
            valid = authorized = true;
            Check(await handoff.StartAsync(Select, () => authorized) == NativeAuthenticationStart.Started);
            using var pipe = await Claim();
            if (revokeSlot) valid = false; else authorized = false;
            await handoff.Finished.WaitAsync(ct);
            Check(completions.Count == 1);
        }
        valid = authorized = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Check(await handoff.StartAsync(_ => Task.FromResult(new NativeAuthenticationTarget("messenger", slot, () => true,
            async (_, _, token) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); })), () => true) == NativeAuthenticationStart.Started);
        using (var pipe = await Claim())
        {
            await NativeAuthenticationWire.WriteAsync(pipe, new("complete", "messenger", slot, Cookies: new()), ct);
            await entered.Task.WaitAsync(ct);
        }
        await handoff.Finished.WaitAsync(ct);
        Check(cleanups == 6);
        var unclaimed = new NativeAuthenticationHandoff(root, protector, _ => true, _ => { }, ct) { ClaimTimeout = TimeSpan.FromMilliseconds(20) };
        Check(await unclaimed.StartAsync(Select, () => true) == NativeAuthenticationStart.Started);
        await unclaimed.Finished.WaitAsync(ct);
        Check(await unclaimed.StartAsync(Select, () => true) == NativeAuthenticationStart.Started);
        await unclaimed.Finished.WaitAsync(ct);
        var reason = "This account is already added. Use its Sign in again option.";
        Check(await handoff.StartAsync(_ => Task.FromResult(new NativeAuthenticationTarget("messenger", slot, () => true,
            (_, _, _) => throw new AccountRefusedException(AccountRefusal.AlreadyAdded))), () => true) == NativeAuthenticationStart.Started);
        using (var pipe = await Claim())
        {
            await NativeAuthenticationWire.WriteAsync(pipe, new("complete", "messenger", slot, Cookies: new()), ct);
            var failed = await NativeAuthenticationWire.ReadAsync(pipe, ct);
            Check(failed.Kind == "failed" && failed.Text == reason);
        }
        await handoff.Finished.WaitAsync(ct);
        Check(NativeAuthenticationWire.FailureText(new IOException("private-url-sentinel")) == NativeAuthenticationWire.Failed);
        // Relayed by what it is, never by its words: a provider's BackendException saying the same is not.
        Check(NativeAuthenticationWire.FailureText(new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.AuthenticationRequired, reason)) == NativeAuthenticationWire.Failed);
        var refusing = new NativeAuthenticationHandoff(root, protector, _ => false, line => { lock (logged) logged.Add(line); }, ct);
        var selected = 0;
        Task<NativeAuthenticationTarget> BrokenCleanup(CancellationToken _)
        {
            selected++;
            return Task.FromResult(new NativeAuthenticationTarget("messenger", slot, () => true, (_, _, _) => Task.CompletedTask, End: () => throw new IOException("synthetic cleanup failure")));
        }
        Check(await refusing.StartAsync(BrokenCleanup, () => true) == NativeAuthenticationStart.Refused);
        Check(await refusing.StartAsync(BrokenCleanup, () => true) == NativeAuthenticationStart.Refused && selected == 2);
        Check(!Directory.EnumerateFiles(Path.Combine(root, "Server", "Authentication")).Any());
        // Each refusal names its step in fixed words, and a click while one is open is busy, not refused.
        var steps = new List<string>();
        void Step(string line) { lock (steps) steps.Add(line); }
        var picky = new NativeAuthenticationHandoff(root, protector, _ => true, Step, ct);
        Check(await picky.StartAsync(_ => throw new IOException("synthetic selection failure"), () => true) == NativeAuthenticationStart.Refused);
        Check(await picky.StartAsync(_ => Task.FromResult(new NativeAuthenticationTarget("messenger", slot, () => false, (_, _, _) => Task.CompletedTask)), () => true) == NativeAuthenticationStart.Refused);
        var revoked = true;
        Check(await picky.StartAsync(_ => { revoked = false; return Task.FromResult(new NativeAuthenticationTarget("messenger", slot, () => true, (_, _, _) => Task.CompletedTask)); }, () => revoked) == NativeAuthenticationStart.Refused);
        var fileRoot = Path.Combine(root, "not-a-folder");
        File.WriteAllText(fileRoot, "");
        var unwritable = new NativeAuthenticationHandoff(fileRoot, protector, _ => true, Step, ct);
        Check(await unwritable.StartAsync(Select, () => true) == NativeAuthenticationStart.Refused);
        // The account chosen refusing it reaches the page, to say its sentence, and holds nothing: the next click
        // starts.
        Check(await Catches(() => picky.StartAsync(_ => throw new AccountRefusedException(AccountRefusal.GoogleNoIdentity), () => true)) is AccountRefusedException { Refusal: AccountRefusal.GoogleNoIdentity },
            "an account refusal while choosing the account was not thrown to the page");
        Check(await picky.StartAsync(_ => Task.FromResult(new NativeAuthenticationTarget("messenger", slot, () => false, (_, _, _) => Task.CompletedTask)), () => true) == NativeAuthenticationStart.Refused);
        Check(steps.SequenceEqual(["server desktop sign_in outcome=not_started step=selection", "server desktop sign_in outcome=not_started step=selection",
            "server desktop sign_in outcome=not_started step=unauthorized", "server desktop sign_in outcome=not_started step=ticket",
            "server desktop sign_in outcome=not_started step=selection", "server desktop sign_in outcome=not_started step=selection"]), "the refusals' steps: " + string.Join(" | ", steps));
        lock (logged)
            Check(logged.Contains("server desktop sign_in outcome=not_started step=unauthorized") && logged.Contains("server desktop sign_in outcome=not_started step=busy")
                && logged.Count(line => line == "server desktop sign_in outcome=not_started step=launch") == 2
                && logged.All(line => !line.StartsWith("server desktop sign_in outcome=not_started", StringComparison.Ordinal) || line.Contains(" step=", StringComparison.Ordinal)));
        Console.WriteLine("PASS Native sign-in binds the page's exact provider/slot, rejects replay, says busy while one is open, names the step that refused, and cancels on removal, authorization loss or disconnect");
        await StartsAsync(repository.FullName);
    }

    // The sign-in process itself, started as the Windows server starts it, on a scratch data root with no ticket: it
    // reads none, draws no window and exits 0. Ending at start in Microsoft.UI.Xaml.dll (0xc000027b) before reading its
    // ticket fails every Connect on the Windows server page, while the checks above, which never start it, pass.
    private static async Task<Exception?> Catches(Func<Task> call)
    {
        try { await call(); return null; }
        catch (Exception failure) { return failure; }
    }

    private static async Task StartsAsync(string repository)
    {
        var configuration = AppContext.BaseDirectory.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        var app = Path.Combine(repository, "src", "MessageLink.App", "bin", configuration, "net10.0-windows10.0.22621.0", "win-x64", "MessageLink.exe");
        if (!File.Exists(app)) throw new Exception($"Build the solution first: {app} was not found.");
        var root = Path.Combine(Path.GetTempPath(), "messages-auth-start-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(app) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--server-auth=" + Guid.NewGuid().ToString("N"));
            start.Environment["MESSAGELINK_DATA_ROOT"] = root;
            using var process = System.Diagnostics.Process.Start(start)!;
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (TimeoutException) { process.Kill(); throw new Exception("The sign-in process with no ticket was still running after 4 s."); }
            if (process.ExitCode != 0) throw new Exception($"The sign-in process ended with 0x{process.ExitCode:x8} instead of 0.");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
        Console.WriteLine("PASS The sign-in process the Windows server starts runs: with no ticket it reads none, draws no window and exits 0");
    }
}
