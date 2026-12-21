using System.Text.RegularExpressions;
using Whisper.net;

namespace Earmark.Lyrics;

/// <summary>The Whisper model, loaded once; each <see cref="Transcriber"/> makes its own processor from it.</summary>
sealed class SpeechModel : IDisposable
{
    readonly WhisperFactory _factory;

    SpeechModel(WhisperFactory factory) => _factory = factory;

    public static Task<SpeechModel> LoadAsync(string path) => Task.Run(() => new SpeechModel(WhisperFactory.FromPath(path)));

    /// <summary>
    /// Names and words from the book being played (its guide), handed to Whisper as preceding text so it spells them
    /// right. Transcribers pick a change up at their next chunk.
    /// </summary>
    public volatile string? Prompt;

    public WhisperProcessor CreateProcessor(int threads) => CreateProcessor(threads, Prompt);

    public WhisperProcessor CreateProcessor(int threads, string? prompt)
    {
        var builder = _factory.CreateBuilder().WithLanguage("en").WithThreads(Math.Max(1, threads));
        if (!string.IsNullOrWhiteSpace(prompt)) builder = builder.WithPrompt(prompt);
        return builder.Build();
    }

    /// <summary>Only after every processor made from it has been disposed.</summary>
    public void Dispose() => _factory.Dispose();
}

/// <summary>
/// Turns captured audio into transcript lines placed in the book. Audio from an <see cref="IAudioFeed"/> is cut into
/// chunks at natural pauses; each chunk is placed in the book using the player positions reported alongside it
/// (<see cref="UpdatePlayback"/>), skipped if that stretch is already transcribed, stretched back toward normal pace if
/// the player ran fast, and run through Whisper locally. Results go to the current <see cref="BookTranscript"/>.
/// </summary>
sealed class Transcriber : IAsyncDisposable
{
    /// <param name="MinChunk">Seconds of captured audio: never cut shorter than this while playing.</param>
    /// <param name="TargetChunk">Seconds of captured audio: start looking for a pause to cut at.</param>
    /// <param name="MaxSpeechRate">Faster audio than this is stretched back to this pace before Whisper hears it.</param>
    public sealed record Options(string Name, double MinChunk, double TargetChunk, double MaxSpeechRate);

    const int Hz = AudioTap.SampleRate;
    const int Frame = Hz / 10;          // 100 ms analysis frame
    const int MaxBacklog = Hz * 60;     // if Whisper falls behind, drop audio older than this
    const float SilenceRms = 0.002f;    // below this a chunk is silence (Whisper invents text on silence)

    static readonly Regex NonSpeech = new(@"^[\[\(\*♪].*[\]\)\*♪]$|^[\s\.\-♪]*$", RegexOptions.Compiled);

    WhisperProcessor _processor;
    readonly SpeechModel? _speech;  // to remake the processor when the book's names change
    readonly int _threads;
    string? _promptUsed;
    readonly IAudioFeed _feed;
    readonly bool _ownsFeed;
    readonly Options _options;
    readonly object _gate = new();
    readonly List<float> _pending = new();
    readonly List<Anchor> _anchors = new();
    readonly CancellationTokenSource _cts = new();
    readonly Task _loop;
    BookTranscript? _book;
    long _pendingStart;   // sample index of _pending[0]
    long _total;          // samples captured so far
    int _generation;      // bumps on Reset so results from before it are dropped
    bool _quick = true;   // first chunk after a reset is short, so text shows up sooner
    DateTime _lastAudio = DateTime.UtcNow;

    /// <summary>Raised on a background thread.</summary>
    public event Action<string>? Error;

    public bool AppOnly => _feed.AppOnly;

    /// <summary>Player position at a given capture sample count.</summary>
    readonly record struct Anchor(long Sample, double Time, double Rate, bool Paused);

    public Transcriber(WhisperProcessor processor, IAudioFeed feed, bool ownsFeed, Options options, SpeechModel? speech = null, int threads = 2)
    {
        _processor = processor;
        _speech = speech;
        _threads = threads;
        _promptUsed = speech?.Prompt;
        _feed = feed;
        _ownsFeed = ownsFeed;
        _options = options;
        _feed.Samples += OnSamples;
        _feed.Failed += OnFeedFailed;
        _loop = Task.Run(LoopAsync);
    }

