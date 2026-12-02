using MessageLink.App;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;

// How a Google Voice sign-in is kept alive past Google's two hours, checked through the real accounts over synthetic
// helpers and browser (VoiceAccountsRig), so a refactor that keeps the rules passes: a stale saved sign-in is renewed
// from the kept profile at launch, and a browser failing outright still lets the saved one be tried; the early
// hand-over (cookies.replace) records the sign-in's time, and one the helper refuses (another number) stops early
// renewal; a new sign-in and a sign-out forget that stop. The helper's own side (refusing another number, realtime
// failures far apart not adding up) is checked by its Go tests.
internal static class VoiceSignInRenewalChecks
{
    private const string Timestamp = GoogleVoiceSignIn.Timestamp;

    public static async Task RunAsync()
    {
        await StaleAtLaunchAsync();
        await BrowserFailsAtLaunchAsync();
        await HandOverAsync();
        await RefusedHandOverAsync();
    }

    // A whole synthetic sign-in, as the kept profile gives one and the helper requires it; SID names the number the
    // rig's helper logs in as.
    private static Dictionary<string, string> Signed(string number, string timestamp) => new()
    {
        ["SID"] = number, ["HSID"] = "h", ["SSID"] = "s", ["APISID"] = "a", ["SAPISID"] = "sa", ["__Secure-1PSID"] = "p", [Timestamp] = timestamp,
        ["__Secure-3PSIDTS"] = timestamp,
    };

    private static bool Same(Dictionary<string, string> given, Dictionary<string, string> expected) =>
        given.Count == expected.Count && expected.All(cookie => given.TryGetValue(cookie.Key, out var value) && value == cookie.Value);

    // Saved three hours ago: the kept profile renews it before the helper starts, and the helper starts with the
    // renewal, made now. One saved ten minutes ago starts as it was, with no browser.
    private static async Task StaleAtLaunchAsync()
    {
        var now = DateTimeOffset.UtcNow;
        await using (var rig = new VoiceAccountsRig(number => Task.FromResult(number)))
        {
            var profile = rig.Profile();
            var key = await rig.SaveAsync("+15550291", profile, Signed("+15550291", "old"), now.AddHours(-3));
            rig.Browser.Refresh = () => new(Signed("+15550291", "renewed"), "");
            Check((await rig.Accounts.RestoreAsync()).Count == 0 && rig.Accounts.Accounts.Single().Key == key);
            Check(rig.Browser.Asked.SequenceEqual([(GoogleSignInProfile.VoiceService, profile)]), "the renewal was not asked of the saved number's kept Voice profile");
            Check(rig.Given.Single() is ("login", var given) && Same(given, Signed("+15550291", "renewed")), "a stale saved sign-in started without its renewal");
            var made = await rig.SavedMadeAtAsync(key);
            Check(made > now.AddMinutes(-1) && rig.Accounts.Accounts.Single().SignInMadeAt == made, "the renewal's sign-in was not recorded as made now");
        }
        await using (var rig = new VoiceAccountsRig(number => Task.FromResult(number)))
        {
            var key = await rig.SaveAsync("+15550292", rig.Profile(), Signed("+15550292", "old"), now.AddMinutes(-10));
            rig.Browser.Refresh = () => new(Signed("+15550292", "renewed"), "");
            Check((await rig.Accounts.RestoreAsync()).Count == 0 && rig.Accounts.Accounts.Single().Key == key);
            Check(rig.Browser.Refreshes == 0 && rig.Given.Single() is ("login", var given) && given[Timestamp] == "old", "a fresh saved sign-in was renewed at launch");
        }
        Console.WriteLine("PASS A Voice sign-in saved near Google's two hours is renewed from the kept profile before its helper starts, and a fresh one is not");
    }

    // The kept profile's browser fails outright (WebView2 could not start): the saved sign-in is tried as it is, and
    // keeps the time it was made.
    private static async Task BrowserFailsAtLaunchAsync()
    {
        var made = DateTimeOffset.UtcNow.AddHours(-3);
        await using var rig = new VoiceAccountsRig(number => Task.FromResult(number));
        var key = await rig.SaveAsync("+15550293", rig.Profile(), Signed("+15550293", "old"), made);
        var failures = await rig.Accounts.RestoreAsync();
        Check(failures.Count == 0 && rig.Accounts.Accounts.Single().Key == key, string.Join(",", failures));
        Check(rig.Browser.Refreshes == 1 && rig.Given.Single() is ("login", var given) && given[Timestamp] == "old", "the saved sign-in was not tried");
        Check(rig.Accounts.Accounts.Single().SignInMadeAt == made && await rig.SavedMadeAtAsync(key) == made, "the saved sign-in lost the time it was made");
        Console.WriteLine("PASS A Voice browser that fails outright at launch still lets the saved sign-in be tried");
    }

