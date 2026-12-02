using System.Runtime.CompilerServices;
using MessageLink.Server.Network;

// The pace of guesses (TryPacing) under both secrets' rules, as tables of steps: a pairing or setup code
// (PacingRules.Code) and the page's password (PacingRules.Password). The door and the page over them are
// ProtocolNetworkChecks and ServerPageChecks.
internal static class TryPacingChecks
{
    public static void Run()
    {
        Table();
        FullTable();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at TryPacingChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // One try: after `Wait` from the step before, from `Source`, right or wrong; `Looked` is whether it was looked at.
    private readonly record struct Step(TimeSpan Wait, string Source, bool Right, bool Looked);

    private static Step At(double seconds, string source, bool right, bool looked) => new(TimeSpan.FromSeconds(seconds), source, right, looked);

    private static void Table()
    {
        var hour = TimeSpan.FromHours(1).TotalSeconds;
        var tenMinutes = PairingCodes.Lifetime.TotalSeconds;
        var cases = new (string Name, PacingRules Rules, Step[] Steps)[]
        {
            ("both: tries sent together are one try", PacingRules.Code, [At(0, "a", false, true), At(0, "b", false, false), At(0.5, "b", false, false), At(0.5, "b", false, true)]),
            ("both: three wrong at the plain pace, then doubling", PacingRules.Code,
                [At(0, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(1, "a", false, false), At(1, "a", false, true),
                 At(3.9, "a", false, false), At(0.1, "a", false, true)]),
            ("code: a right try keeps the source's count", PacingRules.Code,
                [At(0, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(2, "a", true, true), At(1, "a", false, true), At(1, "a", false, false)]),
            ("password: a right try forgets the source's count", PacingRules.Password,
                [At(0, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(2, "a", true, true), At(0, "a", false, true), At(1, "a", false, true)]),
            ("password: a right try gives its moment back", PacingRules.Password, [At(0, "a", true, true), At(0, "b", false, true), At(0, "c", false, false)]),
            ("code: a right try keeps its moment", PacingRules.Code, [At(0, "a", true, true), At(0, "b", false, false)]),
            ("code: forgotten when quiet past a code's lifetime", PacingRules.Code,
                [At(0, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(tenMinutes + 1, "a", false, true), At(1, "a", false, true)]),
            ("code: not forgotten at exactly a code's lifetime", PacingRules.Code,
                [At(0, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(tenMinutes, "a", false, true), At(1, "a", false, false)]),
            ("password: forgotten an hour past its wait", PacingRules.Password,
                [At(0, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(2 + hour, "a", false, true), At(1, "a", false, true)]),
            ("password: not forgotten within the hour", PacingRules.Password,
                [At(0, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(1, "a", false, true), At(hour, "a", false, true), At(1, "a", false, false)]),
        };
        foreach (var (name, rules, steps) in cases)
        {
            var clock = new Clock();
            var pacing = new TryPacing(clock, rules);
            for (var i = 0; i < steps.Length; i++)
            {
                var step = steps[i];
                clock.Now += step.Wait;
                var looked = pacing.TryClaim(step.Source, out var claim);
                Check(looked == step.Looked, $"{name}, step {i + 1}: looked at {looked}");
                if (!looked) continue;
                if (step.Right) pacing.Right(claim);
                else pacing.Wrong(claim);
            }
        }
        Console.WriteLine($"PASS Pacing of guesses, {cases.Length} cases: one try a second from anywhere, three wrong at the plain pace then doubling, a code's right try keeps the count and the moment, the password's forgets and gives back, and each forgets a quiet source when its rule says");
    }

    // A table full of sources still waiting: a new source waits, a known one keeps its place and its count, and room
    // comes only from sources whose count is forgotten, for the password as for a code (dropping the source due soonest
    // instead could clear a waiting one).
    private static void FullTable()
    {
        foreach (var rules in new[] { PacingRules.Code, PacingRules.Password })
        {
            var clock = new Clock();
            var pacing = new TryPacing(clock, rules);
            void Wrong(string source)
            {
                clock.Now += TryPacing.GlobalSpacing;
                Check(pacing.TryClaim(source, out var claim), $"{rules.QuietFrom}: {source} looked at");
                pacing.Wrong(claim);
            }
            // The one being waited out: five wrong tries, so its wait has doubled.
            for (var i = 0; i < 5; i++)
            {
                Wrong("waiting");
                clock.Now += TryPacing.Wait(i + 1);
            }
            // A code remembers a source from any try, even one not looked at, so the table fills at once; the password
            // only from a wrong one, a second apart.
            for (var i = 1; i < TryPacing.MaxSources; i++)
                if (rules.RememberEveryTry) pacing.TryClaim("filler" + i, out _);
                else Wrong("filler" + i);
            Check(pacing.Count == TryPacing.MaxSources, $"{rules.QuietFrom}: full at {pacing.Count}");
            clock.Now += TryPacing.GlobalSpacing;
            Check(!pacing.TryClaim("new", out _) && pacing.Count == TryPacing.MaxSources, $"{rules.QuietFrom}: a new source while full is not looked at, and drops nobody");
            Check(pacing.TryClaim("waiting", out var known), $"{rules.QuietFrom}: a known source is looked at");
            pacing.Wrong(known);
            clock.Now += TryPacing.GlobalSpacing;
            Check(!pacing.TryClaim("waiting", out _), $"{rules.QuietFrom}: its count kept, so its sixth wrong try waits longer than a second");
            // Long after: every count is forgotten, so a new source makes room.
            clock.Now += TimeSpan.FromHours(2);
            Check(pacing.TryClaim("new", out _), $"{rules.QuietFrom}: room once the others are forgotten");
            Check(pacing.Count < TryPacing.MaxSources, $"{rules.QuietFrom}: the forgotten ones are dropped: {pacing.Count}");
        }
        Console.WriteLine($"PASS Pacing of guesses with {TryPacing.MaxSources} sources waiting: a new source is not looked at and drops nobody, a known one keeps its count, and room comes from forgotten sources, for codes and the password alike");
    }
}
