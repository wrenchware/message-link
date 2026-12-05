using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// The protocol as it looks on the wire to a peer that knows nothing of .NET: every method (its name, whether it is a
// mutation, the shape of what it takes and returns), every event kind's payload, every frame, the pairing exchange, the
// shared-state rows the server writes or reads itself (their shapes, and the bytes its writers make of a fixed sample),
// the shared categories with the version that brought each, the limits on what a client sends, and the fixed words the
// two sides exchange as plain strings (error codes, failure words, statuses, prefixes, log names, move words).
// Described by the JSON each is written in (ProtocolJson for the protocol; the default options for the rows, which are
// written that way). Kept once per installed release as a fixture (Fixtures/protocol-wire-<version>.json) and compared
// with the current protocol by ProtocolSupportWindowChecks, so a server that updates nightly cannot drop or change what
// an older client sends or reads (the support window). Types are described by shape, not by their C# names: renaming a
// record changes nothing a peer sees.
//
// It names nothing that only a newer protocol has (the word lists, limits and row writers are found by name, and
// skipped or written the old way where they do not exist), so the same file describes an older commit's protocol: that
// is how a release's fixture is made.
internal static class ProtocolWire
{
    /// <summary>The payload type of each event kind, as the server writes it (<see cref="EventKinds"/>). Resync has
    /// none.</summary>
    public static IReadOnlyDictionary<string, Type?> EventPayloads { get; } = new Dictionary<string, Type?>(StringComparer.Ordinal)
    {
        [EventKinds.Realtime] = typeof(RealtimeEvent),
        [EventKinds.Resync] = null,
        [EventKinds.State] = typeof(ServerState),
        [EventKinds.Account] = typeof(AccountSignal),
        [EventKinds.Progress] = typeof(ProgressPayload),
        [EventKinds.Typing] = typeof(TypingUpdate),
        [EventKinds.CaughtUp] = typeof(CaughtUpNotice),
        [EventKinds.Shared] = typeof(SharedChange),
        [EventKinds.History] = typeof(HistoryChange),
        [EventKinds.Row] = typeof(HistoryRowChange),
    };

    /// <summary>How an older client meets a shared row: it reads what the server writes, the server reads what it
    /// writes, or both.</summary>
    internal enum RowUse { Read, Sent, Both }

    /// <summary> The shared-state rows the server writes or reads itself, by category, in the value's own shape: the
    /// scheduled sends and the outbox (the server writes them, every client reads them), the snoozes (the server writes
    /// its own and reads the clients'), and the merges (the clients write them, the server reads them).
    /// </summary>
    public static IReadOnlyDictionary<string, (Type Type, RowUse Use)> ServerRows { get; } = new Dictionary<string, (Type, RowUse)>(StringComparer.Ordinal)
    {
        [SharedCategories.Scheduled.Category] = (typeof(ScheduledSend), RowUse.Read),
        [SharedCategories.Refused.Category] = (typeof(SharedUnsettledSend), RowUse.Read),
        [SharedCategories.Snooze.Category] = (typeof(SharedRows).GetNestedType("SnoozeEntry", BindingFlags.NonPublic)!, RowUse.Both),
        [SharedCategories.Merges] = (typeof(MergedConversation[]), RowUse.Sent),
        // The saved messages: the clients write them, and the server reads them to keep their photos
        // (ServerSavedPhotos, SavedMessages.FromRow).
        [SharedCategories.Saved] = (typeof(SavedMessages).GetNestedType("Envelope", BindingFlags.NonPublic)!, RowUse.Sent),
    };

    /// <summary>The server's own row writers, which the samples are made with: each must be there in the current build
    /// (only an older commit falls back).</summary>
    public static IReadOnlyList<(string Writer, Type Row)> RowWriters { get; } =
        [("MessageLink.Server.ServerScheduledSends", typeof(ScheduledSend)), ("MessageLink.Server.ServerUnsettledSends", typeof(SharedUnsettledSend))];

    /// <summary>A row writer's method in this build, or null.</summary>
    public static MethodInfo? Writer(string writer, Type row) =>
        typeof(MessageLink.Server.SharedStateStore).Assembly.GetType(writer)?.GetMethod("RowValue", BindingFlags.NonPublic | BindingFlags.Static, [row]);

