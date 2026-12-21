using Windows.Media;
using WinMediaPlayer = Windows.Media.Playback.MediaPlayer;
using Windows.Storage.Streams;

namespace Earmark;

/// <summary>
/// Windows media integration: keyboard media keys, headset buttons, and the media flyout / lock screen card.
/// Uses an idle MediaPlayer purely as a handle to the System Media Transport Controls.
/// Every call into Windows' media controls is a call into another process, so they all run in order on a
/// background thread: one that hangs can never hold up Earmark's window.
/// </summary>
sealed class MediaControls : IDisposable
{
    readonly WinMediaPlayer _player;
    readonly SystemMediaTransportControls _smtc;
    bool _active;
    bool? _paused;
    string? _title, _author, _cover;

    public event Action<string>? Command;

    MediaControls()
    {
        _player = new WinMediaPlayer();
        _player.CommandManager.IsEnabled = false;
        _smtc = _player.SystemMediaTransportControls;
        _smtc.IsEnabled = false;
        _smtc.IsPlayEnabled = true;
        _smtc.IsPauseEnabled = true;
        _smtc.IsNextEnabled = true;
        _smtc.IsPreviousEnabled = true;
        _smtc.IsFastForwardEnabled = true;
        _smtc.IsRewindEnabled = true;
        _smtc.ButtonPressed += OnButtonPressed;
    }

    public static MediaControls? TryCreate()
    {
        // Made on a background (MTA) thread so no call on it is routed back through Earmark's window thread.
        try { return Task.Run(() => new MediaControls()).GetAwaiter().GetResult(); }
        catch { return null; } // fall back to WebView2's own media-key handling
    }

    // Raised on a background thread.
    void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        string? command = args.Button switch
        {
            SystemMediaTransportControlsButton.Play => "play",
            SystemMediaTransportControlsButton.Pause => "pause",
            // Audiobooks: next/previous keys skip 30s, like Audible's phone app.
            SystemMediaTransportControlsButton.Next or SystemMediaTransportControlsButton.FastForward => "fwd30",
            SystemMediaTransportControlsButton.Previous or SystemMediaTransportControlsButton.Rewind => "back30",
            _ => null,
        };
        if (command != null) Command?.Invoke(command);
    }

    Task _queue = Task.CompletedTask;
    readonly object _queueGate = new();

    (bool, bool, string?, string?, string?)? _queued;

    public void Update(bool active, bool paused, string? title, string? author, string? cover)
    {
        var next = (active, paused, title, author, cover);
        lock (_queueGate)
        {
            if (_queued == next) return; // nothing new for Windows
            _queued = next;
            _queue = _queue.ContinueWith(_ => UpdateNow(active, paused, title, author, cover), TaskScheduler.Default);
        }
    }

    void UpdateNow(bool active, bool paused, string? title, string? author, string? cover)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (active != _active)
            {
                _active = active;
                _smtc.IsEnabled = active;
                _paused = null;
            }
            if (!active) return;

            if (paused != _paused)
            {
                _paused = paused;
                _smtc.PlaybackStatus = paused ? MediaPlaybackStatus.Paused : MediaPlaybackStatus.Playing;
            }

            if (title == _title && author == _author && cover == _cover) return;
            _title = title;
            _author = author;
            _cover = cover;

            var display = _smtc.DisplayUpdater;
            display.Type = MediaPlaybackType.Music;
            display.MusicProperties.Title = title ?? "";
            display.MusicProperties.Artist = author ?? "";
            display.Thumbnail = cover != null && Uri.TryCreate(cover, UriKind.Absolute, out var uri)
                ? RandomAccessStreamReference.CreateFromUri(uri)
                : null;
            display.Update();
        }
        catch { /* never let the media flyout take the app down */ }
        finally
        {
            if (clock.ElapsedMilliseconds > 500)
                PlaybackLog.Detail($"windows media controls: an update took {clock.ElapsedMilliseconds} ms");
        }
    }

    public void Dispose()
    {
        _smtc.ButtonPressed -= OnButtonPressed;
        _player.Dispose();
    }
}