    void OnFeedFailed(string message) => Error?.Invoke("Audio capture stopped: " + message);

    public void SetBook(BookTranscript? book)
    {
        lock (_gate)
        {
            _book = book;
            ResetLocked();
        }
    }

    /// <summary>Called whenever the player reports its position, so captured audio can be placed in the book.</summary>
    public void UpdatePlayback(double time, double rate, bool paused)
    {
        lock (_gate)
        {
            _anchors.Add(new Anchor(_total, time, rate, paused));
            if (_anchors.Count > 4000) _anchors.RemoveRange(0, 1000);
        }
    }

    /// <summary>Forget buffered audio and positions (after a seek: what's buffered belongs to the old spot).</summary>
    public void Reset()
    {
        lock (_gate) ResetLocked();
    }

    void ResetLocked()
    {
        _pendingStart += _pending.Count;
        _pending.Clear();
        _anchors.Clear();
        _generation++;
        _quick = true;
    }

    void OnSamples(float[] samples)
    {
        lock (_gate)
        {
            _pending.AddRange(samples);
            _total += samples.Length;
            _lastAudio = DateTime.UtcNow;
            if (_pending.Count > MaxBacklog)
            {
                int drop = _pending.Count - MaxBacklog;
                _pending.RemoveRange(0, drop);
                _pendingStart += drop;
            }
        }
    }

    async Task LoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(200, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            var chunk = TakeChunk(out long start, out int generation, out var book, out var span);
            if (chunk == null || book == null || span is not (double from, double to, double rate)) continue;

            // Already transcribed (by the read-ahead player, or an earlier listen)? Nothing to do.
            if (book.CoveredFraction(from, to) >= 0.8) continue;

            if (Rms(chunk) < SilenceRms)
            {
                book.Add(from, to, Array.Empty<TranscriptLine>());
                continue;
            }

            // The book's names changed (its guide came in, or another book): Whisper gets them from this chunk on.
            if (_speech != null && _speech.Prompt is var prompt && prompt != _promptUsed)
            {
                _promptUsed = prompt;
                try
                {
                    var fresh = _speech.CreateProcessor(_threads, prompt);
                    _processor.Dispose();
                    _processor = fresh;
                }
                catch (Exception ex)
                {
                    Error?.Invoke("couldn't give Whisper the book's names: " + ex.Message);
                }
            }

            double factor = rate > _options.MaxSpeechRate ? rate / _options.MaxSpeechRate : 1;
            var audio = factor > 1.001 ? Wsola.Stretch(chunk, factor) : chunk;
            var lines = new List<TranscriptLine>();
            bool stale = false;
            try
            {
                await foreach (var segment in _processor.ProcessAsync(audio, token).ConfigureAwait(false))
                {
                    if (generation != Volatile.Read(ref _generation))
                    {
                        stale = true;
                        break;
                    }
                    var text = segment.Text?.Trim();
                    if (string.IsNullOrEmpty(text) || NonSpeech.IsMatch(text)) continue;

                    long s = start + (long)(segment.Start.TotalSeconds / factor * Hz);
                    long e = start + (long)(segment.End.TotalSeconds / factor * Hz);
                    if (PositionAt(s, generation) is not double ts) continue;
                    double te = PositionAt(e, generation) ?? ts;
                    lines.Add(new TranscriptLine(text, ts, Math.Max(ts, te)));
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Error?.Invoke(ex.Message);
                continue;
            }

            if (!stale && generation == Volatile.Read(ref _generation))
                book.Add(from, to, lines);
        }
    }

