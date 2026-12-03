using System.Runtime.CompilerServices;
using MessageLink.App.Services.Move;
using MessageLink.Server.Backup;
using MessageLink.Server.Network;
using MessageLink.Protocol;

// The server page's Needs attention and its Server lines over made-up facts, and the backup standing the page and the
// PC's Settings row share. The page that draws them is walked in ServerPageChecks.
internal static class ServerAttentionChecks
{
    public static void Run()
    {
        Quiet();
        Backup();
        Tailscale();
        Phones();
        Others();
        PcRow();
        Console.WriteLine("PASS Server attention: Needs attention's items in order and each Server line warning exactly when it has one; no backup folder needs attention (left to the setup list while it says so), a reset outranks a restore, Tailscale's last month names the day, which phone states count, and the PC's backup row and failure words agree with the page");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerAttentionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static readonly DateTimeOffset Now = new(2026, 11, 26, 15, 0, 0, TimeSpan.Zero);

    private static readonly TailnetView AllDone = new("Running", Name: "messages-server", Expiry: "off", Lock: "off", Rules: "yours", Users: 1);

    private static readonly ServerBackupStatus Working = new(ServerBackupStates.On, Enabled: true, HasFolder: true, HasPassword: true, LastGood: Now.AddHours(-3), Bytes: 2048);

    // A Linux server with every part, all of it working.
    private static readonly AttentionFacts Fine = new()
    {
        TailnetEnabled = true,
        Tailnet = AllDone,
        PushesOffered = true,
        PushesOn = true,
        PhonesNotified = 1,
        Phones = [new PushPhone("Pixel", PushPhoneStates.On)],
        Backup = Working,
    };

    private static ServerAttention Of(AttentionFacts facts) => new(facts, Now);

    private static string Titles(AttentionFacts facts) => string.Join(" | ", Of(facts).Items.Select(item => item.Title));

    private static ServerLine BackupLine(AttentionFacts facts) => Of(facts).Backup(_ => "3 h ago")!;

    private static void Quiet()
    {
        var fine = Of(Fine);
        Check(fine.Items.Count == 0, Titles(Fine));
        Check(fine.Notifications == new ServerLine("On · 1 phone", false) && fine.RemoteAccess == new ServerLine("Connected", false), fine.Notifications + " " + fine.RemoteAccess);
        Check(BackupLine(Fine) == new ServerLine("3 h ago · 2 KB", false), BackupLine(Fine).ToString());
        // A server with none of the parts has no lines to say and nothing to need.
        var bare = Of(new AttentionFacts());
        Check(bare.Items.Count == 0 && bare.Backup(_ => "") is null && bare.RemoteAccess == new ServerLine("Off", false) && bare.Notifications == new ServerLine("Off", false));
    }

    private static void Backup()
    {
        // No folder needs attention, and the line warns.
        var noFolder = Fine with { Backup = new ServerBackupStatus(ServerBackupStates.NoFolder) };
        Check(Titles(noFolder) == "Backups need a folder" && Of(noFolder).Items[0].Href == "/manage/backups", Titles(noFolder));
        Check(BackupLine(noFolder) == new ServerLine("No folder", true), BackupLine(noFolder).ToString());
        // While the setup list says it, Needs attention leaves it to the list; the line still warns.
        var listed = noFolder with { ChecklistHasBackups = true };
        Check(Of(listed).Items.Count == 0 && BackupLine(listed).Warn, Titles(listed));
        // The list hides only a missing folder: anything else is said in both.
        Check(Titles(Fine with { ChecklistHasBackups = true, Backup = Working with { State = ServerBackupStates.NoPassword, HasPassword = false } }) == "Backups need a password");

        var failing = Fine with { Backup = Working with { State = ServerBackupStates.Failing, Failure = "auth" } };
        Check(Of(failing).Items is [{ Title: "The last backup failed", Detail: "The network share refused the saved sign-in. Enter its credentials again." }], Titles(failing));
        Check(BackupLine(failing) == new ServerLine("Failed", true));
        var stale = Fine with { Backup = Working with { Stale = true } };
        Check(Titles(stale) == "No backup has worked for two days" && BackupLine(stale).Warn);
        var noPassword = Fine with { Backup = Working with { State = ServerBackupStates.NoPassword, HasPassword = false } };
        Check(Titles(noPassword) == "Backups need a password" && BackupLine(noPassword) == new ServerLine("Needs a password", true));

        // Turned off is a choice; running is under way. Neither needs anything.
        foreach (var state in new[] { ServerBackupStates.Off, ServerBackupStates.Running, ServerBackupStates.Restoring, ServerBackupStates.On })
        {
            var facts = Fine with { Backup = Working with { State = state, Enabled = state != ServerBackupStates.Off } };
            Check(Of(facts).Items.Count == 0 && !BackupLine(facts).Warn, state);
        }
        Check(BackupLine(Fine with { Backup = Working with { Enabled = false, State = ServerBackupStates.Off } }).Value == "Off");
        Check(BackupLine(Fine with { Backup = Working with { State = ServerBackupStates.Running } }).Value == "Backing up now");
        Check(BackupLine(Fine with { Backup = Working with { LastGood = null } }).Value == "None yet");

        // A reset or a restore waiting outranks how the backup stands, without the failure's reason under it (a reset
        // beside a restore reads as the reset: ServerBackupChecks).
        var reset = failing with { Waiting = PendingRestore.ResetWaiting };
        Check(Of(reset).Items is [{ Title: "A reset waits for the server to start again", Detail: null }], Titles(reset));
        Check(Of(failing with { Waiting = PendingRestore.PlanWaiting }).Items is [{ Title: "A restore waits for the server to start again", Detail: null }]);
        // Moves left part way keep the server shut, so a page that shows says only how the backup stands.
        Check(Titles(failing with { Waiting = PendingRestore.MovesUnfinished }) == Titles(failing) && Titles(failing with { Waiting = PendingRestore.WaitsForBackup }) == Titles(failing));
        Check(Titles(Fine with { Waiting = PendingRestore.PlanWaiting }) == "A restore waits for the server to start again" && BackupLine(Fine with { Waiting = PendingRestore.PlanWaiting }).Warn);
        // A server without backups has nothing to plan either.
        Check(Of(new AttentionFacts { Waiting = PendingRestore.ResetWaiting }).Items.Count == 0);
    }

    private static void Tailscale()
    {
        Check(Of(Fine with { Tailnet = new TailnetView("NeedsLogin", Login: "https://login.tailscale.com/a/x") }) is { Items: [{ Title: "Tailscale needs signing in", Href: "/manage/tailscale" }], RemoteAccess: { Value: "Signed out", Warn: true } });
        // Approval and expiry warn on the line too, since Needs attention has them.
        Check(Of(Fine with { Tailnet = new TailnetView("NeedsMachineAuth") }) is { Items: [{ Title: "Tailscale needs the server approved" }], RemoteAccess: { Value: "Not connected", Warn: true } });
        // Key expiry left on names the day in its last month, and asks for it off; before that it is a step left.
        var soon = Of(Fine with { Tailnet = AllDone with { Expiry = Now.AddDays(12).ToString("O") } });
        Check(soon is { Items: [{ Title: "Tailscale signs the server out on 8 Dec 2026", Detail: "Disable key expiry in Tailscale to keep it signed in." }], RemoteAccess: { Value: "Connected", Warn: true } }, string.Join(",", soon.Items));
        var later = Of(Fine with { Tailnet = AllDone with { Expiry = Now.AddDays(90).ToString("O") } });
        Check(later is { Items: [{ Title: "Tailscale has a step left", Detail: null }], RemoteAccess.Warn: true }, string.Join(",", later.Items));
        Check(Of(Fine with { Tailnet = null }).RemoteAccess == new ServerLine("Starting", false));
        Check(Of(Fine with { TailnetEnabled = false, Tailnet = null }).RemoteAccess == new ServerLine("Off", false));
    }

    private static void Phones()
    {
        var phones = Fine with
        {
            PhonesNotified = 2,
            Phones = [new PushPhone("Pixel", PushPhoneStates.On), new PushPhone("Galaxy", PushPhoneStates.Failing, 3), new PushPhone("Tablet", PushPhoneStates.MissingApp), new PushPhone("Old", PushPhoneStates.NotSignedUp)],
        };
        Check(Titles(phones) == "Galaxy isn't getting notifications | Tablet isn't getting notifications | Old isn't getting notifications", Titles(phones));
        Check(Of(phones).Notifications == new ServerLine("On · 2 phones", true));
        // With notifications off, no phone is expected to get them.
        Check(Of(phones with { PushesOn = false }) is { Items.Count: 0, Notifications: { Value: "Off", Warn: false } });
        Check(Of(Fine with { PhonesNotified = 0, Phones = [] }).Notifications == new ServerLine("On · no phone yet", false));
    }

    private static void Others()
    {
        var all = Fine with
        {
            Joins = [new JoinRequest("j1", "Work PC", "100.64.0.5", Now, Now.AddMinutes(10), "4821")],
            Unconnected = [new UnconnectedAccount(ServerAccountProviders.Messenger, "Messenger", "Sam", "/signin/messenger?account=a&b"), new UnconnectedAccount(ServerAccountProviders.Instagram, "Instagram", null, null)],
            Tailnet = new TailnetView("NeedsMachineAuth"),
            Phones = [new PushPhone("Galaxy", PushPhoneStates.Failing, 1)],
            Backup = new ServerBackupStatus(ServerBackupStates.NoFolder),
            ChromeSandboxInactive = true,
            HermesKeyRejected = true,
            HermesNoProfile = true,
        };
        var items = Of(all).Items;
        // The page's order: who's asking, accounts, Tailscale, phones, backup, Chrome, Hermes.
        Check(string.Join(",", items.Select(item => item.Kind)) == "join,account,account,tailscale,phone,backup,chrome,hermes", string.Join(",", items.Select(item => item.Kind)));
        Check(items[0] is { Title: "Work PC wants to join", Value: "Code 4821", Href: "/joins/approve?id=j1", Button: "Review" });
        Check(items[1] is { Title: "Messenger isn't connected", Detail: "Sam", Href: "/signin/messenger?account=a&b", Button: "Sign in", Provider: ServerAccountProviders.Messenger });
        // A service this server can't sign in to here gets no button.
        Check(items[2] is { Title: "Instagram isn't connected", Href: null });
        Check(items[5] is { Title: "Backups need a folder" } && items[6] is { Kind: AttentionKinds.Chrome, Href: null } && items[7] is { Title: "Hermes rejected an API key", Provider: ServerAttention.HermesProvider });
        Check(Titles(Fine with { HermesNoProfile = true }) == "An assistant isn't found in Hermes");

        // Drawn: one box under "Needs attention", each address escaped once, and nothing at all when nothing needs the
        // server's owner.
        var html = new System.Text.StringBuilder();
        MessageLink.Server.Network.ServerPage.Attention(html, Of(all));
        var drawn = html.ToString();
        Check(drawn.Contains(">Needs attention</h2>", StringComparison.Ordinal) && drawn.Contains("href=\"/signin/messenger?account=a&amp;b\">Sign in</a>", StringComparison.Ordinal)
            && drawn.Contains("href=\"/joins/approve?id=j1\">Review</a>", StringComparison.Ordinal) && drawn.Contains("class=\"ic hm\"", StringComparison.Ordinal), drawn);
        var none = new System.Text.StringBuilder();
        MessageLink.Server.Network.ServerPage.Attention(none, Of(Fine));
        Check(none.Length == 0, none.ToString());
    }

    // The PC's Settings row shows by the rule Needs attention uses, and says failures in the page's words.
    private static void PcRow()
    {
        var view = new ServerBackupView(ServerBackupPage.Ready, Working);
        Check(!ServerBackupWords.WantsALook(view), "a working backup asked for a look");
        foreach (var (state, stale, wanted) in new[] { (ServerBackupStates.Off, false, false), (ServerBackupStates.Failing, false, true), (ServerBackupStates.NoFolder, false, true), (ServerBackupStates.NoPassword, false, true), (ServerBackupStates.On, true, true), (ServerBackupStates.Running, false, false) })
        {
            var status = Working with { State = state, Stale = stale };
            Check(ServerBackupWords.WantsALook(view with { Status = status }) == wanted, "the row for " + state);
            // Whatever the PC shows, the page's Needs attention shows too (a missing folder aside while the setup list
            // says it).
            Check(Of(Fine with { Backup = status }).Items.Count > 0 == wanted, "the page for " + state);
        }
        Check(!ServerBackupWords.WantsALook(ServerBackupView.Of(ServerBackupPage.NotReached)), "a server that didn't answer asked for a look");
        var failed = ServerBackupWords.Line(Working with { State = ServerBackupStates.Failing, Failure = "share", LastGood = null }, Now);
        Check(failed == "The server's last backup failed. The share or folder wasn't found.", failed);
        Check(ServerBackupStanding.Failure("something new") == "The backup couldn't be written.");
    }
}
