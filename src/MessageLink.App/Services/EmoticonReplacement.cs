namespace MessageLink.App.Services;

internal static class EmoticonReplacement
{
    private static readonly (string Text, string Emoji, bool NeedsDelimiter)[] Replacements =
    [
        (":-)", "🙂", false), (":)", "🙂", false), (":-(", "🙁", false), (":(", "🙁", false),
        (";-)", "😉", false), (";)", "😉", false), (":-D", "😃", true), (":D", "😃", true),
        (":-P", "😛", true), (":P", "😛", true), (":-p", "😛", true), (":p", "😛", true),
        ("<3", "❤️", false)
    ];

    public static bool TryAtCaret(string text, int caret, out string replaced, out int newCaret)
    {
        replaced = text;
        newCaret = caret;
        if (caret < 0 || caret > text.Length) return false;

        foreach (var (candidate, emoji, needsDelimiter) in Replacements)
        {
            var end = needsDelimiter && caret > 0 && char.IsWhiteSpace(text[caret - 1]) ? caret - 1 : caret;
            if (needsDelimiter && end == caret) continue;
            var start = end - candidate.Length;
            if (start < 0 || !text.AsSpan(start, candidate.Length).SequenceEqual(candidate)) continue;
            // Avoid changing punctuation embedded in a word, URL or time-like expression.
            if (start > 0 && !char.IsWhiteSpace(text[start - 1]) && text[start - 1] is not ('(' or '[' or '{' or '>' or '—')) continue;
            replaced = string.Concat(text.AsSpan(0, start), emoji, text.AsSpan(end));
            newCaret = start + emoji.Length + (caret - end);
            return true;
        }
        return false;
    }
}
