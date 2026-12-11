using System.Text.Json;
using System.Text.Json.Serialization;

namespace MessageLink.Protocol;

// The shared state (protocol version 2): one replicated key–value space per server, holding
// the user's choices that must look the same on every device. The server keeps the one authoritative copy (SharedStateStore, <root>\Server\shared.db);
// each client keeps a replica it draws from and writes into, and sends its writes on behind it (ReplicatedStateStore).
//
//   state.sync  read     What changed since a position {epoch, rev}, a page at a time; from nowhere, another epoch or below the horizon it is a snapshot
//                        (reset). A page holds at most SharedLimits.PageRows rows and SharedLimits.PageBytes of values; a value over
//                        SharedLimits.InlineBytes, or past the page's budget, comes as its size only and is read with state.get.
//   state.get   read     The current rows of some keys, for the values that came as a size only.
//   state.put   write    Writes, each a value or a delete (null), in one commit with one rev. Deduped by clientOpId in the server's own `applied` table, not
//                        the OperationJournal: these writes come every few seconds and would push the sends' entries out, and retrying one is safe (it
//                        is not a provider mutation). So it is not a catalogue mutation, and its params do not derive from MutationParams.
//   event `shared`        Each commit, in the server's event sequence, so a client that resumes is given what it missed; a resync makes it call state.sync.
//
// Keys keep the formats the client's state.db already uses (`<category>:<digest>`), and only the keys SharedCategories names may be stored: any other
// write is answered `refused` and never stored, so a per-device row (cache:, draft-unfiled:, emoji recents) can never leave the client.
// The set of categories grows only with the protocol version (SharedCategory.Since): a server gives a connection only the rows of the categories its
// negotiated version knows (and no `shared` event at all below version 2), and a client keeps only the rows it would share itself, so a row an older
// client does not know (scheduled:, refused:, draft:, later) can never reach or replace one of its own.
// Values are the rows' own JSON. They are never logged; at rest the server seals them with its IStateProtector.
public static partial class ProtocolMethods
{
    public const string StateSync = "state.sync";
    public const string StateGet = "state.get";
    public const string StatePut = "state.put";

    private static Entry[] SharedStateEntries() =>
    [
        new(StateSync, "ISharedState.SyncAsync", typeof(StateSyncParams), typeof(StateSyncResult), ProtocolVersion.SharedState),
        new(StateGet, "ISharedState.GetAsync", typeof(StateGetParams), typeof(StateGetResult), ProtocolVersion.SharedState),
        new(StatePut, "ISharedState.PutAsync", typeof(StatePutParams), typeof(StatePutResult), ProtocolVersion.SharedState),
    ];
}

/// <summary>Where a replica stands: the space's <paramref name="Epoch"/> (new only when the server's file was made
/// anew) and the last commit it holds whole.</summary>
public sealed record SharedPosition(string Epoch, long Rev);

/// <summary>
/// <paramref name="Since"/> absent asks for a snapshot. <paramref name="Snapshot"/> says the client is still reading a
/// snapshot it began (an earlier page said <c>reset</c> and <c>more</c>): it has no row older than the snapshot, so the
/// horizon does not apply to it, and the pages go on from <paramref name="Since"/>.
/// </summary>
public sealed record StateSyncParams(SharedPosition? Since = null, int? Limit = null, bool Snapshot = false);

/// <summary>
/// One row as the server holds it. <paramref name="Value"/> is the row's JSON, absent when the row is deleted
/// (<paramref name="Deleted"/>) or when it came as its <paramref name="Size"/> only (in bytes; 0 for a deleted row), in
/// which case state.get reads it.
/// </summary>
public sealed record SharedRow(string Key, long Rev, JsonElement? Value = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Deleted = false, int Size = 0)
{
    /// <summary>The value did not come with the row: read it with <see cref="ProtocolMethods.StateGet"/>.</summary>
    [JsonIgnore]
    public bool SizeOnly => !Deleted && Value is null;

    /// <summary>
    /// The protocol version that brought the row's category (<see cref="SharedCategory.Since"/>), as the server filed
    /// it. The server's alone, never on the wire: its dispatcher gives a connection only the rows its negotiated
    /// version knows.
    /// </summary>
    [JsonIgnore]
    public int Since { get; init; }
}

/// <summary>
/// A page of changes. <paramref name="Rev"/> is the position the client holds once it has applied the page: every
/// commit up to it is whole in what it has read (a page never splits a commit). <paramref name="Reset"/>: the rows are
/// a snapshot of the live rows, and the client replaces what it held from this server with them.
/// <paramref name="More"/>: ask again from <paramref name="Rev"/>.
/// </summary>
public sealed record StateSyncResult(string Epoch, long Rev, bool Reset, IReadOnlyList<SharedRow> Rows, bool More);

public sealed record StateGetParams(IReadOnlyList<string> Keys);

/// <summary>The rows asked for that the server holds, deleted ones included; a value past the answer's budget comes as
/// its size only, to ask for again.</summary>
public sealed record StateGetResult(IReadOnlyList<SharedRow> Rows);

/// <summary>
/// One write: <paramref name="Value"/> is the row's new JSON, or absent (or null) to delete it.
/// <paramref name="IfRev"/> makes it conditional: it is written only while the row's rev is that one (0: only while
/// there is no live row); left out, the last writer in the server's order wins. <paramref name="If"/> narrows an
/// <paramref name="IfRev"/> of 0 (protocol <see cref="ProtocolVersion.NeverHeld"/>): with
/// <see cref="SharedWriteCondition.NeverHeld"/> the write holds only where the server keeps no row for the key, live or
/// deleted, so a value carried from before the rows loses to a delete made since. With any other
/// <paramref name="IfRev"/> the put is refused. An older server ignores it and judges the <paramref name="IfRev"/> of 0
/// alone.
/// </summary>
public sealed record SharedWrite(string Key, JsonElement? Value = null, long? IfRev = null, SharedWriteCondition? If = null);

