using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Earmark.Lyrics;

/// <summary>A chapter of the current book, in seconds. <see cref="Part"/> is its parent ("Book Three: Blood and Silver").</summary>
public sealed record Chapter(string Title, double Start, double End, string? Part = null);

/// <summary>A generated chapter recap (or threads to watch); <see cref="Source"/> says where it came from.</summary>
public sealed record Recap(string Chapter, double Start, string Summary, string? Source = null);

/// <summary>Finds Audible's chapter list in any JSON the web player downloads (chapter_info.chapters).</summary>
static class ChapterParser
{
    public static List<Chapter>? TryParse(string json)
    {
        if (!json.Contains("start_offset_ms", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var list = FindChapterArray(doc.RootElement);
            if (list == null) return null;
            var chapters = new List<Chapter>();
            Flatten(list.Value, chapters, null);
            chapters.Sort((a, b) => a.Start.CompareTo(b.Start));
            return chapters.Count > 0 ? chapters : null;
        }
        catch
        {
            return null;
        }
    }

    static JsonElement? FindChapterArray(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("chapters", out var arr) && arr.ValueKind == JsonValueKind.Array
                && arr.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("start_offset_ms", out _)))
                return arr;
            foreach (var p in e.EnumerateObject())
                if (FindChapterArray(p.Value) is { } found) return found;
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
                if (FindChapterArray(item) is { } found) return found;
        }
        return null;
    }

    // Leaf chapters; a parent ("Part One") only counts for any intro before its first sub-chapter.
    static void Flatten(JsonElement array, List<Chapter> into, string? part)
    {
        foreach (var c in array.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("start_offset_ms", out var startEl)) continue;
            double start = startEl.GetDouble() / 1000;
            double length = c.TryGetProperty("length_ms", out var lenEl) ? lenEl.GetDouble() / 1000 : 0;
            string title = c.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";

            if (c.TryGetProperty("chapters", out var children) && children.ValueKind == JsonValueKind.Array && children.GetArrayLength() > 0)
            {
                var firstChild = children.EnumerateArray().First();
                double childStart = firstChild.TryGetProperty("start_offset_ms", out var cs) ? cs.GetDouble() / 1000 : start;
                if (childStart - start > 30) into.Add(new Chapter(title, start, childStart, part));
                Flatten(children, into, string.IsNullOrWhiteSpace(title) ? part : title);
            }
            else if (length > 0)
            {
                into.Add(new Chapter(title, start, start + length, part));
            }
        }
    }
}

/// <summary>Recaps cached per book in %LOCALAPPDATA%\Earmark\recaps.</summary>
static class RecapStore
{
    static string Folder => Path.Combine(AppPaths.Root, "recaps");
    static string FileFor(string key) => Path.Combine(Folder, Regex.Replace(key, @"[^A-Za-z0-9_\-]", "_") + ".json");

    public static List<Recap> Load(string key)
    {
        try
        {
            var file = FileFor(key);
            return File.Exists(file) ? JsonSerializer.Deserialize<List<Recap>>(File.ReadAllText(file)) ?? new() : new();
        }
        catch
        {
            return new();
        }
    }

    public static void Save(string key, IEnumerable<Recap> recaps)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FileFor(key), JsonSerializer.Serialize(recaps.OrderBy(r => r.Start).ToList()));
        }
        catch { }
    }
}

/// <summary>Someone, somewhere or something in a book, as the listener first meets it (no spoilers).</summary>
/// <param name="Kind">character, place or term</param>
public sealed record GuideEntry(string Name, string Kind, string Brief, List<string>? Aka = null);

/// <summary>
/// What Earmark looks up once per book: names spelled right (also handed to the speech recognizer), places and made-up
/// words with a short spoiler-free note on each, and the pages online that summarize it chapter by chapter.
/// </summary>
public sealed record BookGuide(List<GuideEntry> Entries, List<string> Summaries, DateTime Made)
{
    /// <summary>Vocabulary for Whisper, so it spells this book's names right (it reads it as preceding text).</summary>
    public string? SpeechPrompt()
    {
        var names = Entries.Where(e => e.Kind != "term").Select(e => e.Name)
            .Concat(Entries.Where(e => e.Kind == "term").Select(e => e.Name)).Distinct().Take(60).ToList();
        if (names.Count == 0) return null;
        var text = string.Join(", ", names) + ".";
        return text.Length > 700 ? text[..700] : text;
    }
}

/// <summary>Book guides cached per book in %LOCALAPPDATA%\Earmark\recaps (next to its recaps).</summary>
static class GuideStore
{
    static string FileFor(string key) =>
        Path.Combine(AppPaths.Root, "recaps", Regex.Replace(key, @"[^A-Za-z0-9_\-]", "_") + "~guide.json");