    // At 112 minutes the kept profile's new sign-in goes to the running helper in place and its time is recorded; the
    // helper's cookie events then save it, moving the time only with a new timestamp cookie.
    private static async Task HandOverAsync()
    {
        var now = DateTimeOffset.UtcNow;
        await using var rig = new VoiceAccountsRig(number => Task.FromResult(number));
        var profile = rig.Profile();
        var key = await rig.SaveAsync("+15550294", profile, Signed("+15550294", "old"), now.AddMinutes(-50));
        Check((await rig.Accounts.RestoreAsync()).Count == 0);
        var account = rig.Accounts.Accounts.Single();
        account.SignInMadeAt = now.AddMinutes(-112);
        rig.Browser.Refresh = () => new(Signed("+15550294", "renewed"), "");
        await rig.Accounts.CheckSignInAgesAsync();
        Check(rig.Browser.Asked.SequenceEqual([(GoogleSignInProfile.VoiceService, profile)]), "the early renewal was not asked of the number's kept Voice profile");
        Check(rig.Given.Last() is ("cookies.replace", var renewed) && Same(renewed, Signed("+15550294", "renewed")), "the whole renewal was not handed to the helper");
        Check(account.SignInMadeAt > now.AddMinutes(-1), "the hand-over did not record the sign-in's time");
        Check(rig.Helpers.Started.Count == 1 && account.IsConnected, "the hand-over replaced the helper");

        // The helper hands the adopted sign-in back to be saved, made now; a later answer with the same timestamp keeps
        // that time. Watched on the account, not the file: a read of the session while the save replaces it would
        // refuse the save.
        var helper = rig.Helpers.Started.Single();
        var unset = now.AddDays(-1);
        account.SignInMadeAt = unset;
        helper.Emit("cookies", new { generation = 1, cookies = Signed("+15550294", "renewed") });
        await Until(() => account.SignInMadeAt != unset, "the adopted sign-in's save");
        var saved = await rig.SavedMadeAtAsync(key);
        Check(saved > now.AddMinutes(-1) && account.SignInMadeAt == saved, "the adopted sign-in was not saved as made now");
        account.SignInMadeAt = unset;
        helper.Emit("cookies", new { generation = 2, cookies = new Dictionary<string, string>(Signed("+15550294", "renewed")) { ["SIDCC"] = "moved" } });
        await Until(() => account.SignInMadeAt != unset, "the same sign-in's save");
        Check(account.SignInMadeAt == saved && await rig.SavedMadeAtAsync(key) == saved, "an answer with the same timestamp moved the sign-in's time");
        Console.WriteLine("PASS A Voice sign-in renewed early goes to the running helper in place, and its time is recorded and saved");
    }

    // The helper refuses the hand-over (Google answered for another number): the sign-in in use keeps its time and
    // early renewal stops for that number, until a new sign-in of it, or a sign-out and a restore, forgets that.
    // Another number stopped the same way stays stopped throughout.
    private static async Task RefusedHandOverAsync()
    {
        var now = DateTimeOffset.UtcNow;
        await using var rig = new VoiceAccountsRig(number => Task.FromResult(number));
        var (profile, otherProfile) = (rig.Profile(), rig.Profile());
        var key = await rig.SaveAsync("+15550295", profile, Signed("+15550295", "old"), now.AddMinutes(-50));
        var otherKey = await rig.SaveAsync("+15550296", otherProfile, Signed("+15550296", "old"), now.AddMinutes(-50));
        Check((await rig.Accounts.RestoreAsync()).Count == 0 && rig.Accounts.Accounts.Count == 2);
        rig.Browser.Refresh = () => new(Signed("+15550295", "renewed"), "");
        rig.Replace = _ => throw new InvalidOperationException("wrong_account");
        GoogleVoiceAccount Listed(string listedKey) => rig.Accounts.Accounts.Single(account => account.Key == listedKey);
        // Whether the number's kept profile was asked for a renewal when its sign-in reached that age; every other
        // number's sign-in is fresh, so only this one can be due.
        async Task<bool> RenewsAsync(string listedKey, double minutes)
        {
            var account = Listed(listedKey);
            foreach (var listed in rig.Accounts.Accounts) listed.SignInMadeAt = now;
            var before = rig.Browser.Asked.Count(asked => asked.ProfileId == account.ProfileId);
            account.SignInMadeAt = now.AddMinutes(-minutes);
            await rig.Accounts.CheckSignInAgesAsync();
            return rig.Browser.Asked.Count(asked => asked.ProfileId == account.ProfileId) > before;
        }

        Check(await RenewsAsync(key, 112) && rig.Given.Last().Method == "cookies.replace" && Listed(key).SignInMadeAt == now.AddMinutes(-112), "the refused hand-over moved the sign-in's time");
        Check(!await RenewsAsync(key, 111), "early renewal went on after the helper refused another number");
        Check(await RenewsAsync(otherKey, 112) && !await RenewsAsync(otherKey, 111), "the other number's refusal did not stop its early renewal");

        // A new sign-in of the number forgets it, for that number alone.
        var signedIn = await rig.Accounts.AddAsync(Signed("+15550295", "new"), profile);
        Check(signedIn.Key == key && await RenewsAsync(key, 112), "a new sign-in did not renew early again");
        Check(!await RenewsAsync(otherKey, 110), "a new sign-in of one number let another renew early again");

        // So does signing it out, for the next time it is restored; the restore starts the other number again, which
        // stays stopped.
        Check(!await RenewsAsync(key, 111), "the new sign-in's refusal did not stop early renewal");
        await rig.Accounts.SignOutAsync(key);
        await rig.SaveAsync("+15550295", profile, Signed("+15550295", "old"), now.AddMinutes(-50));
        Check((await rig.Accounts.RestoreAsync()).Count == 0 && rig.Accounts.Accounts.Count == 2);
        Check(await RenewsAsync(key, 112), "a number signed out and restored did not renew early again");
        Check(!await RenewsAsync(otherKey, 113), "signing one number out let another renew early again");
        Console.WriteLine("PASS A Voice hand-over the helper refuses keeps the sign-in's time and stops early renewal for that number, until a new sign-in or a sign-out of it");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var waited = 0; waited < 4000; waited += 10)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException(what + " never came");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at VoiceSignInRenewalChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
