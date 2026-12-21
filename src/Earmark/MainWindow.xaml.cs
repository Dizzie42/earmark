using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Earmark;

public partial class MainWindow : Window
{
    const string PlayGlyph = "\uE768";
    const string PauseGlyph = "\uE769";
    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    static readonly System.Drawing.Color WebBackground = System.Drawing.Color.FromArgb(18, 18, 18);

    readonly AppSettings _settings = AppSettings.Load();
    readonly DispatcherTimer _sleepTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _settingsTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly ImageSource _thumbPlay = Glyphs.Render(PlayGlyph);
    readonly ImageSource _thumbPause = Glyphs.Render(PauseGlyph);

    CoreWebView2Environment? _env;
    Task<AudiblePlayer>? _hostTask; // Audible's player: its own browser, window and thread (see AudiblePlayer)
    AudiblePlayer? _host;
    AudiblePlayer? _player;         // the same, while a book is open in it
    int _playerGen;                 // changes whenever a book opens or closes
    int _openRequests;
    string? _openAsin;
    string? _restoreUrl;   // last book: opened when you press play (never auto-opened paused)
    bool _playOnLoad;
    string? _flagsScriptId;
    MediaControls? _media;
    PlayerState _state = PlayerState.Empty;
    LaunchInfo? _launch;
    string? _shownCover;
    DateTime? _sleepAt;
    double _volumeBeforeMute = 1;
    bool _ready, _updatingUi, _scrubbing;
    double _scrubOrigin; // book time at the start of the time bar (the current chapter's start)

    enum View { Library, Player, Recent, Recaps }

    public MainWindow()
    {
        InitializeComponent();

        LibraryWeb.DefaultBackgroundColor = WebBackground;
        ThumbBack.ImageSource = Glyphs.Render("\uE7A7");
        ThumbFwd.ImageSource = Glyphs.Render("\uE7A6");
        ThumbPlay.ImageSource = _thumbPlay;
        DarkToggle.IsChecked = _settings.DarkPages;
        VolumeSlider.Value = _settings.Volume;
        SpeedSlider.Value = _settings.Speed;
        SetSpeedLabel(_settings.Speed);
        UpdateMuteGlyph();
        RestoreWindowBounds();

        _sleepTimer.Tick += (_, _) => UpdateSleep();
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += async (_, _) => await InitAsync();
        Closing += OnWindowClosing;
        PreviewKeyDown += Window_PreviewKeyDown;
        InitLyrics();
        InitPlayback();
        InitRecaps();
        if (AppMode.Dev)
        {
            InitRemote();                 // the test remote (%LOCALAPPDATA%\Earmark\remote)
            UiWatchdog.Start(Dispatcher); // freeze diagnostics
            PlaybackLog.Write("developer mode");
        }
        InitNav();
        // Recently Played starts with the book you last played before it existed.
        if (_recent.Books.Count == 0 && AsinFrom(_settings.LastPlayerUrl) is { } lastAsin)
        {
            var last = _recent.Get(lastAsin);
            last.Url = _settings.LastPlayerUrl;
            last.Title = _settings.LastTitle;
            last.Cover = _settings.LastCover;
            _recent.Touch(last);
        }
        Resources["LyricSize"] = 26.0;
        ApplyPlayerLayout();
        // Every setting is saved as you change it (checked every couple of seconds), so Earmark opens as you left it.
        _settingsTimer.Tick += (_, _) =>
        {
            if (IsLoaded) RecordWindowBounds();
            _settings.SaveIfChanged();
            RefreshTabs();
        };
        _settingsTimer.Start();

        _ready = true;
        UpdateTransport();
    }

    // ───────────────────────── startup ─────────────────────────

