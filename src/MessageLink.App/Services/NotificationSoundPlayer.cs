using System.Runtime.InteropServices;
using Microsoft.Windows.AppNotifications;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// Plays notification sounds in this process, for a preview and for the sounds a Windows notification can't name.
internal static class NotificationSoundPlayer
{
    private const uint Async = 0x1, NoDefault = 0x2, Alias = 0x10000, FileName = 0x20000, SystemVolume = 0x200000;
    private const int AcceptsNotifications = 5;
    // WNF_SHEL_QUIETHOURS_ACTIVE_PROFILE_CHANGED: 0 is Do Not Disturb off. Undocumented, and Windows has no documented way to
    // ask, so anything but a clean 0 counts as not known and the sound is left to Windows.
    private const ulong QuietHoursState = 0x0D83063EA3BF1C75;

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string name, nint module, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryWnfStateData(ref ulong name, nint type, nint scope, out uint changeStamp, out uint buffer, ref uint size);

    private const long MaximumBytes = 2 * 1024 * 1024;
    private static string Folder => AppPaths.Combine("NotificationSounds");

    private static string? FilePath(NotificationSound sound, string? custom) => sound == NotificationSound.Custom
        ? NotificationOptions.IsValidCustomSound(custom) ? Path.Combine(Folder, custom!) : null
        : NotificationOptions.AppSoundFile(sound) is { } own ? Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", own)
        : NotificationOptions.SoundFile(sound) is { } file ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", file) : null;

    // The person's own sounds: what is in the folder, and what the options name even if its file has gone.
    internal static IReadOnlyList<string> KeptFiles(NotificationOptions options)
    {
        var onDisk = Directory.Exists(Folder) ? Directory.EnumerateFiles(Folder).Select(Path.GetFileName).Where(NotificationOptions.IsValidCustomSound).Select(name => name!) : [];
        return [.. onDisk.Concat(options.CustomSoundFiles).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }

    // A copy in the data folder, so the sound still plays after the original moves. Null when it isn't a WAV file of a usable size.
    internal static string? Keep(string source)
    {
        var info = new FileInfo(source);
        if (!info.Exists || info.Length is < 44 or > MaximumBytes) return Refused("size");
        var bytes = File.ReadAllBytes(source);
        if (!bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8)) return Refused("format");
        var stem = Path.GetFileNameWithoutExtension(source);
        var name = (stem.Length > 96 ? stem[..96] : stem) + ".wav";
        if (!NotificationOptions.IsValidCustomSound(name)) return Refused("name");
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(Path.Combine(Folder, name), bytes);
        AppLog.Write($"notification sound chosen outcome=kept bytes={bytes.Length}");
        return name;
    }

    private static string? Refused(string reason)
    {
        AppLog.Write($"notification sound chosen outcome=refused reason={reason}");
        return null;
    }

    // As the screen closes, so nothing stays on this PC that no service uses.
    internal static void Sweep(NotificationOptions options)
    {
        var used = options.CustomSoundFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(Folder)) return;
            foreach (var path in Directory.EnumerateFiles(Folder).Where(path => !used.Contains(Path.GetFileName(path))).ToList()) File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write($"notification sound sweep failed error={e.GetType().Name}"); }
    }

    // Windows finds an event's name in the same sound scheme as a notification's, and plays nothing for one the scheme has
    // left empty, as the notification would. One sound replaces the one before it.
    internal static void Preview(NotificationSound sound, string? custom)
    {
        if (FilePath(sound, custom) is { } path)
        {
            var played = PlaySound(path, 0, Async | NoDefault | FileName | SystemVolume);
            AppLog.Write($"notification sound preview kind=file played={played}");
        }
        else if (NotificationOptions.SoundUri(sound) is { } uri)
        {
            var played = PlaySound(uri["ms-winsoundevent:".Length..], 0, Async | NoDefault | Alias | SystemVolume);
            AppLog.Write($"notification sound preview kind=event played={played}");
        }
    }

    // Whether this notification's sound is for the app to play, with the notification itself silent. Windows silences only
    // the sounds it plays, so the app plays one only when Windows would be sounding notifications; otherwise the notification
    // carries a Windows sound and Windows decides.
    internal static string? FileToPlay(NotificationContent content)
    {
        if (FilePath(content.Sound, content.CustomSound) is not { } path) return null;
        var held = content.Silent ? "silent" : !File.Exists(path) ? "missing" : Held();
        AppLog.Write($"notification sound file outcome={(held is null ? "app" : "windows")} reason={held ?? "clear"}");
        return held is null ? path : null;
    }

    internal static void Play(string path)
    {
        var played = PlaySound(path, 0, Async | NoDefault | FileName | SystemVolume);
        if (!played) AppLog.Write("notification sound file play failed");
    }

    private static string? Held()
    {
        try
        {
            if (AppNotificationManager.Default.Setting != AppNotificationSetting.Enabled) return "blocked";
            if (SHQueryUserNotificationState(out var state) != 0 || state != AcceptsNotifications) return "busy";
            var name = QuietHoursState;
            uint size = sizeof(uint);
            if (NtQueryWnfStateData(ref name, 0, 0, out _, out var quiet, ref size) != 0 || size != sizeof(uint)) return "unknown";
            return quiet == 0 ? null : "do_not_disturb";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or System.Runtime.InteropServices.COMException)
        {
            return "unknown";
        }
    }
}
