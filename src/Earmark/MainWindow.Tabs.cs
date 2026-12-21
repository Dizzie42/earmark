using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Earmark.Lyrics;

namespace Earmark;

/// <summary>The Recently Played and Recaps tabs.</summary>
public partial class MainWindow
{
    readonly RecentBooks _recent = RecentBooks.Load();
    DateTime _recentTouchedAt;
    string? _recentShown; // what the Recently Played cards show now (redrawn only when it changes)

    /// <summary>One card on Recently Played.</summary>
    sealed record RecentRow(RecentBook Book, string? Title, string? Author, string? Cover, double Progress, string Detail, bool IsCurrent);

    void NavRecent_Click(object sender, RoutedEventArgs e) => ShowView(View.Recent);
    void NavRecaps_Click(object sender, RoutedEventArgs e) => ShowView(View.Recaps);

    // ───────────────────────── Recently played ─────────────────────────

    /// <summary>A book just opened: it goes to the top.</summary>
    void NoteRecentOpened(string asin, string url)
    {
        var book = _recent.Get(asin);
        book.Url = url;
        if (_launch?.Title is { } title && book.Title == null) book.Title = title;
        if (_launch?.Author is { } author && book.Author == null) book.Author = author;
        if (_launch?.Cover is { } cover && book.Cover == null) book.Cover = cover;
        _recent.Touch(book);
        _recentTouchedAt = DateTime.UtcNow;
    }

    /// <summary>Keeps the playing book's card up to date (with each player report).</summary>
    void NoteRecent(string? title, string? author, string? cover)
    {
        if (_player == null || _currentAsin is not { } asin || title == null) return;
        var book = _recent.Get(asin);
        book.Title = title;
        book.Author = author ?? book.Author;
        book.Cover = cover ?? book.Cover;
        if (_settings.LastPlayerUrl is { } url && AsinFrom(url) == asin) book.Url = url;
        if (_state.HasAudio && _state.Duration > 0 && DisplayTime > 1) book.Position = DisplayTime;
        if (BookLength > 0) book.Duration = BookLength;
        if (!DisplayPaused && (DateTime.UtcNow - _recentTouchedAt).TotalSeconds > 30)
        {
            _recent.Touch(book);
            _recentTouchedAt = DateTime.UtcNow;
        }
    }

    void UpdateRecentList()
    {
        double speed = _settings.Speed > 0 ? _settings.Speed : 1;
        var rows = _recent.Books.Where(b => b.Url != null && b.Title != null).Select(b =>
        {
            string left = b.Duration > 0 ? BookLeft(Math.Max(0, b.Duration - b.Position) / speed) : "";
            string detail = string.Join(" · ", new[] { left, Ago(b.LastPlayed) }.Where(x => x.Length > 0));
            return new RecentRow(b, b.Title, b.Author, b.Cover, b.Duration > 0 ? Math.Clamp(b.Position / b.Duration, 0, 1) : 0,
                detail, _player != null && b.Asin == _currentAsin);
        }).ToList();
        string shown = string.Join("\n", rows.Select(r => $"{r.Book.Asin}|{r.Title}|{r.Cover}|{r.Detail}|{r.IsCurrent}|{r.Progress:0.000}"));
        RecentEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (shown == _recentShown) return;
        _recentShown = shown;
        RecentList.ItemsSource = rows;
    }

    static string Ago(DateTime when)
    {
        if (when == default) return "";
        var span = DateTime.Now - when;
        if (span.TotalMinutes < 2) return "just now";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} min ago";
        if (when.Date == DateTime.Today) return $"{(int)span.TotalHours} h ago";
        if (when.Date == DateTime.Today.AddDays(-1)) return "yesterday";
        if (span.TotalDays < 7) return when.ToString("dddd");
        return when.ToString(when.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy");
    }

