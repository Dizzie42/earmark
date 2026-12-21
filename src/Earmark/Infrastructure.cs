using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Earmark;

static class AppPaths
{
    public static string Root { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Earmark");

    public static string WebData { get; } = Path.Combine(Root, "WebView2");
    public static string PlayerData { get; } = Path.Combine(Root, "Player"); // Audible's player: a browser of its own
}

/// <summary>
/// %LOCALAPPDATA%\Earmark\playback.log: where Audible starts, every jump, pause and position save. For
/// checking that your Audible position stays right (and for debugging when it doesn't).
/// </summary>
/// <summary>
/// Developer mode: <c>Earmark.exe --dev</c>, the environment variable EARMARK_DEV=1, or a file named developer-mode in
/// %LOCALAPPDATA%\Earmark (<c>install.ps1 -Dev</c> makes it). Turns on the test remote, the freeze diagnostics and
/// detailed logging. Off for everyone else, so the log stays short.
/// </summary>
static class AppMode
{
    public static bool Dev { get; } =
        Environment.GetCommandLineArgs().Any(a => a.Equals("--dev", StringComparison.OrdinalIgnoreCase))
        || Environment.GetEnvironmentVariable("EARMARK_DEV") == "1"
        || File.Exists(Path.Combine(AppPaths.Root, "developer-mode"));
}

static class PlaybackLog
{
    static readonly object Gate = new();
    public static string FilePath { get; } = Path.Combine(AppPaths.Root, "playback.log");

    /// <summary>Step-by-step detail (every save, every player event, every request): written in developer mode only.</summary>
    public static void Detail(string message)
    {
        if (AppMode.Dev) Write(message);
    }

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.Root);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 2_000_000) File.Move(FilePath, FilePath + ".old", true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break playback */ }
    }
}

public sealed record WindowBounds(double Left, double Top, double Width, double Height, bool Maximized);

public sealed class AppSettings
{
    public string BaseUrl { get; set; } = "https://www.audible.com";
    public double Speed { get; set; } = 1.0;
    public double Volume { get; set; } = 1.0;
    public bool DarkPages { get; set; } = true;
    public string? LastPlayerUrl { get; set; }
    public string? LastTitle { get; set; }
    public string? LastCover { get; set; }
    public bool LyricsEnabled { get; set; }
    public bool ShowLyrics { get; set; } = true;       // the lyrics column on Now Playing (the bar's lyrics button)
    // Hidden second player transcribing ahead of you. (Saved under a new name: an early version could switch
    // the old "ReadAhead" setting off by mistake while a book was opening, and that saved value is ignored.)
    // Always on now (no button): not saved, so a value left over from an older version can't switch it off.
    [System.Text.Json.Serialization.JsonIgnore] public bool ReadAheadOn { get; set; } = true;
    public bool RecapsEnabled { get; set; } = true;
    public bool ThreadsEnabled { get; set; } = true;
    public string RecapModel { get; set; } = "claude-haiku-5-5"; // (Claude Code; Codex uses your plan's default)
    public string? AiApp { get; set; }                  // which AI app writes recaps: claude or codex (none: the first installed)
    public bool? CatalogWholeBook { get; set; }         // look up every chapter in the background (none: yes for Claude, no for Codex)
    public bool AiSetupSeen { get; set; }               // the AI setup has been shown once (on first run, when no AI app is installed)
    public string LyricsModel { get; set; } = "base.en";
    public WindowBounds? Window { get; set; }
    public List<string>? NavOrder { get; set; }        // sidebar tabs, top to bottom (you can drag them)
    public double PlayerPaneHeight { get; set; } = 300; // Now Playing: the player's share under the lyrics
    public bool PlayerCollapsed { get; set; }           // Now Playing: player tucked away, lyrics only
    public bool RecapChime { get; set; }                // a soft sound when a recap pops up

    static string FilePath => Path.Combine(AppPaths.Root, "settings.json");
    static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { /* corrupt settings: start fresh */ }
        return new AppSettings();
    }

    string? _saved;

    public void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(this, WriteOptions);
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(FilePath, json);
            _saved = json;
        }
        catch { }
    }

    /// <summary>Saves only if something changed since the last save (Earmark checks every couple of seconds).</summary>
    public void SaveIfChanged()
    {
        try
        {
            if (JsonSerializer.Serialize(this, WriteOptions) != _saved) Save();
        }
        catch { }
    }
}

/// <summary>State the player bridge script posts from Audible's web player.</summary>
public sealed record PlayerState
{
    public string? Type { get; init; }
    public bool Inited { get; init; }
    public bool HasAudio { get; init; }
    public bool Paused { get; init; } = true;
    public double Time { get; init; }
    public double At { get; init; }       // page clock (ms since 1970) when the report was sent
    public double Duration { get; init; }
    public double Rate { get; init; } = 1;
    public double Volume { get; init; } = 1;
    public string? Title { get; init; }
    public string? Author { get; init; }
    public string? Cover { get; init; }

    public static readonly PlayerState Empty = new();
}

/// <summary>What the library page says was clicked right before the player opened.</summary>
public sealed record LaunchInfo
{
    public string? Type { get; init; }
    public string? Title { get; init; }
    public string? Author { get; init; }
    public string? Cover { get; init; }
}

static class Scripts
{
    public static string PlayerBridge { get; } = Read("player-bridge.js");
    public static string LibrarySkin { get; } = Read("library-skin.js");
    public static string ReadAheadBridge { get; } = Read("read-ahead-bridge.js");

    static string Read(string name)
    {
        using var stream = typeof(Scripts).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded resource '{name}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

static class Glyphs
{
    static readonly Typeface IconFace = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    /// <summary>Renders an icon-font glyph to a bitmap (taskbar thumbnail buttons need an ImageSource).</summary>
    public static ImageSource Render(string glyph, int size = 32)
    {
        var text = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            IconFace, size * 0.7, Brushes.White, 1.0);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawText(text, new Point((size - text.Width) / 2, (size - text.Height) / 2));
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}

static class DarkTitleBar
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    const int UseImmersiveDarkMode = 20;
    const int UseImmersiveDarkModeOld = 19;
    const int CaptionColor = 35;

    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int on = 1;
        if (DwmSetWindowAttribute(hwnd, UseImmersiveDarkMode, ref on, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, UseImmersiveDarkModeOld, ref on, sizeof(int));
        int black = 0x00000000; // COLORREF; Windows 11 only, ignored elsewhere
        DwmSetWindowAttribute(hwnd, CaptionColor, ref black, sizeof(int));
    }
}