    public static BookGuide? Load(string key)
    {
        try
        {
            var file = FileFor(key);
            return File.Exists(file) ? JsonSerializer.Deserialize<BookGuide>(File.ReadAllText(file)) : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(string key, BookGuide guide)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileFor(key))!);
            File.WriteAllText(FileFor(key), JsonSerializer.Serialize(guide));
        }
        catch { }
    }
}

/// <summary>Where a chapter sits in its book, for Claude to look it up.</summary>
public sealed record ChapterInfo(string? Book, string? Author, string? Part, string Title, string? Previous, string? Next);

/// <summary>What Claude wrote after researching on the web, and the sites it read.</summary>
public sealed record WebAnswer(string Text, IReadOnlyList<string> Sources);

/// <summary>
/// How Earmark reaches an AI: an AI app installed on this PC (Claude Code or Codex), signed in to your own account, so
/// it runs on your plan with no extra charges (and counts toward that plan's usage limits).
/// </summary>
/// <param name="Model">Claude Code's model (Codex uses your plan's default).</param>
public sealed record AiBackend(AiKind Kind, string CliPath, string Model)
{
    public string Name => AiApps.For(Kind).Name;
}

/// <summary>The AI app said its plan's usage limit is reached: try again later.</summary>
public sealed class AiLimitException(string message) : InvalidOperationException(message);

/// <summary>
/// Asks Claude (through Claude Code) for recaps, threads to watch and the book guide, researched on the web (Claude
/// Code's web search and web fetch); the transcript recap is the fallback when the web has nothing on a chapter.
/// </summary>
static class ClaudeRecaps
{
    const int MaxTranscriptChars = 120_000;

    const string WebRecapInstructions =
        "You write short recaps of audiobook chapters for a listener who has just finished the chapter. " +
        "Research it: use web search, and web fetch to read promising pages, to find summaries of this exact chapter " +
        "(chapter-by-chapter summary sites, study guides, fan wikis, reader discussions). Write the recap yourself, in your own words, from what you find.\n\n" +
        "Spoiler rules matter more than completeness. Cover only this chapter and what came before it. Never mention anything that " +
        "happens later in the book: no later events, deaths, reveals or twists, and no identity the book is still keeping secret at this point. " +
        "Summary pages and wikis often discuss later chapters or the whole plot: ignore all of that. When unsure whether something belongs to this chapter, leave it out.\n\n" +
        "Chapter numbers often restart in each part of a book, so match the part and the chapter title, not just the number.\n\n" +
        "If you can't find a summary of this specific chapter that you trust, reply with exactly NOT_FOUND and nothing else. Don't write a recap from memory or guesswork.\n\n" +
        "Format: plain text, no markdown, no links. 3 to 5 sentences of prose. If the chapter brings in several names, add a last line starting " +
        "\"Who's who:\" with short \"Name (who they are)\" entries separated by semicolons, only for characters the listener has met by the end of this chapter. " +
        "Don't quote more than a few words from any source.";

    const string BatchInstructions =
        "You write short recaps of audiobook chapters for a listener who has already heard every chapter listed. " +
        "Research them: use web search, and web fetch to read promising pages (chapter-by-chapter summary sites, study guides, fan wikis, " +
        "reader discussions). A page that summarizes several of these chapters at once saves time: prefer those. Write each recap yourself, " +
        "in your own words, from what you find.\n\n" +
        "Spoiler rules matter more than completeness. Never mention anything that happens after the last chapter listed: no later events, " +
        "deaths, reveals or twists, and no identity the book is still keeping secret at that point. Summary pages and wikis often discuss " +
        "the whole plot: ignore everything past the last chapter listed. Each recap covers only its own chapter.\n\n" +
        "Chapter numbers often restart in each part of a book, so match the part and the chapter title, not just the number.\n\n" +
        "If you can't find a summary of a chapter that you trust, write exactly NOT_FOUND for that chapter and nothing else for it. " +
        "Don't write a recap from memory or guesswork.\n\n" +
        "Format: plain text, no markdown, no links. For each chapter, a line with just its number in double square brackets, like [[1]], " +
        "then 3 to 5 sentences of prose. If a chapter brings in several names, add a line starting \"Who's who:\" with short " +
        "\"Name (who they are)\" entries separated by semicolons. Then a line starting \"Look for:\" with 2 or 3 short things, separated " +
        "by semicolons, for a listener about to START that chapter to keep an ear out for: which storyline or setting it belongs to, " +
        "characters already met, open questions from earlier chapters. The Look for line must not reveal anything that happens in that " +
        "chapter or later, and must not name characters the chapter introduces. Use the spellings given for names. " +
        "Don't quote more than a few words from any source.";

