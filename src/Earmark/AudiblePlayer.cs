using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Earmark;

/// <summary>A cookie copied from one browser profile to another.</summary>
sealed record CookieCopy(string Name, string Value, string Domain, string Path, bool HttpOnly, bool Secure,
    CoreWebView2CookieSameSiteKind SameSite, DateTime? Expires);

/// <summary>
/// Audible's web player (what you hear), in a browser process, a window and a thread of its own.
///
/// Opening a book far in stalls the browser that plays it for 10-20 seconds. While that browser was Earmark's own
/// and its page sat inside Earmark's window, Windows held back all of Earmark's mouse and keyboard input until the
/// stall ended (a window and the browser window inside it share one input queue). Here the page sits in a window
/// of its own on its own thread, so a stall can only hold up that window. The window stays open but off-screen
/// (set up like the read-ahead player, whose loads never stalled), until you ask to see Audible's own page.
///
/// Created once and kept for the whole session: opening a book navigates it, closing one blanks it. Call it on
/// Earmark's UI thread; the work runs on the player's thread and every event comes back on the UI thread.
/// </summary>
sealed class AudiblePlayer : IDisposable
{
    const double OffScreen = -32000;

    readonly Dispatcher _ui;
    Dispatcher _own = null!;
    // The player thread's own:
    Window? _window;
    WebView2? _view;
    CoreWebView2? _core;
    bool _closing, _onScreen;
    StateReport? _pendingState; // the latest status report not yet handed to Earmark's window
    sealed record StateReport(string? Source, string Json);

    public int BrowserProcessId { get; private set; }
    /// <summary>The page's address (as of its last completed navigation, or the book last opened).</summary>
    public string? Source { get; private set; }
    /// <summary>Audible's page is up on screen in its own window.</summary>
    public bool PageShowing { get; private set; }
    /// <summary>Its browser is gone; start another.</summary>
    public bool Dead { get; private set; }

    /// <summary>A message from the page: (the page's address, its JSON).</summary>
    public event Action<string?, string>? Message;
    public event Action<string>? Navigated;
    public event Action? CloseRequested;
    public event Action<string?>? LinkRequested;
    /// <summary>You closed Audible's page window (it's only hidden: it's what you're listening to).</summary>
    public event Action? PageHidden;
    public event Action<string>? Failed;

    AudiblePlayer(Dispatcher ui) => _ui = ui;

