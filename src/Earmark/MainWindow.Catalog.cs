using Earmark.Lyrics;

namespace Earmark;

/// <summary>
/// The book catalog: the first time a book is opened, Earmark quietly looks it up once (a guide to its names, places
/// and terms, and where it's summarized online), then writes a recap and "look for" notes for every chapter, a few
/// chapters per AI run and two runs at a time at most (one, and only nearby chapters, on free plans). The chapters around where you are always go first, so after
/// a jump the next run starts there. Everything is saved, so a book is only ever looked up once. Chapters nobody has
/// summarized online are written from your Lyrics transcript once it covers them, with the guide's spellings.
/// Everything about chapters ahead of you stays hidden until you get there (or peek).
/// </summary>
public partial class MainWindow
{
    const int CatalogBatch = 5;

    /// <summary>Runs at once: two when looking up the whole book, one when only nearby chapters (free plans).</summary>
    int CatalogParallel => CatalogWholeBook ? 2 : 1;

    BookGuide? _guide;
    bool _guideRunning, _guideTried;
    int _catalogRuns;              // AI runs going now (web batches and transcript recaps)
    double? _catalogFirst;         // a chapter you asked for (peeked at): the next run starts there
    DateTime _catalogPausedUntil;  // after a failed run, wait a bit before trying again
    DateTime _catalogPumpedAt;
    int _catalogDone, _catalogTotal; // for "Looking up the book: 34 of 98 chapters"
    readonly HashSet<double> _transcriptTried = new(); // written from the transcript already this session (or tried)

    void LoadGuide(string key)
    {
        _guide = GuideStore.Load(key);
        _guideTried = _guide != null;
        ApplyGuideToSpeech();
        InvalidateRecapTerms();
    }

    void ResetCatalog()
    {
        _guide = null;
        _guideTried = _guideRunning = false;
        _catalogFirst = null;
        _catalogPausedUntil = default;
        _transcriptTried.Clear();
        _storyWebTried.Clear();
        _catchUpChapter = null;
        _catchUpShown = null;
        ApplyGuideToSpeech();
        InvalidateRecapTerms();
    }

    /// <summary>The guide's names go to the speech recognizer, so lines from now on spell them right.</summary>
    void ApplyGuideToSpeech()
    {
        if (_speech != null) _speech.Prompt = _guide?.SpeechPrompt();
    }

    /// <summary>"Looking up the book: 34 of 98 chapters", while it is.</summary>
    string? CatalogStatus =>
        AiRestingText
        ?? (_guideRunning ? "Looking up this book's names and places…"
            : _catalogRuns > 0 && !CatalogWholeBook ? "Looking up the chapters near where you are…"
            : _catalogRuns > 0 && _catalogTotal > 0 ? $"Looking up the book: {_catalogDone} of {_catalogTotal} chapters"
            : null);

    bool CatalogBusy => _guideRunning || _catalogRuns > 0;

    /// <summary>Would the catalog still write this chapter (online, or from the transcript once it covers it)?</summary>
    bool CatalogWants(Chapter c) =>
        FindRecap(c) == null && (!_webMissed.Contains(c.Start) || (TranscriptReaches(c.End) && !_transcriptTried.Contains(c.Start)));

    /// <summary>Starts whatever runs are due. Cheap: called with every player update (at most every 2 s does work).</summary>
    void PumpCatalog(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _catalogPumpedAt < TimeSpan.FromSeconds(2)) return;
        _catalogPumpedAt = now;
        if (!_settings.RecapsEnabled || Backend == null || _chapters == null || _recapBookKey == null || _player == null) return;
        if (now < _catalogPausedUntil && !force) return;

        // First the guide (once per book): it makes everything after it quicker and better spelled.
        if (_guide == null && !_guideTried)
        {
            if (!_guideRunning) _ = MakeGuideAsync();
            return;
        }

