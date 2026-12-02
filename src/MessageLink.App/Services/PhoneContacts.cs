using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// Contacts saved through the phone, from this PC (protocol 29): Add to contacts, Existing contact and a contact's photo are handed to the
/// Message Link Server, and a phone with "Save contacts from your PC" on writes them into its Google account, which Google syncs. This PC never talks to Google
/// about contacts. Offered only while such a phone is joined; a PC with no server, or a server below 29, offers nothing.
/// </summary>
/// <remarks>
/// A request is submitted once, by an id made for the person's one action. When the phone answers within <see cref="Settle"/> its answer is what the person is
/// told; otherwise they are told it waits for the phone, and the answer is told when it comes (the <c>phoneContacts</c> signal), while Message Link runs. A submit
/// whose answer was lost is never sent again by itself. Logged by kinds and states only.
/// </remarks>
internal sealed class PhoneContacts
{
    private readonly Func<(ProtocolClient Client, ServerStateCache State)?> seams;
    private readonly Action<string> log;
    private readonly object gate = new();
    private readonly Dictionary<string, Action<PhoneContactState>> waiting = new(StringComparer.Ordinal);
    private ServerStateCache? following;
    private ProtocolClient? followingClient;
    private PhoneContactsStatus? status;
    private DateTimeOffset statusAt;

    public PhoneContacts(Func<(ProtocolClient Client, ServerStateCache State)?> seams, Action<string> log)
    {
        this.seams = seams; this.log = log;
    }

