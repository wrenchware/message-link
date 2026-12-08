using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

// Reports set up in one command: the page shows a
// command carrying a setup code; where Hermes runs, the installer makes the profile's report token itself and sends
// only its hash with the setup code, which then stops working. The server keeps a pending code's hash in memory only (a
// restart loses it, and the server's owner makes another), and a used one's hash on the token row, so a setup whose
// answer was lost can finish with the same token's hash even after a restart, and another token's hash is told the code
// was already used. An add code (add assistants in one command, ServerPage.HermesAdd.cs) names no profile: its command
// lists the profiles where Hermes runs and sends those chosen, each with its API key and token's hash. They are added
// once Hermes takes every key, before their tokens are saved as any other code's.
internal sealed partial class HermesBackend
{
    /// <summary>How long the server waits for Hermes at each address an add code's command names.</summary>
    internal TimeSpan AddProbeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public AgentSetupIssue IssueSetupCode(string profile) => access.IssueSetupCode(profile);

    public AgentSetupIssue IssueAddCode()
    {
        if (loaded is not { IsCompletedSuccessfully: true }) throw new ArgumentException("The server is still starting. Try again in a minute.");
        return access.IssueAddCode();
    }

    public AgentSetupResult ProbeSetupCode(byte[] codeHash) =>
        loaded is not { IsCompletedSuccessfully: true } || stop.IsCancellationRequested ? new(AgentSetupOutcome.Unavailable) : access.Probe(codeHash);

