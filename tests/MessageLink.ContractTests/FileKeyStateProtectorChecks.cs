using System.Security.Cryptography;
using MessageLink.App.Services;

// The server's IStateProtector: AES-256-GCM under a key file. What it seals must open only with that key, and anything
// altered, truncated, foreign or sealed by the Messenger helper's Linux format must be refused rather than read.
internal static class FileKeyStateProtectorChecks
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-file-key-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { await RunCoreAsync(root); }
        finally { Directory.Delete(root, true); }
    }

    private static async Task RunCoreAsync(string root)
    {
        var keyPath = WriteKey(root, "a.key", RandomNumberGenerator.GetBytes(32));
        var protector = new FileKeyStateProtector(keyPath);
        foreach (var plain in new[] { Array.Empty<byte>(), "synthetic text"u8.ToArray(), RandomNumberGenerator.GetBytes(70_000) })
        {
            var first = await protector.ProtectAsync(plain);
            var second = await protector.ProtectAsync(plain);
            Check(first.Length == 4 + 12 + 16 + plain.Length && first.AsSpan(0, 4).SequenceEqual(new byte[] { (byte)'M', (byte)'S', (byte)'K', 1 }));
            Check(!first.AsSpan(4, 12).SequenceEqual(second.AsSpan(4, 12)));
            Check(plain.Length == 0 || !first.AsSpan(32).SequenceEqual(second.AsSpan(32)));
            Check((await protector.UnprotectAsync(first)).AsSpan().SequenceEqual(plain));
            Check((await new FileKeyStateProtector(keyPath).UnprotectAsync(second)).AsSpan().SequenceEqual(plain));
        }
        Console.WriteLine("PASS File key protector round-trips, uses a fresh nonce and reopens with a new instance");

        var sealedValue = await protector.ProtectAsync("synthetic text"u8.ToArray());
        for (var index = 4; index < sealedValue.Length; index++)
        {
            if (index > 4 + 12 + 16 + 2 && index % 3 != 0) continue;
            var copy = (byte[])sealedValue.Clone();
            copy[index] ^= 1;
            await Throws<CryptographicException>(() => protector.UnprotectAsync(copy));
        }
        await Throws<InvalidDataException>(() => protector.UnprotectAsync(sealedValue[..(4 + 12 + 15)]));
        await Throws<CryptographicException>(() => protector.UnprotectAsync(sealedValue[..^1]));
        await Throws<CryptographicException>(() => protector.UnprotectAsync([.. sealedValue, 0]));
        Console.WriteLine("PASS File key protector refuses an altered nonce, tag or ciphertext and a truncated or extended value");

        var other = new FileKeyStateProtector(WriteKey(root, "b.key", RandomNumberGenerator.GetBytes(32)));
        await Throws<CryptographicException>(() => other.UnprotectAsync(sealedValue));
        foreach (var prefix in new[] { new byte[] { (byte)'M', (byte)'S', (byte)'K', 2 }, [(byte)'M', (byte)'S', (byte)'P', 2], [(byte)'N', (byte)'B', (byte)'P', 1], [0, 0, 0, 0] })
        {
            var wrong = (byte[])sealedValue.Clone();
            prefix.CopyTo(wrong, 0);
            await Throws<InvalidDataException>(() => protector.UnprotectAsync(wrong));
        }
        await Throws<InvalidDataException>(() => protector.UnprotectAsync([]));
        // The failure names neither key nor data.
        try { await other.UnprotectAsync(sealedValue); }
        catch (CryptographicException ex) { Check(ex.InnerException is null && !ex.Message.Contains("synthetic")); }
        Console.WriteLine("PASS File key protector refuses another key, a foreign or other-version prefix and an empty value");

        Throws<ArgumentException>(() => new FileKeyStateProtector(" "));
        Throws<FileNotFoundException>(() => new FileKeyStateProtector(Path.Combine(root, "missing.key")));
        foreach (var size in new[] { 0, 16, 31, 33, 64 })
            Throws<InvalidDataException>(() => new FileKeyStateProtector(WriteKey(root, $"size{size}.key", new byte[size])));
        Console.WriteLine("PASS File key protector needs a key file of exactly 32 bytes and says so at construction");

        if (OperatingSystem.IsWindows())
            Console.WriteLine("PASS File key protector key-file permissions (Unix modes) are checked off Windows only, skipped here");
        else
        {
            var shared = WriteKey(root, "shared.key", RandomNumberGenerator.GetBytes(32));
            File.SetUnixFileMode(shared, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var owned = new FileKeyStateProtector(shared);
            var value = await owned.ProtectAsync("synthetic text"u8.ToArray());
            foreach (var mode in new[] { UnixFileMode.GroupRead, UnixFileMode.OtherRead, UnixFileMode.GroupWrite, UnixFileMode.OtherExecute })
            {
                File.SetUnixFileMode(shared, UnixFileMode.UserRead | UnixFileMode.UserWrite | mode);
                Throws<InvalidDataException>(() => new FileKeyStateProtector(shared));
                // Loosened after construction: the next use refuses, it does not carry on with a shared key.
                await Throws<InvalidDataException>(() => owned.ProtectAsync([1]));
                await Throws<InvalidDataException>(() => owned.UnprotectAsync(value));
            }
            File.SetUnixFileMode(shared, UnixFileMode.UserRead);
            Check((await new FileKeyStateProtector(shared).UnprotectAsync(value)).AsSpan().SequenceEqual("synthetic text"u8));
            Console.WriteLine("PASS File key protector refuses a key file readable by group or other, also after construction");
        }
    }

    private static string WriteKey(string root, string name, byte[] key)
    {
        var path = Path.Combine(root, name);
        File.WriteAllBytes(path, key);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    private static async Task Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"File key protector assertion failed at line {line}");
    }
}