    /// <summary>The classes whose public string constants (and lists of strings) are words on the wire, by full name;
    /// one a version did not have yet is skipped.</summary>
    public static IReadOnlyList<string> WordClasses { get; } =
    [
        "MessageLink.Protocol.ProtocolErrorCodes", "MessageLink.Protocol.AccountFailureWords", "MessageLink.Protocol.AccountSignals", "MessageLink.Protocol.EventKinds",
        "MessageLink.Protocol.ServerLogNames", "MessageLink.Protocol.NetworkPairing", "MessageLink.Protocol.NetworkEndpoint", "MessageLink.Protocol.SharedCategories",
        "MessageLink.Protocol.ScheduledStatuses", "MessageLink.Protocol.ScheduledIds", "MessageLink.Protocol.StateImportStatuses", "MessageLink.Protocol.ProviderScopes",
        "MessageLink.Protocol.RemoteSignIn", "MessageLink.Presentation.Services.UnsettledStates", "MessageLink.Protocol.MoveBundle",
        "MessageLink.Protocol.AccountRemoveWords", "MessageLink.Protocol.ServerAccountProviders", "MessageLink.Protocol.ServerAccountStates", "MessageLink.Protocol.ChromeSandboxWords",
    ];

    /// <summary>Constants in those classes that are not words: sentences shown to a person, which may be
    /// reworded.</summary>
    public static IReadOnlySet<string> NotWords { get; } = new HashSet<string>(StringComparer.Ordinal) { "RemoteSignIn.ChromeOutOfDateSentence" };

    /// <summary>The limits the server holds what a client sends to, by class and name: a client of an older version
    /// sends up to them, so none may shrink.</summary>
    public static IReadOnlyList<string> InputLimits { get; } =
    [
        "MessageLink.Protocol.SharedLimits.ValueBytes", "MessageLink.Protocol.SharedLimits.PutWrites", "MessageLink.Protocol.SharedLimits.GetKeys",
        "MessageLink.Protocol.SharedLimits.KeyLength", "MessageLink.Protocol.RemoteSignIn.MaxEvents", "MessageLink.Protocol.RemoteSignIn.MaxTextCharacters",
        "MessageLink.Protocol.SharedLimits.PageRows",
        // An upload's chunks and a media read's count (the client uses 1 MiB for both), the batches and ids a client
        // asks for, the state import's bundle, a frame.
        "MessageLink.Protocol.UploadStore.MaxChunkBytes", "MessageLink.Protocol.ProtocolDispatcher.MaxLookups", "MessageLink.Protocol.ProtocolDispatcher.MaxLinkPreviewIds",
        "MessageLink.Protocol.ProtocolDispatcher.MaxWindowRows", "MessageLink.Protocol.ProtocolDispatcher.MaxCardId", "MessageLink.Protocol.ProtocolDispatcher.MaxRestartScope",
        "MessageLink.Protocol.ProtocolDispatcher.MaxRestartToken", "MessageLink.Protocol.ProtocolDispatcher.MaxClientStateServices",
        "MessageLink.Protocol.ProtocolDispatcher.MaxClientStateWord", "MessageLink.Protocol.ProtocolDispatcher.MaxBatchFiles", "MessageLink.Protocol.ProtocolDispatcher.MaxHeldRefreshes",
        "MessageLink.Protocol.ProtocolDispatcher.MaxCopyBytes", "MessageLink.Protocol.MoveBundle.MaxBytes",
        "MessageLink.Protocol.WebSocketFrameChannel.MaxMessageBytes",
    ];

    /// <summary>The frame limit of a client, which bounds what the server sends it: held among the inputs, and what
    /// <see cref="OutputLimits"/> must stay under.</summary>
    public const string FrameLimit = "WebSocketFrameChannel.MaxMessageBytes";

