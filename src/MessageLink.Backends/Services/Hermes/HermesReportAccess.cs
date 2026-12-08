using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

/// <summary>
/// Who may post to a Hermes profile's thread from outside a turn: each profile's report token, its waiting setup and
/// add codes, the limits on checks, reports and probes, and what those remember per profile. The chat backend tells it
/// which profiles are set up (<see cref="Commit"/>) and that one is gone (<see cref="ProfilesGoneAsync"/>), and asks it
/// about a token or a code; the thread a report lands in stays the backend's.
/// </summary>
/// <remarks>
/// A token belongs to its profile: a changed address or key keeps it and the profile's waiting codes. A removed profile
/// loses all of it, so the same name added again starts with no token, no code and fresh limits. Token changes are
/// saved under the chat backend's gate, which a report's delivery holds from the token's lookup to the thread's save,
/// so a token turned off never lets one more report in. Everything in memory is under <see cref="sync"/>, which is also
/// where the set of profiles changes: a code issued while a profile is being removed is either dropped with it or
/// refused.
/// </remarks>
internal sealed class HermesReportAccess(HermesStore store, TimeProvider clock, Action<string> log, int maxProfiles)
{
    internal const string ReportSource = "hermes";

    /// <summary>Safety limits per profile, counted from the stored reports' arrival times so a restart resets
    /// nothing.</summary>
    internal static readonly (TimeSpan Window, int Most)[] ReportLimits =
        [(TimeSpan.FromMinutes(1), 6), (TimeSpan.FromHours(1), 30), (TimeSpan.FromDays(1), 200)];

    /// <summary>Checks of a token (<c>GET /v1/reports/check</c>) per profile, in memory: their own allowance, apart
    /// from the reports'.</summary>
    internal static readonly (TimeSpan Window, int Most) CheckLimit = (TimeSpan.FromMinutes(1), 6);

    /// <summary>Probes of one setup code: a minute's allowance and a cap over its life. A probe never uses the code
    /// up.</summary>
    internal static readonly (TimeSpan Window, int Most, int Life) SetupProbeLimit = (TimeSpan.FromMinutes(1), 10, 30);

    /// <summary>The most an add code's command may be used without adding the profile (each use asks Hermes at every
    /// address it names), and the most addresses one use may name.</summary>
    internal const int MaxAddTries = 10, MaxAddAddresses = 4;

    /// <summary>The setup ids remembered for the page (to tell an expired or replaced code from one never made): the
    /// newest this many.</summary>
    internal const int SetupIdsKept = 256;

    private readonly object sync = new();
    private HermesReportTokens tokens = HermesReportTokens.Empty;
    // The profiles set up, in the settings' order, and Hermes's address, as of the last Commit.
    private string[] profiles = [];
    private string? address;

    // A code waiting to be used, by its hash (hex). An add code names no profile when issued: a use binds it to the
    // profiles its command chose (Profiles) while it adds them, and keeps them once Added, so a lost answer or a failed
    // token save can finish with the same code; a use that adds nothing lets them go. Problem, Tried and ProblemProfile
    // say why its last use didn't add them, for the page.
    private readonly Dictionary<string, Code> pending = new(StringComparer.Ordinal);
    // The ids issued, with their profile (none for an add code) and order, so the page can tell an expired or replaced
    // code from one it never made.
    private readonly Dictionary<string, (string? Profile, long Order)> setupIds = new(StringComparer.Ordinal);
    private long issued;
    // Probes by the code's hash (hex).
    private readonly Dictionary<string, Probes> probes = new(StringComparer.Ordinal);
    // The page's last-refusal line, the once-an-hour "too many" note (a restart may repeat it once), checks of a token
    // in the last minute, and when the last report arrived (the threads are read under the backend's gate only; the
    // page reads this without it).
    private readonly Dictionary<string, (string Reason, DateTimeOffset At)> refusals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> tooManyNoted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DateTimeOffset>> checks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> lastReports = new(StringComparer.Ordinal);
    // Files refused for want of space in the last day, in memory: each counts against the reports' limits (a restart
    // forgets them, as it does the checks).
    private readonly Dictionary<string, List<DateTimeOffset>> filesRefused = new(StringComparer.Ordinal);

