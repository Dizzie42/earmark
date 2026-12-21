using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using Earmark.Lyrics;

namespace Earmark;

// Playback: every sound you hear comes from Audible's own player, at your volume. Earmark only presses its
// buttons (play, pause, skip, speed, volume) and watches where it is, so it behaves exactly like Audible,
// including how and when it saves your position. Lyrics and recaps work alongside and never touch it.
public partial class MainWindow
{
    DateTime _stateAt = DateTime.UtcNow;   // when _state arrived; the playhead moves on between reports
    DateTime _lastCommandAt;
    bool? _pendingPaused;          // a play/pause you just pressed, shown until Audible's report agrees
    DateTime _pendingUntil;
    double? _pendingTime;          // a jump you just made (skip, chapter, scrub), kept until Audible's report agrees
    DateTime _pendingTimeAt, _pendingTimeUntil;
    DateTime _rateSentAt, _volumeSentAt;
    bool _closeAfterSave;
    TaskCompletionSource? _positionSaved;

    /// <summary>Where Audible is right now: its last report (twice a second), moved on by the time since.</summary>
    double DisplayTime
    {
        get
        {
            var s = _state;
            if (DisplayPaused || !s.HasAudio) return s.Time;
            // Audible's page sometimes stalls for 10+ seconds (a long jump) while the audio plays on, so the
            // playhead keeps moving between reports for up to 15 s instead of freezing.
            double elapsed = Math.Min(15, Math.Max(0, (DateTime.UtcNow - _stateAt).TotalSeconds));
            double t = s.Time + elapsed * (s.Rate > 0 ? s.Rate : 1);
            return s.Duration > 0 ? Math.Min(t, s.Duration) : t;
        }
    }

    /// <summary>Paused as shown: what you just pressed, until Audible confirms it (or 1.5 s pass).</summary>
    bool DisplayPaused => _pendingPaused is bool p && DateTime.UtcNow < _pendingUntil ? p : _state.Paused;

    /// <summary>
    /// A new report from Audible. A report sent before Audible carried out your jump still has the old position:
    /// it's ignored (for up to 1.5 s) so the bar doesn't jump back, and a quick second click starts from the new spot.
    /// </summary>
    PlayerState ApplyPending(PlayerState s)
    {
        var now = DateTime.UtcNow;
        if (_pendingTime is double target)
        {
            double expected = target + (DisplayPaused ? 0 : (now - _pendingTimeAt).TotalSeconds * (s.Rate > 0 ? s.Rate : 1));
            if (now >= _pendingTimeUntil || Math.Abs(s.Time - expected) <= 1.5) _pendingTime = null;
            else s = s with { Time = DisplayTime };
        }
        if (_pendingPaused is bool p && (s.Paused == p || now >= _pendingUntil)) _pendingPaused = null;
        return s;
    }

    /// <summary>A speed/volume report from Audible is only adopted if you haven't just changed it here.</summary>
    bool RecentlySent(DateTime sentAt) => DateTime.UtcNow - sentAt < TimeSpan.FromSeconds(2);

    void InitPlayback() => SystemEvents.PowerModeChanged += OnPowerModeChanged;

    void ShutdownPlayback() => SystemEvents.PowerModeChanged -= OnPowerModeChanged;

    void PostInit() => Post(new { action = "init", rate = _settings.Speed, volume = _settings.Volume, lockVolume = false });

    void SetSyncStatus(string text) => SyncStatus.Text = text;

    void SendRate()
    {
        _rateSentAt = DateTime.UtcNow;
        Send("rate", _settings.Speed);
    }

    void SendVolume(double volume)
    {
        _volumeSentAt = DateTime.UtcNow;
        Send("volume", volume);
    }

    /// <summary>Every transport command goes through here (buttons, media keys, taskbar, sleep timer, lyrics clicks).</summary>
    void Command(string action, double? value = null)
    {
        if (_player == null)
        {
            if (_restoreUrl != null && action is "toggle" or "play") RestoreLastBook();
            return;
        }
        _lastCommandAt = DateTime.UtcNow;

        // Chapter skips land exactly on a chapter's start, worked out from the chapter list (Audible's own
        // section buttons are only the fallback while the list hasn't arrived).
        if (action is "prev" or "next" && _chapters is { Count: > 0 })
        {
            if (ChapterSkipTarget(action == "next") is not double start) return; // already in the last chapter
            action = "seek";
            value = start;
        }

        double now = DisplayTime;
        double? target = action switch
        {
            "seek" => value,
            "back30" => now - 30,
            "fwd30" => now + 30,
            _ => null,
        };
        Send(action, value);

        // Show the move straight away; Audible's next report confirms it.
        if (target is double t && _state.HasAudio)
        {
            double clamped = Math.Clamp(t, 0, _state.Duration > 0 ? _state.Duration - 0.5 : double.MaxValue);
            _state = _state with { Time = clamped };
            _stateAt = DateTime.UtcNow;
            _pendingTime = clamped;
            _pendingTimeAt = DateTime.UtcNow;
            _pendingTimeUntil = DateTime.UtcNow.AddSeconds(1.5);
        }
        if (action is "toggle" or "play" or "pause" && _state.HasAudio)
        {
            bool paused = action switch { "toggle" => !DisplayPaused, "pause" => true, _ => false };
            _state = _state with { Time = now };
            _stateAt = DateTime.UtcNow;
            _pendingPaused = paused;
            _pendingUntil = DateTime.UtcNow.AddSeconds(1.5);
        }
        UpdateTransport();
    }

