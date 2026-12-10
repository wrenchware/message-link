using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Server.Backup;
using MessageLink.Server.Network;

// Choosing where backups go: the Backups card's Location line, the Backup location screen, the server's folders and a
// file server's shares and folders in one browser look. A file server's sign-in stays in the server under a random id
// and never reaches a page, an address or the log, and the share in use is browsed with its saved sign-in, never typed
// again. Every screen is its own address, so it works with no script; the walkthrough's place is kept throughout.
internal static partial class ServerPageChecks
{
    private static async Task BackupBrowseAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-page-browse-" + Guid.NewGuid().ToString("N"));
        var paths = new ServerBackupPaths(Path.Combine(root, "server-data"), Path.Combine(root, "server-keys"));
        Directory.CreateDirectory(paths.Data);
        Directory.CreateDirectory(Path.Combine(root, "Backups"));
        // The service's own clock: a refused sign-in holds the next for 30 seconds, which the check steps past.
        var serviceClock = new ManualClock(new(2026, 10, 13, 12, 0, 0, TimeSpan.Zero));
        var fileServer = new MadeUpFileServer();
        var service = new ServerBackupService(paths, new StateImportChecks.Protector(), null, null, "9.9.9", _ => { }, serviceClock) { FileServer = fileServer };
        var asked = fileServer.Asked;
        var madeOnShare = fileServer.Made;
        var backups = new ServerPageBackups(service, _ => Task.FromResult(0), _ => Task.FromResult((0, 0, false)), _ => false);
        try
        {
            await using var site = await Site.StartAsync(Password, backups: backups);
            var (other, _) = await SignedInAsync(site);
            var (cookie, token) = await SignedInAsync(site);
            string Encoded(string text) => Uri.EscapeDataString(text);
            string Href(string address) => "href=\"" + WebUtility.HtmlEncode(address) + "\"";

            // The walkthrough's card: the Location line opens the location screen in the walkthrough, and its two ways
            // keep the walkthrough's place.
            var (_, card) = await site.GetAsync("/welcome?step=backups", cookie);
            Check(card.Contains(Href("/backups/location?from=steps"), StringComparison.Ordinal) && card.Contains(">Not set<", StringComparison.Ordinal), "the walkthrough's Location line");
            var (_, location) = await site.GetAsync("/backups/location?from=steps", cookie);
            Check(location.Contains(Href("/backups/browse?from=steps"), StringComparison.Ordinal) && location.Contains(Href("/backups/connect?from=steps"), StringComparison.Ordinal)
                && location.Contains("<div class=\"choice\">", StringComparison.Ordinal), "the walkthrough's location screen");

            // A folder: the path as links (the start, the drive, each folder on the way), its folders, New folder, and
            // a bar naming the folder Use this folder chooses.
            File.WriteAllText(Path.Combine(root, "Backups", "Message Link backup.msgbackup"), "x");
            var (_, page) = await site.GetAsync("/backups/browse?path=" + Encoded(root) + "&from=steps", cookie);
            Check(page.Contains(">Backups<", StringComparison.Ordinal) && page.Contains(Href("/backups/browse?path=" + Encoded(Path.Combine(root, "Backups")) + "&from=steps"), StringComparison.Ordinal)
                && !page.Contains("server-data", StringComparison.Ordinal), "the folder's folders");
            Check(page.Contains("<nav class=\"crumbs\"", StringComparison.Ordinal) && page.Contains(Href("/backups/browse?from=steps") + (OperatingSystem.IsWindows() ? ">This PC</a>" : ">This server</a>"), StringComparison.Ordinal)
                && page.Contains(Href("/backups/browse?path=" + Encoded(Path.GetDirectoryName(root)!) + "&from=steps"), StringComparison.Ordinal)
                && page.Contains("<span class=\"here\" aria-current=\"location\">" + WebUtility.HtmlEncode(Path.GetFileName(root)) + "</span>", StringComparison.Ordinal)
                && !page.Contains(">Up<", StringComparison.Ordinal), "the path's links");
            Check(page.Contains("<details class=\"mkd\"><summary>", StringComparison.Ordinal) && Regex.IsMatch(page, "<form method=\"post\" action=\"/backups/browse\" class=\"mk\">.*?name=\"path\" value=\"" + Regex.Escape(WebUtility.HtmlEncode(root)) + "\""),
                "no New folder at the top of the list");
            Check(Regex.IsMatch(page, "<div class=\"usebar\"><div class=\"to\"><small>Backups go to</small><span>" + Regex.Escape(WebUtility.HtmlEncode(root)) + "</span></div><form method=\"post\" action=\"/backups\">.*?name=\"from\" value=\"steps\".*?name=\"folder\" value=\""
                + Regex.Escape(WebUtility.HtmlEncode(root)) + "\".*?name=\"via\" value=\"browse\".*?Use this folder</button><a class=\"cancel\" href=\"/welcome\\?step=backups#backups\">Cancel</a>"), "no bar naming the folder shown");
            Check(!page.Contains("aria-label=\"Back to", StringComparison.Ordinal) && !page.Contains("class=\"found\"", StringComparison.Ordinal), "the walkthrough's browser");
            // Backups found here, in a folder that holds one.
            var (_, holding) = await site.GetAsync("/backups/browse?path=" + Encoded(Path.Combine(root, "Backups")), cookie);
            Check(holding.Contains("1 Message Link backup is in this folder, from ", StringComparison.Ordinal) && holding.Contains("aria-label=\"Back to Backup location\"", StringComparison.Ordinal), "backups found here");

            // A new folder by name opens it; a name with a separator is refused there.
            var made = await site.PostAsync("/backups/browse", new Dictionary<string, string> { ["form"] = token, ["path"] = root, ["name"] = "Message Link", ["from"] = "steps" }, cookie);
            Check(made.Response.Headers.Location?.OriginalString == "/backups/browse?path=" + Encoded(Path.Combine(root, "Message Link")) + "&from=steps"
                && Directory.Exists(Path.Combine(root, "Message Link")), "a new folder wasn't made and opened");
            var badName = await site.PostAsync("/backups/browse", new Dictionary<string, string> { ["form"] = token, ["path"] = root, ["name"] = "a/b" }, cookie);
            Check(badName.Response.StatusCode == HttpStatusCode.BadRequest && badName.Body.Contains("Enter a folder name", StringComparison.Ordinal) && !Directory.Exists(Path.Combine(root, "a")));
            // A file with the name is said, not taken for a folder.
            File.WriteAllText(Path.Combine(root, "notes"), "x");
            var overFile = await site.PostAsync("/backups/browse", new Dictionary<string, string> { ["form"] = token, ["path"] = root, ["name"] = "notes" }, cookie);
            Check(overFile.Response.StatusCode == HttpStatusCode.BadRequest && overFile.Body.Contains("A file already has that name here", StringComparison.Ordinal), "a new folder over a file");
            // A device path (\\?\C:\…) is another spelling of the server's own folder: refused, not browsed.
            if (OperatingSystem.IsWindows())
            {
                var (_, device) = await site.GetAsync("/backups/browse?path=" + Encoded(@"\\?\" + paths.Data), cookie);
                Check(device.Contains("Enter the full folder path", StringComparison.Ordinal) && !device.Contains("name=\"via\"", StringComparison.Ordinal), "a device path to the server's own folder");
            }

            // The start: the drives with their free space, Use shown but not usable, and the bar saying what to do. The
            // server's own folder is refused.
            var (_, start) = await site.GetAsync("/backups/browse", cookie);
            Check(start.Contains("<button type=\"button\" disabled>Use this folder</button>", StringComparison.Ordinal) && !start.Contains("name=\"do\" value=\"folder\"", StringComparison.Ordinal)
                && !start.Contains("class=\"mkd\"", StringComparison.Ordinal), "the start's bar");
            if (OperatingSystem.IsWindows())
                Check(start.Contains("Open a drive, then the folder for your backups.", StringComparison.Ordinal) && start.Contains(Href("/backups/browse?path=" + Encoded(Path.GetPathRoot(root)!)), StringComparison.Ordinal)
                    && Regex.IsMatch(start, "<span class=\"v\">[0-9.]+ [MGT]B free of [0-9.]+ [MGT]B</span>") && start.Contains("<span class=\"here\" aria-current=\"location\">This PC</span>", StringComparison.Ordinal), "the start");
            var (_, own) = await site.GetAsync("/backups/browse?path=" + Encoded(paths.Data), cookie);
            Check(own.Contains("outside the server&#39;s own data", StringComparison.Ordinal) && own.Contains("disabled>Use this folder", StringComparison.Ordinal), "the server's own folder was offered");
            // Use this folder that is refused stays in the browser, saying why once.
            var refusedUse = await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "folder", ["folder"] = paths.Data, ["via"] = "browse" }, cookie);
            var refusedUseAt = refusedUse.Response.Headers.Location?.OriginalString ?? "";
            Check(refusedUseAt == "/backups/browse?path=" + Encoded(paths.Data) + "&done=internal", "a refused folder: " + refusedUseAt);
            var (_, refusedPage) = await site.GetAsync(refusedUseAt, cookie);
            Check(Regex.Matches(refusedPage, "outside the server&#39;s own data").Count == 1, "said twice, or not at all");

            // Connect: an incomplete sign-in is said there, with what was typed kept; a refused one comes back there
            // with the server and username, never the password.
            var partial = await site.PostAsync("/backups/connect", new Dictionary<string, string> { ["form"] = token, ["server"] = "nas", ["user"] = "", ["share_password"] = "" }, cookie);
            Check(partial.Response.StatusCode == HttpStatusCode.BadRequest && partial.Body.Contains("value=\"nas\"", StringComparison.Ordinal) && partial.Body.Contains("Enter the file server", StringComparison.Ordinal), "incomplete");
            // The sign-in is held and the list opens by its own address (Back and Reload never send the password
            // again).
            var refusedPost = await site.PostAsync("/backups/connect", new Dictionary<string, string> { ["form"] = token, ["server"] = "nas", ["user"] = "me", ["domain"] = "HOME",
                ["share_password"] = "wrong secret", ["from"] = "steps" }, cookie);
            var refusedAt = refusedPost.Response.Headers.Location?.OriginalString ?? "";
            Check(refusedPost.Response.StatusCode == HttpStatusCode.SeeOther && Regex.IsMatch(refusedAt, "^/backups/share\\?id=[0-9a-f]{64}&from=steps$") && !refusedAt.Contains("secret", StringComparison.Ordinal), "held: " + refusedAt);
            var refusedId = refusedAt[(refusedAt.IndexOf("id=", StringComparison.Ordinal) + 3)..][..64];
            var refused = await site.GetAsync(refusedAt, cookie);
            Check(refused.Response.Headers.Location?.OriginalString == "/backups/connect?id=" + refusedId + "&done=auth&from=steps", "refused: " + refused.Response.Headers.Location);
            var (_, again) = await site.GetAsync(refused.Response.Headers.Location!.OriginalString, cookie);
            Check(again.Contains("refused that sign-in", StringComparison.Ordinal) && again.Contains("id=\"smb-server\" name=\"server\"", StringComparison.Ordinal) && again.Contains("value=\"nas\"", StringComparison.Ordinal)
                && again.Contains("value=\"me\"", StringComparison.Ordinal) && again.Contains("<details class=\"fold\" open><summary>Domain</summary>", StringComparison.Ordinal) && again.Contains("value=\"HOME\"", StringComparison.Ordinal)
                && !again.Contains("wrong secret", StringComparison.Ordinal), "the refused sign-in isn't kept on Connect");
            // The refused sign-in lists nothing again: it is typed afresh.
            Check((await site.GetAsync(refusedAt, cookie)).Response.Headers.Location?.OriginalString == "/backups/connect?id=" + refusedId + "&done=expired&from=steps", "a refused sign-in was kept");
            Check(asked.Count(a => a.Password == "wrong secret") == 1, "a refused sign-in was tried again");
            serviceClock.Now += TimeSpan.FromSeconds(31);

            // Signed in: the shares, then a share's folders, each opened by an id that holds the sign-in, never the
            // sign-in itself.
            var sharesPost = await site.PostAsync("/backups/connect", new Dictionary<string, string> { ["form"] = token, ["server"] = "127.0.0.1", ["user"] = "me", ["domain"] = "",
                ["share_password"] = "share secret", ["from"] = "steps" }, cookie);
            var shares = await site.GetAsync(sharesPost.Response.Headers.Location?.OriginalString ?? "/", cookie);
            var id = Regex.Match(shares.Body, "id=([0-9a-f]{64})").Groups[1].Value;
            // Another browser signed in to the page has nothing under that id, not even what Connect would fill in.
            Check((await site.GetAsync("/backups/share?id=" + id, other)).Response.Headers.Location?.OriginalString == "/backups/connect?done=expired", "another browser used the sign-in");
            Check(shares.Response.StatusCode == HttpStatusCode.OK && id.Length == 64 && shares.Body.Contains(">backups<", StringComparison.Ordinal) && shares.Body.Contains(">media<", StringComparison.Ordinal)
                && shares.Body.Contains("<span class=\"here\" aria-current=\"location\">\\\\127.0.0.1</span>", StringComparison.Ordinal) && shares.Body.Contains("Signed in as me</span>", StringComparison.Ordinal)
                && !shares.Body.Contains("share secret", StringComparison.Ordinal) && shares.Body.Contains("disabled>Use this folder", StringComparison.Ordinal)
                && shares.Body.Contains("Open a share, then the folder for your backups.", StringComparison.Ordinal) && shares.Body.Contains("<details class=\"fold\"><summary>Enter a path instead</summary>", StringComparison.Ordinal)
                && !shares.Body.Contains("class=\"mkd\"", StringComparison.Ordinal), "the shares");
            var (_, inShare) = await site.GetAsync("/backups/share?id=" + id + "&share=backups&from=steps", cookie);
            Check(inShare.Contains(">Message Link<", StringComparison.Ordinal) && inShare.Contains(Href("/backups/share?id=" + id + "&from=steps") + ">\\\\127.0.0.1</a>", StringComparison.Ordinal)
                && inShare.Contains("<span>\\\\127.0.0.1\\backups</span>", StringComparison.Ordinal) && inShare.Contains("name=\"do\" value=\"share_held\">Use this folder", StringComparison.Ordinal)
                && inShare.Contains("name=\"from\" value=\"steps\"", StringComparison.Ordinal) && inShare.Contains("<details class=\"mkd\">", StringComparison.Ordinal)
                && asked[^1] is { Server: "127.0.0.1", User: "me", Share: "backups", Subfolder: "" }, "a share's folders");
            var (_, deeper) = await site.GetAsync("/backups/share?id=" + id + "&share=backups&path=" + Encoded("Message Link"), cookie);
            Check(deeper.Contains("<span>\\\\127.0.0.1\\backups\\Message Link</span>", StringComparison.Ordinal) && deeper.Contains(Href("/backups/share?id=" + id + "&share=backups") + ">backups</a>", StringComparison.Ordinal)
                && asked[^1].Subfolder == "Message Link" && deeper.Contains("2 Message Link backups are in this folder, the newest from Nov 21", StringComparison.Ordinal), "a share's subfolder");
            var (_, outside) = await site.GetAsync("/backups/share?id=" + id + "&share=backups&path=" + Encoded("..\\up"), cookie);
            Check(asked[^1].Subfolder == "Message Link" && outside.Contains("can&#39;t be opened on a share", StringComparison.Ordinal) && outside.Contains("disabled>Use this folder", StringComparison.Ordinal), "a path out of the share was asked for");
            // Enter a path instead: the share and its folders typed as one path, with or without \\server in front,
            // opened by their own address.
            Check(deeper.Contains("name=\"place\" required maxlength=\"1024\" spellcheck=\"false\" autocomplete=\"off\" value=\"backups\\Message Link\\\"", StringComparison.Ordinal), "the path box");
            Check((await site.GetAsync("/backups/share?id=" + id + "&place=" + Encoded("backups\\Message Link"), cookie)).Response.Headers.Location?.OriginalString
                == "/backups/share?id=" + id + "&share=backups&path=" + Encoded("Message Link"), "a typed path");
            Check((await site.GetAsync("/backups/share?id=" + id + "&place=" + Encoded(@"\\127.0.0.1\backups\"), cookie)).Response.Headers.Location?.OriginalString
                == "/backups/share?id=" + id + "&share=backups", "a typed path with its server");
            // A second Connect (another tab, the phone) holds a sign-in of its own, so the first list keeps working. A
            // share that doesn't answer holds every sign-in to a file server for 30 seconds; one held back was never
            // tried, so it stays held, and its list offers to try again rather than sending its password back to be
            // typed.
            var waitPost = await site.PostAsync("/backups/connect", new Dictionary<string, string> { ["form"] = token, ["server"] = "127.0.0.1", ["user"] = "me", ["share_password"] = "share secret" }, cookie);
            var waitAt = waitPost.Response.Headers.Location?.OriginalString ?? "";
            var waitId = Regex.Match(waitAt, "id=([0-9a-f]{64})").Groups[1].Value;
            var down = await site.GetAsync("/backups/share?id=" + id + "&share=down", cookie);
            Check(down.Response.StatusCode == HttpStatusCode.BadRequest && down.Body.Contains("The file server didn&#39;t answer", StringComparison.Ordinal), "a share that didn't answer");
            var tried = asked.Count;
            var waited = await site.GetAsync(waitAt, cookie);
            Check(waitId.Length == 64 && waitId != id && waited.Response.StatusCode == HttpStatusCode.BadRequest && waited.Body.Contains("Wait 30 seconds", StringComparison.Ordinal)
                && waited.Body.Contains(Href("/backups/share?id=" + waitId) + ">Try again</a>", StringComparison.Ordinal) && !waited.Body.Contains("No shares were found", StringComparison.Ordinal), "a list held back by the wait");
            Check((await site.GetAsync(waitAt, cookie)).Response.StatusCode == HttpStatusCode.BadRequest && asked.Count == tried, "a sign-in held back by the wait was dropped, or tried");
            serviceClock.Now += TimeSpan.FromSeconds(31);
            Check((await site.GetAsync("/backups/share?id=" + id + "&share=backups", cookie)).Response.StatusCode == HttpStatusCode.OK, "a second Connect ended the first list");
            // MESSAGELINK_PAGE_DUMP=<folder> keeps the screens, to look at.
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                File.WriteAllText(Path.Combine(dump, "backups-card-steps.html"), card);
                File.WriteAllText(Path.Combine(dump, "backups-location-steps.html"), location);
                File.WriteAllText(Path.Combine(dump, "backups-browse.html"), page);
                File.WriteAllText(Path.Combine(dump, "backups-browse-found.html"), holding);
                File.WriteAllText(Path.Combine(dump, "backups-browse-start.html"), start);
                File.WriteAllText(Path.Combine(dump, "backups-connect-refused.html"), again);
                File.WriteAllText(Path.Combine(dump, "backups-shares.html"), shares.Body);
                File.WriteAllText(Path.Combine(dump, "backups-share.html"), inShare);
                File.WriteAllText(Path.Combine(dump, "backups-share-found.html"), deeper);
            }

            // New folder on a share: made with the held sign-in and opened; a name that isn't one is said on the list.
            var shareFolder = await site.PostAsync("/backups/share", new Dictionary<string, string> { ["form"] = token, ["id"] = id, ["share"] = "backups", ["path"] = "Message Link", ["name"] = "PC" }, cookie);
            Check(shareFolder.Response.Headers.Location?.OriginalString == "/backups/share?id=" + id + "&share=backups&path=" + Encoded("Message Link\\PC")
                && madeOnShare[^1] is ({ Server: "127.0.0.1", User: "me", Password: "share secret", Share: "backups", Subfolder: "Message Link" }, "PC"), "a new folder on a share: " + shareFolder.Response.Headers.Location);
            var shareBadName = await site.PostAsync("/backups/share", new Dictionary<string, string> { ["form"] = token, ["id"] = id, ["share"] = "backups", ["path"] = "", ["name"] = "a/b" }, cookie);
            Check(shareBadName.Response.Headers.Location?.OriginalString == "/backups/share?id=" + id + "&share=backups&made=name", "a bad name on a share: " + shareBadName.Response.Headers.Location);
            Check((await site.GetAsync(shareBadName.Response.Headers.Location!.OriginalString, cookie)).Body.Contains("Enter a folder name", StringComparison.Ordinal), "the bad name isn't said on the list");
            var noShare = await site.PostAsync("/backups/share", new Dictionary<string, string> { ["form"] = token, ["id"] = id, ["share"] = "", ["path"] = "", ["name"] = "x" }, cookie);
            Check(noShare.Response.Headers.Location?.OriginalString == "/backups/share?id=" + id + "&made=path" && madeOnShare.Count == 1, "a new folder beside the shares, or one by a name that isn't one, reached the file server");

            // Use this folder signs in with what is held: here nothing answers, which is said on the list, not the
            // card.
            var use = await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "share_held", ["choice"] = id, ["share"] = "backups", ["subfolder"] = "Message Link" }, cookie);
            Check(use.Response.Headers.Location?.OriginalString == "/backups/share?id=" + id + "&share=backups&path=" + Encoded("Message Link") + "&done=unavailable", "use: " + use.Response.Headers.Location);
            Check((await site.GetAsync(use.Response.Headers.Location!.OriginalString, cookie)).Body.Contains("The file server didn&#39;t answer", StringComparison.Ordinal), "the failed use isn't said");

            // The choice that didn't answer holds the next sign-in for 30 seconds; past it, a share that refuses the
            // held sign-in sends it back to Connect.
            serviceClock.Now += TimeSpan.FromSeconds(31);
            var refusedFolder = await site.PostAsync("/backups/share", new Dictionary<string, string> { ["form"] = token, ["id"] = id, ["share"] = "backups", ["path"] = "", ["name"] = "refuse me" }, cookie);
            Check(refusedFolder.Response.Headers.Location?.OriginalString == "/backups/connect?id=" + id + "&done=auth", "a refused new folder: " + refusedFolder.Response.Headers.Location);

            // An id nobody holds goes to Connect to sign in again.
            var gone = await site.GetAsync("/backups/share?id=" + new string('0', 32) + "&share=backups", cookie);
            Check(gone.Response.Headers.Location?.OriginalString == "/backups/connect?done=expired", "unknown id: " + gone.Response.Headers.Location);
            var goneUse = await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "share_held", ["choice"] = new string('0', 32), ["share"] = "backups", ["subfolder"] = "" }, cookie);
            Check(goneUse.Response.Headers.Location?.OriginalString == "/backups/connect?done=expired");
            var goneFolder = await site.PostAsync("/backups/share", new Dictionary<string, string> { ["form"] = token, ["id"] = new string('0', 32), ["share"] = "backups", ["name"] = "x" }, cookie);
            Check(goneFolder.Response.Headers.Location?.OriginalString == "/backups/connect?done=expired" && madeOnShare.Count == 2, "a new folder with no sign-in held");
            // Ten minutes unused, a held sign-in is gone, and with it what Connect would fill in.
            site.Clock.Now += TimeSpan.FromMinutes(11);
            Check((await site.GetAsync(waitAt, cookie)).Response.Headers.Location?.OriginalString == "/backups/connect?done=expired", "a sign-in outlived its ten minutes");
            Check(!site.Lines.All.Any(line => line.Contains("secret", StringComparison.Ordinal) || line.Contains("Message Link", StringComparison.Ordinal) || line.Contains(root, StringComparison.Ordinal)
                || line.Contains("HOME", StringComparison.Ordinal) || line.Contains("127.0.0.1\\", StringComparison.Ordinal)), "a sign-in or a folder's name was logged");
        }
        finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        Console.WriteLine("PASS The Backups card's Location opens the Backup location screen, whose browser opens the server's folders and a file server's shares and folders by their path's links, "
            + "makes a folder by name there and on a share, names the folder it would choose and the backups in it, keeps the walkthrough's place, and holds a share's sign-in only in the server");
        await SavedShareAsync();
    }

    // The share in use: the card names it, the location screen says who it signs in as and when it last took a backup,
    // and Connect browses its file server with the sign-in the server keeps. The password reaches no page, address or
    // log.
    private static async Task SavedShareAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-page-saved-" + Guid.NewGuid().ToString("N"));
        var paths = new ServerBackupPaths(Path.Combine(root, "server-data"), Path.Combine(root, "server-keys"));
        Directory.CreateDirectory(paths.Backup);
        var protector = new StateImportChecks.Protector();
        var saved = new BackupDestination("smb", Server: "127.0.0.1", Share: "backups", Subfolder: "Message Link", User: "saved-user", Domain: "", Password: "saved secret", Id: Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(Path.Combine(paths.Backup, "destination.protected"), await protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(saved)));
        var fileServer = new MadeUpFileServer();
        var service = new ServerBackupService(paths, protector, null, null, "9.9.9", _ => { }) { FileServer = fileServer };
        Check(service.SavedShare is { User: "saved-user", Password: "saved secret", Id: null }, "the saved share wasn't read");
        var asked = fileServer.Asked;
        var backups = new ServerPageBackups(service, _ => Task.FromResult(0), _ => Task.FromResult((0, 0, false)), _ => false);
        try
        {
            await using var site = await Site.StartAsync(Password, backups: backups);
            var (cookie, token) = await SignedInAsync(site);
            var (_, card) = await site.GetAsync("/manage/backups", cookie);
            Check(card.Contains("<small class=\"mono\">\\\\127.0.0.1\\backups\\Message Link</small></div><span class=\"v\">Network share</span>", StringComparison.Ordinal), "the card's share");
            var (_, location) = await site.GetAsync("/backups/location", cookie);
            Check(location.Contains("\\\\127.0.0.1\\backups\\Message Link<small>Signed in as saved-user</small>", StringComparison.Ordinal) && location.Contains("No backups yet", StringComparison.Ordinal)
                && location.Contains(Href2("/backups/browse")) && !location.Contains("saved secret", StringComparison.Ordinal), "the share in use");
            var (_, connect) = await site.GetAsync("/backups/connect", cookie);
            Check(Regex.IsMatch(connect, "<form method=\"post\" action=\"/backups/connect\" class=\"rowform\">.*?name=\"do\" value=\"saved\"><button type=\"submit\" class=\"row go\"[^>]*>.*?\\\\\\\\127\\.0\\.0\\.1<small>Signed in as saved-user</small>")
                && connect.Contains("<h2>Another file server</h2>", StringComparison.Ordinal) && connect.Contains("<button type=\"submit\" class=\"quiet\">Connect</button>", StringComparison.Ordinal)
                && !connect.Contains("saved secret", StringComparison.Ordinal), "Connect's line for the share in use");
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                File.WriteAllText(Path.Combine(dump, "backups-card-share.html"), card);
                File.WriteAllText(Path.Combine(dump, "backups-location-share.html"), location);
                File.WriteAllText(Path.Combine(dump, "backups-connect-saved.html"), connect);
            }
            var browse = await site.PostAsync("/backups/connect", new Dictionary<string, string> { ["form"] = token, ["do"] = "saved" }, cookie);
            var at = browse.Response.Headers.Location?.OriginalString ?? "";
            Check(Regex.IsMatch(at, "^/backups/share\\?id=[0-9a-f]{64}$"), "saved: " + at);
            var shares = await site.GetAsync(at, cookie);
            Check(shares.Response.StatusCode == HttpStatusCode.OK && shares.Body.Contains("Signed in as saved-user", StringComparison.Ordinal) && shares.Body.Contains(">backups<", StringComparison.Ordinal)
                && !shares.Body.Contains("saved secret", StringComparison.Ordinal) && asked[^1] is { Server: "127.0.0.1", User: "saved-user", Password: "saved secret", Share: "", Subfolder: "" }, "the share in use's file server");
            // Test: the share in use is tried with its saved sign-in. Here nothing answers, which is said; a second
            // Test within 30 seconds waits rather than signing in again.
            Check(location.Contains("aria-label=\"Test the network share\">Test</button>", StringComparison.Ordinal), "no Test on the share in use");
            var tested = await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "test" }, cookie);
            Check(tested.Response.Headers.Location?.OriginalString == "/backups/location?tested=unavailable", "test: " + tested.Response.Headers.Location);
            var (_, testedPage) = await site.GetAsync("/backups/location?tested=unavailable", cookie);
            Check(testedPage.Contains("<p class=\"notice bad\" role=\"status\">", StringComparison.Ordinal) && testedPage.Contains("The file server didn&#39;t answer", StringComparison.Ordinal)
                && !testedPage.Contains("saved secret", StringComparison.Ordinal), "the share's test");
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } testDump) File.WriteAllText(Path.Combine(testDump, "backups-location-tested.html"), testedPage);
            Check((await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "test" }, cookie)).Response.Headers.Location?.OriginalString == "/backups/location?tested=wait",
                "a test was tried again at once");
            Check(service.SavedShare is { Password: "saved secret" }, "a failed test changed the share in use");
            Check(!site.Lines.All.Any(line => line.Contains("secret", StringComparison.Ordinal) || line.Contains("saved-user", StringComparison.Ordinal)), "the saved sign-in was logged");
        }
        finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        Console.WriteLine("PASS The share in use is named on the card and the location screen, browsed with its saved sign-in, and tested by Test, which says how it went and waits 30 seconds after a failure, all without its password reaching a page or the log");
    }

    private static string Href2(string address) => "href=\"" + WebUtility.HtmlEncode(address) + "\"";

    // A made-up file server, reached through the service as a real one is: its shares, the folders in "backups", and
    // two backups in "backups\Message Link". Only its two passwords sign in, the share "down" never answers, and no
    // session opens, so a choice or a Test of a share fails as one whose server is off.
    private sealed class MadeUpFileServer : IFileServer
    {
        public List<BackupDestination> Asked { get; } = [];
        public List<(BackupDestination Place, string? Name)> Made { get; } = [];

        public ShareListing Browse(BackupDestination signIn, CancellationToken token)
        {
            lock (Asked) Asked.Add(signIn);
            if (signIn.Password is not ("share secret" or "saved secret")) throw new BackupDestinationException("auth");
            if (signIn.Share == "down") throw new BackupDestinationException("unavailable");
            return signIn.Share is "" ? new ShareListing("ok", ["backups", "media"])
                : signIn.Subfolder is "" ? new ShareListing("ok", ["Message Link"])
                : new ShareListing("ok", [], new(2, new DateTimeOffset(2026, 11, 21, 15, 0, 0, TimeSpan.Zero)));
        }

        public string MakeFolder(BackupDestination place, string name, CancellationToken token)
        {
            lock (Made) Made.Add((place, name));
            return name == "refuse me" ? throw new BackupDestinationException("auth") : "made";
        }

        public IShareSession Open(BackupDestination share, CancellationToken token) => throw new BackupDestinationException("unavailable");
    }
}