    const string StoryInstructions =
        "You catch up an audiobook listener on the story so far, before they carry on listening. " +
        "Research it: use web search, and web fetch to read promising pages (chapter-by-chapter summaries, study guides, fan wikis, " +
        "reader discussions), then write the recap yourself, in your own words.\n\n" +
        "Cover the book from its beginning to the end of the chapter named as the last one heard, and nothing after it: no later events, " +
        "deaths, reveals or twists, and no identity the book is still keeping secret at that point. Summary pages and wikis often discuss " +
        "the whole plot: ignore everything past that chapter. When unsure whether something happens before that point, leave it out.\n\n" +
        "Chapter numbers often restart in each part of a book, so match the part and the chapter title, not just the number.\n\n" +
        "If you can't find summaries of this book that you trust, reply with exactly NOT_FOUND and nothing else.\n\n" +
        "Format: plain text, no markdown, no links. Two or three short paragraphs in story order, 120 to 220 words in all. Then a last line " +
        "starting \"Who's who:\" with short \"Name (who they are)\" entries separated by semicolons, for the main characters met so far. " +
        "Don't quote more than a few words from any source.";

    const string ThreadsInstructions =
        "You help an audiobook listener pay attention to the chapter they're about to start, without spoiling anything. " +
        "Write 2 to 4 short lines, each starting with \"• \", under 70 words in total, saying what to keep an ear out for.\n\n" +
        "Allowed: which storyline, timeline or setting the chapter belongs to; characters the listener has already met and how to tell them apart; " +
        "open questions and threads raised in earlier chapters that are worth keeping in mind.\n" +
        "Not allowed: anything that happens in the upcoming chapter or later, new characters, reveals, outcomes, deaths, twists, or hints at any of these. " +
        "When unsure whether something is a spoiler, leave it out.\n\n" +
        "You may use web search to learn which storyline or setting the upcoming chapter belongs to, and to fill in earlier chapters if no recaps are given, " +
        "but the rules above still apply to everything you write. Plain text, no markdown, no links.";

    const string TranscriptInstructions =
        "You write short recaps of audiobook chapters for someone who just listened to them. " +
        "You get a machine transcript of the narration. It may contain transcription mistakes, especially in names: " +
        "use the most plausible spelling and stay consistent with the earlier recaps when they're provided. " +
        "Write 3 to 5 sentences of plain prose covering what happened, who was involved, and anything important revealed. " +
        "Cover only what is in this transcript: don't add events from later in the book or from outside knowledge. " +
        "No headings, no bullet points, and no quotes longer than a few words.";

    /// <summary>Researches the chapter online and writes a recap; null when nothing trustworthy turned up.</summary>
    public static async Task<WebAnswer?> WebRecapAsync(AiBackend backend, ChapterInfo chapter,
        IReadOnlyList<Recap> earlier, CancellationToken token)
    {
        var prompt = new StringBuilder();
        AppendBook(prompt, chapter);
        prompt.Append("Chapter just finished: ").Append(chapter.Title).Append('\n');
        if (chapter.Previous != null) prompt.Append("The chapter before it: ").Append(chapter.Previous).Append('\n');
        if (chapter.Next != null) prompt.Append("The chapter after it (orientation only): ").Append(chapter.Next).Append('\n');
        AppendEarlier(prompt, earlier, "Recaps of the chapters just before it (keep names consistent with them)");

        var answer = await RunWithWebAsync(backend, WebRecapInstructions, prompt.ToString(), 1500, token);
        return answer.Text.Length < 40 || answer.Text.Contains("NOT_FOUND", StringComparison.Ordinal) ? null : answer;
    }

    /// <summary>
    /// Recaps of several chapters (in book order, all already heard) researched together, which is much quicker than one at a
    /// time since summary pages usually cover several chapters. Returns one entry per chapter: its recap, or null if not found.
    /// </summary>
    public static async Task<(List<string?> Recaps, List<string?> LookFor, IReadOnlyList<string> Sources)> WebRecapsAsync(
        AiBackend backend, IReadOnlyList<ChapterInfo> chapters, IReadOnlyList<Recap> earlier, BookGuide? guide, CancellationToken token)
    {
        var prompt = new StringBuilder();
        AppendBook(prompt, chapters[0]);
        AppendGuide(prompt, guide);
        prompt.Append("\nChapters to recap, in book order:\n");
        for (int i = 0; i < chapters.Count; i++)
        {
            prompt.Append("[[").Append(i + 1).Append("]] ");
            if (!string.IsNullOrWhiteSpace(chapters[i].Part)) prompt.Append(chapters[i].Part).Append(" · ");
            prompt.Append(chapters[i].Title).Append('\n');
        }
        AppendEarlier(prompt, earlier, "Recaps of the chapters just before these (keep names consistent with them)");

        var answer = await RunWithWebAsync(backend, BatchInstructions, prompt.ToString(), 800 * chapters.Count + 800, token);
        var (recaps, lookFor) = ParseBatch(answer.Text, chapters.Count);
        return (recaps, lookFor, answer.Sources);
    }

