namespace MessageLink.App.Services.Move;

/// <summary>Everything the Message Link Server screen and its card say, in one place so that it can be read (and checked) as a person reads it.</summary>
internal static class ServerWords
{
    public const string Title = "Message Link Server";
    public const string RowNotSetUp = "Use your own Message Link Server.";
    public static string RowConnected(string? server) => server is null ? "Connected to your Message Link Server." : $"Connected to {server}.";
    public static string RowJoined(string? server) => server ?? "Your Message Link Server";

    // ---- Not set up: ask to join, or a pairing code ----
    public const string NotSetUp = "A Message Link Server is a small program you run at home, so Message Link stays connected all day. Enter its address, then approve this PC on the server's page.";
    public const string NotSetUpNote = "Have a line from the server's Add a PC? Paste it into Address.";
    public const string NotSetUpNewCopyNote = "Once this PC has joined, Message Link opens again using that server instead of its built-in one. Have a line from the server's Add a PC? Paste it into Address.";
    // Said once a pasted line or link filled in the three.
    public const string PastedNote = "The address, fingerprint and pairing code are filled in from what you pasted. Check the fingerprint is the server's, then choose Connect.";
    public const string AskToJoin = "Connect";
    public const string UseCode = "Use a pairing code instead";
    public const string UseJoin = "Approve on the server's page instead";
    public const string CodeNote = "Enter the server's fingerprint and a pairing code from its page.";
    public const string Connect = "Connect";
    public const string Cancel = "Cancel";
    public const string Close = "Close";
    public const string AddressHeader = "Address";
    public const string AddressHint = "server.lan:8787";
    public const string FingerprintHeader = "Fingerprint";
    public const string CodeHeader = "Pairing code";
    public const string Asking = "Asking the server…";
    public const string Waiting = "Waiting for approval";
    public const string WaitingBody = "Approve this PC on the server's page, open in your browser. Check that it shows this code:";
    public const string WaitingBodyTailscale = "Approve this PC on your server's page. Check that it shows this code:";
    public const string OpenJoinPage = "Open the server's page";
    public const string WaitingNote = "The request holds for 10 minutes. Cancel stops asking.";
    public const string Approved = "Approved";
    public const string FinishBody = "Approved. Paste or type the finish code from the server's page.";
    public const string FinishHeader = "Finish code";
    public const string FinishWrong = "That code doesn't match. Check it on the server's page and enter it again.";
    public const string FinishButton = "Finish";
    public const string FinishNote = "The code works for 5 minutes. Cancel stops joining.";

    // ---- A server is named: Connections › Server ----
    public const string ScreenTitle = "Server";
    public const string StateConnected = "Connected";
    public const string StateNotConnected = "Not connected";
    // Why this PC isn't connected to its server (ServerConnectionState): what the person does about it, or that it waits.
    public const string StateConnecting = "Connecting…";
    public const string StateNeedsUpdate = "Server needs an update";
    public const string StateSignInAgain = "Sign in again";
    public const string StateUnreachable = "Can't reach the server";
    public const string StateUpdateApp = "Message Link needs an update";
    public const string StateSetUpAgain = "Server was set up again";
    public const string Forget = "Forget this server";
    public const string ForgetBody = "This PC stops using this server.";
    public const string ForgetButton = "Forget";
    public const string ManageTitle = "Manage the server";
    public const string ManageBody = "Accounts, devices, backups and notifications, on the server's page in your browser.";
    // A server's other names, or new hardware: its certificate proves it is the same server, so only the address changes and the pairing stays.
    public const string ChangeAddressBody = "The new address has to answer as this same server. This PC stays paired.";
    public const string ChangeAddressButton = "Change";
    public const string Checking = "Checking the address…";
    public const string RestartNow = "Restart now";
    // For a PC the server's page removed, which keeps the server it joined.
    public const string PairAgainTitle = "Pair this PC again";
    public const string PairAgainBody = "If the server removed this PC, make a pairing code on the server's page and enter it here.";
    public const string PairAgainHeader = "Pairing code";
    public const string PairAgainButton = "Pair again";
    public const string PairedAgain = "Paired again.";
    public const string PairAgainFailed = "Message Link couldn't reach the server, so nothing was changed.";

