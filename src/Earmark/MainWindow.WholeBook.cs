using System.Windows.Interop;
using Earmark.Lyrics;

namespace Earmark;

/// <summary>
/// Transcribe whole book: besides the usual read-ahead player, two more hidden players each take a share of what's left
/// (split so each has about as much untranscribed audio), so the whole book is done about three times sooner.
/// If any of them can't run, or Audible seems to object, they're closed and the read-ahead player does it all alone.
/// </summary>
public partial class MainWindow
{
    const int WholeBookHelpers = 2;
    readonly ReadAheadPlayer?[] _helpers = new ReadAheadPlayer?[WholeBookHelpers];
    readonly bool[] _helperStarting = new bool[WholeBookHelpers];
    double[]? _shares;     // where each player's share starts: [0] the read-ahead player (from where you were), [k] helper k
    bool _helpersOff;      // for this book: a helper failed or Audible objected

    /// <summary>How many players are transcribing the whole book right now (for the time-left estimate).</summary>
    int WholeBookPlayers => 1 + _helpers.Count(h => h?.Ready == true);

    /// <summary>How far ahead the read-ahead player itself goes while the whole book is transcribed.</summary>
    double WholeBookAhead(double t) =>
        _shares is { } s && !_helpersOff ? Math.Max(ReadAheadTarget, s[1] - t) : _state.Duration;

    /// <summary>A few times a second while lyrics run.</summary>
    void SteerWholeBook(double t)
    {
        if (!_prepareAll || _readAhead == null || _book == null || _state.Duration <= 0 || _helpersOff)
        {
            StopHelpers();
            return;
        }
        if (!_readAhead.Ready) return;
        double end = _state.Duration;
        _shares ??= SplitByMissing(_book, Math.Min(t, end), end, WholeBookHelpers + 1);

        for (int k = 0; k < WholeBookHelpers; k++)
        {
            double from = _shares[k + 1], to = k + 2 < _shares.Length ? _shares[k + 2] : end;
            bool missing = _book.FirstGap(from, Math.Max(from, Math.Min(to, end - ReadAheadPlayer.EndMargin))) != null;
            if (_helpers[k] is { } helper)
            {
                if (missing)
                    helper.SteerShare(from, to);
                else
                {
                    // Its share is done: close it (no point keeping a silent copy of the book open).
                    _helpers[k] = null;
                    _ = helper.DisposeAsync().AsTask();
                    PlaybackLog.Write($"whole book: helper {k + 1} finished its share");
                }
                continue;
            }
            // One at a time, and only for a share that still has something missing.
            if (!_helperStarting.Any(s => s) && missing)
                StartHelper(k);
        }
    }

    /// <summary>Points in [from, end] that split what isn't transcribed yet into <paramref name="count"/> equal amounts.</summary>
    static double[] SplitByMissing(BookTranscript book, double from, double end, int count)
    {
        const double Step = 30;
        double missing = 0;
        for (double a = from; a < end; a += Step) missing += Math.Min(Step, end - a) * (1 - book.CoveredFraction(a, Math.Min(end, a + Step)));
        var shares = new double[count];
        shares[0] = from;
        double each = missing / count, sum = 0;
        int next = 1;
        for (double a = from; a < end && next < count; a += Step)
        {
            sum += Math.Min(Step, end - a) * (1 - book.CoveredFraction(a, Math.Min(end, a + Step)));
            if (sum >= each * next) shares[next++] = Math.Min(end, a + Step);
        }
        for (; next < count; next++) shares[next] = end;
        return shares;
    }

    async void StartHelper(int k)
    {
        int gen = _playerGen;
        var speech = _speech;
        var book = _book;
        var library = LibraryWeb.CoreWebView2;
        string? url = _player?.Source;
        if (library == null || speech == null || book == null || url == null || !IsPlayerUri(url)) return;
        _helperStarting[k] = true;
        try
        {
            var helper = await ReadAheadPlayer.StartAsync(new WindowInteropHelper(this).Handle, library, url, speech, book,
                profile: $"ReadAhead{k + 2}");
            if (gen != _playerGen || book != _book || !_prepareAll || _helpersOff || _readAhead == null)
            {
                await helper.DisposeAsync();
                return;
            }
            helper.Failed += why => HelpersOff($"helper {k + 1} stopped: {why}");
            _helpers[k] = helper;
            PlaybackLog.Write($"whole book: helper {k + 1} transcribing {FormatClock(_shares![k + 1])} on");
        }
        catch (Exception ex)
        {
            HelpersOff($"helper {k + 1} couldn't start: {ex.Message}");
        }
        finally
        {
            _helperStarting[k] = false;
        }
    }

    void HelpersOff(string why)
    {
        if (_helpersOff) return;
        _helpersOff = true;
        PlaybackLog.Write("whole book: " + why + " (carrying on with one player)");
        StopHelpers();
    }

    void StopHelpers()
    {
        for (int k = 0; k < WholeBookHelpers; k++)
        {
            var helper = _helpers[k];
            _helpers[k] = null;
            if (helper != null) _ = helper.DisposeAsync().AsTask();
        }
    }

    /// <summary>A new book, or Transcribe whole book switched: start over.</summary>
    void ResetWholeBook()
    {
        StopHelpers();
        _shares = null;
        _helpersOff = false;
    }

    /// <summary>
    /// Like <see cref="WatchForConflict"/>, for the helpers: if Audible pauses your book on its own soon after a helper
    /// started streaming, close the helpers (the read-ahead player keeps going) and carry on playing.
    /// </summary>
    bool WatchHelpersForConflict(PlayerState before, PlayerState now, bool jumped, DateTime? playingSince)
    {
        var streaming = _helpers.Select(h => h?.StreamingSince).Where(s => s != null).Max();
        if (streaming is not DateTime since) return false;
        if (before.Paused || !now.Paused || !now.HasAudio) return false;
        var t = DateTime.UtcNow;
        if (t - since > TimeSpan.FromSeconds(60) || t - _lastCommandAt < TimeSpan.FromSeconds(3)) return false;
        if (jumped || t - _mainJumpedAt < TimeSpan.FromSeconds(5)) return false;
        if (playingSince is not DateTime playing || t - playing < TimeSpan.FromSeconds(5)) return false;
        if (now.Duration > 0 && now.Time >= now.Duration - 1) return false;
        HelpersOff("Audible paused your book soon after a helper started");
        _ = ResumeSoonAsync();
        return true;
    }

    async Task ResumeSoonAsync()
    {
        await Task.Delay(500);
        if (_player != null && _state.Paused) Command("play");
    }

    static string FormatClock(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"h\:mm\:ss");
}