/// <summary>What narrows a create-only write (<see cref="SharedWrite.If"/>). <c>neverHeld</c>: the server keeps no row
/// for the key, not even a delete's.</summary>
public enum SharedWriteCondition { NeverHeld }

/// <summary>
/// <paramref name="ClientOpId"/> names this batch of writes, made and kept by the client when it queued them: a repeat
/// is answered with the first answer and writes nothing again, and the same id with other writes is refused.
/// <paramref name="Epoch"/> is the space the <see cref="SharedWrite.IfRev"/> values were read in: revs are numbered
/// again in a space made anew (<c>--reset-space</c>, or a restore), so a rev from another one can match a different row,
/// and when it is not the space's own every write with an <c>IfRev</c> above 0 answers <c>conflict</c> and keeps nothing.
/// A create-only write (<c>IfRev</c> 0, with or without <see cref="SharedWrite.If"/>) names no rev and is judged in the
/// space it reaches, so one queued before the space was made anew is still written where that space has no row. Left
/// out (an older client), the revs are taken as the space's own; an older server ignores it.
/// </summary>
public sealed record StatePutParams(string ClientOpId, IReadOnlyList<SharedWrite> Writes, string? Epoch = null);

/// <summary>
/// What became of one write. <c>written</c>: in the commit. <c>conflict</c>: its <c>ifRev</c> did not hold, and
/// <c>current</c> is the row now. <c>refused</c>: the server does not keep this key (not a shared category at the
/// caller's version, or not under the profile the server files keys under), or the value is larger than a row may be
/// (<see cref="SharedLimits.ValueBytes"/>). Nothing was stored for it, and sending it again changes nothing.
/// </summary>
public enum SharedWriteStatus { Written, Conflict, Refused }

/// <summary><paramref name="Rev"/> is the row's rev after the call: the commit's for a written row, the row's own
/// otherwise (0 when there is none).</summary>
public sealed record SharedWriteResult(string Key, SharedWriteStatus Status, long Rev, SharedRow? Current = null);

/// <summary><paramref name="Rev"/> is the commit's rev when anything was written, otherwise the server's
/// latest.</summary>
public sealed record StatePutResult(long Rev, IReadOnlyList<SharedWriteResult> Results);

/// <summary>
/// The payload of a <c>shared</c> event: one commit (<paramref name="Rev"/>) in the space <paramref name="Epoch"/>,
/// with every row it wrote. A value over <see cref="SharedLimits.InlineBytes"/>, or past
/// <see cref="SharedLimits.EventBytes"/> in one event, comes as its size only.
/// </summary>
public sealed record SharedChange(string Epoch, long Rev, IReadOnlyList<SharedRow> Rows);

/// <summary>
/// The shared state as the dispatcher serves it (<c>state.*</c>): the server's store, or a client's proxy to it.
/// <c>protocol</c> is the version the caller speaks: the server reads and writes only the categories that version
/// knows. The dispatcher passes its connection's negotiated version; a proxy ignores it (the server knows its
/// connection's).
/// </summary>
public interface ISharedState
{
    Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default);
    Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default);
    Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default);
}

/// <summary>The sizes the server holds the shared state to. Each keeps a frame well under the transports' 4
/// MiB.</summary>
public static class SharedLimits
{
    /// <summary>A value larger than this is refused. The largest shared row, the quick replies, is at most about 400
    /// KB.</summary>
    public const int ValueBytes = 1024 * 1024;
    /// <summary>A value larger than this travels by its size and is read with state.get.</summary>
    public const int InlineBytes = 64 * 1024;
    public const int PageRows = 500;
    public const int PageBytes = 2 * 1024 * 1024;
    /// <summary>The inline values one <c>shared</c> event carries; the rest of its rows come by size.</summary>
    public const int EventBytes = 1024 * 1024;
    /// <summary>Writes in one state.put. Below <see cref="PageRows"/>, so one commit always fits in a page of
    /// state.sync.</summary>
    public const int PutWrites = 64;
    public const int GetKeys = 256;
    public const int KeyLength = 256;
}

/// <summary>Rows as a peer of another version names them: below 35 a refused send's key says
/// <see cref="SharedCategories.RefusedBefore"/> (<see cref="SharedCategories.ToWire(string, int)"/>).</summary>
public static class SharedWire
{
    /// <summary>Rows as a peer of <paramref name="protocol"/> names them; the same list when none changes.</summary>
    public static IReadOnlyList<SharedRow> ToWire(IReadOnlyList<SharedRow> rows, int protocol) => Renamed(rows, key => SharedCategories.ToWire(key, protocol));

    /// <summary>Rows a peer of <paramref name="protocol"/> named, as this build files them; the same list when none
    /// changes.</summary>
    public static IReadOnlyList<SharedRow> FromWire(IReadOnlyList<SharedRow> rows, int protocol) => Renamed(rows, key => SharedCategories.FromWire(key, protocol));

    private static IReadOnlyList<SharedRow> Renamed(IReadOnlyList<SharedRow> rows, Func<string, string> rename) =>
        rows.Any(row => row?.Key is { } key && !ReferenceEquals(rename(key), key))
            ? [.. rows.Select(row => row?.Key is { } key && rename(key) is var now && !ReferenceEquals(now, key) ? row with { Key = now } : row!)] : rows;
}
