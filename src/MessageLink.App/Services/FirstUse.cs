namespace MessageLink.App.Services;

// The rules behind the one-time notes for someone new to Message Link (MainWindow.FirstRun): the notification the first time
// closing the window leaves it running in the tray; behind the setup pages after the first sign-in (MainWindow.Setup), which
// offer to start with Windows; and behind the welcome a new install opens on (MainWindow.Welcome). No WinUI
// types, so the contract harness links this file.
internal static class FirstUse
{
    // At launch, before any sign-in this run. Each note is recorded as done (true) or still to come (false).
    //
    // The tray note is decided the first time it is read: an install that already has an account saved is not new, so it
    // never sees it. The offer is decided at every launch until it is made: it belongs to the run of the first new sign-in
    // or pairing, so a launch that finds an account saved (an existing install, or a new one whose first sign-in ended
    // before the offer could go up) settles it unasked rather than offer on a restore.
    public static (bool TrayHintShown, bool StartupOffered) AtLaunch(bool? trayHintShown, bool? startupOffered, bool anySavedAccount) =>
        (trayHintShown ?? anySavedAccount, startupOffered == true || anySavedAccount);

    // The tour is offered to a new install only: one that already has an account saved has found its way around.
    public static bool TourAtLaunch(bool? tourShown, bool anySavedAccount) => tourShown ?? anySavedAccount;

    // The setup pages (MainWindow.Setup) keep the Start with Windows offer's rule: they belong to the run of the first new sign-in or
    // pairing, so a launch that finds an account saved settles them unasked. An install that recorded the offer without the setup pages,
    // whose accounts may all be a server's with no session saved here, never sees them either.
    public static bool SetupAtLaunch(bool? setupShown, bool? startupOffered, bool anySavedAccount) =>
        setupShown == true || startupOffered == true || anySavedAccount;

    // Never in a probe or the development preview, whose windows are checked and photographed, nor in the sample, whose preferences go
    // with its folder: the install's own setup stays due for its first real account.
    public static bool SetupOffered(bool setupDue, bool probe, bool sample) => setupDue && !probe && !sample;

    // Whether the tour holds back for the setup pages: once armed they are coming whatever the connections do (one dropping for a moment
    // must not let the tour in first), and before that while an account is connected or, on a client of a server elsewhere (which has no
    // welcome), while the server's accounts are still to arrive.
    public static bool TourHeldForSetup(bool setupOffered, bool setupDue, bool armed, bool anyConnected, bool remoteClient) =>
        setupOffered && setupDue && (armed || anyConnected || remoteClient);

    // Why the setup pages cannot go up yet, or null when they can: as for the offer, and never over the welcome. Over Settings they may,
    // since the sign-in they follow is usually made there.
    public static string? SetupBlocker(bool windowShown, bool dialogOpen, bool signInBusy, bool welcomeShown) =>
        OfferBlocker(windowShown, dialogOpen, signInBusy) ?? (welcomeShown ? "welcome" : null);

    // ---- The welcome (MainWindow.Welcome) ----

    // Where the welcome's line about Message Link on a phone, and the guides to a Message Link Server, lead. The one place it is written.
    public const string Website = "https://wrenchware.github.io/message-link";

    // Done once an account connected or a server was joined, and for good: a later launch with nothing set up (every service signed
    // out) shows the inbox's own "Add an account" instead. An install that has an account saved is past it, as for the offer.
    public static bool WelcomeDoneAtLaunch(bool? welcomeDone, bool anySavedAccount) => welcomeDone == true || anySavedAccount;

    // The welcome is the window's first screen while nothing is set up: no account saved here, not a client of a Message Link Server
    // elsewhere (whose accounts are the server's), and not the sample, which is the inbox of invented conversations the welcome leads to.
    // A PC's own server is no such thing: every new copy runs one from its first launch, before this window, with no account in it.
    public static bool WelcomeShows(bool welcomeDone, bool anySavedAccount, bool serverClient, bool ownServer, bool sample) =>
        !welcomeDone && !anySavedAccount && (!serverClient || ownServer) && !sample;

    // Where something the person asked for and could not have is said: in front of them. Settings and the welcome each hide the
    // conversation list, where the action bar lives, so a refusal put there would not be seen.
    public static NoticePlace NoticeGoes(bool settingsShown, bool welcomeShown) =>
        settingsShown ? NoticePlace.Settings : welcomeShown ? NoticePlace.Welcome : NoticePlace.Inbox;

    // What a request from outside the window (the tray, a jump-list task, the shortcut, a second launch) shows while the welcome is
    // the first screen: Open shows the welcome, Settings shows Settings, and New chat and Search say on whichever is in front that an
    // account comes first. Null: the request's usual action.
    public static WelcomeRequest? WhileWelcome(bool welcome, string? action) => !welcome ? null : action switch
    {
        null => WelcomeRequest.ShowWelcome,
        "settings" => null,
        "new_chat" or "search" or "open_chat" or "unread" => WelcomeRequest.SayAccountFirst,
        _ => null,
    };

    // The words each refusal says, for the entry that asked; the welcome's notice offers Sign in on this PC beside them.
    public static string NeedsAccount(string entry) => entry switch
    {
        "search" => "Connect an account to search your messages.",
        "tour" => "The tour shows your conversation list. Connect an account, or try sample conversations, then take it.",
        "inbox" => "Connect an account first. Your conversations will appear here.",
        _ => "Connect an account to start a chat.",
    };

    // The tour points at the conversation list, so it waits until that list is what is on screen: never over the welcome or Settings.
    // It also comes after the setup pages: while they are due and an account is connected they are about to go up, and the tour waits.
    public static string? TourBlocker(bool welcomeShown, bool settingsShown, bool setupWaiting) =>
        welcomeShown ? "welcome" : setupWaiting ? "setup" : settingsShown ? "settings" : null;

    // Whether launch needs to look for saved accounts at all: once every note is done it never does.
    public static bool NeedsAccountCheck(bool? trayHintShown, bool? startupOffered, bool? setupShown) =>
        trayHintShown is null || startupOffered != true || setupShown != true;

    // The tray note's outcome: shown, or skipped and why. Skipped is as final as shown: it is a one-time note, and one
    // that waited for notifications to come back would arrive long after the close it explains.
    public static string TrayHint(bool notificationsOn, bool paused, bool available) =>
        !notificationsOn ? "skipped_off" : paused ? "skipped_paused" : !available ? "skipped_unavailable" : "show";

    // The notification's click, recognised where activations arrive (WindowsNotifications.Parse): it opens the window.
    public const string TrayHintAction = "trayhint";
    public const string TrayHintArgument = "action=" + TrayHintAction;

    // Why something offered after a sign-in (the setup pages, the tour) cannot go up yet, or null when it can. Never over a
    // dialog or a sign-in still finishing (a sign-in window, a pairing dialog, what follows a connect), and never into a
    // window nobody can see.
    public static string? OfferBlocker(bool windowShown, bool dialogOpen, bool signInBusy) =>
        !windowShown ? "hidden" : dialogOpen ? "dialog" : signInBusy ? "signing_in" : null;

    // How long the window must stay clear before the setup pages go up, so a dialog that follows a connect (a pairing's next
    // step, Messenger's encrypted conversations) is not raced.
    public const int OfferQuietTicks = 2;
    public static readonly TimeSpan OfferTick = TimeSpan.FromSeconds(1);
}

internal enum NoticePlace { Inbox, Welcome, Settings }
internal enum WelcomeRequest { ShowWelcome, SayAccountFirst }
