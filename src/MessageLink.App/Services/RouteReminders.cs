using System.Text.Json;

namespace MessageLink.App.Services;

// The "Always use" reminders confirmed on this PC: Send's card for a pinned route says once per pin that the person wrote by another
// service. Kept on this device only, as one-way tags (RouteConfirmation.ReminderKey), in route-reminders.json at the data root:
// never synced and never in a backup. A file that cannot be read asks again, which is the safe way to be wrong.
internal static class RouteReminders
{
    // A pin is a deliberate act; a few hundred covers years of them, and the oldest asking once more costs one click.
    private const int Kept = 300;
    private static string FilePath => AppPaths.Combine("route-reminders.json");
    private static List<string>? seen;

    public static bool Seen(string key) => Load().Contains(key, StringComparer.Ordinal);

    public static void MarkSeen(string key)
    {
        var keys = Load();
        if (keys.Contains(key, StringComparer.Ordinal)) return;
        keys.Add(key);
        if (keys.Count > Kept) keys.RemoveRange(0, keys.Count - Kept);
        try
        {
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(keys));
            File.Move(temp, FilePath, true);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        { AppLog.Write($"route reminders save failed type={failure.GetType().Name}"); }
    }

    private static List<string> Load()
    {
        if (seen is not null) return seen;
        try { seen = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath)) ?? []; }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException) { seen = []; }
        return seen;
    }
}