    // ---- This PC runs its own Message Link Server ----
    public static string RowOwnServer(string? server) => server is null ? "This PC runs its own Message Link Server." : $"This PC runs its own Message Link Server ({server}).";
    public const string OpenServerPage = "Manage the server. Opens its page in your browser.";
    // This PC's own server's page opens in Message Link's window (ServerPageWindow), not the browser.
    public const string ManageBodyHere = "Accounts, devices, backups and notifications, on the server's page.";
    public const string OpenServerPageHere = "Manage the server. Opens its page.";
    // A new copy with nothing set up (ServerSetup.ForNewCopy): the server it already runs first, and a server elsewhere behind an expander.
    public const string OwnServerTitle = "This PC's server";
    public const string OwnServerBody = "Message Link Server runs on this PC and keeps your accounts connected while the PC is on. Connect them on its page.";
    public const string OpenPageButton = "Open server page";
    public const string ElsewhereTitle = "Use a server elsewhere";
    public const string ElsewhereBody = "Join a Message Link Server you already run at home instead.";

    public const string Busy = "Finish what Message Link is doing, then try again.";

    // ---- Tailscale on this PC: the phone's words, with "this PC" for "this phone" ----
    public const string ConnectedAtHome = "Connected at home";
    public const string ConnectedThroughTailscale = "Connected through Tailscale";
    public const string TailscaleTitle = "Tailscale";
    public const string TailscaleIntro = "Reach your server away from home. Sign in with the Tailscale account your server uses. Message Link runs Tailscale itself, so you don't need the Tailscale app.";
    public const string TailscaleSignIn = "Sign in to Tailscale";
    public const string TailscaleStarting = "Starting Tailscale…";
    public const string TailscaleFinishSignIn = "Finish signing in to Tailscale in your browser.";
    public const string TailscaleOpenSignIn = "Open the sign-in page";
    public const string TailscaleApprove = "Your Tailscale network asks for new devices to be approved. Approve this PC in Tailscale's admin console, under Machines.";
    public const string TailscaleOpenAdmin = "Open the admin console";
    public const string TailscaleLock = "Your Tailscale network uses Tailnet Lock. On a device that can sign, run this:";
    public static string TailscaleLockCommand(string nodeKey) => $"tailscale lock sign {nodeKey}";
    public const string TailscaleCopy = "Copy";
    public const string TailscaleCopied = "Copied";
    public const string TailscaleAccount = "Account";
    public const string TailscaleThisPc = "This PC's name";
    public const string TailscaleConnection = "Connection to your server";
    public const string TailscaleAtHome = "At home";
    public const string TailscaleDirect = "Direct (fastest)";
    public const string TailscaleRelayed = "Through Tailscale's relay (slower)";
    public const string TailscaleNotConnected = "Not connected yet";
    public const string TailscaleStaySignedIn = "Stay signed in";
    public const string TailscaleExpiryOff = "Yes. Key expiry is off";
    public static string TailscaleExpires(string date) => $"Tailscale signs this PC out on {date}.";
    public const string TailscaleOpenMachine = "Open this PC in Tailscale";
    // Tailscale's admin console: a machine's page has a Machine settings button whose menu says Disable key expiry while it's on
    // (Enable key expiry once it's off). Drawn under the link (TailscaleConsoleHint), so the person knows what to look for there.
    public const string TailscaleExpiryWhere = "On the page that opens:";
    public const string TailscaleMachineSettings = "Machine settings";
    public const string TailscaleDisableExpiry = "Disable key expiry";
    public const string TailscaleExpiryHint = "On the page that opens, choose Machine settings, then Disable key expiry.";
    // The setup step's own words, beside its picture of how Tailscale connects the two (SetupView's AnywhereMap).
    public const string AnywhereIntro = "Away from home, this PC reaches your server over WireGuard, encrypted end to end and direct wherever the network allows. Tailscale introduces your devices to each other and can't read your messages.";
    public const string AnywhereSignInNote = "Sign in with the Tailscale account your server uses. Message Link runs Tailscale itself, so you don't need the Tailscale app.";
    public const string AnywhereKeepSignedIn = "Keep this PC signed in";
    public const string AnywhereSignedIn = "This PC is signed in to Tailscale.";
    public const string AnywhereDone = "This PC is signed in to Tailscale and stays signed in.";
    public const string TailscaleUseAnother = "Use another account";
    public const string TailscaleSignOut = "Sign out";
    public const string TailscaleSignOutTitle = "Sign out of Tailscale?";
    public const string TailscaleSignOutBody = "This PC leaves your Tailscale network and reaches your Message Link Server only at home until you sign in again.";
    public const string TailscaleLooking = "Looking for your server…";
    public static string TailscaleFound(string server) => $"Found {server} on your Tailscale network";
    public const string TailscaleNotFound = "There's no Message Link Server on your Tailscale network that this PC can reach. Check that the server's Tailscale is on, and signed in to the same account as this PC.";
    public const string TailscaleLookAgain = "Look again";
    public const string TailscaleFindAgain = "Find the server again";
    public static string TailscaleOtherAccount(string pc, string server) => $"This PC is signed in to Tailscale as {pc}; your server belongs to {server}.";
    public const string TailscaleCouldNotStart = "Tailscale couldn't start on this PC.";
    public const string TailscaleAdminConsole = "https://login.tailscale.com/admin/machines";

