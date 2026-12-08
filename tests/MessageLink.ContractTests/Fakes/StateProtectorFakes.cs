using System.Security.Cryptography;
using MessageLink.Core.Services;

// The state protectors the suites share, one per way of sealing. None seals anything for real. A protector that scripts a
// failure, a pause or a count for one suite stays in that suite.

/// <summary>Seals by XOR behind a marker byte, and refuses bytes it did not seal, as a protector bound to another user
/// does.</summary>
internal sealed class XorProtector : IStateProtector
{
    public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).Prepend((byte)0xEE).ToArray());
    public Task<byte[]> UnprotectAsync(byte[] value) =>
        value is not [0xEE, ..] ? throw new CryptographicException("Not sealed here.") : Task.FromResult(value[1..].Select(b => (byte)(b ^ 0x5A)).ToArray());
}

/// <summary>Seals by XOR alone: the same length out as in (a size budget's arithmetic relies on it), every byte
/// changed, and anything it is handed unseals to something.</summary>
internal sealed class UnmarkedXorProtector : IStateProtector
{
    public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
}

/// <summary>Seals nothing: the same bytes out, as a copy, as a real protector hands back (the snooze and photo stores
/// clear the bytes they were given once sealed).</summary>
internal sealed class CopyingProtector : IStateProtector
{
    public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
    public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
}

/// <summary>Seals with AES-GCM under a key of its own, so only this instance unseals what it sealed and a tampered byte
/// is refused.</summary>
internal sealed class AesProtector : IStateProtector
{
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    public Task<byte[]> ProtectAsync(byte[] value)
    {
        var output = new byte[value.Length + 28];
        RandomNumberGenerator.Fill(output.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(output.AsSpan(0, 12), value, output.AsSpan(28), output.AsSpan(12, 16));
        return Task.FromResult(output);
    }

    public Task<byte[]> UnprotectAsync(byte[] value)
    {
        var output = new byte[value.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), output);
        return Task.FromResult(output);
    }
}

/// <summary>Seals as <paramref name="inner"/> does, running Hold on what it has just unsealed before handing it back: a
/// check's moment inside a read of something saved.</summary>
internal sealed class HoldingProtector(IStateProtector inner) : IStateProtector
{
    public Func<byte[], Task>? Hold { get; set; }
    public Task<byte[]> ProtectAsync(byte[] value) => inner.ProtectAsync(value);
    public async Task<byte[]> UnprotectAsync(byte[] value)
    {
        var plain = await inner.UnprotectAsync(value);
        if (Hold is { } hold) await hold(plain);
        return plain;
    }
}
