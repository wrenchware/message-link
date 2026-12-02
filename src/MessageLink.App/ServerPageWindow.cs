using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using MessageLink.App.Services;
using MessageLink.Server;

namespace MessageLink.App;

/// <summary>
/// This PC's own server's page in a window of Message Link's, so that no browser warns about the server's
/// self-signed certificate. The page's certificate is trusted by the fingerprint the server wrote beside its port (<see cref="LocalPageLink.IsPageCertificate"/>), and
/// only on the page itself (<see cref="LocalPageLink.IsPage"/>): any other certificate is refused, and every other link opens in the default browser. A server page,
/// not app UI: the window draws nothing of its own, not even a title bar. The page runs to the window's top edge under the window's buttons, and says which of its
/// areas drag the window (<see cref="PageWindowChrome"/>). One at a time; opening the page again brings it forward at the asked-for section with a
/// new one-time code. Nothing that can carry the code (the page's address) is ever logged.
/// </summary>
internal sealed class ServerPageWindow : Window
{
    private static ServerPageWindow? current;

    /// <summary>The page's browser profile, in the data folder under the name a reset keeps (<see cref="MessageLink.Server.Backup.PcServerRestore"/>).</summary>
    internal static string ProfileFolder => AppPaths.Combine(MessageLink.Server.Backup.PcServerRestore.ServerPageProfile);

    // The page's own colors (ServerPage.Style: always dark), so the window's buttons sit on it as Windows' own do on Settings.
    private static readonly Windows.UI.Color PageBackground = Windows.UI.Color.FromArgb(255, 0, 0, 0);
    private static readonly Windows.UI.Color PageText = Windows.UI.Color.FromArgb(255, 0xEC, 0xEC, 0xEC);
    private static readonly Windows.UI.Color PageFaint = Windows.UI.Color.FromArgb(255, 0x80, 0x80, 0x80);
    private static readonly Windows.UI.Color PageHover = Windows.UI.Color.FromArgb(255, 0x1C, 0x1C, 0x1C);
    private static readonly Windows.UI.Color PagePressed = Windows.UI.Color.FromArgb(255, 0x23, 0x23, 0x23);

    private readonly WebView2 browser = new() { DefaultBackgroundColor = PageBackground };
    private LocalPageLink.Page page;
    private string? chromeScript;
    private int chromePort;
    private bool closed, regionsLogged;

