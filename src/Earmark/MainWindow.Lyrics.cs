using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Earmark.Lyrics;

namespace Earmark;

// Lyrics view: the narration as text, Spotify-lyrics style, highlighted by where Audible actually is.
//
// Two sources fill the book's transcript, both entirely behind the scenes:
//  • Read-ahead: a hidden second copy of Audible's player, far below hearing, runs ahead of you at 3× and is
//    transcribed, so lines are ready before they're spoken. It follows your jumps and keeps ~10 minutes ahead.
//  • Live captions: what you're hearing, transcribed as it plays (a few seconds late). Only used where the
//    read-ahead hasn't been yet, e.g. right after a jump, or if read-ahead is off or unavailable.
// Everything transcribed is saved per book, so it's instant next time.
public partial class MainWindow
{
    static readonly Brush DefaultLyricsBackground = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x24));
    const double ListHalfSpan = 15 * 60;    // the list shows the book ±15 minutes around where you are
    const double ReadAheadTarget = 10 * 60; // keep this far ahead transcribed
    const double ReadBehindTarget = 60;     // and this far behind (for small rewinds)

    readonly DispatcherTimer _lyricsTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly DispatcherTimer _transcriptSaveTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    readonly DispatcherTimer _scrollTween = new() { Interval = TimeSpan.FromMilliseconds(15) };
    ObservableCollection<LyricLine> _lyricLines = new();
    double _listFrom = double.NaN, _listTo = double.NaN; // book stretch currently in the list
    BookTranscript? _book;
    SpeechModel? _speech;
    Transcriber? _live;
    ReadAheadPlayer? _readAhead;
    AudioTap? _appTap;                  // captures the shared browser's audio for live captions; started once, early
    Task<AudioTap?>? _appTapStarting;
    int _appTapPid;
    double _worstLag;                   // player messages arriving late: the browser part of the app was stalled
    DateTime? _lagSince;
    DateTime _lastLateReport = DateTime.MinValue;
    readonly DispatcherTimer _uiHeartbeat = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(250) };
    DateTime _uiBeatAt = DateTime.UtcNow;
    bool _speechLoading, _liveStarting, _liveFailed, _readAheadStarting, _readAheadFailed;
    bool _prepareAll = true; // Transcribe whole book: on for every book (its button turns it off for that book)
    string? _readAheadProblem;
    DateTime _mainJumpedAt = DateTime.UtcNow;   // your player last loaded, seeked or jumped
    DateTime? _mainPlayingSince;                // and has been playing steadily since
    bool _lyricsFollow = true;
    DateTime _manualScrollAt;
    LyricLine? _currentLyric;
    string? _currentAsin, _lyricsStatus;
    ScrollViewer? _lyricsScroll;
    double _scrollTarget;
    int _lyricsTicks;
    CancellationTokenSource? _modelDownload;

    void InitLyrics()
    {
        _settings.LyricsModel = WhisperModels.Normalize(_settings.LyricsModel);
        LyricsList.ItemsSource = _lyricLines;
        LyricsList.SizeChanged += (_, e) =>
            LyricsList.Padding = new Thickness(40, e.NewSize.Height * 0.30, 40, e.NewSize.Height * 0.55);
        _transcriptSaveTimer.Tick += (_, _) => _book?.Save();
        _transcriptSaveTimer.Start();
        _scrollTween.Tick += (_, _) => StepScroll();
        _lyricsTimer.Tick += (_, _) => OnLyricsTick();
        _lyricsTimer.Start();
        // Diagnostics: logs when Earmark's own window stops responding (as opposed to Audible's player stalling).
        _uiHeartbeat.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            double gap = (now - _uiBeatAt).TotalSeconds;
            if (gap > 1.5) PlaybackLog.Detail($"ui stall: Earmark's window didn't respond for {gap:0.0} s");
            _uiBeatAt = now;
        };
        _uiHeartbeat.Start();
        UpdateLyricsPanel();
    }

    // The list's scroll viewer only exists once the Lyrics view has been laid out, so look it up when needed.
    ScrollViewer? LyricsScroll
    {
        get
        {
            if (_lyricsScroll == null)
            {
                LyricsList.ApplyTemplate();
                _lyricsScroll = LyricsList.Template?.FindName("Scroll", LyricsList) as ScrollViewer;
            }
            return _lyricsScroll;
        }
    }

    // ───────────────────────── engines ─────────────────────────

    /// <summary>Called for every player state message.</summary>
    void OnLyricsState(PlayerState s)
    {
        _live?.UpdatePlayback(s.Time, s.Rate > 0 ? s.Rate : 1, s.Paused || !s.HasAudio);
        if (s.HasAudio && s.Duration > 0)
        {
            var book = _currentAsin ?? TitleKey(s.Title ?? _launch?.Title);
            SwitchBook(book != null ? $"{book}-{Math.Round(s.Duration)}" : null);
        }
        EnsureLyricsEngines();
    }

    void EnsureLyricsEngines()
    {
        if (!_settings.LyricsEnabled || !WhisperModels.Exists(_settings.LyricsModel)) return;
        if (_book == null || _player == null || !_state.HasAudio) return;
        // Opening a book stalls Audible's player for 10-30 s, and Audible moves and pauses itself while it opens.
        // No lyrics work starts (audio capture, the speech model, live captions, read-ahead) until it has settled
        // and its reports arrive on time again. Captions placed with late reports land in the wrong spot anyway.
        if (!MainPlayerSettled) return;
        if (_speech == null)
        {
            if (!_speechLoading) LoadSpeech();
            return;
        }
        if (_live == null && !_liveStarting && !_liveFailed) StartLive();
        if (_settings.ReadAheadOn && _readAhead == null && !_readAheadStarting && !_readAheadFailed)
            StartReadAhead();
    }

    async void LoadSpeech()
    {
        _speechLoading = true;
        UpdateLyricsPanel();
        try
        {
            _speech = await SpeechModel.LoadAsync(WhisperModels.PathFor(_settings.LyricsModel));
            ApplyGuideToSpeech();
        }
        catch (Exception ex)
        {
            _liveFailed = _readAheadFailed = true; // toggling lyrics off and on retries
            _lyricsStatus = "Couldn't load speech recognition: " + ex.Message;
        }
        finally
        {
            _speechLoading = false;
            UpdateLyricsPanel();
        }
        EnsureLyricsEngines();
    }

    async void StartLive()
    {
        var player = _player;
        int gen = _playerGen;
        var speech = _speech;
        if (player == null || speech == null) return;
        _liveStarting = true;
        try
        {
            var tap = await GetAudioTapAsync(player.BrowserProcessId);
            if (tap == null) throw new InvalidOperationException("audio capture isn't available");
            if (gen != _playerGen || !_settings.LyricsEnabled) return;
            int threads = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
            var processor = await Task.Run(() => speech.CreateProcessor(threads));
            if (gen != _playerGen || !_settings.LyricsEnabled) { processor.Dispose(); return; }
            var live = new Transcriber(processor, tap, ownsFeed: false,
                new Transcriber.Options("live", MinChunk: 3.5, TargetChunk: 6, MaxSpeechRate: 1.6), speech, threads);
            live.SetBook(_book);
            live.Error += message => PlaybackLog.Write("live captions: " + message);
            _live = live;
            PlaybackLog.Write(tap.AppOnly ? "live captions: listening to Audible" : "live captions: listening to all system audio (needs Windows 11 for app-only)");
        }
        catch (Exception ex)
        {
            _liveFailed = true;
            PlaybackLog.Write("live captions unavailable: " + ex.Message);
        }
        finally
        {
            _liveStarting = false;
            UpdateLyricsPanel();
        }
    }

    /// <summary>
    /// Starts capturing the audio of Audible's player browser (when lyrics are turned on), once, and keeps it.
    /// </summary>
    void PrepareAudioTap()
    {
        if (!_settings.LyricsEnabled || !WhisperModels.Exists(_settings.LyricsModel)) return;
        if (_host is not { Dead: false } host) return;
        _ = GetAudioTapAsync(host.BrowserProcessId);
    }

    Task<AudioTap?> GetAudioTapAsync(int browserPid)
    {
        if (_appTap != null && _appTapPid == browserPid) return Task.FromResult<AudioTap?>(_appTap);
        if (_appTapStarting != null && _appTapPid == browserPid) return _appTapStarting;
        _appTapPid = browserPid;
        return _appTapStarting = StartAppTapAsync(browserPid);
    }

    async Task<AudioTap?> StartAppTapAsync(int browserPid)
    {
        var old = _appTap;
        _appTap = null;
        old?.Dispose();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var tap = await AudioTap.StartAsync(browserPid);
            PlaybackLog.Detail($"audio capture ready in {clock.ElapsedMilliseconds} ms ({(tap.AppOnly ? "Earmark's audio only" : "all system audio")})");
            tap.Failed += why => Dispatcher.InvokeAsync(() =>
            {
                PlaybackLog.Write("audio capture stopped: " + why);
                if (_appTap == tap) { _appTap = null; _appTapStarting = null; }
            });
            if (_appTapPid != browserPid) { tap.Dispose(); return null; }
            _appTap = tap;
            return tap;
        }
        catch (Exception ex)
        {
            PlaybackLog.Write($"audio capture unavailable after {clock.ElapsedMilliseconds} ms: {ex.Message}");
            if (_appTapPid == browserPid) _appTapStarting = null;
            return null;
        }
    }

    /// <summary>Logs stretches where the player's reports arrive late (the browser part of the app was stalled).</summary>
    void NoteMessageLag(double sentAt)
    {
        if (sentAt <= 0) return;
        double lag = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentAt) / 1000.0;
        if (lag > 1.5)
        {
            _lastLateReport = DateTime.UtcNow;
            _lagSince ??= DateTime.Now.AddSeconds(-lag);
            _worstLag = Math.Max(_worstLag, lag);
        }
        else if (_lagSince is DateTime since)
        {
            PlaybackLog.Detail($"stall: player reports were up to {_worstLag:0.0} s late (from {since:HH:mm:ss.fff})");
            _lagSince = null;
            _worstLag = 0;
        }
    }

    async void StartReadAhead()
    {
        int gen = _playerGen;
        var speech = _speech;
        var book = _book;
        var library = LibraryWeb.CoreWebView2;
        string? url = _player?.Source;
        if (library == null || speech == null || book == null || url == null || !IsPlayerUri(url)) return;
        _readAheadStarting = true;
        UpdateLyricsPanel();
        try
        {
            var player = await ReadAheadPlayer.StartAsync(new WindowInteropHelper(this).Handle, library, url, speech, book);
            if (gen != _playerGen || book != _book || !_settings.LyricsEnabled || !_settings.ReadAheadOn)
            {
                await player.DisposeAsync();
                return;
            }
            player.Failed += why => OnReadAheadFailed(player, why);
            _readAhead = player;
        }
        catch (Exception ex)
        {
            OnReadAheadFailed(null, ex.Message);
        }
        finally
        {
            _readAheadStarting = false;
            UpdateLyricsPanel();
        }
    }

    async void OnReadAheadFailed(ReadAheadPlayer? player, string why)
    {
        _readAheadFailed = true; // for this book (opening it again retries)
        _readAheadProblem = why;
        PlaybackLog.Write("read-ahead off: " + why);
        if (player != null && player == _readAhead)
        {
            _readAhead = null;
            await player.DisposeAsync();
        }
        UpdateLyricsPanel();
    }

    async Task StopReadAheadAsync()
    {
        StopHelpers();
        var player = _readAhead;
        _readAhead = null;
        if (player != null) await player.DisposeAsync();
    }

    void StopLive()
    {
        var live = _live;
        _live = null;
        if (live != null) _ = live.DisposeAsync().AsTask();
    }

    /// <summary>Your player has had its book loaded, with no jump, for 12 seconds, and no report has been late for 5.</summary>
    bool MainPlayerSettled => _state.HasAudio && _state.Duration > 0
                              && DateTime.UtcNow - _mainJumpedAt > TimeSpan.FromSeconds(12)
                              && DateTime.UtcNow - _lastLateReport > TimeSpan.FromSeconds(5);

    /// <summary>Keeps track of when your player last jumped (load, seek, Audible moving itself) and how long it's played.</summary>
    /// <returns>Whether this report is a jump.</returns>
    bool NoteMainPlayer(PlayerState before, DateTime beforeAt, PlayerState now)
    {
        var t = DateTime.UtcNow;
        bool jumped = !now.HasAudio || now.Duration <= 0 || !before.HasAudio || before.Duration <= 0;
        if (!jumped)
        {
            double expected = before.Time + (before.Paused ? 0 : (t - beforeAt).TotalSeconds * (before.Rate > 0 ? before.Rate : 1));
            jumped = Math.Abs(now.Time - expected) > 2.5;
        }
        if (jumped) _mainJumpedAt = t;
        if (now.Paused || jumped) _mainPlayingSince = null;
        else _mainPlayingSince ??= t;
        return jumped;
    }

    /// <summary>
    /// If Audible pauses your book on its own shortly after the read-ahead copy has started streaming, assume it
    /// objected to a second player and turn read-ahead off, so the player you hear is never disturbed. Only counts
    /// when your player had been playing steadily (not loading, seeking or moving itself) and you didn't press anything.
    /// </summary>
    /// <param name="jumped">This report also moved the position (Audible moving itself: not a conflict).</param>
    /// <param name="playingSince">How long your player had been playing before this report.</param>
    void WatchForConflict(PlayerState before, PlayerState now, bool jumped, DateTime? playingSince)
    {
        if (_readAhead?.StreamingSince is not DateTime streaming) return; // not streaming yet: it can't be the cause
        if (before.Paused || !now.Paused || !now.HasAudio) return;
        var t = DateTime.UtcNow;
        if (t - streaming > TimeSpan.FromSeconds(60)) return;
        if (t - _lastCommandAt < TimeSpan.FromSeconds(3)) return;
        if (jumped || t - _mainJumpedAt < TimeSpan.FromSeconds(5)) return;
        if (playingSince is not DateTime playing || t - playing < TimeSpan.FromSeconds(5)) return;
        if (now.Duration > 0 && now.Time >= now.Duration - 1) return;
        PlaybackLog.Write("Audible paused itself after read-ahead started streaming: turning read-ahead off and resuming");
        _readAheadFailed = true;
        _readAheadProblem = "it made Audible pause your book, so this book has live captions for now"; // (until you reopen it)
        _ = StopThenResumeAsync();
        UpdateLyricsPanel();
    }

    async Task StopThenResumeAsync()
    {
        try { await StopReadAheadAsync(); }
        catch (Exception ex) { PlaybackLog.Write("read-ahead: closing it failed: " + ex.Message); }
        await Task.Delay(500);
        if (_player != null && _state.Paused) Command("play"); // your book carries on, whatever happened above
    }

    void ShutdownLyrics()
    {
        _book?.Save();
        var player = _readAhead;
        _readAhead = null;
        try { player?.DisposeAsync().AsTask().Wait(2000); } catch { }
        foreach (var helper in _helpers)
            try { helper?.DisposeAsync().AsTask().Wait(1000); } catch { }
        var live = _live;
        _live = null;
        try { live?.DisposeAsync().AsTask().Wait(3000); } catch { }
        var tap = _appTap;
        _appTap = null;
        try { tap?.Dispose(); } catch { }
    }

    void OnPlayerClosedForLyrics()
    {
        _ = StopReadAheadAsync();
        StopLive();
        _liveFailed = _readAheadFailed = false;
        _readAheadProblem = null;
        SwitchBook(null);
        ResetRecaps();
        _currentAsin = null;
    }

    // ───────────────────────── transcript ─────────────────────────

    static string? AsinFrom(string? url)
    {
        var match = Regex.Match(url ?? "", @"[?&]asin=([A-Za-z0-9]{10})", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    static string? TitleKey(string? title)
    {
        var key = Regex.Replace(title ?? "", @"[^A-Za-z0-9]+", "-").Trim('-');
        return key.Length == 0 ? null : "t-" + (key.Length > 60 ? key[..60] : key);
    }

    void SwitchBook(string? key)
    {
        if (key == _book?.Key) return;
        _book?.Save();
        var book = key != null ? BookTranscript.Load(key) : null;
        _book = book;
        if (book != null) book.LinesAdded += lines => Dispatcher.InvokeAsync(() => { if (book == _book) OnLinesAdded(lines); });
        _live?.SetBook(book);

        // The read-ahead player has the old book open: it restarts for this one.
        _ = StopReadAheadAsync();
        _readAheadFailed = false;
        _readAheadProblem = null;
        _prepareAll = true;
        ResetWholeBook();

        _currentLyric = null;
        _listFrom = _listTo = double.NaN;
        _lyricLines = new ObservableCollection<LyricLine>();
        LyricsList.ItemsSource = _lyricLines;
        _lyricsFollow = true;
        FollowBtn.Visibility = Visibility.Collapsed;
        UpdateLyricsPanel();
    }

    /// <summary>Keeps the list on the stretch of the book around <paramref name="t"/> (rebuilt when you move well away).</summary>
    void EnsureListAround(double t)
    {
        if (_book == null) return;
        double duration = _state.Duration > 0 ? _state.Duration : double.MaxValue;
        bool stale = double.IsNaN(_listFrom)
                     || (t < _listFrom + 5 * 60 && _listFrom > 0)
                     || (t > _listTo - 5 * 60 && _listTo < duration);
        if (!stale) return;

        _listFrom = Math.Max(0, t - ListHalfSpan);
        _listTo = t + ListHalfSpan;
        _currentLyric = null;
        _lyricLines = new ObservableCollection<LyricLine>(
            _book.LinesBetween(_listFrom, _listTo).Select(l => new LyricLine(l.Text, l.Start, l.End)));
        for (int i = 0; i < _lyricLines.Count; i++) RefreshGap(i);
        LyricsList.ItemsSource = _lyricLines;
        UpdateCurrentLyric(recenter: true);
        UpdateLyricsPanel();
    }

    void OnLinesAdded(IReadOnlyList<TranscriptLine> lines)
    {
        if (double.IsNaN(_listFrom)) return;
        bool aboveCurrent = false;
        foreach (var l in lines)
        {
            if (l.Start < _listFrom || l.Start > _listTo) continue;
            int index = UpperBound(l.Start);
            if (index > 0 && Math.Abs(_lyricLines[index - 1].Start - l.Start) < 0.05 && _lyricLines[index - 1].Text == l.Text) continue;
            _lyricLines.Insert(index, new LyricLine(l.Text, l.Start, l.End));
            RefreshGap(index);
            RefreshGap(index + 1);
            if (_currentLyric != null && l.Start < _currentLyric.Start) aboveCurrent = true;
        }
        if (_lyricLines.Count > 0 && LyricsEmpty.Visibility == Visibility.Visible) UpdateLyricsPanel();
        UpdateCurrentLyric(recenter: aboveCurrent); // lines added above shift the current one: keep it centered
    }

    void RefreshGap(int index)
    {
        if (index <= 0 || index >= _lyricLines.Count)
        {
            if (index == 0 && _lyricLines.Count > 0) _lyricLines[0].GapBefore = false;
            return;
        }
        _lyricLines[index].GapBefore = _lyricLines[index].Start - _lyricLines[index - 1].End > 20;
    }

    /// <summary>Index of the first line starting after <paramref name="time"/>.</summary>
    int UpperBound(double time)
    {
        int lo = 0, hi = _lyricLines.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_lyricLines[mid].Start <= time) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    void OnLyricsTick()
    {
        _lyricsTicks++;
        if (_book == null || !_state.HasAudio) return;
        double t = DisplayTime;

        if (LyricsShowing)
        {
            EnsureListAround(t);
            if (!_lyricsFollow && DateTime.UtcNow - _manualScrollAt > TimeSpan.FromSeconds(4))
            {
                _lyricsFollow = true; // like Spotify: back to following a few seconds after you stop scrolling
                FollowBtn.Visibility = Visibility.Collapsed;
                if (_currentLyric != null) CenterLyric(_currentLyric, animate: true);
            }
            UpdateCurrentLyric();
        }

        if (_lyricsTicks % 5 == 0)
        {
            _readAhead?.Steer(t, _settings.Speed, _prepareAll && _state.Duration > 0 ? WholeBookAhead(t) : ReadAheadTarget, ReadBehindTarget);
            SteerWholeBook(t);
        }
        if (_lyricsTicks % 10 == 0) UpdateLyricsPanel();
    }

    /// <summary>Highlights the line being narrated (the last one that has started) and keeps it centered.</summary>
    void UpdateCurrentLyric(bool recenter = false)
    {
        LyricLine? current = null;
        if (_lyricLines.Count > 0 && _state.HasAudio)
        {
            int i = UpperBound(DisplayTime + 0.25) - 1;
            if (i >= 0) current = _lyricLines[i];
        }
        if (current != _currentLyric)
        {
            if (_currentLyric != null) _currentLyric.IsCurrent = false;
            _currentLyric = current;
            if (current != null) current.IsCurrent = true;
            recenter = true;
        }
        if (recenter && current != null && _lyricsFollow && LyricsShowing)
            CenterLyric(current, animate: true);
    }

    // ───────────────────────── scrolling ─────────────────────────

    void CenterLyric(LyricLine line, bool animate)
    {
        Dispatcher.InvokeAsync(() =>
        {
            var scroll = LyricsScroll;
            if (scroll == null || LyricsList.ItemContainerGenerator.ContainerFromItem(line) is not FrameworkElement item) return;
            double top = item.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y;
            double target = scroll.VerticalOffset + top - (scroll.ViewportHeight - item.ActualHeight) / 2;
            target = Math.Clamp(target, 0, Math.Max(0, scroll.ScrollableHeight));
            if (animate)
            {
                _scrollTarget = target;
                _scrollTween.Start();
            }
            else
            {
                _scrollTween.Stop();
                scroll.ScrollToVerticalOffset(target);
            }
        }, DispatcherPriority.Loaded);
    }

    void StepScroll()
    {
        var scroll = LyricsScroll;
        if (scroll == null) { _scrollTween.Stop(); return; }
        double offset = scroll.VerticalOffset;
        double delta = _scrollTarget - offset;
        if (Math.Abs(delta) < 1)
        {
            scroll.ScrollToVerticalOffset(_scrollTarget);
            _scrollTween.Stop();
            return;
        }
        scroll.ScrollToVerticalOffset(offset + delta * 0.18);
    }

    void LyricsList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Reading around: pause following; it picks back up a few seconds after you stop.
        _scrollTween.Stop();
        _lyricsFollow = false;
        _manualScrollAt = DateTime.UtcNow;
        FollowBtn.Visibility = Visibility.Visible;
    }

    void FollowBtn_Click(object sender, RoutedEventArgs e)
    {
        _lyricsFollow = true;
        FollowBtn.Visibility = Visibility.Collapsed;
        if (_currentLyric != null) CenterLyric(_currentLyric, animate: true);
    }

    void LyricLine_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not LyricLine line) return;
        Command("seek", line.Start);
        _lyricsFollow = true;
        FollowBtn.Visibility = Visibility.Collapsed;
        UpdateCurrentLyric(recenter: true);
    }

    // ───────────────────────── panel, setup, look ─────────────────────────

    void UpdateLyricsPanel()
    {
        string model = _settings.LyricsModel;
        bool hasModel = WhisperModels.Exists(model);
        bool on = _settings.LyricsEnabled && hasModel;

        LyricsSetup.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        LyricsList.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        LyricsOffBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        PrepareBtn.Visibility = on && _readAhead != null ? Visibility.Visible : Visibility.Collapsed;
        PrepareBtn.Content = _prepareAll ? "Transcribing whole book ✓" : "Transcribe whole book";
        // Transcribe whole book: progress through the rest of the book, and roughly how long it has to go.
        bool preparing = on && _prepareAll && _readAhead != null && _book != null && _state.Duration > 0;
        PrepareBar.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
        if (preparing)
        {
            double from = Math.Min(DisplayTime, _state.Duration), end = _state.Duration;
            double fraction = _book!.CoveredFraction(from, end);
            bool done = _book.FirstGap(from, end - Lyrics.ReadAheadPlayer.EndMargin) == null;
            PrepareProgress.Value = done ? 1 : fraction;
            int players = WholeBookPlayers;
            double left = (end - from) * (1 - fraction) / (Lyrics.ReadAheadPlayer.Rate * players);
            PrepareText.Text = done ? "Done: the rest of the book is transcribed"
                : $"{fraction * 100:0}% of the rest of the book · about {FormatSpan(left)} to go"
                  + (players > 1 ? $" · {players} listeners working" : "");
            PrepareBtn.Content = done ? "Whole book transcribed ✓" : $"Transcribing whole book · {fraction * 100:0}%";
        }
        LyricsEmpty.Visibility = on && _lyricLines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_modelDownload == null)
        {
            LyricsSetupBtn.Content = hasModel ? "Turn on lyrics" : $"Download speech model ({WhisperModels.SizeOf(model)})";
            LyricsSetupText.Text = hasModel
                ? "Earmark writes out the narration as you listen, on this PC. Nothing is uploaded."
                : "Earmark writes out the narration as you listen, using Whisper speech recognition " +
                  "running on this PC. Nothing is uploaded. It needs a one-time model download.";
        }

        LyricsStatus.Text = on ? LyricsStatusText() : "Off";
    }

    string LyricsStatusText()
    {
        if (_speechLoading) return "Loading speech recognition…";
        if (_book != null && _state.HasAudio && !MainPlayerSettled && _live == null && _readAhead == null)
        {
            if (!DisplayPaused) return "Starts once Audible has finished opening the book";
            // Paused right after opening: say what's already there rather than "starting".
            double here = DisplayTime;
            if (!_book.IsCovered(here)) return "Starts when you press play";
            return _state.Duration > 0 && _book.CoveredUntil(here) >= _state.Duration - Lyrics.ReadAheadPlayer.EndMargin
                ? "Lyrics ready for the rest of the book"
                : $"Lyrics ready {FormatSpan(_book.CoveredUntil(here) - here)} ahead";
        }
        if (_speech == null) return _lyricsStatus ?? "Starts when a book plays";
        if (_book == null || !_state.HasAudio) return "Starts when a book plays";

        double t = DisplayTime;
        if (_readAhead != null)
        {
            if (!_readAhead.Ready) return "Getting lyrics ready ahead of you…";
            double ahead = _book.CoveredUntil(t) - t;
            if (!_book.IsCovered(t)) return "Catching up… lyrics appear in a few seconds";
            string done = _prepareAll && _state.Duration > 0 && _book.CoveredUntil(t) >= _state.Duration - Lyrics.ReadAheadPlayer.EndMargin
                ? " · the rest of the book is ready" : "";
            return $"Lyrics ready {FormatSpan(ahead)} ahead{done}";
        }
        if (_readAheadStarting) return "Getting lyrics ready ahead of you…";
        if (_settings.ReadAheadOn && !_readAheadFailed && !MainPlayerSettled)
            return "Live captions for now · on-time lyrics start in a few seconds";
        string why = _readAheadProblem != null ? $" · On-time lyrics off: {_readAheadProblem}" : "";
        if (_live != null) return "Live captions (a few seconds behind the narrator)" + why;
        return (_lyricsStatus ?? "Lyrics unavailable") + why;
    }

    static string FormatSpan(double seconds)
    {
        if (seconds < 60) return $"{Math.Max(0, (int)seconds)} s";
        if (seconds < 3600) return $"{(int)(seconds / 60)} min";
        return $"{(int)(seconds / 3600)} h {(int)(seconds % 3600 / 60)} min";
    }

    void PrepareBtn_Click(object sender, RoutedEventArgs e)
    {
        _prepareAll = !_prepareAll; // read ahead to the end of the book instead of 10 minutes
        ResetWholeBook();
        UpdateLyricsPanel();
    }

    void LyricsOff_Click(object sender, RoutedEventArgs e)
    {
        _settings.LyricsEnabled = false;
        _lyricsStatus = null;
        _settings.Save();
        _ = StopReadAheadAsync();
        StopLive();
        UpdateLyricsPanel();
    }

    async void LyricsSetupBtn_Click(object sender, RoutedEventArgs e)
    {
        string model = _settings.LyricsModel;
        if (!WhisperModels.Exists(model))
        {
            if (_modelDownload != null)
            {
                _modelDownload.Cancel();
                return;
            }

            _modelDownload = new CancellationTokenSource();
            LyricsSetupBtn.Content = "Cancel";
            ModelProgress.Value = 0;
            ModelProgress.Visibility = Visibility.Visible;
            var progress = new Progress<double>(p =>
            {
                ModelProgress.Value = p;
                LyricsSetupText.Text = $"Downloading speech model… {p:P0}";
            });
            try
            {
                await WhisperModels.DownloadAsync(model, progress, _modelDownload.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The speech model download failed:\n\n" + ex.Message, "Lyrics",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _modelDownload.Dispose();
                _modelDownload = null;
                ModelProgress.Visibility = Visibility.Collapsed;
            }
            if (!WhisperModels.Exists(model))
            {
                UpdateLyricsPanel();
                return;
            }
        }

        _settings.LyricsEnabled = true;
        _liveFailed = _readAheadFailed = false;
        _readAheadProblem = null;
        _lyricsStatus = null;
        _settings.Save();
        PrepareAudioTap();
        UpdateLyricsPanel();
        EnsureLyricsEngines();
    }


    /// <summary>The bar's lyrics button: takes you to Now Playing with lyrics, or shows/hides the lyrics column there.</summary>
    void LyricsBtn_Click(object sender, RoutedEventArgs e)
    {
        bool onNowPlaying = PlayerView.Visibility == Visibility.Visible;
        _settings.ShowLyrics = !onNowPlaying || !_settings.ShowLyrics;
        ShowView(View.Player);
        ApplyPlayerLayout();
    }

    /// <summary>Tints the Lyrics background with the book cover's average colour, like Spotify.</summary>
    void UpdateLyricsBackground(ImageSource? cover)
    {
        NowPlayingPanel.Background = DefaultLyricsBackground;
        if (cover is BitmapImage { IsDownloading: true } downloading)
            downloading.DownloadCompleted += (_, _) => ApplyCoverTint(downloading);
        else if (cover is BitmapSource ready)
            ApplyCoverTint(ready);
    }

    void ApplyCoverTint(BitmapSource cover)
    {
        try
        {
            if (cover.PixelWidth == 0 || cover.PixelHeight == 0 || NowCover.Source != cover) return;
            var converted = new FormatConvertedBitmap(cover, PixelFormats.Bgra32, null, 0);
            var small = new TransformedBitmap(converted, new ScaleTransform(8.0 / cover.PixelWidth, 8.0 / cover.PixelHeight));
            int w = small.PixelWidth, h = small.PixelHeight;
            if (w == 0 || h == 0) return;
            var pixels = new byte[w * h * 4];
            small.CopyPixels(pixels, w * 4, 0);

            double r = 0, g = 0, b = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                b += pixels[i];
                g += pixels[i + 1];
                r += pixels[i + 2];
            }
            int n = w * h;
            r /= n; g /= n; b /= n;
            double max = Math.Max(r, Math.Max(g, b));
            if (max < 1) return;
            double k = 96 / max; // deep, saturated version of the cover colour
            var tint = Color.FromRgb((byte)(r * k), (byte)(g * k), (byte)(b * k));
            NowPlayingPanel.Background = new LinearGradientBrush(tint, Color.FromRgb(0x12, 0x12, 0x12), 90);
        }
        catch
        {
            NowPlayingPanel.Background = DefaultLyricsBackground;
        }
    }
}
