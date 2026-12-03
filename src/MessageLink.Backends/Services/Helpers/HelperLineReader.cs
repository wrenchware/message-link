using System.Text;

namespace MessageLink.App.Services.Helpers;

// A helper's output read as UTF-8 lines, split as StreamReader.ReadLineAsync splits them (\n, \r or \r\n; a last line
// with no end; null at the end of the stream; a character cut off by the end as a replacement character), but never
// holding more than max + 1 characters of one: a longer line comes back as its first max + 1, so the caller sees it ran
// over. With skipRest the rest of that line is read and dropped; without it nothing more is read, for a caller that
// stops there.
// It reads the pipe's bytes and decodes them itself because Stream.ReadAsync returns whatever the pipe has, while
// StreamReader.ReadAsync keeps reading until the characters asked for are there unless its last read was short: a
// whole reply whose bytes filled a read but decoded to fewer characters (any é) left it waiting for more from a helper
// that was itself waiting for the next request.
internal sealed class HelperLineReader(Stream source, int max, bool skipRest)
{
    private const int Chunk = 4096;
    // A line longer than this leaves a new builder behind rather than a cleared one: Clear keeps the whole capacity, 16 MB
    // after one 8 MB reply, for the rest of the helper's life.
    private const int Kept = 16 * 1024;
    private readonly byte[] bytes = new byte[Chunk];
    private readonly char[] chars = new char[Encoding.UTF8.GetMaxCharCount(Chunk)];
    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private StringBuilder line = new();
    // chars[start..end] is decoded and not yet given out.
    private int start, end;
    private bool ended;
    // The last line ended at a \r, so a \n read next is that same line's end.
    private bool afterReturn;

    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var any = false;
        var full = false;
        while (true)
        {
            if (start == end)
            {
                if (ended) return any ? Take() : null;
                var read = await source.ReadAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                // At the end the decoder gives up any character left cut off, as a replacement character.
                (start, end, ended) = (0, decoder.GetChars(bytes, 0, read, chars, 0, flush: read == 0), read == 0);
                continue;
            }
            if (afterReturn)
            {
                afterReturn = false;
                if (chars[start] == '\n') { start++; continue; }
            }
            any = true;
            var span = chars.AsSpan(start, end - start);
            var stop = span.IndexOfAny('\r', '\n');
            var text = stop < 0 ? span : span[..stop];
            if (!full)
            {
                var room = max + 1 - line.Length;
                line.Append(text[..Math.Min(text.Length, room)]);
                if (text.Length >= room)
                {
                    full = true;
                    if (!skipRest) { start += room; return Take(); }
                }
            }
            if (stop < 0) { start = end; continue; }
            afterReturn = span[stop] == '\r';
            start += stop + 1;
            return Take();
        }
    }

    private string Take()
    {
        var text = line.ToString();
        if (line.Capacity > Kept) line = new StringBuilder();
        else line.Clear();
        return text;
    }
}