    /// <summary>How long a submit waits for the phone's answer before the person is told it waits for the phone. The harness shortens it.</summary>
    internal TimeSpan Settle { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>How long a status read is trusted before it is read again; the signal reads it again at once.</summary>
    internal TimeSpan StatusAge { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The status changed (the signal, or a connection): Settings reads it again.</summary>
    public event EventHandler? Changed;

    /// <summary>Whether the server this PC uses is known to be older than protocol 29, so it cannot save contacts at all.</summary>
    public bool TooOld => Follow() is { Version: { } version } && version < ProtocolVersion.PhoneContacts;

    /// <summary>Whether this PC uses a server at all (the Contacts card shows only then).</summary>
    public bool HasServer => seams() is not null;

    /// <summary>The phone requests go to (the last turned on), or null when none is joined with the setting on, or the server cannot say.</summary>
    public async Task<ContactsPhone?> PhoneAsync(CancellationToken cancellationToken = default) => (await StatusAsync(cancellationToken).ConfigureAwait(false))?.Phones.FirstOrDefault();

    /// <summary>The server's status, read again when older than <see cref="StatusAge"/>; null with no server, below 29, or unreadable.</summary>
    public async Task<PhoneContactsStatus?> StatusAsync(CancellationToken cancellationToken = default)
    {
        if (Follow() is not { } client || client.Version is { } version && version < ProtocolVersion.PhoneContacts) return null;
        lock (gate) if (status is not null && DateTimeOffset.UtcNow - statusAt < StatusAge) return status;
        try
        {
            var read = await new PhoneContactsProxy(client).StatusAsync(cancellationToken).ConfigureAwait(false);
            lock (gate) { status = read; statusAt = DateTimeOffset.UtcNow; }
            return read;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // Below 29 the server answers not supported: nothing is offered.
            log($"phone contacts status outcome=failed type={failure.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// Hands <paramref name="request"/> to the server and waits up to <see cref="Settle"/> for the phone. Returns where it stands then; when that is
    /// <c>waiting</c>, <paramref name="later"/> is told the answer when it comes. An answer that never came back is <c>unknown</c>, and is not asked again.
    /// </summary>
    public async Task<PhoneContactState> SubmitAsync(PhoneContactRequest request, Action<PhoneContactState> later, CancellationToken cancellationToken = default)
    {
        if (Follow() is not { } client) return new PhoneContactState(request.Id, PhoneContactStates.Refused);
        var answered = new TaskCompletionSource<PhoneContactState>(TaskCreationOptions.RunContinuationsAsynchronously);
        PhoneContactState state;
        try { state = await new PhoneContactsProxy(client).SubmitAsync(request, cancellationToken).ConfigureAwait(false); }
        catch (NotSupportedException)
        {
            // A server below 29, or one that stopped offering it: nothing was kept.
            log($"phone contacts submit kind={request.Kind} outcome=not_supported");
            return new PhoneContactState(request.Id, PhoneContactStates.Refused);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // It may have reached the server: never sent again by itself (an uncertain mutation is never resent), and the person checks before trying again.
            log($"phone contacts submit kind={request.Kind} outcome=unknown type={failure.GetType().Name}");
            return new PhoneContactState(request.Id, PhoneContactStates.Unknown);
        }
        if (state.State == PhoneContactStates.Waiting)
        {
            // Listened for only once the server has it: a results read before then would call it unknown. The signal may have come before the answer did.
            lock (gate) waiting[request.Id] = told => answered.TrySetResult(told);
            _ = ReadResultsAsync();
            var settled = await Task.WhenAny(answered.Task, Task.Delay(Settle, cancellationToken)).ConfigureAwait(false);
            if (settled == answered.Task) state = answered.Task.Result;
            else
            {
                bool handedOver;
                lock (gate)
                {
                    handedOver = waiting.ContainsKey(request.Id);
                    if (handedOver) waiting[request.Id] = later;
                }
                // Gone from the list: a results read took the answer and is telling it to the first listener this moment (it removes, then tells), so it is
                // waited for here rather than lost between the two.
                if (!handedOver) state = await answered.Task.ConfigureAwait(false);
            }
        }
        log($"phone contacts submit kind={request.Kind} outcome={state.State}");
        return state;
    }

    /// <summary>The phone's contacts named like <paramref name="query"/>, for Existing contact: the phone is woken and given a few seconds.</summary>
    public async Task<PhoneContactSearch> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        if (Follow() is not { } client) return new PhoneContactSearch(PhoneContactSearchStates.NoPhone);
        try { return await new PhoneContactsProxy(client).SearchAsync(query, cancellationToken).ConfigureAwait(false); }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            log($"phone contacts search outcome=failed type={failure.GetType().Name}");
            return new PhoneContactSearch(PhoneContactSearchStates.NoAnswer);
        }
    }

    // The client of the server this PC uses, following its signal and its connections once it is first asked for.
    private ProtocolClient? Follow()
    {
        if (seams() is not { } now) return null;
        lock (gate)
        {
            if (!ReferenceEquals(following, now.State))
            {
                if (following is not null) following.PhoneContactsChanged -= Signalled;
                if (followingClient is not null) followingClient.Connected -= Reconnected;
                following = now.State;
                followingClient = now.Client;
                now.State.PhoneContactsChanged += Signalled;
                now.Client.Connected += Reconnected;
                status = null;
            }
        }
        return now.Client;
    }

    private void Reconnected(object? sender, EventArgs e)
    {
        lock (gate) status = null;
        Changed?.Invoke(this, EventArgs.Empty);
        // A server restarted while a request waited: its answer may have come while this PC was away.
        _ = ReadResultsAsync();
    }

    private void Signalled(object? sender, EventArgs e)
    {
        lock (gate) status = null;
        Changed?.Invoke(this, EventArgs.Empty);
        _ = ReadResultsAsync();
    }

    // Where the requests this PC waits on stand: each one answered is told and let go.
    private async Task ReadResultsAsync()
    {
        string[] ids;
        lock (gate) ids = [.. waiting.Keys.Take(PhoneContactLimits.ResultIds)];
        if (ids.Length == 0 || Follow() is not { } client) return;
        try
        {
            var results = await new PhoneContactsProxy(client).ResultsAsync(ids).ConfigureAwait(false);
            foreach (var result in results.Results.Where(result => result.State != PhoneContactStates.Waiting))
            {
                Action<PhoneContactState>? tell;
                lock (gate) if (waiting.Remove(result.Id, out tell)) { } else tell = null;
                try { tell?.Invoke(result); }
                catch (Exception) { /* a listener that fails must not keep the others from hearing */ }
            }
        }
        catch (Exception failure)
        {
            log($"phone contacts results outcome=failed type={failure.GetType().Name}");
        }
    }

    /// <summary>A new request's id: one per action the person took.</summary>
    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// A number in international form ("+" and its digits), or null when it cannot be put in one. A number written with its country code is taken as it is; one
    /// without is read as North American (ten digits, or eleven starting with 1), Google Voice's only numbering plan.
    /// </summary>
    public static string? Canonical(string phone)
    {
        var trimmed = phone.Trim();
        var digits = new string(trimmed.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length < 4) return null;
        if (trimmed.StartsWith('+')) return "+" + digits;
        if (trimmed.StartsWith("00", StringComparison.Ordinal)) return "+" + digits[2..];
        if (digits.Length == 10) return "+1" + digits;
        if (digits.Length == 11 && digits[0] == '1') return "+" + digits;
        return null;
    }
}