    public static async Task<AudiblePlayer> StartAsync(string userDataFolder, string browserArgs, string script)
    {
        var player = new AudiblePlayer(Dispatcher.CurrentDispatcher);
        var started = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.UnhandledException += (_, e) =>
            {
                PlaybackLog.Write("audible player: " + e.Exception.Message);
                e.Handled = true;
            };
            started.SetResult(dispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Audible player" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        player._own = await started.Task;
        try
        {
            await player._own.InvokeAsync(() => player.CreateAsync(userDataFolder, browserArgs, script)).Task.Unwrap();
        }
        catch
        {
            player.Dispose();
            throw;
        }
        return player;
    }

    // On the player's thread.
    async Task CreateAsync(string userDataFolder, string browserArgs, string script)
    {
        var env = await MainWindow.CreateEnvironmentAsync(userDataFolder, browserArgs);
        var view = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(18, 18, 18) };
        var window = new Window
        {
            Title = "Audible — Earmark",
            Content = view,
            Width = 1100,
            Height = 800,
            Background = new SolidColorBrush(Color.FromRgb(18, 18, 18)),
            WindowStartupLocation = WindowStartupLocation.Manual,
            // Off-screen and out of the taskbar and Alt+Tab, but open: the page counts as visible.
            Left = OffScreen,
            Top = OffScreen,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        try { window.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/earmark.ico")); }
        catch { }
        window.Closing += (_, e) =>
        {
            if (_closing) return;
            e.Cancel = true; // closing Audible's page only puts it away
            MoveOff();
            ToUi(() =>
            {
                PageShowing = false;
                PageHidden?.Invoke();
            });
        };
        // Windows can move an off-screen window back on when your displays change: put it back.
        window.LocationChanged += (_, _) =>
        {
            if (!_onScreen && !_closing && (window.Left > OffScreen + 1 || window.Top > OffScreen + 1)) MoveOff();
        };
        _window = window;
        _view = view;
        window.Show();
        await view.EnsureCoreWebView2Async(env);

        var core = view.CoreWebView2;
        _core = core;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = true;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
        // Backstop for pages the startup script didn't reach: the script checks it isn't already running.
        core.DOMContentLoaded += async (_, _) =>
        {
            try { await core.ExecuteScriptAsync(script); } catch { }
        };
        core.WebMessageReceived += (_, e) =>
        {
            string json = e.WebMessageAsJson;
            string? source = e.Source;
            if (json.Contains("\"type\":\"state\"", StringComparison.Ordinal))
            {
                // Status reports: only the latest matters. However fast the page sends them, Earmark's window gets
                // at most one waiting at a time (a flood of them once froze it).
                if (Interlocked.Exchange(ref _pendingState, new StateReport(source, json)) != null) return;
                ToUi(() =>
                {
                    if (Interlocked.Exchange(ref _pendingState, null) is { } latest) Message?.Invoke(latest.Source, latest.Json);
                });
                return;
            }
            ToUi(() => Message?.Invoke(source, json));
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            string? uri = e.Uri;
            ToUi(() => LinkRequested?.Invoke(uri));
        };
        core.WindowCloseRequested += (_, _) => ToUi(() => CloseRequested?.Invoke());
        core.NavigationCompleted += (_, e) =>
        {
            if (!e.IsSuccess) return;
            string source = core.Source;
            ToUi(() =>
            {
                Source = source;
                Navigated?.Invoke(source);
            });
        };
        core.ProcessFailed += (_, e) =>
        {
            var kind = e.ProcessFailedKind;
            ToUi(() =>
            {
                if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited) Dead = true;
                Failed?.Invoke(kind.ToString());
            });
        };
        BrowserProcessId = (int)core.BrowserProcessId;
    }

    /// <summary>Reads every cookie of the signed-in profile (on the UI thread, from Earmark's library).</summary>
    public static async Task<List<CookieCopy>> ReadCookiesAsync(CoreWebView2 from)
    {
        var list = new List<CookieCopy>();
        foreach (var c in await from.CookieManager.GetCookiesAsync(""))
            list.Add(new CookieCopy(c.Name, c.Value, c.Domain, c.Path, c.IsHttpOnly, c.IsSecure, c.SameSite,
                c.IsSession ? null : c.Expires));
        return list;
    }

    /// <summary>Opens a book's player page, signed in with <paramref name="cookies"/> (from Earmark's library).</summary>
    public void Open(string url, IReadOnlyList<CookieCopy> cookies)
    {
        Source = url;
        OnOwn(core =>
        {
            var manager = core.CookieManager;
            foreach (var c in cookies)
            {
                try
                {
                    var cookie = manager.CreateCookie(c.Name, c.Value, c.Domain, c.Path);
                    cookie.IsHttpOnly = c.HttpOnly;
                    cookie.IsSecure = c.Secure;
                    cookie.SameSite = c.SameSite;
                    if (c.Expires is DateTime expires) cookie.Expires = expires;
                    manager.AddOrUpdateCookie(cookie);
                }
                catch { /* one odd cookie mustn't stop the book */ }
            }
            core.Navigate(url);
        });
    }

    /// <summary>Unloads the book (Audible stops; its page saves your spot as it goes).</summary>
    public void Blank()
    {
        Source = null;
        OnOwn(core => core.Navigate("about:blank"));
    }

    public void Post(string json) => OnOwn(core => core.PostWebMessageAsJson(json));

    /// <summary>Signs it out (with Earmark's library).</summary>
    public Task ClearDataAsync()
    {
        if (Dead) return Task.CompletedTask;
        return _own.InvokeAsync(async () =>
        {
            if (_core != null && !_closing) await _core.Profile.ClearBrowsingDataAsync();
        }).Task.Unwrap();
    }

    /// <summary>Shows Audible's own page in its window, over <paramref name="over"/> (Earmark's window).</summary>
    public void ShowPage(Rect over)
    {
        PageShowing = true;
        OnOwn(_ =>
        {
            var w = _window!;
            _onScreen = true; // first: moving it on-screen mustn't count as Windows moving it
            double width = Math.Max(900, over.Width - 80), height = Math.Max(640, over.Height - 80);
            w.Width = width;
            w.Height = height;
            w.Left = over.Left + (over.Width - width) / 2;
            w.Top = over.Top + (over.Height - height) / 2;
            w.ShowInTaskbar = true;
            w.Activate();
            // You clicked in Earmark, so Earmark may hand its window the foreground.
            var handle = new WindowInteropHelper(w).Handle;
            ToUi(() => SetForegroundWindow(handle));
        });
    }

    public void HidePage()
    {
        PageShowing = false;
        OnOwn(_ => MoveOff());
    }

    // On the player's thread.
    void MoveOff()
    {
        if (_window is not { } w) return;
        _onScreen = false;
        w.ShowInTaskbar = false;
        w.Left = OffScreen;
        w.Top = OffScreen;
        w.Width = 1100;
        w.Height = 800;
    }

    void OnOwn(Action<CoreWebView2> action)
    {
        if (Dead) return;
        _own.InvokeAsync(() =>
        {
            if (_closing || _core == null) return;
            try { action(_core); }
            catch (Exception ex) { PlaybackLog.Write("audible player: " + ex.Message); }
        });
    }

    void ToUi(Action action) => _ui.InvokeAsync(action);

    public void Dispose()
    {
        if (_own == null) return;
        _own.InvokeAsync(() =>
        {
            _closing = true;
            try { _view?.Dispose(); } catch { }
            try { _window?.Close(); } catch { }
            Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
        });
    }

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);
}
