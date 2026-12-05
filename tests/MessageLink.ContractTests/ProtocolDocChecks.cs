using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;

// docs/protocol.md held to the Protocol project: every catalogued and pairing method, event kind, account signal, error
// code, value of an enum a method or event carries, and fixed wire word is named there in backticks, so a change that
// adds one to the wire and not to the document fails here.
internal static class ProtocolDocChecks
{
    // Word classes that never reach the socket this document describes: the server page's sign-in socket, sentences
    // and addresses, and names local to a machine.
    private static readonly HashSet<string> NotWire = [nameof(JoinLink), nameof(MediaTransfer), nameof(JoinMatch), nameof(PipeEndpoint),
        nameof(RemoteSignIn), nameof(RemoteSignInServices), nameof(RemoteSignInEncryption), nameof(RemoteSignInFaces)];

    public static void Run()
    {
        var path = Path.Combine(FixtureFiles.RepositoryRoot(), "docs", "protocol.md");
        var named = Regex.Matches(File.ReadAllText(path), "`([^`\n]+)`").Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

        var methods = ProtocolMethods.Catalog.Select(entry => entry.Name)
            .Concat(Words(typeof(NetworkPairing)).Where(word => word.StartsWith("pair.", StringComparison.Ordinal))).ToArray();
        var enums = EnumValues().ToArray();
        var words = typeof(ProtocolMethods).Assembly.GetTypes()
            .Where(type => type is { IsPublic: true, IsAbstract: true, IsSealed: true } && !NotWire.Contains(type.Name))
            .Append(typeof(AccountHealthReasons)).Append(typeof(AgentApprovalStates)).Append(typeof(SharedCategories))
            .SelectMany(Words).Where(word => !word.Any(char.IsWhiteSpace)).ToArray();

        var missing = methods.Concat(enums).Concat(words).Where(word => !named.Contains(word)).Distinct().Order(StringComparer.Ordinal).ToArray();
        Check(missing.Length == 0, "docs/protocol.md does not name: " + string.Join(", ", missing));
        Console.WriteLine($"PASS Protocol doc names all {methods.Length} methods, {enums.Length} enum values and {words.Length} fixed words");
    }

    private static IEnumerable<string> Words(Type type) => type.GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string)).Select(field => (string)field.GetRawConstantValue()!);

    // The enums reachable from the catalogue's params and results, the frames, the server state and the event payloads,
    // in the camelCase the wire writes.
    private static IEnumerable<string> EnumValues()
    {
        var roots = ProtocolMethods.Catalog.SelectMany(entry => new[] { entry.Params, entry.Result }).OfType<Type>()
            .Concat([typeof(Frame), typeof(ServerState), typeof(RealtimeEvent), typeof(TypingUpdate), typeof(CaughtUpNotice),
                typeof(AccountSignal), typeof(ProgressPayload), typeof(SharedChange), typeof(HistoryChange), typeof(HistoryRowChange)]);
        var seen = new HashSet<Type>();
        var queue = new Queue<Type>(roots);
        while (queue.TryDequeue(out var type))
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (!seen.Add(type)) continue;
            if (type.IsEnum)
            {
                foreach (var name in Enum.GetNames(type)) yield return JsonNamingPolicy.CamelCase.ConvertName(name);
                continue;
            }
            if (type.IsArray) queue.Enqueue(type.GetElementType()!);
            foreach (var argument in type.GetGenericArguments()) queue.Enqueue(argument);
            if (type.Namespace?.StartsWith("MessageLink", StringComparison.Ordinal) != true) continue;
            foreach (var derived in type.GetCustomAttributes<JsonDerivedTypeAttribute>()) queue.Enqueue(derived.DerivedType);
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                // What the serializer leaves out: computed members and those it always ignores.
                if (property.SetMethod is null || property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always }) continue;
                queue.Enqueue(property.PropertyType);
            }
        }
    }

    private static void Check(bool value, string? detail = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Protocol doc assertion failed at ProtocolDocChecks.cs:{line}" + (detail is null ? "" : " " + detail));
    }
}
