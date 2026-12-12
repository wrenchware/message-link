using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using Frames = MessageLink.Protocol.Frames;

// The wire contract (src/MessageLink.Protocol): frames, version negotiation, error mapping and that every Core record a
// listed method takes or returns survives the JSON conventions unchanged. Nothing here opens a transport.
internal static class ProtocolChecks
{
    public static Task RunAsync()
    {
        FrameShapes();
        Parsing();
        Versions();
        OldVersionsOnlyInCatalogue();
        Errors();
        ErrorsOverTheWire();
        Conventions();
        RecordRoundTrips();
        GeneratedShapes();
        Methods();
        return Task.CompletedTask;
    }

    // Every sampled type is read and written by generated shapes (ProtocolJsonContext), and what they put on the wire,
    // and read from it, is exactly what building the shapes by reflection over the same options did: the fully
    // populated samples and the sparse ones, both ways.
    private static void GeneratedShapes()
    {
        var reflected = new JsonSerializerOptions(ProtocolJson.Options)
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver { Modifiers = { DropComputed } },
        };
        reflected.MakeReadOnly();
        var samples = Samples();
        foreach (var (type, value) in samples)
        {
            Check(ProtocolJson.Options.GetTypeInfo(type).OriginatingResolver == ProtocolJsonContext.Default, type.Name + " is not read and written by a generated shape");
            var generated = JsonSerializer.Serialize(value, type, ProtocolJson.Options);
            var byReflection = JsonSerializer.Serialize(value, type, reflected);
            Check(generated == byReflection, type.Name + " is written differently by its generated shape");
            Check(JsonSerializer.Serialize(JsonSerializer.Deserialize(byReflection, type, ProtocolJson.Options), type, reflected) == byReflection,
                type.Name + " is read differently by its generated shape");
        }
        foreach (var value in new object[] { Chat(false), Message(false), Person(false) })
            Check(JsonSerializer.Serialize(value, value.GetType(), ProtocolJson.Options) == JsonSerializer.Serialize(value, value.GetType(), reflected), value.GetType().Name + " sparse");
        Console.WriteLine($"PASS {samples.Count} sampled types have generated shapes that write and read the wire exactly as reflection did");

        // The protected rows (PrivateStateJson, the serializer's defaults): the saved list's conversations and a
        // conversation's saved copy, full and sparse.
        var state = MessageLink.Presentation.Services.PrivateStateJson.Options;
        foreach (var value in new object[] { Chat(true), Chat(false), new[] { Chat(true), Chat(false) }, new[] { "a", "b" },
            new MessageLink.Core.Services.SavedThreadCopy([Message(true), Message(false)], "epoch.7", true) })
        {
            var type = value.GetType();
            Check(state.GetTypeInfo(type).OriginatingResolver == MessageLink.Presentation.Services.PrivateStateJsonContext.Default, type.Name + " row has no generated shape");
            var generated = JsonSerializer.Serialize(value, type, state);
            var byReflection = JsonSerializer.Serialize(value, type, JsonSerializerOptions.Default);
            Check(generated == byReflection, type.Name + " row is written differently by its generated shape");
            Check(JsonSerializer.Serialize(JsonSerializer.Deserialize(byReflection, type, state), type, JsonSerializerOptions.Default) == byReflection, type.Name + " row is read differently");
        }
        Console.WriteLine("PASS The saved list's conversations and a conversation's saved copy are written and read by generated shapes exactly as by reflection");

