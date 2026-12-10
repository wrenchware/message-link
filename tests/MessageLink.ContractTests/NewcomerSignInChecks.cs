using System.ComponentModel;
using MessageLink.Core.Services;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Helpers;
using MessageLink.Instagram.Spike;

// Sign-in and connection wording for someone who has never seen the app, and Messenger's encrypted conversations
// turning on by themselves after a new sign-in (never after a restored one).
internal static class NewcomerSignInChecks
{
    // Words a person should never be handed: how the app is built, or what its parts are called inside.
    private static readonly string[] DeveloperWords = ["helper", "Build.ps1", "ebuild", "library", "session", "browser-trust", "socket"];

    public static async Task RunAsync()
    {
        EncryptedTurnsOnOnlyAfterANewSignIn();
        HelperStartFailuresAreSaidPlainly();
        await StartRefusedInEachServiceAsync();
        MessengerWordingPointsTheRightWay();
        InstagramWordingPointsTheRightWay();
        GoogleWordingPointsTheRightWay();
    }

    private static void EncryptedTurnsOnOnlyAfterANewSignIn()
    {
        // The rule: a new sign-in starts it unless it is on already; a saved session never does.
        Check(MessengerEncryptedAuto.Skip(newSignIn: true, alreadyOn: false) is null);
        Check(MessengerEncryptedAuto.Skip(newSignIn: true, alreadyOn: true) == "already_on");
        Check(MessengerEncryptedAuto.Skip(newSignIn: false, alreadyOn: false) == "saved_session");
        Check(MessengerEncryptedAuto.Skip(newSignIn: false, alreadyOn: true) == "saved_session");
        // A device Facebook removed, or one whose keys are gone, is replaced only by the person's new sign-in on the
        // server's page; a restore never registers one.
        Check(MessengerEncryptedAuto.Skip(newSignIn: true, alreadyOn: true, deviceLost: true) is null && MessengerEncryptedAuto.Skip(newSignIn: false, alreadyOn: true, deviceLost: true) == "saved_session");
        Check(MessengerEncryptedAuto.DeviceLost(MessengerEncryption.DeviceGone) && MessengerEncryptedAuto.DeviceLost(MessengerEncryption.DeviceMissing)
            && !MessengerEncryptedAuto.DeviceLost(MessengerEncryption.Down) && !MessengerEncryptedAuto.DeviceLost(MessengerEncryption.Ready));
        Check(Source("src/MessageLink.Protocol/RemoteSignInFinish.cs").Contains("messenger.State is { EncryptedEnabled: true, Encrypted: not (MessageLink.Core.Services.MessengerEncryption.DeviceGone or MessageLink.Core.Services.MessengerEncryption.DeviceMissing) }", StringComparison.Ordinal)
            && Source("src/MessageLink.Backends/Services/Messenger/MessengerBackend.cs").Contains("MessengerEncryptedAuto.Skip(newSignIn: true, EncryptionEnabled, MessengerEncryptedAuto.DeviceLost(EncryptedState))", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger turns encrypted conversations on only after a new sign-in that has not turned them on");

        // The launch restore, a recovery after a helper stopped and a restart from Connection health never reach it
        // (RestartCaseChecks drives them), and neither does the window.
        var window = Source("src/MessageLink.App/MainWindow.Messenger.cs");
        var backend = Source("src/MessageLink.Backends/Services/Messenger/MessengerBackend.cs");
        foreach (var forbidden in new[] { "EnableEncrypted", "TurnOnEncrypted", "MessengerEncryptedAuto" })
        {
            // The window turns nothing on: a new sign-in on the server's page does.
            Check(!window.Contains(forbidden, StringComparison.Ordinal));
        }
        // One caller, the server's finish of a new sign-in on its page.
        Check(Source("src/MessageLink.Protocol/RemoteSignInFinish.cs").Contains("await messenger.EnableEncryptedAfterSignInAsync()", StringComparison.Ordinal));
        var app = new[] { "MessageLink.App", "MessageLink.Client", "MessageLink.Backends" }.SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", project), "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Select(File.ReadAllText).ToArray();
        // Its definition, the account port's forwarding definition and call (MessengerAccount), and the sample's
        // refusal (SampleConversations.Ports.cs); nothing in the window.
        Check(app.Sum(text => Count(text, "EnableEncryptedAfterSignInAsync(")) == 4);
        Check(app.Sum(text => Count(text, "TurnOnEncryptedAfterSignInAsync(")) == 0);
        // Once: the auto path holds no loop and no second call, and says each outcome in the log.
        var auto = Body(backend, "public async Task<string?> EnableEncryptedAfterSignInAsync()");
        Check(Count(auto, "TurnOnEncryptedAsync(") == 1 && !auto.Contains("for (", StringComparison.Ordinal) && !auto.Contains("while", StringComparison.Ordinal));
        foreach (var outcome in new[] { "outcome=started", "outcome=registered", "outcome=failed reason=", "outcome=skipped reason=" })
            Check(auto.Contains(outcome, StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger's launch restore, recovery and restart never turn encrypted conversations on; one new-sign-in call does, once");

        // What the card says while they're off: the one way to turn them on, a new sign-in on the server's page.
        Check(MessengerEncryptedAuto.NotTurnedOn.Contains("Sign in to Messenger again on your Message Link Server's page", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Presentation/Services/ConnectionRows.cs").Contains("enabled ? line : MessengerEncryptedOff", StringComparison.Ordinal));
        // And the window puts the module's line under the switch.
        var settingsCard = Source("src/MessageLink.App/MainWindow.Settings.cs");
        Check(settingsCard.Contains("var encrypted = ConnectionRows.MessengerEncrypted(messenger, MessengerEncryptedStatus.Card);", StringComparison.Ordinal)
            && settingsCard.Contains("MessengerEncryptedDescription.Text = encrypted.Description;", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Presentation/Services/ConnectionRows.cs").Contains("MessengerEncryptedOff = \"Encrypted conversations aren't on. Sign in to Messenger again on the server's page.\";", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger's card says whether encrypted conversations are on, and how to turn them on");

        // No answer is not called a refusal: the helper's two minutes running out, a cancelled call or a helper
        // gone mid-call say it may not have turned on; Facebook's refusal and this PC's storage keep their own words.
        foreach (var unanswered in new[] { "e2ee_register_timeout", "request_cancelled", MessengerFailure.Code(new IOException("Helper disconnected.")),
            MessengerFailure.Code(new OperationCanceledException()), MessengerFailure.Code(new TaskCanceledException()), MessengerFailure.Code(new TimeoutException()) })
            Check(MessengerEncryptedAuto.Unanswered(unanswered));
        foreach (var refused in new[] { "e2ee_register_failed", "e2ee_store_failed", "no_storage", "unknown_account", "e2ee_failed", "not_connected" })
            Check(!MessengerEncryptedAuto.Unanswered(refused));
        Check(Plain(MessengerEncryptedAuto.NoAnswer) && Plain(MessengerEncryptedAuto.StillWaiting) && Plain(MessengerEncryptedAuto.NotTurnedOn));
        Check(MessengerEncryptedAuto.NoAnswer.Contains("may not have turned on", StringComparison.Ordinal)
            && MessengerEncryptedAuto.NoAnswer.Contains("Sign in to Messenger again", StringComparison.Ordinal));
        // Facebook's slow answer is told apart in the helper by the call's own deadline, before the refusal it would
        // otherwise be.
        var helper = Source("helpers/Messenger/helper/e2ee.go");
        var timedOut = helper.IndexOf("return \"e2ee_register_timeout\"", StringComparison.Ordinal);
        Check(timedOut > 0 && helper.LastIndexOf("if ctx.Err() != nil {", timedOut, StringComparison.Ordinal) > helper.LastIndexOf("RegisterE2EE(ctx, self)", timedOut, StringComparison.Ordinal)
            && timedOut < helper.IndexOf("return \"e2ee_register_failed\"", StringComparison.Ordinal));
        Check(Body(backend, "private async Task<(string? Failure, string Code)> TurnOnEncryptedAsync(").Contains("_ when MessengerEncryptedAuto.Unanswered(code) => MessengerEncryptedAuto.NoAnswer,", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger's encrypted wording calls no answer a maybe, not a refusal");
    }

    private static void HelperStartFailuresAreSaidPlainly()
    {
        // The shared code holds the codes, never a platform's error numbers: each host supplies its own table.
        var shared = Source("src/MessageLink.Backends/Services/HelperStartFailure.cs");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(shared, @"\[\s*\d") && !shared.Contains("new(", StringComparison.Ordinal) && !shared.Contains("new HashSet", StringComparison.Ordinal));
        // Windows' table, as the PC's server and this harness use it.
        var windows = MessageLink.WindowsPlatform.WindowsHelperStarts.Table;
        Check(HelperStartFailure.Platform == windows);
        foreach (var blocked in new[] { 5, 225, 1260, 4551 })
        {
            var failure = new Win32Exception(blocked, "C:\\Users\\synthetic-person\\private path");
            Check(HelperStartFailure.Code(failure) == HelperStartFailure.Blocked);
            Check(HelperStartFailure.Sentence(failure) == "Windows security blocked part of Message Link. Allow it in Windows Security, or reinstall Message Link.");
            Check(HelperStartFailure.Fields(failure) == $"reason=helper_blocked win32={blocked}");
        }
        Check(HelperStartFailure.Code(new Win32Exception(2)) == HelperStartFailure.Missing);
        Check(HelperStartFailure.Code(new Win32Exception(3)) == HelperStartFailure.Missing);
        Check(HelperStartFailure.Sentence(new Win32Exception(2)) == "Part of Message Link is missing. Reinstall Message Link.");
        Check(HelperStartFailure.Code(new Win32Exception(193)) == HelperStartFailure.Failed);
        Check(HelperStartFailure.Sentence(new Win32Exception(193)) == "Part of Message Link couldn't start. Restart your PC, or reinstall Message Link.");
        Check(HelperStartFailure.Code(new IOException("Helper could not start.")) is null);
        Check(HelperStartFailure.Code(new InvalidOperationException("helper_blocked")) is null);
        Check(HelperStartFailure.Fields(new IOException("synthetic")) == "reason=none win32=none");
        Check(HelperStartFailure.Sentence("unsupported_protocol") == HelperStartFailure.OutOfDateSentence);
        Check(HelperStartFailure.Sentence("login_failed") is null);
        // Linux's, by errno, worded for the server's image: a missing file, one that may not be run, anything else.
        var linux = MessageLink.Server.Linux.LinuxHelperStarts.Table;
        Check(linux.Sentence(linux.Code(2)) == "Part of Message Link is missing. Reinstall the server image.");
        Check(linux.Sentence(linux.Code(13)) == "Part of Message Link isn't allowed to run. Check the container's file permissions.");
        foreach (var other in new[] { 3, 5, 8, 12, 193, 225 })
            Check(linux.Sentence(linux.Code(other)) == "Part of Message Link couldn't start. Restart the server.");
        Check(linux.Code(2) == HelperStartFailure.Missing && linux.Code(13) == HelperStartFailure.Blocked && linux.Code(5) == HelperStartFailure.Failed);
        // Each host sets its own before it starts a helper.
        Check(Source("src/MessageLink.Server.Linux/Program.cs").Contains("HelperStartFailure.Platform = LinuxHelperStarts.Table;", StringComparison.Ordinal)
            && Source("src/MessageLink.Server.Windows/Program.cs").Contains("HelperStartFailure.Platform = MessageLink.WindowsPlatform.WindowsHelperStarts.Table;", StringComparison.Ordinal));
        foreach (var table in new[] { windows, linux })
            foreach (var sentence in new[] { table.MissingSentence, table.BlockedSentence, table.FailedSentence, HelperStartFailure.OutOfDateSentence })
                Check(Plain(sentence) && sentence.Text.Contains("Message Link", StringComparison.Ordinal));
        // What starting a helper that is not there really throws, through the same constructor every backend uses: the
        // number decides, and the message (which names the path) is never what is logged.
        var missing = Path.Combine(HarnessIsolation.DataRoot, "absent-" + Guid.NewGuid().ToString("N"), "absent-helper.exe");
        try { _ = new HelperConnection(missing); throw new Exception("A helper that does not exist started"); }
        catch (Win32Exception refused)
        {
            Check(HelperStartFailure.Code(refused) == HelperStartFailure.Missing);
            Check(!HelperStartFailure.Fields(refused).Contains("absent", StringComparison.Ordinal));
            Check(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Reason(refused) == "win32_2");
        }
        Console.WriteLine("PASS A helper the system will not start is said as blocked, missing or failed in that platform's words, logged by its error number only");

        // Definite: the launch restore does not try a blocked helper three times.
        foreach (var code in new[] { HelperStartFailure.Blocked, HelperStartFailure.Missing, HelperStartFailure.Failed })
            Check(MessengerFailure.Refusals.Read(MessengerFailure.Code(new InvalidOperationException(code))).Final);
        Check(InstagramConnectionFailure.FinalFailure(new MessageLink.Core.Backend.BackendException(
            MessageLink.Core.Backend.BackendFailure.Unavailable, HelperStartFailure.Sentence(HelperStartFailure.Blocked)!)));
        // No build instruction is left in any string a released app can show. A file compiled only in Debug builds speaks to
        // the developer running one (DevelopmentStart's refusal names tools\Run-DevBuild.ps1), so it is skipped.
        foreach (var path in new[] { "MessageLink.App", "MessageLink.Client", "MessageLink.Backends" }.SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", project), "*.cs", SearchOption.AllDirectories)))
        {
            if (path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            var text = File.ReadAllText(path);
            if (text.TrimStart().StartsWith("#if DEBUG", StringComparison.Ordinal) && text.TrimEnd().EndsWith("#endif", StringComparison.Ordinal)) continue;
            foreach (System.Text.RegularExpressions.Match literal in System.Text.RegularExpressions.Regex.Matches(text, "\"[^\"\\n]*\""))
                Check(!literal.Value.Contains("Build.ps1", StringComparison.Ordinal) && !literal.Value.Contains("Rebuild the", StringComparison.Ordinal)
                    && !literal.Value.Contains("helpers\\\\", StringComparison.Ordinal) && !literal.Value.Contains("helpers/", StringComparison.Ordinal));
        }
        Console.WriteLine("PASS No service retries a blocked or missing helper, and no build instruction remains");
    }

    // Each service connects to a helper Windows refuses to start (error 5, with a message naming a private path), through
    // its own connect: Messenger and Voice fail with the fixed code, Instagram and Google Messages with the plain
    // sentence, and each service's log names the refusal by its number only.
    private static async Task StartRefusedInEachServiceAsync()
    {
        const string PrivatePath = @"C:\Users\synthetic-person\private path";
        static Task Refuse() => throw new Win32Exception(5, PrivatePath);
        var refusing = new FakeHelper((_, _, _) => Task.FromResult<object?>(new { })) { Starting = Refuse };
        var blocked = HelperStartFailure.Sentence(HelperStartFailure.Blocked);
        var root = Path.Combine(Path.GetTempPath(), "messages-start-refused-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var protector = new XorProtector();
        var slot = new ProviderAccountSlot(null, root);
        try
        {
            await using (var messenger = new MessengerBackend(protector, slot) { Helper = { Launcher = refusing } })
                Check(await FailureOf(messenger.ConnectAsync(new() { ["c_user"] = "1", ["xs"] = "synthetic" })) is InvalidOperationException { Message: HelperStartFailure.Blocked });
            await using (var instagram = new InstagramBackend(protector, new Away(), accountSlot: slot) { Helper = { Launcher = refusing } })
                Check(await FailureOf(instagram.ConnectAsync(new() { ["ds_user_id"] = "101", ["sessionid"] = "synthetic" }))
                    is HelperStartException { Code: HelperStartFailure.Blocked } instagramSaid && instagramSaid.Message == blocked);
            await using (var rig = new GoogleAccountRig())
            {
                await rig.SaveSessionAsync();
                rig.Helpers.Starting = Refuse;
                Check(await FailureOf(rig.Google.DiscoverAsync()) is MessageLink.Core.Backend.BackendException { Failure: MessageLink.Core.Backend.BackendFailure.Unavailable } googleSaid
                    && googleSaid.Message == blocked);
            }
            await using (var voice = new MessageLink.App.Services.GoogleVoice.GoogleVoiceAccounts(new VoiceAccountsRig.VoiceBrowser(), protector) { Launcher = refusing })
                Check(await FailureOf(voice.AddAsync(new() { ["SID"] = "synthetic" }, "profile")) is InvalidOperationException { Message: HelperStartFailure.Blocked }
                    && voice.Accounts.Count == 0);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        InstagramLog.Flush();
        MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Flush();
        MessageLink.App.Services.GoogleVoice.GoogleVoiceLog.Flush();
        foreach (var (log, line) in new[]
        {
            (Path.Combine(Path.GetDirectoryName(MessengerBackend.SessionPath)!, Diagnostics.ProviderLogFile), "helper start failed reason=helper_blocked win32=5"),
            (InstagramLog.FilePath, "instagram connect start_failed reason=helper_blocked win32=5"),
            (AppPaths.Combine("GoogleMessages", Diagnostics.ProviderLogFile), "connect start_failed reason=helper_blocked win32=5"),
            (AppPaths.Combine("GoogleVoice", Diagnostics.ProviderLogFile), "helper start failed reason=helper_blocked win32=5"),
        })
        {
            // Messenger's log writes its queue on a thread of its own, so its line is waited for.
            await Until(() => Text(log).Contains(line, StringComparison.Ordinal), log);
            Check(!Text(log).Contains("synthetic-person", StringComparison.Ordinal));
        }
        static string Text(string path)
        {
            if (!File.Exists(path)) return "";
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd();
        }
        Console.WriteLine("PASS A helper the system refuses to start fails each service's own connect with its fixed code or the plain sentence, and each log names only the error number");
    }

    private static async Task<Exception?> FailureOf(Task task)
    {
        try { await task.WaitAsync(Waits.Patience); return null; }
        catch (Exception failure) { return failure; }
    }

    private sealed class Away : IAppPresence { public bool Present => false; public event Action<bool>? Changed { add { } remove { } } }

    private static void MessengerWordingPointsTheRightWay()
    {
        var codes = new[] { "checkpoint_required", "challenge_required", "consent_required", "session_expired", "missing_cookies", "session_gone", "session_unusable", "login_failed",
            "connect_failed", "helper_missing", "helper_blocked", "helper_start_failed", "unsupported_protocol", "unknown_code" };
        foreach (var code in codes)
            foreach (var saved in new[] { false, true })
                Check(Plain(MessengerFailure.ExplainConnect(code, saved)));
        // login_failed is also what no network looks like, so it says nothing about Facebook refusing anything.
        Check(MessengerFailure.ExplainConnect("login_failed", false) == "Couldn't sign in to Facebook. Check your internet connection and try again.");
        Check(MessengerFailure.ExplainConnect("helper_missing", false) == HelperStartFailure.Sentence(HelperStartFailure.Missing));
        Check(MessengerFailure.ExplainConnect("helper_blocked", true) == HelperStartFailure.Sentence(HelperStartFailure.Blocked));
        Check(MessengerFailure.ExplainConnect("unsupported_protocol", false) == HelperStartFailure.OutOfDateSentence);
        // With a saved sign-in, a connect only uses it again: the way back is a new sign-in on the server's page.
        Check(MessengerFailure.ExplainConnect("session_expired", true).Contains("Sign in again on your Message Link Server's page", StringComparison.Ordinal));
        Check(!MessengerFailure.ExplainConnect("missing_cookies", false).Contains("Sign in again", StringComparison.Ordinal));
        // A saved session gone from this disk reads as the helper's missing_cookies does, saved or not.
        Check(MessengerFailure.ExplainConnect(MessengerFailure.SessionGone, true) == MessengerFailure.ExplainConnect("missing_cookies", true)
            && MessengerFailure.ExplainConnect(MessengerFailure.SessionGone, false) == MessengerFailure.ExplainConnect("missing_cookies", false));
        Check(!Source("src/MessageLink.App/MessengerSignInWindow.cs").Contains("closes by itself", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger's connection failures say what to do next, and the sign-in window says to choose Done");

        // A helper that stopped is written down in fixed words only, never its standard error verbatim.
        Check(MessengerFailure.StoppedLine(TimeSpan.FromSeconds(95), "exit 2: panic: synthetic-private-value | [goroutine 7]")
            == "helper stopped after 95s how=exited said=panic");
        Check(MessengerFailure.StoppedLine(TimeSpan.Zero, null) == "helper stopped after 0s how=unknown said=none");
        Check(!MessengerFailure.StoppedLine(TimeSpan.FromSeconds(1), "the helper closed its output: synthetic-private-value").Contains("synthetic", StringComparison.Ordinal));
        Check(!Source("src/MessageLink.Backends/Services/Messenger/MessengerBackend.cs").Contains("LastError ??", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger logs a stopped helper by how it ended, never by what it printed");
    }

    private static void InstagramWordingPointsTheRightWay()
    {
        foreach (var facebook in new[] { "https://www.facebook.com/login.php?skip_api_login=1", "https://m.facebook.com/dialog/oauth?client_id=1",
            "https://facebook.com/", "https://web.facebook.com/x", "https://www.fb.com/" })
        {
            Check(InstagramSignInRules.IsFacebook(facebook));
            // The note only explains a refusal; it loosens nothing in the allowlist.
            Check(!InstagramSignInRules.IsLoginNavigation(facebook) && !InstagramSignInRules.IsInstagramHttps(facebook));
        }
        foreach (var other in new[] { "https://www.instagram.com/accounts/login/", "https://facebook.com.synthetic.example/", "https://notfacebook.com/",
            "about:blank", "", null })
            Check(!InstagramSignInRules.IsFacebook(other));
        var window = Source("src/MessageLink.App/Services/Instagram/InstagramSignInWindow.cs");
        Check(window.Contains("Use your Instagram username and password. Facebook login isn't supported here.", StringComparison.Ordinal));
        Check(!window.Contains("browser-trust", StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram's sign-in window says why Log in with Facebook does nothing, and keeps its allowlist");

        // A first sign-in whose cookies Instagram refused did not finish; nothing saved had expired.
        var first = InstagramConnectionFailure.Sentence("missing_cookies", firstSignIn: true);
        var saved = InstagramConnectionFailure.Sentence("missing_cookies");
        Check(first != saved && first.Contains("didn't finish", StringComparison.Ordinal) && Plain(first) && Plain(saved));
        Check(saved.Contains("Sign in again on your Message Link Server's page", StringComparison.Ordinal));
        Check(InstagramConnectionFailure.Sentence("session_expired", firstSignIn: true) == first);
        Check(InstagramConnectionFailure.Sentence("request_timeout", firstSignIn: true) == InstagramConnectionFailure.Sentence("request_timeout"));
        Console.WriteLine("PASS Instagram tells a first sign-in that did not finish apart from a saved one that ended");
    }

    private static void GoogleWordingPointsTheRightWay()
    {
        foreach (var rejected in new[] { "https://accounts.google.com/v3/signin/rejected?rrk=46&hl=en",
            "https://accounts.google.com/signin/v2/deniedsigninrejected?flowName=GlifWebSignIn&flowEntry=ServiceLogin",
            "https://ACCOUNTS.google.com/v3/signin/rejected/" })
            Check(GoogleSignInNotices.IsRejectedPage(rejected));
        foreach (var other in new[] { "https://accounts.google.com/v3/signin/identifier?continue=x", "https://accounts.google.com/AccountChooser",
            "http://accounts.google.com/v3/signin/rejected", "https://accounts.google.com.synthetic.example/v3/signin/rejected",
            "https://messages.google.com/v3/signin/rejected", "https://accounts.google.com:444/v3/signin/rejected", null })
            Check(!GoogleSignInNotices.IsRejectedPage(other));
        foreach (var file in new[] { "src/MessageLink.App/GoogleSignInWindow.cs", "src/MessageLink.App/GoogleVoiceSignInWindow.cs" })
        {
            var window = Source(file);
            Check(window.Contains("core.SourceChanged += (sender, _) => NoteRejection(sender.Source);", StringComparison.Ordinal)
                && window.Contains("catch (OperationCanceledException) when (window.rejected && !token.IsCancellationRequested)", StringComparison.Ordinal));
        }
        Console.WriteLine("PASS Google's and Voice's sign-in windows recognise Google's Couldn't-sign-you-in page and say so");

        // The sign-in window runs in a process of its own for the server page (ServerAuthenticationApp), which knows
        // nothing of a pairing, so it never says one was kept.
        Check(!Source("src/MessageLink.App/GoogleSignInWindow.cs").Contains("Your saved connection has been kept", StringComparison.Ordinal));
        Check(Plain(GoogleSignInNotices.Rejected) && Plain(GoogleSignInNotices.RejectedInWindow));
        Console.WriteLine("PASS Google sign-in mentions a kept connection only when one exists, and never asks to close a closed window");

        // Google Voice: an account with no Voice number is told so, and nothing asks to close a window already closed.
        var voice = Source("src/MessageLink.App/MainWindow.GoogleVoice.cs");
        // The window adds no account itself (the server's page does), so it has nothing of its own to say about one.
        Check(!voice.Contains("no_voice_number", StringComparison.Ordinal));
        Check(!voice.Contains("Close the sign-in window", StringComparison.Ordinal) && !voice.Contains("({failures[0]})", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceAccounts.cs").Contains("throw new InvalidOperationException(\"no_voice_number\");", StringComparison.Ordinal));
        Check(MessageLink.App.Services.GoogleVoice.GoogleVoiceLog.Reason(new InvalidOperationException("no_voice_number")) == "no_voice_number");
        Console.WriteLine("PASS Google Voice's backend says when an account has no Voice number, and the window adds no account itself");

        // The window manages Voice through IGoogleVoiceAccounts: it names neither GoogleVoiceAccounts nor
        // GoogleVoiceAccount except the static saved-session check that runs before any account exists, and does not
        // reach the concrete manager at all (Restart goes through IHelperRestarter).
        var windowFiles = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "MessageLink.App"), "*.cs")
            .Where(path => Path.GetFileName(path).StartsWith("MainWindow", StringComparison.Ordinal) || Path.GetFileName(path).StartsWith("ConversationView", StringComparison.Ordinal))
            .ToArray();
        Check(windowFiles.Length > 20);
        foreach (var path in windowFiles)
        {
            // Code only: a comment may still name the manager.
            var text = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"//[^\n]*", "")
                .Replace("GoogleVoiceAccounts.HasSavedSessions", "", StringComparison.Ordinal);
            Check(!System.Text.RegularExpressions.Regex.IsMatch(text, @"\bGoogleVoiceAccounts?\b"));
            Check(!System.Text.RegularExpressions.Regex.IsMatch(text, @"\b(app|Current\))\.GoogleVoice\b"));
        }
        var voiceWindow = Source("src/MessageLink.App/MainWindow.GoogleVoice.cs");
        Check(voiceWindow.Contains("VoiceService.Accounts", StringComparison.Ordinal) && !voiceWindow.Contains("VoiceService.SignOutAsync(", StringComparison.Ordinal) && !voiceWindow.Contains("VoiceService.AddAsync(", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Backends/Services/BackendServices.cs").Contains("AddSingleton<IGoogleVoiceAccounts, GoogleVoiceAccountsPort>()", StringComparison.Ordinal));
        Console.WriteLine("PASS The window manages Google Voice accounts through IGoogleVoiceAccounts");

        // The same for Google Messages: the window names neither GoogleMessagesBackend nor GoogleMediaBackend, and does
        // not reach the concrete backend at all (Restart goes through IHelperRestarter). Its sign-in, pairing, SIM,
        // default SMS app, renumbering and reset paths go through IGoogleMessagesAccount.
        foreach (var path in windowFiles)
        {
            var text = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"//[^\n]*", "");
            Check(!System.Text.RegularExpressions.Regex.IsMatch(text, @"\b(GoogleMessagesBackend|GoogleMediaBackend)\b"));
            Check(!System.Text.RegularExpressions.Regex.IsMatch(text, @"\bGoogleBackend\b"));
        }
        Check(!File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "App.xaml.cs")).Contains("GoogleMedia =>", StringComparison.Ordinal));
        Check(Source("src/MessageLink.App/MainWindow.GoogleReset.cs").Contains("await google.ResetLocalAsync(profile);", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Backends/Services/BackendServices.cs").Contains("AddSingleton<IGoogleMessagesAccount, GoogleMessagesAccountPort>()", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Renumbering.cs").Contains("RenumberedNotice = IGoogleMessagesAccount.RenumberedNotice;", StringComparison.Ordinal));
        Console.WriteLine("PASS The window manages the Google Messages account through IGoogleMessagesAccount");
    }

    // A sentence for a person: no word for how the app is built, and something to do or an outcome, ending a sentence.
    private static bool Plain(string sentence) =>
        sentence.Length > 0 && sentence.TrimEnd().EndsWith('.') &&
        !DeveloperWords.Any(word => sentence.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static int Count(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    // The body of the member that starts with this signature, by matching braces from its first one.
    private static string Body(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0) throw new Exception($"Newcomer sign-in check could not find {signature}");
        var open = source.IndexOf('{', start);
        var depth = 0;
        for (var at = open; at < source.Length; at++)
        {
            if (source[at] == '{') depth++;
            else if (source[at] == '}' && --depth == 0) return source[open..(at + 1)];
        }
        throw new Exception($"Newcomer sign-in check could not end {signature}");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Newcomer sign-in assertion failed at line {line}"); }
}
