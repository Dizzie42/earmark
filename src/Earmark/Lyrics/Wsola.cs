namespace Earmark.Lyrics;

/// <summary>
/// Pitch-preserving time stretch (WSOLA) for whole chunks of 16 kHz audio. The read-ahead player runs faster
/// than speech recognition likes; stretching its audio back toward normal pace keeps Whisper accurate.
/// Output time t corresponds to input time t / factor.
/// </summary>
static class Wsola
{
    const int Window = 640;          // 40 ms
    const int Hop = Window / 2;      // 20 ms output hop, 50% overlap
    const int Tolerance = 160;       // ±10 ms search
    static readonly float[] Hann = MakeHann();

    static float[] MakeHann()
    {
        var w = new float[Window];
        for (int n = 0; n < Window; n++) w[n] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * n / Window));
        return w; // periodic Hann: overlapping halves sum to exactly 1
    }

    /// <summary>Returns <paramref name="input"/> stretched to about <paramref name="factor"/> times its length (factor ≥ 1).</summary>
    public static float[] Stretch(float[] input, double factor)
    {
        if (factor <= 1.001 || input.Length < Window * 2) return input;

        double analysisHop = Hop / factor;
        int frames = (int)((input.Length - Window) / analysisHop) + 1;
        var output = new float[(frames - 1) * Hop + Window];
        int previous = 0;

        for (int m = 0; m < frames; m++)
        {
            int nominal = (int)Math.Round(m * analysisHop);
            int start;
            if (m == 0)
            {
                start = 0;
            }
            else
            {
                // Pick the frame near the nominal position that best continues the previous one.
                int natural = Math.Min(previous + Hop, input.Length - Window);
                int lo = Math.Max(0, nominal - Tolerance), hi = Math.Min(input.Length - Window, nominal + Tolerance);
                start = Math.Clamp(nominal, 0, input.Length - Window);
                double best = double.NegativeInfinity;
                for (int s = lo; s <= hi; s++)
                {
                    double c = 0;
                    for (int j = 0; j < Hop; j += 2) c += input[s + j] * input[natural + j];
                    if (c > best)
                    {
                        best = c;
                        start = s;
                    }
                }
            }

            int at = m * Hop;
            for (int j = 0; j < Window; j++) output[at + j] += Hann[j] * input[start + j];
            previous = start;
        }
        return output;
    }
}