    // ---- Connections' server card: which network carries the connection, what stops Tailscale, and the row that offers it ----
    public const string RowLocalNetwork = "Connected · Local network";
    public const string RowTailscale = "Connected · Tailscale";
    public const string RowTailscaleRelay = "Connected · Tailscale relay";
    public const string RowSignInAgain = "Not connected · Sign in to Tailscale";
    public const string RowApprove = "Not connected · Approve this PC in Tailscale";
    public const string RowSignForLock = "Not connected · Sign this PC for Tailnet Lock";
    public const string RowServerNotOnTailscale = "Not connected · Server not on Tailscale";
    public const string RowNeedsUpdate = "Not connected · Server needs an update";
    public const string RowUpdateApp = "Not connected · Message Link needs an update";
    public const string RowServerSignInAgain = "Not connected · Sign in again";
    public const string RowSetUpAgain = "Not connected · Server was set up again";
    public const string RowUnreachable = "Not connected · Can't reach the server";
    // The window's connection notice while it can't reach the server it uses, or the server turned it away.
    public const string BannerNeedsUpdate = "Your Message Link Server needs an update. Settings → Connections shows more.";
    public const string BannerUpdateApp = "Update Message Link to reach your Message Link Server. Settings → Connections shows more.";
    public const string BannerSignInAgain = "Sign in to your Message Link Server again: Settings → Connections.";
    public const string BannerSetUpAgain = "Your Message Link Server was set up again. Forget it and join it again: Settings → Connections.";
    public const string BannerUnreachable = "Can't reach your Message Link Server. Settings → Connections shows more.";

    /// <summary>
    /// The words for a connection to the server that isn't up, from one decision, so the Server screen's state, the Connections row and the window's notice say
    /// the same: still making the first connection (no notice), a server or an app behind the other, a device to sign in again, a server set up again (pairing
    /// again can't help: it trusts the old certificate), or a server out of reach.
    /// </summary>
    public static (string State, string Row, string? Banner) NotConnected(MessageLink.Protocol.ServerConnectionState state) => state switch
    {
        { Phase: MessageLink.Protocol.ServerConnectionPhase.Connecting } => (StateConnecting, StateConnecting, null),
        { Refusal: MessageLink.Protocol.ServerRefusal.ServerOutdated } => (StateNeedsUpdate, RowNeedsUpdate, BannerNeedsUpdate),
        { Refusal: MessageLink.Protocol.ServerRefusal.AppOutdated } => (StateUpdateApp, RowUpdateApp, BannerUpdateApp),
        { Refusal: MessageLink.Protocol.ServerRefusal.DeviceToken } => (StateSignInAgain, RowServerSignInAgain, BannerSignInAgain),
        { Refusal: MessageLink.Protocol.ServerRefusal.Certificate } => (StateSetUpAgain, RowSetUpAgain, BannerSetUpAgain),
        _ => (StateUnreachable, RowUnreachable, BannerUnreachable),
    };

