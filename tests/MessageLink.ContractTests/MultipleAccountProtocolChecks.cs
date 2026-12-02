using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Protocol;

internal static class MultipleAccountProtocolChecks
{
    internal static async Task RunAsync()
    {
        foreach (var version in new[] { 27, 29, 30 })
        {
            var required = 1;
            var fake = new ProtocolTransportChecks.Fake();
            var (clientEnd, serverEnd) = LoopbackChannel.CreatePair();
            var dispatcher = new ProtocolDispatcher(serverEnd, ProtocolTransportChecks.All(fake) with { RequiredProtocol = () => required }, "test");
            _ = dispatcher.Start();
            using var client = new ProtocolClient(clientEnd, "test", protocol: version, minProtocol: version);
            await client.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(2));
            var before = await client.CallAsync<ChatsListParams, Page<ChatSummary>>(ProtocolMethods.ChatsList, new()).WaitAsync(TimeSpan.FromSeconds(2));
            if (before.Items.Count == 0) throw new Exception("Legacy accounts stopped working.");
            required = ProtocolVersion.MultipleAccounts;
            try
            {
                await client.CallAsync<ChatsListParams, Page<ChatSummary>>(ProtocolMethods.ChatsList, new()).WaitAsync(TimeSpan.FromSeconds(2));
                if (version < required) throw new Exception("An old client was served after accounts were added.");
            }
            catch (BackendException) when (version < required) { }
        }
        foreach (var version in new[] { 27, 29 })
        {
            var (clientEnd, serverEnd) = LoopbackChannel.CreatePair();
            var dispatcher = new ProtocolDispatcher(serverEnd, new ProtocolServices { RequiredProtocol = () => 30 }, "test");
            _ = dispatcher.Start();
            using var client = new ProtocolClient(clientEnd, "test", protocol: version, minProtocol: version);
            try { await client.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("Old client accepted account identities it cannot route."); }
            catch (BackendException failure) when (failure.Failure == BackendFailure.InvalidResponse) { }
        }
        Console.WriteLine("PASS Protocol 27/29 keep existing accounts, are disconnected/refused once added accounts require 30, and protocol 30 continues serving");
    }
}
