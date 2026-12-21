using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Earmark.Lyrics;

/// <summary>A transcribed phrase and where it sits in the book (seconds).</summary>
public sealed record TranscriptLine(string Text, double Start, double End);

/// <summary>
/// Everything transcribed for one book, plus which stretches of the book have been transcribed ("covered",
/// silences included). The read-ahead player and live capture both write here; the Lyrics view reads it.
/// Saved per book, so anything transcribed once is there instantly next time. Thread-safe.
/// </summary>
sealed class BookTranscript
{
    const double MergeGap = 1.5; // covered stretches closer than this count as one

    sealed record StoredLine(string T, double S, double E);
    sealed record Stored(List<StoredLine>? Lines, List<double[]>? Covered);

    readonly object _gate = new();
    readonly List<TranscriptLine> _lines = new();          // sorted by Start
    readonly List<(double A, double B)> _covered = new();  // sorted, non-overlapping
    bool _dirty;

    public string Key { get; }

    /// <summary>Raised on the writer's (background) thread with the lines just added.</summary>
    public event Action<IReadOnlyList<TranscriptLine>>? LinesAdded;

    BookTranscript(string key) => Key = key;

    static string Folder => Path.Combine(AppPaths.Root, "transcripts");

    static string FileFor(string key) => Path.Combine(Folder, Regex.Replace(key, @"[^A-Za-z0-9_\-]", "_") + ".json");

    public static BookTranscript Load(string key)
    {
        var book = new BookTranscript(key);
        try
        {
            var file = FileFor(key);
            if (!File.Exists(file)) return book;
            var json = File.ReadAllText(file);
            List<StoredLine> lines;
            List<double[]>? covered = null;
            if (json.TrimStart().StartsWith('['))
            {
                // Older files: just the lines. Treat what they span as covered.
                lines = JsonSerializer.Deserialize<List<StoredLine>>(json) ?? new();
            }
            else
            {
                var stored = JsonSerializer.Deserialize<Stored>(json);
                lines = stored?.Lines ?? new();
                covered = stored?.Covered;
            }

            foreach (var l in lines.Where(l => !string.IsNullOrWhiteSpace(l.T)).OrderBy(l => l.S))
                book._lines.Add(new TranscriptLine(l.T, l.S, Math.Max(l.S, l.E)));

            if (covered != null)
            {
                foreach (var c in covered.Where(c => c.Length == 2 && c[1] > c[0]))
                    book.AddCoverageLocked(c[0], c[1]);
            }
            else
            {
                foreach (var l in book._lines) book.AddCoverageLocked(l.Start - 1, l.End + 1);
            }
        }
        catch
        {
            // Unreadable cache: start over for this book.
        }
        return book;
    }

    public void Save()
    {
        Stored snapshot;
        lock (_gate)
        {
            if (!_dirty) return;
            snapshot = new Stored(
                _lines.Select(l => new StoredLine(l.Text, Math.Round(l.Start, 2), Math.Round(l.End, 2))).ToList(),
                _covered.Select(c => new[] { Math.Round(c.A, 2), Math.Round(c.B, 2) }).ToList());
            _dirty = false;
        }
        try
        {
            Directory.CreateDirectory(Folder);
            var file = FileFor(Key);
            var temp = file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot));
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            lock (_gate) _dirty = true; // try again next time
        }
    }

    /// <summary>
    /// Records what was transcribed for the stretch [from, to]. Where that stretch was already transcribed, the
    /// existing lines win (so overlapping passes never duplicate a line).
    /// </summary>
    public void Add(double from, double to, IReadOnlyList<TranscriptLine> lines)
    {
        if (!(to > from)) return;
        var added = new List<TranscriptLine>();
        lock (_gate)
        {
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line.Text)) continue;
                if (IsCoveredLocked((line.Start + line.End) / 2)) continue;
                _lines.Insert(UpperBoundLocked(line.Start), line);
                added.Add(line);
            }
            AddCoverageLocked(from, to);
            _dirty = true;
        }
        if (added.Count > 0) LinesAdded?.Invoke(added);
    }

    public int Count
    {
        get { lock (_gate) return _lines.Count; }
    }

    public bool IsCovered(double t)
    {
        lock (_gate) return IsCoveredLocked(t);
    }

    /// <summary>How much of [from, to] is transcribed, 0–1.</summary>
    public double CoveredFraction(double from, double to)
    {
        if (!(to > from)) return IsCovered(from) ? 1 : 0;
        lock (_gate)
        {
            double sum = 0;
            foreach (var (a, b) in _covered)
            {
                if (b <= from) continue;
                if (a >= to) break;
                sum += Math.Min(b, to) - Math.Max(a, from);
            }
            return Math.Clamp(sum / (to - from), 0, 1);
        }
    }

    /// <summary>The first moment in [from, to) that isn't transcribed yet, or null if all of it is.</summary>
    public double? FirstGap(double from, double to)
    {
        lock (_gate)
        {
            double t = from;
            foreach (var (a, b) in _covered)
            {
                if (b <= t) continue;
                if (a > t) break;
                t = b;
            }
            return t < to ? t : null;
        }
    }

    /// <summary>Where the transcribed stretch containing <paramref name="t"/> ends (<paramref name="t"/> itself if it isn't transcribed).</summary>
    public double CoveredUntil(double t)
    {
        lock (_gate)
        {
            foreach (var (a, b) in _covered)
            {
                if (b < t) continue;
                return a <= t ? b : t;
            }
            return t;
        }
    }

    public List<TranscriptLine> LinesBetween(double from, double to)
    {
        lock (_gate)
        {
            int i = UpperBoundLocked(from - 30); // a line can start before `from` and still overlap it
            var result = new List<TranscriptLine>();
            for (; i < _lines.Count && _lines[i].Start < to; i++)
                if (_lines[i].End >= from) result.Add(_lines[i]);
            return result;
        }
    }

    bool IsCoveredLocked(double t)
    {
        foreach (var (a, b) in _covered)
        {
            if (b < t) continue;
            return a <= t;
        }
        return false;
    }

    void AddCoverageLocked(double from, double to)
    {
        from = Math.Max(0, from);
        if (!(to > from)) return;
        int i = 0;
        while (i < _covered.Count && _covered[i].B < from - MergeGap) i++;
        double a = from, b = to;
        while (i < _covered.Count && _covered[i].A <= b + MergeGap)
        {
            a = Math.Min(a, _covered[i].A);
            b = Math.Max(b, _covered[i].B);
            _covered.RemoveAt(i);
        }
        _covered.Insert(i, (a, b));
    }

    int UpperBoundLocked(double time)
    {
        int lo = 0, hi = _lines.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_lines[mid].Start <= time) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