    public async Task<AgentSetupResult> RedeemSetupCodeAsync(byte[] codeHash, byte[] tokenHash, string address, string? peer, AgentReportPlace? place = null,
        CancellationToken cancellationToken = default)
    {
        if (loaded is not { IsCompletedSuccessfully: true } || stop.IsCancellationRequested) return new(AgentSetupOutcome.Unavailable);
        if (codeHash.Length != 32 || tokenHash.Length != 32) return new(AgentSetupOutcome.Unknown);
        // An add code is used only with the profiles it adds.
        if (access.Pending(codeHash) is { Add: true } addCode) return new(AgentSetupOutcome.Unknown, Tag: addCode.Id);
        return await threads.HoldAsync(_ => access.RedeemAsync(codeHash, [(null, tokenHash)], address, peer, place), cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentSetupResult> RedeemAddCodeAsync(byte[] codeHash, AgentAddRequest add, string address, string? peer, AgentReportPlace? place = null,
        CancellationToken cancellationToken = default)
    {
        if (loaded is not { IsCompletedSuccessfully: true } || stop.IsCancellationRequested) return new(AgentSetupOutcome.Unavailable);
        if (codeHash.Length != 32 || add.Profiles.Count == 0 || add.Profiles.Any(p => p.TokenHash.Length != 32)) return new(AgentSetupOutcome.Unknown);
        var code = access.Pending(codeHash);
        if (code is { Add: false }) return new(AgentSetupOutcome.Unknown, Tag: code.Id);
        // The profiles are added first, outside the gate: asking Hermes takes seconds, and every thread waits on the
        // gate.
        if (code is { Added: false }
            && await access.AddAsync(code, add.Profiles, () => AddCoreAsync(code, add, peer, cancellationToken)).ConfigureAwait(false) is { } failed)
            return failed;
        return await threads.HoldAsync(_ => access.RedeemAsync(codeHash, [.. add.Profiles.Select(p => ((string?)p.Name, p.TokenHash))], address, peer, place),
            cancellationToken).ConfigureAwait(false);
    }

    // Adds an add code's profiles. Hermes is found with the first one's key: at the saved address first and, only when
    // nothing answers there and no assistant depends on it, at each address the command named and at the address the
    // request came from. Hermes answering on the saved address settles it: one Hermes serves every profile here, and
    // another one answering elsewhere would move every assistant to it. Every other key is then tried where Hermes was
    // found. Null once the profiles are saved; otherwise why not, with nothing changed and the code still waiting.
    private async Task<AgentSetupResult?> AddCoreAsync(HermesReportAccess.Code pending, AgentAddRequest add, string? peer, CancellationToken cancellationToken)
    {
        var id = pending.Id;
        var savedText = settings.Address;
        var saved = HermesClient.ParseBase(savedText);
        var named = new List<Uri>();
        void Name(string hostAndPort)
        {
            if (!SafeHostAndPort(hostAndPort) || HermesClient.ParseBase("http://" + hostAndPort) is not { } url || named.Contains(url) || url == saved) return;
            named.Add(url);
        }
        foreach (var address in add.Addresses.Take(HermesReportAccess.MaxAddAddresses)) Name(address);
        if (add.PeerPort is { } port and > 0 and <= 65535 && System.Net.IPAddress.TryParse(peer, out var ip))
            Name((ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + ip + "]" : ip.ToString()) + ":" + port);
        var tried = new List<string>();
        string? problem = null;
        Uri? found = null;
        var first = add.Profiles[0];
        // Only while no other assistant depends on the saved address may another be tried: a Hermes slow to answer
        // there must not move every assistant, and their keys, to whatever answers elsewhere. Moving Hermes is Change
        // assistants' job.
        var settled = saved is not null && settings.Profiles.Count > 0;
        foreach (var url in saved is null ? named : settled ? [saved] : [saved, .. named])
        {
            tried.Add(url.Authority);
            switch (await AskAsync(url, first))
            {
                case null:
                    found = url;
                    break;
                case { Answered: true, Problem: var said }:
                    // Any answer at the saved address settles it, an error too: moving on could move every assistant
                    // elsewhere.
                    problem = said is "error" ? problem ?? said : said;
                    if (url == saved) break;
                    continue;
                default:
                    continue;
            }
            break;
        }
        if (found is null) return Failed(problem ?? (settled ? "saved_unreachable" : "unreachable"), first.Name);
        // Every other profile with its own key, where Hermes was found.
        foreach (var other in add.Profiles.Skip(1))
            if (await AskAsync(found, other) is { } refused) return Failed(refused.Problem, other.Name);

        AgentSetupResult Failed(string why, string profile)
        {
            access.AddFailed(pending, why, tried, profile);
            log($"hermes setup outcome=hermes_refused profile={Tag(profile)} id={id} problem={why} tried={tried.Count}");
            return new(AgentSetupOutcome.HermesRefused, Tag: id, Problem: why, Tried: tried, Profile: profile);
        }

        // Saved under the settings' gate, built on the settings as they are then (another assistant may have been added
        // meanwhile), and only while this code is still its profiles' (not replaced, run out or one of them added by
        // hand while Hermes was asked). Added is set as the settings change, in the same step, so the code is never seen
        // with its profiles there and not yet its own (a page's look in between would drop the code).
        bool committed, moved = false;
        try
        {
            committed = await ConfigureAsync(current => (found.ToString(),
                    [.. current.Profiles.Select(p => new HermesProfileInput(p.Name, null)), .. add.Profiles.Select(p => new HermesProfileInput(p.Name, p.Key, ""))]),
                () =>
                {
                    // Hermes moved on the page while it was asked: what was found may be the old address.
                    if (settings.Address != savedText) return !(moved = true);
                    return access.StillPending(pending);
                },
                () => access.Added(pending),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            log($"hermes setup outcome=add_refused id={id}");
            return new(AgentSetupOutcome.Unknown, Tag: id);
        }
        if (!committed) return new(moved ? AgentSetupOutcome.Unavailable : AgentSetupOutcome.Unknown, Tag: id);
        foreach (var profile in add.Profiles)
            log($"hermes setup outcome=added profile={Tag(profile.Name)} id={id} moved={(saved is not null && found != saved ? 1 : 0)}");
        return null;

        // One profile's key at one address: null when Hermes took it; otherwise whether anything answered there, and
        // how.
        async Task<(bool Answered, string Problem)?> AskAsync(Uri url, AgentAddProfile profile)
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
            bound.CancelAfter(AddProbeTimeout);
            try
            {
                await client.ProbeAsync(url, profile.Name, profile.Key, bound.Token).ConfigureAwait(false);
                return null;
            }
            catch (HermesException failure) when (failure.Failure is not (HermesFailure.Unreachable or HermesFailure.Unknown))
            {
                return (true, failure.Failure switch { HermesFailure.KeyRejected => "key_rejected", HermesFailure.NoProfile => "no_profile", _ => "error" });
            }
            // 502, 503 or 504: Hermes, or something in front of it, answered.
            catch (HermesException failure) when (failure.Code.All(char.IsAsciiDigit)) { return (true, "error"); }
            catch (HermesException) { return (false, "unreachable"); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !stop.IsCancellationRequested) { return (false, "unreachable"); }
        }
    }

    // A host and port as the command sends them: letters, digits, dots, hyphens, underscores, an IPv6 address in
    // brackets, then the port.
    private static bool SafeHostAndPort(string? value) =>
        value is { Length: > 2 and <= 255 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '[' or ']')
        && value.LastIndexOf(':') is var colon and > 0 && int.TryParse(value.AsSpan(colon + 1), System.Globalization.NumberStyles.None, null, out var port) && port is > 0 and <= 65535;

    public AgentSetupState? SetupState(string id) => access.SetupState(id);
}
