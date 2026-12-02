using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server;

// Protocol 35: the server's record of refused sends is filed under refused:, so that "outbox" means only a client's
// sends on their way. The server's file is renamed once, in place, and a client below 35 is still served the older
// name. Scratch folders only.
internal static class RefusedRenameChecks
{
    private const string Identity = "local:unpaired";
    private static string Profile => NotificationIdentity.ProfileOf(Identity)!;

    public static async Task RunAsync()
    {
        Names();
        await ServerFileAsync();
        await WireAsync();
    }

    // The two names and the translation between them: only a refused send's key, only below 35, and the digest
    // unchanged.
    private static void Names()
    {
        var key = SharedCategories.KeyOf(Profile, SharedCategories.Refused, "op-1");
        var older = SharedCategories.KeyOf(Profile, SharedCategories.RefusedBefore, "op-1");
        var draft = SharedCategories.KeyOf(Profile, SharedCategories.Draft, "chat");
        Check(older == "outbox:" + key["refused:".Length..] && ProtocolVersion.RefusedRows == 35 && ProtocolVersion.Current >= ProtocolVersion.RefusedRows);
        Check(SharedCategories.ToWire(key, 34) == older && SharedCategories.ToWire(key, 35) == key && SharedCategories.ToWire(draft, 34) == draft);
        Check(SharedCategories.FromWire(older, 34) == key && SharedCategories.FromWire(older, 35) == older && SharedCategories.FromWire(key, 34) == key);
        // The category is the one it was, with the version that brought it, so a client below 35 is handed its rows as
        // before; the older name is no category.
        Check(SharedCategories.Match(key, Profile) is { Category: SharedCategories.Refused, HostOwned: true, Since: ProtocolVersion.ServerScheduled } && SharedCategories.Match(older, Profile) is null);
        // The in-process app's own whole-list row shares the prefix and is still no part of it.
        Check(SharedCategories.Match(SharedCategories.KeyOf(Profile, SharedCategories.Refused, SharedCategories.RefusedLegacyRow), Profile) is null);
        Console.WriteLine("PASS The refused sends are refused: from protocol 35 and outbox: below it, translated by key alone (same digest), and nothing else is renamed");
    }

    // A shared.db with refused sends under the older name: its rows, tombstones included, take the new name when the
    // store first opens it, with the same revs; a second run renames nothing; a later write under the older name (a
    // rolled-back build) replaces the renamed row; and the count --reset-space makes sees them under either name.
    private static async Task ServerFileAsync()
    {
        using var first = new Root();
        var lines = new List<string>();
        var store = New(first, lines);
        var live = SharedCategories.KeyOf(Profile, SharedCategories.Refused, "op-live");
        var gone = SharedCategories.KeyOf(Profile, SharedCategories.Refused, "op-gone");
        await store.WriteOwnBatchAsync([(live, "{\"OperationId\":\"op-live\"}"u8.ToArray()), (gone, "{}"u8.ToArray())]);
        await store.WriteOwnBatchAsync([(gone, null)]);
        var revs = Revs(first.Shared);
        Check(revs.Count == 2);
        // Filed under the older name.
        Raw(first.Shared, "UPDATE rows SET key = 'outbox:' || substr(key, 9) WHERE key >= 'refused:' AND key < 'refused;'");
        Check(SharedStateStore.LiveSends(first.Path) is (0, 1), "the count missed a send filed under the older name");

        // Copied, since this process has already renamed the first file.
        using var second = new Root();
        SqliteConnection.ClearAllPools();
        File.Copy(first.Shared, second.Shared);
        var reopened = New(second, lines);
        Check((await reopened.LiveRowsWithRevAsync(SharedCategories.Refused + ":")).Single() is var row && row.Key == live && row.Rev == revs[live], "the live row was not renamed with its rev");
        Check((await reopened.LiveRowsWithRevAsync(SharedCategories.RefusedBefore + ":")).Count == 0);
        Check(Revs(second.Shared).OrderBy(pair => pair.Key).SequenceEqual(revs.OrderBy(pair => pair.Key)), "the rows, tombstone included, did not keep their keys' new names and revs");
        Check(lines.Count(line => line == "shared store renamed refused n=2") == 1, string.Join(" | ", lines));
        Check(SharedStateStore.LiveSends(second.Path) is (0, 1));

        // Twice: nothing left to rename. A rolled-back build that wrote the older name again is the later write, and
        // replaces the renamed row.
        SqliteConnection.ClearAllPools();
        using (var connection = Open(second.Shared))
        {
            SharedStateStore.RenameRefused(connection, lines.Add);
            Check(lines.Count(line => line.StartsWith("shared store renamed", StringComparison.Ordinal)) == 1, "a second run renamed again");
        }
        Raw(second.Shared, $"INSERT INTO rows(key, payload, rev, deleted, size, since, updated) VALUES('{SharedCategories.ToWire(live, 34)}', X'00', 99, 0, 1, {ProtocolVersion.ServerScheduled}, 1)");
        using (var connection = Open(second.Shared)) SharedStateStore.RenameRefused(connection, lines.Add);
        Check(Revs(second.Shared)[live] == 99 && Revs(second.Shared).Count == 2, "the later write under the older name was lost");
        SqliteConnection.ClearAllPools();
        Console.WriteLine("PASS A shared.db with the refused sends under outbox: is renamed once when the store opens it, tombstones and revs kept; a second run does nothing, a later row under the older name wins, and --reset-space counts both names");
    }

