using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>The folders a client kept its chat preferences (<c>ChatPreferences-v1</c>) and names
/// (<c>ContactNames-v1</c>) in as files, before its server's rows held them.</summary>
internal sealed record PreferenceFolders(string Preferences, string Names);

/// <summary>
/// Moves a client's chat preference and name files into its replica once, then removes them: from then on the rows are
/// the only place either is read. Run by the replica's worker before anything else it does
/// (<see cref="ReplicatedStateStore"/>), so no connection has settled and the last version heard is the one the last
/// run left.
/// </summary>
/// <remarks>
/// <para>Each file becomes the row its digest already names (<see cref="SharedCategories.ChatPreferenceKey"/>,
/// <see cref="SharedCategories.ContactName"/>), holding what the replica's stores read: a preference's own JSON, and a
/// name as a JSON string. An archive whose file has no moment of its own takes the file's time, which is what the file
/// showed, since a row has no time to fall back on. The files are named as their stores name them
/// (<see cref="LocalChatPreferenceStore.FileName"/>, <see cref="LocalContactNameStore.FileName"/>).</para>
/// <para>Only a replica that drew from the files carries them (<paramref name="carry"/>): one whose server, as last
/// heard, kept none of the preference rows (below protocol 3, or never heard), or one whose move is still under way
/// (<see cref="ReplicatedStateStore.FilesOwedAsync"/>). One that drew from the rows never showed the files, so they are
/// removed unread: carried, they would bring back a pin another device took off since. A file is carried
/// only where the server never held the row (<see cref="ReplicatedStateStore.WriteIfNeverHeldAsync"/>), and not where
/// the replica holds a row already, so a server's row for the same setting wins over the file, as does a setting
/// another device turned off since (a delete's row), and a move stopped half way carries nothing twice. The files go
/// only once their rows are on the disk, and the mark of the move goes after them. A file that cannot be parsed is what
/// it was before, off, and goes; one that cannot be opened now stays for the next start.</para>
/// <para>Logged once, by counts: <c>shared files moved preferences= names= carried= unreadable= left=</c>.</para>
/// </remarks>
internal static class PreferenceFiles
{
    public static async Task MoveAsync(ReplicatedStateStore replica, PreferenceFolders folders, IStateProtector protector, bool carry, Action<string>? log,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folders.Preferences) && !Directory.Exists(folders.Names)) return;
        var preferenceFiles = Files(folders.Preferences, LocalChatPreferenceStore.FileName);
        var nameFiles = Files(folders.Names, LocalContactNameStore.FileName);
        int carried = 0, unreadable = 0;
        var gone = new List<string>();
        if (carry)
        {
            // Marked before the first row, so a sync after a stop half way cannot turn the rest into files never shown.
            await replica.FilesOwedAsync(true, cancellationToken).ConfigureAwait(false);
            foreach (var path in preferenceFiles)
            {
                var match = LocalChatPreferenceStore.FileName.Match(Path.GetFileName(path));
                switch (await PreferenceAsync(path, cancellationToken).ConfigureAwait(false))
                {
                    case Read.Open: continue;
                    case Read.Parsed { Value: var value }:
                        if (await CarryAsync(replica, SharedCategories.ChatPreference.Prefix + match.Groups[1].Value + "." + match.Groups[2].Value, value, cancellationToken)
                            .ConfigureAwait(false)) carried++;
                        break;
                    default: unreadable++; break;
                }
                gone.Add(path);
            }
            foreach (var path in nameFiles)
            {
                switch (await NameAsync(path, protector, cancellationToken).ConfigureAwait(false))
                {
                    case Read.Open: continue;
                    case Read.Parsed { Value: var value }:
                        if (await CarryAsync(replica, SharedCategories.ContactName.Prefix + LocalContactNameStore.FileName.Match(Path.GetFileName(path)).Groups[1].Value, value,
                            cancellationToken).ConfigureAwait(false)) carried++;
                        break;
                    default: unreadable++; break;
                }
                gone.Add(path);
            }
            // The rows on the disk before any file goes.
            await replica.FilesOwedAsync(true, cancellationToken).ConfigureAwait(false);
        }
        else gone.AddRange([.. preferenceFiles, .. nameFiles]);
        foreach (var path in gone) Remove(path);
        var left = preferenceFiles.Length + nameFiles.Length - gone.Count(path => !File.Exists(path));
        if (carry && left == 0) await replica.FilesOwedAsync(false, cancellationToken).ConfigureAwait(false);
        // An empty folder goes too; one left holding anything else (a write a crash left half done) stays.
        foreach (var folder in new[] { folders.Preferences, folders.Names })
            try { if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        log?.Invoke($"shared files moved preferences={preferenceFiles.Length} names={nameFiles.Length} carried={carried} unreadable={unreadable} left={left}");
    }

    private static string[] Files(string folder, Regex pattern) =>
        Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder).Where(path => pattern.IsMatch(Path.GetFileName(path)))] : [];

    // A file read: its row's value, one that is not a setting or name (read as off, as the file stores read it), or one
    // that could not be opened now.
    private abstract record Read
    {
        public sealed record Parsed(byte[] Value) : Read;
        public sealed record Unreadable : Read;
        public sealed record Open : Read;
        public static readonly Read Later = new Open(), Off = new Unreadable();
    }

    private static async Task<bool> CarryAsync(ReplicatedStateStore replica, string key, byte[] value, CancellationToken cancellationToken)
    {
        if (await replica.ReadAsync(key, cancellationToken).ConfigureAwait(false) is not null) return false;
        await replica.WriteIfNeverHeldAsync(key, value, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // What LocalChatPreferenceStore read from the file, as the row the replica's stores read the same from.
    private static async Task<Read> PreferenceAsync(string path, CancellationToken cancellationToken)
    {
        byte[] bytes;
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (info.Length > LocalChatPreferenceStore.MaxFileBytes) return Read.Off;
            bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Read.Later; }
        try
        {
            var entry = JsonSerializer.Deserialize<LocalChatPreferenceStore.Entry>(bytes);
            var read = LocalChatPreferenceStore.Decode(entry, written: null);
            if (read.On && read.At is null && path.EndsWith("." + nameof(ChatSetting.Archived) + ".json", StringComparison.Ordinal))
                entry = entry! with { At = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds() };
            return new Read.Parsed(JsonSerializer.SerializeToUtf8Bytes(entry, LocalChatPreferenceStore.Writing));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return Read.Off; }
    }

    // As LocalContactNameStore read it: a name this Windows user cannot read is not a name.
    private static async Task<Read> NameAsync(string path, IStateProtector protector, CancellationToken cancellationToken)
    {
        byte[] sealedName;
        try { sealedName = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Read.Later; }
        byte[] plain;
        try { plain = await protector.UnprotectAsync(sealedName).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return Read.Off; }
        try
        {
            var name = Encoding.UTF8.GetString(plain);
            return name.Length is > 0 and <= LocalContactNameStore.MaxNameLength ? new Read.Parsed(SharedRows.Names.Encode(name)) : Read.Off;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // Left in place when it cannot be removed now: the next start finds it again, and its row (if carried) is held then.
    private static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
