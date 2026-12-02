namespace MessageLink.App.Services;

// The harness links StartupRegistration.cs but is plain net10.0, without the Windows Runtime the Store package's
// startup task needs (src/MessageLink.App/Services/PackagedStartup.cs). The harness never runs packaged, so the
// registry path is the one it checks.
internal static class PackagedStartup
{
    public static bool Applies => false;
    public static StartupState Read() => throw new PlatformNotSupportedException();
    public static string Approval() => throw new PlatformNotSupportedException();
    public static string Set(bool on, out string? error) => throw new PlatformNotSupportedException();
}
