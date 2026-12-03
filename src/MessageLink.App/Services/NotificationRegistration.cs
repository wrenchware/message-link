using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace MessageLink.App.Services;

// What the Windows App SDK writes when this app (not packaged, no identity of its own) registers for notifications, read
// here and, once, carried over to the program's new name. Seen in the registry for an installed copy and named in
// the runtime's own strings (Microsoft.WindowsAppRuntime.dll 2.3.9):
//   HKCU\Software\Classes\AppUserModelId\<exe path, '\' as '.'>   NotificationGUID = {id}       the program's identity
//   HKCU\Software\Classes\AppUserModelId\{id}                     DisplayName, IconUri, CustomActivator = {clsid}
//   HKCU\Software\Classes\CLSID\{clsid}\LocalServer32             (default) = "<exe path>" ----AppNotificationActivated:
// Windows keeps the app's notification settings, its entry in Settings and any reminders it holds (scheduled toasts) under
// {id}. The first key is found by the program's path, so a rename of the program (Messages.exe, its earlier name, to
// MessageLink.exe) would make a second identity: a second entry in Settings, the first one's activator naming a program the upgrade deleted,
// and the reminders scheduled under it out of the app's reach. Instead the new name is given the earlier identity before
// its first registration, and the Windows App SDK registers that same {id}. It keeps the same activator too: it reads
// CustomActivator back rather than making a new one (one activator after many launches of the installed copy), and points
// LocalServer32 at the running program each time it registers; it is pointed here as well, before that.
[SupportedOSPlatform("windows")]
internal static class NotificationRegistration
{
    internal const string IdentityRoot = @"Software\Classes\AppUserModelId\";
    internal const string ClassRoot = @"Software\Classes\CLSID\";
    // The program's name before Message Link, in the same folder as the program now.
    internal const string EarlierFileName = "Messages.exe";

    public static string MappingKey(string exe) => IdentityRoot + exe.Replace('\\', '.');

    // The identity the Windows App SDK generated for this program path, when there is one and it names a registration.
    public static string? AppIdFor(RegistryKey root, string exe)
    {
        using var mapping = root.OpenSubKey(MappingKey(exe));
        return mapping?.GetValue("NotificationGUID") is string id && IsGuid(id) ? id : null;
    }

    // Before the Windows App SDK registers this program for the first time. Only keys found from the earlier name in this
    // program's own folder are touched, and only once that program is gone (an upgrade deletes it): a copy of it still
    // there is another program, with an identity of its own.
    //   adopted       this program now has the earlier identity, and the earlier name's key is gone
    //   old_removed   both names had registered on their own; the earlier one's identity and activator are removed
    //   earlier_exists, none, failed (error says why; the next launch tries again)
    public static string AdoptEarlierName(RegistryKey root, string exe, out string? error, Func<string, bool>? exists = null)
    {
        error = null;
        exists ??= File.Exists;
        if (!Path.IsPathFullyQualified(exe) || Path.GetDirectoryName(exe) is not { } folder) return "none";
        var earlier = Path.Combine(folder, EarlierFileName);
        if (string.Equals(earlier, exe, StringComparison.OrdinalIgnoreCase)) return "none";
        try
        {
            if (AppIdFor(root, earlier) is not { } id) return "none";
            if (exists(earlier)) return "earlier_exists";
            var own = AppIdFor(root, exe);
            if (own is null)
            {
                using (var mapping = root.CreateSubKey(MappingKey(exe), writable: true))
                    mapping.SetValue("NotificationGUID", id, RegistryValueKind.String);
                PointActivator(root, id, earlier, exe);
            }
            else if (!string.Equals(own, id, StringComparison.OrdinalIgnoreCase))
            {
                RemoveIdentity(root, id, earlier);
                root.DeleteSubKeyTree(MappingKey(earlier), throwOnMissingSubKey: false);
                return "old_removed";
            }
            // Also where an earlier launch adopted it but could not remove this key.
            root.DeleteSubKeyTree(MappingKey(earlier), throwOnMissingSubKey: false);
            return "adopted";
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException)
        {
            error = e.GetType().Name;
            return "failed";
        }
    }


    // This program and its earlier name in the same folder.
    internal static IEnumerable<string> Programs(string exe)
    {
        yield return exe;
        if (Path.IsPathFullyQualified(exe) && Path.GetDirectoryName(exe) is { } folder &&
            Path.Combine(folder, EarlierFileName) is var earlier && !string.Equals(earlier, exe, StringComparison.OrdinalIgnoreCase))
            yield return earlier;
    }

    // The activator's command, when it starts the program named from, then starts to with the same argument.
    private static void PointActivator(RegistryKey root, string id, string from, string to)
    {
        if (Activator(root, id) is not { } clsid) return;
        using var server = root.OpenSubKey(ClassRoot + clsid + @"\LocalServer32", writable: true);
        if (server?.GetValue(null) is not string command || !Starts(command, from)) return;
        server.SetValue(null, $"\"{to}\"" + ArgumentsOf(command), RegistryValueKind.String);
    }

    // The identity's key, and its activator when the activator starts this program. An activator that starts anything
    // else is not this program's, and then nothing of the identity is touched.
    private static void RemoveIdentity(RegistryKey root, string id, string exe)
    {
        if (Activator(root, id) is { } clsid)
        {
            using (var server = root.OpenSubKey(ClassRoot + clsid + @"\LocalServer32"))
                if (server?.GetValue(null) is string command && !Starts(command, exe)) return;
            root.DeleteSubKeyTree(ClassRoot + clsid, throwOnMissingSubKey: false);
        }
        root.DeleteSubKeyTree(IdentityRoot + id, throwOnMissingSubKey: false);
    }

    private static string? Activator(RegistryKey root, string id)
    {
        using var identity = root.OpenSubKey(IdentityRoot + id);
        return identity?.GetValue("CustomActivator") is string clsid && IsGuid(clsid) ? clsid : null;
    }

    private static bool HasKey(RegistryKey root, string path)
    {
        using var key = root.OpenSubKey(path);
        return key is not null;
    }

    private static bool Starts(string command, string exe) =>
        string.Equals(ExeOf(command), exe, StringComparison.OrdinalIgnoreCase);

    // StringFromCLSID's form, {xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx}: anything else is not a key this reads or deletes.
    private static bool IsGuid(string value) => Guid.TryParseExact(value, "B", out _);

    // What follows the program in a command, exactly as written (with its leading space), so a rename keeps it.
    internal static string ArgumentsOf(string command)
    {
        var text = command.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 0 ? text[(end + 1)..] : "";
        }
        var space = text.IndexOf(' ');
        return space < 0 ? "" : text[space..];
    }

    // The program a command starts: the quoted first token, or everything up to the first space.
    internal static string ExeOf(string command)
    {
        var text = command.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 0 ? text[1..end] : text[1..];
        }
        var space = text.IndexOf(' ');
        return space < 0 ? text : text[..space];
    }
}
