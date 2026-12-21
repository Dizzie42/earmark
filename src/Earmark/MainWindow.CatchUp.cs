using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Earmark.Lyrics;

namespace Earmark;

/// <summary>
/// The catch-up strip on Now Playing, between the player and the lyrics: what to look for in the chapter you're in, the
/// last chapter's recap, and the story so far, as tabs. It starts folded up (just the tabs, none picked): a tab opens it,
/// and clicking the open tab folds it up again. All three come from what the book catalog has saved, so they're there
/// without waiting. The story so far is kept up to date as you go: each new chapter moves it on by one recap (a small,
/// quick AI run, no web), and it's saved per chapter.
/// </summary>
public partial class MainWindow
{
    string? _catchUpTab;          // the open tab: look, last or story (none: folded up)
    double? _catchUpChapter;      // the chapter the strip was last showing
    string? _catchUpShown;
    readonly List<Recap> _stories = new(); // the story so far, saved at the start of each chapter (Start = that chapter)
    bool _storyRunning;
    readonly HashSet<double> _storyWebTried = new();

    Recap? FindStory(Chapter chapter) => _stories.FirstOrDefault(s => Math.Abs(s.Start - chapter.Start) < 0.5);

    void StoreStory(Recap story)
    {
        _stories.RemoveAll(s => Math.Abs(s.Start - story.Start) < 0.5);
        _stories.Add(story);
        if (_recapBookKey != null) RecapStore.Save(_recapBookKey + "~story", _stories);
    }

    void CatchUpTab_Click(object sender, RoutedEventArgs e)
    {
        var tab = (sender as FrameworkElement)?.Tag as string;
        _catchUpTab = tab == _catchUpTab ? null : tab; // the open tab again: fold it up
        UpdateCatchUp();
    }

    void UpdateCatchUp()
    {
        bool show = _player != null && _settings.ShowLyrics && _settings.RecapsEnabled && Backend != null && _chapters != null;
        var visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (CatchUpCard.Visibility != visibility)
        {
            CatchUpCard.Visibility = visibility;
            bool tucked = _settings.PlayerCollapsed;
            LyricsCard.Margin = new Thickness(SideMargin, tucked && !show ? 22 : 2, SideMargin, 26);
        }
        if (!show) return;

        int i = ChapterIndexAt(DisplayTime);
        var current = i >= 0 ? _chapters![i] : null;
        if (current != null) _catchUpChapter = current.Start;
        bool open = _catchUpTab != null;
        CatchUpBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        StyleFilter(CatchUpLookBtn, open && _catchUpTab == "look");
        StyleFilter(CatchUpLastBtn, open && _catchUpTab == "last");
        StyleFilter(CatchUpStoryBtn, open && _catchUpTab == "story");
        if (current != null && i > 0) _ = EnsureStoryAsync(); // (kept ready, whichever tab is showing)
        if (!open || current == null) return;

        var last = i > 0 ? StoryChapterFrom(i - 1, -1) : null;
        string heading, text = "";
        string? working = null;
        switch (_catchUpTab)
        {
            case "last":
            {
                heading = last == null ? "LAST CHAPTER" : "LAST CHAPTER · " + ChapterName(last).ToUpperInvariant();
                var recap = last == null ? null : FindRecap(last);
                if (last == null) text = "This is the start of the book: nothing before it yet.";
                else if (recap != null) text = recap.Summary;
                else if (RecapWorking(last)) working = "Writing it…";
                else text = _webMissed.Contains(last.Start)
                    ? "Nobody seems to have summarized that chapter online, and there isn't a transcript of it to work from."
                    : "No recap of it yet.";
                break;
            }
            case "story":
            {
                heading = last == null ? "THE STORY SO FAR" : "THE STORY SO FAR · THROUGH " + ChapterName(last).ToUpperInvariant();
                var story = FindStory(current);
                if (last == null) text = "This is the start of the book: nothing to catch up on yet.";
                else if (story != null) text = story.Summary;
                else if (_storyRunning) working = "Writing it… (a few seconds)";
                else
                {
                    var earlier = _chapters!.Take(i).Where(IsStoryChapter).ToList();
                    int ready = earlier.Count(c => FindRecap(c) != null);
                    working = $"Waiting for the earlier chapters' recaps ({ready} of {earlier.Count} ready)…";
                    // Jumped into a book: rather than wait for every recap, look the story up online (once).
                    if (!_storyWebTried.Contains(current.Start)) _ = StoryFromWebAsync(current, last);
                }
                break;
            }
            default:
            {
                heading = "WHAT TO LOOK FOR · " + ChapterName(current).ToUpperInvariant();
                var threads = FindThreads(current);
                if (!_settings.ThreadsEnabled) text = "Threads to watch are turned off (in Recaps' settings).";
                else if (threads != null) text = threads.Summary;
                else if (_recapsInFlight.Contains(current.Start) || _threadsInFlight.Contains(current.Start) || (CatalogBusy && CatalogWants(current)))
                    working = "Getting it ready…";
                else
                {
                    working = "Getting it ready…";
                    _ = GenerateThreadsAsync(current); // (nothing saved for this chapter: look it up now)
                }
                break;
            }
        }

        string key = string.Join("\u0001", _catchUpTab, heading, text, working, _recapTermsVersion);
        if (key == _catchUpShown) return;
        _catchUpShown = key;
        CatchUpHeading.Text = heading;
        CatchUpWorking.Visibility = working != null ? Visibility.Visible : Visibility.Collapsed;
        CatchUpWorkingText.Text = working ?? "";
        RecapText.Render(CatchUpText, text, RecapTerms);
        CatchUpText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CatchUpBody.ScrollToTop();
    }