    async void RecentBook_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not RecentRow row || row.Book.Url is not { } url) return;
        if (row.IsCurrent)
        {
            NavPlayer.IsChecked = true;
            ShowView(View.Player);
            return;
        }
        _launch = new LaunchInfo { Title = row.Title, Author = row.Author, Cover = row.Cover };
        _playOnLoad = true; // pick up and play, like Listen now
        await OpenPlayerLoggedAsync(url, show: true);
    }

    void RecentRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not RecentRow row) return;
        _recent.Remove(row.Book.Asin);
        _recent.SaveIfChanged();
        UpdateRecentList();
    }

    // ───────────────────────── Recaps: chapter list + the chosen chapter ─────────────────────────

    /// <summary>A part heading, or a chapter, in the Recaps list.</summary>
    sealed record RecapRow(double Start, string Text, bool IsHeader, string State, bool Selected, string Tip)
    {
        public Visibility HeaderVis => IsHeader ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RowVis => IsHeader ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DoneVis => Show("done");
        public Visibility SpinVis => Show("working");
        public Visibility MissingVis => Show("missing");
        public Visibility NowVis => Show("now");
        public Visibility LockVis => Show("ahead");
        public Brush Fill => Selected ? new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x30))
            : State == "now" ? new SolidColorBrush(Color.FromRgb(0x24, 0x20, 0x1A)) : Brushes.Transparent;
        public Brush Edge => State == "now" ? new SolidColorBrush(Color.FromRgb(0x5A, 0x44, 0x22)) : Brushes.Transparent;
        public Brush Ink => State == "ahead" ? new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xA4)) : Brushes.White;
        public FontWeight Weight => Selected ? FontWeights.SemiBold : FontWeights.Normal;
        Visibility Show(string state) => !IsHeader && State == state ? Visibility.Visible : Visibility.Collapsed;
        public string Key => IsHeader ? "h:" + Text : "c:" + Start.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
    }

    sealed record WhoRow(string Name, string Who);

    readonly System.Collections.ObjectModel.ObservableCollection<RecapRow> _recapRows = new();
    double? _recapsSelected;      // the chapter shown on the right
    bool _recapsWholeBook;        // list chapters ahead of you too (locked)
    readonly HashSet<double> _recapsRevealed = new(); // chapters ahead you chose to read anyway
    string? _recapDetailShown;    // what the right side shows now (redrawn only when it changes)

    void UpdateRecapsTab()
    {
        if (RecapsView.Visibility != Visibility.Visible) return;
        if (RecapsChapterList.ItemsSource != _recapRows) RecapsChapterList.ItemsSource = _recapRows;
        string book = Pick(_state.Title, _launch?.Title) ?? "";
        bool canRecap = Backend != null && _player != null;
        RecapsTabNowBtn.IsEnabled = canRecap && RecapNowBtn.IsEnabled;
        StyleFilter(RecapsHeardBtn, !_recapsWholeBook);
        StyleFilter(RecapsAllBtn, _recapsWholeBook);

        if (_player == null || _chapters == null)
        {
            RecapsTabInfo.Text = _player == null ? "Play a book to see its chapter recaps here." : $"{book} · the chapter list loads with the book";
            _recapRows.Clear();
            ShowRecapDetail(null);
            return;
        }

        int now = ChapterIndexAt(DisplayTime);
        var stories = _chapters.Select((c, i) => (c, i)).Where(x => IsStoryChapter(x.c)).ToList();
        var heard = stories.Where(x => x.i < now).ToList();
        int recapped = heard.Count(x => FindRecap(x.c) != null);
        int working = heard.Count(x => RecapWorking(x.c));
        RecapsTabInfo.Text = $"{book} · {recapped} of {heard.Count} heard chapters recapped"
                             + (CatalogStatus is { } status ? " · " + status : working > 0 ? $" · writing {working}…" : "");

        // You land on the chapter you just finished (or the one you're in).
        var selectable = stories.Where(x => _recapsWholeBook || x.i <= now).ToList();
        if (_recapsSelected is not double sel || !selectable.Any(x => Math.Abs(x.c.Start - sel) < 0.5))
            _recapsSelected = (heard.LastOrDefault().c ?? stories.FirstOrDefault(x => x.i == now).c ?? selectable.FirstOrDefault().c)?.Start;

        string q = RecapsSearch.Text.Trim();
        var rows = new List<RecapRow>();
        string? part = null;
        foreach (var (c, i) in selectable)
        {
            var recap = FindRecap(c);
            bool ahead = i > now;
            if (q.Length > 0 && !Contains(c.Title, q) && (ahead || recap == null || !Contains(recap.Summary, q))) continue;
            string thisPart = c.Part?.Trim() ?? "";
            if (thisPart != part)
            {
                part = thisPart;
                if (part.Length > 0)
                {
                    int partHeard = heard.Count(x => (x.c.Part?.Trim() ?? "") == part);
                    rows.Add(new RecapRow(-1, part.ToUpperInvariant() + (partHeard > 0 ? $" · {partHeard} HEARD" : ""), true, "", false, ""));
                }
            }
            string state = i == now ? "now" : ahead ? "ahead" : recap != null ? "done" : RecapWorking(c) ? "working" : "missing";
            string tip = state switch
            {
                "done" => "Recap ready",
                "working" => "Writing this recap…",
                "missing" => "No recap yet",
                "now" => "You're in this chapter",
                _ => "Ahead of you: hidden",
            };
            rows.Add(new RecapRow(c.Start, ChapterName(c), false, state, _recapsSelected is double s && Math.Abs(s - c.Start) < 0.5, tip));
        }
        SyncByKey(_recapRows, rows);

        var chosen = stories.FirstOrDefault(x => _recapsSelected is double s && Math.Abs(x.c.Start - s) < 0.5);
        ShowRecapDetail(chosen.c == null ? null : (chosen.c, chosen.i, now, stories));
    }

    bool RecapWorking(Chapter c) => _recapsInFlight.Contains(c.Start) || (CatalogBusy && CatalogWants(c));

    static bool Contains(string? text, string q) =>
        text != null && System.Globalization.CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, q,
            System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0;

    void StyleFilter(Button button, bool on)
    {
        button.Background = on ? (Brush)FindResource("Accent") : new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A));
        button.Foreground = on ? new SolidColorBrush(Color.FromRgb(0x1A, 0x12, 0x06)) : Brushes.White;
        button.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
    }

    /// <summary>The right side: the chosen chapter's recap, who's who and what you can do with it.</summary>
    void ShowRecapDetail((Chapter Chapter, int Index, int Now, List<(Chapter c, int i)> Stories)? chosen)
    {
        if (chosen == null)
        {
            SetRecapDetail("none", "", "", null,
                _player == null ? "" : "Recaps show up here as you finish chapters. Nothing from chapters ahead of you is shown unless you peek.",
                null, null, listen: false, peek: null, redo: null, source: "");
            return;
        }
        var (c, i, now, stories) = chosen.Value;
        var inPart = stories.Where(x => (x.c.Part?.Trim() ?? "") == (c.Part?.Trim() ?? "")).ToList();
        int k = inPart.FindIndex(x => x.i == i) + 1;
        string where = (string.IsNullOrWhiteSpace(c.Part) ? "" : c.Part.Trim().ToUpperInvariant() + " · ") + $"CHAPTER {k} OF {inPart.Count}";
        var recap = FindRecap(c);
        string name = ChapterName(c);

        if (i == now)
        {
            var threads = _settings.ThreadsEnabled ? FindThreads(c) : null;
            string? wait = threads == null && (_threadsInFlight.Contains(c.Start) || _recapsInFlight.Contains(c.Start))
                ? "Getting threads to watch ready…" : null;
            SetRecapDetail("now", where + " · NOW PLAYING", name, wait, "You're in this chapter. Its recap unlocks when you finish it.",
                null, threads?.Summary, listen: false, peek: null, redo: null, source: "");
        }
        else if (i > now)
        {
            // Ahead of you: hidden unless you peek (the eye).
            where += " · AHEAD OF YOU";
            if (!_recapsRevealed.Contains(c.Start))
                SetRecapDetail("ahead", where, name, null, "This chapter is ahead of you, so its recap is hidden. Press Peek to see it anyway.",
                    null, null, listen: true, peek: "Peek", redo: null, source: "");
            else if (recap != null)
            {
                var (body, who) = SplitWhosWho(recap.Summary);
                SetRecapDetail("peek", where, name, null, body, who, FindThreads(c)?.Summary, listen: true, peek: "Hide",
                    redo: null, source: recap.Source ?? "");
            }
            else if (RecapWorking(c))
                SetRecapDetail("peek-working", where, name, "Writing this recap…", "", null, null, listen: true, peek: "Hide", redo: null, source: "");
            else
                SetRecapDetail("peek-missing", where, name, null,
                    _webMissed.Contains(c.Start)
                        ? "Nobody seems to have summarized this chapter online. Earmark writes it from your Lyrics transcript once it gets there."
                        : "Not written yet.",
                    null, null, listen: true, peek: "Hide", redo: null, source: "");
        }
        else if (recap != null)
        {
            var (body, who) = SplitWhosWho(recap.Summary);
            SetRecapDetail("done", where, name, null, body, who, null, listen: true, peek: null, redo: "Redo recap", source: recap.Source ?? "");
        }
        else if (RecapWorking(c))
            SetRecapDetail("working", where, name, "Writing this recap…", "", null, null, listen: true, peek: null, redo: null, source: "");
        else
        {
            bool transcript = TranscriptReaches(c.End);
            string why = _webMissed.Contains(c.Start)
                ? "Couldn't find this chapter online." + (transcript ? " Earmark can write it from your Lyrics transcript." : " Earmark writes it from your Lyrics transcript once Lyrics has covered it.")
                : "No recap yet.";
            SetRecapDetail("missing", where, name, null, why, null, null, listen: true, peek: null,
                redo: _webMissed.Contains(c.Start) && transcript ? "Write it from the transcript" : "Try again", source: "");
        }
    }

    void SetRecapDetail(string state, string where, string title, string? working, string body, List<WhoRow>? who, string? threads,
        bool listen, string? peek, string? redo, string source)
    {
        string key = string.Join("\u0001", state, where, title, working, body, who == null ? "" : string.Join(",", who), threads, listen, peek,
            redo, source, _recapTermsVersion);
        if (key == _recapDetailShown) return;
        _recapDetailShown = key;
        RecapDetailWhere.Text = where;
        RecapDetailTitle.Text = title;
        RecapDetailWorking.Visibility = working != null ? Visibility.Visible : Visibility.Collapsed;
        RecapDetailWorkingText.Text = working ?? "";
        RecapText.Render(RecapDetailBody, body, RecapTerms);
        RecapDetailBody.Visibility = body.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecapDetailWho.ItemsSource = who;
        RecapDetailWhoBox.Visibility = who is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        RecapDetailThreads.Visibility = threads != null ? Visibility.Visible : Visibility.Collapsed;
        RecapText.Render(RecapDetailThreadsBody, threads, RecapTerms);
        RecapListenBtn.Visibility = listen ? Visibility.Visible : Visibility.Collapsed;
        RecapRevealBtn.Visibility = peek != null ? Visibility.Visible : Visibility.Collapsed;
        RecapRevealText.Text = peek ?? "";
        RecapRevealIcon.Text = peek == "Hide" ? "\uED1A" : "\uE890"; // eye with a line through it / eye
        RecapRevealBtn.ToolTip = peek == "Hide" ? "Hide this chapter again" : "See this chapter's recap now, even though you haven't got there yet";
        RecapRedoBtn.Visibility = redo != null && Backend != null ? Visibility.Visible : Visibility.Collapsed;
        RecapRedoBtn.Content = redo ?? "";
        RecapDetailSource.Text = source;
    }

    /// <summary>A recap's text, and its "Who's who:" line as name/description pairs.</summary>
    static (string Body, List<WhoRow> Who) SplitWhosWho(string summary)
    {
        var match = System.Text.RegularExpressions.Regex.Match(summary, @"(?im)^\s*who'?s who\s*:\s*(.+)$");
        if (!match.Success) return (summary.Trim(), new List<WhoRow>());
        var who = new List<WhoRow>();
        foreach (var entry in match.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = System.Text.RegularExpressions.Regex.Match(entry, @"^(.+?)\s*\((.+)\)\s*\.?$");
            who.Add(m.Success ? new WhoRow(m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim()) : new WhoRow(entry.TrimEnd('.'), ""));
        }
        return (summary.Remove(match.Index, match.Length).Trim(), who);
    }

    /// <summary>Makes the list match, replacing rows in place (so it keeps its scroll place and nothing flickers).</summary>
    static void SyncByKey(System.Collections.ObjectModel.ObservableCollection<RecapRow> items, IReadOnlyList<RecapRow> wanted)
    {
        for (int i = 0; i < wanted.Count; i++)
        {
            if (i < items.Count && items[i].Key == wanted[i].Key)
            {
                if (!Equals(items[i], wanted[i])) items[i] = wanted[i];
                continue;
            }
            int j = -1;
            for (int k = i + 1; k < items.Count; k++)
                if (items[k].Key == wanted[i].Key) { j = k; break; }
            if (j > i)
            {
                items.Move(j, i);
                if (!Equals(items[i], wanted[i])) items[i] = wanted[i];
            }
            else items.Insert(i, wanted[i]);
        }
        while (items.Count > wanted.Count) items.RemoveAt(items.Count - 1);
    }

    void RecapRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not double start) return;
        _recapsSelected = start;
        UpdateRecapsTab();
    }

    void RecapsFilter_Click(object sender, RoutedEventArgs e)
    {
        _recapsWholeBook = (sender as FrameworkElement)?.Tag as string == "all";
        UpdateRecapsTab();
    }

    void RecapsSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        RecapsSearchHint.Visibility = RecapsSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateRecapsTab();
    }

    Chapter? SelectedRecapChapter =>
        _chapters?.FirstOrDefault(c => _recapsSelected is double s && Math.Abs(c.Start - s) < 0.5);

    void RecapListen_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRecapChapter is { } c && _player != null) Command("seek", c.Start);
    }

    void RecapReveal_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRecapChapter is not { } c) return;
        if (!_recapsRevealed.Remove(c.Start))
        {
            _recapsRevealed.Add(c.Start);
            if (FindRecap(c) == null && CatalogWants(c)) CatalogFirst(c); // not written yet: it goes next
        }
        UpdateRecapsTab();
    }

    async void RecapRedo_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRecapChapter is not { } c) return;
        bool fromTranscript = _webMissed.Contains(c.Start) && TranscriptReaches(c.End);
        if (!fromTranscript) ForgetMiss(c.Start); // look it up online again
        var task = GenerateRecapAsync(c, popup: false, threads: false);
        UpdateRecapsTab();
        await task;
        UpdateRecapsTab();
    }

    /// <summary>Opening the Recaps tab writes any missing recaps for chapters you've heard (a few per AI run).</summary>
    void FillRecapsForTab()
    {
        if (Backend == null || !_settings.RecapsEnabled || _chapters == null || _player == null) return;
        PumpCatalog(force: true);
    }

    void RecapsTabOptions_Click(object sender, RoutedEventArgs e)
    {
        UpdateRecapsPanel();
        RecapsPanel.PlacementTarget = RecapsTabOptionsBtn;
        RecapsPanel.IsOpen = !RecapsPanel.IsOpen;
    }

    /// <summary>Every couple of seconds: keeps whichever of these tabs is showing current.</summary>
    void RefreshTabs()
    {
        if (RecentView.Visibility == Visibility.Visible) UpdateRecentList();
        if (RecapsView.Visibility == Visibility.Visible)
        {
            RefreshRecapList(ChapterIndexAt(DisplayTime));
            UpdateRecapsTab();
        }
        _recent.SaveIfChanged();
    }
}