    // Budgets count payload bytes, not framed JSON. Account for base64, escaped keys/text, row metadata and the longest
    // request id before comparing with an old peer's frame cap.
    internal static long MaxOutputFrameBytes(string name, long bytes, JsonObject wire)
    {
        long Limit(string key, long fallback) => wire["limits"]?[key] is { } value ? long.Parse(value.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture) : fallback;
        var id = new string('\0', 128);
        long Response<T>(T empty) => System.Text.Encoding.UTF8.GetByteCount(MessageLink.Protocol.Frames.SerializeResult(id, JsonSerializer.SerializeToUtf8Bytes(empty, ProtocolJson.Options)));
        var emptyValue = JsonSerializer.SerializeToElement("");
        var row = new SharedRow("", long.MaxValue, emptyValue, Deleted: true, Size: int.MaxValue);
        var rowMetadata = JsonSerializer.SerializeToUtf8Bytes(row, ProtocolJson.Options).Length - 2L + 1L + 6L * Limit("SharedLimits.KeyLength", SharedLimits.KeyLength);
        var pageRows = Limit("SharedLimits.PageRows", SharedLimits.PageRows) + Limit("SharedLimits.PutWrites", SharedLimits.PutWrites) - 1;
        try
        {
            return name switch
            {
                "SharedLimits.PageBytes" => checked(bytes + Math.Max(
                    Response(new StateSyncResult(new string('e', 32), long.MaxValue, true, [], true)) + pageRows * rowMetadata,
                    Response(new StateGetResult([])) + Limit("SharedLimits.GetKeys", SharedLimits.GetKeys) * rowMetadata)),
                "SharedLimits.EventBytes" => checked(bytes + pageRows * rowMetadata + 1024),
                "ServerLogChunk.MaxChunk" => checked(bytes * 6 + Response(new ServerLogChunk(true, long.MaxValue, long.MaxValue, "", new string('a', 64)))),
                // The account move's reads and history pages, which the current protocol lacks: older held fixtures
                // still name them, in the shapes they had.
                "AccountMoveUpload.MaxReadBytes" => checked(4 * ((bytes + 2) / 3) + Response(new { data = "", total = long.MaxValue, sha256 = new string('a', 64) })),
                "AccountMoveUpload.MaxPageBytes" => checked(bytes + Response(new { page = new { } })),
                "RemoteSignIn.MaxFrameCharacters" => checked(bytes + 2048),
                _ => throw new InvalidOperationException("An output limit has no frame bound: " + name),
            };
        }
        catch (OverflowException) { return long.MaxValue; }
    }

    /// <summary> The most the server puts in one answer or event of each kind: it must stay under an older client's
    /// frame limit (<see cref="FrameLimit"/> as its release kept it). A ceiling, not a full proof: base64 and JSON add
    /// up to a third to bytes.
    /// </summary>
    public static IReadOnlyList<string> OutputLimits { get; } =
    [
        "MessageLink.Protocol.SharedLimits.PageBytes", "MessageLink.Protocol.SharedLimits.EventBytes", "MessageLink.Protocol.ServerLogChunk.MaxChunk",
        "MessageLink.Protocol.RemoteSignIn.MaxFrameCharacters",
    ];

    /// <summary>Numbers both sides must agree on exactly: the state-import bundle's version, which the server refuses
    /// any other of.</summary>
    public static IReadOnlyList<string> Pinned { get; } = ["MessageLink.Protocol.MoveBundle.CurrentVersion"];

    /// <summary>The frames, by the discriminator each is written with (<see cref="Frame"/>).</summary>
    public static IReadOnlyDictionary<string, Type> Frames { get; } = typeof(Frame).GetCustomAttributes<System.Text.Json.Serialization.JsonDerivedTypeAttribute>()
        .ToDictionary(attribute => (string)attribute.TypeDiscriminator!, attribute => attribute.DerivedType, StringComparer.Ordinal);

    // Where the word classes live: the protocol, and the presentation library for the outbox row's states.
    private static readonly Assembly[] WordAssemblies = [typeof(ProtocolMethods).Assembly, typeof(SharedCategories).Assembly, typeof(ScheduledSend).Assembly];

    /// <summary>The class a <see cref="WordClasses"/> or <see cref="InputLimits"/> name gives, or null where this build
    /// has none.</summary>
    public static Type? Resolve(string name) => WordAssemblies.Select(assembly => assembly.GetType(name)).FirstOrDefault(type => type is not null);

