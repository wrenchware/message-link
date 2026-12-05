using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using static ProtocolTransportChecks;

// Only words written for a person cross in a reply (Sentence): an exception carrying a path and a phone number, thrown
// from a backend, from the server's schedule and from a journaled send, reaches the client as the fixed sentence for its
// code. Every frame the server writes to the client is recorded on its way (Relay) and searched for the private text,
// over each wire the catalogue runs this on. The text is synthetic; nothing here touches a provider or a real store.
internal static class ProtocolPrivateTextChecks
{
    private const string Private = @"C:\Users\someone\AppData\Local\private.db is locked for +1 555 0100";
    private static readonly string[] Marks = ["someone", "private.db", "555 0100", "5550100"];

    public static async Task RunAsync()
    {
        await BackendAsync();
        await ScheduledAsync();
        await JournaledAsync();
    }

    private static Exception[] Thrown() =>
    [
        new InvalidOperationException(Private), new ArgumentException(Private), new IOException(Private), new HttpRequestException(Private),
        new NotSupportedException(Private), new OperationCanceledException(Private), new KeyNotFoundException(Private),
        new Exception(Private, new InvalidOperationException(Private)),
        // Shaped like the code word an account_failed error carries, with a phone number in it.
        new InvalidOperationException("synthetic_5550100"),
    ];

    // Every read in the conformance catalogue, and a Hermes approval, whose port's own refusals cross in words.
    private static async Task BackendAsync()
    {
        var fake = new Fake();
        var hermes = new Hermes();
        using var relay = new Relay(All(fake) with { HermesAccount = hermes });
        var state = new ServerStateCache();
        state.Apply(FakeState());
        using var client = new ProtocolClient(relay.Client, "0.0.0-test", cache: state);
        var messaging = new MessagingProxy(client, state);
        var directory = new DirectoryProxy(client, state);
        var media = new MediaProxy(client, state);
        var proxied = new ProtocolServices(new ChatBackendProxy(client), messaging, messaging, messaging, messaging, messaging, directory, directory, directory,
            new SearchProxy(client), messaging, messaging, media, new SnoozeProxy(client), messaging, messaging, directory, directory);
        var asked = 0;
        foreach (var exception in Thrown())
        {
            fake.Enter = (_, _) => Task.FromException(exception);
            hermes.Failure = exception;
            foreach (var (method, call) in Cases)
            {
                if (method is ProtocolMethods.MessagesPeek or ProtocolMethods.MessagesPeekWhole) continue; // a miss, not an error
                Check(await Catch(() => call(proxied)) is not null, method + " swallowed " + exception.GetType().Name);
                asked++;
            }
            Check(await Catch(() => client.MutateAsync<HermesApprovalParams, HermesApprovalAnswer>(ProtocolMethods.AccountsHermesAnswerApproval,
                new(ProtocolClient.NewOperationId(), "hermes:synthetic", "hermes:synthetic:card", true))) is not null);
            asked++;
        }
        Clean(relay, asked);
        // A Hermes argument check keeps the code it always had, in the fixed words.
        hermes.Failure = new ArgumentException(Private);
        await Catch(() => client.MutateAsync<HermesApprovalParams, HermesApprovalAnswer>(ProtocolMethods.AccountsHermesAnswerApproval,
            new(ProtocolClient.NewOperationId(), "hermes:synthetic", "hermes:synthetic:card", true)));
        string answered;
        lock (relay.ToClient) answered = relay.ToClient.Last(frame => frame.Contains("\"t\":\"res\"", StringComparison.Ordinal));
        Check(answered.Contains("\"code\":\"invalid_request\"", StringComparison.Ordinal), "a Hermes argument check answered " + answered);
        Console.WriteLine($"PASS {asked} replies to a backend's exception carrying a path and a phone number say neither, whatever its type");
    }

