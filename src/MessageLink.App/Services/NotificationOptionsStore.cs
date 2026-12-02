using System.Text.Json;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// notification-options.json beside notifications-enabled.txt: service names or hashed Voice keys, sound words and the
// detail word (NotificationOptions.ToJson), never a number or an account id. Written beside itself and renamed over, like
// AppPreferences, so a crash mid-write leaves the whole old file or the whole new one.
public sealed class NotificationOptionsStore(string path)
{
    public static string DefaultPath => AppPaths.Combine("notification-options.json");

    // Defaults when there is no file. A file that cannot be read or understood also loads as the defaults, and says so.
    public NotificationOptions Load()
    {
        try
        {
            if (!File.Exists(path)) return NotificationOptions.Default;
            return NotificationOptions.FromJson(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Write($"notification options load failed error={e.GetType().Name}");
            return NotificationOptions.Default;
        }
    }

    public bool Save(NotificationOptions options)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, options.ToJson());
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"notification options save failed error={e.GetType().Name}");
            return false;
        }
        finally { try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