    /// <summary> The bytes the writers make of a fixed sample of each row the other side reads, as JSON: the server's
    /// own writers for the scheduled sends and the refused ones (a commit from before they existed wrote these rows
    /// with the default options, which is what it falls back to), the shared writers for a snooze and a contact name,
    /// and the clients' own for a saved message, which the server reads.
    /// </summary>
    public static JsonObject RowSamples()
    {
        var due = new DateTimeOffset(2026, 10, 13, 12, 0, 0, TimeSpan.Zero);
        var scheduled = new ScheduledSend("host:scheduled:sample", "chat-sample", "Sample words", due, due.AddDays(-1), "reply-sample", "Sample preview", ScheduledSendState.Sending,
            ScheduledSendReason.Late, due.AddMinutes(-1), "messenger:");
        var refused = new SharedUnsettledSend("op-sample", "chat-sample", "Sample words", UnsettledStates.Unknown, due.AddDays(-1), "host:scheduled:sample", due);
        return new JsonObject
        {
            [SharedCategories.Scheduled.Category] = JsonNode.Parse(Written("MessageLink.Server.ServerScheduledSends", scheduled)),
            [SharedCategories.Refused.Category] = JsonNode.Parse(Written("MessageLink.Server.ServerUnsettledSends", refused)),
            [SharedCategories.Snooze.Category] = JsonNode.Parse(SharedRows.Snoozes.Encode(new ChatSnooze("profile-sample", "chat-sample", due))),
            [SharedCategories.ContactName.Category] = JsonNode.Parse(SharedRows.Names.Encode("Sample name")),
            [SharedCategories.Saved] = JsonNode.Parse((byte[])typeof(SavedMessages).GetMethod("Serialize", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [SavedSample()])!),
        };
    }

    // A saved message as a client keeps one: the conversation, the message and when it was saved; the rest as a client
    // leaves it.
    private static SavedMessage SavedSample() => JsonSerializer.Deserialize<SavedMessage>(
        """{"Scope":"google-direct:","Chat":{"Id":"chat-sample","Title":"Sample","Network":"google","Type":"single"},"Message":{"Id":"message-sample","ChatId":"chat-sample","SenderId":"sender-sample","Timestamp":"2026-10-12T12:00:00+00:00","SortKey":"1","Text":"Sample words"},"SavedAt":"2026-10-13T12:00:00+00:00","RemindAt":"2026-10-14T12:00:00+00:00"}""")!;

    private static MethodInfo SavedKey() => typeof(SavedMessages).GetMethod("Key", BindingFlags.NonPublic | BindingFlags.Static, [typeof(string), typeof(string), typeof(string)])!;

    private static byte[] Written<T>(string writer, T sample) =>
        Writer(writer, typeof(T)) is { } row ? (byte[])row.Invoke(null, [sample])! : JsonSerializer.SerializeToUtf8Bytes(sample);

