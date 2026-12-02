using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.GoogleMessages.Spike;

// The one way a backend's helper comes to be running (HelperSupervisor): started with its scope, greeted, and refused
// in the service's own words when its hello names another protocol, before anything else is asked of it; sealed for a
// restart only while no send is in flight, or past the sends a mark names. Over a stand-in helper (FakeHelper): no
// process, session or account is involved, and the numbers and cookies are synthetic.
internal static class HelperSupervisorChecks
{
    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task RunAsync()
    {
        await GreetsAsync();
        await SealsAsync();
        await VoiceAccountAsync();
    }

    private static Func<string, JsonElement, CancellationToken, Task<object?>> Hello(object? said) => (method, _, _) =>
        method == "hello" ? Task.FromResult(said) : Task.FromResult<object?>(new { });

    private static async Task GreetsAsync()
    {
        var helpers = new FakeHelper(Hello(new { protocol = 4 }));
        var supervisor = helpers.Supervisor("messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"));
        await using (var started = await supervisor.StartAsync("messenger:", null, None))
        {
            Check(started.Scope == "messenger:" && supervisor.Installed);
            await supervisor.GreetAsync(started, None);
            Check(helpers.Started.Single().Asked.SequenceEqual(["hello"]));
        }
        // A renewal's helper is nobody's in Connection health: it has no scope.
        await using (var renewal = await supervisor.StartAsync(null, null, None)) Check(renewal.Scope is null);
        helpers.IsInstalled = false;
        Check(!supervisor.Installed);