    /// <summary>The window's connection notice; none while connected.</summary>
    public static string? BannerFor(MessageLink.Protocol.ServerConnectionState state) => state.IsConnected ? null : NotConnected(state).Banner;
    public const string AnywhereTitle = "Reach your server from anywhere";
    public const string AnywhereSetUp = "Set up";
    public const string AnywhereHide = "Hide";

    /// <summary>Every sentence above and in <see cref="ConnectResult"/> and <see cref="JoinResult"/>, for a check that none says what a person should not read.</summary>
    public static IEnumerable<string> All()
    {
        string[] fixedText = [Title, RowNotSetUp, RowConnected("host:1"), RowJoined("host:1"), NotSetUp, NotSetUpNote, AskToJoin, UseCode, UseJoin, CodeNote, Connect, Cancel,
            Close, AddressHeader, AddressHint, FingerprintHeader, CodeHeader, Asking, Waiting, WaitingBody, WaitingBodyTailscale, WaitingNote, Approved, FinishBody, FinishHeader, FinishWrong, FinishButton,
            FinishNote, ScreenTitle, StateConnected, StateNotConnected, StateConnecting, StateNeedsUpdate, StateUpdateApp, StateSignInAgain, StateSetUpAgain, StateUnreachable, Forget, ForgetBody, ForgetButton, ManageTitle, ManageBody, PairAgainTitle, PairAgainBody, PairAgainHeader, PairAgainButton, PairedAgain, PairAgainFailed, ChangeAddressBody, ChangeAddressButton, Checking, RestartNow,
            Busy, PastedNote, RowOwnServer("127.0.0.1:8787"),
            OpenServerPage, NotSetUpNewCopyNote, OpenJoinPage, ManageBodyHere, OpenServerPageHere, OwnServerTitle, OwnServerBody, OpenPageButton, ElsewhereTitle, ElsewhereBody,
            ConnectedAtHome, ConnectedThroughTailscale, TailscaleTitle, TailscaleIntro, TailscaleSignIn, TailscaleStarting, TailscaleFinishSignIn, TailscaleOpenSignIn, TailscaleApprove,
            TailscaleOpenAdmin, TailscaleLock, TailscaleLockCommand("nodekey:1"), TailscaleCopy, TailscaleCopied, TailscaleAccount, TailscaleThisPc, TailscaleConnection, TailscaleAtHome,
            TailscaleDirect, TailscaleRelayed, TailscaleNotConnected, TailscaleStaySignedIn, TailscaleExpiryOff, TailscaleExpires("1 May 2027"), TailscaleOpenMachine,
            TailscaleExpiryWhere, TailscaleMachineSettings, TailscaleDisableExpiry, TailscaleExpiryHint, AnywhereIntro, AnywhereSignInNote, AnywhereKeepSignedIn, AnywhereSignedIn, AnywhereDone,
            TailscaleUseAnother, TailscaleSignOut, TailscaleSignOutTitle, TailscaleSignOutBody, TailscaleLooking, TailscaleFound("messagelink-server"), TailscaleNotFound,
            TailscaleLookAgain, TailscaleFindAgain, TailscaleOtherAccount("a@example.com", "b@example.com"), TailscaleCouldNotStart,
            RowLocalNetwork, RowTailscale, RowTailscaleRelay, RowSignInAgain, RowApprove, RowSignForLock, RowServerNotOnTailscale, RowNeedsUpdate, RowUpdateApp, RowServerSignInAgain, RowSetUpAgain, RowUnreachable, BannerNeedsUpdate, BannerUpdateApp, BannerSignInAgain, BannerSetUpAgain, BannerUnreachable, AnywhereTitle, AnywhereSetUp, AnywhereHide];
        return fixedText.Concat(Enum.GetValues<ConnectOutcome>().Select(outcome => new ConnectResult(outcome).Sentence))
            .Concat(Enum.GetValues<JoinOutcome>().Select(outcome => new JoinResult(outcome).Sentence))
            .Concat(Enum.GetValues<AddressOutcome>().Select(ServerSetup.AddressSentence));
    }
}
