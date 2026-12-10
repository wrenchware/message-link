namespace MessageLink.Core.Messaging;

// One way to tell whether two spellings are the same phone number: the app's Add to contacts offers and the server's
// saved contact names (SavedContactNames) both compare numbers by it.
public static class PhoneNumbers
{
    /// <summary>
    /// A number in international form ("+" and its digits), or null when it cannot be put in one. A number written with its country code is taken as it is; one
    /// without is read as North American (ten digits, or eleven starting with 1), Google Voice's only numbering plan.
    /// </summary>
    public static string? Canonical(string phone)
    {
        var trimmed = phone.Trim();
        var digits = new string(trimmed.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length < 4) return null;
        if (trimmed.StartsWith('+')) return "+" + digits;
        if (trimmed.StartsWith("00", StringComparison.Ordinal)) return "+" + digits[2..];
        if (digits.Length == 10) return "+1" + digits;
        if (digits.Length == 11 && digits[0] == '1') return "+" + digits;
        return null;
    }
}
