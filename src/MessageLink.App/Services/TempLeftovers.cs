namespace MessageLink.App.Services;

/// <summary>
/// Browser profiles an earlier version left in the user's temporary folder. They belong in the data folder, so a Store uninstall, which removes only
/// the package's own folder, leaves nothing of them behind: the Messenger sign-in's (MessengerSignInWindow) and this copy's server page window's (ServerPageWindow).
/// Each launch removes what an earlier version left there, off the interface thread; one still in use stays for the next launch.
/// </summary>
internal static class TempLeftovers
{
    // The Messenger sign-in's root was one for every copy; the server page's was one per copy, named with its instance suffix.
    internal static IEnumerable<string> Folders(string temp, string instanceSuffix) =>
        [Path.Combine(temp, "NativeMessagesFacebookSignIn"), Path.Combine(temp, "Message Link Server Page" + instanceSuffix)];

    public static void Sweep()
    {
        var removed = Sweep(Path.GetTempPath(), AppPaths.InstanceSuffix);
        if (removed > 0) AppLog.Write($"temp leftovers removed={removed}");
    }

    // How long a folder must have been left alone: the Messenger one is shared by every copy, and an older copy may still be signing in through it.
    internal static readonly TimeSpan Quiet = TimeSpan.FromHours(1);

    internal static int Sweep(string temp, string instanceSuffix) => Sweep(temp, instanceSuffix, DateTime.UtcNow - Quiet);

    internal static int Sweep(string temp, string instanceSuffix, DateTime untouchedSince)
    {
        var removed = 0;
        foreach (var folder in Folders(temp, instanceSuffix))
        {
            try
            {
                if (!Directory.Exists(folder) || WrittenSince(folder, untouchedSince)) continue;
                Remove(folder);
                removed++;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    // Whether anything in the folder (links not followed) was written after the time given.
    private static bool WrittenSince(string path, DateTime since)
    {
        if (Directory.GetLastWriteTimeUtc(path) > since) return true;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (File.GetLastWriteTimeUtc(entry) > since) return true;
            }
            else if (WrittenSince(entry, since)) return true;
        }
        return false;
    }

    // Depth first, each link unlinked where it is and never followed (a junction inside makes the runtime's recursive delete refuse the whole folder).
    private static void Remove(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            foreach (var entry in Directory.EnumerateFileSystemEntries(path).ToList())
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) == 0) { File.SetAttributes(entry, FileAttributes.Normal); File.Delete(entry); }
                else if ((attributes & FileAttributes.ReparsePoint) != 0) Directory.Delete(entry, false);
                else Remove(entry);
            }
        Directory.Delete(path, false);
    }
}