    /// <summary>A code waiting to be used: a reports code for its <see cref="Profile"/>, or an add code (no profile
    /// until a use binds it to <see cref="Profiles"/>).</summary>
    internal sealed class Code(string hex, string? profile, string id, DateTimeOffset expires)
    {
        public string Hex { get; } = hex;
        public string? Profile { get; } = profile;
        public string Id { get; } = id;
        public DateTimeOffset Expires { get; } = expires;
        public bool Add => Profile is null;
        public IReadOnlyList<string> Profiles { get; set; } = [];
        public bool Added { get; set; }
        public bool Adding { get; set; }
        public int Tries { get; set; }
        public string? Problem { get; set; }
        public string? ProblemProfile { get; set; }
        public IReadOnlyList<string>? Tried { get; set; }
        // The profiles this code is for now.
        public IEnumerable<string> Names => Profile is { } one ? [one] : Profiles;
    }

    private sealed class Probes(IReadOnlyList<string> profiles)
    {
        public IReadOnlyList<string> Profiles { get; } = profiles;
        public List<DateTimeOffset> Recent { get; } = [];
        public int Total { get; set; }
    }

    // ---- the profiles ----

    /// <summary>The settings now in effect. A profile not in them loses its codes and everything remembered of it;
    /// <paramref name="apply"/> runs in the same step, so the backend's settings and these never disagree.</summary>
    public void Commit(HermesSettings settings, Action? apply = null)
    {
        lock (sync)
        {
            var names = settings.Profiles.Select(p => p.Name).ToArray();
            foreach (var gone in profiles.Except(names, StringComparer.Ordinal)) ForgetLocked(gone);
            apply?.Invoke();
            (profiles, address) = (names, settings.Address);
        }
    }

    /// <summary>
    /// The profiles are being removed: their tokens are forgotten on disk first (a crash before the settings are saved
    /// must not leave a token the same name added again would bring back), then their codes, probes and limits. Under
    /// the backend's gate, before the settings are saved; the <see cref="Commit"/> that follows drops anything issued
    /// for them meanwhile. A failed settings save after it leaves the profile with reports off.
    /// </summary>
    public async Task ProfilesGoneAsync(IReadOnlyCollection<string> gone)
    {
        if (gone.Count == 0) return;
        HermesReportTokens? next = null;
        lock (sync)
        {
            foreach (var profile in gone) ForgetLocked(profile);
            if (tokens.Rows.Any(r => gone.Contains(r.Profile))) next = new([.. tokens.Rows.Where(r => !gone.Contains(r.Profile))]);
        }
        if (next is null) return;
        await store.SaveReportTokensAsync(next).ConfigureAwait(false);
        lock (sync) tokens = next;
    }

    // Everything held for a profile, but its token row (ProfilesGoneAsync saves that).
    private void ForgetLocked(string profile)
    {
        foreach (var hex in pending.Where(p => p.Value.Names.Contains(profile)).Select(p => p.Key).ToArray()) pending.Remove(hex);
        foreach (var id in setupIds.Where(p => p.Value.Profile == profile).Select(p => p.Key).ToArray()) setupIds.Remove(id);
        foreach (var hex in probes.Where(p => p.Value.Profiles.Contains(profile)).Select(p => p.Key).ToArray()) probes.Remove(hex);
        refusals.Remove(profile);
        tooManyNoted.Remove(profile);
        checks.Remove(profile);
        lastReports.Remove(profile);
        filesRefused.Remove(profile);
    }

    private bool HasLocked(string profile) => profiles.Contains(profile, StringComparer.Ordinal);

    // ---- tokens ----

    /// <summary>Reads the saved tokens; answers whether the file was there but couldn't be read (read as none until it
    /// can be).</summary>
    public async Task<bool> ReadTokensAsync()
    {
        var read = await store.ReadReportTokensAsync().ConfigureAwait(false);
        lock (sync) tokens = read;
        return store.ReportTokensHeld;
    }

    /// <summary>Forgets the tokens of profiles not set up. Only against settings that loaded with profiles: an
    /// unreadable settings file reads as none, and pruning against that would revoke every live token for
    /// good.</summary>
    public Task PruneAsync()
    {
        string[] gone;
        lock (sync) gone = profiles.Length == 0 ? [] : [.. tokens.Rows.Select(r => r.Profile).Where(p => !HasLocked(p)).Distinct()];
        return ProfilesGoneAsync(gone);
    }

