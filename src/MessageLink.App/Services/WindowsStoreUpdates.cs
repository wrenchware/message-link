using System.Runtime.InteropServices;
using System.Xml.Linq;
using MessageLink.Presentation.Services;
using Windows.ApplicationModel;
using Windows.Services.Store;

namespace MessageLink.App.Services;

// The Microsoft Store's half of StoreUpdates (Presentation): StoreContext's update calls, the window the Store wants as
// their owner, the restart Windows makes after an update, and the marker that says on the next launch what an install
// did. What Windows does around an update is in docs/research/store-updates.md.
internal sealed class WindowsStoreUpdates : IStoreUpdatePort
{
    private readonly StoreContext context;
    private readonly OwnerWindow owner;
    private IReadOnlyList<StorePackageUpdate> found = [];

    private WindowsStoreUpdates(StoreContext context, OwnerWindow owner)
    {
        this.context = context;
        this.owner = owner;
    }

    // Null when this copy updates itself; otherwise a log word for why not. Only a package the Store signed: the
    // per-user installer copy has no package, a development copy has its own data root, and a test-signed Store package
    // is sideloaded, which the Store does not know (it answers with an error, or nothing).
    public static string? Unavailable()
    {
        if (AppPaths.IsIsolated) return "isolated";
        if (!AppPaths.IsPackaged) return "unpackaged";
        try { return Package.Current.SignatureKind == PackageSignatureKind.Store ? null : "not_store"; }
        catch (Exception) { return "unknown_package"; }
    }

    /// <summary>
    /// True while Windows is deploying, servicing, or removing this package, so the app does not respawn its local server
    /// during an uninstall or Store update even if Windows sends WM_CLOSE without WM_QUERYENDSESSION. Deliberately returns
    /// false if Package.Current.Status throws so an unrelated API failure never blocks normal server startup.
    /// </summary>
    public static bool PackageClosing()
    {
        if (!AppPaths.IsPackaged) return false;
        try
        {
            var status = Package.Current.Status;
            return status.DeploymentInProgress || status.Servicing;
        }
        catch (Exception) { return false; }
    }

    // On the interface thread, whose message loop the owner window needs. A desktop app's StoreContext returns errors
    // without an owner window, even for calls that show nothing (0x80070578). The main window is closed by the time the
    // install runs, so the owner is a hidden window of its own that lives until the process ends.
    public static WindowsStoreUpdates Create()
    {
        var owner = OwnerWindow.Create();
        var context = StoreContext.GetDefault();
        WinRT.Interop.InitializeWithWindow.Initialize(context, owner.Handle);
        return new(context, owner);
    }

    /// <summary>While set, the Store closing Message Link for the install ends the process at once: everything was already shut down.</summary>
    public bool Installing { get => owner.Installing; set => owner.Installing = value; }

    public async Task<StoreUpdateCheck> CheckAsync(CancellationToken cancellationToken)
    {
        var updates = await context.GetAppAndOptionalStorePackageUpdatesAsync().AsTask(cancellationToken);
        found = updates;
        return updates.Count == 0 ? StoreUpdateCheck.None : new("available", updates.Count, updates.Count(update => update.Mandatory));
    }

    // TrySilent: nothing is shown. The Store refuses it when the person turned off automatic app updates or is on a
    // metered connection, which comes back as a state other than completed and waits for the next check.
    // CanSilentlyDownloadStorePackageUpdates is not asked first: it fails natively while offline.
    public async Task<string> DownloadAsync(CancellationToken cancellationToken)
    {
        if (found.Count == 0) return "none";
        var result = await context.TrySilentDownloadStorePackageUpdatesAsync(found).AsTask(cancellationToken);
        return Word(result.OverallState);
    }

    // Asked again rather than reusing what the check found: a day in the tray may have brought a newer version. When the
    // install replaces this package the Store closes Message Link (Installing, above), so this normally never returns.
    public async Task<string> InstallAsync()
    {
        var updates = await context.GetAppAndOptionalStorePackageUpdatesAsync();
        if (updates.Count == 0) return "none";
        var result = await context.TrySilentDownloadAndInstallStorePackageUpdatesAsync(updates);
        return Word(result.OverallState);
    }

    internal static string Word(StorePackageUpdateState state) => state switch
    {
        StorePackageUpdateState.Completed => "completed",
        StorePackageUpdateState.Canceled => "canceled",
        StorePackageUpdateState.Pending => "pending",
        StorePackageUpdateState.Downloading => "downloading",
        StorePackageUpdateState.Deploying => "deploying",
        StorePackageUpdateState.ErrorLowBattery => "error_low_battery",
        StorePackageUpdateState.ErrorWiFiRecommended => "error_wifi_recommended",
        StorePackageUpdateState.ErrorWiFiRequired => "error_wifi_required",
        _ => "other_error",
    };

    // Windows starts a process again after an update replaced it only if the process asked to be (RegisterApplicationRestart),
    // and only one that had run a minute. That covers an install this app asks for and one the Store makes by itself
    // while the app runs, which closes it the way a sign-out would (MainWindow.Session.cs). It comes back as it was (the
    // App registers again as the window goes to the tray and comes back): in the tray, or with the window shown but not
    // activated, so no conversation is read until someone turns to it (LaunchCommand.RestoredArgument). Not after a crash or
    // a hang (the next launch reports those) and not after a reboot, where the startup task already starts it.
    public static string RegisterRestart(string argument)
    {
        const uint NoCrash = 1, NoHang = 2, NoReboot = 8;
        var result = RegisterApplicationRestart(argument, NoCrash | NoHang | NoReboot);
        return result == 0 ? "ok" : $"failed_{result:x8}";
    }

