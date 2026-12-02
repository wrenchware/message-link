using System.IO.Pipes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;

namespace MessageLink.App;

// This process owns only an authentication window. The server remains the sole owner of every account and helper.
// Not made from App.xaml, so the XAML compiler gives it neither of what App.xaml's App has, and each missing one ends this process at start (0xc000027b in
// Microsoft.UI.Xaml.dll, on every Connect on the Windows server page): a type provider, which WinUI asks the Application for as it starts
// (E_FAIL in XamlSchemaContext::GetTypeInfoProvider), and resources, which throw E_UNEXPECTED when read before any are assigned. The provider is WinUI's
// controls' own; the sign-in windows are built in code, so no type of this app is looked up by name (and the app's generated provider can't be named
// here: the XAML compiler makes it after C# compiles).
internal sealed class ServerAuthenticationApp : Application, Microsoft.UI.Xaml.Markup.IXamlMetadataProvider
{
    private readonly Microsoft.UI.Xaml.XamlTypeInfo.XamlControlsXamlMetaDataProvider types = new();
    public Microsoft.UI.Xaml.Markup.IXamlType GetXamlType(Type type) => types.GetXamlType(type);
    public Microsoft.UI.Xaml.Markup.IXamlType GetXamlType(string fullName) => types.GetXamlType(fullName);
    public Microsoft.UI.Xaml.Markup.XmlnsDefinition[] GetXmlnsDefinitions() => types.GetXmlnsDefinitions();