    public IReadOnlyList<AgentReportsState> State
    {
        get
        {
            lock (sync)
                return [.. profiles.Select(name =>
                {
                    var row = tokens.Rows.FirstOrDefault(r => r.Profile == name);
                    var refused = refusals.TryGetValue(name, out var r) ? r : default;
                    return new AgentReportsState(name, row is not null, row?.Created, row is null ? null : refused.Reason, row is null ? null : refused.Reason is null ? null : refused.At,
                        row?.Address, lastReports.TryGetValue(name, out var last) ? last : null, row?.SetupFrom,
                        row is null ? null : AgentReportPlace.Of(row.SetupDevice));
                })];
        }
    }

    /// <summary>A new token for <paramref name="profile"/>: the old one and any waiting code stop. Under the backend's
    /// gate.</summary>
    public async Task<string> IssueTokenAsync(string profile, string? named)
    {
        var token = AgentReportRules.NewToken();
        var tag = AgentReportRules.Tag(token);
        HermesReportTokens next;
        lock (sync)
        {
            if (!HasLocked(profile)) throw new ArgumentException("This Hermes profile isn't set up.");
            // So a setup command's redemption waiting for the gate finds its code gone rather than replacing this
            // token.
            DropCodesLocked(profile);
            next = new([.. tokens.Rows.Where(r => r.Profile != profile),
                new(profile, ReportSource, Convert.ToHexStringLower(AgentReportRules.Hash(token)), tag, clock.GetUtcNow(), string.IsNullOrWhiteSpace(named) ? null : named.Trim())]);
        }
        await store.SaveReportTokensAsync(next).ConfigureAwait(false);
        lock (sync)
        {
            tokens = next;
            refusals.Remove(profile);
        }
        log($"hermes reports on profile={HermesBackend.Tag(profile)} tag={tag}");
        return token;
    }

    /// <summary>Reports off for <paramref name="profile"/>: its token and waiting codes stop. Under the backend's
    /// gate.</summary>
    public async Task TurnOffAsync(string profile)
    {
        HermesReportTokens? next = null;
        lock (sync)
        {
            // So a setup command's redemption waiting for the gate can't turn reports back on.
            DropCodesLocked(profile);
            if (tokens.Rows.Any(r => r.Profile == profile)) next = new([.. tokens.Rows.Where(r => r.Profile != profile)]);
        }
        if (next is not null)
        {
            await store.SaveReportTokensAsync(next).ConfigureAwait(false);
            lock (sync) tokens = next;
        }
        lock (sync) refusals.Remove(profile);
        log($"hermes reports off profile={HermesBackend.Tag(profile)}");
    }

    /// <summary>A token's row, found by its hash; none for a profile not set up.</summary>
    public HermesReportToken? Token(byte[] tokenHash)
    {
        if (tokenHash.Length != 32) return null;
        var hex = Convert.ToHexStringLower(tokenHash);
        lock (sync) return tokens.Rows.FirstOrDefault(r => r.Hash == hex) is { } row && HasLocked(row.Profile) ? row : null;
    }

    public void Refused(byte[] tokenHash, string reason)
    {
        if (Token(tokenHash) is { } row)
            lock (sync) refusals[row.Profile] = (reason, clock.GetUtcNow());
    }

    /// <summary>A check of a token. Checks have a minute's allowance of their own, so the plugin's check at connect or
    /// a setup's checks never leave a long message short of reports (two checks counted as reports could stop a
    /// five-part message). Reports never count them.</summary>
    public AgentReportResult Check(byte[] tokenHash)
    {
        if (Token(tokenHash) is not { } row) return new(AgentReportOutcome.Unknown);
        var now = clock.GetUtcNow();
        var minute = CheckLimit;
        lock (sync)
        {
            if (!checks.TryGetValue(row.Profile, out var recent)) checks[row.Profile] = recent = [];
            recent.RemoveAll(at => now - at >= minute.Window);
            if (recent.Count >= minute.Most) return new(AgentReportOutcome.Limited, RetryAfter: Wait(recent.Order().ToArray()[^minute.Most], minute.Window, now), Tag: row.Tag);
            recent.Add(now);
        }
        return new(AgentReportOutcome.Ready, Tag: row.Tag);
    }

