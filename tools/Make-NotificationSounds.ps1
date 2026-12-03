# Regenerates Message Link's own notification sounds (src\MessageLink.App\Assets\Sounds) from code: no recordings or samples.
# Change a sound in All below, run this, and listen.
param([string]$OutDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\MessageLink.App\Assets\Sounds'))
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Add-Type -TypeDefinition @'
using System;
using System.IO;
public sealed class Mix {
    public const int Rate = 44100;
    public double[] L, R;
    public Mix(double seconds) { L = new double[(int)(seconds * Rate)]; R = new double[L.Length]; }
    public void Tone(double start, double f, double attack, double decay, double gain, double cents = 6, double fmRatio = 0, double fmIndex = 0, double fmDecay = 0.2, double glideTo = 0, double glideTime = 0.2) {
        int first = (int)(start * Rate);
        double spread = Math.Pow(2, cents / 1200), pl = 0, pr = 0, ml = 0, mr = 0;
        for (int i = first; i < L.Length; i++) {
            double t = (i - first) / (double)Rate, freq = f;
            if (glideTo > 0) { double x = Math.Min(t / glideTime, 1); x = x * x * (3 - 2 * x); freq = f + (glideTo - f) * x; }
            double fl = freq * spread, fr = freq / spread;
            pl += 2 * Math.PI * fl / Rate; pr += 2 * Math.PI * fr / Rate;
            ml += 2 * Math.PI * fl * fmRatio / Rate; mr += 2 * Math.PI * fr * fmRatio / Rate;
            double env = (1 - Math.Exp(-t / attack)) * Math.Exp(-t / decay) * gain;
            double idx = fmIndex * Math.Exp(-t / fmDecay);
            L[i] += env * (Math.Sin(pl + idx * Math.Sin(ml)) + 0.1 * Math.Sin(2 * pl));
            R[i] += env * (Math.Sin(pr + idx * Math.Sin(mr)) + 0.1 * Math.Sin(2 * pr));
        }
    }
    static double[] Verb(double[] input, int offset) {
        int[] combs = { 1557 + offset, 1617 + offset, 1491 + offset, 1422 + offset };
        var output = new double[input.Length];
        foreach (var d in combs) {
            var line = new double[d]; double damp = 0; int p = 0;
            for (int i = 0; i < input.Length; i++) {
                double y = line[p]; damp = y * 0.55 + damp * 0.45;
                line[p] = input[i] + damp * 0.8; p = (p + 1) % d; output[i] += y * 0.25;
            }
        }
        foreach (var d in new[] { 225 + offset, 556 + offset }) {
            var line = new double[d]; int p = 0;
            for (int i = 0; i < output.Length; i++) {
                double y = line[p], v = output[i];
                line[p] = v + y * 0.5; p = (p + 1) % d; output[i] = y - v * 0.5;
            }
        }
        return output;
    }
    public string Save(string path, double wet = 0.3) {
        var wl = Verb(L, 0); var wr = Verb(R, 23);
        double peak = 1e-9;
        for (int i = 0; i < L.Length; i++) { L[i] += wl[i] * wet; R[i] += wr[i] * wet; peak = Math.Max(peak, Math.Max(Math.Abs(L[i]), Math.Abs(R[i]))); }
        double scale = 0.72 / peak; int fade = Rate / 12;
        for (int i = 0; i < L.Length; i++) { double tail = Math.Min((L.Length - 1 - i) / (double)fade, 1); L[i] *= scale * tail; R[i] *= scale * tail; }
        using (var w = new BinaryWriter(File.Create(path))) {
            int bytes = L.Length * 4;
            w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + bytes);
            w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)2);
            w.Write(Rate); w.Write(Rate * 4); w.Write((short)4); w.Write((short)16);
            w.Write(System.Text.Encoding.ASCII.GetBytes("data")); w.Write(bytes);
            for (int i = 0; i < L.Length; i++) { w.Write((short)Math.Round(L[i] * 32767)); w.Write((short)Math.Round(R[i] * 32767)); }
        }
        return Path.GetFileName(path) + " " + (L.Length / (double)Rate).ToString("0.00") + "s";
    }
    public static string[] Singles(string d) {
        var a = new Mix(0.9); a.Tone(0, 261.63, 0.008, 0.2, 0.9, 5, 2, 0.6, 0.08);
        var b = new Mix(1.3); b.Tone(0, 196, 0.04, 0.45, 0.9, 7);
        var c = new Mix(1.2); c.Tone(0, 329.63, 0.03, 0.4, 0.85, 9);
        var e = new Mix(1.0); e.Tone(0, 392, 0.006, 0.3, 0.85, 5, 3, 0.5, 0.1);
        var g = new Mix(0.7); g.Tone(0, 440, 0.004, 0.1, 0.8, 4, 2, 0.4, 0.04);
        return new[] {
            a.Save(Path.Combine(d, "pulse.wav")), b.Save(Path.Combine(d, "hum.wav")), c.Save(Path.Combine(d, "glow.wav")),
            e.Save(Path.Combine(d, "beacon.wav")), g.Save(Path.Combine(d, "blip.wav")),
        };
    }
    public static string[] All(string d) {
        var a = new Mix(1.3); a.Tone(0, 196, 0.03, 0.42, 0.9, 7, 2, 0.9, 0.18, 293.66, 0.18);
        var b = new Mix(1.2); b.Tone(0, 293.66, 0.012, 0.22, 0.9, 6, 2, 0.8, 0.09); b.Tone(0.17, 440, 0.012, 0.32, 0.8, 6, 2, 0.8, 0.09);
        var c = new Mix(1.6); c.Tone(0, 220, 0.05, 0.5, 0.65, 8); c.Tone(0.12, 329.63, 0.05, 0.5, 0.55, 8); c.Tone(0.24, 392, 0.05, 0.55, 0.5, 8, 1, 0.5, 0.2);
        var e = new Mix(1.3); e.Tone(0, 98, 0.006, 0.16, 1, 4, 1, 1.4, 0.05); e.Tone(0.2, 329.63, 0.03, 0.34, 0.5, 7, 2, 0.5, 0.12);
        var f = new Mix(1.1); foreach (var s in new[] { 0.0, 0.12, 0.24 }) f.Tone(s, 311.13, 0.008, 0.06, 0.9, 5, 3, 0.6, 0.03); f.Tone(0.36, 415.3, 0.012, 0.26, 0.75, 6, 2, 0.5, 0.1);
        var g = new Mix(1.7); foreach (var n in new[] { 146.83, 220, 293.66, 349.23 }) g.Tone(0, n, 0.14, 0.5, 0.42, 9);
        var h = new Mix(1.1); h.Tone(0, 523.25, 0.02, 0.32, 0.85, 6, 2, 0.7, 0.14, 261.63, 0.28);
        var i = new Mix(1.7); i.Tone(0, 196, 0.012, 0.55, 0.9, 4, 1.41, 1.6, 0.3);
        return new[] {
            a.Save(Path.Combine(d, "wake.wav")), b.Save(Path.Combine(d, "acknowledge.wav")), c.Save(Path.Combine(d, "signal.wav")), e.Save(Path.Combine(d, "dock.wav")),
            f.Save(Path.Combine(d, "transmission.wav")), g.Save(Path.Combine(d, "swell.wav")), h.Save(Path.Combine(d, "descent.wav")), i.Save(Path.Combine(d, "resonance.wav")),
        };
    }
}
'@
[Mix]::All($OutDir)
[Mix]::Singles($OutDir)
