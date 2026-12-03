using Microsoft.Win32;

namespace MessageLink.App.Services;

/// <summary>
/// This PC's own server starts with Message Link only: "Start with Windows" starts the tray app, and the app starts the server. The earlier
/// per-user installer kept a per-user Run value "Messages Server" (<c>"&lt;folder&gt;\MessageLinkServer.exe"
/// --background</c>), which started the server at sign-in with nothing on screen to say so. That value is removed at launch by a copy that can reach it: an unpackaged
/// copy that is not a development one. The Store package never wrote one, and its own registry writes would not reach the real value (MSIX virtualization).
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class ServerStartup
{
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>The installed copy's value was exactly this name.</summary>
    public const string LeftoverValueName = "Messages Server";

    /// <summary>A development copy never touches the real Run values; a packaged one cannot.</summary>
    public static bool CanRemove => !AppPaths.IsIsolated && !AppPaths.IsPackaged;

    /// <summary>Removes the value if it is there: <c>removed</c>, <c>none</c> or <c>failed</c>. Windows' Startup apps entry for it goes with it.</summary>
    public static string RemoveLeftover(RegistryKey root, string valueName = LeftoverValueName)
    {
        try
        {
            using var key = root.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(valueName) is null) return "none";
            key.DeleteValue(valueName, throwOnMissingValue: false);
            return "removed";
        }
        catch (Exception failure) when (failure is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return "failed"; }
    }
}
