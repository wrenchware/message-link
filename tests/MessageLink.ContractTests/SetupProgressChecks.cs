using System.Runtime.CompilerServices;
using MessageLink.Server.Network;

// The server page's setup progress over made-up facts: which steps apply, which are done for the walkthrough and for
// the checklist, what is left, and where Continue setup goes back in. The pages themselves are walked in
// ServerFirstRunChecks.
internal static class SetupProgressChecks
{
    public static void Run()
    {
        Steps();
        Tailscale();
        Backups();
        Phones();
        Resume();
        Console.WriteLine("PASS Setup progress: the steps a server shows, done for the walkthrough and the checklist (Tailscale signed in vs nothing left), backups listed only where a server has them, phones joined vs phones notified, and where Continue setup goes back in");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SetupProgressChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // A Linux server with every part, nothing done yet.
    private static readonly SetupFacts Fresh = new() { TailnetEnabled = true, PushesOffered = true, BackupsOffered = true };

    private static string Left(SetupProgress progress) => string.Join(",", progress.ChecklistLeft.Select(item => item.Step));

    private static void Steps()
    {
        var fresh = new SetupProgress(Fresh);
        Check(string.Join(",", fresh.Shown) == "start,accounts,tailscale,notifications,phone,pc,backups" && fresh.Number("phone") == 5 && fresh.Number("start") == 1, string.Join(",", fresh.Shown));
        Check(Left(fresh) == "tailscale,accounts,notifications,phone,pc,backups", "the checklist keeps its own order: " + Left(fresh));
        Check(fresh.Before("start") is null && fresh.After("backups") is null && fresh.After("tailscale") == "notifications", "Back and Next");
        Check(fresh.DoneInWalkthrough("start") && !fresh.ChecklistLeft.Any(item => item.Step == "start"), "the first step is done and never listed");
        Check(fresh.PhoneWaitsForNotifications && !fresh.NoPhone, "a phone waits for notifications");

        // No notifications offered: their step goes, the phone's stays and doesn't wait.
        var noPush = new SetupProgress(Fresh with { PushesOffered = false });
        Check(!noPush.Applies("notifications") && noPush.Applies("phone") && !noPush.PhoneWaitsForNotifications && noPush.Shown.Length == 6 && !Left(noPush).Contains("notifications"), string.Join(",", noPush.Shown));

        // "I don't use a phone": both phone steps pass until notifications are on, which brings them back.
        var noPhone = new SetupProgress(Fresh with { NoPhoneSaid = true });
        Check(noPhone.NoPhone && !noPhone.Applies("phone") && !noPhone.Applies("notifications") && noPhone.Number("pc") == 4 && noPhone.Shown.Length == 5
            && noPhone.Before("pc") == "tailscale" && noPhone.After("tailscale") == "pc" && noPhone.Number("phone") == 0, string.Join(",", noPhone.Shown));
        Check(Left(noPhone) == "tailscale,accounts,pc,backups", Left(noPhone));
        var turnedOn = new SetupProgress(Fresh with { NoPhoneSaid = true, PushesOn = true });
        Check(!turnedOn.NoPhone && turnedOn.Applies("phone") && turnedOn.Applies("notifications") && turnedOn.DoneInWalkthrough("notifications") && turnedOn.DoneInChecklist("notifications"), "notifications turned on");

        // A PC's server joins others through Tailscale alone: no phone, notifications or PC until it is running with a
        // name.
        var desktop = new SetupProgress(Fresh with { DesktopTrust = true, TailnetSignedIn = true, Devices = 1 });
        Check(desktop.DesktopJoinUnavailable && string.Join(",", desktop.Shown) == "start,accounts,tailscale,backups" && Left(desktop) == "tailscale,accounts,backups", Left(desktop));
        Check(desktop.PcsJoined == 1 && !desktop.DoneInWalkthrough("pc"), "a PC's step done where no PC can join");
        var reachable = new SetupProgress(Fresh with { DesktopTrust = true, TailnetSignedIn = true, TailnetReachable = true });
        Check(!reachable.DesktopJoinUnavailable && reachable.Shown.Length == 7, "reachable through Tailscale");

        // Accounts: none read counts as none.
        Check(!fresh.DoneInWalkthrough("accounts") && new SetupProgress(Fresh with { Accounts = 2 }).DoneInChecklist("accounts"), "accounts");
    }

    // Signed in is enough for the walkthrough to go on; the checklist keeps its line until nothing is left on
    // Tailscale's side.
    private static void Tailscale()
    {
        var signedIn = new SetupProgress(Fresh with { TailnetSignedIn = true });
        Check(signedIn.DoneInWalkthrough("tailscale") && !signedIn.DoneInChecklist("tailscale") && Left(signedIn).StartsWith("tailscale,", StringComparison.Ordinal), "signed in, a step left");
        var allDone = new SetupProgress(Fresh with { TailnetSignedIn = true, TailnetAllDone = true });
        Check(allDone.DoneInWalkthrough("tailscale") && allDone.DoneInChecklist("tailscale") && !Left(allDone).Contains("tailscale"), "nothing left");
        Check(!fresh().DoneInWalkthrough("tailscale") && !fresh().DoneInChecklist("tailscale"), "signed out");
        Check(new SetupProgress(Fresh).ChecklistLeft[0].Title == "Reach it away from home with Tailscale"
            && new SetupProgress(Fresh with { TailnetEnabled = false }).ChecklistLeft[0].Title == "Reach it away from home", "the line's title");
        static SetupProgress fresh() => new(Fresh);
    }

    // Backups: listed with what is left until a good one exists; a server without them lists nothing it could never
    // clear.
    private static void Backups()
    {
        var noFolder = new SetupProgress(Fresh).ChecklistLeft.Single(item => item.Step == "backups");
        Check(noFolder.Detail == "Backups need a folder. " + SetupProgress.MapBackups && noFolder.Title == "Back up the server", noFolder.Detail);
        var folder = new SetupProgress(Fresh with { BackupsFolder = true });
        Check(folder.ChecklistLeft.Single(item => item.Step == "backups").Detail is null && !folder.DoneInWalkthrough("backups"), "a folder, no backup yet");
        var good = new SetupProgress(Fresh with { BackupsFolder = true, BackupGood = true });
        Check(good.DoneInWalkthrough("backups") && good.DoneInChecklist("backups") && !Left(good).Contains("backups"), "a good backup");

        var none = new SetupProgress(Fresh with { BackupsOffered = false });
        Check(!Left(none).Contains("backups") && none.Applies("backups") && none.Left("backups") is { Length: > 0 } && !none.DoneInWalkthrough("backups"),
            "a server without backups still lists them: " + Left(none));
        // With everything else done, its checklist clears.
        var finished = new SetupProgress(new SetupFacts
        {
            TailnetEnabled = true, TailnetSignedIn = true, TailnetReachable = true, TailnetAllDone = true, Accounts = 1, PushesOffered = true, PushesOn = true,
            Devices = 2, PhonesSignedUp = 1, PhonesNotified = 1,
        });
        Check(finished.ChecklistLeft.Count == 0 && finished.Resume(null) is null && finished.Resume("start") is null, Left(finished));
    }

    // Phones joined (setup's count) and phones notified (the Server card's) are two facts, not one.
    private static void Phones()
    {
        // The registry's sign-ups or the tailnet's phones, whichever says more, never more than the devices; the rest
        // are PCs.
        var tailnetOnly = new SetupProgress(Fresh with { Devices = 3, TailnetPhones = 2, PhonesSignedUp = 1, PhonesNotified = 1, PushesOn = true });
        Check(tailnetOnly.PhonesJoined == 2 && tailnetOnly.PcsJoined == 1 && tailnetOnly.PhonesNotified == 1, "a phone on the tailnet that never signed up has joined but isn't notified");
        Check(tailnetOnly.DoneInWalkthrough("phone") && tailnetOnly.DoneInWalkthrough("pc") && !Left(tailnetOnly).Contains("phone") && !Left(tailnetOnly).Contains("pc"), Left(tailnetOnly));
        var capped = new SetupProgress(Fresh with { Devices = 1, TailnetPhones = 3 });
        Check(capped.PhonesJoined == 1 && capped.PcsJoined == 0 && !capped.DoneInWalkthrough("pc"), "more phones than devices");
        // A phone whose token Google dropped is still counted by the card (failing) after the registry let it go.
        var dropped = new SetupProgress(Fresh with { Devices = 1, PhonesSignedUp = 0, PhonesNotified = 1, PushesOn = true });
        Check(dropped.PhonesJoined == 0 && dropped.PhonesNotified == 1, "a dropped phone");
        Check(!dropped.NotificationsReachPhone && tailnetOnly.NotificationsReachPhone, "notifications reach a phone once one signed up");
    }

    // Continue setup: the screen last opened, or the next one left after it, or the first left; step 1 always where it
    // was left.
    private static void Resume()
    {
        var progress = new SetupProgress(Fresh with { Accounts = 1, TailnetSignedIn = true, TailnetAllDone = true });
        Check(progress.Resume(null) == "notifications" && progress.Resume("start") == "start" && progress.Resume("accounts") == "notifications"
            && progress.Resume("phone") == "phone" && progress.Resume("backups") == "backups", "resume");
        // Left after the last screen opened goes round to the first left; the checklist's order doesn't change where it
        // goes.
        var onlyEarly = new SetupProgress(Fresh with { Accounts = 1, PushesOn = true, Devices = 2, PhonesSignedUp = 1, BackupsFolder = true, BackupGood = true });
        Check(onlyEarly.Resume("backups") == "tailscale" && onlyEarly.Resume(null) == "tailscale", onlyEarly.Resume("backups"));
        var accountsAndTailscale = new SetupProgress(Fresh with { PushesOn = true, Devices = 2, PhonesSignedUp = 1, BackupsFolder = true, BackupGood = true });
        Check(accountsAndTailscale.Resume(null) == "accounts" && Left(accountsAndTailscale) == "tailscale,accounts", "the walkthrough's order: " + accountsAndTailscale.Resume(null));
    }
}