    /// <summary>"[[1]] recap… Who's who: … Look for: a; b" per chapter → recaps and look-for notes (null where not found).</summary>
    internal static (List<string?> Recaps, List<string?> LookFor) ParseBatch(string text0, int count)
    {
        var recaps = new List<string?>(new string?[count]);
        var lookFor = new List<string?>(new string?[count]);
        var parts = Regex.Split(text0, @"^\s*\[\[(\d+)\]\][ \t]*", RegexOptions.Multiline);
        for (int i = 1; i + 1 < parts.Length; i += 2)
        {
            if (!int.TryParse(parts[i], out int n) || n < 1 || n > count) continue;
            var text = parts[i + 1].Trim();
            if (text.Contains("NOT_FOUND", StringComparison.Ordinal)) continue;
            var look = Regex.Match(text, @"(?im)^\s*look for\s*:\s*(.+)$");
            if (look.Success)
            {
                var items = look.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (items.Length > 0) lookFor[n - 1] = string.Join("\n", items.Select(t => "• " + t.TrimEnd('.') + "."));
                text = text.Remove(look.Index, look.Length).Trim();
            }
            if (text.Length >= 40) recaps[n - 1] = text;
        }
        return (recaps, lookFor);
    }

    const string GuideInstructions =
        "You prepare a listener's guide to an audiobook. Research it with web search, and web fetch to read promising pages " +
        "(fan wikis, character lists, study guides, chapter-by-chapter summary sites).\n\n" +
        "Reply with JSON only, no prose and no code fences, in this shape:\n" +
        "{\"characters\":[{\"name\":\"Full name, spelled as in the book\",\"aka\":[\"other names or short forms the book uses, like a first name alone\"],\"brief\":\"who they are when first met\"}]," +
        "\"places\":[{\"name\":\"...\",\"brief\":\"...\"}],\"terms\":[{\"name\":\"a made-up word, title or order used in the book\",\"brief\":\"...\"}]," +
        "\"summaries\":[\"full URLs of pages that summarize this book chapter by chapter\"]}\n\n" +
        "Briefs are under 12 words and describe each one as the reader first meets it: never later events, deaths, betrayals, " +
        "secret identities, reveals or twists. Leave out any character whose very existence is a surprise. " +
        "Up to 40 characters, 25 places and 20 terms: the ones that matter most. Exact spellings matter most of all. " +
        "Up to 6 summary URLs, best first. If you can't find this book, reply with {}.";

    /// <summary>The once-per-book guide; null if nothing useful turned up.</summary>
    public static async Task<BookGuide?> BookGuideAsync(AiBackend backend, ChapterInfo book, CancellationToken token)
    {
        var prompt = new StringBuilder();
        AppendBook(prompt, book);
        var answer = await RunWithWebAsync(backend, GuideInstructions, prompt.ToString(), 6000, token);
        return ParseGuide(answer.Text);
    }

