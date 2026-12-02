using System.Runtime.CompilerServices;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Services;
using Clock = HermesReportChecks.Clock;

// Report access on its own (HermesReportAccess): who may post to a Hermes thread outside a turn. A profile removed
// loses its token, codes and limits, and the same name added again starts fresh; a changed address or key keeps them; a
// code issued while a removal is being saved never outlives it; the ids the page asks about are bounded; the report
// limits as a table. The door and the page over it are HermesReportChecks, HermesSetupChecks and HermesAddChecks.
internal static class HermesAccessChecks
{
    public static async Task RunAsync()
    {
        await RemovedProfileAsync();
        await KeptProfileAsync();
        await IssuedDuringRemovalAsync();
        await RemovalRaceOnBackendAsync();
        SetupIdsBounded();
        Limits();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesAccessChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static readonly DateTimeOffset Start = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed class Rig : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-access-" + Guid.NewGuid().ToString("N"));
        public Clock Clock { get; } = new(Start);
        public List<string> Log { get; } = [];
        public HermesStore Store { get; }
        public HermesReportAccess Access { get; }

        public Rig()
        {
            Store = new HermesStore(Root, new HermesChecks.Protector());
            Access = new HermesReportAccess(Store, Clock, line => { lock (Log) Log.Add(line); }, maxProfiles: 3);
        }

        public static HermesSettings Settings(string address, params string[] profiles) => new(address, [.. profiles.Select(p => new HermesProfileSetting(p, "key-" + p, null))]);

        /// <summary>The profile removed as the backend removes one: gone first (its token saved away), then the
        /// settings without it in effect.</summary>
        public async Task RemoveAsync(string profile, HermesSettings after)
        {
            await Access.ProfilesGoneAsync([profile]);
            Access.Commit(after);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private static bool Ready(HermesReportAccess access, string code) => access.Probe(AgentReportRules.Hash(code)).Outcome == AgentSetupOutcome.Ready;

    private static async Task RemovedProfileAsync()
    {
        using var rig = new Rig();
        var access = rig.Access;
        access.Commit(Rig.Settings("http://hermes.test:8642/", "mltest", "other"));
        var token = await access.IssueTokenAsync("mltest", "192.168.1.20:8787");
        var hash = AgentReportRules.Hash(token);
        var otherToken = await access.IssueTokenAsync("other", null);
        // Everything a profile can come to hold: a refusal on the page, the checks spent, the "too many" note, the last
        // report, a waiting code and its probes.
        access.Refused(hash, "address");
        for (var i = 0; i < HermesReportAccess.CheckLimit.Most; i++) Check(access.Check(hash).Outcome == AgentReportOutcome.Ready, "a check within the allowance");
        Check(access.Check(hash).Outcome == AgentReportOutcome.Limited, "the checks spent");
        Check(access.ClaimTooManyNote("mltest") && !access.ClaimTooManyNote("mltest"), "the note claimed once an hour");
        access.Arrived("mltest", rig.Clock.Now);
        var code = access.IssueSetupCode("mltest");
        for (var i = 0; i < HermesReportAccess.SetupProbeLimit.Most; i++) Check(Ready(access, code.Code), "a probe within the allowance");
        Check(access.Probe(AgentReportRules.Hash(code.Code)).Outcome == AgentSetupOutcome.Limited, "the probes spent");
        var state = access.State.Single(s => s.Profile == "mltest");
        Check(state.On && state.LastRefusal == "address" && state.LastReportAt is not null, "held before the removal: " + state);

        await rig.RemoveAsync("mltest", Rig.Settings("http://hermes.test:8642/", "other"));
        Check(access.Token(hash) is null && !access.State.Any(s => s.Profile == "mltest"), "the token is gone with its profile");
        Check((await rig.Store.ReadReportTokensAsync()).Rows.Select(r => r.Profile).SequenceEqual(["other"]), "and gone on disk, the other profile's kept");
        Check(access.Token(AgentReportRules.Hash(otherToken)) is not null, "the other profile's token still works");
        Check(!Ready(access, code.Code) && access.SetupState("mltest", code.Id) is null, "its code is gone, and the page no longer knows its id");

        // The same name added again starts from nothing: no token, its own limits and note again.
        access.Commit(Rig.Settings("http://hermes.test:8642/", "other", "mltest"));
        state = access.State.Single(s => s.Profile == "mltest");
        Check(!state.On && state.LastRefusal is null && state.LastReportAt is null, "re-added with nothing: " + state);
        Check(access.Token(hash) is null && !Ready(access, code.Code), "the old token and code stay dead");
        var fresh = AgentReportRules.Hash(await access.IssueTokenAsync("mltest", null));
        Check(access.Check(fresh).Outcome == AgentReportOutcome.Ready, "checks counted afresh");
        Check(access.ClaimTooManyNote("mltest"), "the note due again");
        var again = access.IssueSetupCode("mltest");
        for (var i = 0; i < HermesReportAccess.SetupProbeLimit.Most; i++) Check(Ready(access, again.Code), "a new code's probes");
        Console.WriteLine("PASS Hermes access: a removed profile loses its token (on disk first), codes, refusal line, checks, note and last report; added again it starts fresh, and the other profile keeps its own");
    }

    private static async Task KeptProfileAsync()
    {
        using var rig = new Rig();
        var access = rig.Access;
        access.Commit(Rig.Settings("http://hermes.test:8642/", "mltest"));
        var hash = AgentReportRules.Hash(await access.IssueTokenAsync("mltest", null));
        var code = access.IssueSetupCode("mltest");
        Check(access.ClaimTooManyNote("mltest"), "the note claimed");
        // Hermes moved and the key changed: the token is the profile's, so it, the waiting code and what is remembered
        // stay.
        access.Commit(new HermesSettings("http://hermes.other:8642/", [new("mltest", "a-new-key", "Named")]));
        Check(access.Token(hash) is not null && Ready(access, code.Code) && access.SetupState("mltest", code.Id)?.Phase == AgentSetupPhase.Waiting, "token and code kept");
        Check(!access.ClaimTooManyNote("mltest"), "the note's hour kept");
        Check(access.HermesAddress == "http://hermes.other:8642/", "the new address taken");
        Console.WriteLine("PASS Hermes access: a changed address or key keeps the profile's token, its waiting code and its limits");
    }

    // The interleaving the backend's removal allows: the profile is gone (its token saved away) while the settings are
    // still being saved, a code is asked for then, and the settings take effect after. The code never reaches the same
    // name added again.
    private static async Task IssuedDuringRemovalAsync()
    {
        using var rig = new Rig();
        var access = rig.Access;
        access.Commit(Rig.Settings("http://hermes.test:8642/", "mltest"));
        await access.ProfilesGoneAsync(["mltest"]);
        var late = access.IssueSetupCode("mltest");
        access.Commit(Rig.Settings("http://hermes.test:8642/"));
        Check(!Ready(access, late.Code), "dropped as the removal took effect");
        access.Commit(Rig.Settings("http://hermes.test:8642/", "mltest"));
        Check(!Ready(access, late.Code) && access.SetupState("mltest", late.Id) is null, "not revived by the same name added again");
        var refused = false;
        try { access.IssueSetupCode("gone"); }
        catch (ArgumentException) { refused = true; }
        Check(refused, "no code for a profile not set up");
        Console.WriteLine("PASS Hermes access: a code issued while a removal is being saved is dropped when it takes effect and never comes back with the name");
    }

    // The same on the backend, with the settings save really held: the code asked for while the removal is saved is not
    // the re-added profile's.
    private static async Task RemovalRaceOnBackendAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-access-" + Guid.NewGuid().ToString("N"));
        var sealer = new HermesChecks.Protector();
        var backend = new HermesBackend(sealer, new HermesStore(root, sealer), new HttpClient(new HermesChecks.FakeHermes()), new Clock(Start), _ => { });
        try
        {
            await backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one"), new("second", "key-two")]);
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sealer.Hold = hold;
            var removing = backend.ConfigureAsync("http://hermes.test:8642", [new("second", null)]);
            await sealer.Holding.Task.WaitAsync(TimeSpan.FromSeconds(4));
            AgentSetupIssue? late = null;
            try { late = backend.IssueSetupCode("mltest"); }
            catch (ArgumentException) { }
            hold.SetResult();
            await removing.WaitAsync(TimeSpan.FromSeconds(4));
            await backend.ConfigureAsync("http://hermes.test:8642", [new("second", null), new("mltest", "key-one")]);
            Check(late is null || backend.ProbeSetupCode(AgentReportRules.Hash(late.Code)).Outcome == AgentSetupOutcome.Unknown, "the code issued mid-removal is dead");
            Check(late is null || backend.SetupState("mltest", late.Id) is null, "and unknown to the page");
            Check(backend.ProbeSetupCode(AgentReportRules.Hash(backend.IssueSetupCode("mltest").Code)).Outcome == AgentSetupOutcome.Ready, "a new code works");
        }
        finally
        {
            await backend.CloseAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Hermes access on the backend: a setup code asked for while a profile's removal is saved does not come back when the name is added again");
    }

    private static void SetupIdsBounded()
    {
        using var rig = new Rig();
        var access = rig.Access;
        access.Commit(Rig.Settings("http://hermes.test:8642/", "mltest"));
        var ids = Enumerable.Range(0, HermesReportAccess.SetupIdsKept + 10).Select(_ => access.IssueSetupCode("mltest").Id).ToArray();
        Check(access.SetupState("mltest", ids[0]) is null && access.SetupState("mltest", ids[9]) is null, "the oldest ids forgotten");
        Check(access.SetupState("mltest", ids[10])?.Phase == AgentSetupPhase.Replaced && access.SetupState("mltest", ids[^2])?.Phase == AgentSetupPhase.Replaced,
            "the kept ones still read as replaced");
        Check(access.SetupState("mltest", ids[^1])?.Phase == AgentSetupPhase.Waiting, "the newest waiting");
        Console.WriteLine($"PASS Hermes access: the page's setup ids are the newest {HermesReportAccess.SetupIdsKept}, older ones forgotten");
    }

    private static void Limits()
    {
        var now = Start;
        DateTimeOffset[] Ago(int count, TimeSpan each) => [.. Enumerable.Range(1, count).Select(i => now - each * i)];
        var table = new (string Name, DateTimeOffset[] Arrivals, bool Limited, TimeSpan Retry)[]
        {
            ("none", [], false, default),
            ("five in a minute", Ago(5, TimeSpan.FromSeconds(5)), false, default),
            ("six in a minute", Ago(6, TimeSpan.FromSeconds(5)), true, TimeSpan.FromSeconds(30)),
            ("six, the oldest leaving now", [.. Ago(5, TimeSpan.FromSeconds(10)), now - TimeSpan.FromSeconds(59.5)], true, TimeSpan.FromSeconds(1)),
            ("thirty in an hour", Ago(30, TimeSpan.FromMinutes(1.5)), true, TimeSpan.FromMinutes(15)),
            ("twenty-nine in an hour", Ago(29, TimeSpan.FromMinutes(2)), false, default),
            ("two hundred in a day", Ago(200, TimeSpan.FromMinutes(7)), true, TimeSpan.FromMinutes(1440 - 1400)),
        };
        foreach (var (name, arrivals, limited, retry) in table)
        {
            var got = HermesReportAccess.Limit(arrivals, now);
            Check(got.Limited == limited && got.RetryAfter == retry, $"{name}: {got}");
        }
        Console.WriteLine("PASS Hermes access: report limits per minute, hour and day, with the wait until the oldest counted leaves its window, at least a second");
    }
}
