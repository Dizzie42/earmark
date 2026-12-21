using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Earmark;

/// <summary>
/// Test remote: drive Earmark from a text file, for end-to-end tests on a real install. It does nothing unless the
/// folder %LOCALAPPDATA%\Earmark\remote exists. Earmark runs each line of remote\commands.txt (then deletes the
/// file) and writes what happened to playback.log. Delete the remote folder to turn it off.
///
///   play | pause | toggle | back30 | fwd30 | prev | next     the transport buttons' commands
///   seek 23965.1                                              jump to a spot (seconds into the book)
///   chapter Auspicious +1                                     jump to a chapter (title contains...) plus seconds
///   speed 1.5                                                 playback speed
///   open-last                                                 open the last book (like pressing play at launch)
///   view library|player|recent|recaps                         switch tabs
///   lyrics on|off   tuck on|off                               lyrics column, player tucked away
///   status                                                    log where things stand
///   ai list|find|use <claude|codex|auto>|test [web]|setup|close|wholebook <on|off|auto>|rest-clear
///   shot <name>                                               picture of the window to %LOCALAPPDATA%\Earmark\shots
///   size 1280 800 | size restore                              window size (for screenshots)
///   panel recaps|off   catchup look|last|story|off   recap <chapter>   open things for screenshots
///   quit                                                      close Earmark (saves your place first)
/// </summary>
public partial class MainWindow
{
    (double, double)? _sizeBefore;
    readonly DispatcherTimer _remoteTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    static string RemoteFolder => Path.Combine(AppPaths.Root, "remote");

    void InitRemote()
    {
        _remoteTimer.Tick += (_, _) => PollRemote();
        _remoteTimer.Start();
    }

