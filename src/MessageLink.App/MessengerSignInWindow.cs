using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;

namespace MessageLink.App;

/// <summary>A private, short-lived Facebook login surface. Never used to render messages.</summary>
internal sealed class MessengerSignInWindow : Window
{
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    private readonly WebView2 browser = new();
    // Facebook asks whether to trust this computer after the password, and that question is the user's to answer.
    // Taking the cookies and closing the window the moment they appear would answer it by walking away — and a browser
    // Facebook never came to trust is a poor footing for registering a device against the account.
    private readonly Button finish = new()
    {
        Content = "Done", IsEnabled = false, Margin = new Thickness(0, 8, 20, 8),
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
    };
    private Dictionary<string, string>? signedIn;
    private readonly TextBlock location = new() { Text = "Opening Facebook sign-in…", Margin = new Thickness(20, 12, 20, 12) };
    private readonly TaskCompletionSource<Dictionary<string, string>> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // In the data folder, as Instagram's are: uninstalling the Store package removes it with the folder, where %TEMP% would keep whatever an
    // attempt left behind. Profiles still in %TEMP% are swept at launch (TempLeftovers).
    private readonly string profileRoot = SignInProfileRoot;

    internal static string SignInProfileRoot => Services.AppPaths.Combine("Messenger", "SignInProfiles");
    private readonly string profilePath;
    private bool closed;
    private bool collecting;

    private MessengerSignInWindow(Window owner)
    {
        profilePath = Path.Combine(profileRoot, Guid.NewGuid().ToString("N"));
        Title = "Sign in to Facebook";
        // A real owned window stays above this app, without being always-on-top over other apps.
        SetWindowLongPtr(WinRT.Interop.WindowNative.GetWindowHandle(this), -8,
            WinRT.Interop.WindowNative.GetWindowHandle(owner)); // GWLP_HWNDPARENT
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(location, "MessengerSignInLocation");
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(location);
        Grid.SetColumn(finish, 1);
        header.Children.Add(finish);
        finish.Click += (_, _) => _ = FinishAsync();
        layout.Children.Add(header);
        Grid.SetRow(browser, 1);
        layout.Children.Add(browser);
        Content = layout;
        // 580 x 760 of layout at the scale of the owner's display, no taller than its work area, centred over the owner.
        MessageLink.App.Services.WindowPlacement.CenterOver(AppWindow, owner.AppWindow, 580, 760, "messenger_sign_in");
        Closed += (_, _) => { closed = true; completion.TrySetCanceled(); };
    }