    /// <summary>Whether a report arriving <paramref name="now"/> is over a limit, given the arrival times of the
    /// profile's stored reports, and how long until it is not.</summary>
    public static (bool Limited, TimeSpan RetryAfter) Limit(IEnumerable<DateTimeOffset> arrivals, DateTimeOffset now)
    {
        var all = arrivals.ToArray();
        var limited = false;
        TimeSpan retry = default;
        foreach (var (window, most) in ReportLimits)
        {
            var ordered = all.Where(at => now - at < window).Order().ToArray();
            if (ordered.Length < most) continue;
            var wait = Wait(ordered[^most], window, now);
            if (wait > retry) retry = wait;
            limited = true;
        }
        return (limited, retry);
    }

    /// <summary>Whether the thread's "too many" note is due: at most once an hour, claimed atomically, so two refusals
    /// at the same moment add one note.</summary>
    public bool ClaimTooManyNote(string profile)
    {
        var now = clock.GetUtcNow();
        lock (sync)
        {
            if (tooManyNoted.TryGetValue(profile, out var noted) && now - noted < TimeSpan.FromHours(1)) return false;
            tooManyNoted[profile] = now;
            return true;
        }
    }

    /// <summary>A file from <paramref name="profile"/> was refused for want of space.</summary>
    public void FileRefused(string profile, DateTimeOffset at)
    {
        lock (sync)
        {
            if (!filesRefused.TryGetValue(profile, out var times)) filesRefused[profile] = times = [];
            times.RemoveAll(time => at - time >= TimeSpan.FromDays(1));
            times.Add(at);
        }
    }

    /// <summary>When files from <paramref name="profile"/> were refused for want of space, in the last day.</summary>
    public IReadOnlyList<DateTimeOffset> FilesRefused(string profile)
    {
        lock (sync) return filesRefused.TryGetValue(profile, out var times) ? [.. times] : [];
    }

    /// <summary>A report arrived (or, at load, the thread's last one had).</summary>
    public void Arrived(string profile, DateTimeOffset at)
    {
        lock (sync) lastReports[profile] = at;
    }