    async Task InitAsync()
    {
        try
        {
            _media = MediaControls.TryCreate();
            if (_media != null)
                _media.Command += command => Dispatcher.InvokeAsync(() => Command(command));

            // (Dark pages is CSS on the library only: Chromium's force-dark also repainted Audible's player, which is already dark.)
            _env = await CreateEnvironmentAsync(AppPaths.WebData, _media != null ? "--disable-features=HardwareMediaKeyHandling" : "");

            await LibraryWeb.EnsureCoreWebView2Async(_env);
            var library = LibraryWeb.CoreWebView2;
            Configure(library);
            _flagsScriptId = await library.AddScriptToExecuteOnDocumentCreatedAsync(PageFlagsScript());
            await library.AddScriptToExecuteOnDocumentCreatedAsync(Scripts.LibrarySkin);
            library.NewWindowRequested += Library_NewWindowRequested;
            library.WebMessageReceived += Library_WebMessageReceived;
            library.HistoryChanged += (_, _) =>
            {
                BackBtn.IsEnabled = library.CanGoBack;
                ForwardBtn.IsEnabled = library.CanGoForward;
            };
            library.DocumentTitleChanged += (_, _) => LibraryTitle.Text = CleanTitle(library.DocumentTitle);
            library.NavigationCompleted += (_, e) => PlaybackLog.Detail($"library: {(e.IsSuccess ? "" : "failed ")}{library.Source}");
            library.Navigate(Url("/library/titles"));
            // Ready Audible's player now, so Listen now doesn't wait for its browser to start.
            _ = EnsurePlayerHostAsync().ContinueWith(t => PlaybackLog.Write("audible player failed to start: " + t.Exception?.GetBaseException().Message),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(this,
                "Earmark needs the Microsoft Edge WebView2 Runtime.\n\nInstall it from https://go.microsoft.com/fwlink/p/?LinkId=2124703 and start Earmark again.",
                "Earmark", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
            return;
        }

        // Show the last book in the bar; it opens when you press play. (Opening it and pausing straight away
        // could make Audible save a position before it has restored yours.)
        if (Uri.IsWellFormedUriString(_settings.LastPlayerUrl, UriKind.Absolute))
        {
            _restoreUrl = _settings.LastPlayerUrl;
            _launch = new LaunchInfo { Title = _settings.LastTitle, Cover = _settings.LastCover };
            UpdateTransport();
        }
    }

    async void RestoreLastBook()
    {
        var url = _restoreUrl;
        if (url == null) return;
        _restoreUrl = null;
        _playOnLoad = true;
        await OpenPlayerLoggedAsync(url, show: false);
    }

    // After a restart the previous instance's browser processes can take a moment to exit.
    internal static async Task<CoreWebView2Environment> CreateEnvironmentAsync(string userDataFolder, string browserArgs)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await CoreWebView2Environment.CreateAsync(null, userDataFolder,
                    new CoreWebView2EnvironmentOptions(browserArgs));
            }
            catch (Exception ex) when (ex is not WebView2RuntimeNotFoundException && attempt < 10)
            {
                await Task.Delay(500);
            }
        }
    }

    static void Configure(CoreWebView2 core)
    {
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = true;
    }

    // ───────────────────────── library ─────────────────────────

    string Url(string path) => _settings.BaseUrl.TrimEnd('/') + path;

    static bool IsPlayerUri(string? uri) =>
        uri != null && (uri.Contains("/webplayer", StringComparison.OrdinalIgnoreCase)
                        || uri.Contains("cloudplayer", StringComparison.OrdinalIgnoreCase));

    static bool IsInAppHost(Uri uri) =>
        uri.Host.Contains("audible.", StringComparison.OrdinalIgnoreCase)
        || uri.Host.Contains("amazon.", StringComparison.OrdinalIgnoreCase);

    string PageFlagsScript() => $$"""
        (() => {
          if (window.top !== window) return;
          const f = () => {
            document.documentElement.classList.toggle('earmark-dark', {{(_settings.DarkPages ? "true" : "false")}});
          };
          if (document.documentElement) f();
          else new MutationObserver((_, o) => { if (document.documentElement) { o.disconnect(); f(); } })
                 .observe(document, { childList: true });
        })();
        """;

    static string CleanTitle(string? title)
    {
        var t = Regex.Replace(title ?? "", @"\s*[|\u2013-]\s*Audible.*$", "", RegexOptions.IgnoreCase).Trim();
        return t.Length == 0 ? "Library" : t;
    }

    // "Listen now" opens Audible's player as a popup window; host it in the Now Playing pane instead.
    async void Library_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var uri = e.Uri ?? "";
        if (!IsPlayerUri(uri) && uri is not ("" or "about:blank"))
        {
            e.Handled = true;
            OpenLink(uri);
            return;
        }

        // Open the player as a page of its own rather than as the library's popup. A popup starts on a blank page
        // and Chromium keeps that page's window when it moves on to the player, so Earmark's player script never
        // ran on the player itself.
        if (IsPlayerUri(uri))
        {
            e.Handled = true;
            await OpenPlayerLoggedAsync(uri, show: true);
            return;
        }

        // A blank popup: see where it goes. A player page opens in Earmark's player, anything else in your browser.
        var deferral = e.GetDeferral();
        try
        {
            if (_env == null) return;
            var catcher = await _env.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(this).Handle);
            catcher.IsVisible = false;
            bool done = false;
            void Finish(string? target)
            {
                if (done) return;
                done = true;
                try { catcher.Close(); } catch { }
                if (IsPlayerUri(target)) _ = OpenPlayerLoggedAsync(target!, show: true);
                else if (target != null) OpenLink(target);
            }
            catcher.CoreWebView2.NavigationStarting += (_, n) =>
            {
                if (n.Uri is null or "" or "about:blank") return;
                n.Cancel = true;
                string target = n.Uri;
                Dispatcher.InvokeAsync(() => Finish(target));
            };
            e.NewWindow = catcher.CoreWebView2;
            e.Handled = true;
            _ = Task.Delay(30000).ContinueWith(_ => Finish(null), TaskScheduler.FromCurrentSynchronizationContext());
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
        finally
        {
            deferral.Complete();
        }
    }

    async Task OpenPlayerLoggedAsync(string url, bool show)
    {
        try { await OpenPlayerAsync(url, show); }
        catch (Exception ex) { PlaybackLog.Write("couldn't open the player: " + ex.Message); }
    }

    void Library_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var message = Parse<LaunchInfo>(e.WebMessageAsJson);
        if (message?.Type == "launch") _launch = message;
    }

    void OpenLink(string? uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var target)
            || (target.Scheme != Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttp))
            return;

        if (IsInAppHost(target) && LibraryWeb.CoreWebView2 != null)
        {
            NavLibrary.IsChecked = true;
            ShowView(View.Library);
            LibraryWeb.CoreWebView2.Navigate(target.ToString());
        }
        else
        {
            Process.Start(new ProcessStartInfo(target.ToString()) { UseShellExecute = true });
        }
    }

    // ───────────────────────── player ─────────────────────────

    Task<AudiblePlayer> EnsurePlayerHostAsync()
    {
        if (_host is { Dead: true }) { _host = null; _hostTask = null; }
        return _hostTask ??= StartPlayerHostAsync();
    }

    async Task<AudiblePlayer> StartPlayerHostAsync()
    {
        try
        {
            // Audible's page plays hidden: keep its timers and reports at full speed anyway.
            string args = "--autoplay-policy=no-user-gesture-required --disable-background-timer-throttling " +
                          "--disable-renderer-backgrounding --disable-backgrounding-occluded-windows " +
                          "--disable-features=CalculateNativeWinOcclusion" + (_media != null ? ",HardwareMediaKeyHandling" : "");
            var clock = Stopwatch.StartNew();
            var host = await AudiblePlayer.StartAsync(AppPaths.PlayerData, args, Scripts.PlayerBridge);
            PlaybackLog.Detail($"audible player ready in {clock.ElapsedMilliseconds} ms (its own browser and window)");
            host.Message += (source, json) => { if (_player == host) OnPlayerMessage(source, json); };
            host.Navigated += source =>
            {
                if (_player != host || !IsPlayerUri(source)) return;
                _settings.LastPlayerUrl = source;
                _currentAsin = AsinFrom(source);
            };
            host.CloseRequested += () => { if (_player == host) ClosePlayer(clearSaved: true); };
            host.LinkRequested += OpenLink;
            host.PageHidden += () => { if (IsVisible) Activate(); };
            host.Failed += why => OnPlayerHostFailed(host, why);
            _host = host;
            return host;
        }
        catch
        {
            _hostTask = null;
            throw;
        }
    }

    void OnPlayerHostFailed(AudiblePlayer host, string why)
    {
        PlaybackLog.Write($"audible player: {why}{(host.Dead ? " (starting a new one)" : "")}");
        if (_player != host) return;
        string? url = _settings.LastPlayerUrl;
        ClosePlayer(clearSaved: false);
        _restoreUrl = url; // press play to carry on
        UpdateTransport();
    }

    async Task OpenPlayerAsync(string url, bool show)
    {
        if (show) ShowView(View.Player);
        _restoreUrl = null;
        PlaybackLog.Detail($"open player {url}");
        int request = ++_openRequests;
        var host = await EnsurePlayerHostAsync();
        var cookies = LibraryWeb.CoreWebView2 is { } library ? await AudiblePlayer.ReadCookiesAsync(library) : new List<CookieCopy>();
        if (request != _openRequests) return; // another book was picked meanwhile

        ClosePlayer(clearSaved: false, unload: false);
        _player = host;
        _openAsin = AsinFrom(url);
        _currentAsin = _openAsin;
        if (_openAsin != null) NoteRecentOpened(_openAsin, url);
        host.Open(url, cookies);
        ApplyPlayerLayout();
        UpdateTransport();
    }

    void ClosePlayer(bool clearSaved, bool unload = true)
    {
        if (_player != null)
        {
            _player.HidePage();
            if (unload) _player.Blank();
            _player = null;
        }
        _playerGen++;
        _openAsin = null;
        if (clearSaved)
        {
            _settings.LastPlayerUrl = null;
            _restoreUrl = null;
        }
        OnPlayerClosedForLyrics();
        _state = PlayerState.Empty;
        ApplyPlayerLayout();
        UpdateTransport();
    }

    void OnPlayerMessage(string? source, string json)
    {
        // A last report from the book you just left.
        if (AsinFrom(source) is { } from && _openAsin is { } open && from != open) return;
        var message = Parse<PlayerState>(json);
        if (message == null) return;

        if (message.Type == "log")
        {
            PlaybackLog.Detail("player: " + Parse<LogMessage>(json)?.Text);
            return;
        }
        if (message.Type == "lph")
        {
            if (Parse<LphTraffic>(json) is { } traffic) OnLphTraffic(traffic);
            return;
        }
        if (message.Type == "license")
        {
            // Audible's license response, from the page: it holds the chapter list.
            if (_chapters == null && Parse<LicenseMessage>(json)?.Text is { } text && Lyrics.ChapterParser.TryParse(text) is { } chapters)
            {
                PlaybackLog.Write($"chapters: {chapters.Count} from the license");
                OnChaptersFound(chapters);
            }
            return;
        }
        if (message.Type == "resumed")
        {
            // The player opened away from your Audible position; the bridge moved it there.
            PlaybackLog.Write($"resumed at Audible's saved spot {FormatTime(message.Time)}");
            SetSyncStatus($"Picked up where you left off · {FormatTime(message.Time)}");
            return;
        }
        if (message.Type == "ready")
        {
            PostInit();
            return;
        }
        if (message.Type == "seeked")
        {
            _mainJumpedAt = DateTime.UtcNow;
            _live?.Reset(); // live captions: what's buffered belongs to the old spot
            _state = ApplyPending(_state with { Time = message.Time });
            _stateAt = DateTime.UtcNow;
            UpdateTransport();
            return;
        }
        if (message.Type != "state") return;

        NoteMessageLag(message.At);
        var before = _state;
        var beforeAt = _stateAt;
        message = ApplyPending(message);
        _state = message;
        _stateAt = DateTime.UtcNow;
        var playingSince = _mainPlayingSince;
        bool jumped = NoteMainPlayer(before, beforeAt, message);
        if (!WatchHelpersForConflict(before, message, jumped, playingSince))
            WatchForConflict(before, message, jumped, playingSince);
        if (_playOnLoad && message.HasAudio && message.Duration > 0)
        {
            _playOnLoad = false;
            PlaybackLog.Write($"restored book loaded at {FormatTime(message.Time)} paused={message.Paused}");
            if (message.Paused) _ = PlayAfterLoadAsync();
        }
        if (message.Inited && message.HasAudio)
        {
            // Speed/volume changed inside Audible's own player UI: adopt it.
            if (Math.Abs(message.Rate - _settings.Speed) > 0.001 && !RecentlySent(_rateSentAt))
            {
                _settings.Speed = Math.Round(message.Rate, 2);
                SyncSpeedUi();
            }
            if (Math.Abs(message.Volume - _settings.Volume) > 0.001 && !RecentlySent(_volumeSentAt))
            {
                _settings.Volume = message.Volume;
                SyncVolumeUi();
            }
        }
        UpdateTransport();
        OnLyricsState(_state);
        CheckRecaps();
    }

    void Post(object message) => _player?.Post(JsonSerializer.Serialize(message));

    sealed record LogMessage(string? Text);
    sealed record LicenseMessage(string? Text);

    // The restored book didn't start on its own: give Audible a moment to settle on your saved spot, then press play.
    async Task PlayAfterLoadAsync()
    {
        int gen = _playerGen;
        await Task.Delay(2000);
        if (_playerGen == gen && _player != null && _state.Paused) Command("play");
    }

    void Send(string action, double? value = null) => Post(new { action, value });

    static T? Parse<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, Json); }
        catch (JsonException) { return null; }
    }

    // ───────────────────────── now-playing bar ─────────────────────────

    void UpdateTransport()
    {
        if (!_ready) return;
        var s = _state;
        bool hasPlayer = _player != null;
        bool active = hasPlayer && s.HasAudio;
        bool restorable = !hasPlayer && _restoreUrl != null; // last book, waiting for play
        bool known = hasPlayer || restorable;

        string? title = Pick(s.Title, known ? _launch?.Title : null);
        string? cover = Pick(s.Cover, known ? _launch?.Cover : null);

        Transport.IsEnabled = active || restorable;
        NowTitle.Text = title ?? (hasPlayer ? "Loading…" : "Nothing playing");
        NowAuthor.Text = Pick(s.Author, known ? _launch?.Author : null) ?? "";
        CardTitle.Text = NowTitle.Text;
        CardAuthor.Text = NowAuthor.Text;
        if (cover != _shownCover)
        {
            _shownCover = cover;
            NowCover.Source = LoadImage(cover);
            CardCover.Source = NowCover.Source;
            UpdateLyricsBackground(NowCover.Source);
        }

        bool paused = DisplayPaused;
        PlayBtn.Content = paused ? PlayGlyph : PauseGlyph;
        ThumbPlay.ImageSource = paused ? _thumbPlay : _thumbPause;
        ThumbPlay.Description = paused ? "Play" : "Pause";
        ThumbBack.IsEnabled = ThumbFwd.IsEnabled = active;
        ThumbPlay.IsEnabled = active || restorable;

        if (!_scrubbing)
        {
            // The bar covers the chapter you're in (the whole book until the chapter list arrives).
            var (from, to) = BarSpan(DisplayTime);
            _scrubOrigin = from;
            _updatingUi = true;
            Scrubber.Maximum = Math.Max(1, to - from);
            Scrubber.Value = Math.Clamp(DisplayTime - from, 0, Scrubber.Maximum);
            _updatingUi = false;
        }
        UpdateTimeLabels();

        Title = title != null ? $"{title} · Earmark" : "Earmark";
        Taskbar.Description = Title;
        if (s.Title != null)
        {
            _settings.LastTitle = title;
            _settings.LastCover = cover;
            NoteRecent(title, Pick(s.Author, _launch?.Author), cover);
        }
        _media?.Update(active || restorable, paused, title, Pick(s.Author, _launch?.Author), cover);
    }

    static string? Pick(string? a, string? b) => !string.IsNullOrWhiteSpace(a) ? a : !string.IsNullOrWhiteSpace(b) ? b : null;

    static ImageSource? LoadImage(string? url)
    {
        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        try { return new BitmapImage(uri); }
        catch { return null; }
    }

    void UpdateTimeLabels()
    {
        double t = _scrubbing ? _scrubOrigin + Scrubber.Value : DisplayTime;
        var (from, to) = _scrubbing ? (_scrubOrigin, _scrubOrigin + Scrubber.Maximum) : BarSpan(t);
        // Time left is listening time: at your speed (1.5x makes it a third shorter), like Audible shows it.
        double speed = _settings.Speed > 0 ? _settings.Speed : 1;
        Elapsed.Text = FormatTime(t - from);
        Remaining.Text = to > from ? "-" + FormatTime((to - t) / speed) : "--:--";

        string chapter = ChapterIndexAt(t) is int i and >= 0 && _chapters != null ? _chapters[i].Title : "";
        double length = BookLength;
        string left = length > 0 ? BookLeft((length - t) / speed) : "";
        ChapterInfo.Text = chapter.Length > 0 && left.Length > 0 ? $"{chapter}  ·  {left}" : chapter + left;

        // Now Playing shows the same, for the chapter you're in.
        CardChapter.Text = chapter;
        CardElapsed.Text = Elapsed.Text;
        CardRemaining.Text = Remaining.Text;
        CardLeft.Text = left;
        CardProgress.Maximum = Math.Max(1, to - from);
        CardProgress.Value = Math.Clamp(t - from, 0, CardProgress.Maximum);
    }

    /// <summary>The stretch of the book the time bar shows: the chapter at <paramref name="t"/>, or the whole book.</summary>
    (double From, double To) BarSpan(double t)
    {
        if (_chapters != null && ChapterIndexAt(t) is int i and >= 0)
            return (_chapters[i].Start, _chapters[i].End);
        return (0, _state.Duration);
    }

    /// <summary>
    /// The book's length: its chapter list's end (the runtime your library goes by) when known. The audio Audible
    /// streams can report a different length than the book's real runtime.
    /// </summary>
    double BookLength => _chapters is { Count: > 0 } c && c[^1].End > 0 ? c[^1].End : _state.Duration;

    static string BookLeft(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h {ts.Minutes}m left" : $"{Math.Max(1, ts.Minutes)}m left";
    }

    static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes}:{ts.Seconds:00}";
    }

    void Prev_Click(object sender, RoutedEventArgs e) => Command("prev");
    void Back30_Click(object sender, RoutedEventArgs e) => Command("back30");
    void Play_Click(object sender, RoutedEventArgs e) => Command("toggle");
    void Fwd30_Click(object sender, RoutedEventArgs e) => Command("fwd30");
    void Next_Click(object sender, RoutedEventArgs e) => Command("next");
    void ThumbBack_Click(object? sender, EventArgs e) => Command("back30");
    void ThumbPlay_Click(object? sender, EventArgs e) => Command("toggle");
    void ThumbFwd_Click(object? sender, EventArgs e) => Command("fwd30");

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Only fires when focus is in Earmark's own UI (the web views keep their keys).
        if (e.Key == Key.Space && _player != null && Keyboard.FocusedElement is not TextBoxBase)
        {
            Command("toggle");
            e.Handled = true;
        }
    }

    // Scrubbing: hold the slider still while dragging, seek on release.
    void Scrubber_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _scrubbing = true;
    void Scrubber_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => CommitScrub();

    void Scrubber_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_scrubbing && Mouse.LeftButton == MouseButtonState.Released) CommitScrub();
    }

    void Scrubber_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_ready && _scrubbing) UpdateTimeLabels();
    }

    void CommitScrub()
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        Command("seek", _scrubOrigin + Scrubber.Value);
        UpdateTimeLabels();
    }

    // ───────────────────────── speed ─────────────────────────

    void SpeedBtn_Click(object sender, RoutedEventArgs e) => SpeedPopup.IsOpen = !SpeedPopup.IsOpen;
    void SpeedDown_Click(object sender, RoutedEventArgs e) => SetSpeed(_settings.Speed - 0.1);
    void SpeedUp_Click(object sender, RoutedEventArgs e) => SetSpeed(_settings.Speed + 0.1);
    void SpeedPreset_Click(object sender, RoutedEventArgs e) => SetSpeed(TagNumber(sender));

    void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_ready && !_updatingUi) SetSpeed(e.NewValue);
    }

    void SetSpeed(double speed)
    {
        _settings.Speed = Math.Round(Math.Clamp(speed, 0.5, 3.5), 2);
        SyncSpeedUi();
        SendRate();
    }

    void SyncSpeedUi()
    {
        _updatingUi = true;
        SpeedSlider.Value = _settings.Speed;
        _updatingUi = false;
        SetSpeedLabel(_settings.Speed);
    }

    void SetSpeedLabel(double speed)
    {
        SpeedBtn.Content = speed.ToString("0.0#", CultureInfo.InvariantCulture) + "x";
        CardSpeedBtn.Content = SpeedBtn.Content + " Speed";
        if (_ready) UpdateTimeLabels(); // time left is at your speed
        SpeedValue.Text = speed.ToString("0.00", CultureInfo.InvariantCulture) + "x";
    }

    static double TagNumber(object sender) =>
        double.Parse((string)((FrameworkElement)sender).Tag, CultureInfo.InvariantCulture);

    // ───────────────────────── volume ─────────────────────────

    void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _updatingUi) return;
        _settings.Volume = e.NewValue;
        UpdateMuteGlyph();
        SendVolume(e.NewValue);
    }

    void Mute_Click(object sender, RoutedEventArgs e)
    {
        if (VolumeSlider.Value > 0.001)
        {
            _volumeBeforeMute = VolumeSlider.Value;
            VolumeSlider.Value = 0;
        }
        else
        {
            VolumeSlider.Value = _volumeBeforeMute > 0.001 ? _volumeBeforeMute : 1;
        }
    }

    void SyncVolumeUi()
    {
        _updatingUi = true;
        VolumeSlider.Value = _settings.Volume;
        _updatingUi = false;
        UpdateMuteGlyph();
    }

    void UpdateMuteGlyph() =>
        MuteBtn.Content = VolumeSlider.Value <= 0.001 ? "\uE74F" : VolumeSlider.Value < 0.5 ? "\uE994" : "\uE767";

    // ───────────────────────── sleep timer ─────────────────────────

    void SleepBtn_Click(object sender, RoutedEventArgs e) => SleepPopup.IsOpen = !SleepPopup.IsOpen;

    void Sleep_Click(object sender, RoutedEventArgs e)
    {
        SleepPopup.IsOpen = false;
        double minutes = TagNumber(sender);
        _sleepAt = minutes > 0 ? DateTime.Now.AddMinutes(minutes) : null;
        if (_sleepAt != null) _sleepTimer.Start(); else _sleepTimer.Stop();
        UpdateSleep();
    }

    void UpdateSleep()
    {
        if (_sleepAt is not { } at)
        {
            SleepLabel.Text = "";
            SleepBtn.ToolTip = "Sleep timer";
            return;
        }
        var left = at - DateTime.Now;
        if (left <= TimeSpan.Zero)
        {
            _sleepAt = null;
            _sleepTimer.Stop();
            Command("pause");
            SleepLabel.Text = "";
            SleepBtn.ToolTip = "Sleep timer";
            return;
        }
        SleepLabel.Text = left.TotalHours >= 1 ? left.ToString(@"h\:mm\:ss") : left.ToString(@"m\:ss");
        SleepBtn.ToolTip = $"Pausing in {SleepLabel.Text}";
    }

    // ───────────────────────── navigation ─────────────────────────

    void ShowView(View view)
    {
        // The web views are native windows, so the inactive ones are hidden (not collapsed) to keep them alive.
        LibraryView.Visibility = view == View.Library ? Visibility.Visible : Visibility.Hidden;
        PlayerView.Visibility = view == View.Player ? Visibility.Visible : Visibility.Hidden;
        RecentView.Visibility = view == View.Recent ? Visibility.Visible : Visibility.Hidden;
        RecapsView.Visibility = view == View.Recaps ? Visibility.Visible : Visibility.Hidden;
        switch (view)
        {
            case View.Player:
                NavPlayer.IsChecked = true;
                if (LyricsShowing && _currentLyric != null && _lyricsFollow) CenterLyric(_currentLyric, animate: false);
                break;
            case View.Recent:
                NavRecent.IsChecked = true;
                UpdateRecentList();
                break;
            case View.Recaps:
                NavRecaps.IsChecked = true;
                RefreshRecapList(ChapterIndexAt(DisplayTime));
                UpdateRecapsTab();
                FillRecapsForTab();
                break;
        }
    }

    // ───────────────────────── Now Playing: the player on top, the lyrics below ─────────────────────────

    Brush? _lyricsBtnDefault;
    const double MinPlayerHeight = 130, MinLyricsHeight = 160;

    /// <summary>The lyrics are on screen.</summary>
    bool LyricsShowing => PlayerView.Visibility == Visibility.Visible && NowPlayingPanel.Visibility == Visibility.Visible
                          && LyricsCard.Visibility == Visibility.Visible;

    void ApplyPlayerLayout()
    {
        bool hasPlayer = _player != null;
        EmptyState.Visibility = hasPlayer ? Visibility.Collapsed : Visibility.Visible;
        NowPlayingPanel.Visibility = hasPlayer ? Visibility.Visible : Visibility.Collapsed;

        bool lyrics = _settings.ShowLyrics;
        bool tucked = lyrics && _settings.PlayerCollapsed; // player tucked away: lyrics only
        LyricsCard.Visibility = lyrics ? Visibility.Visible : Visibility.Collapsed;
        PlayerSection.Visibility = tucked ? Visibility.Collapsed : Visibility.Visible;
        PlayerSplitter.Visibility = lyrics && !tucked ? Visibility.Visible : Visibility.Collapsed;
        var star = new GridLength(1, GridUnitType.Star);
        if (!lyrics)
        {
            // Lyrics hidden: the player gets the whole screen and sits in the middle of it.
            PlayerRow.Height = star;
            SplitterRow.Height = LyricsRow.Height = new GridLength(0);
        }
        else
        {
            PlayerRow.Height = tucked ? new GridLength(0) : new GridLength(ClampPlayerHeight(_settings.PlayerPaneHeight));
            SplitterRow.Height = new GridLength(tucked ? 0 : 14);
            LyricsRow.Height = star;
        }
        PlayerSection.HorizontalAlignment = lyrics ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        InfoPanel.MaxWidth = lyrics ? double.PositiveInfinity : 640;
        LyricsCard.Margin = new Thickness(SideMargin, tucked && CatchUpCard.Visibility != Visibility.Visible ? 22 : 2, SideMargin, 26);
        CatchUpCard.Margin = new Thickness(SideMargin, tucked ? 22 : 2, SideMargin, 10);
        UpdateCatchUp();
        CollapseBtn.Content = tucked ? "\uE70D" : "\uE70E";
        CollapseBtn.ToolTip = tucked ? "Show the player" : "Hide the player (lyrics only)";
        UpdatePlayerSizes();
        _lyricsBtnDefault ??= LyricsBtn.Foreground;
        LyricsBtn.Foreground = lyrics ? (Brush)FindResource("Accent") : _lyricsBtnDefault;
        if (LyricsShowing && _currentLyric != null && _lyricsFollow) CenterLyric(_currentLyric, animate: false);
    }

    double SideMargin => NowPlayingPanel.ActualWidth > 1100 ? 56 : NowPlayingPanel.ActualWidth > 800 ? 40 : 24;

    /// <summary>The player's height, kept so the lyrics always have room.</summary>
    double ClampPlayerHeight(double height)
    {
        double available = NowPlayingPanel.ActualHeight;
        double max = available > 0 ? Math.Max(MinPlayerHeight, available - MinLyricsHeight - 14 - CatchUpRow.ActualHeight) : 520;
        return Math.Clamp(height, MinPlayerHeight, max);
    }

    void NowPlaying_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_settings.ShowLyrics && !_settings.PlayerCollapsed)
            PlayerRow.Height = new GridLength(ClampPlayerHeight(PlayerRow.ActualHeight > 0 ? PlayerRow.ActualHeight : _settings.PlayerPaneHeight));
        LyricsCard.Margin = new Thickness(SideMargin, LyricsCard.Margin.Top, SideMargin, 26);
        CatchUpCard.Margin = new Thickness(SideMargin, CatchUpCard.Margin.Top, SideMargin, 10);
        PlayerSection.Margin = new Thickness(SideMargin, 26, SideMargin, 6);
        // Lyrics scale with the room they have.
        double width = Math.Max(0, NowPlayingPanel.ActualWidth - 2 * SideMargin);
        Resources["LyricSize"] = Math.Round(Math.Clamp(width / 30, 20, 38));
        UpdatePlayerSizes();
    }

    void PlayerSection_SizeChanged(object sender, SizeChangedEventArgs e) => UpdatePlayerSizes();

    /// <summary>Cover and text sized to the room the player has.</summary>
    void UpdatePlayerSizes()
    {
        double h = PlayerSection.ActualHeight, w = NowPlayingPanel.ActualWidth - 2 * SideMargin;
        if (h <= 0 || w <= 0) return;
        double cover = Math.Round(Math.Clamp(Math.Min(h, w * 0.42), 84, 380));
        if (Math.Abs(CoverBox.Width - cover) > 0.5)
        {
            CoverBox.Width = CoverBox.Height = cover;
            CardCover.Clip = new RectangleGeometry(new Rect(0, 0, cover, cover), 12, 12);
        }
        CardTitle.FontSize = Math.Round(Math.Clamp(cover * 0.14, 18, 40));
        CardChapter.FontSize = Math.Round(Math.Clamp(cover * 0.075, 13, 20));
        InfoPanel.Margin = new Thickness(Math.Clamp(cover * 0.15, 18, 40), 0, 0, 0);
        // Short on room: drop the extras, keep title, chapter and controls.
        NowPlayingLabel.Visibility = h >= 150 ? Visibility.Visible : Visibility.Collapsed;
        CardAuthor.Visibility = h >= 175 ? Visibility.Visible : Visibility.Collapsed;
        CardTimes.Visibility = h >= 130 ? Visibility.Visible : Visibility.Collapsed;
    }

    void PlayerSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _settings.PlayerPaneHeight = ClampPlayerHeight(PlayerRow.ActualHeight);
        PlayerRow.Height = new GridLength(_settings.PlayerPaneHeight);
        LyricsRow.Height = new GridLength(1, GridUnitType.Star);
        _settings.Save();
    }

    void PlayerSplitter_MouseDoubleClick(object sender, MouseButtonEventArgs e) => SetPlayerTucked(true);

    void CollapseBtn_Click(object sender, RoutedEventArgs e) => SetPlayerTucked(!_settings.PlayerCollapsed);

    void SetPlayerTucked(bool tucked)
    {
        _settings.PlayerCollapsed = tucked;
        _settings.Save();
        ApplyPlayerLayout();
    }

    /// <summary>Audible's own player page (bookmarks, clips, its chapter list), in a window of its own.</summary>
    void AudiblePage_Click(object sender, RoutedEventArgs e)
    {
        if (_player is not { } player) return;
        if (player.PageShowing)
        {
            player.HidePage();
            return;
        }
        player.ShowPage(WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds);
    }

    sealed record ChapterRow(string Title, double Start, string Length, FontWeight Weight);

    void ChaptersBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_chapters is not { Count: > 0 } chapters) return;
        int current = ChapterIndexAt(DisplayTime);
        ChaptersList.ItemsSource = chapters.Select((c, i) => new ChapterRow(
            string.IsNullOrWhiteSpace(c.Title) ? $"Chapter {i + 1}" : c.Title, c.Start, FormatTime(c.End - c.Start),
            i == current ? FontWeights.Bold : FontWeights.Normal)).ToList();
        ChaptersPopup.IsOpen = true;
        if (current >= 0)
            Dispatcher.InvokeAsync(() => (ChaptersList.ItemContainerGenerator.ContainerFromIndex(current) as FrameworkElement)?.BringIntoView(),
                System.Windows.Threading.DispatcherPriority.Loaded);
    }

    void ChapterRow_Click(object sender, RoutedEventArgs e)
    {
        ChaptersPopup.IsOpen = false;
        if (((FrameworkElement)sender).Tag is double start) Command("seek", start);
    }

    void NavLibrary_Click(object sender, RoutedEventArgs e) => GoLibrary("/library/titles", NavLibrary);

    void GoLibrary(string path, RadioButton nav)
    {
        bool alreadyShowing = LibraryView.Visibility == Visibility.Visible;
        nav.IsChecked = true;
        ShowView(View.Library);
        var library = LibraryWeb.CoreWebView2;
        if (library == null) return;
        // Coming back from the player keeps your place; clicking again (or switching section) navigates.
        if (alreadyShowing || !library.Source.Contains(path, StringComparison.OrdinalIgnoreCase))
            library.Navigate(Url(path));
    }

    void NavPlayer_Click(object sender, RoutedEventArgs e) => ShowView(View.Player);
    void NowInfo_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ShowView(View.Player);

    void Back_Click(object sender, RoutedEventArgs e) => LibraryWeb.CoreWebView2?.GoBack();
    void Forward_Click(object sender, RoutedEventArgs e) => LibraryWeb.CoreWebView2?.GoForward();
    void Reload_Click(object sender, RoutedEventArgs e) => LibraryWeb.CoreWebView2?.Reload();

    // ───────────────────────── settings ─────────────────────────

    void DarkToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.DarkPages = DarkToggle.IsChecked == true;
        ApplyPageFlags();
    }

    /// <summary>Applies the library page options (dark mode) now and to every page loaded later.</summary>
    async void ApplyPageFlags()
    {
        _settings.Save();
        var library = LibraryWeb.CoreWebView2;
        if (library == null) return;
        var script = PageFlagsScript();
        if (_flagsScriptId != null) library.RemoveScriptToExecuteOnDocumentCreated(_flagsScriptId);
        _flagsScriptId = await library.AddScriptToExecuteOnDocumentCreatedAsync(script);
        await library.ExecuteScriptAsync(script);
    }

    async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Sign out of Audible in Earmark? This clears Earmark's saved login and cookies.",
            "Sign out", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        ClosePlayer(clearSaved: true);
        _launch = null;
        _settings.LastTitle = null;
        _settings.LastCover = null;

        var library = LibraryWeb.CoreWebView2;
        if (library == null) return;
        await library.Profile.ClearBrowsingDataAsync();
        if (_host != null)
        {
            try { await _host.ClearDataAsync(); }
            catch (Exception ex) { PlaybackLog.Write("signing out Audible's player failed: " + ex.Message); }
        }
        NavLibrary.IsChecked = true;
        ShowView(View.Library);
        library.Navigate(Url("/library/titles"));
    }

    // ───────────────────────── window ─────────────────────────

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    void RestoreWindowBounds()
    {
        if (_settings.Window is not { } w || w.Width < 400 || w.Height < 300) return;
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!screen.IntersectsWith(new Rect(w.Left, w.Top, w.Width, w.Height))) return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = w.Left;
        Top = w.Top;
        Width = w.Width;
        Height = w.Height;
        if (w.Maximized) WindowState = WindowState.Maximized;
    }

    void SaveState()
    {
        RecordWindowBounds();
        _settings.Save();
    }

    void RecordWindowBounds()
    {
        if (WindowState == WindowState.Minimized) return;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!bounds.IsEmpty)
            _settings.Window = new WindowBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                WindowState == WindowState.Maximized);
    }

    // ───────────────────────── sidebar tabs: drag to reorder ─────────────────────────

    Point? _navDragStart;

    void InitNav()
    {
        var items = NavList.Children.OfType<RadioButton>().ToList();
        if (_settings.NavOrder is { Count: > 0 } order)
        {
            NavList.Children.Clear();
            foreach (var item in items.OrderBy(i => order.IndexOf(i.Name) is int k and >= 0 ? k : int.MaxValue))
                NavList.Children.Add(item);
        }
        foreach (var item in items)
        {
            item.AllowDrop = true;
            item.PreviewMouseLeftButtonDown += (_, e) => _navDragStart = e.GetPosition(NavList);
            item.PreviewMouseMove += NavItem_PreviewMouseMove;
            item.DragOver += NavItem_DragOver;
            item.Drop += (_, e) => e.Handled = true;
        }
    }

    void NavItem_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_navDragStart is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
        if (Math.Abs(e.GetPosition(NavList).Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _navDragStart = null;
        var item = (RadioButton)sender;
        item.Opacity = 0.6;
        try { DragDrop.DoDragDrop(item, new DataObject(typeof(RadioButton), item), DragDropEffects.Move); }
        finally
        {
            item.Opacity = 1;
            item.ReleaseMouseCapture();
        }
        _settings.NavOrder = NavList.Children.OfType<RadioButton>().Select(i => i.Name).ToList();
        _settings.Save();
    }

    void NavItem_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        if (e.Data.GetData(typeof(RadioButton)) is not RadioButton dragged || sender is not RadioButton over || dragged == over) return;
        int to = NavList.Children.IndexOf(over);
        if (to < 0 || NavList.Children.IndexOf(dragged) < 0) return;
        NavList.Children.Remove(dragged);
        NavList.Children.Insert(to, dragged);
    }

    protected override void OnClosed(EventArgs e)
    {
        _sleepTimer.Stop();
        _settingsTimer.Stop();
        _recent.SaveIfChanged();
        ShutdownLyrics();
        ShutdownPlayback();
        _host?.Dispose();
        _media?.Dispose();
        base.OnClosed(e);
    }
}