    public static async Task<Dictionary<string, string>> SignInAsync(Window owner, IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var window = new MessengerSignInWindow(owner);
        // Closing the main app or the sign-in window cancels this attempt.
        void OwnerClosed(object sender, WindowEventArgs args) => window.completion.TrySetCanceled();
        owner.Closed += OwnerClosed;
        using var registration = token.Register(() => window.completion.TrySetCanceled(token));
        window.Activate();
        try
        {
            await window.InitializeAsync(token);
            token.ThrowIfCancellationRequested();
            if (window.closed || window.completion.Task.IsCompleted) return await window.completion.Task;
            // It waits for Done (FinishAsync) rather than closing by itself, so that is what it says.
            progress.Report("Sign in to Facebook in the window, then choose Done.");
            window.browser.CoreWebView2.Navigate(MessengerSignInRules.LoginUrl);
            return await window.completion.Task;
        }
        catch (OperationCanceledException) { throw; }
        catch (BackendException) { throw; }
        catch (Exception)
        {
            // Never surface browser exceptions: navigation URLs can contain account details.
            throw new BackendException(BackendFailure.Unavailable,
                $"The Facebook sign-in window couldn't open. Check that Microsoft Edge WebView2 Runtime is installed, then try again.");
        }
        finally
        {
            owner.Closed -= OwnerClosed;
            await window.CleanupAsync();
            if (!window.closed) window.Close();
        }
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, profilePath, new CoreWebView2EnvironmentOptions());
        token.ThrowIfCancellationRequested();
        if (closed || completion.Task.IsCompleted) return;
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        await browser.EnsureCoreWebView2Async(environment, options);
        token.ThrowIfCancellationRequested();
        if (closed || completion.Task.IsCompleted) return;
        var core = browser.CoreWebView2;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.NavigationStarting += (_, args) =>
        {
            // Keep the login on HTTPS at Facebook, and show the actual host in native chrome.
            if (!MessengerSignInRules.IsLoginNavigation(args.Uri)) { args.Cancel = true; return; }
            location.Text = new Uri(args.Uri).Host;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Loading");
        };
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (MessengerSignInRules.IsLoginNavigation(args.Uri)) core.Navigate(args.Uri);
        };
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.NavigationCompleted += NavigationCompleted;
        core.ProcessFailed += (_, _) => completion.TrySetException(new BackendException(BackendFailure.Unavailable,
            $"The Facebook sign-in window stopped responding. Try again."));
    }

    // A passkey login can land back on the page it started from, so the cookies decide when sign-in is finished.
    private async void NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (closed || collecting || completion.Task.IsCompleted) return;
        if (!args.IsSuccess)
        {
            location.Text = "Facebook couldn't load. Check your connection and try again.";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Failed");
            return;
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Loaded");
        if (!MessengerSignInRules.IsLoginNavigation(sender.Source)) return;
        collecting = true;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            // Only this private profile, facebook.com, and the cookie names mautrix-meta uses.
            var cookies = await sender.CookieManager.GetCookiesAsync(MessengerSignInRules.CookieUrl);
            if (closed || completion.Task.IsCompleted) return;
            foreach (var cookie in cookies)
            {
                var value = MessengerSignInRules.ReadCookie(cookie.Name, cookie.Domain, cookie.Value);
                if (value is not null) result[cookie.Name] = value;
            }
            // Not signed in yet: leave the window open so the user can carry on.
            if (!MessengerSignInRules.RequiredCookies.All(result.ContainsKey)) return;
            // Signed in, but not necessarily finished. Facebook may still ask whether to trust this computer, and that
            // is the user's decision to make — so the window stays, and what it holds is refreshed on every step.
            signedIn?.Clear();
            signedIn = result;
            result = new(StringComparer.Ordinal); // Ownership passes to the field.
            location.Text = "Signed in. Finish anything Facebook still asks for, then choose Done.";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "SignedIn");
            finish.IsEnabled = true;
        }
        catch (Exception)
        {
            completion.TrySetException(new BackendException(BackendFailure.AuthenticationRequired,
                $"Couldn't finish Facebook sign-in. Try again."));
        }
        finally { result.Clear(); collecting = false; }
    }

    // The user says when Facebook is done with them. The cookies are read once more first: answering the trust
    // question changes them, and the set from before that answer is the wrong one to keep.
    private async Task FinishAsync()
    {
        if (closed || completion.Task.IsCompleted) return;
        finish.IsEnabled = false;
        var latest = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (browser.CoreWebView2 is { } core)
            {
                foreach (var cookie in await core.CookieManager.GetCookiesAsync(MessengerSignInRules.CookieUrl))
                {
                    var value = MessengerSignInRules.ReadCookie(cookie.Name, cookie.Domain, cookie.Value);
                    if (value is not null) latest[cookie.Name] = value;
                }
            }
        }
        catch (Exception) { /* Fall back to what was read when the sign-in completed. */ }
        if (!MessengerSignInRules.RequiredCookies.All(latest.ContainsKey))
        {
            latest.Clear();
            if (signedIn is null) { finish.IsEnabled = true; return; }
            latest = signedIn;
            signedIn = null;
        }
        else
        {
            signedIn?.Clear();
            signedIn = null;
        }
        if (!completion.TrySetResult(latest)) latest.Clear();
    }

    private async Task CleanupAsync()
    {
        // An attempt the user walked away from must not leave its cookies sitting in memory.
        signedIn?.Clear();
        signedIn = null;
        try { browser.Close(); } catch (Exception) { /* The user may already have closed the window. */ }
        // InPrivate cookies are not persisted. Remove only this attempt's generated profile artifacts.
        var fullPath = Path.GetFullPath(profilePath);
        var root = Path.GetFullPath(profileRoot) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try { if (Directory.Exists(fullPath)) Directory.Delete(fullPath, true); return; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            await Task.Delay(200);
        }
    }
}
