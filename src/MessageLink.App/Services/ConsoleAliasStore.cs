using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;

namespace MessageLink.App.Services;

/// <summary>
/// The chat console's saved aliases (/alias), name to command line. One file, protected for this Windows user: an alias
/// such as "/w Mom" holds a contact's name, so unlike the console's theme it is not written in the clear.
/// </summary>
/// <remarks>
/// Read once, the first time it is asked for, and kept in memory; a save replaces the file whole (written beside it and
/// renamed over it). A file this Windows user cannot read loads as no aliases and is left as it is until the next save,
/// so a profile restored from elsewhere loses nothing by being opened. Anything outside the limits is dropped on load.
/// </remarks>
internal sealed partial class ConsoleAliasStore(IStateProtector protector, string path)
{
    public const int MaxAliases = 100, MaxNameLength = 32, MaxValueLength = 500;
    public static string DefaultPath => AppPaths.Combine("console-aliases.bin");
    public ConsoleAliasStore(IStateProtector protector) : this(protector, DefaultPath) { }

    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();
    private readonly SemaphoreSlim gate = new(1, 1);
    private Task? loading;
    private volatile IReadOnlyDictionary<string, string> current = None;

    /// <summary>What is saved, as last loaded or saved; empty until the first load finishes.</summary>
    public IReadOnlyDictionary<string, string> Current => current;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex NamePattern();

    public static bool IsValidName(string? name) => name is not null && NamePattern().IsMatch(name);

    /// <summary>Loads the file the first time; later calls return the same load.</summary>
    public Task LoadAsync() => loading ??= Task.Run(LoadOnceAsync);

    private async Task LoadOnceAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (!File.Exists(path)) { AppLog.Write("console aliases loaded count=0 outcome=none"); return; }
            byte[] plain;
            try { plain = await protector.UnprotectAsync(await File.ReadAllBytesAsync(path)); }
            catch (Exception failure)
            {
                AppLog.Write($"console aliases loaded count=0 outcome=unreadable error={failure.GetType().Name}");
                return;
            }
            try
            {
                var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(plain);
                var clean = Clean(saved, out var dropped);
                current = clean;
                AppLog.Write($"console aliases loaded count={clean.Count} dropped={dropped} outcome=ok");
            }
            catch (JsonException) { AppLog.Write("console aliases loaded count=0 outcome=invalid"); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { gate.Release(); }
    }

    /// <summary>Replaces what is saved. Entries outside the limits are dropped, as a load would drop them.</summary>
    public async Task SaveAsync(IReadOnlyDictionary<string, string> aliases)
    {
        // A save before the first load finished would otherwise be overwritten by it.
        await LoadAsync();
        var clean = Clean(aliases, out var dropped);
        await gate.WaitAsync();
        try
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(clean);
            try
            {
                var sealedBytes = await protector.ProtectAsync(plain);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporary, sealedBytes);
                    File.Move(temporary, path, true);
                }
                finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
            }
            catch (Exception failure)
            {
                AppLog.Write($"console aliases saved count={clean.Count} outcome=failed error={failure.GetType().Name}");
                throw;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
            current = clean;
            AppLog.Write($"console aliases saved count={clean.Count} dropped={dropped} outcome=ok");
        }
        finally { gate.Release(); }
    }

    // At most MaxAliases, each a valid name (case-insensitively unique; the first wins) and a non-empty command line no
    // longer than MaxValueLength.
    private static Dictionary<string, string> Clean(IEnumerable<KeyValuePair<string, string>>? aliases, out int dropped)
    {
        var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        dropped = 0;
        foreach (var (name, value) in aliases ?? [])
        {
            if (clean.Count >= MaxAliases || !IsValidName(name) || string.IsNullOrWhiteSpace(value) || value.Length > MaxValueLength ||
                !clean.TryAdd(name, value))
                dropped++;
        }
        return clean;
    }
}