        var stories = _chapters.Where(IsStoryChapter).ToList();
        _catalogTotal = stories.Count;
        _catalogDone = stories.Count(c => FindRecap(c) != null || (_webMissed.Contains(c.Start) && !TranscriptReaches(c.End)));
        while (_catalogRuns < CatalogParallel && NextCatalogRun(stories) is { } run)
        {
            if (run.FromTranscript) _ = RunTranscriptRecapAsync(run.Chapters[0]);
            else _ = RunCatalogBatchAsync(run.Chapters);
        }
    }

    sealed record CatalogRun(List<Chapter> Chapters, bool FromTranscript);

    /// <summary>
    /// What to write next: the chapter you asked for, else the ones around you (the last one, this one, the next one),
    /// then on through the book, then back toward its start. A web run takes the chapters after it too (before it when
    /// working backwards), up to <see cref="CatalogBatch"/>; a chapter nobody summarized online is written alone from
    /// the transcript.
    /// </summary>
    CatalogRun? NextCatalogRun(List<Chapter> stories)
    {
        if (stories.Count == 0) return null;
        double t = DisplayTime;
        int here = stories.FindIndex(c => c.End > t + 0.5);
        if (here < 0) here = stories.Count - 1;

        var order = new List<int>();
        if (_catalogFirst is double first)
        {
            int f = stories.FindIndex(c => Math.Abs(c.Start - first) < 0.5);
            if (f >= 0) order.Add(f);
        }
        order.AddRange(new[] { here - 1, here, here + 1 });
        // Free plans: only the chapters around you (the last one, this one, the next two). Otherwise the whole book.
        int forward = CatalogWholeBook ? stories.Count : Math.Min(stories.Count, here + 3);
        for (int k = here + 2; k < forward; k++) order.Add(k);
        if (CatalogWholeBook) for (int k = here - 2; k >= 0; k--) order.Add(k);

        foreach (int k in order)
        {
            if (k < 0 || k >= stories.Count) continue;
            var c = stories[k];
            if (_recapsInFlight.Contains(c.Start) || !CatalogWants(c)) continue;
            if (_webMissed.Contains(c.Start))
            {
                if (_catalogFirst is double f2 && Math.Abs(f2 - c.Start) < 0.5) _catalogFirst = null;
                return new CatalogRun(new List<Chapter> { c }, FromTranscript: true);
            }

            bool backwards = k < here - 1;
            int last = CatalogWholeBook || IsFirst(c) ? stories.Count - 1 : forward - 1;
            var batch = new List<Chapter>();
            for (int j = k; batch.Count < CatalogBatch && j >= 0 && j <= last && Math.Abs(j - k) < CatalogBatch * 2; j += backwards ? -1 : 1)
            {
                var d = stories[j];
                if (FindRecap(d) == null && !_webMissed.Contains(d.Start) && !_recapsInFlight.Contains(d.Start)) batch.Add(d);
            }
            if (backwards) batch.Reverse();
            if (_catalogFirst is double f3 && batch.Any(b => Math.Abs(b.Start - f3) < 0.5)) _catalogFirst = null;
            return new CatalogRun(batch, FromTranscript: false);
        }
        _catalogFirst = null;
        return null;
    }

    bool IsFirst(Chapter c) => _catalogFirst is double first && Math.Abs(first - c.Start) < 0.5;

    async Task MakeGuideAsync()
    {
        var backend = RunnableBackend;
        if (backend == null || _chapters == null || _recapBookKey == null) return;
        _guideRunning = true;
        var token = _recapCts.Token;
        var bookKey = _recapBookKey;
        var started = DateTime.UtcNow;
        UpdateRecapsPanel();
        try
        {
            var guide = await ClaudeRecaps.BookGuideAsync(backend, InfoFor(_chapters[0]), token);
            if (token.IsCancellationRequested || bookKey != _recapBookKey) return;
            if (guide != null)
            {
                _guide = guide;
                GuideStore.Save(bookKey!, guide);
                ApplyGuideToSpeech();
                InvalidateRecapTerms();
            }
            PlaybackLog.Write(guide == null
                ? $"book guide: nothing useful found ({(DateTime.UtcNow - started).TotalSeconds:0} s)"
                : $"book guide: {guide.Entries.Count} names, places and terms, {guide.Summaries.Count} summary pages ({(DateTime.UtcNow - started).TotalSeconds:0} s)");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            RestAi(ex);
            PlaybackLog.Write("book guide: failed: " + ex.Message);
        }
        finally
        {
            if (bookKey == _recapBookKey)
            {
                _guideRunning = false;
                _guideTried = true; // (with or without one: the chapters go ahead either way)
            }
            UpdateRecapsPanel();
        }
        PumpCatalog(force: true);
    }

    async Task RunCatalogBatchAsync(List<Chapter> batch)
    {
        var backend = RunnableBackend;
        if (backend == null || batch.Count == 0) return;
        foreach (var c in batch) _recapsInFlight.Add(c.Start);
        _catalogRuns++;
        var token = _recapCts.Token;
        var bookKey = _recapBookKey;
        var started = DateTime.UtcNow;
        bool failed = false;
        UpdateRecapsPanel();
        try
        {
            var (recaps, lookFor, sources) = await ClaudeRecaps.WebRecapsAsync(backend, batch.Select(InfoFor).ToList(),
                EarlierRecaps(batch[0], 3), _guide, token);
            if (token.IsCancellationRequested || bookKey != _recapBookKey) return;
            string source = sources.Count > 0 ? "From " + string.Join(", ", sources) : "From the web";
            int found = 0;
            for (int i = 0; i < batch.Count; i++)
            {
                var c = batch[i];
                string name = ChapterName(c);
                if (recaps[i] is string text)
                {
                    StoreRecap(new Recap(name, c.Start, text, source));
                    found++;
                }
                else NoteMiss(c);
                if (lookFor[i] is string look) StoreThreads(new Recap(name, c.Start, look));
            }
            PlaybackLog.Write($"recaps: {found} of {batch.Count} found online ('{ChapterName(batch[0])}' on) in {(DateTime.UtcNow - started).TotalSeconds:0} s");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RestAi(ex);
            failed = true;
            PlaybackLog.Write($"recaps: a run of {batch.Count} failed: {ex.Message}");
        }
        finally
        {
            foreach (var c in batch) _recapsInFlight.Remove(c.Start);
            _catalogRuns--;
            if (failed) _catalogPausedUntil = DateTime.UtcNow.AddMinutes(2); // (signed out, offline…: don't hammer it)
            UpdateRecapsPanel();
        }
        if (!failed) PumpCatalog(force: true);
    }

    async Task RunTranscriptRecapAsync(Chapter chapter)
    {
        _transcriptTried.Add(chapter.Start);
        _catalogRuns++;
        try
        {
            await GenerateRecapAsync(chapter, popup: false, threads: false);
        }
        finally
        {
            _catalogRuns--;
            UpdateRecapsPanel();
        }
        PumpCatalog(force: true);
    }

    void StoreThreads(Recap threads)
    {
        _threads.RemoveAll(t => Math.Abs(t.Start - threads.Start) < 0.5);
        _threads.Add(threads);
        if (_recapBookKey != null) RecapStore.Save(_recapBookKey + "~threads", _threads);
        if (RecapPopup.IsOpen && _threadsPopupFor is double start && Math.Abs(start - threads.Start) < 0.5) ShowThreads(threads);
    }

    // ───────────── bold names, italic places: what to mark in recap text ─────────────

    List<RecapTerm>? _recapTerms;
    int _recapTermsVersion;

    void InvalidateRecapTerms()
    {
        _recapTerms = null;
        _recapTermsVersion++;
    }

    IReadOnlyList<RecapTerm> RecapTerms => _recapTerms ??= BuildRecapTerms();

    /// <summary>The guide's names, places and terms, plus names from the Who's who lines of chapters you've heard.</summary>
    List<RecapTerm> BuildRecapTerms()
    {
        var terms = new List<RecapTerm>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string text, string kind, string tip)
        {
            text = text.Trim();
            if (text.Length < 2 || text.Length > 40 || !seen.Add(text)) return;
            terms.Add(new RecapTerm(text, kind, tip));
        }
        if (_guide != null)
            foreach (var e in _guide.Entries)
            {
                string tip = e.Brief.Length > 0 ? $"{e.Name}: {e.Brief}" : e.Name;
                Add(e.Name, e.Kind, tip);
                foreach (var aka in e.Aka ?? new List<string>()) Add(aka, e.Kind, tip);
            }
        // (Earliest chapter first, so a tooltip says who someone was when you met them.)
        foreach (var recap in _recaps.Where(r => r.Start < _recapsShownBefore - 0.5).OrderBy(r => r.Start))
            foreach (var who in SplitWhosWho(recap.Summary).Who)
                Add(who.Name, "character", who.Who.Length > 0 ? $"{who.Name}: {who.Who}" : who.Name);
        return terms;
    }

    /// <summary>Peeking at a chapter ahead that isn't written yet: it goes next.</summary>
    void CatalogFirst(Chapter chapter)
    {
        _catalogFirst = chapter.Start;
        PumpCatalog(force: true);
    }
}