        // Another protocol, none, or no hello an object: the service's own refusal, and nothing more is asked.
        foreach (var said in new object?[] { new { protocol = 3 }, new { version = 4 }, new { protocol = "4" }, 4, null })
        {
            var other = new FakeHelper(Hello(said));
            var refusing = other.Supervisor("instagram-helper", 2, () => new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unsupported, "out of date"), "--app");
            await using var started = await refusing.StartAsync("instagram:", null, None);
            try { await refusing.GreetAsync(started, None); Check(false, "a hello naming another protocol was accepted: " + JsonSerializer.Serialize(said)); }
            catch (MessageLink.Core.Backend.BackendException refused) { Check(refused.Message == "out of date"); }
            Check(other.Started.Single().Asked.SequenceEqual(["hello"]));
        }
        Console.WriteLine("PASS A helper starts with its scope and is greeted; one whose hello names another protocol is refused in its service's words before anything else is asked");
    }

    private static async Task SealsAsync()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var helpers = new FakeHelper(async (method, _, token) =>
        {
            if (method == "ui.sendText") await gate.Task.WaitAsync(token);
            return method == "hello" ? new { protocol = 4 } : new { };
        });
        var supervisor = helpers.Supervisor("messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"));
        await using var helper = await supervisor.StartAsync("messenger:", null, None);
        await supervisor.GreetAsync(helper, None);
        HelperConnection? current = helper;
        var target = HelperSupervisor.Target("messenger", () => current, () => null, (_, _) => Task.FromResult<string?>(null));
        Check(target.MutationsInFlight == 0 && target.Mark is not null);

        var first = helper.CallAsync("ui.sendText", new { text = "synthetic" }, None);
        for (var i = 0; i < 200 && target.MutationsInFlight == 0; i++) await Task.Delay(5);
        var mark = target.Mark;
        Check(target.MutationsInFlight == 1 && mark is not null);
        // Unforced, never under a send; and nothing is changed: the helper still takes calls.
        Check(!HelperSupervisor.Seal(helper, force: false, through: null));
        await helper.CallAsync("ui.chats", null, None);
        // A yes covers the sends it was asked about, not one that began after.
        var second = helper.CallAsync("ui.sendText", new { text = "synthetic" }, None);
        for (var i = 0; i < 200 && target.MutationsInFlight < 2; i++) await Task.Delay(5);
        Check(target.Mark != mark && !HelperSupervisor.Seal(helper, force: true, through: mark));
        Check(HelperSupervisor.Seal(helper, force: true, through: target.Mark));
        // Sealed: a call fails before it is written, and the helper is not asked it.
        var asked = helpers.Started.Single().Asked.Count;
        try { await helper.CallAsync("ui.chats", null, None); Check(false, "a sealed helper took a call"); }
        catch (Exception) { }
        Check(helpers.Started.Single().Asked.Count == asked);
        gate.SetResult();
        foreach (var send in new[] { first, second }) try { await send; } catch (Exception) { }
        // No helper, no sends and no mark.
        current = null;
        Check(target.MutationsInFlight == 0 && target.Mark is null);
        Console.WriteLine("PASS A restart seals a helper only with no send in flight, or past exactly the sends its mark names, and reads them from whichever helper is current");
    }

    // A whole Voice account start through its supervisor, as a restore makes it: the account's scope before login, the
    // hello checked, then login and connect; a helper that speaks another protocol is never handed the cookies.
    private static async Task VoiceAccountAsync()
    {
        const string key = "0123456789abcdef";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var helpers = new FakeHelper(async (method, _, token) =>
        {
            if (method == "ui.sendText") await gate.Task.WaitAsync(token);
            return method switch
            {
                "hello" => new { protocol = 1 },
                "login" => new { number = "+15550100", attempt = "saved" },
                "ui.chats" => Array.Empty<object>(),
                _ => new { },
            };
        });
        var protector = new TestKit.XorProtector();
        await using (var owner = new GoogleVoiceAccounts(null!, protector) { Helpers = helpers.Supervisor("gvoice-helper", 1, () => new InvalidOperationException("unsupported_protocol")) })
        {
            await using var account = new GoogleVoiceAccount(owner, null);
            await account.StartAsync(new() { ["SID"] = "synthetic" }, key, None);
            var helper = helpers.Started.Single();
            Check(account.IsConnected && helper.Asked.SequenceEqual(["hello", "login", "connect", "ui.chats"]) && account.ConversationCount == 0, string.Join(",", helper.Asked));
            Check(HelperConnection.Snapshot().Any(status => status.Scope == $"gvoice:{key}:" && status.Name == "gvoice-helper"));
            // Connection health's Restart: not while a send is in flight on it, and then the helper is let go.
            var send = account.CallAsync("ui.sendText", new { text = "synthetic" }, None);
            for (var i = 0; i < 200 && account.Helper?.OwnMutationsInFlight == 0; i++) await Task.Delay(5);
            Check(!await account.StopForRestartAsync(force: false) && account.IsConnected);
            gate.SetResult();
            try { await send; } catch (Exception) { }
            // The answer reaches the caller before the count of sends in flight is taken down, on its own continuation.
            for (var i = 0; i < 200 && account.Helper?.OwnMutationsInFlight > 0; i++) await Task.Delay(5);
            Check(await account.StopForRestartAsync(force: false) && !account.IsConnected && account.Helper is null && helper.HasExited);
        }

        var other = new FakeHelper(Hello(new { protocol = 2 }));
        await using (var owner = new GoogleVoiceAccounts(null!, protector) { Helpers = other.Supervisor("gvoice-helper", 1, () => new InvalidOperationException("unsupported_protocol")) })
        {
            await using var account = new GoogleVoiceAccount(owner, null);
            try { await account.StartAsync(new() { ["SID"] = "synthetic" }, key, None); Check(false, "a helper of another protocol was signed in"); }
            catch (InvalidOperationException refused) { Check(refused.Message == "unsupported_protocol"); }
            Check(other.Started.Single().Asked.SequenceEqual(["hello"]) && !account.IsConnected);
        }
        Console.WriteLine("PASS A Voice account starts through its supervisor with its scope before login, and a helper of another protocol is never handed its cookies");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HelperSupervisorChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
