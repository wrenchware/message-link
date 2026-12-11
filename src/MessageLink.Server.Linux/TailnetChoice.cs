using System.Text.Json;

namespace MessageLink.Server.Linux;

/// <summary>
/// The Linux server's Tailscale choice from its page, in <c>&lt;data&gt;/Server/tailnet.json</c>. Once the page's
/// switch has been used it wins over <c>MESSAGES_TAILNET</c>, which then only sets the first start: Unraid never
/// rewrites a template value after install, so the page's choice has to be the one that counts. A file that is not
/// there or cannot be read is no choice; nothing here is secret. Not in a backup, as the Windows server's
/// <c>network.json</c> is not.
/// </summary>
internal static class TailnetChoice
{
    public const string FileName = "tailnet.json";
    private sealed record Stored(bool? On);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static string PathOf(string root) => Path.Combine(root, "Server", FileName);

    /// <summary>Whether the door runs at this start: the page's kept choice, or <paramref name="given"/>
    /// (<c>MESSAGES_TAILNET=1</c>) before the page was used.</summary>
    public static bool At(string root, bool given)
    {
        try
        {
            var path = PathOf(root);
            if (File.Exists(path) && new FileInfo(path).Length <= 4096 && JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(path), Json)?.On is { } on) return on;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException) { }
        return given;
    }

    /// <summary>Keeps the page's choice for every later start, written whole.</summary>
    public static void Save(string root, bool on)
    {
        var path = PathOf(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new Stored(on), Json));
        File.Move(temporary, path, overwrite: true);
    }
}