    private readonly string locator;
    private readonly CancellationTokenSource stop = new();
    private Window? owner;
    private readonly TaskCompletionSource closed = new();
    private string? failureText;
    private readonly TextBlock status = new() { Text = "Preparing sign-in...", TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    // Google's pairing emoji, which the person taps on the phone. It stands large over the page's own instruction
    // (ServerPage.SignIn); shown alone it would be a speck in a black window with nothing saying what it is for.
    private readonly TextBlock emoji = new() { FontSize = 64, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI Emoji"), HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };
    internal ServerAuthenticationApp(string locator)
    {
        this.locator = locator;
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Assigned, never read first (above).
        Resources = new ResourceDictionary { MergedDictionaries = { new XamlControlsResources() } };
        // Authenticate the one-time request before creating even the owner window.
        try
        {
            var ticket = await NativeAuthenticationWire.TakeTicketAsync(AppPaths.DataRoot, locator, new MessageLink.WindowsPlatform.WindowsStateProtector(), stop.Token);
            // CurrentUserOnly: once the server's pipe is gone, another account on this PC could make one under the same name and take the sign-in's cookies.
            using var pipe = new NamedPipeClientStream(".", ticket.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(5000, stop.Token);
            await NativeAuthenticationWire.WriteAsync(pipe, new("claim", Secret: ticket.Secret), stop.Token);
            var ready = await NativeAuthenticationWire.ReadAsync(pipe, stop.Token);
            if (ready.Kind != "ready" || ready.Service is not ("google-messages" or "google-voice" or "messenger" or "instagram") ||
                ready.Slot is null || !(ready.Slot is "legacy" or "new" || MessageLink.Core.Messaging.AccountNamespace.ValidKey(ready.Slot))) throw new InvalidDataException();
            // A window's own background is black until its content draws one, so the panel takes the theme's.
            var panel = new StackPanel { Spacing = 12, Padding = new Thickness(24), VerticalAlignment = VerticalAlignment.Center, Children = { emoji, status } };
            owner = new Window { Title = "Message Link - Sign in", Content = new Grid { Background = (Microsoft.UI.Xaml.Media.Brush)Resources["SolidBackgroundFillColorBaseBrush"], Children = { panel } } };
            owner.AppWindow.Resize(new Windows.Graphics.SizeInt32(500, 300));
            owner.Closed += (_, _) => { closed.TrySetResult(); stop.Cancel(); };
            // Brought forward as the app's own windows are: started by the server, not by the person's click, so Windows may only flash its taskbar button.
            WindowActivation.TryBringToFront(owner);
            var progress = new Progress<string>(text => { emoji.Visibility = Visibility.Collapsed; status.Text = text; });
            // The server's progress is a wire value, said as the page says it (PageSignInLink.Report): Google's emoji, or a Messenger or Instagram stage word.
            var serverProgress = new Progress<string>(value =>
            {
                if (value == MessageLink.Protocol.RemoteSignIn.ConnectingProgress) ((IProgress<string>)progress).Report("Connecting the account...");
                else if (value == MessageLink.Protocol.RemoteSignIn.EncryptingProgress) ((IProgress<string>)progress).Report("Connected. Turning on encrypted conversations...");
                else if (ready.Service == "google-messages" && value is { Length: > 0 and <= 32 })
                {
                    emoji.Text = value;
                    emoji.Visibility = Visibility.Visible;
                    status.Text = "In Google Messages on your phone, tap this emoji.";
                }
            });
            var answer = ReadAnswerAsync(pipe, serverProgress);
            Dictionary<string, string>? cookies = null;
            GoogleSignInResult? google = null;
            try
            {
                GoogleSignInProfile? profile = null;
                if (ready.Service is "google-messages" or "google-voice" && (ready.Profile is null || !GoogleSignInProfile.TryOpen(ready.Profile, out profile,
                    ready.Service == "google-messages" ? GoogleSignInProfile.MessagesService : GoogleSignInProfile.VoiceService))) throw new InvalidDataException();
                switch (ready.Service)
                {
                    case "google-messages": google = await GoogleSignInWindow.SignInAsync(owner, progress, stop.Token, suppliedProfile: profile); cookies = google.Cookies; break;
                    case "google-voice": google = await GoogleVoiceSignInWindow.SignInAsync(owner, progress, stop.Token, suppliedProfile: profile); cookies = google.Cookies; break;
                    case "messenger": cookies = await MessengerSignInWindow.SignInAsync(owner, progress, stop.Token); break;
                    case "instagram": cookies = await MessageLink.Instagram.Spike.InstagramSignInWindow.SignInAsync(owner, progress, stop.Token); break;
                }
                // The server now owns cleanup. Losing its answer must not delete a profile it already accepted.
                google?.TransferProfileOwnership();
                // The Google window has closed, and the server's part can take a minute (a renewal the phone doesn't answer): left saying "Sign in in the
                // Google window" all that time, the window would look hung.
                if (ready.Service == "google-messages") ((IProgress<string>)progress).Report("Connecting to your phone. Keep Google Messages open on it.");
                await NativeAuthenticationWire.WriteAsync(pipe, new("complete", ready.Service, ready.Slot, Cookies: cookies, Profile: google?.ProfileId), stop.Token);
                await answer;
            }
            finally
            {
                stop.Cancel();
                cookies?.Clear();
                if (google is not null) await google.DisposeAsync();
                try { await answer; } catch (Exception) { }
            }
        }
        catch (Exception failure)
        {
            // A refusal remains visible until the person closes this window; cancellation still closes the auth browser.
            if (owner is not null && !closed.Task.IsCompleted && (failureText is not null || failure is not OperationCanceledException))
            {
                status.Text = failureText ?? NativeAuthenticationWire.Failed;
                await closed.Task;
            }
        }
        finally
        {
            stop.Cancel();
            owner?.Close();
            Exit();
        }
    }
    private async Task ReadAnswerAsync(Stream pipe, IProgress<string> progress)
    {
        try
        {
            while (true)
            {
                var packet = await NativeAuthenticationWire.ReadAsync(pipe, stop.Token);
                if (packet.Kind == "done") return;
                if (packet.Kind == "failed")
                {
                    failureText = packet.Text ?? NativeAuthenticationWire.Failed;
                    throw new InvalidDataException();
                }
                if (packet.Kind != "progress") throw new InvalidDataException();
                if (packet.Text is { } text) progress.Report(text);
            }
        }
        catch { if (!stop.IsCancellationRequested) failureText ??= NativeAuthenticationWire.Failed; stop.Cancel(); throw; }
    }
}
