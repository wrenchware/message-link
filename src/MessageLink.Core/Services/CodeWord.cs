using System.Text.RegularExpressions;

namespace MessageLink.Core.Services;

/// <summary>
/// A fixed code word from Message Link's own code (<c>not_on_this_host</c>, <c>win32_5</c>): a lowercase letter, then up to
/// 63 lowercase letters, digits and underscores, with no run of more than five digits, so it can carry no path, address,
/// phone number or long id. An <c>account_failed</c> error carries one where other errors carry a
/// <see cref="Sentence"/>.
/// </summary>
public readonly partial record struct CodeWord
{
    private CodeWord(string text) => Text = text;

    public string Text { get; }

    public static bool IsOne(string? text) => text is not null && Shape().IsMatch(text);

    public static bool TryParse(string? text, out CodeWord word)
    {
        word = IsOne(text) ? new CodeWord(text!) : default;
        return word.Text is not null;
    }

    public override string ToString() => Text ?? "";

    [GeneratedRegex("^(?![a-z0-9_]*[0-9]{6})[a-z][a-z0-9_]{0,63}$")]
    private static partial Regex Shape();
}
