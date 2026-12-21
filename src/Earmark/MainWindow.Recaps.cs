using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Data;
using Earmark.Lyrics;

namespace Earmark;

// Chapter recaps: the AI app (Claude Code or Codex) looks each chapter up online and writes a short recap that pops up when the chapter
// ends. If the web has nothing on it, the recap is written from the Lyrics transcript of what you heard.
// The popup also carries "threads to watch" for the chapter you're starting: spoiler-free things to listen for.
public partial class MainWindow
{
    List<Chapter>? _chapters;
    string? _recapBookKey;
    readonly ObservableCollection<Recap> _recaps = new();
    readonly List<Recap> _threads = new();
    readonly HashSet<double> _recapsInFlight = new(), _threadsInFlight = new(), _webMissed = new();
    int _lastHeardChapter = -1;
    double _recapsShownBefore = double.NegativeInfinity; // the panel only lists chapters you've finished
    double? _recapPopupPending;   // ended chapter whose recap should pop up when it's ready
    double? _threadsPopupFor;     // chapter whose threads belong in the open popup
    CancellationTokenSource _recapCts = new();

    void InitRecaps()
    {
        _ = FindAisAsync();
        RecapPopup.CustomPopupPlacementCallback = PlaceRecapPopup;
        LocationChanged += (_, _) => Nudge(RecapPopup);
        SizeChanged += (_, _) =>
        {
            SizeRecapCard();
            Nudge(RecapPopup);
        };
        // WPF pop-ups float over every app. Keep the recap on Earmark's window instead: it stays up while you're in
        // another app (which can cover it, like any window) and is still there when you come back.
        RecapPopup.Opened += (_, _) => KeepWithWindow(RecapPopup);
        RecapsPanel.Opened += (_, _) => UpdateRecapsPanel(); // (counts and status as they are now)
        Deactivated += (_, _) =>
        {
            if (RecapPopup.IsOpen) KeepWithWindow(RecapPopup);
        };
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized || !RecapPopup.IsOpen) return;
            _recapAway = true; // back when you are
            RecapPopup.IsOpen = false;
        };
        Activated += (_, _) =>
        {
            if (!_recapAway) return;
            _recapAway = false;
            RecapPopup.IsOpen = true;
            SlideIn();
        };
        UpdateRecapsPanel();
    }

    void StartTerminal(string file, string arguments)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, arguments) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't open it:\n\n" + ex.Message, "Earmark", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    bool _recapAway; // hidden while Earmark isn't the active window

    const double SidebarWidth = 230;

    // Across the bottom of the content area, just above the now-playing bar.
    CustomPopupPlacement[] PlaceRecapPopup(Size popupSize, Size targetSize, Point offset)
    {
        double contentWidth = targetSize.Width - SidebarWidth;
        double x = SidebarWidth + Math.Max(0, (contentWidth - popupSize.Width) / 2);
        return new[] { new CustomPopupPlacement(new Point(x, -popupSize.Height), PopupPrimaryAxis.Horizontal) };
    }

    void SizeRecapCard()
    {
        double content = Bar.ActualWidth - SidebarWidth;
        if (content > 0) RecapCard.Width = Math.Max(480, content - 48);
        RecapScroll.MaxHeight = Math.Clamp(ActualHeight * 0.3, 120, 300);
    }

    // WPF popups don't follow the window by themselves.
    /// <summary>Takes a pop-up out of "always on top" and sits it just above Earmark's window.</summary>
    void KeepWithWindow(Popup popup)
    {
        if (popup.Child == null || PresentationSource.FromVisual(popup.Child) is not HwndSource source) return;
        IntPtr hwnd = source.Handle, main = new WindowInteropHelper(this).Handle;
        // Owned by Earmark's window, so Windows always keeps it in front of that window (and hides it when minimized).
        if (GetWindowLongPtr(hwnd, -8 /* owner */) != main) SetWindowLongPtr(hwnd, -8, main);
        const uint flags = 0x0001 | 0x0002 | 0x0010 | 0x0200; // no move, no size, no activate, leave the owner's order alone
        SetWindowPos(hwnd, new IntPtr(-2) /* not topmost */, 0, 0, 0, 0, flags);
        var above = GetWindow(main, 3 /* the window above Earmark's */);
        if (!IsActive && above != IntPtr.Zero && above != hwnd) SetWindowPos(hwnd, above, 0, 0, 0, 0, flags);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    static void Nudge(Popup popup)
    {
        if (!popup.IsOpen) return;
        popup.HorizontalOffset += 1;
        popup.HorizontalOffset -= 1;
    }

    void OnChaptersFound(List<Chapter> chapters)
    {
        _chapters = chapters;
        if (chapters.Count > 0)
            PlaybackLog.Write($"book length: chapters end at {FormatTime(chapters[^1].End)}" +
                              (_state.Duration > 0 ? $", the audio reports {FormatTime(_state.Duration)}" : ""));
        _lastHeardChapter = ChapterIndexAt(DisplayTime);
        EnsureRecapBook();
        RefreshRecapList(_lastHeardChapter);
        UpdateRecapsPanel();
    }

    void ResetRecaps()
    {
        _recapCts.Cancel();
        _recapCts = new CancellationTokenSource();
        _chapters = null;
        _recapBookKey = null;
        _recaps.Clear();
        _threads.Clear();
        _recapsInFlight.Clear();
        _threadsInFlight.Clear();
        ResetCatalog();
        _webMissed.Clear();
        _lastHeardChapter = -1;
        _recapPopupPending = null;
        _threadsPopupFor = null;
        _recapAway = false;
        RecapPopup.IsOpen = false;
        UpdateRecapsPanel();
    }

    void EnsureRecapBook()
    {
        var key = _currentAsin ?? TitleKey(_state.Title ?? _launch?.Title);
        if (key == null || key == _recapBookKey) return;
        _recapBookKey = key;
        _recaps.Clear();
        foreach (var recap in RecapStore.Load(key)) _recaps.Add(recap);
        _threads.Clear();
        _threads.AddRange(RecapStore.Load(key + "~threads"));
        _stories.Clear();
        _stories.AddRange(RecapStore.Load(key + "~story"));
        // Chapters already looked up online and not found: not looked up again every time (Try again does).
        _webMissed.Clear();
        foreach (var miss in RecapStore.Load(key + "~missed")) _webMissed.Add(miss.Start);
        LoadGuide(key);
    }

    void NoteMiss(Chapter chapter)
    {
        if (!_webMissed.Add(chapter.Start) || _recapBookKey == null) return;
        RecapStore.Save(_recapBookKey + "~missed", _webMissed.OrderBy(s => s).Select(s => new Recap("", s, "")).ToList());
    }

    void ForgetMiss(double start)
    {
        if (!_webMissed.Remove(start) || _recapBookKey == null) return;
        RecapStore.Save(_recapBookKey + "~missed", _webMissed.OrderBy(s => s).Select(s => new Recap("", s, "")).ToList());
    }

    int ChapterIndexAt(double time)
    {
        if (_chapters == null) return -1;
        for (int i = _chapters.Count - 1; i >= 0; i--)
            if (_chapters[i].Start <= time + 0.5) return i;
        return -1;
    }

    string ChapterName(Chapter chapter)
    {
        if (!string.IsNullOrWhiteSpace(chapter.Title)) return chapter.Title;
        int i = _chapters?.IndexOf(chapter) ?? -1;
        return i >= 0 ? $"Chapter {i + 1}" : "This part";
    }

    // Credits, part title cards and other short bits get no recap.
    static bool IsStoryChapter(Chapter c) =>
        c.End - c.Start >= 90 && !Regex.IsMatch(c.Title ?? "", @"\b(credits|copyright)\b", RegexOptions.IgnoreCase);

    Chapter? StoryChapterFrom(int index, int step)
    {
        if (_chapters == null) return null;
        for (int i = index; i >= 0 && i < _chapters.Count; i += step)
            if (IsStoryChapter(_chapters[i])) return _chapters[i];
        return null;
    }

    static string Label(Chapter c) => string.IsNullOrWhiteSpace(c.Part) ? c.Title : $"{c.Part}: {c.Title}";

    ChapterInfo InfoFor(Chapter chapter)
    {
        int i = _chapters?.IndexOf(chapter) ?? -1;
        var previous = i >= 0 ? StoryChapterFrom(i - 1, -1) : null;
        var next = i >= 0 ? StoryChapterFrom(i + 1, +1) : null;
        return new ChapterInfo(Pick(_state.Title, _launch?.Title), Pick(_state.Author, _launch?.Author), chapter.Part,
            ChapterName(chapter), previous != null ? Label(previous) : null, next != null ? Label(next) : null);
    }

    List<Recap> EarlierRecaps(Chapter chapter, int count) =>
        _recaps.Where(r => r.Start < chapter.Start - 0.5).OrderBy(r => r.Start).TakeLast(count).ToList();

    Recap? FindRecap(Chapter chapter) => _recaps.FirstOrDefault(r => Math.Abs(r.Start - chapter.Start) < 0.5);
    Recap? FindThreads(Chapter chapter) => _threads.FirstOrDefault(r => Math.Abs(r.Start - chapter.Start) < 0.5);

    string TranscriptOf(double from, double until) =>
        _book == null ? "" : string.Join(" ", _book.LinesBetween(from, until).Where(l => l.Start >= from - 1).Select(l => l.Text));

    static int WordCount(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    void RefreshRecapList(int heardChapter)
    {
        double shownBefore = _chapters != null && heardChapter >= 0 ? _chapters[heardChapter].Start : DisplayTime;
        if (Math.Abs(shownBefore - _recapsShownBefore) > 0.5) InvalidateRecapTerms(); // (a new chapter's names count now)
        _recapsShownBefore = shownBefore;
    }

    /// <summary>Called on every player state update.</summary>
    void CheckRecaps()
    {
        if (_chapters == null || _player == null || !_state.HasAudio) return;
        EnsureRecapBook();
        double heard = DisplayTime;
        int heardChapter = ChapterIndexAt(heard);
        bool on = _settings.RecapsEnabled && Backend != null;

        // Research the chapter you're in once you're halfway through it (or 3 minutes from its end), so the recap
        // is ready the moment it ends. It stays hidden until you've heard the chapter.
        if (on && heardChapter >= 0 && !DisplayPaused)
        {
            var current = _chapters[heardChapter];
            bool due = heard - current.Start >= (current.End - current.Start) / 2 || current.End - heard <= 180;
            if (due && IsStoryChapter(current) && FindRecap(current) == null && !_recapsInFlight.Contains(current.Start)
                && (!_webMissed.Contains(current.Start) || TranscriptReaches(current.End)))
                _ = GenerateRecapAsync(current, popup: false);
        }

        if (on) PumpCatalog();
        if (heardChapter != _lastHeardChapter)
        {
            RefreshRecapList(heardChapter);
            UpdateCatchUp();
        }

        // Crossing into the next chapter: recap of the one that ended, and threads to watch in the new one.
        if (on && !DisplayPaused && _lastHeardChapter >= 0 && heardChapter == _lastHeardChapter + 1
            && heard - _chapters[heardChapter].Start < 20)
            OnChapterEnded(_chapters[_lastHeardChapter], heardChapter);
        _lastHeardChapter = heardChapter;
    }

    // The transcript covers (nearly) the whole chapter.
    bool TranscriptReaches(double end)
    {
        // (The hidden players stop a minute short of the book's end: for the last chapter, that's as far as it goes.)
        if (_state.Duration > 0) end = Math.Min(end, _state.Duration - Lyrics.ReadAheadPlayer.EndMargin);
        return _book != null && _book.CoveredFraction(end - 60, end - 5) > 0.8;
    }

    void OnChapterEnded(Chapter ended, int enteredIndex)
    {
        if (!IsStoryChapter(ended)) return;
        var upcoming = StoryChapterFrom(enteredIndex, +1);
        _threadsPopupFor = _settings.ThreadsEnabled ? upcoming?.Start : null;

        if (FindRecap(ended) is { } recap)
        {
            ShowRecap(recap);
            if (upcoming != null) _ = GenerateThreadsAsync(upcoming);
        }
        else
        {
            _recapPopupPending = ended.Start;
            _ = GenerateRecapAsync(ended, popup: true);
        }
    }

    async Task GenerateRecapAsync(Chapter chapter, bool popup, bool threads = true)
    {
        var backend = RunnableBackend;
        if (backend == null || !_recapsInFlight.Add(chapter.Start)) return;
        var token = _recapCts.Token;
        var bookKey = _recapBookKey;
        string name = ChapterName(chapter);
        string? problem = null;
        bool failed = false;
        try
        {
            Recap? recap = null;

            if (!_webMissed.Contains(chapter.Start))
            {
                try
                {
                    var web = await ClaudeRecaps.WebRecapAsync(backend, InfoFor(chapter), EarlierRecaps(chapter, 3), token);
                    if (token.IsCancellationRequested || bookKey != _recapBookKey) return;
                    if (web != null)
                    {
                        recap = new Recap(name, chapter.Start, web.Text,
                            web.Sources.Count > 0 ? "From " + string.Join(", ", web.Sources) : "From the web");
                        PlaybackLog.Write($"recap: web found '{name}' ({recap.Source})");
                    }
                    else
                    {
                        PlaybackLog.Write($"recap: nothing online for '{name}'");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RestAi(ex);
                    problem = ex.Message;
                    failed = true;
                    PlaybackLog.Write($"recap: web research failed for '{name}': {ex.Message}");
                }
                if (recap == null && !failed) NoteMiss(chapter); // (only "not online", not "couldn't look")
            }

            // Fallback: the transcript of what you heard, once it covers the chapter (or at its end, whatever there is).
            if (recap == null)
            {
                var text = TranscriptOf(chapter.Start, chapter.End);
                if (WordCount(text) >= 120 && (popup || TranscriptReaches(chapter.End)))
                {
                    var summary = await ClaudeRecaps.SummarizeAsync(backend,
                        Pick(_state.Title, _launch?.Title), Pick(_state.Author, _launch?.Author),
                        name, text, false, EarlierRecaps(chapter, 3), token, _guide);
                    if (token.IsCancellationRequested || bookKey != _recapBookKey) return;
                    recap = new Recap(name, chapter.Start, summary, "From your transcript");
                }
            }

            if (recap == null)
            {
                if (popup || _recapPopupPending == chapter.Start)
                {
                    _recapPopupPending = null;
                    ShowRecapPopup(name, problem != null
                        ? "Couldn't get a recap: " + problem
                        : _settings.LyricsEnabled
                            ? "Couldn't find this chapter online, and there isn't enough transcript of it yet."
                            : "Couldn't find this chapter online. With Lyrics on, Earmark can recap it from what you heard instead.", null);
                }
                return;
            }

            StoreRecap(recap);
            if (popup || _recapPopupPending == chapter.Start)
            {
                _recapPopupPending = null;
                ShowRecap(recap);
            }
            int index = _chapters?.IndexOf(chapter) ?? -1;
            if (threads && index >= 0 && StoryChapterFrom(index + 1, +1) is { } next) _ = GenerateThreadsAsync(next);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RestAi(ex);
            if (popup || _recapPopupPending == chapter.Start) ShowRecapPopup(name, "Couldn't get a recap: " + ex.Message, null);
            _recapPopupPending = null;
        }
        finally
        {
            _recapsInFlight.Remove(chapter.Start);
        }
    }

    async Task GenerateThreadsAsync(Chapter upcoming)
    {
        var backend = RunnableBackend;
        if (backend == null || !_settings.ThreadsEnabled || FindThreads(upcoming) != null) return;
        if (_recapsInFlight.Contains(upcoming.Start)) return; // (the book catalog is writing its "look for" right now)
        if (!_threadsInFlight.Add(upcoming.Start)) return;
        var token = _recapCts.Token;
        var bookKey = _recapBookKey;
        try
        {
            var answer = await ClaudeRecaps.ThreadsAsync(backend, InfoFor(upcoming), EarlierRecaps(upcoming, 6), token);
            if (token.IsCancellationRequested || bookKey != _recapBookKey || answer.Text.Length < 10) return;
            var threads = new Recap(ChapterName(upcoming), upcoming.Start, answer.Text);
            _threads.RemoveAll(t => Math.Abs(t.Start - upcoming.Start) < 0.5);
            _threads.Add(threads);
            if (_recapBookKey != null) RecapStore.Save(_recapBookKey + "~threads", _threads);
            if (RecapPopup.IsOpen && _threadsPopupFor == upcoming.Start) ShowThreads(threads);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RestAi(ex);
            PlaybackLog.Write($"threads: failed for '{ChapterName(upcoming)}': {ex.Message}");
        }
        finally
        {
            _threadsInFlight.Remove(upcoming.Start);
        }
    }

    void StoreRecap(Recap recap)
    {
        var existing = _recaps.FirstOrDefault(r => Math.Abs(r.Start - recap.Start) < 0.5);
        if (existing != null) _recaps.Remove(existing);
        int index = 0;
        while (index < _recaps.Count && _recaps[index].Start < recap.Start) index++;
        _recaps.Insert(index, recap);
        if (_recapBookKey != null) RecapStore.Save(_recapBookKey, _recaps);
        InvalidateRecapTerms();
        UpdateRecapsPanel();
    }

    void ShowRecap(Recap recap)
    {
        ShowRecapPopup(recap.Chapter, recap.Summary, recap.Source);
        var upcoming = _chapters?.FirstOrDefault(c => _threadsPopupFor is double start && Math.Abs(c.Start - start) < 0.5);
        if (upcoming != null && FindThreads(upcoming) is { } threads) ShowThreads(threads);
    }

    void ShowRecapPopup(string title, string body, string? source)
    {
        RecapPopupTitle.Text = title;
        RecapText.Render(RecapPopupBody, body, RecapTerms);
        RecapPopupSource.Text = source ?? "";
        RecapPopupSource.Visibility = string.IsNullOrEmpty(source) ? Visibility.Collapsed : Visibility.Visible;
        ThreadsSection.Visibility = Visibility.Collapsed;
        ThreadsColumn.Width = new GridLength(0);
        bool wasShowing = RecapPopup.IsOpen || _recapAway;
        SizeRecapCard();
        RecapPopup.IsOpen = false; // re-place it if it was already showing
        if (WindowState != WindowState.Minimized)
        {
            _recapAway = false;
            RecapPopup.IsOpen = true;
            if (!wasShowing) SlideIn();
        }
        else _recapAway = true; // it shows when you come back to Earmark
        if (!wasShowing && _settings.RecapChime) Chime.Play();
    }

    /// <summary>Rises a little and fades in, so it's noticed without jumping out.</summary>
    void SlideIn()
    {
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        RecapSlide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new System.Windows.Media.Animation.DoubleAnimation(28, 0, TimeSpan.FromMilliseconds(420)) { EasingFunction = ease });
        RecapCard.BeginAnimation(OpacityProperty,
            new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)));
    }

    void ShowThreads(Recap threads)
    {
        ThreadsChapter.Text = "Up next: " + threads.Chapter;
        RecapText.Render(ThreadsBody, threads.Summary, RecapTerms);
        ThreadsSection.Visibility = Visibility.Visible;
        ThreadsColumn.Width = new GridLength(1, GridUnitType.Star);
        Nudge(RecapPopup);
    }

    // ───────────────────────── recaps panel ─────────────────────────

    void UpdateRecapsPanel()
    {
        var backend = Backend; // (while it rests after a usage limit, the status line says so)
        AiMissing.Visibility = backend == null ? Visibility.Visible : Visibility.Collapsed;
        AiReady.Visibility = backend != null ? Visibility.Visible : Visibility.Collapsed;
        RecapsToggle.IsChecked = _settings.RecapsEnabled;
        ThreadsToggle.IsChecked = _settings.ThreadsEnabled;
        ChimeToggle.IsChecked = _settings.RecapChime;
        WholeBookToggle.IsChecked = CatalogWholeBook;
        RecapEngineInfo.Text = backend == null ? "" : EngineText(backend);
        SignInAiBtn.Content = backend == null ? "Sign in" : "Sign in to " + backend.Name;
        var stories = _chapters?.Where(IsStoryChapter).ToList();
        int done = stories?.Count(c => FindRecap(c) != null) ?? 0;
        RecapsInfo.Text = stories == null
            ? "Chapters load with the book."
            : $"{done} of {stories.Count} chapters recapped. Each chapter is looked up online; if it can't be found, your Lyrics transcript is used."
              + (CatalogStatus is { } status ? "\n" + status : "");
        UpdateAiSetup();
        UpdateRecapsTab();
        UpdateCatchUp();
    }

    void RecapsBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshRecapList(ChapterIndexAt(DisplayTime));
        UpdateRecapsPanel();
        RecapsPanel.PlacementTarget = RecapsBtn;
        RecapsPanel.IsOpen = !RecapsPanel.IsOpen;
    }

    void RecapsToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.RecapsEnabled = RecapsToggle.IsChecked == true;
        _settings.Save();
    }

    void ThreadsToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.ThreadsEnabled = ThreadsToggle.IsChecked == true;
        _settings.Save();
    }

    /// <summary>
    /// "Recap so far": the part of this chapter you've heard, from your transcript. Without a transcript it shows
    /// the last chapter you finished (looked up online), since a web summary of this one would give away the rest of it.
    /// </summary>
    // ───────────── Recap so far: the story up to here, and a recap of every earlier chapter ─────────────

    async void RecapNow_Click(object sender, RoutedEventArgs e)
    {
        var backend = RunnableBackend;
        if (backend == null)
        {
            if (AiRestingText is { } resting) ShowRecapPopup("Recap so far", resting, null);
            return;
        }
        RecapsPanel.IsOpen = false;
        _threadsPopupFor = null;
        if (_chapters == null)
        {
            ShowRecapPopup("Recap so far", "The chapter list hasn't loaded yet. Try again once the book is playing.", null);
            return;
        }
        int i = ChapterIndexAt(DisplayTime);
        var current = i >= 0 ? _chapters[i] : null;
        var lastHeard = i > 0 ? StoryChapterFrom(i - 1, -1) : null;
        if (current == null || lastHeard == null)
        {
            ShowRecapPopup("Recap so far", "You're at the start of the book: nothing to recap yet.", null);
            return;
        }

        // Every chapter gets its own recap too, in the background (they fill in on the Recaps tab).
        PumpCatalog(force: true);

        string title = $"The story so far (through {ChapterName(lastHeard)})";
        if (FindStory(current) is { } kept) // (kept up to date as you listen: no waiting)
        {
            ShowRecapPopup(title, kept.Summary, kept.Source);
            return;
        }
        RecapNowBtn.IsEnabled = RecapsTabNowBtn.IsEnabled = false;
        try
        {
            // With recaps saved for (nearly) every earlier chapter, write it from those: no web research, so much quicker.
            var stories = _chapters.Take(i).Where(IsStoryChapter).ToList();
            var saved = stories.Select(FindRecap).OfType<Recap>().ToList();
            if (stories.Count > 0 && saved.Count >= stories.Count * 0.8)
            {
                ShowRecapPopup(title, "Writing it from your chapter recaps…", null);
                var info = InfoFor(current);
                var text = await ClaudeRecaps.StoryFromRecapsAsync(backend, info.Book, info.Author, saved, _recapCts.Token);
                if (text.Length >= 60)
                {
                    StoreStory(new Recap(ChapterName(lastHeard), current.Start, text, $"From {saved.Count} chapter recaps"));
                    ShowRecapPopup(title, text, $"From your recaps of {saved.Count} chapters");
                    PlaybackLog.Write($"recap so far: from {saved.Count} chapter recaps (through '{ChapterName(lastHeard)}')");
                    return;
                }
            }

            ShowRecapPopup(title, "Looking it up online… this takes about a minute.", null);
            var story = await ClaudeRecaps.StorySoFarAsync(backend, InfoFor(current), Label(lastHeard),
                EarlierRecaps(current, 8), _recapCts.Token);
            if (story != null)
                StoreStory(new Recap(ChapterName(lastHeard), current.Start, story.Text,
                    story.Sources.Count > 0 ? "From " + string.Join(", ", story.Sources) : "From the web"));
            ShowRecapPopup(title, story?.Text
                ?? "Couldn't find a summary of this book online. The recaps of each earlier chapter are filling in on the Recaps tab.",
                story == null ? null : story.Sources.Count > 0 ? "From " + string.Join(", ", story.Sources) : "From the web");
            PlaybackLog.Write($"recap so far: {(story == null ? "nothing online" : "found")} (through '{ChapterName(lastHeard)}')");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RestAi(ex);
            ShowRecapPopup(title, "Couldn't get the story so far: " + ex.Message, null);
        }
        finally
        {
            RecapNowBtn.IsEnabled = true;
            UpdateRecapsTab();
        }
    }

    void RecapPopupClose_Click(object sender, RoutedEventArgs e)
    {
        _recapAway = false;
        RecapPopup.IsOpen = false;
    }

    void ChimeToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.RecapChime = ChimeToggle.IsChecked == true;
        _settings.Save();
        if (_settings.RecapChime) Chime.Play(); // what it sounds like
    }
}