    /// <summary>
    /// The story so far for the chapter you're in: the last chapter's story moved on by its recap (small and quick), or,
    /// the first time, written from the recaps saved for the earlier chapters.
    /// </summary>
    async Task EnsureStoryAsync()
    {
        var backend = RunnableBackend;
        if (_storyRunning || backend == null || _chapters == null || !_settings.RecapsEnabled) return;
        int i = ChapterIndexAt(DisplayTime);
        if (i <= 0) return;
        var current = _chapters[i];
        var last = StoryChapterFrom(i - 1, -1);
        if (last == null || FindStory(current) != null) return;

        var previous = FindStory(last);
        var lastRecap = FindRecap(last);
        var earlier = _chapters.Take(i).Where(IsStoryChapter).ToList();
        var saved = earlier.Select(FindRecap).OfType<Recap>().ToList();
        bool rolling = previous != null && lastRecap != null;
        // From scratch: once (nearly) all earlier chapters have recaps, or the catalog has done all it can with them.
        bool settled = earlier.All(c => FindRecap(c) != null || (_webMissed.Contains(c.Start) && !TranscriptReaches(c.End)));
        bool enough = saved.Count > 0 && (saved.Count >= earlier.Count * 0.8 || (settled && saved.Count >= earlier.Count * 0.5));
        if (!rolling && !enough) return; // the catalog hasn't got there yet

        _storyRunning = true;
        var token = _recapCts.Token;
        var bookKey = _recapBookKey;
        var info = InfoFor(current);
        UpdateCatchUp();
        try
        {
            string text = rolling
                ? await ClaudeRecaps.UpdateStoryAsync(backend, info.Book, info.Author, previous!.Summary, lastRecap!, token)
                : await ClaudeRecaps.StoryFromRecapsAsync(backend, info.Book, info.Author, saved, token);
            if (token.IsCancellationRequested || bookKey != _recapBookKey) return;
            if (text.Length >= 60) StoreStory(new Recap(ChapterName(last), current.Start, text, rolling ? "Moved on by one chapter" : $"From {saved.Count} chapter recaps"));
            PlaybackLog.Write($"story so far: through '{ChapterName(last)}' ({(rolling ? "moved on by one chapter" : $"from {saved.Count} recaps")})");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RestAi(ex);
            PlaybackLog.Write("story so far: failed: " + ex.Message);
            _storyWebTried.Add(current.Start); // (don't keep retrying the same thing every few seconds)
        }
        finally
        {
            _storyRunning = false;
            UpdateCatchUp();
        }
    }

    /// <summary>When the earlier recaps aren't in yet (jumped into a book), the story so far looked up online, once per chapter.</summary>
    async Task StoryFromWebAsync(Chapter current, Chapter last)
    {
        var backend = RunnableBackend;
        if (backend == null || _storyRunning || !_storyWebTried.Add(current.Start)) return;
        _storyRunning = true;
        var token = _recapCts.Token;
        var bookKey = _recapBookKey;
        UpdateCatchUp();
        try
        {
            var story = await ClaudeRecaps.StorySoFarAsync(backend, InfoFor(current), Label(last), EarlierRecaps(current, 8), token);
            if (token.IsCancellationRequested || bookKey != _recapBookKey) return;
            if (story != null) StoreStory(new Recap(ChapterName(last), current.Start, story.Text,
                story.Sources.Count > 0 ? "From " + string.Join(", ", story.Sources) : "From the web"));
            PlaybackLog.Write($"story so far: {(story == null ? "nothing online" : "looked up online")} (through '{ChapterName(last)}')");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RestAi(ex);
            PlaybackLog.Write("story so far: web lookup failed: " + ex.Message);
        }
        finally
        {
            _storyRunning = false;
            UpdateCatchUp();
        }
    }
}
