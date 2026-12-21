using System.IO;
using System.Text.Json;

namespace Earmark;

/// <summary>A book you've played in Earmark (for Recently Played).</summary>
public sealed class RecentBook
{
    public string Asin { get; set; } = "";
    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? Cover { get; set; }
    public string? Url { get; set; }
    public DateTime LastPlayed { get; set; }
    public double Position { get; set; }
    public double Duration { get; set; }
}

/// <summary>
/// %LOCALAPPDATA%\Earmark\recent.json: the books you've played in Earmark, most recent first. Audible's website
/// can't sort your library by last played, so Earmark keeps its own list.
/// </summary>
sealed class RecentBooks
{
    const int Max = 60;
    static string FilePath => Path.Combine(AppPaths.Root, "recent.json");
    static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    readonly List<RecentBook> _books;
    string? _saved;

    RecentBooks(List<RecentBook> books) => _books = books;

    public IReadOnlyList<RecentBook> Books => _books;

    public static RecentBooks Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<List<RecentBook>>(File.ReadAllText(FilePath)) is { } list)
                return new RecentBooks(list.Where(b => b.Asin.Length > 0).OrderByDescending(b => b.LastPlayed).ToList());
        }
        catch { /* unreadable: start a new list */ }
        return new RecentBooks(new List<RecentBook>());
    }

    public RecentBook Get(string asin)
    {
        var book = _books.FirstOrDefault(b => b.Asin == asin);
        if (book == null)
        {
            book = new RecentBook { Asin = asin };
            _books.Insert(0, book);
            if (_books.Count > Max) _books.RemoveAt(_books.Count - 1);
        }
        return book;
    }

    /// <summary>Marks a book as just played (it moves to the top).</summary>
    public void Touch(RecentBook book)
    {
        book.LastPlayed = DateTime.Now;
        _books.Remove(book);
        _books.Insert(0, book);
    }

    public void Remove(string asin) => _books.RemoveAll(b => b.Asin == asin);

    public void SaveIfChanged()
    {
        try
        {
            string json = JsonSerializer.Serialize(_books, WriteOptions);
            if (json == _saved) return;
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(FilePath, json);
            _saved = json;
        }
        catch { }
    }
}