    internal static BookGuide? ParseGuide(string text)
    {
        int a = text.IndexOf('{'), b = text.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        try
        {
            using var doc = JsonDocument.Parse(text[a..(b + 1)]);
            var root = doc.RootElement;
            var entries = new List<GuideEntry>();
            void Read(string property, string kind)
            {
                if (!root.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array) return;
                foreach (var item in list.EnumerateArray())
                {
                    string? name = item.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
                    if (string.IsNullOrEmpty(name) || name.Length > 60) continue;
                    string brief = item.TryGetProperty("brief", out var d) ? d.GetString()?.Trim() ?? "" : "";
                    var aka = item.TryGetProperty("aka", out var k) && k.ValueKind == JsonValueKind.Array
                        ? k.EnumerateArray().Select(x => x.GetString()?.Trim()).OfType<string>().Where(x => x.Length is > 1 and <= 40).ToList()
                        : null;
                    entries.Add(new GuideEntry(name, kind, brief, aka));
                }
            }
            Read("characters", "character");
            Read("places", "place");
            Read("terms", "term");
            var summaries = root.TryGetProperty("summaries", out var s) && s.ValueKind == JsonValueKind.Array
                ? s.EnumerateArray().Select(x => x.GetString()).OfType<string>().Where(u => u.StartsWith("http", StringComparison.OrdinalIgnoreCase)).Take(6).ToList()
                : new List<string>();
            return entries.Count == 0 && summaries.Count == 0 ? null : new BookGuide(entries, summaries, DateTime.UtcNow);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static void AppendGuide(StringBuilder prompt, BookGuide? guide)
    {
        if (guide == null) return;
        var names = guide.Entries.Select(e => e.Name).Take(70).ToList();
        if (names.Count > 0) prompt.Append("Spellings to use: ").Append(string.Join(", ", names)).Append('\n');
        if (guide.Summaries.Count > 0)
            prompt.Append("Pages known to summarize this book chapter by chapter (start with these): ")
                .Append(string.Join(" ", guide.Summaries)).Append('\n');
    }

    /// <summary>The whole story up to the end of <paramref name="lastHeard"/>, researched online; null when nothing trustworthy turned up.</summary>
    public static async Task<WebAnswer?> StorySoFarAsync(AiBackend backend, ChapterInfo current, string lastHeard,
        IReadOnlyList<Recap> earlier, CancellationToken token)
    {
        var prompt = new StringBuilder();
        AppendBook(prompt, current);
        prompt.Append("Last chapter heard: ").Append(lastHeard).Append('\n');
        prompt.Append("The listener carries on with: ").Append(current.Title).Append(" (don't cover it)\n");
        AppendEarlier(prompt, earlier, "Recaps of the most recent chapters heard (keep names consistent with them)");
        var answer = await RunWithWebAsync(backend, StoryInstructions, prompt.ToString(), 1500, token);
        return answer.Text.Length < 60 || answer.Text.Contains("NOT_FOUND", StringComparison.Ordinal) ? null : answer;
    }

    /// <summary>Spoiler-free things to listen for in the chapter you're starting.</summary>
    public static async Task<WebAnswer> ThreadsAsync(AiBackend backend, ChapterInfo upcoming,
        IReadOnlyList<Recap> earlier, CancellationToken token)
    {
        var prompt = new StringBuilder();
        AppendBook(prompt, upcoming);
        prompt.Append("Chapter about to start: ").Append(upcoming.Title).Append('\n');
        if (upcoming.Previous != null) prompt.Append("Chapter just finished: ").Append(upcoming.Previous).Append('\n');
        AppendEarlier(prompt, earlier, "What the listener has heard so far (recaps of earlier chapters)");
        return await RunWithWebAsync(backend, ThreadsInstructions, prompt.ToString(), 900, token);
    }

    /// <summary>Recap from the Lyrics transcript of what you heard (the fallback, and "Recap so far").</summary>
    const string StoryFromRecapsInstructions =
        "You catch up an audiobook listener on the story so far, from recaps of each chapter they've heard (given in order). " +
        "Use only what the recaps say: add nothing from elsewhere, and nothing that happens later.\n\n" +
        "Format: plain text, no markdown, no links. Two or three short paragraphs in story order, 120 to 220 words in all. Then a last line " +
        "starting \"Who's who:\" with short \"Name (who they are)\" entries separated by semicolons, for the main characters met so far.";

    const string StoryUpdateInstructions =
        "You keep an audiobook listener's \"story so far\" up to date. You get the story so far and a recap of the chapter they " +
        "just finished. Rewrite the story so far so it also covers that chapter. Use only what you're given: add nothing from elsewhere, " +
        "and nothing that happens later. Keep the most important threads; trim older detail to make room.\n\n" +
        "Format: plain text, no markdown, no links. Two or three short paragraphs in story order, 120 to 240 words in all. Then a last line " +
        "starting \"Who's who:\" with short \"Name (who they are)\" entries separated by semicolons, for the main characters met so far.";

    /// <summary>The story so far, moved on by one chapter: quick and small (the old story plus one recap).</summary>
    public static async Task<string> UpdateStoryAsync(AiBackend backend, string? book, string? author, string story, Recap finished,
        CancellationToken token)
    {
        var prompt = new StringBuilder();
        prompt.Append("Book: ").Append(book ?? "(unknown)");
        if (!string.IsNullOrWhiteSpace(author)) prompt.Append(" by ").Append(author);
        prompt.Append("\n\nThe story so far:\n").Append(story).Append("\n\nThe chapter just finished, ").Append(finished.Chapter)
            .Append(":\n").Append(finished.Summary).Append('\n');

        return (await RunCliAsync(backend, StoryUpdateInstructions, prompt.ToString(), web: false, token)).Text;
    }

    /// <summary>The story so far written from the chapter recaps already saved: quick, since nothing is looked up.</summary>
    public static async Task<string> StoryFromRecapsAsync(AiBackend backend, string? book, string? author,
        IReadOnlyList<Recap> recaps, CancellationToken token)
    {
        var prompt = new StringBuilder();
        prompt.Append("Book: ").Append(book ?? "(unknown)");
        if (!string.IsNullOrWhiteSpace(author)) prompt.Append(" by ").Append(author);
        prompt.Append('\n');
        AppendEarlier(prompt, recaps, "Chapter recaps, in order");

        return (await RunCliAsync(backend, StoryFromRecapsInstructions, prompt.ToString(), web: false, token)).Text;
    }

    public static async Task<string> SummarizeAsync(AiBackend backend, string? book, string? author,
        string chapter, string transcript, bool partial, IReadOnlyList<Recap> earlier, CancellationToken token, BookGuide? guide = null)
    {
        if (transcript.Length > MaxTranscriptChars) transcript = transcript[^MaxTranscriptChars..];

        var prompt = new StringBuilder();
        prompt.Append("Book: ").Append(book ?? "(unknown)");
        if (!string.IsNullOrWhiteSpace(author)) prompt.Append(" by ").Append(author);
        prompt.Append("\nChapter: ").Append(chapter).Append('\n');
        if (guide != null && guide.Entries.Count > 0)
        {
            // The book's names, spelled right, with who/what each is: the transcript often mishears them.
            prompt.Append("Names in this book (correct spellings; for context only):\n");
            foreach (var e in guide.Entries.Take(60))
                prompt.Append("- ").Append(e.Name).Append(e.Brief.Length > 0 ? ": " + e.Brief : "").Append('\n');
        }
        if (partial) prompt.Append("This is only the part of the chapter heard so far.\n");
        AppendEarlier(prompt, earlier, "Earlier recaps, for context only");
        prompt.Append("\nTranscript:\n").Append(transcript);

        return (await RunCliAsync(backend, TranscriptInstructions, prompt.ToString(), web: false, token)).Text;
    }

    static void AppendBook(StringBuilder prompt, ChapterInfo chapter)
    {
        prompt.Append("Book: ").Append(chapter.Book ?? "(unknown)");
        if (!string.IsNullOrWhiteSpace(chapter.Author)) prompt.Append(" by ").Append(chapter.Author);
        prompt.Append('\n');
        if (!string.IsNullOrWhiteSpace(chapter.Part)) prompt.Append("Part: ").Append(chapter.Part).Append('\n');
    }

    static void AppendEarlier(StringBuilder prompt, IReadOnlyList<Recap> earlier, string heading)
    {
        if (earlier.Count == 0) return;
        prompt.Append('\n').Append(heading).Append(":\n");
        foreach (var r in earlier) prompt.Append("- ").Append(r.Chapter).Append(": ").Append(r.Summary).Append('\n');
    }

    /// <summary>A small question to check an AI app works (the test remote's "ai test").</summary>
    public static Task<WebAnswer> TestAsync(AiBackend backend, bool web, CancellationToken token) =>
        RunCliAsync(backend, "You answer briefly.",
            web ? "Search the web: who wrote the novel \"Empire of the Vampire\"? Reply with just the author's name."
                : "Reply with exactly: OK", web, token);

    /// <summary>One Claude Code run with web search and web fetch.</summary>
    static Task<WebAnswer> RunWithWebAsync(AiBackend backend, string system, string prompt, int maxTokens, CancellationToken token) =>
        RunCliAsync(backend, system, prompt, web: true, token);

    static string Clean(string text)
    {
        text = text.Replace("**", "").Replace("__", "");
        text = Regex.Replace(text, @"^\s*#+\s*", "", RegexOptions.Multiline);
        return text.Trim();
    }

    // ───────────────────────── Claude Code (your Claude plan) ─────────────────────────

    static string CliWorkFolder => Path.Combine(AppPaths.Root, "claude");

    const string CliSourcesNote =
        "\n\nAfter your answer, if you used any websites, add one last line: \"Sources: \" followed by the site domains, comma-separated.";

    /// <summary>Claude Code inside WSL, if that's where it's installed: "wsl:/path/to/claude" (null if not).</summary>
    internal static async Task<string?> FindInWslAsync()
    {
        string wsl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
        if (!File.Exists(wsl)) return null;
        try
        {
            var psi = new ProcessStartInfo(wsl)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-e", "sh", "-lc", "command -v claude" }) psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process == null) return null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var path = output.Trim().Split('\n').LastOrDefault()?.Trim();
            return process.ExitCode == 0 && path != null && path.StartsWith('/') ? "wsl:" + path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>C:\Users\x\file.txt → /mnt/c/Users/x/file.txt (WSL's default drive mounts).</summary>
    static string ToWslPath(string windowsPath) =>
        Regex.Replace(windowsPath, @"^([A-Za-z]):\\", m => "/mnt/" + m.Groups[1].Value.ToLowerInvariant() + "/").Replace('\\', '/');

    /// <summary>
    /// One non-interactive Claude Code run (<c>claude -p</c>) on your Claude plan's sign-in. Only web search and web
    /// fetch are available to it (or nothing, for transcript recaps); no files, shell or MCP servers.
    /// </summary>
    static Task<WebAnswer> RunCliAsync(AiBackend backend, string system, string prompt, bool web, CancellationToken token) =>
        backend.Kind == AiKind.Codex
            ? RunCodexAsync(backend, system, prompt, web, token)
            : RunClaudeAsync(backend, system, prompt, web, token);

    static async Task<WebAnswer> RunClaudeAsync(AiBackend backend, string system, string prompt, bool web, CancellationToken token)
    {
        Directory.CreateDirectory(CliWorkFolder);
        string systemFile = Path.Combine(CliWorkFolder, $"system-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(systemFile, web ? system + CliSourcesNote : system, token);
        try
        {
            string cli = backend.CliPath;
            bool inWsl = cli.StartsWith("wsl:", StringComparison.Ordinal);
            bool script = !inWsl && cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo(inWsl ? "wsl.exe" : script ? "cmd.exe" : cli)
            {
                WorkingDirectory = CliWorkFolder,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            var args = new List<string>
            {
                "-p", "--output-format", "json",
                "--model", CliModel(backend.Model),
                "--system-prompt-file", inWsl ? ToWslPath(systemFile) : systemFile,
                "--tools=" + (web ? "WebSearch,WebFetch" : ""),
                "--disallowedTools", "mcp__*",
                "--strict-mcp-config",
                "--permission-mode", "dontAsk",
                "--no-session-persistence",
                "--max-turns", "16",
            };
            if (web) args.AddRange(new[] { "--allowedTools", "WebSearch,WebFetch" });
            if (inWsl) // Claude Code inside WSL, through a login shell so its PATH and sign-in are found
                foreach (var arg in new[] { "-e", "sh", "-lc", "exec \"$0\" \"$@\"", cli[4..] }.Concat(args)) psi.ArgumentList.Add(arg);
            else if (script) // npm's claude.cmd: cmd.exe needs the whole command line wrapped in one more pair of quotes
                psi.Arguments = "/d /s /c \"" + string.Join(" ", new[] { cli }.Concat(args).Select(QuoteForCmd)) + "\"";
            else
                foreach (var arg in args) psi.ArgumentList.Add(arg);
            psi.Environment.Remove("ANTHROPIC_API_KEY"); // always your plan's sign-in, never API billing

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start Claude Code.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.StandardInput.WriteAsync(prompt);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                return ParseCliResult(await stdout, await stderr);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                if (token.IsCancellationRequested) throw;
                throw new InvalidOperationException("Claude Code took too long.");
            }
        }
        finally
        {
            try { File.Delete(systemFile); } catch { }
        }
    }

    static string QuoteForCmd(string arg) =>
        arg.Length == 0 || arg.IndexOfAny(new[] { ' ', '\t', ',', ';', '&', '|', '<', '>', '^', '(', ')' }) >= 0
            ? "\"" + arg + "\""
            : arg;

    static string CliModel(string model) =>
        model.Contains("haiku", StringComparison.OrdinalIgnoreCase) ? "haiku"
        : model.Contains("sonnet", StringComparison.OrdinalIgnoreCase) ? "sonnet"
        : model.Contains("opus", StringComparison.OrdinalIgnoreCase) ? "opus"
        : model;

    internal static WebAnswer ParseCliResult(string stdout, string stderr)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(stdout); }
        catch (JsonException)
        {
            var detail = (stdout + " " + stderr).Trim();
            if (IsLimit(detail)) throw new AiLimitException("Claude Code: your Claude plan's usage limit is reached for now.");
            throw new InvalidOperationException("Claude Code failed: " + (detail.Length > 300 ? detail[..300] : detail));
        }
        using (doc)
        {
            var root = doc.RootElement;
            string result = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
            if (root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True)
            {
                if (Regex.IsMatch(result, "login|log in|api key|auth", RegexOptions.IgnoreCase))
                    throw new InvalidOperationException("Claude Code isn't signed in. Run \"claude\" in a terminal once and sign in with your Claude account.");
                if (IsLimit(result)) throw new AiLimitException("Claude Code: your Claude plan's usage limit is reached for now.");
                throw new InvalidOperationException("Claude Code: " + (result.Length > 0 ? result : "the run failed"));
            }

            return ParseAnswer(result);
        }
    }

    /// <summary>The answer, with its trailing "Sources:" line taken off as a list of sites.</summary>
    internal static WebAnswer ParseAnswer(string result)
    {
        var sources = new List<string>();
        var match = Regex.Match(result, @"(?im)^\s*sources?\s*:\s*(.+?)\s*$(?![\s\S]*^\s*sources?\s*:)");
        if (match.Success)
        {
            foreach (var part in match.Groups[1].Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var host = Regex.Replace(Regex.Replace(part, @"^https?://|/.*$", "", RegexOptions.IgnoreCase), @"^www\.", "", RegexOptions.IgnoreCase);
                if (host.Contains('.') && !sources.Contains(host, StringComparer.OrdinalIgnoreCase)) sources.Add(host);
            }
            result = result.Remove(match.Index, match.Length);
        }
        return new WebAnswer(Clean(result), sources.Take(3).ToList());
    }

    /// <summary>Did an AI app's error say its plan's usage limit is reached?</summary>
    internal static bool IsLimit(string text) =>
        Regex.IsMatch(text, @"usage limit|rate.?limit|limit reached|hit your limit|quota|too many requests|\b429\b", RegexOptions.IgnoreCase);

    /// <summary>
    /// One non-interactive Codex run (<c>codex exec</c>) on your ChatGPT sign-in: live web search when asked, a
    /// read-only sandbox in an empty folder, nothing saved. The instructions and prompt go in on stdin (never on the
    /// command line), and the answer comes back in a file.
    /// </summary>
    static async Task<WebAnswer> RunCodexAsync(AiBackend backend, string system, string prompt, bool web, CancellationToken token)
    {
        string work = Path.Combine(AppPaths.Root, "codex");
        Directory.CreateDirectory(work);
        string answerFile = Path.Combine(work, $"answer-{Guid.NewGuid():N}.txt");
        try
        {
            string cli = backend.CliPath;
            bool script = cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo(script ? "cmd.exe" : cli)
            {
                WorkingDirectory = work,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            var args = new List<string> { "-a", "never" };
            if (web) args.Add("--search");
            args.AddRange(new[]
            {
                "exec", "--skip-git-repo-check", "--sandbox", "read-only", "--ephemeral", "--color", "never",
                "-C", work, "-o", answerFile, "-",
            });
            if (script) // npm's codex.cmd: cmd.exe needs the whole command line wrapped in one more pair of quotes
                psi.Arguments = "/d /s /c \"" + string.Join(" ", new[] { cli }.Concat(args).Select(QuoteForCmd)) + "\"";
            else
                foreach (var arg in args) psi.ArgumentList.Add(arg);
            // Always your ChatGPT sign-in, never API billing.
            psi.Environment.Remove("OPENAI_API_KEY");
            psi.Environment.Remove("CODEX_API_KEY");

            string input = "You are helping an audiobook app, not writing code. Don't run commands or touch files: " +
                           "just research (when asked) and reply with the answer itself.\n\n" +
                           (web ? system + CliSourcesNote : system) + "\n\n---\n\n" + prompt;

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start Codex.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(6));
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                string answer = File.Exists(answerFile) ? (await File.ReadAllTextAsync(answerFile, token)).Trim() : "";
                return CodexResult(process.ExitCode, answer, await stdout, await stderr);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                if (token.IsCancellationRequested) throw;
                throw new InvalidOperationException("Codex took too long.");
            }
        }
        finally
        {
            try { File.Delete(answerFile); } catch { }
        }
    }

    /// <summary>A Codex run's outcome: its answer, or what went wrong in words you can act on.</summary>
    internal static WebAnswer CodexResult(int exitCode, string answer, string stdout, string stderr)
    {
        if (exitCode == 0 && answer.Length > 0) return ParseAnswer(answer);
        string detail = (stderr + " " + stdout).Trim();
        if (Regex.IsMatch(detail, @"not logged in|codex login|unauthori[sz]ed|\b401\b|sign in", RegexOptions.IgnoreCase))
            throw new InvalidOperationException("Codex isn't signed in. Run \"codex login\" in a terminal once and sign in with your ChatGPT account.");
        if (IsLimit(detail))
            throw new AiLimitException("Codex: your ChatGPT plan's usage limit is reached for now.");
        string tail = detail.Length > 300 ? detail[^300..] : detail;
        throw new InvalidOperationException("Codex failed: " + (tail.Length > 0 ? tail : $"exit code {exitCode}, no answer"));
    }
}
