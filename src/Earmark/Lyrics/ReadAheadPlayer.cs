using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;

namespace Earmark.Lyrics;

/// <summary>
/// A second, hidden copy of Audible's web player that runs ahead of you so the lyrics are ready before you hear
/// them. It plays far below hearing (its audio is captured from its own browser process, turned back up and
/// transcribed), at 3× so it pulls ahead, and it can never save a position to your Audible account: those requests
/// are answered locally and never sent. It has no effect on the player you hear.
/// </summary>
sealed class ReadAheadPlayer : IAsyncDisposable
{
    public const double Quiet = 0.0005;     // ≈ 66 dB below the volume you listen at
    public const double Rate = 3.0;
    const double MaxSpeechRate = 1.5;       // Whisper hears it stretched back to this pace
    const double LoudLimit = Quiet * 20;    // captured level that means something is audible: shut down

    readonly CoreWebView2Environment _env;
    readonly CoreWebView2Controller _controller;
    readonly CoreWebView2 _core;
    readonly SpeechModel _speech;
    readonly string _script;
    readonly DateTime _openedAt = DateTime.UtcNow;
    readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    BookTranscript _book;
    ScaledFeed? _feed;
    Transcriber? _transcriber;
    bool _captureStarting, _failed, _disposed, _pageReady, _everLoaded;
    bool _bridgeSeen, _sawAudio, _sawPlaying; // for the log, and for saying why it didn't start
    string? _lastPage;
    double? _seekTarget;
    DateTime _seekAt;

    public double Time { get; private set; }
    public double Duration { get; private set; }
    public bool Paused { get; private set; } = true;
    /// <summary>The book is loaded in it (it can be steered; capture starts once it plays).</summary>
    bool Loaded => _pageReady && Duration > 0;

    /// <summary>When it first actually played (streamed) the book; null until then.</summary>
    public DateTime? StreamingSince { get; private set; }

    /// <summary>Loaded and being transcribed.</summary>
    public bool Ready => Loaded && _transcriber != null;

    /// <summary>Raised on the UI thread when it stops working; it's then shut down.</summary>
    public event Action<string>? Failed;

    ReadAheadPlayer(CoreWebView2Environment env, CoreWebView2Controller controller, SpeechModel speech, BookTranscript book, string script)
    {
        _env = env;
        _controller = controller;
        _core = controller.CoreWebView2;
        _speech = speech;
        _book = book;
        _script = script;
    }