    private ServerPageWindow(LocalPageLink.Page page)
    {
        this.page = page;
        Title = "Message Link Server";
        if (Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico") is var icon && File.Exists(icon)) AppWindow.SetIcon(icon);
        Content = browser;
        var bar = AppWindow.TitleBar;
        bar.ExtendsContentIntoTitleBar = true;
        bar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Tall;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = PageText;
        bar.ButtonInactiveForegroundColor = PageFaint;
        bar.ButtonHoverBackgroundColor = PageHover;
        bar.ButtonPressedBackgroundColor = PagePressed;
        // A size or scale change can change the buttons' room in the page's pixels; the page reports its areas again by itself.
        AppWindow.Changed += (_, args) => { if (args.DidSizeChange) SendInset(); };
        WindowPlacement.CenterOnDisplay(AppWindow, 1100, 820, 480, 400, "server_page");
        Closed += (_, _) =>
        {
            closed = true;
            if (current == this) current = null;
            try { browser.Close(); } catch (Exception) { /* Already gone with the window. */ }
        };
    }

    /// <summary>
    /// Closes the page's window, if one is open, as the app's run ends: it is the app's, not the server's, and stayed on screen while the quit waited for sends and
    /// stopped the server. On the interface thread.
    /// </summary>
    internal static void CloseOpen()
    {
        if (current is not { closed: false } open) return;
        AppLog.Write("server page window outcome=closed_with_app");
        open.Close();
    }

    /// <summary>
    /// Shows <paramref name="link"/> (the page's one-time sign-in address) in the window, made first if there is none. False when the window can't show it (no
    /// fingerprint to trust, or WebView2 didn't start), for the caller to open the browser instead. On the interface thread.
    /// </summary>
    internal static async Task<bool> ShowAsync(string link, LocalPageLink.Page page)
    {
        if (page.Fingerprint is null || !LocalPageLink.IsPage(link, page.Port)) return false;
        if (current is { closed: false } open && open.browser.CoreWebView2 is { } ready)
        {
            // A server started again since may serve on another port or with a new certificate; what it wrote last is what is trusted now.
            if (open.page.Fingerprint != page.Fingerprint) await ready.ClearServerCertificateErrorActionsAsync();
            open.page = page;
            await open.KeepChromeScriptAsync(ready);
            ready.Navigate(link);
            open.Activate();
            AppLog.Write("server page window outcome=reused");
            return true;
        }
        current?.Close();
        var window = new ServerPageWindow(page);
        current = window;
        window.Activate();
        try
        {
            await window.InitializeAsync();
            if (window.closed) return true;
            window.browser.CoreWebView2.Navigate(link);
            AppLog.Write("server page window outcome=opened");
            return true;
        }
        catch (Exception failure)
        {
            // Closed while starting (by the person, or by a newer opening that issued a newer code): nothing for the browser to do, and its code is spent anyway.
            if (window.closed) return true;
            AppLog.Write($"server page window outcome=failed error={failure.GetType().Name}");
            window.Close();
            return false;
        }
    }

    private async Task InitializeAsync()
    {
        // Its own profile in the data folder, so uninstalling the Store package removes it with the folder. Every opening signs in afresh with a
        // one-time code, so nothing in it needs keeping; a reset or a restore started from this very window keeps the folder (PcServerRestore), so its browser, which
        // may still hold files there when the next launch applies it, never stops one part way. The folder it used before is swept at launch (TempLeftovers).
        var profile = ProfileFolder;
        // Windows' own thin scroll bars, shown over the page while it scrolls: the page runs to the window's top, and a classic bar would run up under its close button.
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, profile, new CoreWebView2EnvironmentOptions { ScrollBarStyle = CoreWebView2ScrollbarStyle.FluentOverlay });
        if (closed) return;
        await browser.EnsureCoreWebView2Async(environment);
        if (closed) return;
        var core = browser.CoreWebView2;
        // The page follows its browser's light or dark; in this window that is the app's own Theme, Windows' only when the app follows it.
        core.Profile.PreferredColorScheme = App.ThemeAtStart switch
        {
            "light" => CoreWebView2PreferredColorScheme.Light,
            "dark" => CoreWebView2PreferredColorScheme.Dark,
            _ => CoreWebView2PreferredColorScheme.Auto,
        };
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.ServerCertificateErrorDetected += (_, args) =>
        {
            var trusted = LocalPageLink.IsPage(args.RequestUri, page.Port) && LocalPageLink.IsPageCertificate(Der(args.ServerCertificate), page.Fingerprint);
            // Remembered for this certificate on this host until ShowAsync clears it for a server that made a new one.
            args.Action = trusted ? CoreWebView2ServerCertificateErrorAction.AlwaysAllow : CoreWebView2ServerCertificateErrorAction.Cancel;
            if (!trusted) AppLog.Write("server page window certificate=refused");
        };
        // The page has no frames; one pointing anywhere else isn't loaded.
        core.FrameNavigationStarting += (_, args) => { if (!LocalPageLink.IsPage(args.Uri, page.Port)) args.Cancel = true; };
        core.NavigationStarting += (_, args) =>
        {
            if (LocalPageLink.IsPage(args.Uri, page.Port)) return;
            args.Cancel = true;
            OpenOutside(args.Uri);
        };
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (LocalPageLink.IsPage(args.Uri, page.Port)) core.Navigate(args.Uri);
            else OpenOutside(args.Uri);
        };
        // The page asks for nothing a browser would prompt for (camera, location, notifications); copying to the clipboard needs no permission. Its Hermes files
        // download several at once one after another from its script, which WebView2 asks about as automatic downloads: allowed for the page itself, or every
        // file after the first would be dropped without a word.
        core.PermissionRequested += (_, args) => args.State =
            args.PermissionKind == CoreWebView2PermissionKind.MultipleAutomaticDownloads && LocalPageLink.IsPage(args.Uri, page.Port)
                ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
        core.ProcessFailed += (_, args) =>
        {
            AppLog.Write($"server page window process_failed kind={args.ProcessFailedKind}");
            if (!closed) Close();
        };
        // The page drawn to the window's top: it says which of its areas drag the window, and is told how much room the window's buttons take.
        core.WebMessageReceived += (_, args) =>
        {
            if (closed || !LocalPageLink.IsPage(args.Source, page.Port)) return;
            string? json;
            try { json = args.WebMessageAsJson; }
            catch (Exception) { return; }
            if (PageWindowChrome.Parse(json) is { } regions) ApplyRegions(regions);
        };
        core.NavigationCompleted += (_, _) => SendInset();
        await KeepChromeScriptAsync(core);
    }

    // The page's script for the server's port now: a server started again may listen on another, where the old script would not run.
    private async Task KeepChromeScriptAsync(CoreWebView2 core)
    {
        if (chromeScript is not null && chromePort == page.Port) return;
        if (chromeScript is { } old) core.RemoveScriptToExecuteOnDocumentCreated(old);
        chromePort = page.Port;
        chromeScript = await core.AddScriptToExecuteOnDocumentCreatedAsync(PageWindowChrome.Script(page.Port));
    }

    // The page's draggable areas become the window's caption, and its links and buttons in them stay the page's.
    private void ApplyRegions(PageWindowChrome.Regions regions)
    {
        try
        {
            var source = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            static Windows.Graphics.RectInt32[] Of(IReadOnlyList<PageWindowChrome.Rect> rects) => [.. rects.Select(r => new Windows.Graphics.RectInt32(r.X, r.Y, r.Width, r.Height))];
            // The links and buttons are cut out of the caption here (PageWindowChrome.CaptionWithoutHoles), not left to a passthrough over it, which Windows' hit test
            // doesn't honor; they are still said as passthrough, which costs nothing where it does.
            source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption, Of(PageWindowChrome.CaptionWithoutHoles(regions)));
            source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, Of(regions.Passthrough));
            if (!regionsLogged) { regionsLogged = true; AppLog.Write($"server page window regions caption={regions.Caption.Count} passthrough={regions.Passthrough.Count}"); }
        }
        catch (Exception failure) { AppLog.Write($"server page window regions error={failure.GetType().Name}"); }
    }

    // How much room the window's buttons take, in the page's pixels, for the page to leave free.
    private void SendInset()
    {
        if (closed || browser.CoreWebView2 is not { } core || browser.XamlRoot is not { RasterizationScale: > 0 } root || !LocalPageLink.IsPage(core.Source, page.Port)) return;
        try { core.PostWebMessageAsJson(PageWindowChrome.Inset(AppWindow.TitleBar.RightInset / root.RasterizationScale, AppWindow.TitleBar.Height / root.RasterizationScale)); }
        catch (Exception failure) { AppLog.Write($"server page window inset error={failure.GetType().Name}"); }
    }

    // Learn more, Firebase's console, Tailscale's admin: the person's own browser, which knows those sites. Anything but a web link is not opened at all.
    private static void OpenOutside(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            AppLog.Write("server page window navigation=blocked");
            return;
        }
        AppLog.Write("server page window navigation=browser");
        _ = LaunchAsync();
        async Task LaunchAsync()
        {
            try { await Windows.System.Launcher.LaunchUriAsync(uri); }
            catch (Exception failure) { AppLog.Write($"server page window navigation=browser error={failure.GetType().Name}"); }
        }
    }

    private static byte[] Der(CoreWebView2Certificate? certificate)
    {
        try
        {
            if (certificate?.ToPemEncoding() is not { Length: > 0 } pem) return [];
            var fields = System.Security.Cryptography.PemEncoding.Find(pem);
            return Convert.FromBase64String(pem[fields.Base64Data]);
        }
        catch (Exception failure) when (failure is ArgumentException or FormatException) { return []; }
    }
}
