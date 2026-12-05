using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App;

/// <summary>A private, short-lived Google Voice sign-in surface. Never used to render messages.</summary>
internal sealed class GoogleVoiceSignInWindow : Window
{
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    private readonly WebView2 browser = new();
    // Google may still ask for verification or show Voice's own setup after the password; the user says when they are done.
    private readonly Button finish = new()
    {
        Content = "Done", IsEnabled = false, Margin = new Thickness(0, 8, 20, 8),
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
    };
    private Dictionary<string, string>? signedIn;
    private readonly TextBlock location = new() { Text = "Opening Google Voice sign-in…", Margin = new Thickness(20, 12, 20, 12) };
    private readonly TaskCompletionSource<GoogleSignInResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly GoogleSignInProfile profile;
    // A completed result owns its profile until the caller either transfers it after connecting the account or disposes it.
    private bool profileLeaseReturned;
    // Cleanup waits for the browser process to exit before the profile can go (GoogleSignInWindow.BrowserExitWait).
    private readonly TaskCompletionSource browserExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool browserStarted;
    private bool closed;
    private bool collecting;
    private ulong? blockedNavigationId;
    // Google showed its "Couldn't sign you in" page in this attempt (GoogleSignInNotices.IsRejectedPage).
    private bool rejected;

    private GoogleVoiceSignInWindow(Window owner, GoogleSignInProfile? suppliedProfile)
    {
        profile = suppliedProfile ?? GoogleSignInProfile.CreateAttempt();
        Title = "Sign in to Google Voice";
        // A real owned window stays above this app, without being always-on-top over other apps.
        SetWindowLongPtr(WinRT.Interop.WindowNative.GetWindowHandle(this), -8,
            WinRT.Interop.WindowNative.GetWindowHandle(owner)); // GWLP_HWNDPARENT
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(location, "GoogleVoiceSignInLocation");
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
        // 620 x 780 of layout at the scale of the owner's display, no taller than its work area, centred over the owner.
        MessageLink.App.Services.WindowPlacement.CenterOver(AppWindow, owner.AppWindow, 620, 780, "voice_sign_in");
        Closed += (_, _) => { closed = true; completion.TrySetCanceled(); };
    }

