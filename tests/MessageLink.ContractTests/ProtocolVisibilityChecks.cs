using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageLink.Protocol;

// The visibility half of the support window ("Client compatibility"): a server answers a method as not supported to a
// connection that negotiated less than the version that brought it, and never sends such a connection a frame kind or
// an account signal newer than it. Every method of the catalogue, every frame kind and every signal, at every version
// from the floor to Current, against the version the data gives it (ProtocolMethods.Entry.Since, EventKinds.Since,
// AccountSignals.Since); and every kept wire fixture against that data, so a version that shipped never loses what it
// had.
internal static class ProtocolVisibilityChecks
{
    public static async Task RunAsync()
    {
        Data();
        Fixtures();
        await MethodsAsync();
        await GateAsync();
        await FramesAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolVisibilityChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static IEnumerable<string> Constants(Type holder) =>
        holder.GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.IsLiteral && field.FieldType == typeof(string)).Select(field => (string)field.GetRawConstantValue()!);

    // ---- The data ----

    private static void Data()
    {
        Check(ProtocolDispatcher.Mismatches() is [], "the routes and the catalogue disagree: " + string.Join("; ", ProtocolDispatcher.Mismatches()));
        Check(ProtocolMethods.Catalog.All(entry => entry.Since is >= ProtocolVersion.Original and <= ProtocolVersion.Current && ProtocolMethods.SinceOf(entry.Name) == entry.Since));
        // The refusal of a version left out is a problem Mismatches names.
        Check(ProtocolVersion.Original <= ProtocolVersion.Minimum && ProtocolVersion.Minimum <= ProtocolVersion.Supported, "the lowest a host speaks is outside the protocols");
        var kinds = Constants(typeof(EventKinds)).ToHashSet(StringComparer.Ordinal);
        Check(kinds.SetEquals(EventKinds.Since.Keys), "an event kind has no version it came with, or a version names no kind");
        Check(EventKinds.Since.Values.All(since => since is >= ProtocolVersion.Original and <= ProtocolVersion.Current));
        // Typing and progress are not in the server's sequence: they go only to a connection that asked for them, which
        // every version can.
        Check(EventKinds.Since[EventKinds.Typing] == ProtocolVersion.Original && EventKinds.Since[EventKinds.Progress] == ProtocolVersion.Original, "typing or progress is gated by nothing that sends it");
        var signals = Constants(typeof(AccountSignals)).ToHashSet(StringComparer.Ordinal);
        Check(signals.SetEquals(AccountSignals.Since.Keys), "an account signal has no version it came with, or a version names no signal");
        Check(AccountSignals.Since.Values.All(since => since is >= ProtocolVersion.Original and <= ProtocolVersion.Current));
        Console.WriteLine($"PASS Every one of the {ProtocolMethods.Catalog.Count} methods, {kinds.Count} event kinds and {signals.Count} account signals has the protocol version it came with, inside what the host speaks");
    }

    // Each held fixture (the floor's, the phone's, the installed release's) is a release's own wire: what it had must
    // have come at its version or before, or a client of it would be refused it now.
    private static void Fixtures()
    {
        var files = ProtocolSupportWindowChecks.Held.Select(ProtocolSupportWindowChecks.FixturePath).ToArray();
        var problems = new List<string>();
        foreach (var file in files)
        {
            var old = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            var version = old["protocol"]!.GetValue<int>();
            foreach (var (method, _) in old["methods"]!.AsObject())
            {
                if (ProtocolSupportWindowChecks.Retired(method + ": gone")) continue;
                if (ProtocolMethods.SinceOf(method) is not { } since) problems.Add($"{method}: in the wire of {version}, not in the catalogue");
                else if (since > version) problems.Add($"{method}: in the wire of {version}, now since {since}");
            }
            foreach (var (kind, _) in old["events"]!.AsObject())
                if (!EventKinds.Since.TryGetValue(kind, out var since) || since > version) problems.Add($"event {kind}: in the wire of {version}, now since {(EventKinds.Since.TryGetValue(kind, out var now) ? now : "none")}");
            if (old["words"]?["AccountSignals"] is JsonObject words)
                foreach (var (_, word) in words)
                    if (word is JsonValue value && value.GetValue<string>() is var signal && (!AccountSignals.Since.TryGetValue(signal, out var since) || since > version))
                        problems.Add($"signal {signal}: in the wire of {version}, now since {(AccountSignals.Since.TryGetValue(signal, out var now) ? now : "none")}");
        }
        Check(problems.Count == 0, "a version that shipped would be refused what it had: " + string.Join("; ", problems.Take(40)));
        Console.WriteLine($"PASS Each held wire fixture ({string.Join(", ", ProtocolSupportWindowChecks.Held)}) has every method, event kind and signal it named at its own version or before, so no client of it is refused what it had");
    }