    /// <summary>
    /// Where Previous/Next chapter go from here: Next is the start of the next chapter; Previous is the start of
    /// this chapter, or of the one before if you're within 3 seconds of this one's start (like a music player).
    /// </summary>
    double? ChapterSkipTarget(bool next)
    {
        if (_chapters is not { Count: > 0 } chapters) return null;
        double t = DisplayTime;
        int i = ChapterIndexAt(t);
        if (next) return i + 1 < chapters.Count ? chapters[i + 1].Start : null;
        if (i < 0) return 0;
        return t - chapters[i].Start > 3 || i == 0 ? chapters[i].Start : chapters[i - 1].Start;
    }

    // ───────────────────────── position saves (reported by the page script) ─────────────────────────

    sealed record LphTraffic
    {
        public string? Method { get; init; }
        public string? Url { get; init; }
        public string? Body { get; init; }
        public string? Response { get; init; }
        public bool Ok { get; init; }
        public string? Via { get; init; }
        public double Time { get; init; }
    }

    /// <summary>Audible's own position traffic, seen from inside the player: what it loaded and what it saved.</summary>
    void OnLphTraffic(LphTraffic t)
    {
        bool upload = !string.Equals(t.Method, "GET", StringComparison.OrdinalIgnoreCase);
        string? payload = upload ? t.Body : t.Response;
        double? position = ParseLphPosition(payload);
        PlaybackLog.Detail($"lph {t.Method} via {t.Via} ok={t.Ok} audible={FormatMaybe(t.Time >= 0 ? t.Time : null)} " +
                          $"parsed={FormatMaybe(position)} url={Shorten(t.Url, 300)} {(upload ? "body" : "response")}={Shorten(payload, 1500)}");
        if (!upload) return;
        OnPositionUploaded(t.Ok, position);
    }

    void OnPositionUploaded(bool ok, double? saved)
    {
        PlaybackLog.Detail($"position saved ok={ok} saved={FormatMaybe(saved)} playhead={FormatTime(DisplayTime)}");
        SetSyncStatus(ok ? $"Place saved · {FormatTime(saved ?? DisplayTime)} into the book" : "Couldn't save your place to Audible");
        _positionSaved?.TrySetResult();
    }

    /// <summary>Best-effort read of a position from Audible's position JSON/form data (seconds), for display only.</summary>
    double? ParseLphPosition(string? payload)
    {
        if (string.IsNullOrEmpty(payload)) return null;
        var m = Regex.Match(payload, @"""?(position_ms|positionMs|positionInMs|position_in_ms|position)""?\s*[:=]\s*""?(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double value))
            return null;
        bool ms = m.Groups[1].Value.Contains("ms", StringComparison.OrdinalIgnoreCase)
                  || (_state.Duration > 0 ? value > _state.Duration + 5 : value > 200_000);
        return ms ? value / 1000 : value;
    }

    static string FormatMaybe(double? seconds) => seconds is double s ? FormatTime(s) : "?";

    static string Shorten(string? text, int max) =>
        text == null ? "-" : (text.Length <= max ? text : text[..max] + "…").Replace('\n', ' ').Replace('\r', ' ');

    // ───────────────────────── closing / sleep ─────────────────────────

    void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_player != null && _state.HasAudio && !_state.Paused && !_closeAfterSave)
        {
            e.Cancel = true; // pause first, so Audible saves exactly where you are, then close
            _ = PauseThenCloseAsync();
            return;
        }
        SaveState();
    }

    async Task PauseThenCloseAsync()
    {
        _positionSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Command("pause");
        await Task.WhenAny(_positionSaved.Task, Task.Delay(3000));
        _closeAfterSave = true;
        Close();
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Dispatcher.Invoke(() => Command("pause"));
    }
}