        static void DropComputed(System.Text.Json.Serialization.Metadata.JsonTypeInfo info)
        {
            if (info.Kind != System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object) return;
            for (var i = info.Properties.Count - 1; i >= 0; i--)
                if (info.Properties[i].Set is null) info.Properties.RemoveAt(i);
        }
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, ProtocolJson.Options);

    private static void FrameShapes()
    {
        var parameters = ProtocolJson.ToElement(new MessagesPageParams("chat-1", "cursor-9"));
        var frames = new Frame[]
        {
            new HelloFrame(1, "0.1.391", Client: "windows"),
            new HelloFrame(1, "0.1.391", Server: HelloFrame.ServerName),
            new RequestFrame("r1", ProtocolMethods.MessagesPage, parameters),
            new RequestFrame("r2", ProtocolMethods.AccountsList),
            ResponseFrame.Success("r1", new Page<string>(["a"], false, null, null)),
            ResponseFrame.Success<string?>("r3", null),
            ResponseFrame.Failure("r4", new ProtocolError(ProtocolErrorCodes.RateLimited, $"Slow down.", Transient: true)),
            new CancelFrame("r1"),
            new EventFrame(42, "epoch-1", "chatChanged", ProtocolJson.ToElement(new ChatIdParams("chat-1"))),
        };
        var kinds = new[] { "hello", "hello", "req", "req", "res", "res", "res", "cancel", "event" };
        for (var i = 0; i < frames.Length; i++)
        {
            var text = Frames.Serialize(frames[i]);
            Check(text.Contains($"\"t\":\"{kinds[i]}\""));
            Check(!Regex.IsMatch(text, "\"[A-Z]\\w*\":"), "property names are camelCase");
            Check(Frames.TryParse(text, out var back, out var error) && error is null && back!.GetType() == frames[i].GetType());
            Check(Frames.Serialize(back!) == text, "re-serialized frame differs");
            Check(Frames.TryParse(Frames.SerializeToUtf8(frames[i]), out var fromBytes, out _) && Frames.Serialize(fromBytes!) == text);
        }
        Check(Frames.Serialize(frames[0]) == "{\"t\":\"hello\",\"protocol\":1,\"app\":\"0.1.391\",\"client\":\"windows\"}");
        Check(Frames.Serialize(frames[3]) == "{\"t\":\"req\",\"id\":\"r2\",\"method\":\"accounts.list\"}");
        Check(Frames.Serialize(frames[6]) == "{\"t\":\"res\",\"id\":\"r4\",\"error\":{\"code\":\"rate_limited\",\"message\":\"Slow down.\",\"transient\":true}}");
        Check(Frames.Serialize(frames[5]) == "{\"t\":\"res\",\"id\":\"r3\",\"result\":null}");
        Check(Frames.TryParse(Frames.Serialize(frames[5]), out var literalNull, out _) && ((ResponseFrame)literalNull!).HasResult
            && ((ResponseFrame)literalNull).Result.ValueKind == JsonValueKind.Null);
        var request = (RequestFrame)(Frames.TryParse(Frames.Serialize(frames[2]), out var parsed, out _) ? parsed! : throw new Exception());
        Check(request.ParamsAs<MessagesPageParams>() == new MessagesPageParams("chat-1", "cursor-9"));
        Console.WriteLine("PASS Every frame type carries its t discriminator, camelCase names and reads back unchanged");
    }

    private static void Parsing()
    {
        // Unknown members are ignored, and "t" may sit anywhere in the object.
        Check(Frames.TryParse("{\"id\":\"r1\",\"extra\":{\"x\":[1,2]},\"method\":\"chats.get\",\"t\":\"req\",\"future\":true,\"params\":{\"chatId\":\"c\",\"more\":1}}", out var frame, out _)
            && frame is RequestFrame { Id: "r1", Method: "chats.get" } req && req.ParamsAs<ChatIdParams>() == new ChatIdParams("c"));
        Check(Frames.TryParse("{\"t\":\"req\",\"id\":\"r\",\"method\":\"x.y\",\"params\":null}", out var nullParams, out _) && nullParams is RequestFrame { HasParams: false });
        Check(Frames.TryParse("{\"t\":\"cancel\",\"id\":\"r1\",\"why\":\"because\"}", out var cancel, out _) && cancel is CancelFrame { Id: "r1" });
        Check(Frames.TryParse("{\"t\":\"hello\",\"protocol\":1,\"app\":\"1\",\"capabilities\":[\"x\"]}", out _, out _));
        Console.WriteLine("PASS Unknown properties are ignored and t may appear anywhere");

        // Everything else is refused with invalid_request and no exception, and the input is not echoed.
        var bad = new[]
        {
            "{\"t\":\"nope\",\"id\":\"secret-id-77\"}", "{\"id\":\"secret-id-77\"}", "{\"t\":5}", "{\"t\":null}", "[]", "\"req\"", "null", "42", "", "{", "{\"t\":\"req\"",
            "not json secret-id-77", "{\"t\":\"req\",\"id\":\"\",\"method\":\"chats.get\"}", "{\"t\":\"req\",\"id\":\"r\"}", "{\"t\":\"req\",\"id\":1,\"method\":\"x.y\"}",
            "{\"t\":\"req\",\"id\":\"r\",\"method\":\"x.y\",\"params\":[1]}",
            "{\"t\":\"res\",\"id\":\"r\"}", "{\"t\":\"res\",\"id\":\"r\",\"result\":1,\"error\":{\"code\":\"internal\",\"message\":\"m\"}}",
            "{\"t\":\"res\",\"result\":1}", "{\"t\":\"cancel\"}", "{\"t\":\"hello\",\"protocol\":\"one\",\"app\":\"1\"}", "{\"t\":\"hello\",\"protocol\":1}",
        };
        foreach (var text in bad)
        {
            Check(!Frames.TryParse(text, out var none, out var error) && none is null && error is { Code: ProtocolErrorCodes.InvalidRequest }, text);
            Check(!error!.Message.Text.Contains("secret"), text);
        }
        Check(!Frames.TryParse(new byte[] { 0xFF, 0xFE, 0x7B }, out _, out var binary) && binary!.Code == ProtocolErrorCodes.InvalidRequest);
        Console.WriteLine("PASS A malformed, unknown or incomplete frame is refused as invalid_request without throwing or echoing it");
    }

    private static void Versions()
    {
        Check(ProtocolVersion.Current == 39 && ProtocolVersion.NeverHeld == 39 && ProtocolVersion.ScheduledNames == 38 && ProtocolVersion.ScheduledFiles == 37 && ProtocolVersion.RefusedRows == 35 && ProtocolVersion.HeldHistory == 33 && ProtocolVersion.HermesApprovals == 32 && ProtocolVersion.Hermes == 31 && ProtocolVersion.MultipleAccounts == 30 && ProtocolVersion.PhoneContacts == 29 && ProtocolVersion.JoinLinks == 27 && ProtocolVersion.PushTest == 27 && ProtocolVersion.ServerBackup == 26 && ProtocolVersion.Feed == 25 && ProtocolVersion.WholeHistory == 24 && ProtocolVersion.ConversationSync == 23 && ProtocolVersion.JoinFinish == 22 && ProtocolVersion.JoinRequests == 21 && ProtocolVersion.ServerAdmin == 20 && ProtocolVersion.ServerLogs == 18 && ProtocolVersion.StateImport == 11 && ProtocolVersion.Minimum == 25 && ProtocolVersion.Supported == 27);
        // A server answers every client from 25 (Minimum) to its own version, and refuses one older, whatever its lowest.
        Check(Enumerable.Range(ProtocolVersion.Minimum, ProtocolVersion.Current - ProtocolVersion.Minimum + 1).All(version => ProtocolVersion.Negotiate(version) == version && ProtocolVersion.Negotiate(version, 1) == version)
            && Enumerable.Range(1, ProtocolVersion.Minimum - 1).All(version => ProtocolVersion.Negotiate(version) is null && ProtocolVersion.Negotiate(version, 1) is null)
            && ProtocolVersion.Negotiate(40, 1) == 39 && ProtocolVersion.Negotiate(-1) is null && ProtocolVersion.Negotiate(int.MaxValue) is null);
        Console.WriteLine("PASS Version negotiation accepts the supported range and nothing else");
    }

    // A version older than every peer a server or client takes (ProtocolVersion.Minimum) only says what an entry of the
    // catalogue came with, so no code keeps a path for a peer that old. The catalogue is ProtocolVersion itself and the
    // shared categories (Core's Protocol folder), ProtocolMethods (the methods) and Frames (the event kinds and the
    // signals). A comment is not a read. The one rule a check reads from the source for, since a constant leaves
    // nothing in what is built.
    private static void OldVersionsOnlyInCatalogue()
    {
        var old = typeof(ProtocolVersion).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && (int)field.GetRawConstantValue()! < ProtocolVersion.Minimum).Select(field => field.Name).ToArray();
        Check(old.Contains(nameof(ProtocolVersion.Original)) && old.Contains(nameof(ProtocolVersion.WholeHistory)), "the old versions were not found");
        var read = new Regex(@"\bProtocolVersion\.(" + string.Join("|", old) + @")\b");
        var source = Path.Combine(RepositoryRoot(), "src");
        var protocol = Path.Combine(source, "MessageLink.Protocol");
        var core = Path.Combine(source, "MessageLink.Core", "Protocol");
        static bool Built(string path) => path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}");
        bool Catalogue(string path) => Path.GetDirectoryName(path) == core
            || Path.GetDirectoryName(path) == protocol && (Path.GetFileName(path) is "Frames.cs" || Path.GetFileName(path).StartsWith("ProtocolMethods.", StringComparison.Ordinal));
        var reads = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories).Where(path => !Built(path) && !Catalogue(path))
            .SelectMany(path => File.ReadLines(path).Select((text, index) => (Path: path, Code: text.Split("//")[0], Line: index + 1)))
            .Where(line => read.IsMatch(line.Code) || line.Code.Contains("using static MessageLink.Protocol.ProtocolVersion", StringComparison.Ordinal))
            .Select(line => $"{Path.GetRelativePath(source, line.Path)}:{line.Line}").ToList();
        Check(reads.Count == 0, "a version older than the oldest peer is read outside the catalogue: " + string.Join(", ", reads));
        Console.WriteLine($"PASS The {old.Length} versions older than the oldest peer are read only by the catalogue");
    }

    private static void Errors()
    {
        var expectedCodes = new Dictionary<BackendFailure, string>
        {
            [BackendFailure.Unavailable] = "unavailable", [BackendFailure.AuthenticationRequired] = "authentication_required",
            [BackendFailure.Forbidden] = "forbidden", [BackendFailure.Unsupported] = "unsupported", [BackendFailure.RateLimited] = "rate_limited",
            [BackendFailure.InvalidResponse] = "invalid_response", [BackendFailure.ServerError] = "server_error", [BackendFailure.NotReady] = "not_ready",
        };
        Check(Enum.GetValues<BackendFailure>().All(expectedCodes.ContainsKey), "a BackendFailure member has no pinned code");
        foreach (var (failure, code) in expectedCodes)
            foreach (var transient in new[] { false, true })
            {
                var original = new BackendException(failure, TestSentence.Of("Safe words for " + failure)) { Transient = transient };
                var wire = ProtocolErrors.From(original);
                Check(wire == new ProtocolError(code, original.Sentence, transient) && !wire.OutcomeUnknown);
                var back = ProtocolErrors.ToException(wire) as BackendException;
                Check(back is not null && back.Failure == failure && back.Transient == transient && back.Waits == original.Waits && back.Message == original.Message);
            }
        Console.WriteLine("PASS BackendException maps both ways with its failure, transient flag and message");

        var failed = ProtocolErrors.From(new SendException(false, $"Not sent."));
        var unknown = ProtocolErrors.From(new SendException(true, $"May have sent."));
        Check(failed == new ProtocolError($"send_failed", $"Not sent.") && unknown == new ProtocolError($"outcome_unknown", $"May have sent.", OutcomeUnknown: true));
        Check(ProtocolErrors.ToException(failed) is SendException { OutcomeUnknown: false, Message: "Not sent." });
        Check(ProtocolErrors.ToException(unknown) is SendException { OutcomeUnknown: true, Message: "May have sent." });
        // Uncertain stays uncertain: the flag wins over a code that says otherwise, and over a code nobody knows.
        Check(ProtocolErrors.ToException(new ProtocolError($"send_failed", $"m", OutcomeUnknown: true)) is SendException { OutcomeUnknown: true });
        Check(ProtocolErrors.ToException(new ProtocolError($"internal", $"m", OutcomeUnknown: true)) is SendException { OutcomeUnknown: true });
        Check(ProtocolErrors.ToException(new ProtocolError($"future_code", $"m", OutcomeUnknown: true)) is SendException { OutcomeUnknown: true });
        Console.WriteLine("PASS SendException keeps its outcome flag and an uncertain outcome never becomes a plain failure");

        var first = ProtocolErrors.From(new FirstMessageRequiredException($"Say something first."));
        Check(first == new ProtocolError($"first_message_required", $"Say something first."));
        Check(ProtocolErrors.ToException(first) is FirstMessageRequiredException { Message: "Say something first." });
        Check(ProtocolErrors.From(new NotSupportedException("secret detail")).Code == "not_supported");
        Check(ProtocolErrors.ToException(new ProtocolError($"not_supported", $"m")) is NotSupportedException);
        Check(ProtocolErrors.From(new OperationCanceledException("secret detail")).Code == "cancelled" && ProtocolErrors.From(new TaskCanceledException("secret detail")).Code == "cancelled");
        Check(ProtocolErrors.ToException(new ProtocolError($"cancelled", $"m")) is OperationCanceledException);
        Console.WriteLine("PASS First-message, not-supported and cancelled errors map both ways");

        foreach (var code in new[] { "invalid_request", "unknown_method", "protocol_unsupported", "internal" })
        {
            var protocol = new ProtocolError(code, $"Words.");
            Check(ProtocolErrors.ToException(protocol) is ProtocolException { Error: var error } && error == protocol);
            Check(ProtocolErrors.From(ProtocolErrors.ToException(protocol)) == protocol);
        }
        var future = ProtocolErrors.ToException(new ProtocolError($"from_the_future", $"Newer host words.", Transient: true));
        Check(future is BackendException { Failure: BackendFailure.ServerError, Transient: true, Message: "Newer host words." });
        Console.WriteLine("PASS Protocol-level and unknown codes become a ProtocolException or a server error");

        var leaks = new Exception[]
        {
            new InvalidOperationException("token=secret-token-123"), new IOException(@"C:\Users\someone\AppData\secret.db"), new NullReferenceException("secret-account"),
            new HttpRequestException("https://example.test/?key=secret-key"), new AggregateException("secret-aggregate", new Exception("secret-inner")),
            new NotSupportedException("secret-ns"), new OperationCanceledException("secret-oce"), new TimeoutException("secret-timeout"),
        };
        foreach (var ex in leaks)
        {
            var wire = ProtocolErrors.From(ex);
            var text = Json(wire);
            Check(!text.Contains("secret") && !text.Contains("someone") && wire.Message.Text.Length > 0, ex.GetType().Name);
            if (ex is not (NotSupportedException or OperationCanceledException)) Check(wire == new ProtocolError($"internal", $"Something went wrong on the server."));
        }
        Console.WriteLine("PASS An arbitrary exception's message never reaches the wire");
    }

    private static void ErrorsOverTheWire()
    {
        // Through real frames, not just the records: what a client reads is what the server wrote.
        foreach (var exception in new Exception[] { new BackendException(BackendFailure.NotReady, $"Still connecting."), new BackendException(BackendFailure.AuthenticationRequired, $"Sign in again.") { Transient = true },
            new SendException(true, $"Unknown."), new FirstMessageRequiredException($"First."), new NotSupportedException(), new OperationCanceledException() })
        {
            var text = Frames.Serialize(ResponseFrame.Failure("e1", ProtocolErrors.From(exception)));
            Check(Frames.TryParse(text, out var frame, out _) && frame is ResponseFrame { Error: { } error });
            var back = ProtocolErrors.ToException(((ResponseFrame)frame!).Error!);
            Check(back.GetType() == exception.GetType());
            if (exception is BackendException original) Check(back is BackendException b && b.Failure == original.Failure && b.Transient == original.Transient && b.Message == original.Message);
        }
        Console.WriteLine("PASS Errors survive a trip through a response frame");
    }

    private static void Conventions()
    {
        Check(ProtocolJson.Options.IsReadOnly);
        Check(Json(SearchKind.Messages) == "\"messages\"" && Json(SearchContent.Voicemail) == "\"voicemail\"" && Json(BackendFailure.AuthenticationRequired) == "\"authenticationRequired\"");
        Check(JsonSerializer.Deserialize<SearchKind>("\"participants\"", ProtocolJson.Options) == SearchKind.Participants);
        foreach (var refused in new[] { "1", "\"Messages\"x", "\"nothing\"" })
            try { JsonSerializer.Deserialize<SearchKind>(refused, ProtocolJson.Options); throw new Exception("accepted " + refused); }
            catch (JsonException) { }
        var moment = new DateTimeOffset(2026, 10, 8, 14, 30, 5, TimeSpan.FromHours(-7));
        Check(Json(moment) == "\"2026-10-08T14:30:05-07:00\"");
        Check(JsonSerializer.Deserialize<DateTimeOffset>("\"2026-10-08T21:30:05Z\"", ProtocolJson.Options) == moment);
        Check(Json(new ChatsListParams()) == "{}" && Json(new ChatsListParams("c")) == "{\"olderThan\":\"c\"}");
        Check(Json(new SearchFilters(From: new DateOnly(2026, 1, 2))).Contains("\"from\":\"2026-01-02\""));
        // Derived values are never written, so the other language never has to ignore them.
        Check(!Json(new ContactPerson("a", "i", "n", null, null, null, false)).Contains("abel"));
        Check(!Json(new ServiceMute(DateTimeOffset.UnixEpoch)).Contains("\"key\""));
        Check(!Json(new SearchRequest("q", SearchKind.Messages)).Contains("canSearch") && !Json(new SearchFilters()).Contains("isActive"));
        Console.WriteLine("PASS JSON conventions: camelCase enums, ISO dates, nulls omitted, computed properties not written, options frozen");
    }

    // ---- Core records ----

    internal static ChatMessage Message(bool full, string id = "m-1") => full
        ? new ChatMessage(id, "chat-1", "sender-1", "Test Sender", new DateTimeOffset(2026, 10, 8, 9, 15, 0, TimeSpan.FromHours(2)), "0000000000000042", "Synthetic text é 😀", "text", true,
            true, true, new DateTimeOffset(2026, 10, 8, 9, 20, 0, TimeSpan.Zero), "m-0",
            [new MessageAttachment("photo.jpg", "image", "image/jpeg", 12345, true, true, true, "att-1", "https://example.test/a.jpg", 640.5, 480.25, "preview",
                "https://example.test/l", true, "A description", "A caption", 12.75, "View listing")],
            [new MessageReaction("👍", "p-1"), new MessageReaction("heart", "p-2")],
            new MessageDelivery("sent", 2, true, new DateTimeOffset(2026, 10, 8, 9, 16, 0, TimeSpan.Zero),
                new Dictionary<string, bool?> { ["p-1"] = true, ["p-2"] = false, ["p-3"] = null }, ["p-1"]),
            "rcs", true, "voicemail", true, "pending-9", new NoticeAction("View buyer profile", "https://example.test/profile"),
            new AgentApproval("echo synthetic é 😀", "Synthetic reason", AgentApprovalStates.Unknown, new DateTimeOffset(2026, 10, 8, 9, 20, 0, TimeSpan.Zero), true, true))
        : new ChatMessage(id, "chat-1", "sender-1", null, new DateTimeOffset(2026, 10, 8, 9, 15, 0, TimeSpan.Zero), "k", null, null, false, false, false, null, null,
            [], [], new MessageDelivery(null, null, null, null, new Dictionary<string, bool?>()));

    internal static ChatSummary Chat(bool full) => full
        ? new ChatSummary("chat-1", "account-1", "Test Group", "sms", "group", new DateTimeOffset(2026, 10, 8, 9, 15, 0, TimeSpan.Zero), 3, true, true, true, true,
            "https://example.test/avatar.png", Message(true, "preview-1"), ["chat-1", "chat-2"], "chat-1", "merged-1",
            new ChatCapabilities(1, 2, 3, 4, true, false, 160, true, false, true),
            [new ChatParticipant("p-1", "Test One", "https://example.test/p1.png", true, "+15550100", "testone", false), new ChatParticipant("p-2", "Test Two", "https://example.test/p2.png", false, "+15550102", "testtwo", true)], 2,
            "rcs", "#aabbcc", true, true, true, new DateTimeOffset(2026, 10, 9, 8, 0, 0, TimeSpan.Zero), true,
            new SavedEncryptionSwitch(true, new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 9, 2, 0, 0, 0, TimeSpan.Zero)),
            new DateTimeOffset(2026, 10, 10, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 8, 9, 0, 0, TimeSpan.Zero),
            new ServiceMute(new DateTimeOffset(2026, 10, 11, 8, 0, 0, TimeSpan.Zero)))
        : new ChatSummary("chat-2", "account-1", "Test", "sms", "direct", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);

    internal static ContactPerson Person(bool full) => full
        ? new ContactPerson("account-1", "person-1", "Test Person", "testperson", "+15550101", "test@example.test", true, true, "https://example.test/p.png")
        : new ContactPerson("account-1", "person-2", "Test Other", null, null, null, false);

    private static Dictionary<Type, object> Samples()
    {
        var samples = new Dictionary<Type, object>();
        void Add<T>(T value) where T : notnull => samples[typeof(T)] = value;
        Add(new BackendInfo("Test", "1.2.3", true));
        Add<IReadOnlyList<ChatAccount>>([new ChatAccount("a", "sms", "Test Account", "connected", "bridge", "google")]);
        Add(new Page<ChatSummary>([Chat(true), Chat(false)], true, "old", "new", true, "Partial.", ["scope-1"]));
        Add(Chat(true));
        Add(new ChatSettings(Chat(true), true));
        Add(new SendPermission(true, $"Fine.", 160, true, "Not the default SMS app."));
        Add(true);
        Add(new Page<ChatMessage>([Message(true), Message(false, "m-2")], false, null, "new"));
        Add(Message(true));
        Add(new MessageActionOptions(true, ["👍", "heart"], ["👍"], true, true, true, 4000));
        Add(new HeldHistory([Message(true), Message(false, "m-3")], true));
        Add(new ContactOptions(true, true, "Search your contacts.", true));
        Add<IReadOnlyList<ContactPerson>>([Person(true), Person(false)]);
        Add(new GroupOptions(true, $"Fine.", 2, 20, true, true, 1, 50));
        Add(new Page<SearchHit>([new SearchHit(Chat(true), Message(true)), new SearchHit(Chat(false), null)], true, "o", "n"));
        samples[typeof(DateTimeOffset?)] = new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.FromHours(1));
        Add<IReadOnlyList<ChatSnooze>>([new ChatSnooze("profile", "chat-1", new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.Zero))]);
        // Params.
        Add(new ChatsSyncParams("revision", "page", ["chat-1"]));
        Add(new ChatsSyncResult([Chat(true)], ["gone"], false, "revision", "page", UnavailableScopes: ["test:"]));
        Add(new ChatsListParams("cursor")); Add(new ChatIdParams("chat-1")); Add(new MessagesPageParams("chat-1", "cursor")); Add(new MessageIdParams("chat-1", "m-1"));
        Add(new AccountIdParams("account-1")); Add(new ContactsFindParams("account-1", "test"));
        Add(new SearchQueryParams(new SearchRequest("text", SearchKind.Messages, "chat-1",
            new SearchFilters("Test", "sms", new DateOnly(2026, 1, 2), new DateOnly(2026, 2, 3), SearchContent.Photos, ["chat-1", "chat-2"])), "cursor"));
        Add(new HistoryHeldParams("chat-1", new DateTimeOffset(2026, 10, 8, 9, 0, 0, TimeSpan.FromHours(-4)), 40));
        Add(new SnoozeGetParams("profile", "chat-1"));
        // Mutations: params carry the caller's operation id; a void port answers an empty object.
        Add(new SendTextParams("op-1", "chat-1", "Hello é 😀")); Add(new ReplyParams("op-2", "chat-1", "m-1", "Reply"));
        Add(new ReactParams("op-3", "chat-1", "m-1", "👍", true)); Add(new EditParams("op-4", "chat-1", "m-1", "Before", "After"));
        Add(new DeleteParams("op-5", "chat-1", "m-1", true)); Add(new ChatSetParams("op-6", "chat-1", ChatSetting.MarkedUnread, true));
        Add(new ChatMutationParams("op-7", "chat-1")); Add(new GroupCreateParams("op-8", "account-1", [Person(true), Person(false)], "Group"));
        Add(new GroupRenameParams("op-9", "chat-1", "Renamed")); Add(new GroupMembersParams("op-10", "chat-1", [Person(true)]));
        Add(new GroupMemberParams("op-11", "chat-1", "person-2")); Add(new StartDirectParams("op-12", Person(true), true));
        Add(new StartWithMessageParams("op-13", Person(true), "First")); Add(new SnoozeSetParams("op-14", "profile", "chat-1", new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.FromHours(1))));
        Add(new SendReceipt("chat-1", "p-1", ["p-1", "p-2"])); Add(new Done()); Add(new OpStatusParams("op-15"));
        // Media: uploads by handle, sends that name them, files described without their bytes, and chunks read back.
        Add(new UploadBeginParams("image/jpeg", 5_242_881, "photo é.jpg")); Add(new UploadBegun("upload-1"));
        Add(new UploadChunkParams("upload-1", 1_048_576, "AAEC/w==")); Add(new UploadReceived(1_048_579));
        Add(new UploadIdParams("upload-1")); Add(new UploadEnded("upload-1", 5_242_881));
        Add(new AttachmentFileParams("chat-1", new AttachmentMeta("note.m4a", "audio/mp4", 4096, true, 2.5)));
        Add(new AttachmentSendParams("op-16", "chat-1", new UploadRef("upload-1", "note.m4a", "audio/mp4", 4096, true, 2.5), "Caption é"));
        Add(new AttachmentBatchParams("op-17", "chat-1", [new UploadRef("upload-1", "a.jpg", "image/jpeg", 10), new UploadRef("upload-2", "b.jpg", "image/jpeg", 20)]));
        Add(new MediaReadParams(Message(true).Attachments[0], 1_048_576, 1_048_576, true, true)); Add(new MediaChunk("AAEC/w==", 1_048_580));
        Add(new AttachmentCaptionSupport(true, 160));
        // The event feed: its subscription and the payload an event frame carries.
        Add(new EventsSubscribeParams(41, "epoch-1", true)); Add(new EventsSubscribed("epoch-1", 42, true));
        Add(new PushOffer(true, "project-1", "123", "key-1", [new PushApp("com.example", "1:123:android:abc")])); Add(new PushRegisterParams("token-1", "com.example", "BAA=", "AAA="));
        // Mark read and typing with their admission, link previews, a history window and the call that waits for its
        // refresh, and the typing an event carries.
        Add(new MarkReadParams("chat-1", "m-1", true)); Add(new TypingSetParams("chat-1", true, true)); Add(new LinkPreviewsParams("chat-1", ["m-1", "m-2"]));
        Add(new HistoryWindowParams("chat-1", new DateTimeOffset(2026, 10, 8, 9, 0, 0, TimeSpan.FromHours(-4)).AddTicks(1234567), 30, 90));
        Add(new HistoryWindowReply([Message(true), Message(false, "m-4")], true, false, "0123456789abcdef0123456789abcdef")); Add(new WindowRefreshParams("0123456789abcdef0123456789abcdef"));
        Add(new WindowRefreshed([Message(true, "m-5")]));
        // Restarting a helper.
        Add(new HelperRestartParams("gvoice:key-1:", true, true, "12.3", true)); Add(new HelperRestartResult("failed", "connection_failed", 15000, true)); Add(new HelperRestartResult("asking", null, 15000, false, "12.3"));
        Add(new TypingUpdate("chat-1", [new TypingParticipant("p-1", "Test One", new DateTimeOffset(2026, 10, 12, 8, 0, 5, TimeSpan.Zero)), new TypingParticipant("p-2", "Test Two é 😀", new DateTimeOffset(2026, 10, 12, 8, 0, 9, TimeSpan.Zero))]));
        Add(new RealtimeEvent(RealtimeKind.MessageChanged, "chat-1", ["m-1", "m-2"], true, new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.Zero), "messenger:", true, true, true));
        Add(new OpStatus(OpState.Failed, System.Text.Json.JsonDocument.Parse("{\"chatId\":\"c\"}").RootElement.Clone(), new ProtocolError(ProtocolErrorCodes.OutcomeUnknown, $"Unknown.", OutcomeUnknown: true)));
        // The account actions. Cookie names are lowercase here only because the PascalCase check below reads any
        // capital as a property name.
        var cookies = new Dictionary<string, string> { ["cookie-a"] = "value-a", ["cookie-b"] = "value é 😀" };
        Add(new AccountOpParams("op-18")); Add(new MessengerConnectParams("op-19", cookies)); Add(new InstagramConnectParams("op-20", cookies));
        Add(new GoogleSignInParams("op-21", cookies, true)); Add(new GoogleIndexingParams("op-22", true)); Add(new GoogleResetParams("op-23", "profile-1"));
        Add(new VoiceAddParams("op-24", cookies, "profile-2")); Add(new VoiceSignOutParams("op-25", "0123456789abcdef"));
        Add(3); Add("Messenger has sent 12 messages."); Add(new AccountRestore(4, "login_failed", false, "Sentence.")); Add(new FailureCode("e2ee_failed"));
        Add(new SimForParams("chat-1")); Add(new GoogleSimChip("SIM 2 · Carrier", "#aabbcc")); Add(new AvatarKeysParams(["native-1", "native-2"]));
        Add<IReadOnlyList<string>>(["avatar:native-1", "avatar-photo:native-1"]); Add<IReadOnlyList<ChatSummary>>([Chat(true), Chat(false)]);
        Add<IReadOnlyList<GoogleKnownChat>>([new GoogleKnownChat("1", true, [new GoogleKnownPerson("p-1", "n-1", true), new GoogleKnownPerson("p-2", "n-2", false)])]);
        Add(new GoogleVoiceAccountState("0123456789abcdef", "+15550100", "Connected", 4, true));
        Add(new FindDirectParams([Person(true), Person(false)])); Add(new FindDirectResult([Chat(true), null]));
        Add(new CanSendBatchParams("chat-1", [new AttachmentMeta("a.jpg", "image/jpeg", 10), new AttachmentMeta("b.jpg", "image/png", 20)]));
        Add(new ProgressPayload("op-21", "😀🎉")); Add(new AccountSignal(AccountSignals.Renumbered, true));
        // The server's helpers and cache sizes.
        Add(ProtocolDiagnosticsChecks.Sample());
        // Incoming photos: a picture or clip to warm, a card to ask for, and a catch-up the feed announces.
        Add(new MediaPrepareParams(Message(true).Attachments[0], 8_388_608)); Add(new MediaPrepared(true, 2048));
        Add(new RequestCardParams("chat-1", "m-1", true, false)); Add(new CaughtUpNotice("chat-1", ["m-1", "m-2"], true));
        // What a client states about itself.
        Add(ProtocolClientStateChecks.Sample());
        // A stop the server's owner asks for.
        Add(ProtocolShutdownChecks.Sample());
        // The devices a network server has paired.
        Add<IReadOnlyList<PairedDevice>>([new PairedDevice("0123456789abcdef", "Test PC é 😀", new DateTimeOffset(2026, 10, 9, 8, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 10, 9, 9, 0, 0, TimeSpan.Zero), true, true)]);
        Add(new DeviceIdParams("0123456789abcdef")); Add(new DeviceRevoked(true)); Add(new PairingCodeIssued("ABCDE-FGHJK", 600));
        // A device asking to join, and the answer of the server's owner (protocol 21).
        Add<IReadOnlyList<JoinRequest>>([new JoinRequest("j-0123456789abcdef", "Laptop é 😀", "192.168.1.20", new DateTimeOffset(2026, 10, 14, 8, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 10, 14, 8, 10, 0, TimeSpan.Zero), "K7P-4QX")]);
        Add(new JoinIdParams("j-0123456789abcdef")); Add(new JoinApproved(true, "0123456789abcdef")); Add(new JoinDenied(true));
        // A new code as the join link a phone scans and the line a PC pastes (protocol 27).
        Add(new JoinLinkParams("192.168.1.20:8787"));
        Add(new JoinLinkIssued(JoinLink.Build("messages-server", "192.168.1.20:8787", new string('a', 64), "ABCDE-FGHJK", "owner@example.com"),
            JoinLink.Line("192.168.1.20:8787", new string('a', 64), "ABCDE-FGHJK"), "ABCDE-FGHJK", 600, new string('a', 64), "192.168.1.20:8787", "messages-server"));
        // The shared state.
        foreach (var (type, value) in ProtocolSharedStateChecks.Samples()) samples[type] = value;
        foreach (var (type, value) in ServerScheduledChecks.Samples()) samples[type] = value;
        foreach (var (type, value) in HermesChecks.Samples()) samples[type] = value;
        foreach (var (type, value) in StateImportChecks.Samples()) samples[type] = value;
        foreach (var (type, value) in RemoteSignInChecks.Samples()) samples[type] = value;
        foreach (var (type, value) in ServerLogChecks.Samples()) samples[type] = value;
        foreach (var (type, value) in ServerAdminChecks.Samples()) samples[type] = value;
        // The server's own backup (protocol 26).
        Add(new ServerBackupStatus(ServerBackupStates.Failing, true, true, true, new DateTimeOffset(2026, 10, 30, 3, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 30, 4, 0, 0, TimeSpan.Zero),
            1234567, ServerBackupFailures.Folder, new DateTimeOffset(2026, 10, 30, 3, 30, 0, TimeSpan.Zero), "ok", new DateTimeOffset(2026, 10, 29, 3, 0, 0, TimeSpan.Zero), true, 5));
        Add(new ServerBackupStarted(false, ServerBackupFailures.Busy));
        Add(new ServerBackupPasswordParams("correct horse battery"));
        // The test push's answer and the pushes' status (protocol 27).
        Add(new PushTestShownParams("0123456789abcdef"));
        Add(new PushStatus(true, new DateTimeOffset(2026, 10, 30, 3, 0, 0, TimeSpan.Zero), [new PushPhone("Pixel", PushPhoneStates.Failing, 2, PushFailureReasons.Refused, 403),
            new PushPhone("Tablet", PushPhoneStates.MissingApp, Package: "com.natvlabs.messagelink")]));
        // Contacts saved through the phone (protocol 29).
        Add(new PhoneContactsOfferParams(true, "owner@example.com"));
        Add(new PhoneContactsStatus([new ContactsPhone("Pixel", "owner@example.com", true)]));
        Add(new PhoneContactRequest("r1", PhoneContactKinds.New, "Ann", "Lee", "+13125550199", "mobile", "Acme", "raw-7", "iVBORw==", "Ann"));
        Add(new PhoneContactState("r1", PhoneContactStates.Already, "Ann Lee"));
        Add(new PhoneContactResultsParams(["r1", "r2"]));
        Add(new PhoneContactResults([new PhoneContactState("r1", PhoneContactStates.Saved)]));
        Add(new PhoneContactSearchParams("Ann"));
        Add(new PhoneContactSearch(PhoneContactSearchStates.Answered, [new PhoneContactMatch("raw-7", "Ann Lee", 2)]));
        Add(new PhoneContactTake([new PhoneContactRequest("s1", PhoneContactKinds.Search, Query: "Ann")]));
        Add(new PhoneContactDoneParams("s1", PhoneContactStates.Saved, "Ann Lee", [new PhoneContactMatch("raw-7", "Ann Lee", 2)]));
        // The whole history (protocol 24).
        Add(new HistorySyncParams("chat-1", "0123abcd.42", 50));
        Add(new HistorySyncResult("0123abcd.43", false, [Message(true), Message(false)], ["m-gone"], true, false));
        Add(new HistoryOlderParams("chat-1", new DateTimeOffset(2026, 10, 29, 8, 0, 0, TimeSpan.Zero), "0000001", "m-1", 50));
        Add(new HistoryOlderResult([Message(true)], true, false));
        Add(new HistoryChangesParams("0123abcd.42"));
        Add(new HistoryChangesResult("0123abcd.44", false, [new HistoryChatRevision("chat-1", "0123abcd.43")]));
        Add(new HistoryChange("chat-1", "0123abcd.42", "0123abcd.43", [Message(true)], ["m-gone"], false, false));
        // The one feed and the copy checks (protocol 25).
        Add(new HistoryFeedParams("0123abcd.42", null, 500));
        Add(new HistoryFeedResult("0123abcd.50", false, [Chat(true), Chat(false)], ["chat-gone"],
            [new HistoryChange("chat-1", "0123abcd.42", "0123abcd.49", [Message(true)], ["m-gone"])], true, null));
        Add(new HistoryVerifyParams([new HistoryCopyDigest("chat-1", "0123abcd.43", new DateTimeOffset(2026, 10, 29, 8, 0, 0, TimeSpan.Zero), "0000001", "m-1", 12,
            "00112233445566778899aabbccddeeff")]));
        Add(new HistoryVerifyResult([new HistoryCopyCheck("chat-1", HistoryCopyOutcomes.Same, 12)]));
        Add(new HistoryMirrorParams(true));
        Add(new HistoryMirrorResult(false, [new HistoryMirrorReport("messenger", new DateTimeOffset(2026, 10, 30, 3, 0, 0, TimeSpan.Zero), 25, 1, 1, 0, 0, 0)]));
        Add(new HistoryRowChange("chat-1", Chat(true)));
        return samples;
    }

    private static void RecordRoundTrips()
    {
        var samples = Samples();
        foreach (var (type, value) in samples)
        {
            var text = JsonSerializer.Serialize(value, type, ProtocolJson.Options);
            var back = JsonSerializer.Deserialize(text, type, ProtocolJson.Options);
            Check(Same(value, back), type.Name + " changed in the round trip");
            Check(JsonSerializer.Serialize(back, type, ProtocolJson.Options) == text, type.Name + " serializes differently the second time");
            Check(!Regex.IsMatch(text, "\"[A-Z]\\w*\":"), type.Name + " has a PascalCase name");
        }
        foreach (var full in new object[] { Chat(true), Message(true), Person(true), samples[typeof(MessageActionOptions)], samples[typeof(SendPermission)], samples[typeof(GroupOptions)], samples[typeof(ContactOptions)] })
            Check(Unset(full) is null, full.GetType().Name + " sample leaves " + Unset(full) + " empty");
        Console.WriteLine($"PASS {samples.Count} Core records and params round-trip fully populated through ProtocolJson");

        // The sparse shapes: every optional member absent, and nothing invented on the way back.
        foreach (var value in new object[] { Chat(false), Message(false), Person(false), new Page<ChatMessage>([], false, null, null), new SendPermission(false, $"No."),
            new GroupOptions(false, $"No."), new SearchHit(Chat(false), null), new SearchRequest("q", SearchKind.Conversations), new HeldHistory([], false),
            new MessageActionOptions(false, [], []), new ChatSettings(Chat(false), false) })
        {
            var text = JsonSerializer.Serialize(value, value.GetType(), ProtocolJson.Options);
            var back = JsonSerializer.Deserialize(text, value.GetType(), ProtocolJson.Options);
            Check(Same(value, back) && JsonSerializer.Serialize(back, value.GetType(), ProtocolJson.Options) == text, value.GetType().Name);
        }
        Console.WriteLine("PASS Sparse records (every optional member absent) round-trip without inventing values");

        // The one place a null inside a value matters: a receipt that is not known yet must not read back as one that
        // is missing.
        var seenBy = JsonSerializer.Deserialize<MessageDelivery>(Json(Message(true).Delivery), ProtocolJson.Options)!.SeenBy;
        Check(seenBy.Count == 3 && seenBy.ContainsKey("p-3") && seenBy["p-3"] is null && seenBy["p-1"] == true && seenBy["p-2"] == false);
        // Trailing members appended to a record later are optional on the wire: an older peer's object reads with their
        // defaults.
        var older = JsonSerializer.Deserialize<ChatSummary>("{\"id\":\"c\",\"accountId\":\"a\",\"title\":\"t\",\"network\":\"n\",\"type\":\"direct\",\"unreadCount\":2,\"isMuted\":false,\"isPinned\":false,\"isArchived\":false,\"isReadOnly\":false,\"memberChatIds\":[],\"capabilities\":{},\"participants\":[],\"participantCount\":0}", ProtocolJson.Options)!;
        Check(older.UnreadCount == 2 && older.ServiceMute is null && older.IsEncrypted is null && !older.IsSpam && older.Capabilities.Reply is null);
        Console.WriteLine("PASS A dictionary's null value survives and a record from an older peer reads with defaults");
    }

    private static void Methods()
    {
        var all = ProtocolMethods.All;
        Check(all.Count > 0 && all.Distinct(StringComparer.Ordinal).Count() == all.Count && all.Distinct(StringComparer.OrdinalIgnoreCase).Count() == all.Count);
        Check(all.All(name => Regex.IsMatch(name, "^[a-z]+(\\.[a-zA-Z]+)+$")), "a method name breaks the convention");
        Check(all.SequenceEqual(ProtocolMethods.Catalog.Select(entry => entry.Name)));
        Check(typeof(ProtocolMethods).GetFields().Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!).OrderBy(name => name, StringComparer.Ordinal)
            .SequenceEqual(all.OrderBy(name => name, StringComparer.Ordinal)), "a method constant is missing from the catalogue or the reverse");
        Check(ProtocolMethods.Catalog.Select(entry => entry.Member).Distinct().Count() == all.Count, "two methods name the same port member");
        // Every type a method takes or returns has a round-trip sample above, so no method can ship with an unchecked
        // shape.
        var samples = Samples();
        foreach (var entry in ProtocolMethods.Catalog)
        {
            Check(samples.ContainsKey(entry.Result), entry.Name + " result " + entry.Result.Name);
            if (entry.Params is not null) Check(samples.ContainsKey(entry.Params), entry.Name + " params " + entry.Params.Name);
        }
        Console.WriteLine($"PASS {all.Count} method names are unique, well formed and every params and result type is covered");
    }

    // Public members compared by value, recursively; lists and dictionaries element by element.
    private static bool Same(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        var type = a.GetType();
        if (a is string || type.IsPrimitive || type.IsEnum || a is DateTimeOffset || a is DateOnly || a is decimal) return a.Equals(b);
        if (a is IEnumerable left && b is IEnumerable right)
        {
            var l = left.Cast<object?>().ToList();
            var r = right.Cast<object?>().ToList();
            return l.Count == r.Count && l.Zip(r).All(pair => Same(pair.First, pair.Second));
        }
        return type == b.GetType() && type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).All(p => Same(p.GetValue(a), p.GetValue(b)));
    }

    // The first member of a sample that was left null (dictionary values excepted), so a "full" sample cannot quietly
    // be sparse.
    private static string? Unset(object? value, string path = "")
    {
        if (value is null) return path;
        var type = value.GetType();
        if (value is string || type.IsPrimitive || type.IsEnum || value is DateTimeOffset || value is DateOnly || value is decimal) return null;
        if (value is IDictionary) return null;
        if (value is IEnumerable items)
        {
            var index = 0;
            foreach (var item in items)
                if (Unset(item, path + "[" + index++ + "]") is { } found) return found;
            return null;
        }
        // What never goes on the wire (JsonIgnore: a row's local send state) is not the wire's to fill.
        foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0 && !p.IsDefined(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), true)))
            if (Unset(property.GetValue(value), path + "." + property.Name) is { } found) return found;
        return null;
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
