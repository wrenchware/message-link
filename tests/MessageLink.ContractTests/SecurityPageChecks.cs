// The website's Security details page (https://wrenchware.github.io/message-link/security/details/, from
// website/security/details/index.html) cites these values as the code has them. A wrong number on a security page costs
// more trust than a missing one, so a change to any of them fails here: change the page in the same session, then the
// value below. Read as source text; nothing runs.
internal static class SecurityPageChecks
{
    private static readonly (string[] File, string Text, string Cited)[] Cited =
    [
        (["src", "MessageLink.Server.Network", "PairingCodes.cs"], "public const string Alphabet = \"23456789ABCDEFGHJKMNPQRSTUVWXYZ\";", "pairing codes from 31 characters"),
        (["src", "MessageLink.Server.Network", "PairingCodes.cs"], "public const int Length = 10;", "pairing codes of 10 characters"),
        (["src", "MessageLink.Server.Network", "PairingCodes.cs"], "public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);", "pairing codes last 10 minutes"),
        (["src", "MessageLink.Server.Network", "TryPacing.cs"], "public const int FreeWrong = 3;", "3 free misses"),
        (["src", "MessageLink.Server.Network", "TryPacing.cs"], "public static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(5);", "waits up to 5 minutes"),
        (["src", "MessageLink.Server.Network", "ServerPage.cs"], "public const int MinimumPassword = 12;", "page password of 12 characters or more"),
        (["src", "MessageLink.Server.Network", "ServerPage.cs"], "public const int MaximumPasswordBytes = 128;", "page password up to 128 bytes"),
        (["src", "MessageLink.Server.Network", "ServerPage.cs"], "public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);", "a 7-day page session"),
        (["src", "MessageLink.Server.Network", "PasswordAgain.cs"], "public TimeSpan Grace { get; set; } = TimeSpan.FromMinutes(10);", "the password counts as typed for 10 minutes"),
        (["src", "MessageLink.Server.Network", "ServerPage.Setup.cs"], "public const int Rounds = 600_000;", "PBKDF2 with 600,000 rounds for the page password"),
        (["src", "MessageLink.Backends", "Services", "Backup", "BackupFile.cs"], "public static readonly Argon2idKdf Recommended = new(64 << 10, 3, 4);", "Argon2id at 64 MiB, 3 passes, 4 lanes for backups"),
        (["src", "MessageLink.Backends", "Services", "Backup", "BackupFile.cs"], "public const int Floor = 600_000,", "older backups with PBKDF2 at 600,000 iterations still open"),
        (["src", "MessageLink.Protocol", "ProtocolMethods.Backup.cs"], "public const int MinPassword = 12,", "a backup password of at least 12 characters"),
        (["src", "MessageLink.Backends", "Services", "Backup", "BackupFile.cs"], "public const int ChunkSize = 1 << 20;", "1 MiB backup chunks"),
        (["src", "MessageLink.Backends", "Services", "Backup", "BackupFile.cs"], "public const int SaltSize = 16;", "a 16-byte backup salt"),
        (["src", "MessageLink.Protocol", "ClientToken.cs"], "public const int Length = 32;", "32-byte device tokens"),
        (["src", "MessageLink.Protocol", "WebSocketFrameChannel.cs"], "public const int MaxMessageBytes = 4 * 1024 * 1024;", "4 MiB per WebSocket message"),
        (["src", "MessageLink.Server.Network", "NetworkServerOptions.cs"], "public int MaxPending { get; init; } = 8;", "8 connections in the door"),
        (["src", "MessageLink.Server.Network", "NetworkServerOptions.cs"], "public int MaxPendingPerAddress { get; init; } = 2;", "2 per address"),
        (["src", "MessageLink.Server.Network", "NetworkServerOptions.cs"], "public int MaxUpgradedConnections { get; init; } = 64;", "64 upgraded connections"),
        (["src", "MessageLink.Server.Network", "NetworkServerOptions.cs"], "public int MaxConnectionsPerDevice { get; init; } = 4;", "4 per device"),
        (["src", "MessageLink.Server.Network", "PushNotifier.cs"], "public const int PaddedSize = 1536;", "pushes padded to 1,536 bytes"),
        (["src", "MessageLink.Backends", "Services", "Instagram", "InstagramAskedReads.cs"], "public const int PerMinute = 60, PerHour = 600;", "Instagram reads devices ask for: 60 a minute, 600 an hour"),
        (["src", "MessageLink.Backends", "Services", "Hermes", "HermesClient.cs"], "internal const long MaxReplyBytes = 64L * 1024 * 1024;", "a Hermes reply capped at 64 MiB"),
        (["src", "MessageLink.Backends", "Services", "Hermes", "HermesClient.cs"], "internal const int MaxCommandLength = 64_000,", "a held command over 64,000 characters is cut"),
        (["src", "MessageLink.Backends", "Services", "Hermes", "HermesBackend.cs"], "MaxResponseContentBufferSize = 8 * 1024 * 1024", "Hermes answers buffered up to 8 MiB"),
        (["src", "MessageLink.Backends", "Services", "Hermes", "HermesBackend.cs"], "AllowAutoRedirect = false", "Hermes follows no redirects"),
        (["docker", "messages-server", "Dockerfile"], "ARG CHROME_SIGNER_FPRS=\"EB4C1BFD4F042F6DDDCCEC917721F63BD38B4796\"", "Chrome's apt key fingerprint"),
        (["docker", "messages-server", "systemd", "update.sh"], "signer='ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAICfG0/0uNDU1x5BHlik1LrWyFLf7QfSvHtsigUM9dXdu'", "the Linux package signing key"),
        (["SECURITY.md"], "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAICfG0/0uNDU1x5BHlik1LrWyFLf7QfSvHtsigUM9dXdu", "the signing key in the repository's SECURITY.md"),
    ];

    public static void Run()
    {
        var root = TestKit.AppSourceRoot();
        foreach (var (file, text, cited) in Cited)
        {
            var path = Path.Combine([root, .. file]);
            Check(File.Exists(path) && File.ReadAllText(path).Contains(text, StringComparison.Ordinal),
                $"{string.Join('/', file)} no longer has what the Security details page cites ({cited}); change the page, then this check");
        }
        Console.WriteLine($"PASS The {Cited.Length} values the website's Security details page cites are still the code's");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"at SecurityPageChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
