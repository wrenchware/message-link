using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

// Which conversations an ended account owned, by the one list of services an added account can belong to (ServiceTags):
// what the server's history, its saved photos and a PC's saved photos all forget by. SavedPhotoChecks and
// ProtocolSharedSavedChecks walk the forgetting itself.
internal static class EndedAccountChecks
{
    private const string Key = "0123456789abcdef0123456789abcdef";

    public static void Run()
    {
        var slot = new AccountNamespace(Key);
        // An added account's slot ends in every service an added account can belong to, and never Voice's, whose
        // numbers end by their own key.
        Check(string.Join(",", ServiceTags.All.Where(tag => tag.AddedAccounts).Select(tag => tag.Name)) == "Google Messages,Messenger,Instagram");
        Check(ServiceTags.EndedPrefixes("account-slot", Key).SequenceEqual([slot.Qualify("google-direct:"), slot.Qualify("messenger:"), slot.Qualify("instagram:")]));
        Check(ServiceTags.EndedPrefixes("account-slot", "not-a-key").Count == 0 && ServiceTags.EndedPrefixes("account-slot", null).Count == 0);
        // The first accounts, a Voice number and Google's reset are one prefix each; anything else none.
        Check(ServiceTags.EndedPrefixes("messenger", null) is ["messenger:"] && ServiceTags.EndedPrefixes("instagram", null) is ["instagram:"] && ServiceTags.EndedPrefixes("google-reset", null) is ["google-direct:"]);
        Check(ServiceTags.EndedPrefixes("voice", "0123456789abcdef") is ["gvoice:0123456789abcdef:"] && ServiceTags.EndedPrefixes("voice", null).Count == 0);
        Check(ServiceTags.EndedPrefixes("hermes", null).Count == 0 && ServiceTags.EndedPrefixes("madeup", null).Count == 0);

        // A service's own prefix is its first account's: an added account's conversations there stay; the slot's own
        // prefix takes them.
        var added = slot.Qualify("messenger:") + "thread-1";
        Check(ServiceTags.EndedOwns("messenger:", "messenger:thread-1") && !ServiceTags.EndedOwns("messenger:", added) && ServiceTags.EndedOwns(slot.Qualify("messenger:"), added));
        Check(!ServiceTags.EndedOwns(slot.Qualify("messenger:"), "messenger:thread-1") && !ServiceTags.EndedOwns("instagram:", "messenger:thread-1"));
        Check(ServiceTags.EndedOwns("gvoice:0123456789abcdef:", "gvoice:0123456789abcdef:t1") && !ServiceTags.EndedOwns("gvoice:0123456789abcdef:", "gvoice:fedcba9876543210:t1"));
        Console.WriteLine("PASS Ended accounts: an added account's slot ends in Google Messages, Messenger and Instagram by the one list on ServiceTags, a first account, a Voice number and Google's reset each by their prefix, and a service's own prefix never takes an added account's conversations");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at EndedAccountChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
