using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageLink.Server;

// The server's Web Push encryption (WebPushEncryption) against a reference opening written here from RFC 8291 and RFC
// 8188, and against the phone: the fixture holds a push the server sealed to a test key (a key made for this file and
// nothing else), which the phone's checks open with the phone's own code
// (android/app/src/test/.../push/PushCryptoTest.kt). MESSAGES_PUSH_FIXTURE_WRITE=1 seals a fresh one after a deliberate
// change.
internal static class PushCryptoChecks
{
    public static void Run()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "android-push.json");
        using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(path) && Environment.GetEnvironmentVariable("MESSAGES_PUSH_FIXTURE_WRITE") != "1")
        {
            using var file = JsonDocument.Parse(File.ReadAllText(path));
            phone.ImportPkcs8PrivateKey(Convert.FromBase64String(file.RootElement.GetProperty("phonePrivatePkcs8").GetString()!), out _);
        }
        var uaPublic = WebPushEncryption.Point(phone);
        var auth = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var words = Encoding.UTF8.GetBytes("""{"kind":"message","chatId":"google-direct:dad","title":"Dad","sender":"Dad","text":"Call me when you're out"}""");

        // Sealed and opened again, padded to one size whatever it says.
        var sealedOnce = WebPushEncryption.Encrypt(words, uaPublic, auth, 1536);
        Check(Open(sealedOnce, phone, uaPublic, auth).AsSpan().SequenceEqual(words), "sealed and opened");
        Check(sealedOnce.Length == 16 + 4 + 1 + 65 + 1536 + 16 && WebPushEncryption.Encrypt("x"u8, uaPublic, auth, 1536).Length == sealedOnce.Length, "one size");
        Check(!WebPushEncryption.Encrypt(words, uaPublic, auth, 1536).AsSpan().SequenceEqual(sealedOnce), "each push sealed under its own key and salt");
        var wrong = Enumerable.Repeat((byte)9, 16).ToArray();
        Check(Throws(() => Open(sealedOnce, phone, uaPublic, wrong)), "another secret opens nothing");
        Console.WriteLine("PASS Pushes are sealed to the phone's key and secret (RFC 8291), padded to one size, each under a key of its own, and open with nothing else");

        // RFC 8291 Appendix A, byte for byte: its sender key, salt, phone key and secret, one record with nothing after
        // the delimiter.
        static byte[] Unurl(string text) => Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - text.Length % 4) % 4));
        static ECParameters Key(byte[] point, byte[]? secret) => new()
        {
            Curve = ECCurve.NamedCurves.nistP256, D = secret, Q = new ECPoint { X = point[1..33], Y = point[33..65] },
        };
        var rfcPlain = "When I grow up, I want to be a watermelon"u8.ToArray();
        var rfcSender = Unurl("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        var rfcPhone = Unurl("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4");
        var rfcAuth = Unurl("BTBZMqHH6r4Tts7J_aSIgg");
        var rfcMessage = Unurl("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN");
        using (var sender = ECDiffieHellman.Create(Key(rfcSender, Unurl("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw"))))
            Check(WebPushEncryption.Encrypt(rfcPlain, rfcPhone, rfcAuth, rfcPlain.Length + 1, Unurl("DGv6ra1nlYgDCS1FRnbzlw"), sender).AsSpan().SequenceEqual(rfcMessage),
                "RFC 8291 Appendix A's message, byte for byte");
        using (var rfcUserAgent = ECDiffieHellman.Create(Key(rfcPhone, Unurl("q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94"))))
            Check(Open(rfcMessage, rfcUserAgent, rfcPhone, rfcAuth).AsSpan().SequenceEqual(rfcPlain), "the reference reading opens RFC 8291's message");
        Console.WriteLine("PASS The server's sealing gives RFC 8291 Appendix A's message byte for byte, and the reference reading opens it");

        if (!File.Exists(path) || Environment.GetEnvironmentVariable("MESSAGES_PUSH_FIXTURE_WRITE") == "1")
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                note = "A push sealed by the server's WebPushEncryption to a key made only for this check; the phone's checks open it with the phone's code.",
                phonePrivatePkcs8 = Convert.ToBase64String(phone.ExportPkcs8PrivateKey()),
                phonePublic = Convert.ToBase64String(uaPublic),
                auth = Convert.ToBase64String(auth),
                plaintext = Encoding.UTF8.GetString(words),
                sealedPush = Convert.ToBase64String(sealedOnce),
            }, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        var kept = Convert.FromBase64String(fixture.RootElement.GetProperty("sealedPush").GetString()!);
        Check(Encoding.UTF8.GetString(Open(kept, phone, uaPublic, auth)) == fixture.RootElement.GetProperty("plaintext").GetString(), "the fixture's push");
        Console.WriteLine("PASS The push in the phone's fixture opens with the reference reading of RFC 8291");
    }

    // RFC 8291 3.4 and RFC 8188 2, written out here apart from the server's code.
    internal static byte[] Open(byte[] message, ECDiffieHellman phone, byte[] uaPublic, byte[] auth)
    {
        var salt = message[..16];
        var recordSize = BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(16));
        int idLength = message[20];
        var asPublic = message[21..(21 + idLength)];
        var record = message[(21 + idLength)..];
        Check(record.Length <= recordSize, "one record");
        using var sender = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] },
        });
        var ecdh = phone.DeriveRawSecretAgreement(sender.PublicKey);
        var prkKey = HMACSHA256.HashData(auth, ecdh);
        var ikm = HMACSHA256.HashData(prkKey, (byte[])[.. "WebPush: info"u8, 0, .. uaPublic, .. asPublic, 1]);
        var prk = HMACSHA256.HashData(salt, ikm);
        var cek = HMACSHA256.HashData(prk, (byte[])[.. "Content-Encoding: aes128gcm"u8, 0, 1])[..16];
        var nonce = HMACSHA256.HashData(prk, (byte[])[.. "Content-Encoding: nonce"u8, 0, 1])[..12];
        var padded = new byte[record.Length - 16];
        using (var aes = new AesGcm(cek, 16)) aes.Decrypt(nonce, record[..^16], record[^16..], padded);
        var end = Array.FindLastIndex(padded, b => b != 0);
        Check(end >= 0 && padded[end] == 2, "the last record's delimiter");
        return padded[..end];
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (CryptographicException) { return true; }
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at PushCryptoChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
