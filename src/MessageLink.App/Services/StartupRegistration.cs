namespace MessageLink.App.Services;

// "Start with Windows": the startup task the Store package's manifest declares (PackagedStartup), which starts Message Link in the tray when the user signs
// in; the tray app then starts this PC's own server. Windows' Startup apps page writes the same task's state, which is read here to
// explain the switch, and never undone. Only the Store package has one. A development copy has none: nothing Windows starts at
// sign-in could carry its data folder.
internal enum StartupState { Off, On, DisabledByWindows }

internal static class StartupRegistration
{
    public static bool CanRegister => PackagedStartup.Applies;

    public static StartupState Read() => CanRegister ? PackagedStartup.Read() : StartupState.Off;

    // enabled | disabled | unknown, as Windows' Startup apps page says it.
    public static string Approval() => CanRegister ? PackagedStartup.Approval() : "unknown";

    // set | removed | unchanged | failed
    public static string Set(bool on, out string? error)
    {
        if (CanRegister) return PackagedStartup.Set(on, out error);
        error = null;
        return "unchanged";
    }
}
