using System.Buffers.Binary;

namespace MessageLink.SampleServer;

/// <summary>
/// The sample's voicemails and voice messages as sound: a soft hum in syllables, words and phrases, as long as the message says it runs, in a plain WAV,
/// so a phone plays something real without a recording of anybody and draws a waveform that rises and falls as speech does. The phone's demo makes the
/// same sound (SampleMedia.kt).
/// </summary>
internal static class SampleAudio
{
    public const string Prefix = "sample-audio:";
    private const int Rate = 8000;

    public static byte[]? Of(string? id) =>
        id is not null && id.StartsWith(Prefix, StringComparison.Ordinal) && int.TryParse(id.AsSpan(Prefix.Length), out var seconds) && seconds is > 0 and <= 600
            ? Wav(seconds) : null;

    public static byte[] Wav(int seconds)
    {
        var samples = seconds * Rate;
        var wav = new byte[44 + samples * 2];
        var span = wav.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], wav.Length - 8);
        "WAVEfmt "u8.CopyTo(span[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], Rate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], Rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], samples * 2);
        var syllables = Syllables(seconds);
        var next = 0;
        var phase = 0.0;
        for (var i = 0; i < samples; i++)
        {
            var time = i / (double)Rate;
            while (next < syllables.Count && time >= syllables[next].End) next++;
            var value = 0.0;
            if (next < syllables.Count && time >= syllables[next].Start)
            {
                // A syllable swells and fades, its pitch falling a little, with two overtones so it hums rather than beeps.
                var (start, end, loudness, pitch) = syllables[next];
                var x = (time - start) / (end - start);
                phase += 2 * Math.PI * pitch * (1 - 0.15 * x) / Rate;
                value = Math.Sin(Math.PI * x) * loudness * (Math.Sin(phase) + 0.5 * Math.Sin(2 * phase) + 0.25 * Math.Sin(3 * phase)) / 1.75 * 0.3;
            }
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + i * 2)..], (short)(value * short.MaxValue));
        }
        return wav;
    }

    // Speech's rhythm: words of one to three syllables with a short gap after each, and a breath after every three to seven words, each phrase louder
    // or softer than the last. The numbers come
    // from a fixed generator seeded by the length, the same as the phone's, so a recording sounds the same every time and on both samples.
    private static List<(double Start, double End, double Loudness, double Pitch)> Syllables(int seconds)
    {
        var state = (long)seconds + 1;
        double Next() { state = (state * 1103515245 + 12345) & 0x7fffffff; return state / 2147483648.0; }
        var syllables = new List<(double, double, double, double)>();
        var at = 0.2;
        while (at < seconds - 0.4)
        {
            var phrase = 0.35 + Next() * 0.65;
            var words = 3 + (int)(Next() * 5);
            for (var word = 0; word < words && at < seconds - 0.4; word++)
            {
                var count = 1 + (int)(Next() * 3);
                for (var syllable = 0; syllable < count; syllable++)
                {
                    var length = 0.1 + Next() * 0.14;
                    syllables.Add((at, at + length, phrase * (0.2 + Next() * 0.8), 140 + Next() * 60));
                    at += length + 0.015;
                }
                at += 0.05 + Next() * 0.1;
            }
            at += 0.45 + Next() * 0.8;
        }
        return syllables;
    }
}
