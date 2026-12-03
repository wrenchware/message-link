using System.Runtime.CompilerServices;
using MessageLink.Server.Network;
using MessageLink.Protocol;

// What the server page offers for each service and its accounts, and which slot each sign-in posts, over made-up facts:
// the server's own browser with and without choosing the account, the Windows desktop with and without its chooser, a
// browser away from that PC, and removal. ServerPageChecks and ServerPageSignInChecks walk the drawn page, and one
// round trip from a drawn form to the host.
internal static class SignInOffersChecks
{
    private const string Key = "0123456789abcdef0123456789abcdef";

    public static void Run()
    {
        Services();
        Browser();
        Desktop();
        Removal();
        Console.WriteLine("PASS Sign-in offers: the four services in order with any other after, Connect with no account, Sign in again by key, Add account only where the sign-in chooses the account and Add a number always for Google Voice, the desktop chooser's legacy and new slots, nothing from a browser away from the Windows server's PC, Needs attention's link only from the server's browser, and removal's words and outcomes");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SignInOffersChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static readonly ServerAccount Messenger = new(ServerAccountProviders.Messenger, ServerAccountStates.Connected, true, Name: "Sam");
    private static readonly ServerAccount MessengerAdded = new(ServerAccountProviders.Messenger, ServerAccountStates.Saved, true, Key, "Alex");
    private static readonly ServerAccount Voice = new(ServerAccountProviders.GoogleVoice, ServerAccountStates.Connected, true, "fedcba9876543210fedcba9876543210", "(555) 010-0100");
    private static readonly ServerAccount Google = new(ServerAccountProviders.GoogleMessages, ServerAccountStates.Connected, false);

    // Every offer a facts' page shows, in its order, as "kind slot".
    private static string Said(SignInOffers offers) => string.Join(", ", offers.Services.SelectMany(service =>
        new[] { service.Connect }.Concat(service.Accounts.Select(line => line.SignInAgain)).Append(service.Add).OfType<SignInOffer>()
            .Select(offer => $"{service.Service.Desktop ?? service.Service.Provider}:{offer.Kind}={offer.Slot ?? "-"}")));

    private static void Services()
    {
        var offers = new SignInOffers(new SignInFacts { Accounts = [new("madeup", ServerAccountStates.Connected, true), Messenger] });
        Check(string.Join(",", offers.Services.Select(service => service.Service.Provider)) == "google-messages,messenger,google-voice,instagram,madeup", "the page's order, and another service after");
        // A service a newer server lists is named as one and never signed in to here.
        Check(offers.Of("madeup") is { Offered: false, Connect: null, Add: null, Service.Name: "Another service" });
        // Nothing offered where the server can't sign in, and every line still there.
        Check(Said(offers) == "" && offers.Of(ServerAccountProviders.Messenger).Accounts.Count == 1);
        Check(SignInService.Order(ServerAccountProviders.Instagram) == 3 && SignInService.Order("madeup") == 4 && SignInService.Of(ServerAccountProviders.GoogleVoice).Numbers);
    }

    private static void Browser()
    {
        // The server's browser signs in to Google Messages and Messenger only; it can't choose the account.
        var one = new SignInFacts { Host = SignInHost.Browser, BrowserOffers = service => service is RemoteSignInServices.Google or RemoteSignInServices.Messenger, Accounts = [Messenger] };
        var offers = new SignInOffers(one);
        Check(Said(offers) == "google-messages:Connect=-, messenger:SignInAgain=-", Said(offers));
        Check(offers.Of(ServerAccountProviders.Instagram) is { Offered: false, Connect: null });
        // Choosing the account: Add account beside each, posting new, and an added account signed in again by its key.
        var chooses = new SignInOffers(one with { ChoosesAccount = true, Accounts = [Messenger, MessengerAdded] });
        Check(Said(chooses) == "google-messages:Connect=-, messenger:SignInAgain=-, messenger:SignInAgain=" + Key + ", messenger:AddAccount=new", Said(chooses));
        // Google Voice adds a number whether or not the sign-in chooses, and is never signed in again by key.
        var voice = new SignInOffers(one with { BrowserOffers = _ => true, Accounts = [Voice] });
        Check(voice.Of(ServerAccountProviders.GoogleVoice) is { Add: { Kind: SignInOfferKind.AddNumber, Slot: null }, Accounts: [{ SignInAgain: null }] }, Said(voice));
        // Needs attention's Sign in is the account's own, and only from the server's browser.
        Check(chooses.AttentionSignIn(MessengerAdded) is { Kind: SignInOfferKind.SignInAgain, Slot: Key });
        Check(new SignInOffers(one with { Host = SignInHost.Desktop, OnThisPc = true, Accounts = [MessengerAdded] }).AttentionSignIn(MessengerAdded) is null);
        // The words a line shows and what a screen reader hears.
        var add = chooses.Of(ServerAccountProviders.Messenger).Add!;
        Check(add.Words == "Add account…" && add.Label("Messenger") == "Add account: Messenger" && voice.Of(ServerAccountProviders.GoogleVoice).Add!.Words == "Add a number…");
        Check(new SignInOffer(SignInOfferKind.Connect, null).Label("Instagram") == "Connect: Instagram" && new SignInOffer(SignInOfferKind.SignInAgain, null).Label("Messenger (Sam)") == "Sign in again: Messenger (Sam)");
    }

    private static void Desktop()
    {
        // The shipping Windows server: its chooser takes legacy for a service's first account and new for any other,
        // Google Voice's first number included.
        var chooser = new SignInFacts { Host = SignInHost.Desktop, ChoosesAccount = true, OnThisPc = true, Accounts = [Messenger] };
        Check(Said(new SignInOffers(chooser)) == "google-messages:Connect=legacy, messenger:SignInAgain=legacy, messenger:AddAccount=new, google-voice:Connect=new, instagram:Connect=legacy",
            Said(new SignInOffers(chooser)));
        Check(Said(new SignInOffers(chooser with { Accounts = [MessengerAdded, Voice] })).Contains("messenger:SignInAgain=" + Key + ", messenger:AddAccount=new, google-voice:AddNumber=new", StringComparison.Ordinal));
        // Without the chooser every sign-in is the service's one: no slot, and no Add account; Google Voice still adds
        // a number.
        var plain = new SignInOffers(chooser with { ChoosesAccount = false, Accounts = [Messenger, Voice] });
        Check(Said(plain) == "google-messages:Connect=-, messenger:SignInAgain=-, google-voice:AddNumber=-, instagram:Connect=-", Said(plain));
        // A browser on another PC is offered nothing: the window would open on the server's desktop.
        Check(Said(new SignInOffers(chooser with { OnThisPc = false })) == "");
        // The desktop row names each service in its buttons.
        var offers = new SignInOffers(chooser);
        Check(offers.Of(ServerAccountProviders.Messenger).Add!.Named("Messenger") == "Add account: Messenger" && new SignInOffer(SignInOfferKind.AddNumber, "new").Named("Google Voice") == "Add a number: Google Voice"
            && offers.Of(ServerAccountProviders.Messenger).Accounts[0].SignInAgain!.Named("Messenger", "Sam") == "Sign in again to Messenger: Sam" && offers.Of(ServerAccountProviders.Instagram).Connect!.Named("Instagram") == "Connect Instagram");
    }

    private static void Removal()
    {
        var offers = new SignInOffers(new SignInFacts { Accounts = [Messenger, Google with { Removable = true }, Google] });
        // A removable account offers Remove; Google Messages that can't be removed here offers its unpair note instead.
        Check(offers.Of(ServerAccountProviders.Messenger).Accounts[0] is { Removable: true, UnpairNote: false });
        Check(offers.Of(ServerAccountProviders.GoogleMessages).Accounts is [{ Removable: true, UnpairNote: false }, { Removable: false, UnpairNote: true }]);
        Check(new SignInOffers(new SignInFacts { Accounts = [Voice with { Removable = false }] }).Of(ServerAccountProviders.GoogleVoice).Accounts[0] is { Removable: false, UnpairNote: false });
        // Where each outcome goes.
        Check(SignInOffers.NotRemovable(Google) == "account_unpair" && SignInOffers.NotRemovable(Messenger) == "account_gone");
        Check(SignInOffers.Removed(Messenger, true) == "account_removed" && SignInOffers.Removed(Google, true) == "google_removed" && SignInOffers.Removed(Google, false) == "account_gone");
        // What removing says: Google unpairs; Messenger joins as a new device again, except on the Windows server,
        // which keeps its device.
        Check(SignInOffers.RemoveWarning(Google, false).StartsWith("The server asks your phone to remove it from Device pairing", StringComparison.Ordinal));
        Check(SignInOffers.RemoveWarning(Messenger, desktop: false).EndsWith("Encrypted chats would start over here: the server would join as a new device.", StringComparison.Ordinal)
            && !SignInOffers.RemoveWarning(Messenger, desktop: true).Contains("Encrypted", StringComparison.Ordinal)
            && SignInOffers.RemoveWarning(Voice, false).Contains("signs out of Google Voice", StringComparison.Ordinal));
    }
}