    void PollRemote()
    {
        string file = Path.Combine(RemoteFolder, "commands.txt");
        if (!File.Exists(file)) return;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(file);
            File.Delete(file);
        }
        catch { return; } // still being written: next time
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            PlaybackLog.Write("remote: " + line);
            try { RunRemote(line); }
            catch (Exception ex) { PlaybackLog.Write($"remote: {line} failed: {ex.Message}"); }
        }
    }

    void RunRemote(string line)
    {
        string[] parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string command = parts[0].ToLowerInvariant();
        string arg = parts.Length > 1 ? parts[1].Trim() : "";
        switch (command)
        {
            case "play" or "pause" or "toggle" or "back30" or "fwd30" or "prev" or "next":
                Command(command);
                break;
            case "seek":
                Command("seek", double.Parse(arg, CultureInfo.InvariantCulture));
                break;
            case "chapter":
            {
                string name = arg, offset = "0";
                int plus = arg.LastIndexOf(" +", StringComparison.Ordinal);
                if (plus >= 0)
                {
                    name = arg[..plus].Trim();
                    offset = arg[(plus + 2)..].Trim();
                }
                var chapter = _chapters?.FirstOrDefault(c => c.Title.Contains(name, StringComparison.OrdinalIgnoreCase))
                              ?? throw new InvalidOperationException("no such chapter (or the chapter list isn't loaded yet)");
                Command("seek", chapter.Start + double.Parse(offset, CultureInfo.InvariantCulture));
                break;
            }
            case "speed":
                SetSpeed(double.Parse(arg, CultureInfo.InvariantCulture));
                break;
            case "open-last":
                if (_player != null) throw new InvalidOperationException("a book is already open");
                if (_restoreUrl == null) throw new InvalidOperationException("no last book");
                RestoreLastBook();
                break;
            case "view":
                ShowView(arg.ToLowerInvariant() switch
                {
                    "library" => View.Library,
                    "player" => View.Player,
                    "recent" => View.Recent,
                    "recaps" => View.Recaps,
                    _ => throw new InvalidOperationException("view library|player|recent|recaps"),
                });
                break;
            case "lyrics":
                _settings.ShowLyrics = arg == "on";
                ApplyPlayerLayout();
                break;
            case "tuck":
                SetPlayerTucked(arg == "on");
                break;
            case "status":
                int i = ChapterIndexAt(DisplayTime);
                string where = _chapters != null && i >= 0 ? $"{_chapters[i].Title} +{DisplayTime - _chapters[i].Start:0.0}s" : "?";
                PlaybackLog.Write($"remote status: book={_state.Title ?? "-"} open={_player != null} paused={DisplayPaused} " +
                                  $"t={DisplayTime:0.0} ({FormatTime(DisplayTime)}) chapter={where} speed={_settings.Speed} " +
                                  $"bar=\"{NowTitle.Text}\" elapsed={CardElapsed.Text} remaining={CardRemaining.Text} left=\"{CardLeft.Text}\" " +
                                  $"view={(LibraryView.IsVisible ? "library" : PlayerView.IsVisible ? "player" : RecentView.IsVisible ? "recent" : RecapsView.IsVisible ? "recaps" : "?")} " +
                                  $"lyrics={LyricsShowing} tucked={_settings.PlayerCollapsed} sync=\"{SyncStatus.Text}\"");
                break;
            case "ai":
            {
                // ai list | ai use claude|codex|auto | ai test [web] | ai setup | ai close | ai wholebook on|off|auto | ai rest-clear
                string[] words = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                switch (words.FirstOrDefault()?.ToLowerInvariant())
                {
                    case "list":
                        PlaybackLog.Write("remote ai: found " + (_aiFound.Count == 0 ? "none" : string.Join(", ", _aiFound.Select(f => $"{f.Key}={f.Value}"))) +
                                          $"; in use {ActiveAi?.Name ?? "none"}; whole book {CatalogWholeBook}; resting {AiResting}; " +
                                          $"setup open {AiSetupPopup.IsOpen}; chosen to install [{string.Join(", ", _aiChosen)}]");
                        break;
                    case "find":
                        _ = FindAisAsync();
                        break;
                    case "use":
                        _settings.AiApp = words.ElementAtOrDefault(1) is "auto" or null ? null : words[1];
                        _settings.Save();
                        UpdateRecapsPanel();
                        PlaybackLog.Write("remote ai: in use " + (ActiveAi?.Name ?? "none"));
                        break;
                    case "test":
                        _ = TestAiAsync(web: words.ElementAtOrDefault(1) == "web");
                        break;
                    case "setup":
                        ShowAiSetup();
                        break;
                    case "close":
                        AiSetupPopup.IsOpen = false;
                        break;
                    case "wholebook":
                        _settings.CatalogWholeBook = words.ElementAtOrDefault(1) switch { "on" => true, "off" => false, _ => null };
                        _settings.Save();
                        UpdateRecapsPanel();
                        break;
                    case "rest-clear":
                        _aiRestUntil = default;
                        _catalogPausedUntil = default;
                        UpdateRecapsPanel();
                        break;
                    default:
                        throw new InvalidOperationException("ai list|find|use <claude|codex|auto>|test [web]|setup|close|wholebook <on|off|auto>|rest-clear");
                }
                break;
            }
            case "shot":
                _ = SaveShotAsync(arg.Length > 0 ? arg : DateTime.Now.ToString("HHmmss"));
                break;
            case "size":
                // size 1280 800 | size restore
                if (arg == "restore")
                {
                    if (_sizeBefore is { } before) (Width, Height) = before;
                    _sizeBefore = null;
                }
                else
                {
                    var wh = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                    _sizeBefore ??= (Width, Height);
                    if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
                    (Width, Height) = (wh[0], wh[1]);
                }
                break;
            case "panel":
                // panel recaps|lyrics|off: the toolbar dropdowns
                RecapsPanel.IsOpen = arg == "recaps";
                if (arg == "recaps") KeepWithWindow(RecapsPanel);
                break;
            case "catchup":
                // catchup look|last|story|off
                _catchUpTab = arg is "look" or "last" or "story" ? arg : null;
                UpdateCatchUp();
                break;
            case "recap":
            {
                // recap <chapter title contains...>: choose it on the Recaps page
                var chapter = _chapters?.FirstOrDefault(c => c.Title.Contains(arg, StringComparison.OrdinalIgnoreCase))
                              ?? throw new InvalidOperationException("no such chapter");
                _recapsSelected = chapter.Start;
                UpdateRecapsTab();
                break;
            }
            case "quit":
                Close();
                break;
            default:
                throw new InvalidOperationException("unknown command");
        }
    }
}
