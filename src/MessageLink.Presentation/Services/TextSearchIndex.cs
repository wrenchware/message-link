using System.Globalization;
using System.Text;

namespace MessageLink.Presentation.Services;

// In-memory word index. Every query word must match the start of a word in a document,
// ignoring case and accents: "rest caf" finds "Café restaurant". Postings are compact
// handle lists; replaced documents leave dead handles that queries skip.
public sealed class TextSearchIndex
{
    private const int MaxWordLength = 64;
    private readonly object sync = new();
    private readonly Dictionary<string, int> handles = new(StringComparer.Ordinal);
    private readonly List<string?> ids = [];
    private readonly List<string[]> documentWords = [];
    private readonly Dictionary<string, List<int>> postings = new(StringComparer.Ordinal);
    private readonly SortedSet<string> words = new(StringComparer.Ordinal);

    public int Count { get { lock (sync) return handles.Count; } }

    public void Set(string id, string? text)
    {
        var tokens = Words(text).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        lock (sync)
        {
            if (ids.Count > 4096 && ids.Count > handles.Count * 2) CompactCore();
            if (handles.TryGetValue(id, out var existing))
            {
                if (documentWords[existing].AsSpan().SequenceEqual(tokens)) return; // Status/reaction updates keep the same text.
                ids[existing] = null;
                handles.Remove(id);
            }
            if (tokens.Length == 0) return;
            // Each document keeps the index's own copy of a word it shares with others. Kept Messenger history put tens of
            // thousands of documents here, and a private copy of every word in each came to about half the index's memory.
            for (var index = 0; index < tokens.Length; index++) if (words.TryGetValue(tokens[index], out var known)) tokens[index] = known;
            var handle = ids.Count;
            ids.Add(id); documentWords.Add(tokens); handles[id] = handle;
            foreach (var token in tokens)
            {
                if (!postings.TryGetValue(token, out var list)) { postings[token] = list = []; words.Add(token); }
                list.Add(handle);
            }
        }
    }

    public void Clear()
    {
        lock (sync) { handles.Clear(); ids.Clear(); documentWords.Clear(); postings.Clear(); words.Clear(); }
    }

    public void Remove(string id)
    {
        lock (sync) if (handles.Remove(id, out var handle)) ids[handle] = null;
    }

    public IReadOnlyCollection<string> Query(string query, CancellationToken cancellationToken = default)
    {
        // Longest words first narrow the candidate set fastest.
        var terms = Words(query).Distinct(StringComparer.Ordinal).OrderByDescending(t => t.Length).ToArray();
        if (terms.Length == 0) return [];
        lock (sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HashSet<int>? result = null;
            foreach (var term in terms)
            {
                var matches = new HashSet<int>();
                foreach (var word in words.GetViewBetween(term, term + char.MaxValue))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var handle in postings[word])
                        if (result is null || result.Contains(handle)) matches.Add(handle);
                }
                result = matches;
                if (result.Count == 0) return [];
            }
            return result!.Select(handle => ids[handle]).OfType<string>().ToArray();
        }
    }

    private void CompactCore()
    {
        var live = handles.Select(pair => (Id: pair.Key, Words: documentWords[pair.Value])).ToArray();
        handles.Clear(); ids.Clear(); documentWords.Clear(); postings.Clear(); words.Clear();
        foreach (var document in live)
        {
            var handle = ids.Count;
            ids.Add(document.Id); documentWords.Add(document.Words); handles[document.Id] = handle;
            foreach (var word in document.Words)
            {
                if (!postings.TryGetValue(word, out var list)) { postings[word] = list = []; words.Add(word); }
                list.Add(handle);
            }
        }
    }

    /// <summary>
    /// The words of a text, as the phone's SearchText.words splits them, held to merge-suggestion-cases.json's tokens:
    /// accents and every other combining mark dropped, letters and numbers of any plane kept whole, each lowered on its
    /// own, and a word's last Σ after a letter lowered to ς, as Greek writes it at a word's end.
    /// </summary>
    public static IEnumerable<string> Words(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        var word = new StringBuilder();
        var lettered = false;
        var finalSigma = -1;
        foreach (var rune in text.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark) continue;
            var letter = category <= UnicodeCategory.OtherLetter;
            if (letter || category is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber)
            {
                finalSigma = rune.Value == 0x3A3 && lettered ? word.Length : -1;
                var lower = Rune.ToLowerInvariant(rune);
                if (lower.IsBmp) word.Append((char)lower.Value); else word.Append(lower.ToString());
                lettered |= letter;
                continue;
            }
            if (Ended(word, finalSigma) is { } ended) yield return ended;
            lettered = false; finalSigma = -1;
        }
        if (Ended(word, finalSigma) is { } last) yield return last;
    }

    private static string? Ended(StringBuilder word, int finalSigma)
    {
        if (finalSigma >= 0) word[finalSigma] = 'ς';
        var ended = word.Length is > 0 and <= MaxWordLength ? word.ToString() : null;
        word.Clear();
        return ended;
    }
}