    /// <summary>
    /// Takes the next chunk to transcribe, ending at the quietest moment past the target length (or everything once
    /// playback stops), with the stretch of the book it covers. Audio that can't be placed is dropped.
    /// </summary>
    float[]? TakeChunk(out long start, out int generation, out BookTranscript? book, out (double, double, double)? span)
    {
        lock (_gate)
        {
            span = null;
            book = _book;
            generation = _generation;

            // Audio from before the first reported position can't be placed in the book.
            if (_anchors.Count > 0 && _pendingStart < _anchors[0].Sample)
            {
                int drop = (int)Math.Min(_pending.Count, _anchors[0].Sample - _pendingStart);
                _pending.RemoveRange(0, drop);
                _pendingStart += drop;
            }
            start = _pendingStart;
            int n = _pending.Count;
            if (n < Hz / 2 || _anchors.Count == 0) return null;

            double minSeconds = _quick ? Math.Min(2.5, _options.MinChunk) : _options.MinChunk;
            double targetSeconds = _quick ? Math.Min(4, _options.TargetChunk) : _options.TargetChunk;
            int min = (int)(minSeconds * Hz), target = (int)(targetSeconds * Hz);
            bool stopped = _anchors[^1].Paused || DateTime.UtcNow - _lastAudio > TimeSpan.FromSeconds(1);
            int cut;
            if (n >= target) cut = QuietestCut(min, n);
            else if (stopped) cut = n;
            else return null;

            var chunk = _pending.GetRange(0, cut).ToArray();
            _pending.RemoveRange(0, cut);
            _pendingStart += cut;
            _quick = false;
            span = SpanLocked(start, start + cut);
            return chunk;
        }
    }

    int QuietestCut(int min, int n)
    {
        int best = n;
        double bestEnergy = double.MaxValue;
        for (int i = min; i + Frame <= n; i += Frame / 2)
        {
            double energy = 0;
            for (int j = i; j < i + Frame; j++) energy += _pending[j] * _pending[j];
            if (energy < bestEnergy)
            {
                bestEnergy = energy;
                best = i + Frame / 2;
            }
        }
        return best;
    }

    /// <summary>
    /// The book stretch [from, to] that samples [first, last) cover, and the player's rate over it; null if the
    /// player jumped in the middle (a seek we weren't told about), since the audio can't be placed reliably then.
    /// </summary>
    (double, double, double)? SpanLocked(long first, long last)
    {
        if (PositionLocked(first) is not double from || PositionLocked(last) is not double to) return null;

        int i0 = 0; // last position report at or before the chunk's start
        for (int i = _anchors.Count - 1; i >= 0; i--)
            if (_anchors[i].Sample <= first) { i0 = i; break; }

        double rateSum = 0;
        int rateCount = 0;
        for (int i = i0; i < _anchors.Count && _anchors[i].Sample <= last; i++)
        {
            var b = _anchors[i];
            if (!b.Paused) { rateSum += b.Rate; rateCount++; }
            if (i == i0) continue;
            var a = _anchors[i - 1];
            double moved = b.Time - a.Time;
            double possible = a.Paused ? 0 : (b.Sample - a.Sample) / (double)Hz * Math.Max(a.Rate, b.Rate);
            if (moved < -1 || moved > possible + 2) return null; // jumped: can't place this audio
        }
        if (!(to - from > 0.3)) return null;
        return (from, to, rateCount > 0 ? rateSum / rateCount : 1);
    }

    double? PositionAt(long sample, int generation)
    {
        lock (_gate) return generation == _generation ? PositionLocked(sample) : null;
    }

    double? PositionLocked(long sample)
    {
        for (int i = _anchors.Count - 1; i >= 0; i--)
        {
            var a = _anchors[i];
            if (a.Sample <= sample)
                return a.Paused ? a.Time : a.Time + (sample - a.Sample) / (double)Hz * a.Rate;
        }
        return null;
    }

    static float Rms(float[] samples)
    {
        double sum = 0;
        foreach (var v in samples) sum += v * v;
        return (float)Math.Sqrt(sum / Math.Max(1, samples.Length));
    }

    /// <summary>Stops transcribing; <see cref="Stopped"/> then says whether Whisper stopped cleanly (so the model can be freed).</summary>
    public async ValueTask DisposeAsync()
    {
        _feed.Samples -= OnSamples;
        _feed.Failed -= OnFeedFailed;
        if (_ownsFeed) _feed.Dispose();
        _cts.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch { }

        // Only free Whisper once it has stopped; freeing it mid-inference would crash the process.
        if (_loop.IsCompleted)
        {
            _processor.Dispose();
            Stopped = true;
        }
        _cts.Dispose();
    }

    /// <summary>True once disposed cleanly.</summary>
    public bool Stopped { get; private set; }
}