    public static async Task<GoogleSignInResult> SignInAsync(Window owner, IProgress<string> progress, CancellationToken token, GoogleSignInProfile? suppliedProfile = null)
    {
        token.ThrowIfCancellationRequested();
        var window = new GoogleVoiceSignInWindow(owner, suppliedProfile);
        void OwnerClosed(object sender, WindowEventArgs args) => window.completion.TrySetCanceled();
        owner.Closed += OwnerClosed;
        using var registration = token.Register(() => window.completion.TrySetCanceled(token));
        window.Activate();
        try
        {
            await window.InitializeAsync(token);
            token.ThrowIfCancellationRequested();
            if (window.closed || window.completion.Task.IsCompleted) return await window.completion.Task;
            progress.Report("Sign in to Google Voice in the window, then choose Done once Voice has opened.");
            window.browser.CoreWebView2.Navigate(GoogleVoiceSignInRules.LoginUrl);
            return await window.completion.Task;
        }
        // Closed after Google turned the sign-in away: that is what happened, not a change of mind.
        catch (OperationCanceledException) when (window.rejected && !token.IsCancellationRequested)
        {
            throw new BackendException(BackendFailure.AuthenticationRequired, Sentence.Of(GoogleSignInNotices.Rejected));
        }
        catch (OperationCanceledException) { throw; }
        catch (BackendException) { throw; }
        catch (Exception)
        {
            // Never surface browser exceptions: navigation URLs can contain account details.
            throw new BackendException(BackendFailure.Unavailable,
                $"The Google Voice sign-in window couldn't open. Check that Microsoft Edge WebView2 Runtime is installed, then try again.");
        }
        finally
        {
            owner.Closed -= OwnerClosed;
            await window.CleanupAsync();
        }
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, profile.Path, new CoreWebView2EnvironmentOptions());
        environment.BrowserProcessExited += (_, _) => browserExited.TrySetResult();
        token.ThrowIfCancellationRequested();
        if (closed || completion.Task.IsCompleted) return;
        var options = environment.CreateCoreWebView2ControllerOptions();
        await browser.EnsureCoreWebView2Async(environment, options);
        // As Google Messages' window: only a browser that started has an exit to wait for.
        browserStarted = true;
        token.ThrowIfCancellationRequested();
        if (closed || completion.Task.IsCompleted) return;
        var core = browser.CoreWebView2;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.NavigationStarting += (_, args) =>
        {
            // Google's sign-in hops between its own HTTPS hosts; nothing else loads here.
            if (!GoogleVoiceSignInRules.IsLoginNavigation(args.Uri))
            {
                blockedNavigationId = args.NavigationId;
                args.Cancel = true;
                GoogleVoiceLog.Write("signin navigation=blocked");
                location.Text = "Google sign-in went to a page this window can't open. Close it and try again.";
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Blocked");
                return;
            }
            location.Text = new Uri(args.Uri).Host;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Loading");
            NoteRejection(args.Uri);
        };
        // Google's sign-in moves between its steps inside one page as well, which starts no navigation.
        core.SourceChanged += (sender, _) => NoteRejection(sender.Source);
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (GoogleVoiceSignInRules.IsLoginNavigation(args.Uri)) core.Navigate(args.Uri);
        };
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.NavigationCompleted += NavigationCompleted;
        core.ProcessFailed += (_, _) => completion.TrySetException(new BackendException(BackendFailure.Unavailable,
            $"The Google Voice sign-in window stopped responding. Try again."));
    }

    // Google's "Couldn't sign you in" page: said in the window, where the person is looking, and again once it closes.
    private void NoteRejection(string? url)
    {
        if (rejected || closed || !GoogleSignInNotices.IsRejectedPage(url)) return;
        rejected = true;
        GoogleVoiceLog.Write("signin navigation=rejected");
        location.Text = GoogleSignInNotices.RejectedInWindow;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Rejected");
    }

    private async void NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (closed || collecting || completion.Task.IsCompleted) return;
        if (!args.IsSuccess)
        {
            if (blockedNavigationId == args.NavigationId)
            {
                blockedNavigationId = null;
                return;
            }
            location.Text = "Google Voice couldn't load. Check your connection and try again.";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Failed");
            return;
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Loaded");
        // Only the Voice web app itself counts as signed in; account cookies alone can exist mid-sign-in.
        if (!GoogleVoiceSignInRules.IsVoicePage(sender.Source)) return;
        collecting = true;
        Dictionary<string, string>? result = null;
        try
        {
            result = await ReadCookiesAsync(sender);
            if (closed || completion.Task.IsCompleted || !GoogleVoiceSignInRules.IsComplete(result)) return;
            signedIn?.Clear();
            signedIn = result;
            result = null; // Ownership passes to the field.
            location.Text = "Signed in. Finish anything Google Voice still asks for, then choose Done.";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "SignedIn");
            finish.IsEnabled = true;
        }
        catch (Exception)
        {
            completion.TrySetException(new BackendException(BackendFailure.AuthenticationRequired,
                $"Couldn't finish Google Voice sign-in. Try again."));
        }
        finally { result?.Clear(); collecting = false; }
    }

    // Only this private profile, and only the cookie names the Voice library uses, from Voice and its API host.
    private static async Task<Dictionary<string, string>> ReadCookiesAsync(CoreWebView2 core)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var url in new[] { GoogleVoiceSignInRules.VoiceUrl, GoogleVoiceSignInRules.ApiUrl })
            foreach (var cookie in await core.CookieManager.GetCookiesAsync(url))
                if (GoogleVoiceSignInRules.ReadCookie(cookie.Name, cookie.Domain, cookie.Value) is { } value)
                    result[cookie.Name] = value;
        return result;
    }

    // The cookies are read once more when the user is done: anything Google asked after sign-in may have changed them.
    private async Task FinishAsync()
    {
        if (closed || completion.Task.IsCompleted) return;
        finish.IsEnabled = false;
        Dictionary<string, string> latest = [];
        try { if (browser.CoreWebView2 is { } core) latest = await ReadCookiesAsync(core); }
        catch (Exception) { /* Fall back to what was read when the sign-in completed. */ }
        if (!GoogleVoiceSignInRules.IsComplete(latest))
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
        var result = new GoogleSignInResult(latest, profile);
        latest = [];
        if (completion.TrySetResult(result))
        {
            // Cleanup now belongs to the returned result. It deletes the persistent profile unless the account layer
            // explicitly transfers ownership after its login succeeds.
            profileLeaseReturned = true;
        }
        else
        {
            await result.DisposeAsync();
        }
    }

    private async Task CleanupAsync()
    {
        signedIn?.Clear();
        signedIn = null;
        try { browser.Close(); } catch (Exception) { /* The user may already have closed the window. */ }
        // As Google Messages' window: the window goes first, then the browser's exit is awaited whoever owns the profile now.
        if (!closed) Close();
        if (browserStarted) await Task.WhenAny(browserExited.Task, Task.Delay(GoogleSignInWindow.BrowserExitWait));
        if (!profileLeaseReturned) await profile.DeleteAsync();
    }
}