    // The schedule's store throws as its key is read, inside the engine's start, which every command runs first.
    private static async Task ScheduledAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-private-text-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SharedStateStore(Path.Combine(folder, SharedStateStore.FileName), new ClientProtector());
            Exception failure = new InvalidOperationException(Private);
            store.Attach(null, _ => Task.FromException<string?>(failure));
            var fake = new Fake();
            var journal = new OperationJournal();
            using var scheduled = new ServerScheduledSends(store, fake, fake, fake, null, journal, new ServerUnsettledSends(store), new ServerScheduled(), _ => { });
            using var relay = new Relay(All(fake) with { Scheduled = scheduled }, journal);
            using var client = new ProtocolClient(relay.Client, "0.0.0-test");
            var proxy = new ScheduledProxy(client);
            var asked = 0;
            foreach (var thrown in Thrown())
            {
                failure = thrown;
                // Refused, or (a type the schedule does not catch) the server's own failure: either way, no words of it.
                await Catch(() => proxy.CreateAsync(new ScheduledCreateParams(ProtocolClient.NewOperationId(), "chat-1", "synthetic words", DateTimeOffset.UtcNow.AddHours(1))));
                await Catch(() => proxy.CancelAsync(new ScheduledCommandParams(ProtocolClient.NewOperationId(), "scheduled:synthetic", 0)));
                asked += 2;
            }
            Clean(relay, asked);
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
        Console.WriteLine("PASS A scheduled command whose store throws a path and a phone number is refused without either");
    }

    // A send that threw, answered from the journal when it is asked again, and the journal as written.
    private static async Task JournaledAsync()
    {
        var fake = new Fake();
        var written = new Written();
        var journal = new OperationJournal(store: written) { FlushDelay = TimeSpan.FromHours(1) };
        using var relay = new Relay(All(fake), journal);
        using var client = new ProtocolClient(relay.Client, "0.0.0-test");
        var asked = 0;
        foreach (var thrown in Thrown())
        {
            fake.Enter = (_, _) => Task.FromException(thrown);
            var send = new SendTextParams(ProtocolClient.NewOperationId(), "chat-1", "synthetic words");
            Check(await Catch(() => client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, send)) is not null);
            Check(await Catch(() => client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, send)) is not null);
            asked += 2;
        }
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == Thrown().Length, "a send asked again ran again");
        Clean(relay, asked);
        await journal.FlushAsync();
        var kept = System.Text.Encoding.UTF8.GetString(written.Blob ?? []);
        Check(kept.Length > 0 && !Marks.Any(mark => kept.Contains(mark, StringComparison.Ordinal)), "the journal kept the private text");
        Console.WriteLine("PASS A journaled send that threw a path and a phone number answers without either, the first time, when asked again and in the journal");
    }

    // Every answer the client was sent, read for the private text.
    private static void Clean(Relay relay, int asked)
    {
        string[] frames;
        lock (relay.ToClient) frames = [.. relay.ToClient];
        var answers = frames.Count(frame => frame.Contains("\"t\":\"res\"", StringComparison.Ordinal));
        Check(answers >= asked, $"{answers} answers for {asked} requests");
        var leaked = frames.Where(frame => Marks.Any(mark => frame.Contains(mark, StringComparison.Ordinal))).ToArray();
        Check(leaked.Length == 0, "a reply carried the private text: " + (leaked.Length > 0 ? leaked[0] : ""));
    }

    private sealed class Hermes : IHermesAccount
    {
        public Exception Failure = new InvalidOperationException();
        public HermesAccountState State => HermesAccountState.None;
        public event EventHandler? Changed { add { } remove { } }
        public Task ConfigureAsync(string? address, IReadOnlyList<HermesProfileInput> profiles, CancellationToken cancellationToken = default) => Task.FromException(Failure);
        public Task NewConversationAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromException(Failure);
        public Task<string> AnswerApprovalAsync(string chatId, string messageId, bool approve, CancellationToken cancellationToken = default) => Task.FromException<string>(Failure);
    }

    private sealed class Written : IOperationJournalStore
    {
        public byte[]? Blob;
        public Task<byte[]?> ReadAsync() => Task.FromResult(Blob);
        public Task WriteAsync(byte[] value) { Blob = value; return Task.CompletedTask; }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolPrivateTextChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