    // Until the oldest of the window's newest `most` leaves it; at least a second.
    private static TimeSpan Wait(DateTimeOffset oldest, TimeSpan window, DateTimeOffset now) =>
        oldest + window - now is var wait && wait > TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1);

    // ---- setup and add codes ----

    /// <summary>A setup code for a profile set up here; replaces any it has waiting.</summary>
    public AgentSetupIssue IssueSetupCode(string profile) => Issue(profile);

    /// <summary>An add code: no profile yet, refused while the profiles are full. It replaces any earlier add code no
    /// command is using.</summary>
    public AgentSetupIssue IssueAddCode() => Issue(null);

    private AgentSetupIssue Issue(string? profile)
    {
        var code = AgentReportRules.NewSetupCode();
        var hash = AgentReportRules.Hash(code);
        var id = AgentReportRules.SetupTag(hash);
        var expires = clock.GetUtcNow() + AgentReportRules.SetupLifetime;
        lock (sync)
        {
            if (profile is not null)
            {
                // Asked here, under the lock where the profiles change: asked against the settings outside it, a code
                // could land after a removal dropped the profile's codes and before the new settings took effect, and
                // the same name added again within ten minutes would take it.
                if (!HasLocked(profile)) throw new ArgumentException("This Hermes profile isn't set up.");
                DropCodesLocked(profile);
            }
            else
            {
                if (profiles.Length >= maxProfiles) throw new ArgumentException($"Hermes can have up to {maxProfiles} profiles here.");
                // An add code a command is using stays: replacing it then would leave its profiles added with reports
                // off.
                foreach (var hex in pending.Where(p => p.Value is { Add: true, Adding: false, Added: false }).Select(p => p.Key).ToArray()) Remove(hex);
            }
            var hexHash = Convert.ToHexStringLower(hash);
            pending[hexHash] = new(hexHash, profile, id, expires);
            setupIds[id] = (profile, ++issued);
            if (setupIds.Count > SetupIdsKept) setupIds.Remove(setupIds.MinBy(p => p.Value.Order).Key);
        }
        log($"hermes setup outcome=issued{(profile is null ? " kind=add" : " profile=" + HermesBackend.Tag(profile))} id={id}");
        return new(code, id, expires);
    }

    // A profile's waiting codes stop: a newer one, a token made by hand, or reports turned off.
    private void DropCodesLocked(string profile)
    {
        foreach (var hex in pending.Where(p => p.Value.Names.Contains(profile)).Select(p => p.Key).ToArray()) Remove(hex);
    }

    private void Remove(string hex)
    {
        pending.Remove(hex);
        probes.Remove(hex);
    }

    // A pending code still usable: not expired, and its profile still set up; for an add code, the profiles it is adding
    // not set up yet until this code adds them (one added by hand meanwhile isn't this code's to finish), and every one
    // set up after.
    private Code? PendingLocked(string hex)
    {
        if (!pending.TryGetValue(hex, out var code)) return null;
        // An add code that has added its profiles does not run out: what remains is turning reports on, and a code
        // dropped then would leave them added with reports off and its command unable to finish.
        var live = clock.GetUtcNow() < code.Expires || code.Added || code.Adding;
        var fits = code.Profile is { } one ? HasLocked(one) : code.Added ? code.Profiles.All(HasLocked) : !code.Profiles.Any(HasLocked);
        if (live && fits) return code;
        Remove(hex);
        return null;
    }

    // The token rows a code was used for, while their profiles are set up.
    private HermesReportToken[] UsedForLocked(string hex) => [.. tokens.Rows.Where(r => r.SetupHash == hex && HasLocked(r.Profile))];

    public AgentSetupResult Probe(byte[] codeHash)
    {
        if (codeHash.Length != 32) return new(AgentSetupOutcome.Unknown);
        var hex = Convert.ToHexStringLower(codeHash);
        var id = AgentReportRules.SetupTag(codeHash);
        var now = clock.GetUtcNow();
        lock (sync)
        {
            var code = PendingLocked(hex);
            string[] names = code is not null ? [.. code.Names] : [.. UsedForLocked(hex).Select(r => r.Profile)];
            if (code is null && names.Length == 0) return new(AgentSetupOutcome.Unknown);
            if (!probes.TryGetValue(hex, out var seen)) probes[hex] = seen = new(names);
            seen.Recent.RemoveAll(at => now - at >= SetupProbeLimit.Window);
            if (seen.Total >= SetupProbeLimit.Life) return new(AgentSetupOutcome.Unknown, Tag: id);
            if (seen.Recent.Count >= SetupProbeLimit.Most)
                return new(AgentSetupOutcome.Limited, Wait(seen.Recent.Order().ToArray()[^SetupProbeLimit.Most], SetupProbeLimit.Window, now), id);
            seen.Recent.Add(now);
            seen.Total++;
            // A pending add code's command lists only the profiles not set up here, and no more than fit.
            return code is { Add: true }
                ? new(AgentSetupOutcome.Ready, Tag: id, Added: [.. profiles], Room: Math.Max(0, maxProfiles - profiles.Length))
                : new(AgentSetupOutcome.Ready, Tag: id);
        }
    }

    /// <summary>The pending code with this hash, when there is one (a used, unknown or run-out code has none).</summary>
    public Code? Pending(byte[] codeHash)
    {
        if (codeHash.Length != 32) return null;
        lock (sync) return PendingLocked(Convert.ToHexStringLower(codeHash));
    }

    /// <summary>
    /// One use of an add code that hasn't added its profiles: binds it to <paramref name="chosen"/> (each a valid name,
    /// none set up or being added by another command, all fitting), then <paramref name="addProfiles"/> asks Hermes and
    /// saves them, and answers null once they are saved, otherwise why not; a use that adds nothing lets the profiles
    /// go. One use at a time (two at once would both ask Hermes and both save the profiles), and at most
    /// <see cref="MaxAddTries"/> that reach Hermes.
    /// </summary>
    public async Task<AgentSetupResult?> AddAsync(Code code, IReadOnlyList<AgentAddProfile> chosen, Func<Task<AgentSetupResult?>> addProfiles)
    {
        var names = chosen.Select(p => p.Name).ToArray();
        if (names.Length == 0 || names.Distinct(StringComparer.Ordinal).Count() != names.Length || !names.All(HermesClient.ValidProfile)
            || chosen.Any(p => p.Key.Length is 0 or > 512 || p.Key.Any(c => c is < '!' or > '~')))
            return new(AgentSetupOutcome.Unknown, Tag: code.Id);
        lock (sync)
        {
            if (code.Adding) return new(AgentSetupOutcome.Unavailable, Tag: code.Id);
            // Another command adding one of them: both would ask Hermes and save it.
            if (pending.Values.Any(other => other != code && (other.Adding || other.Added) && other.Profiles.Intersect(names).Any()))
                return new(AgentSetupOutcome.Unavailable, Tag: code.Id);
            if (names.FirstOrDefault(HasLocked) is { } taken) return RefusedLocked(code, "already_added", taken);
            if (profiles.Length + names.Length > maxProfiles) return RefusedLocked(code, "too_many", null);
            if (++code.Tries > MaxAddTries)
            {
                // Used up for good: the command then says to make a new one.
                if (pending.GetValueOrDefault(code.Hex) == code) Remove(code.Hex);
                log($"hermes setup outcome=add_tries_spent id={code.Id}");
                return new(AgentSetupOutcome.Unknown, Tag: code.Id);
            }
            (code.Profiles, code.Adding) = (names, true);
        }
        AgentSetupResult? failed = null;
        try { return failed = await addProfiles().ConfigureAwait(false); }
        catch { failed = new(AgentSetupOutcome.Unknown); throw; }
        finally
        {
            lock (sync)
            {
                code.Adding = false;
                if (failed is not null && !code.Added) code.Profiles = [];
            }
        }
    }

    // A chosen profile this code can't add: nothing changes, and the page says why.
    private AgentSetupResult RefusedLocked(Code code, string problem, string? profile)
    {
        (code.Problem, code.ProblemProfile, code.Tried) = (problem, profile, null);
        log($"hermes setup outcome=add_refused problem={problem} id={code.Id}");
        return new(AgentSetupOutcome.ProfileRefused, Tag: code.Id, Problem: problem, Profile: profile);
    }

    /// <summary>Why an add code's last use didn't add its profiles, for the page.</summary>
    public void AddFailed(Code code, string problem, IReadOnlyList<string> tried, string? profile)
    {
        lock (sync) (code.Problem, code.ProblemProfile, code.Tried) = (problem, profile, tried);
    }

    /// <summary>Whether <paramref name="code"/> may still add its profiles: not replaced, run out, or any of them
    /// added by hand meanwhile, and all of them fitting.</summary>
    public bool StillPending(Code code)
    {
        lock (sync) return PendingLocked(code.Hex) == code && profiles.Length + code.Profiles.Count <= maxProfiles;
    }

    /// <summary>The add code's profiles are saved: called inside the <see cref="Commit"/> that sets them up, so the
    /// code is never seen with its profiles there and not yet its own (a page's look in between would drop the
    /// code).</summary>
    public void Added(Code code)
    {
        lock (sync) (code.Added, code.Problem, code.ProblemProfile, code.Tried) = (true, null, null, null);
    }

    /// <summary>
    /// Uses a code: each profile's token becomes the one whose hash is given beside it (a reports code gives one, with
    /// no profile: its own). An add code is used only once it added its profiles, with each of them named once. Used
    /// already, the same tokens' hashes are the same setup (its answer was lost), done again with nothing changed; any
    /// other was someone else. Under the backend's gate.
    /// </summary>
    public async Task<AgentSetupResult> RedeemAsync(byte[] codeHash, IReadOnlyList<(string? Profile, byte[] TokenHash)> sent, string named, string? peer, AgentReportPlace? place)
    {
        var hex = Convert.ToHexStringLower(codeHash);
        var id = AgentReportRules.SetupTag(codeHash);
        var hashes = sent.Select(s => Convert.ToHexStringLower(s.TokenHash)).ToArray();
        (string Profile, string Hash)[] rows;
        HermesReportTokens next;
        lock (sync)
        {
            if (UsedForLocked(hex) is { Length: > 0 } used)
            {
                var same = used.Length == sent.Count && sent.Select((s, i) => (s.Profile, Hash: hashes[i])).All(s => used.Any(r => r.Hash == s.Hash && (s.Profile is null || s.Profile == r.Profile)));
                log($"hermes setup outcome={(same ? "repeat" : "already_used")} profiles={used.Length} id={id}");
                return new(same ? AgentSetupOutcome.Done : AgentSetupOutcome.AlreadyUsed, Tag: id, Hermes: same ? address : null);
            }
            if (PendingLocked(hex) is not { } code) return new(AgentSetupOutcome.Unknown, Tag: id);
            if (code.Profile is { } one)
            {
                if (sent.Count != 1 || sent[0].Profile is not null) return new(AgentSetupOutcome.Unknown, Tag: id);
                rows = [(one, hashes[0])];
            }
            else
            {
                // Each profile the code added, once, and no other.
                if (!code.Added || sent.Any(s => s.Profile is null) || sent.Count != code.Profiles.Count
                    || !sent.Select(s => s.Profile!).Order(StringComparer.Ordinal).SequenceEqual(code.Profiles.Order(StringComparer.Ordinal)))
                    return new(AgentSetupOutcome.Unknown, Tag: id);
                rows = [.. sent.Select((s, i) => (s.Profile!, hashes[i]))];
            }
            // A token's hash already in use (another profile's, or this one's current), or given twice, is refused: each
            // profile's token is its own.
            if (hashes.Distinct(StringComparer.Ordinal).Count() != hashes.Length || tokens.Rows.Any(r => hashes.Contains(r.Hash))) return new(AgentSetupOutcome.AlreadyUsed, Tag: id);
            var now = clock.GetUtcNow();
            var device = place is AgentReportPlace.TailnetDevice tailnetDevice ? tailnetDevice.Addresses.Select(a => a.ToString()).ToArray() : null;
            next = new([.. tokens.Rows.Where(r => !rows.Any(row => row.Profile == r.Profile)),
                .. rows.Select(row => new HermesReportToken(row.Profile, ReportSource, row.Hash, AgentReportRules.TagOfHash(Convert.FromHexString(row.Hash)), now, named, hex, code.Id, peer,
                    device is null ? null : [.. device]))]);
        }
        // The old tokens keep working until this is on disk; a failed save leaves the code waiting and the old tokens as
        // they were.
        await store.SaveReportTokensAsync(next).ConfigureAwait(false);
        lock (sync)
        {
            tokens = next;
            Remove(hex);
            foreach (var row in rows) refusals.Remove(row.Profile);
        }
        foreach (var row in rows)
            log($"hermes setup outcome=done profile={HermesBackend.Tag(row.Profile)} id={id} tag={AgentReportRules.TagOfHash(Convert.FromHexString(row.Hash))}");
        return new(AgentSetupOutcome.Done, Tag: id, Hermes: HermesAddress);
    }

    public string? HermesAddress
    {
        get { lock (sync) return address; }
    }

    public AgentSetupState? SetupState(string id)
    {
        lock (sync)
        {
            // Done is read from the token rows first: they outlive a restart, which forgets the ids issued.
            if (profiles.Select(name => tokens.Rows.FirstOrDefault(r => r.Profile == name && r.SetupId == id)).OfType<HermesReportToken>().ToArray() is { Length: > 0 } done)
                return new(AgentSetupPhase.Done, At: done[0].Created, Address: done[0].Address, From: done[0].SetupFrom, Hermes: address, Profiles: [.. done.Select(r => r.Profile)]);
            if (!setupIds.TryGetValue(id, out var issuedFor)) return null;
            var waiting = pending.FirstOrDefault(p => p.Value.Id == id);
            if (waiting.Value is { } code)
                return PendingLocked(waiting.Key) is not null
                    ? new(AgentSetupPhase.Waiting, code.Expires, Problem: code.Problem, Tried: code.Tried, Profile: code.ProblemProfile)
                    : new(AgentSetupPhase.Expired);
            // Gone without being used here: replaced when a newer code of its kind is waiting (for its profile, or
            // another add code), or a token was made since; otherwise it ran out.
            return pending.Values.Any(p => p.Profile == issuedFor.Profile) ? new(AgentSetupPhase.Replaced) : new(AgentSetupPhase.Expired);
        }
    }
}