    // What each client is handed: below 35 the older name, in its sync, its get and the keys it asks for; at 35 the new
    // one. A client's own reader takes either as this build's name.
    private static async Task WireAsync()
    {
        using var root = new Root();
        var store = New(root, []);
        var live = SharedCategories.KeyOf(Profile, SharedCategories.Refused, "op-wire");
        var value = "{\"OperationId\":\"op-wire\"}"u8.ToArray();
        var draft = SharedCategories.KeyOf(Profile, SharedCategories.Draft, "chat-wire");
        await store.WriteOwnBatchAsync([(live, value), (draft, "{\"text\":\"x\"}"u8.ToArray())]);
        foreach (var version in new[] { ProtocolVersion.Supported, ProtocolVersion.RefusedRows - 1, ProtocolVersion.Current })
        {
            var named = SharedCategories.ToWire(live, version);
            var (clientEnd, serverEnd) = LoopbackChannel.CreatePair();
            var dispatcher = new ProtocolDispatcher(serverEnd, new ProtocolServices(SharedState: store), "0.0.0-test");
            var serving = dispatcher.Start();
            using (var client = new ProtocolClient(clientEnd, "0.0.0-test", protocol: version))
            {
                var synced = await client.CallAsync<StateSyncParams, StateSyncResult>(ProtocolMethods.StateSync, new StateSyncParams());
                Check(client.Version == version && synced.Rows.Single(row => row.Key != draft).Key == named, $"a client of {version} was handed {synced.Rows.Single(row => row.Key != draft).Key}");
                var got = await client.CallAsync<StateGetParams, StateGetResult>(ProtocolMethods.StateGet, new StateGetParams([named]));
                Check(got.Rows.Single() is { Key: var key, Deleted: false } && key == named, $"a client of {version} could not read its own name back");
                if (version < ProtocolVersion.RefusedRows)
                {
                    // As before: refused: names nothing to such a client, and a key at the length limit is still taken.
                    Check((await client.CallAsync<StateGetParams, StateGetResult>(ProtocolMethods.StateGet, new StateGetParams([live]))).Rows.Count == 0, $"a client of {version} was answered for refused:");
                    var longest = SharedCategories.RefusedBefore + ":" + new string('A', SharedLimits.KeyLength - SharedCategories.RefusedBefore.Length - 1);
                    Check((await client.CallAsync<StateGetParams, StateGetResult>(ProtocolMethods.StateGet, new StateGetParams([longest]))).Rows.Count == 0);
                    // A refused: key asked beside others changes nothing about them: the order is the store's for the
                    // keys it was sent.
                    var mixed = await client.CallAsync<StateGetParams, StateGetResult>(ProtocolMethods.StateGet, new StateGetParams([live, draft, named]));
                    Check(mixed.Rows.Select(row => row.Key).SequenceEqual([draft, named]), string.Join(",", mixed.Rows.Select(row => row.Key[..8])));
                }
                var proxy = new SharedStateProxy(client);
                Check((await proxy.SyncAsync(new StateSyncParams())).Rows.Single(row => row.Key != draft).Key == live && (await proxy.GetAsync(new StateGetParams([live]))).Rows.Single().Key == live,
                    $"the reader of a client of {version} kept the wire's name");
            }
            await Task.WhenAny(serving, Task.Delay(2000));
        }
        Console.WriteLine("PASS A client below 35 is served the refused sends as outbox: in state.sync and state.get (and refused: names nothing to it, as before), one of 35 as refused:, and a client's reader names them refused: either way");
    }

    private static SharedStateStore New(Root root, List<string> lines)
    {
        var store = new SharedStateStore(root.Shared, new StateImportChecks.Protector(), line => { lock (lines) lines.Add(line); });
        store.AttachSpace(null, new StateImportChecks.Live(Identity));
        return store;
    }

    private static SqliteConnection Open(string file)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Raw(string file, string sql)
    {
        using var connection = Open(file);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // Every row's key (as it would be named now) and rev, tombstones included.
    private static Dictionary<string, long> Revs(string file)
    {
        using var connection = Open(file);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, rev FROM rows";
        using var reader = command.ExecuteReader();
        var revs = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read()) revs[SharedCategories.FromWire(reader.GetString(0), 34)] = reader.GetInt64(1);
        return revs;
    }

    private sealed class Root : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-refused-" + Guid.NewGuid().ToString("N"));
        public Root() => Directory.CreateDirectory(System.IO.Path.Combine(Path, "Server"));
        public string Shared => System.IO.Path.Combine(Path, "Server", SharedStateStore.FileName);
        public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at RefusedRenameChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