    // The package's own execution alias (installer\Package.appxmanifest), which starts whatever version is registered now
    // with the package's identity; a program in the package folder started by its path has neither.
    public static string? AliasPath()
    {
        try
        {
            var manifest = XDocument.Load(Path.Combine(Package.Current.InstalledLocation.Path, "AppxManifest.xml"));
            var alias = manifest.Descendants().FirstOrDefault(element => element.Name.LocalName == "ExecutionAlias" &&
                element.Name.NamespaceName.EndsWith("/desktop/windows10", StringComparison.Ordinal))?.Attribute("Alias")?.Value;
            if (alias is not { Length: > 0 } || alias.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", alias);
            return File.Exists(path) ? path : null;
        }
        catch (Exception) { return null; }
    }

    // The version an install started from, read by the next launch: whether it came back updated, and how it was started.
    private static string MarkerPath => AppPaths.Combine("update.pending");

    public static void MarkPending(string version)
    {
        try { File.WriteAllText(MarkerPath, version); }
        catch (Exception) { }
    }

    // launch is how this run was started, a log word: background, restored, front or plain.
    public static string? TakeResult(string version, string launch)
    {
        try
        {
            if (!File.Exists(MarkerPath)) return null;
            var from = File.ReadAllText(MarkerPath).Trim();
            File.Delete(MarkerPath);
            if (!System.Version.TryParse(from, out _)) from = "unknown";
            return $"update result from={from} to={version} outcome={(from == version ? "unchanged" : "updated")} launch={launch}";
        }
        catch (Exception failure) { return $"update result outcome=unreadable error={failure.GetType().Name}"; }
    }

    // When the next attempt may start, after one that did not install (StoreUpdateTiming.HoldingOff). Capped at a day, so a
    // clock that jumped cannot hold updates off for longer.
    private static string HoldOffPath => AppPaths.Combine("update.holdoff");

    public static void HoldOff(TimeSpan span)
    {
        try { File.WriteAllText(HoldOffPath, DateTimeOffset.UtcNow.Add(span).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        catch (Exception) { }
    }

    public static TimeSpan HoldOffRemaining()
    {
        try
        {
            if (!File.Exists(HoldOffPath)) return TimeSpan.Zero;
            if (!long.TryParse(File.ReadAllText(HoldOffPath).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            { File.Delete(HoldOffPath); return TimeSpan.Zero; }
            var remaining = DateTimeOffset.FromUnixTimeSeconds(seconds) - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) { File.Delete(HoldOffPath); return TimeSpan.Zero; }
            return remaining < TimeSpan.FromDays(1) ? remaining : TimeSpan.FromDays(1);
        }
        catch (Exception) { return TimeSpan.Zero; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string commandLine, uint flags);

    // A hidden top-level window: the Store's owner, and the one window left once the main window has closed for an install.
    // The Store closes the app for the install with WM_QUERYENDSESSION and WM_ENDSESSION (or WM_CLOSE) and ends it after
    // 30 seconds; with the shutdown already done there is nothing left to save, so the process ends at once. At any other
    // time the main window answers those messages and this one only says yes.
    private sealed class OwnerWindow
    {
        private const uint QueryEndSession = 0x0011, EndSession = 0x0016, Close = 0x0010;
        private readonly WindowProcedure procedure;
        public IntPtr Handle { get; private set; }
        public volatile bool Installing;

        private OwnerWindow() => procedure = Procedure;

        public static OwnerWindow Create()
        {
            var window = new OwnerWindow();
            var instance = GetModuleHandleW(null);
            var className = "MessageLinkStoreOwner" + AppPaths.InstanceSuffix;
            var windowClass = new WindowClass
            {
                Size = (uint)Marshal.SizeOf<WindowClass>(), Procedure = Marshal.GetFunctionPointerForDelegate(window.procedure),
                Instance = instance, ClassName = className,
            };
            if (RegisterClassExW(ref windowClass) == 0) throw new InvalidOperationException("Store owner window class could not be registered.");
            window.Handle = CreateWindowExW(0, className, "Message Link", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (window.Handle == IntPtr.Zero) throw new InvalidOperationException("Store owner window could not be created.");
            Keep.Add(window);
            return window;
        }

        // The delegate must outlive every message Windows sends the window.
        private static readonly List<OwnerWindow> Keep = [];

        private IntPtr Procedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (message == QueryEndSession) return 1;
            if (Installing && ((message == EndSession && wParam != IntPtr.Zero) || message == Close))
            {
                AppLog.WriteNow($"update install closing_for_install message={(message == Close ? "close" : "end_session")}");
                App.FlushLogs();
                Environment.Exit(0);
            }
            if (message == Close) return IntPtr.Zero;
            return DefWindowProcW(hwnd, message, wParam, lParam);
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr WindowProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WindowClass
        {
            public uint Size; public uint Style; public IntPtr Procedure; public int ClassExtra; public int WindowExtra; public IntPtr Instance;
            public IntPtr Icon; public IntPtr Cursor; public IntPtr Background; public string? MenuName; public string ClassName; public IntPtr SmallIcon;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassExW(ref WindowClass windowClass);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? moduleName);
    }
}
