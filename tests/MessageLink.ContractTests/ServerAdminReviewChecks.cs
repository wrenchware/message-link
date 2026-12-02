using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using MessageLink.Storage;

// Interleavings of the administration with replays, saved sessions and Instagram's recovery that must not fail. No
// executable, account or network service is started.
internal static class ServerAdminReviewChecks
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static class Assert
    {
        public static async Task<T> ThrowsAsync<T>(Func<Task> call) where T : Exception
        {
            try { await call().WaitAsync(Bound); }
            catch (T expected) { return expected; }
            throw new Exception("Expected " + typeof(T).Name);
        }
    }
    private static void Check(bool yes, string why, [CallerLineNumber] int line = 0)
    {
        if (!yes) throw new Exception($"ServerAdminReviewChecks.cs:{line}: {why}");
    }

    public static async Task RunAsync()
    {
        await ReplayRefusedAsync();
        await SavedSessionChangedAsync();
        await InstagramRecoveryReplacementAsync();
        WireRegressions();
    }

    private sealed class Devices : IPairedDevices
    {
        public Task<IReadOnlyList<PairedDevice>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PairedDevice>>([new("device", "Synthetic PC", DateTimeOffset.UnixEpoch, Current: true)]);
        public Task<DeviceRevoked> RevokeAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PairingCodeIssued> PairNewAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeviceRenamed> RenameAsync(string id, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Admin : IServerAdmin
    {
        public int Calls;
        public Task<ServerStatus> StatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ServerAccount>> AccountsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AccountRemoved> RemoveAccountAsync(string provider, string? key, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(new AccountRemoved(true)); }
    }

    // A removal journaled where the server has one user, then asked again on a door with the same journal: the door's
    // refusal comes first, so a device is never handed the cached success.
    private static async Task ReplayRefusedAsync()
    {
        var admin = new Admin();
        var journal = new OperationJournal();
        var parameters = new AccountRemoveParams("replay-1", ServerAccountProviders.Messenger);
        using (var alone = LoopbackProtocol.Start(new ProtocolServices(Admin: admin), "test", journal: journal))
        {
            await alone.Client.ConnectAsync();
            await alone.Client.MutateAsync<AccountRemoveParams, AccountRemoved>(ProtocolMethods.ServerAccountRemove, parameters);
            await alone.Client.MutateAsync<AccountRemoveParams, AccountRemoved>(ProtocolMethods.ServerAccountRemove, parameters);
            Check(admin.Calls == 1, "a repeat with one user ran again");
        }
        using var door = LoopbackProtocol.Start(new ProtocolServices(Admin: admin, Devices: new Devices()), "test", journal: journal);
        await door.Client.ConnectAsync();
        var refused = await Assert.ThrowsAsync<BackendException>(() => door.Client.MutateAsync<AccountRemoveParams, AccountRemoved>(ProtocolMethods.ServerAccountRemove, parameters));
        Check(refused.Failure == BackendFailure.Forbidden && admin.Calls == 1, "a device's replay received the cached success");
        Console.WriteLine("PASS A cached account removal is refused to a device like a new one: the door's check comes before the journal's answer");
    }

    private static async Task SavedSessionChangedAsync()
    {
        var path = MessengerBackend.SessionPath;
        var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var protector = new TestKit.XorProtector();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var backend = new MessengerBackend(protector);
        var backendGate = (SemaphoreSlim)typeof(MessengerBackend).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(backend)!;
        Check(!File.Exists(MessageLink.GoogleMessages.Spike.HelperExecutables.PathFor("messenger-helper")), "a provider helper could start in this test");
        try
        {
            File.WriteAllBytes(path, await protector.ProtectAsync("""{"cookies":{"c_user":"synthetic-a","xs":"synthetic"}}"""u8.ToArray()));
            var earlier = ((MessengerSavedSession.Usable)await backend.ReadSavedSessionAsync()).Cookies;
            await backendGate.WaitAsync();
            var waiting = backend.ConnectAsync(earlier, adoptLegacy: true);
            byte[] replacement;
            try
            {
                Check(!waiting.IsCompleted, "saved connect did not wait for the backend lock");
                // The replacement is present but has no usable cookies. Merely checking existence would reuse the
                // earlier dictionary.
                replacement = await protector.ProtectAsync("""{"cookies":null}"""u8.ToArray());
                File.WriteAllBytes(path, replacement);
            }
            finally { backendGate.Release(); }
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.WaitAsync(Bound));
            Check(refused.Message == MessengerFailure.SessionUnusable && File.ReadAllBytes(path).AsSpan().SequenceEqual(replacement), "connect reused cookies from before the replacement");
            Console.WriteLine("PASS A queued saved-session connect rereads and uses the replacement under the backend lock; an existing unusable replacement cannot reconnect the earlier account");
        }
        finally { if (before is null) File.Delete(path); else File.WriteAllBytes(path, before); }
    }

    private sealed class PausedSessionProtector : IStateProtector
    {
        private readonly TestKit.XorProtector inner = new();
        public bool Pause;
        public TaskCompletionSource Copied { get; } = Signal();
        public TaskCompletionSource Continue { get; } = Signal();
        public Task<byte[]> ProtectAsync(byte[] value) => inner.ProtectAsync(value);
        public async Task<byte[]> UnprotectAsync(byte[] value)
        {
            var plain = await inner.UnprotectAsync(value);
            if (Pause && plain.AsSpan().StartsWith("{\"accountKey\":"u8))
            {
                Pause = false;
                Copied.TrySetResult();
                await Continue.Task.WaitAsync(Bound);
            }
            return plain;
        }
    }

    private sealed class Presence : IAppPresence
    {
        public bool Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }

    private static async Task InstagramRecoveryReplacementAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-replacement-" + Guid.NewGuid().ToString("N"));
        var protector = new PausedSessionProtector();
        var store = new InstagramSessionStore(root, protector);
        const string firstKey = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string first = "{\"accountKey\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"seqID\":1}";
        const string replacement = "{\"accountKey\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\",\"seqID\":2}";
        try
        {
            await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes(first));
            using var backend = new InstagramBackend(protector, new Presence(), store);
            var backendGate = (SemaphoreSlim)typeof(InstagramBackend).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(backend)!;
            protector.Pause = true;
            // This login only writes the synthetic envelope, as a helper's successful login does. It starts no process
            // and reaches no service.
            var recovery = backend.ResumeAsync(async (login, _, _) =>
            {
                var envelope = JsonSerializer.SerializeToElement(login).GetProperty("session");
                await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes(envelope.GetRawText()));
                return 0;
            }, automatic: true);
            await protector.Copied.Task.WaitAsync(Bound);
            var mutation = ReplaceAsync();
            await Task.WhenAll(recovery, mutation).WaitAsync(Bound);
            var saved = (await store.ReadSessionAsync()).Session!;
            Check(saved.AsSpan().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(replacement)), "a delayed recovery replaced the new Instagram account with the removed account");
            Console.WriteLine("PASS Instagram recovery cannot carry a saved session across removal and replacement; the new account remains the saved account");

            async Task ReplaceAsync()
            {
                var acquired = backendGate.WaitAsync();
                // A replacement blocked by the resume lets that resume finish first. If it acquired the lock, complete
                // replacement before the paused old read returns.
                if (!acquired.IsCompletedSuccessfully) protector.Continue.TrySetResult();
                await acquired.WaitAsync(Bound);
                try
                {
                    await store.ForgetAsync(firstKey);
                    await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes(replacement));
                }
                finally { backendGate.Release(); protector.Continue.TrySetResult(); }
            }
        }
        finally { protector.Continue.TrySetResult(); try { Directory.Delete(root, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { } }
    }

    private sealed class NullableRequired { public required string? Reason { get; init; } }
    private enum Decorated { [JsonStringEnumMemberName("wire_word")] ClrName }

    private static void WireRegressions()
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "protocol-wire-18.json")))!.AsObject();
        var nullable = fixture.DeepClone().AsObject();
        nullable["objects"]!["DeviceIdParams"]!["reason"] = ProtocolWire.ObjectOf(typeof(NullableRequired))["reason"]!.DeepClone();
        Check(ProtocolSupportWindowChecks.Compare(fixture, nullable).Single().Contains("new and required", StringComparison.Ordinal), "a required nullable input was accepted");
        var missing = false;
        try { JsonSerializer.Deserialize<NullableRequired>("{}", ProtocolJson.Options); } catch (JsonException) { missing = true; }
        Check(missing, "the regression sample was not actually required");
        var words = ProtocolWire.EnumsOf(typeof(Decorated))[nameof(Decorated)]!.AsArray().Select(word => word!.GetValue<string>()).ToArray();
        Check(words.SequenceEqual([JsonSerializer.SerializeToElement(Decorated.ClrName, ProtocolJson.Options).GetString()!]) && words.Single() == "wire_word", "the enum descriptor ignored its serializer");
        var renamed = fixture.DeepClone().AsObject();
        var enums = renamed["enums"]!["MessengerEncryption"]!.AsArray();
        enums[enums.Select(word => word!.GetValue<string>()).ToList().IndexOf("down")] = words.Single();
        Check(ProtocolSupportWindowChecks.Compare(fixture, renamed).Any(problem => problem.Contains("wire_word", StringComparison.Ordinal)), "a changed serialized enum word was accepted");

        var narrower = fixture.DeepClone().AsObject();
        var outputWords = narrower["enums"]!["MessengerEncryption"]!.AsArray();
        outputWords.RemoveAt(outputWords.Select(word => word!.GetValue<string>()).ToList().IndexOf("deviceGone"));
        Check(ProtocolSupportWindowChecks.Compare(fixture, narrower).Count == 0, "a narrower output enum was falsely refused");
        var sent = fixture.DeepClone().AsObject();
        sent["objects"]!["DeviceIdParams"]!["state"] = new JsonObject { ["shape"] = "enum:MessengerEncryption", ["notNull"] = true, ["hasDefault"] = false };
        var sentNow = sent.DeepClone().AsObject();
        var inputWords = sentNow["enums"]!["MessengerEncryption"]!.AsArray();
        inputWords.RemoveAt(inputWords.Select(word => word!.GetValue<string>()).ToList().IndexOf("deviceGone"));
        Check(ProtocolSupportWindowChecks.Compare(sent, sentNow).Single().Contains("deviceGone", StringComparison.Ordinal), "an old input enum word was lost");

        var large = fixture.DeepClone().AsObject();
        large["outputLimits"]!["SharedLimits.PageBytes"] = WebSocketFrameChannel.MaxMessageBytes - 1;
        Check(ProtocolSupportWindowChecks.Compare(fixture, large).Single().Contains("encoded frame", StringComparison.Ordinal), "framing metadata did not count");
        var value = JsonSerializer.SerializeToElement(new string('x', 65534));
        var rows = Enumerable.Range(0, 500).Select(i => new SharedRow(new string('k', 250) + i.ToString("D6"), i + 1, i < 63 ? value : null, Size: 65536)).ToArray();
        var encoded = Frames.SerializeResult("r", JsonSerializer.SerializeToUtf8Bytes(new StateSyncResult("epoch", 500, true, rows, false), ProtocolJson.Options));
        Check(System.Text.Encoding.UTF8.GetByteCount(encoded) > WebSocketFrameChannel.MaxMessageBytes, "the oversize page sample fitted after all");
        Console.WriteLine("PASS The wire checks actual enum serialization, required nullable inputs, encoded frame budgets, and direction-sensitive enum compatibility");
    }
}