    /// <summary>Whether the current reader of a row reads one an older writer wrote: the snoozes, names and saved
    /// messages through their own readers; the rest by shape alone.</summary>
    public static bool ReadsBack(string category, JsonNode sample)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(sample.ToJsonString());
        return category switch
        {
            _ when category == SharedCategories.Snooze.Category => SharedRows.Snoozes.Decode(bytes) is not null,
            _ when category == SharedCategories.ContactName.Category => SharedRows.Names.Decode(bytes) is not null,
            SharedCategories.Saved => sample["Value"] is { } value && SavedMessages.FromRow((string)SavedKey().Invoke(null,
                [value["Scope"]?.GetValue<string>(), value["Chat"]?["Id"]?.GetValue<string>(), value["Message"]?["Id"]?.GetValue<string>()])!, bytes) is not null,
            _ => true,
        };
    }

    /// <summary> The keys rows are filed under, for a fixed profile and id: a server that filed its own rows under
    /// other keys, or looked for a client's under them, would never meet the rows an older client writes and reads.
    /// </summary>
    public static JsonObject KeySamples()
    {
        const string Profile = "profile-sample";
        return new JsonObject
        {
            [SharedCategories.Snooze.Category] = SharedCategories.Snooze.KeyOf(Profile, "chat-sample"),
            [SharedCategories.ChatPreference.Category] = SharedCategories.ChatPreferenceKey(Profile, "chat-sample", "muted"),
            [SharedCategories.ContactName.Category] = SharedCategories.ContactName.KeyOf(Profile, "person-sample"),
            [SharedCategories.Scheduled.Category] = SharedCategories.Scheduled.KeyOf(Profile, "host:scheduled:sample"),
            [SharedCategories.Refused.Category] = SharedCategories.Refused.KeyOf(Profile, "op-sample"),
            [SharedCategories.Merges] = SharedCategories.KeyOf(Profile, SharedCategories.Merges, SharedCategories.MergesRow),
            [SharedCategories.Labels] = SharedCategories.KeyOf(Profile, SharedCategories.Labels, SharedCategories.LabelsRow),
            [SharedCategories.Draft] = SharedCategories.KeyOf(Profile, SharedCategories.Draft, "chat-sample"),
            [SharedCategories.Avatar] = SharedCategories.KeyOf(Profile, SharedCategories.Avatar, "chat:chat-sample"),
            [SharedCategories.Saved] = (string)SavedKey().Invoke(null, ["google-direct:", "chat-sample", "message-sample"])!,
            // The profile the server files its own rows under, from its key (ServerScheduledSends,
            // ServerUnsettledSends, SharedSpace).
            ["profile"] = MessageLink.Presentation.Services.NotificationIdentity.ProfileOf("key-sample"),
        };
    }

    // The numbers a list of "Class.Member" names gives, by "Class.Member"; one this build does not have is left out.
    private static JsonObject Numbers(IEnumerable<string> names)
    {
        var numbers = new JsonObject();
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            var dot = name.LastIndexOf('.');
            if (Resolve(name[..dot])?.GetField(name[(dot + 1)..], BindingFlags.Public | BindingFlags.Static) is { IsLiteral: true } field)
                numbers[name[(name.LastIndexOf('.', dot - 1) + 1)..]] = Convert.ToInt64(field.GetRawConstantValue(), System.Globalization.CultureInfo.InvariantCulture);
        }
        return numbers;
    }

    /// <summary> The whole wire as JSON: <c>protocol</c>, <c>methods</c>, <c>events</c>, <c>frames</c>, <c>pairing</c>,
    /// <c>rows</c> (with <c>rowUses</c>, <c>rowSamples</c> and <c>keySamples</c>), <c>categories</c>, <c>limits</c>,
    /// <c>outputLimits</c>, <c>pinned</c>, <c>words</c>, and the shared <c>objects</c> and <c>enums</c> the protocol's
    /// shapes name (<c>rowObjects</c> and <c>rowEnums</c> for the rows').
    /// </summary>
    public static JsonObject Describe()
    {
        var walker = new Walker(ProtocolJson.Options, numericEnums: false);
        var methods = new JsonObject();
        foreach (var entry in ProtocolMethods.Catalog.OrderBy(entry => entry.Name, StringComparer.Ordinal))
            methods[entry.Name] = new JsonObject
            {
                ["mutation"] = entry.Mutation,
                ["params"] = entry.Params is null ? null : walker.Shape(entry.Params),
                ["result"] = walker.Shape(entry.Result),
            };
        var events = new JsonObject();
        foreach (var (kind, payload) in EventPayloads.OrderBy(pair => pair.Key, StringComparer.Ordinal)) events[kind] = payload is null ? null : walker.Shape(payload);
        var frames = new JsonObject();
        foreach (var (word, type) in Frames.OrderBy(pair => pair.Key, StringComparer.Ordinal)) frames[word] = walker.Shape(type);
        var pairing = new JsonObject { ["params"] = walker.Shape(typeof(PairClaimParams)), ["result"] = walker.Shape(typeof(PairClaimed)) };
        var rowWalker = new Walker(JsonSerializerOptions.Default, numericEnums: true);
        var rows = new JsonObject();
        var rowUses = new JsonObject();
        foreach (var (category, row) in ServerRows.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            rows[category] = rowWalker.Shape(row.Type);
            rowUses[category] = row.Use.ToString().ToLowerInvariant();
        }
        var categories = new JsonObject();
        foreach (var category in SharedCategories.All.OrderBy(category => category.Category, StringComparer.Ordinal).ThenBy(category => category.Row, StringComparer.Ordinal))
            categories[category.Category + "|" + (category.Row ?? "*")] = new JsonObject { ["since"] = category.Since, ["hostOwned"] = category.HostOwned };
        var words = new JsonObject();
        foreach (var name in WordClasses.Order(StringComparer.Ordinal))
        {
            if (Resolve(name) is not { } holder) continue;
            var constants = new JsonObject();
            var shortName = name[(name.LastIndexOf('.') + 1)..];
            foreach (var field in holder.GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.IsLiteral && field.FieldType == typeof(string)).OrderBy(field => field.Name, StringComparer.Ordinal))
                if (!NotWords.Contains(shortName + "." + field.Name)) constants[field.Name] = (string)field.GetRawConstantValue()!;
            // Lists of words (ServerLogNames.All, SharedCategories.PrivateReadingWords), as arrays.
            var lists = holder.GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => !field.IsLiteral).Select(field => (field.Name, Value: field.GetValue(null)))
                .Concat(holder.GetProperties(BindingFlags.Public | BindingFlags.Static).Where(property => property.GetIndexParameters().Length == 0).Select(property => (property.Name, Value: property.GetValue(null))));
            foreach (var (list, value) in lists.OrderBy(pair => pair.Name, StringComparer.Ordinal))
                if (value is IEnumerable<string> strings) constants[list] = new JsonArray([.. strings.Select(word => (JsonNode)word!)]);
                // A category's entry (SharedCategories): its name and its fixed row are words on the wire, named as the
                // constants that held them were.
                else if (value is SharedCategory entry)
                {
                    constants[list] = entry.Category;
                    if (entry.Row is { } row) constants[list + "Row"] = row;
                    if (entry.LegacyRow is { } legacy) constants[list + "LegacyRow"] = legacy;
                }
            words[shortName] = constants;
        }
        return new JsonObject
        {
            ["protocol"] = ProtocolVersion.Current,
            ["methods"] = methods,
            ["events"] = events,
            ["frames"] = frames,
            ["pairing"] = pairing,
            ["rows"] = rows,
            ["rowUses"] = rowUses,
            ["rowSamples"] = RowSamples(),
            ["keySamples"] = KeySamples(),
            ["categories"] = categories,
            ["limits"] = Numbers(InputLimits),
            ["outputLimits"] = Numbers(OutputLimits),
            ["pinned"] = Numbers(Pinned),
            ["words"] = words,
            ["objects"] = walker.ObjectsJson(),
            ["enums"] = walker.EnumsJson(),
            ["rowObjects"] = rowWalker.ObjectsJson(),
            ["rowEnums"] = rowWalker.EnumsJson(),
        };
    }

    /// <summary>The members of one type as the protocol's description holds them (for a check of the description
    /// itself).</summary>
    public static JsonObject ObjectOf(Type type)
    {
        var walker = new Walker(ProtocolJson.Options, numericEnums: false);
        var name = walker.Shape(type)["object:".Length..];
        return walker.ObjectsJson()[name]!.AsObject();
    }

    internal static JsonObject EnumsOf(Type type)
    {
        var walker = new Walker(ProtocolJson.Options, numericEnums: false);
        _ = walker.Shape(type);
        return walker.EnumsJson();
    }

    /// <summary>The description as the fixture keeps it: indented, keys in order, LF line ends.</summary>
    public static string Text(JsonObject wire) => wire.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n";

    // Shapes are strings: "string", "bool", "int" (whole numbers that fit 32 bits), "long" (wider), "float",
    // "datetime", "dateonly", "timespan", "bytes" (base64), "any", "enum:Name", "object:Name", "array:<shape>",
    // "map:<shape>" (string keys). An object's members are kept once under its name, each { "shape", "notNull",
    // "hasDefault" }: notNull is what the declaration promises (a reader may count on it being there), and hasDefault
    // that a writer may leave it out (a constructor default, or a member set only by an initializer, and never one
    // marked required). Names are the C# type's own, made unique when two different types share one.
    private sealed class Walker(JsonSerializerOptions options, bool numericEnums)
    {
        private readonly Dictionary<string, JsonObject> objects = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> enums = new(StringComparer.Ordinal);
        private readonly Dictionary<Type, string> names = [];
        private readonly NullabilityInfoContext nullability = new();

        public JsonObject ObjectsJson()
        {
            var all = new JsonObject();
            foreach (var (name, members) in objects.OrderBy(pair => pair.Key, StringComparer.Ordinal)) all[name] = members;
            return all;
        }

        public JsonObject EnumsJson()
        {
            var all = new JsonObject();
            foreach (var (name, words) in enums.OrderBy(pair => pair.Key, StringComparer.Ordinal)) all[name] = new JsonArray([.. words.Select(word => (JsonNode)word!)]);
            return all;
        }

        public string Shape(Type type)
        {
            if (Nullable.GetUnderlyingType(type) is { } underlying) return Shape(underlying);
            if (type == typeof(string) || type == typeof(Guid) || type == typeof(Uri) || type == typeof(char)) return "string";
            // Words for a person: a plain string on the wire (Sentence.WireConverter).
            if (type == typeof(MessageLink.Core.Services.Sentence)) return "string";
            if (type == typeof(bool)) return "bool";
            if (type == typeof(byte[])) return "bytes";
            if (type == typeof(float) || type == typeof(double) || type == typeof(decimal)) return "float";
            // A whole number that may not fit 32 bits is told apart: a reader of an int cannot take one.
            if (type == typeof(long) || type == typeof(ulong) || type == typeof(uint)) return "long";
            if (type.IsPrimitive) return "int";
            if (type == typeof(DateTimeOffset) || type == typeof(DateTime)) return "datetime";
            if (type == typeof(DateOnly)) return "dateonly";
            if (type == typeof(TimeSpan)) return "timespan";
            if (type == typeof(JsonElement) || type == typeof(object) || type == typeof(JsonNode)) return "any";
            if (type.IsEnum)
            {
                var name = Name(type);
                if (!enums.ContainsKey(name))
                    enums[name] = [.. Enum.GetValues(type).Cast<object>().Select(value =>
                    {
                        var serialized = JsonSerializer.SerializeToNode(value, type, options)!;
                        var word = serialized is JsonValue json && json.TryGetValue<string>(out var text) ? text : serialized.ToJsonString();
                        return numericEnums ? $"{Enum.GetName(type, value)}={word}" : word;
                    }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                return "enum:" + name;
            }
            if (Dictionary(type) is { } value) return "map:" + Shape(value);
            if (Element(type) is { } element) return "array:" + Shape(element);
            return Object(type);
        }

        private string Object(Type type)
        {
            var name = Name(type);
            if (objects.ContainsKey(name)) return "object:" + name;
            var members = new JsonObject();
            objects[name] = members;
            var info = options.GetTypeInfo(type);
            var constructor = type.GetConstructors().OrderByDescending(candidate => candidate.GetParameters().Length).FirstOrDefault();
            var parameters = constructor?.GetParameters().ToDictionary(parameter => parameter.Name!, StringComparer.Ordinal) ?? [];
            foreach (var property in info.Properties.OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                var member = property.AttributeProvider as PropertyInfo;
                var notNull = property.PropertyType.IsValueType
                    ? Nullable.GetUnderlyingType(property.PropertyType) is null
                    : member is not null && nullability.Create(member).ReadState == NullabilityState.NotNull;
                // A member the constructor takes is left out only with its default; one it does not take (set by an
                // initializer) always may be, unless it is required (the serializer then refuses JSON without it).
                var hasDefault = !property.IsRequired && (member is null || !parameters.TryGetValue(member.Name, out var parameter) || parameter.HasDefaultValue);
                members[property.Name] = new JsonObject { ["shape"] = Shape(property.PropertyType), ["notNull"] = notNull, ["hasDefault"] = hasDefault, ["required"] = property.IsRequired };
            }
            return "object:" + name;
        }

        // A stable name for a type, generic arguments included (Page<ChatSummary> is "Page-ChatSummary"), and another
        // type that would take the same name is told apart by its namespace.
        private string Name(Type type)
        {
            if (names.TryGetValue(type, out var known)) return known;
            var name = type.IsGenericType ? type.Name[..type.Name.IndexOf('`')] + "-" + string.Join("-", type.GetGenericArguments().Select(Name)) : type.Name;
            if (names.ContainsValue(name)) name = (type.Namespace ?? "global") + "." + name;
            names[type] = name;
            return name;
        }

        private static Type? Dictionary(Type type)
        {
            foreach (var candidate in type.GetInterfaces().Append(type))
                if (candidate.IsGenericType && (candidate.GetGenericTypeDefinition() == typeof(IDictionary<,>) || candidate.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)))
                    return candidate.GetGenericArguments()[1];
            return null;
        }

        private static Type? Element(Type type)
        {
            if (type.IsArray) return type.GetElementType();
            if (!typeof(IEnumerable).IsAssignableFrom(type)) return null;
            foreach (var candidate in type.GetInterfaces().Append(type))
                if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>)) return candidate.GetGenericArguments()[0];
            return null;
        }
    }
}
