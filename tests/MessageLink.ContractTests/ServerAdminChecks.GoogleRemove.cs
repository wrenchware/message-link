using MessageLink.Core.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Protocol;
using static TestKit;

// Google Messages is removed on the server's page, Windows and Linux alike (GoogleRemoveChecks has the backend's half).
// Run from RunAsync.
internal static partial class ServerAdminChecks
{
    private static async Task GoogleRemoveAsync()
    {
        var lines = new List<string>();
        var ended = new List<string>();
        var paired = true;
        var removals = 0;
        var windows = new MessageLink.Server.Windows.WindowsServerAdmin(new MessageLink.Server.Windows.WindowsServerAdmin.Parts("1.2.3", DateTimeOffset.UnixEpoch,
            new Messenger(), new Instagram(), new Voice(), () => paired, () => false, lines.Add,
            Health: scope => scope == ProviderScopes.Google && paired ? AccountHealth.OfGoogle(GoogleLink.PhoneUnavailable) : AccountHealth.NotSetUp,
            GoogleRemove: _ => { removals++; paired = false; return Task.FromResult(GoogleMessagesBackend.Removal.NotConnected); }))
        { Ended = (account, key) => ended.Add(account + ":" + key) };
        Check((await windows.AccountsAsync()).Single() is { Provider: ServerAccountProviders.GoogleMessages, Removable: true }, "Google Messages is not offered for removal");
        Check((await windows.RemoveAccountAsync(ServerAccountProviders.GoogleMessages, null)).Removed && removals == 1, "Google Messages was not removed");
        Check(ended.SequenceEqual(["google-reset:"]), "the server's history of Google Messages was kept");
        Check(lines.Contains("server account remove provider=google-messages outcome=removed phone=not_connected"), "the removal was not logged");
        Check(!(await windows.RemoveAccountAsync(ServerAccountProviders.GoogleMessages, null)).Removed && removals == 1, "an unpaired Google Messages was removed again");

        using var rig = new Rig();
        var linuxRemovals = 0;
        var linuxEnded = new List<string>();
        var linux = rig.With(parts => parts with { GoogleRemove = _ => { linuxRemovals++; rig.GooglePaired = false; return Task.FromResult(GoogleMessagesBackend.Removal.Unpaired); } });
        linux.Ended = (account, key) => linuxEnded.Add(account + ":" + key);
        Check((await linux.AccountsAsync()).First() is { Provider: ServerAccountProviders.GoogleMessages, Removable: true }, "Google Messages is not offered for removal on Linux");
        Check((await linux.RemoveAccountAsync(ServerAccountProviders.GoogleMessages, null)).Removed && linuxRemovals == 1 && linuxEnded.SequenceEqual(["google-reset:"]),
            "Linux did not remove Google Messages");
        Check(rig.Lines.All.Contains("server account remove provider=google-messages outcome=removed phone=unpaired"), "the Linux removal was not logged");
        // A server that runs no Google Messages offers nothing to remove.
        var bare = rig.With(parts => parts with { GoogleRuns = false, GoogleRemove = _ => Task.FromResult("") });
        var refused = false;
        try { await bare.RemoveAccountAsync(ServerAccountProviders.GoogleMessages, null); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused, "a server without Google Messages removed it");
        Console.WriteLine("PASS Google Messages is offered for removal on the Windows and Linux servers' pages, asks the backend once, and the server's history of it goes");
    }
}
