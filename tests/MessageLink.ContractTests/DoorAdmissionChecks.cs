using System.Net;
using System.Runtime.CompilerServices;
using MessageLink.Server.Network;
using MessageLink.Protocol;

// The network door's decision without a TLS host or a handshake: each refusal's status, reason and word, each ordering
// rule, and that nothing is taken from a part (a pairing code, a join's place) before every check ahead of it has
// passed. NetworkHostChecks still walks the door over real TLS.
internal static class DoorAdmissionChecks
{
    public static void Run()
    {
        Routes();
        Handshake();
        Tokens();
        Codes();
        Joins();
        Refusals();
        Console.WriteLine("PASS Door admission: the page's paths only from a trusted network, the reports' own, then the one socket path as a GET upgrade with no Origin, 503 while stopping; a token alone even beside a code, restored said apart; a code taken only past every check, a try too soon apart from a wrong one; a join only from home with the page ready, paced apart; nothing else in; refusals logged per reason, the first and then every hundredth");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at DoorAdmissionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static readonly byte[] Known = Enumerable.Range(1, ClientToken.Length).Select(n => (byte)n).ToArray();
    private static readonly byte[] Restored = Enumerable.Range(101, ClientToken.Length).Select(n => (byte)n).ToArray();
    private static readonly byte[] Code = [9, 9, 9];

    // A device's upgrade with nothing on it yet, from home.
    private static readonly DoorRequest Upgrade = new() { Path = NetworkEndpoint.Target, IsGet = true, IsWebSocket = true, HasPage = true, Approver = () => true, Trusted = () => true, Source = IPAddress.Loopback };

    private sealed class Answers : IDoorAnswers
    {
        public bool Paced, Full;
        public int Taken, Admitted, Asked;
        public string? Authenticate(byte[]? token) { Asked++; return token is not null && token.SequenceEqual(Known) ? "device-1" : null; }
        public bool RefusesAsRestored(byte[]? token) => token is not null && token.SequenceEqual(Restored);
        public byte[]? TakePairingCode(string? presented, IPAddress? source, out bool paced)
        {
            Taken++;
            paced = Paced;
            return !Paced && presented == "right" ? Code : null;
        }
        public JoinRequests.Admission AdmitJoin(IPAddress? source, out JoinRequests.Request? request)
        {
            Admitted++;
            request = Full || Paced ? null : new JoinRequests.Request { Id = "j1", SourceKey = "home", Source = "home", Asked = DateTimeOffset.UnixEpoch, Expires = DateTimeOffset.UnixEpoch.AddMinutes(5), ServerNonce = [1] };
            return Full ? JoinRequests.Admission.Full : Paced ? JoinRequests.Admission.Paced : JoinRequests.Admission.Admitted;
        }
    }

    private static DoorDecision Decide(DoorRequest request, Answers? answers = null) => DoorAdmission.Decide(request, answers ?? new Answers());

    private static bool Refused(DoorDecision decision, int status, string reason, string? word = null) =>
        decision is { Way: DoorWay.Refused } && decision.Status == status && decision.Reason == reason && decision.Word == word;

    private static string Bearer(byte[] token) => ClientToken.HeaderValue(token);

    private static void Routes()
    {
        var page = Upgrade with { Path = "/", IsWebSocket = false };
        Check(Decide(page).Way == DoorWay.Page && Decide(page with { Path = ServerPage.SignInSocketPath }).Way == DoorWay.SignInSocket);
        // Not from a trusted network, or on a server with no page: the page's paths are no way in at all.
        Check(Refused(Decide(page with { Trusted = () => false }), 404, "handshake") && Refused(Decide(page with { HasPage = false }), 404, "handshake"));
        Check(Refused(Decide(page with { Path = ServerPage.SignInSocketPath, Trusted = () => false }), 404, "handshake"));
        Check(Refused(Decide(page with { Path = ServerPage.SignInSocketPath, HasPage = false }), 404, "handshake"), "the sign-in socket without a page");
        // The reports answer wherever the door is reached; they check their own codes.
        Check(Decide(page with { Path = NetworkServer.ReportPath, Trusted = () => false, HasPage = false }).Way == DoorWay.Report
            && Decide(page with { Path = NetworkServer.ReportCheckPath }).Way == DoorWay.Report && Decide(page with { Path = NetworkServer.SetupShellPath }).Way == DoorWay.ReportSetup);
        // Asked only where it matters: a device's own upgrade never asks (asking logs a proxied request).
        var asked = 0;
        bool Counted() { asked++; return true; }
        foreach (var other in new[] { Upgrade with { Authorization = [Bearer(Known)] }, Upgrade with { PairingCode = ["right"] }, Upgrade with { PairingCode = ["wrong"] }, Upgrade,
            Upgrade with { HasOrigin = true, Join = ["1"] }, Upgrade with { Path = NetworkServer.ReportPath }, Upgrade with { Path = "/nothing" } })
            Decide(other with { Trusted = Counted, HasPage = false });
        Check(asked == 0, "the trusted network was asked where its answer doesn't matter: " + asked);
        Decide(Upgrade with { Join = ["1"], Trusted = Counted });
        Check(asked == 1, "a join didn't ask the trusted network once");
    }

    private static void Handshake()
    {
        var answers = new Answers();
        foreach (var odd in new[] { Upgrade with { Path = NetworkEndpoint.Target.ToUpperInvariant() }, Upgrade with { HasQuery = true }, Upgrade with { IsGet = false }, Upgrade with { Path = "/v2/socket" } })
            Check(Refused(Decide(odd with { PairingCode = ["right"] }, answers), 404, "handshake"), odd.Path);
        // A browser's page is refused before any code is looked at, as is anything that isn't an upgrade.
        Check(Refused(Decide(Upgrade with { HasOrigin = true, PairingCode = ["right"] }, answers), 400, "handshake") && Refused(Decide(Upgrade with { IsWebSocket = false, Authorization = [Bearer(Known)] }, answers), 400, "handshake"));
        // Stopping: 503 before any token or code is judged.
        Check(Refused(Decide(Upgrade with { Draining = () => true, PairingCode = ["right"], Authorization = [Bearer(Known)] }, answers), 503, "handshake"));
        // While stopping, a wrong path is still 404 and a browser still 400: stopping is judged after them.
        Check(Refused(Decide(Upgrade with { Draining = () => true, Path = "/nothing" }, answers), 404, "handshake") && Refused(Decide(Upgrade with { Draining = () => true, HasOrigin = true }, answers), 400, "handshake"));
        foreach (var refused in new[] { Upgrade with { Path = "/nothing" }, Upgrade with { HasOrigin = true }, Upgrade with { IsWebSocket = false }, Upgrade with { Draining = () => true } })
            Decide(refused with { Join = ["1"] }, answers);

        Check(answers is { Taken: 0, Asked: 0, Admitted: 0 }, "a part was asked before the handshake's checks passed");
    }

    private static void Tokens()
    {
        Check(Decide(Upgrade with { Authorization = [Bearer(Known)] }) is { Way: DoorWay.Device, Device: "device-1" });
        // A token, and only a token: a right code beside a wrong token is still refused, and the code isn't taken.
        var answers = new Answers();
        Check(Refused(Decide(Upgrade with { Authorization = [Bearer(Restored.Reverse().ToArray())], PairingCode = ["right"] }, answers), 401, "token") && answers.Taken == 0);
        Check(Decide(Upgrade with { Authorization = [Bearer(Known)], PairingCode = ["right"], Join = ["1"] }, answers).Way == DoorWay.Device && answers is { Taken: 0, Admitted: 0 });
        // A token this server doesn't know because it was restored says so with its own word.
        Check(Refused(Decide(Upgrade with { Authorization = [Bearer(Restored)] }), 401, "restored", NetworkPairing.RefusalRestored));
        // Two Authorization values, or one that isn't a bearer token, are no token.
        Check(Refused(Decide(Upgrade with { Authorization = [Bearer(Known), Bearer(Known)] }), 401, "token") && Refused(Decide(Upgrade with { Authorization = ["Basic abc"] }), 401, "token"));
        var beside = new Answers();
        foreach (var odd in new[] { new[] { "Basic abc" }, [Bearer(Known), Bearer(Known)], [""] })
            Check(Refused(Decide(Upgrade with { Authorization = odd, PairingCode = ["right"], Join = ["1"] }, beside), 401, "token"), string.Join(",", odd));
        Check(beside is { Taken: 0, Admitted: 0 }, "an odd token fell through to a code or a join");
        // Nothing at all: refused as a missing token.
        Check(Refused(Decide(Upgrade), 401, "token"));
    }

    private static void Codes()
    {
        Check(Decide(Upgrade with { PairingCode = ["right"] }) is { Way: DoorWay.Pairing, Code: var code } && code!.SequenceEqual(Code));
        Check(Refused(Decide(Upgrade with { PairingCode = ["wrong"] }), 401, "pairing"));
        // Too soon is not a wrong code: 429, and the client tries again later.
        Check(Refused(Decide(Upgrade with { PairingCode = ["right"] }, new Answers { Paced = true }), 429, "pairing_paced"));
        // Two codes are none: on to asking to join, or refused as a missing token.
        var answers = new Answers();
        Check(Refused(Decide(Upgrade with { PairingCode = ["right", "right"] }, answers), 401, "token") && answers.Taken == 0);
        // A code beats a join, and a wrong or paced one is still the code's answer, not a join.
        Check(Decide(Upgrade with { PairingCode = ["right"], Join = ["1"] }, answers).Way == DoorWay.Pairing && answers.Admitted == 0);
        Check(Refused(Decide(Upgrade with { PairingCode = ["wrong"], Join = ["1"] }, answers), 401, "pairing") && answers.Admitted == 0);
        var paced = new Answers { Paced = true };
        Check(Refused(Decide(Upgrade with { PairingCode = ["right"], Join = ["1"] }, paced), 429, "pairing_paced") && paced.Admitted == 0);
        // Two codes are no code, so a join beside them is still asked, and no code is taken for it.
        var taken = answers.Taken;
        Check(Decide(Upgrade with { PairingCode = ["right", "right"], Join = ["1"] }, answers).Way == DoorWay.Join && answers.Taken == taken);
    }

    private static void Joins()
    {
        var answers = new Answers();
        Check(Decide(Upgrade with { Join = ["1"] }, answers) is { Way: DoorWay.Join, Joining.Id: "j1" } && answers.Admitted == 1);
        // From away from home: 403 without a place taken. With no page ready to answer: 409, likewise.
        Check(Refused(Decide(Upgrade with { Join = ["1"], Trusted = () => false }, answers), 403, "join_not_home") && answers.Admitted == 1);
        Check(Refused(Decide(Upgrade with { Join = ["1"], Approver = () => false }, answers), 409, "join_no_approver") && answers.Admitted == 1);
        Check(Refused(Decide(Upgrade with { Join = ["1"] }, new Answers { Full = true }), 429, "join_paced") && Refused(Decide(Upgrade with { Join = ["1"] }, new Answers { Paced = true }), 429, "join_paced"));
        // Away from home is said before whether the page can answer, and the page isn't asked.
        var askedApprover = 0;
        Check(Refused(Decide(Upgrade with { Join = ["1"], Trusted = () => false, Approver = () => { askedApprover++; return false; } }, answers), 403, "join_not_home") && askedApprover == 0);
        // Only the one value "1" asks to join.
        Check(Refused(Decide(Upgrade with { Join = ["yes"] }, answers), 401, "token") && Refused(Decide(Upgrade with { Join = ["1", "1"] }, answers), 401, "token") && answers.Admitted == 1);
    }

    private static void Refusals()
    {
        var refusals = new DoorRefusals();
        var lines = Enumerable.Range(1, 250).Select(_ => refusals.Count("token")).OfType<string>().ToList();
        Check(lines.SequenceEqual(["protocol connection refused reason=token", "protocol connection refused reason=token count=100", "protocol connection refused reason=token count=200"]), string.Join(" | ", lines));
        // Per reason, not one in a hundred of all: 99 of one, then another, then the hundredth of the first.
        var mixed = new DoorRefusals();
        var said = new List<string>();
        for (var i = 0; i < 99; i++) if (mixed.Count("token") is { } line) said.Add(line);
        if (mixed.Count("pairing") is { } other) said.Add(other);
        if (mixed.Count("token") is { } hundredth) said.Add(hundredth);
        Check(said.SequenceEqual(["protocol connection refused reason=token", "protocol connection refused reason=pairing", "protocol connection refused reason=token count=100"]), string.Join(" | ", said));
        // A new reason after a noisy one is still said, first time.
        Check(refusals.Count("join_not_home") == "protocol connection refused reason=join_not_home" && refusals.Count("join_not_home") is null && refusals.Total == 252);
    }
}
