using System.Buffers.Binary;

namespace MessageLink.SampleServer;

/// <summary>
/// The sample's voicemails and voice messages as sound: a soft two-note chime every second, as long as the message says it runs, in a plain WAV, so a phone
/// plays something real without a recording of anybody.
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
        for (var i = 0; i < samples; i++)
        {
            // Each second: a note for the first half, the fifth above it for the next quarter, then quiet; each note fades as it goes.
            var within = i % Rate / (double)Rate;
            var (pitch, start, length) = within < 0.5 ? (523.25, 0.0, 0.5) : within < 0.75 ? (783.99, 0.5, 0.25) : (0.0, 0.75, 0.25);
            var fade = pitch == 0 ? 0 : Math.Exp(-6 * (within - start) / length);
            var value = Math.Sin(2 * Math.PI * pitch * i / Rate) * fade * 0.25;
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + i * 2)..], (short)(value * short.MaxValue));
        }
        return wav;
    }
}