    /// <summary>Opens the hidden player for the book at <paramref name="playerUrl"/>, signed in like <paramref name="main"/>.</summary>
    /// <param name="profile">Its browser profile folder: each player running at once needs its own (and its own process).</param>
    public static async Task<ReadAheadPlayer> StartAsync(IntPtr parentWindow, CoreWebView2 main, string playerUrl,
        SpeechModel speech, BookTranscript book, string profile = "ReadAhead")
    {
        // Its own browser profile and process, so its audio can be captured separately from the player you hear.
        var options = new CoreWebView2EnvironmentOptions(
            "--autoplay-policy=no-user-gesture-required " +
            "--disable-features=HardwareMediaKeyHandling,MediaSessionService,CalculateNativeWinOcclusion " +
            "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows");
        var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppPaths.Root, profile), options);
        var controller = await env.CreateCoreWebView2ControllerAsync(parentWindow);
        // "Visible" as far as the page knows (a hidden page may never start its player), but placed outside the
        // window at a normal size, so nothing of it ever shows.
        controller.Bounds = new System.Drawing.Rectangle(-5000, -5000, 1024, 768);
        controller.IsVisible = true;

        var script = Scripts.ReadAheadBridge.Replace("__QUIET__", Quiet.ToString(CultureInfo.InvariantCulture));
        var player = new ReadAheadPlayer(env, controller, speech, book, script);
        try
        {
            await player.OpenAsync(main, playerUrl);
        }
        catch
        {
            await player.DisposeAsync();
            throw;
        }
        return player;
    }

    async Task OpenAsync(CoreWebView2 main, string playerUrl)
    {
        var settings = _core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;

        await CopySignInAsync(main, playerUrl);

        // This player must never report anything back to Audible: not your position or bookmarks, not that it listened
        // (your listening stats) and not that it reached the end (Audible would mark the book finished). Every request
        // that sends something (anything but a GET) is answered here instead, except the few playing the book needs.
        foreach (var context in new[] { CoreWebView2WebResourceContext.XmlHttpRequest, CoreWebView2WebResourceContext.Fetch,
                     CoreWebView2WebResourceContext.Ping, CoreWebView2WebResourceContext.Other, CoreWebView2WebResourceContext.Document })
            _core.AddWebResourceRequestedFilter("*", context);
        _core.WebResourceRequested += OnWebResourceRequested;

        await _core.AddScriptToExecuteOnDocumentCreatedAsync(_script);
        _core.DOMContentLoaded += async (_, _) =>
        {
            try { await _core.ExecuteScriptAsync(_script); } catch { }
        };
        _core.WebMessageReceived += OnMessage;
        _core.NewWindowRequested += (_, e) => e.Handled = true;
        _core.NavigationCompleted += (_, e) =>
        {
            _lastPage = _core.Source;
            string line = $"read-ahead: page {(e.IsSuccess ? "loaded" : "failed (" + e.WebErrorStatus + ")")} HTTP {e.HttpStatusCode} {Clip(_core.Source)}";
            if (e.IsSuccess) PlaybackLog.Detail(line);
            else PlaybackLog.Write(line); // (a failure is worth keeping)
        };
        _core.Navigate(playerUrl);
        PlaybackLog.Detail($"read-ahead: opening {Clip(playerUrl)}");
    }

    /// <summary>Copies Audible's (and Amazon's) cookies from the main player so this one is signed in too.</summary>
    async Task CopySignInAsync(CoreWebView2 main, string playerUrl)
    {
        var uri = new Uri(playerUrl);
        string amazonHost = Regex.Replace(uri.Host, "audible", "amazon", RegexOptions.IgnoreCase);
        int copied = 0;
        foreach (var source in new[] { playerUrl, $"{uri.Scheme}://{uri.Host}/", $"https://{amazonHost}/" })
        {
            foreach (var c in await main.CookieManager.GetCookiesAsync(source))
            {
                var cookie = _core.CookieManager.CreateCookie(c.Name, c.Value, c.Domain, c.Path);
                cookie.IsHttpOnly = c.IsHttpOnly;
                cookie.IsSecure = c.IsSecure;
                cookie.SameSite = c.SameSite;
                if (!c.IsSession) cookie.Expires = c.Expires;
                _core.CookieManager.AddOrUpdateCookie(cookie);
                copied++;
            }
        }
        PlaybackLog.Detail($"read-ahead: copied {copied} cookies");
    }

    /// <summary>What a hidden player may still send: getting the book to play (its license and stream). Everything else is answered here.</summary>
    static readonly Regex PlaybackOnly = new(@"licen[cs]e|/drm|widevine|playready|/content/[^/?]+/(metadata|chapters)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    readonly HashSet<string> _requestsLogged = new();

    void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        string method = e.Request.Method ?? "GET";
        if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
            || method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
            return; // reading is harmless (and the player needs it)
        string url = e.Request.Uri;
        bool allowed = PlaybackOnly.IsMatch(url);
        if (!allowed) e.Response = _env.CreateWebResourceResponse(null, 204, "No Content", "");
        // Each kind once per player: what it tried to send, and whether it went (address only: no query, no contents).
        string where = Regex.Replace(url, @"[?#].*$", "");
        if (_requestsLogged.Count < 200 && _requestsLogged.Add(method + " " + where))
            PlaybackLog.Detail($"read-ahead: {(allowed ? "let through" : "blocked")} {method} {Clip(where)}");
    }

    void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            switch (type)
            {
                case "ready":
                    if (!_bridgeSeen) PlaybackLog.Detail($"read-ahead: player page running ({Clip(_core.Source)})");
                    _bridgeSeen = true;
                    break;
                case "state":
                    if (!_sawAudio && root.TryGetProperty("hasAudio", out var h) && h.ValueKind == JsonValueKind.True)
                    {
                        _sawAudio = true;
                        PlaybackLog.Detail("read-ahead: audio found");
                    }
                    OnState(Num(root, "time"), Num(root, "duration"), Num(root, "rate"),
                        root.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True,
                        root.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True);
                    break;
                case "seeked":
                    double at = Num(root, "time");
                    if (_seekTarget is double target && Math.Abs(at - target) < 3) _seekTarget = null;
                    _transcriber?.Reset(); // anything captured during the seek belongs to the old spot
                    Time = at;
                    break;
                case "loud":
                    Fail("its audio was turned up by the page, so it was stopped");
                    break;
                case "error":
                    PlaybackLog.Write("read-ahead: player error " + (root.TryGetProperty("text", out var x) ? x.GetString() : "?"));
                    break;
            }
        }
        catch (JsonException)
        {
        }
    }

    DateTime _endStopAt;

    void OnState(double time, double duration, double rate, bool paused, bool ready)
    {
        Time = time;
        Duration = duration;
        Paused = paused;
        _pageReady = ready;
        if (Loaded && !_everLoaded) PlaybackLog.Write($"read-ahead: book loaded at {time:0}s ({(paused ? "paused" : "playing")})");
        if (Loaded) _everLoaded = true;
        if (Loaded && !paused && !_sawPlaying)
        {
            _sawPlaying = true;
            PlaybackLog.Write($"read-ahead: playing (at {Rate:0.#}x)");
        }
        if (Loaded && !paused) StreamingSince ??= DateTime.UtcNow;
        // Never play into the last minute of the book (see EndMargin), whatever asked it to.
        if (Loaded && !paused && duration > EndMargin * 2 && time >= duration - EndMargin)
        {
            if (DateTime.UtcNow - _endStopAt > TimeSpan.FromSeconds(2))
            {
                _endStopAt = DateTime.UtcNow;
                Post("pause");
                PlaybackLog.Write("read-ahead: stopped short of the end of the book (so Audible doesn't count it as finished)");
            }
            return;
        }
        if (_seekTarget is double target)
        {
            if (Math.Abs(time - target) < 3) _seekTarget = null;
            else return; // still reporting the old spot: don't place audio with it
        }
        _transcriber?.UpdatePlayback(time, rate > 0 ? rate : Rate, paused || !ready);

        if (ready && !paused && _transcriber == null && !_captureStarting) _ = StartCaptureAsync();
        if (!_everLoaded && DateTime.UtcNow - _openedAt > TimeSpan.FromSeconds(60)) Fail(WhyNotLoaded());
    }

    async Task StartCaptureAsync()
    {
        _captureStarting = true;
        try
        {
            var tap = await AudioTap.StartAsync((int)_core.BrowserProcessId, allowSystemFallback: false);
            if (!tap.IsFloat)
            {
                tap.Dispose();
                Fail("this PC only offers 16-bit capture, which can't lift its quiet audio cleanly");
                return;
            }
            if (_disposed) { tap.Dispose(); return; }
            _feed = new ScaledFeed(tap, 1 / Quiet, LoudLimit);
            _feed.Loud += () => _ui?.Post(_ => Fail("its audio reached a level you could hear, so it was stopped"), null);
            int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            _transcriber = new Transcriber(_speech.CreateProcessor(threads), _feed, ownsFeed: true,
                new Transcriber.Options("read-ahead", MinChunk: 7, TargetChunk: 11, MaxSpeechRate: MaxSpeechRate), _speech, threads);
            _transcriber.SetBook(_book);
            _transcriber.Error += message => PlaybackLog.Write("read-ahead transcriber: " + message);
            PlaybackLog.Write("read-ahead: capturing and transcribing");
        }
        catch (Exception ex)
        {
            Fail("couldn't capture its audio: " + ex.Message);
        }
        finally
        {
            _captureStarting = false;
        }
    }

    /// <summary>
    /// Keeps the transcript ahead of you: called twice a second with where you are. It transcribes the next
    /// <paramref name="ahead"/> seconds first, then the <paramref name="behind"/> seconds before you, then rests.
    /// Jumps are followed automatically, since the stretch around the new spot is what's missing.
    /// </summary>
    public void Steer(double playhead, double userRate, double ahead, double behind) =>
        SteerCore(playhead, userRate, ahead, behind, HeadStartSeconds);

    /// <summary>
    /// For a helper while the whole book is transcribed: works through what's missing in [<paramref name="from"/>,
    /// <paramref name="to"/>), then rests.
    /// </summary>
    public void SteerShare(double from, double to) => SteerCore(from, 1, Math.Max(0, to - from), 0, headStart: 0);

    void SteerCore(double playhead, double userRate, double ahead, double behind, double headStart)
    {
        if (_failed) return;
        if (!Loaded)
        {
            // (Briefly not ready while it seeks or buffers is normal; only a book that never loads is a failure.)
            if (!_everLoaded && DateTime.UtcNow - _openedAt > TimeSpan.FromSeconds(75)) Fail(WhyNotLoaded());
            return;
        }
        if (_transcriber == null && !_captureStarting && DateTime.UtcNow - _openedAt > TimeSpan.FromSeconds(90))
        {
            Fail("its audio couldn't be captured");
            return;
        }
        if (_seekTarget != null)
        {
            if (DateTime.UtcNow - _seekAt < TimeSpan.FromSeconds(8)) return;
            _seekTarget = null; // the seek never landed: decide again
        }

        var (move, target) = Decide(_book, playhead, userRate, ahead, behind, Duration, Time, Paused, headStart);
        switch (move)
        {
            case SteerMove.Pause:
                Post("pause");
                break;
            case SteerMove.Play:
                Post("play");
                break;
            case SteerMove.SeekAndPlay:
                _seekTarget = target;
                _seekAt = DateTime.UtcNow;
                _transcriber?.Reset();
                Post("seek", target);
                Post("play");
                break;
        }
    }

    internal enum SteerMove { None, Pause, Play, SeekAndPlay }

    /// <summary>What the read-ahead player should do next, given where you are and what's transcribed.</summary>
    /// <summary>
    /// Hidden players stop this far from the end of the book (just credits there), so Audible never sees one reach the end
    /// and counts the book as finished.
    /// </summary>
    internal const double EndMargin = 60;

    internal static (SteerMove Move, double Target) Decide(BookTranscript book, double playhead, double userRate,
        double ahead, double behind, double duration, double time, bool paused, double headStart = HeadStartSeconds)
    {
        double end = Math.Max(0, duration - EndMargin);
        double from = Math.Clamp(playhead, 0, end);
        double? gap = book.FirstGap(from, Math.Min(end, from + ahead))
                      ?? book.FirstGap(Math.Max(0, from - behind), from);
        if (gap is not double g) return (paused ? SteerMove.None : SteerMove.Pause, 0);

        // Already heading through the gap? (It runs up to a chunk or two ahead of what's transcribed.)
        if (!paused && time >= g - 3 && time <= g + 120) return (SteerMove.None, 0);
        if (paused && time >= g - 3 && time <= g + 5) return (SteerMove.Play, 0);

        // Nothing transcribed where you are (just opened or jumped): start a little ahead of you, so it's ahead
        // for good after its first couple of chunks. Live captions cover those first seconds; it fills them in later.
        double target = g;
        if (g <= from + 1) target = Math.Min(end, from + headStart * Math.Max(1, userRate));
        return (SteerMove.SeekAndPlay, Math.Max(0, target - 2));
    }

    /// <summary>Wall-clock seconds of listening the read-ahead skips over when it starts cold (see <see cref="Decide"/>).</summary>
    internal const double HeadStartSeconds = 14;

    /// <summary>Switches to another book's transcript (same player page).</summary>
    public void SetBook(BookTranscript book)
    {
        _book = book;
        _transcriber?.SetBook(book);
    }

    void Post(string action, double? value = null)
    {
        if (_disposed) return;
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(new { action, value })); } catch { }
    }

    /// <summary>Why the book never loaded, as far as can be told.</summary>
    string WhyNotLoaded()
    {
        string page = _lastPage ?? _core.Source ?? "";
        if (Regex.IsMatch(page, @"signin|/ap/|login", RegexOptions.IgnoreCase))
            return "it isn't signed in (it was sent to the sign-in page)";
        if (!_bridgeSeen) return $"its player page never started ({Clip(page)})";
        if (!_sawAudio) return "Audible's page never set up its audio";
        return "Audible's page never loaded the audio";
    }

    void Fail(string why)
    {
        if (_failed) return;
        _failed = true;
        PlaybackLog.Write("read-ahead stopped: " + why);
        Post("pause");
        Failed?.Invoke(why);
    }

    static double Num(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    static string Clip(string text) => text.Length <= 200 ? text : text[..200] + "…";

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _core.WebMessageReceived -= OnMessage; } catch { }
        var transcriber = _transcriber;
        _transcriber = null;
        try { _controller.Close(); } catch { } // closes the hidden page; its audio stops with it
        if (transcriber != null) await transcriber.DisposeAsync().ConfigureAwait(false);
        else _feed?.Dispose();
    }

    /// <summary>
    /// Lifts the read-ahead player's very quiet capture back to normal level for Whisper, and raises
    /// <see cref="Loud"/> if anything in it is loud enough to be heard (then it's stopped at once).
    /// </summary>
    sealed class ScaledFeed : IAudioFeed
    {
        readonly AudioTap _tap;
        readonly float _gain, _loud;
        bool _wasLoud;
        public event Action<float[]>? Samples;
        public event Action<string>? Failed;
        public event Action? Loud;
        public bool AppOnly => _tap.AppOnly;

        public ScaledFeed(AudioTap tap, double gain, double loud)
        {
            _tap = tap;
            _gain = (float)gain;
            _loud = (float)loud;
            tap.Samples += OnSamples;
            tap.Failed += message => Failed?.Invoke(message);
        }

        void OnSamples(float[] raw)
        {
            float peak = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                float v = Math.Abs(raw[i]);
                if (v > peak) peak = v;
            }
            if (peak > _loud && !_wasLoud)
            {
                _wasLoud = true;
                Loud?.Invoke();
            }

            var scaled = new float[raw.Length];
            for (int i = 0; i < raw.Length; i++) scaled[i] = Math.Clamp(raw[i] * _gain, -1f, 1f);
            Samples?.Invoke(scaled);
        }

        public void Dispose()
        {
            _tap.Samples -= OnSamples;
            _tap.Dispose();
        }
    }
}