    // ---- The methods ----

    // A port that only says it was reached: whatever answers past the door is not "not supported", so a refusal is the
    // version's.
    public class Reached : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new InvalidOperationException("reached");
    }

    private sealed class Quiet : MessageLink.Core.Services.IRealtimeFeed
    {
        public Task RunAsync(Func<MessageLink.Core.Services.RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }

    // The ports a route reaches by a cast from another (`s.Contacts as IDirectChatLookup`): their proxies are both.
    public interface IContactsWithLookup : MessageLink.Core.Services.IContactBackend, MessageLink.Core.Services.IDirectChatLookup;
    public interface ISearchWithScope : MessageLink.Core.Services.ISearchBackend, MessageLink.Core.Services.ISearchScopeInfo;
    public interface IChatsWithPreviews : MessageLink.Core.Services.IChatReader, MessageLink.Core.Services.ILinkPreviewLoader;

    private static readonly Dictionary<Type, Type> Wider = new()
    {
        [typeof(MessageLink.Core.Services.IContactBackend)] = typeof(IContactsWithLookup),
        [typeof(MessageLink.Core.Services.ISearchBackend)] = typeof(ISearchWithScope),
        [typeof(MessageLink.Core.Services.IChatReader)] = typeof(IChatsWithPreviews),
    };

    // Every port a host can have, each one Reached; the classes that are not ports, real.
    private static ProtocolServices EveryPort(EventLog events, UploadStore uploads)
    {
        object Proxy(Type type) => typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), 2, Type.EmptyTypes)!
            .MakeGenericMethod(Wider.GetValueOrDefault(type, type), typeof(Reached)).Invoke(null, null)!;
        var constructor = typeof(ProtocolServices).GetConstructors().OrderByDescending(candidate => candidate.GetParameters().Length).First();
        var arguments = constructor.GetParameters().Select(parameter =>
        {
            var type = parameter.ParameterType;
            if (type == typeof(EventLog)) return events;
            if (type == typeof(UploadStore)) return uploads;
            if (type == typeof(ConversationSync)) return new ConversationSync((MessageLink.Core.Services.IChatReader)Proxy(typeof(MessageLink.Core.Services.IChatReader)));
            if (type.IsInterface) return Proxy(type);
            return parameter.HasDefaultValue ? parameter.DefaultValue : null;
        }).ToArray();
        return (ProtocolServices)constructor.Invoke(arguments);
    }

    // A value of every member, so what a request is refused for is never its params: a string, an empty list, a value
    // type's default, an enum's first word.
    private static object? Sample(Type type, int depth = 0)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return "x";
        if (type == typeof(JsonElement)) return JsonDocument.Parse("{}").RootElement.Clone();
        if (type.IsEnum) return Enum.GetValues(type).GetValue(0);
        if (type.IsValueType) return Activator.CreateInstance(type);
        if (type.IsArray) return Array.CreateInstance(type.GetElementType()!, 0);
        if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type))
        {
            var arguments = type.GetGenericArguments();
            if (arguments.Length == 2) return Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arguments));
            if (type.IsInterface || type.IsAbstract) return Array.CreateInstance(arguments[0], 0);
            return Activator.CreateInstance(type);
        }
        if (depth > 6 || type.IsInterface || type.IsAbstract || type == typeof(object)) return null;
        var constructor = type.GetConstructors().OrderByDescending(candidate => candidate.GetParameters().Length).FirstOrDefault();
        if (constructor is null) return null;
        var value = constructor.Invoke([.. constructor.GetParameters().Select(parameter =>
            parameter.Name == "ClientOpId" ? Guid.NewGuid().ToString("N") : Sample(parameter.ParameterType, depth + 1))]);
        foreach (var property in type.GetProperties().Where(property => property.GetCustomAttribute<RequiredMemberAttribute>() is not null && property.CanWrite))
            property.SetValue(value, Sample(property.PropertyType, depth + 1));
        return value;
    }

    private sealed class Connection(IFrameChannel channel) : IAsyncDisposable
    {
        public IFrameChannel Channel => channel;

        public async Task<Frame> NextAsync(Func<Frame, bool> wanted)
        {
            while (true)
            {
                var text = await Within(channel.Incoming.ReadAsync().AsTask(), "the next frame");
                if (Frames.TryParse(text, out var frame, out _) && wanted(frame!)) return frame!;
            }
        }

        public async Task<int> GreetAsync(int version)
        {
            await channel.SendAsync(Frames.Serialize(new HelloFrame(version, "0.1.404", MinProtocol: ProtocolVersion.Minimum)));
            return ((HelloFrame)await NextAsync(frame => frame is HelloFrame)).Protocol;
        }

        public ValueTask DisposeAsync()
        {
            channel.Close();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(Connection Connection, Task Serving)> OpenAsync(ProtocolServices services, int version)
    {
        // A bare dispatcher: the protocol's visibility rules are the dispatcher's own.
        var (client, server) = LoopbackChannel.CreatePair();
        var dispatcher = new ProtocolDispatcher(server, services, "9.9.9");
        var serving = dispatcher.Start();
        var connection = new Connection(client);
        Check(await connection.GreetAsync(version) == version, $"a client of {version} was not served at its own version");
        return (connection, serving);
    }

    private static async Task MethodsAsync()
    {
        using var events = new EventLog(new Quiet());
        using var uploads = new UploadStore();
        var services = EveryPort(events, uploads);
        var problems = new List<string>();
        var calls = 0;
        for (var version = ProtocolVersion.Minimum; version <= ProtocolVersion.Current; version++)
        {
            var (connection, serving) = await OpenAsync(services, version);
            await using (connection)
            {
                var asked = new Dictionary<string, ProtocolMethods.Entry>(StringComparer.Ordinal);
                foreach (var entry in ProtocolMethods.Catalog)
                {
                    var id = "v" + version + "-" + asked.Count;
                    asked[id] = entry;
                    var request = entry.Params is null ? new RequestFrame(id, entry.Name) : RequestFrame.Create(id, entry.Name, Sample(entry.Params));
                    await connection.Channel.SendAsync(Frames.Serialize(request));
                }
                var answered = 0;
                while (answered < asked.Count)
                {
                    var response = (ResponseFrame)await connection.NextAsync(frame => frame is ResponseFrame);
                    if (!asked.TryGetValue(response.Id, out var entry)) continue;
                    answered++;
                    var refused = response.Error is { Code: ProtocolErrorCodes.NotSupported };
                    if (refused != version < entry.Since)
                        problems.Add($"{entry.Name} (since {entry.Since}) was {(refused ? "refused to" : "served to")} a client of {version}");
                }
                calls += answered;
            }
            await Within(serving).ContinueWith(_ => { });
        }
        Check(problems.Count == 0, "the host's answers do not follow the versions: " + string.Join("; ", problems.Take(40)));
        Console.WriteLine($"PASS Every one of the {ProtocolMethods.Catalog.Count} methods, asked by a client of each protocol from {ProtocolVersion.Supported} to {ProtocolVersion.Current} of a host with every port ({calls} calls), is refused as not supported before the version that brought it and served from it");
    }

    // The client's half: a connection says what it may use from the catalogue alone, so no caller compares versions by
    // hand. Every method and every feature riding on one, on a real client greeted at each version: unknown before the
    // greeting, refused below its Since, allowed from it.
    private static async Task GateAsync()
    {
        var features = ProtocolMethods.Features;
        Check(features.Count > 0 && features.Distinct().Count() == features.Count, "the features are not each named once");
        foreach (var feature in features)
            Check(ProtocolMethods.SinceOf(feature.Method) is { } since && feature.Since > since && feature.Since <= ProtocolVersion.Current && ProtocolVersion.Names(feature.Since),
                $"{feature.Method} {feature.Field} rides on no method older than it, or on a version that brought nothing");
        Check(Throws<ArgumentException>(() => ProtocolMethods.Allows("no.method", ProtocolVersion.Current)), "a method the catalogue does not have is allowed");
        using var events = new EventLog(new Quiet());
        using var uploads = new UploadStore();
        var services = EveryPort(events, uploads);
        var problems = new List<string>();
        for (var version = ProtocolVersion.Minimum; version <= ProtocolVersion.Current; version++)
        {
            var (channel, server) = LoopbackChannel.CreatePair();
            var serving = new ProtocolDispatcher(server, services, "9.9.9").Start();
            using (var client = new ProtocolClient(channel, "0.1.404", protocol: version))
            {
                if (ProtocolMethods.Catalog.Any(entry => client.Speaks(entry.Name) is not null) || features.Any(feature => client.Speaks(feature) is not null))
                    problems.Add($"a client of {version} answered before its greeting");
                await Within(client.ConnectAsync());
                Check(client.Version == version, $"a client of {version} was not served at its own version");
                foreach (var entry in ProtocolMethods.Catalog)
                    if (client.Speaks(entry.Name) != version >= entry.Since) problems.Add($"{entry.Name} (since {entry.Since}) at {version}");
                foreach (var feature in features)
                    if (client.Speaks(feature) != version >= feature.Since) problems.Add($"{feature.Method} {feature.Field} (since {feature.Since}) at {version}");
            }
            await Within(serving).ContinueWith(_ => { });
        }
        Check(problems.Count == 0, "the gate does not follow the catalogue: " + string.Join("; ", problems.Take(40)));
        Console.WriteLine($"PASS A client asks the catalogue whether its server can take each of the {ProtocolMethods.Catalog.Count} methods and {features.Count} features, greeted at each protocol from {ProtocolVersion.Minimum} to {ProtocolVersion.Current}: unknown before its greeting, refused below the version that brought it, allowed from it");
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    // ---- The frames and signals ----

    private static async Task FramesAsync()
    {
        using var events = new EventLog(new Quiet());
        using var uploads = new UploadStore();
        var services = EveryPort(events, uploads);
        var problems = new List<string>();
        // One item of each kind the server's sequence carries (a resync is a feed's own start, sent to every version),
        // and one of each signal.
        var pumped = new[] { EventKinds.Realtime, EventKinds.State, EventKinds.CaughtUp, EventKinds.Shared, EventKinds.History, EventKinds.Row };
        Check(pumped.Concat([EventKinds.Account, EventKinds.Resync, EventKinds.Typing, EventKinds.Progress]).ToHashSet().SetEquals(EventKinds.Since.Keys), "a kind the sequence carries is not tried");
        for (var version = ProtocolVersion.Minimum; version <= ProtocolVersion.Current; version++)
        {
            var (connection, serving) = await OpenAsync(services, version);
            await using (connection)
            {
                await connection.Channel.SendAsync(Frames.Serialize(RequestFrame.Create("feed", ProtocolMethods.EventsSubscribe, new EventsSubscribeParams())));
                await connection.NextAsync(frame => frame is ResponseFrame { Id: "feed" });
                events.Append((MessageLink.Core.Services.RealtimeEvent)Sample(typeof(MessageLink.Core.Services.RealtimeEvent))!);
                events.AppendState(ProtocolTransportChecks.FakeState());
                events.AppendCaughtUp((MessageLink.Core.Services.CaughtUpNotice)Sample(typeof(MessageLink.Core.Services.CaughtUpNotice))!);
                events.AppendShared((SharedChange)Sample(typeof(SharedChange))!);
                events.AppendHistory((HistoryChange)Sample(typeof(HistoryChange))!);
                events.AppendRow((HistoryRowChange)Sample(typeof(HistoryRowChange))!);
                foreach (var signal in AccountSignals.Since.Keys) events.AppendSignal(new AccountSignal(signal));
                // The end of this round: a state of its own, which every version is sent.
                var end = ProtocolTransportChecks.FakeState() with { Revisions = new AccountRevisions(Messenger: 5000 + version) };
                events.AppendState(end);
                var kinds = new HashSet<string>(StringComparer.Ordinal);
                var signals = new HashSet<string>(StringComparer.Ordinal);
                while (true)
                {
                    var frame = (EventFrame)await connection.NextAsync(frame => frame is EventFrame);
                    if (frame.Kind == EventKinds.State && frame.Payload.Deserialize<ServerState>(ProtocolJson.Options)?.Revisions.Messenger == 5000 + version) break;
                    kinds.Add(frame.Kind);
                    if (frame.Kind == EventKinds.Account) signals.Add(frame.Payload.Deserialize<AccountSignal>(ProtocolJson.Options)!.Name);
                }
                foreach (var kind in pumped)
                    if (kinds.Contains(kind) != version >= EventKinds.Since[kind])
                        problems.Add($"event {kind} (since {EventKinds.Since[kind]}) was {(kinds.Contains(kind) ? "sent to" : "kept from")} a client of {version}");
                foreach (var (signal, since) in AccountSignals.Since)
                    if (signals.Contains(signal) != version >= since)
                        problems.Add($"signal {signal} (since {since}) was {(signals.Contains(signal) ? "sent to" : "kept from")} a client of {version}");
            }
            await Within(serving).ContinueWith(_ => { });
        }
        Check(problems.Count == 0, "the feed does not follow the versions: " + string.Join("; ", problems.Take(40)));
        Console.WriteLine($"PASS A client of each protocol from {ProtocolVersion.Minimum} to {ProtocolVersion.Current} is sent every event kind and account signal from the version that brought it, and none before");
    }
}
