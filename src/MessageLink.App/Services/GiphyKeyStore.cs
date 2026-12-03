using MessageLink.Core.Services;
using MessageLink.WindowsPlatform;
using Windows.Security.Credentials;

namespace MessageLink.App.Services;

// The GIF key, in the data folder, sealed to the Windows user like the app's other secrets: uninstalling the Store package removes it with the
// folder, where a Credential Manager entry would outlive the app. A key found in the vault is moved once: written to the file, then removed from the
// vault, under both names it may have there. A failed move leaves the vault's key where it was, still read, and moved by a later run.
internal static class GiphyKeyStore
{
    public const string FileName = "giphy-key.protected";
    private static string KeyPath => AppPaths.Combine(FileName);

    // The names a key may have in Credential Manager. Credential Manager belongs to the Windows user, not to a data folder, so a development copy has a key of its own.
    private const string Resource = "Message Link.Giphy";
    private static readonly string[] EarlierResources = ["Messages.Giphy"];
    private static IEnumerable<string> VaultNames => new[] { Resource }.Concat(EarlierResources).Select(resource => AppPaths.IsIsolated ? resource + ".Test" : resource);
    private const string User = "api-key";
    private const int NotFound = unchecked((int)0x80070490);
    private static readonly IStateProtector Protector = new WindowsStateProtector();
    private static int moved;
    // Whether a key is saved, as last learned here: -1 not yet known, 0 no, 1 yes. Save and Forget set it, so the composer's
    // GIF tab follows Settings at its next opening without looking again.
    private static int saved = -1;

    public static string? Read()
    {
        MoveFromVault();
        return ReadFile() ?? VaultNames.Select(ReadVault).FirstOrDefault(key => key is not null);
    }

    // Settings only needs to know whether a key is saved: the file's being there, without unsealing it. Save never stores an empty key.
    public static bool Exists()
    {
        MoveFromVault();
        var found = File.Exists(KeyPath) || VaultNames.Any(Listed);
        Volatile.Write(ref saved, found ? 1 : 0);
        return found;
    }

    // For the composer's GIF tab, which searches only with a key saved and otherwise points to Settings. Looks once; a key that cannot be
    // looked for counts as none, as an unknown capability is unavailable, and is looked for again next time.
    public static bool IsSaved
    {
        get
        {
            var known = Volatile.Read(ref saved);
            if (known >= 0) return known == 1;
            try { return Exists(); }
            catch (Exception) { return false; }
        }
    }

    public static void Save(string key)
    {
        MoveFromVault();
        WriteFile(key);
        Volatile.Write(ref saved, 1);
    }

    public static void Forget()
    {
        // Both places go, so there is nothing left to move.
        Interlocked.Exchange(ref moved, 1);
        try { File.Delete(KeyPath); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        RemoveFromVault();
        Volatile.Write(ref saved, 0);
    }

    private static string? ReadFile()
    {
        try
        {
            if (!File.Exists(KeyPath)) return null;
            var sealedKey = File.ReadAllBytes(KeyPath);
            // On the pool: the protector is asynchronous, and a caller on the interface thread must not wait on a continuation that needs it.
            var key = System.Text.Encoding.UTF8.GetString(Task.Run(() => Protector.UnprotectAsync(sealedKey)).GetAwaiter().GetResult());
            return key.Length > 0 ? key : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static void WriteFile(string key)
    {
        var sealedKey = Task.Run(() => Protector.ProtectAsync(System.Text.Encoding.UTF8.GetBytes(key))).GetAwaiter().GetResult();
        Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!);
        var temporary = KeyPath + ".tmp";
        File.WriteAllBytes(temporary, sealedKey);
        File.Move(temporary, KeyPath, overwrite: true);
    }

    private static string? ReadVault(string resource)
    {
        try { var credential = new PasswordVault().Retrieve(resource, User); credential.RetrievePassword(); return credential.Password is { Length: > 0 } key ? key : null; }
        catch (Exception ex) when (ex.HResult == NotFound) { return null; }
    }

    private static bool Listed(string resource)
    {
        try { return new PasswordVault().FindAllByResource(resource).Count > 0; }
        catch (Exception ex) when (ex.HResult == NotFound) { return false; }
    }

    private static void RemoveFromVault()
    {
        foreach (var resource in VaultNames)
        {
            try { var vault = new PasswordVault(); vault.Remove(vault.Retrieve(resource, User)); }
            catch (Exception ex) when (ex.HResult == NotFound) { }
        }
    }

    // Once per run: at launch, off the interface thread (App), so a key nobody looks at this run is still moved before an uninstall could leave it in the
    // vault; and before any other use. A key the file holds and can give back wins, and the vault's are only removed; a file that cannot be read is replaced
    // by the vault's key. The vault is emptied only once the file holds the key.
    internal static void MoveFromVault()
    {
        if (Interlocked.Exchange(ref moved, 1) == 1) return;
        try
        {
            var vaulted = VaultNames.Where(Listed).ToList();
            if (vaulted.Count == 0) return;
            var kept = ReadFile() is not null;
            if (!kept)
            {
                if (vaulted.Select(ReadVault).FirstOrDefault(key => key is not null) is not { } key) return;
                WriteFile(key);
            }
            RemoveFromVault();
            AppLog.Write($"gif key moved to=file outcome={(kept ? "vault_removed" : "moved")}");
        }
        catch (Exception ex) { AppLog.Write($"gif key moved to=file outcome=failed error={ex.GetType().Name}"); }
    }
}
