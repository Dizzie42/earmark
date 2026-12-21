using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Earmark.Lyrics;

/// <summary>One line in the Lyrics view.</summary>
public sealed class LyricLine : INotifyPropertyChanged
{
    bool _isCurrent, _gapBefore;

    public LyricLine(string text, double start, double end)
    {
        Text = text;
        Start = start;
        End = Math.Max(start, end);
    }

    public string Text { get; }
    public double Start { get; }
    public double End { get; }

    public bool IsCurrent
    {
        get => _isCurrent;
        set { if (_isCurrent != value) { _isCurrent = value; Changed(nameof(IsCurrent)); } }
    }

    /// <summary>True when there's a jump in the book before this line (part not transcribed yet).</summary>
    public bool GapBefore
    {
        get => _gapBefore;
        set { if (_gapBefore != value) { _gapBefore = value; Changed(nameof(GapBefore)); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Whisper ggml models, downloaded once from Hugging Face into %LOCALAPPDATA%\Earmark\models.</summary>
static class WhisperModels
{
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    static readonly Dictionary<string, string> Sizes = new()
    {
        ["tiny.en"] = "75 MB",
        ["base.en"] = "142 MB",
        ["small.en"] = "466 MB",
        ["medium.en"] = "1.5 GB",
    };

    public static string Normalize(string? model) =>
        model != null && Regex.IsMatch(model, @"^[a-z0-9][a-z0-9.\-]*$") ? model : "base.en";

    public static string SizeOf(string model) => Sizes.TryGetValue(model, out var size) ? size : "a few hundred MB";

    public static string PathFor(string model) => Path.Combine(AppPaths.Root, "models", $"ggml-{Normalize(model)}.bin");

    public static bool Exists(string model) => File.Exists(PathFor(model));

    public static async Task DownloadAsync(string model, IProgress<double> progress, CancellationToken token)
    {
        model = Normalize(model);
        var url = $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-{model}.bin";
        var target = PathFor(model);
        var partial = target + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength;

        await using (var source = await response.Content.ReadAsStreamAsync(token))
        await using (var file = File.Create(partial))
        {
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, token)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), token);
                done += read;
                if (total > 0) progress.Report((double)done / total.Value);
            }
        }
        File.Move(partial, target, overwrite: true);
    }
}
