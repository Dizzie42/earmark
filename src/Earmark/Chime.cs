using System.IO;
using System.Media;

namespace Earmark;

/// <summary>
/// A soft two-note chime for when a recap pops up (optional, in the Recaps menu). Made here rather than shipped
/// as a file: a quiet bell-like tone that fades out in under a second.
/// </summary>
static class Chime
{
    static readonly Lazy<byte[]> Wave = new(Make);
    static SoundPlayer? _player;

    public static void Play()
    {
        try
        {
            _player?.Stop();
            _player = new SoundPlayer(new MemoryStream(Wave.Value));
            _player.Play(); // asynchronous
        }
        catch { /* no sound device: nothing to do */ }
    }

    static byte[] Make()
    {
        const int rate = 44100;
        const double length = 1.1, peak = 0.13; // quiet: well under normal listening level
        int n = (int)(rate * length);
        var samples = new double[n];
        // Two notes a fifth apart (A5, then E6 a moment later), each a sine with a touch of its octave, fading out.
        foreach (var (freq, start) in new[] { (880.0, 0.0), (1318.5, 0.16) })
        {
            for (int i = (int)(start * rate); i < n; i++)
            {
                double t = (double)i / rate - start;
                double attack = Math.Min(1, t / 0.012);
                double decay = Math.Exp(-t / 0.28);
                samples[i] += attack * decay * (Math.Sin(2 * Math.PI * freq * t) + 0.18 * Math.Sin(4 * Math.PI * freq * t));
            }
        }
        double max = samples.Max(Math.Abs);
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write("RIFF"u8.ToArray()); w.Write(36 + n * 2); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(n * 2);
        foreach (double s in samples) w.Write((short)Math.Round(s / max * peak * short.MaxValue));
        w.Flush();
        return stream.ToArray();
    }
}
