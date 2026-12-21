using System.Windows;
using System.Windows.Media;
using Earmark.Lyrics;

namespace Earmark;

/// <summary>
/// Which AI app writes recaps: whatever is installed on this PC (Claude Code or Codex), signed in to the user's own
/// account. The AI setup card lists them: tick the ones to install (their makers' official installers, in a window the
/// user watches), sign in, and pick which one to use. Free plans get a warning, and Earmark looks up only the
/// chapters near where you are for them. If a plan's usage limit is hit, Earmark rests and tries again later.
/// </summary>
public partial class MainWindow
{
    readonly Dictionary<AiKind, string> _aiFound = new();
    readonly HashSet<AiKind> _aiChosen = new();   // ticked in the setup card, to install
    DateTime _aiRestUntil;                         // after a usage-limit answer: no AI runs until then

    /// <summary>The AI app recaps use: the one you picked, else the first one installed (Claude Code, then Codex).</summary>
    AiApp? ActiveAi =>
        AiApps.ForKey(_settings.AiApp) is { } picked && _aiFound.ContainsKey(picked.Kind) ? picked
        : AiApps.All.FirstOrDefault(app => _aiFound.ContainsKey(app.Kind));

    /// <summary>How recaps are written; null when there's no AI app.</summary>
    AiBackend? Backend =>
        ActiveAi is { } app && _aiFound.TryGetValue(app.Kind, out var path) ? new AiBackend(app.Kind, path, _settings.RecapModel) : null;

    bool AiResting => DateTime.UtcNow < _aiRestUntil;

    /// <summary>The AI app to run now: none while it rests after a usage limit.</summary>
    AiBackend? RunnableBackend => AiResting ? null : Backend;

    /// <summary>Look up every chapter in the background, or only the ones near where you are (free plans).</summary>
    bool CatalogWholeBook => _settings.CatalogWholeBook ?? ActiveAi?.Kind != AiKind.Codex;

    string EngineText(AiBackend backend)
    {
        string plan = backend.Kind == AiKind.Codex ? "ChatGPT" : "Claude";
        return $"Using {backend.Name} on your {plan} plan: no extra charges; it counts toward that plan's usage limits."
               + (CatalogWholeBook ? "" : " Only the chapters near where you are are looked up (good for free plans).");
    }

    Task? _aiFindTask;

    /// <summary>Look for the AI apps (again). While a look is under way, this is that look.</summary>
    Task FindAisAsync() => _aiFindTask is { IsCompleted: false } ? _aiFindTask : _aiFindTask = FindAisNowAsync();

    async Task FindAisNowAsync()
    {
        CheckAiBtn.IsEnabled = AiCheckBtn.IsEnabled = false;
        try
        {
            foreach (var app in AiApps.All)
            {
                try
                {
                    var path = await AiApps.FindAsync(app);
                    if (path != null) _aiFound[app.Kind] = path;
                    else _aiFound.Remove(app.Kind);
                    PlaybackLog.Write($"ai: {app.Name} " + (path ?? "not found"));
                }
                catch (Exception ex)
                {
                    PlaybackLog.Write($"ai: looking for {app.Name} failed: {ex.Message}");
                }
            }
            _aiChosen.RemoveWhere(_aiFound.ContainsKey);
            PlaybackLog.Write("ai: recaps use " + (ActiveAi?.Name ?? "nothing (no AI app found)"));
        }
        finally
        {
            CheckAiBtn.IsEnabled = AiCheckBtn.IsEnabled = true;
            UpdateRecapsPanel();
        }
        // First run with no AI app: offer the setup once.
        if (_aiFound.Count == 0 && !_settings.AiSetupSeen)
        {
            _settings.AiSetupSeen = true;
            _settings.Save();
            ShowAiSetup();
        }
    }

    /// <summary>The AI app's plan says its usage limit is reached: rest (no recaps, lookups or stories) for a while.</summary>
    void RestAi(Exception ex)
    {
        if (ex is not AiLimitException) return;
        _aiRestUntil = DateTime.UtcNow.AddHours(1);
        _catalogPausedUntil = _aiRestUntil;
        PlaybackLog.Write($"ai: usage limit reached; trying again after {_aiRestUntil.ToLocalTime():h:mm tt}");
        UpdateRecapsPanel();
    }

    string? AiRestingText => DateTime.UtcNow < _aiRestUntil
        ? $"Your AI plan's usage limit is reached: Earmark tries again after {_aiRestUntil.ToLocalTime():h:mm tt}."
        : null;

    // ───────────── the setup card ─────────────

    /// <summary>One AI app in the setup card.</summary>
    sealed record AiRow(AiKind Kind, string Title, string Plan, string? Warning, string Status, bool Installed, bool Checked, bool InUse,
        bool Several)
    {
        public bool CanChoose => !Installed;
        public double RowOpacity => Installed ? 0.6 : 1;
        public Visibility WarnVis => Warning != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility InstalledVis => Installed ? Visibility.Visible : Visibility.Collapsed;
        public Visibility InUseVis => InUse && Several ? Visibility.Visible : Visibility.Collapsed;
        public Visibility UseVis => Installed && !InUse ? Visibility.Visible : Visibility.Collapsed;
        public Brush StatusInk => Installed ? new SolidColorBrush(Color.FromRgb(0x8F, 0xBF, 0x7F)) : new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xA4));
    }

    void ShowAiSetup()
    {
        RecapsPanel.IsOpen = false;
        AiSetupPopup.PlacementTarget = Content as UIElement;
        UpdateAiSetup();
        AiSetupPopup.IsOpen = true;
        KeepWithWindow(AiSetupPopup);
    }

    void UpdateAiSetup()
    {
        var active = ActiveAi;
        bool several = _aiFound.Count > 1;
        AiSetupList.ItemsSource = AiApps.All.Select(app =>
        {
            bool installed = _aiFound.ContainsKey(app.Kind);
            return new AiRow(app.Kind, $"{app.Name} ({app.Maker})", app.Plan, app.FreeNote is { } note ? "Free plans: " + note : null,
                installed ? "Installed ✓" + (app.Kind == active?.Kind ? " · writes your recaps" : "") : "Not installed",
                installed, installed || _aiChosen.Contains(app.Kind), app.Kind == active?.Kind, several);
        }).ToList();
        var toInstall = _aiChosen.Where(k => !_aiFound.ContainsKey(k)).ToList();
        AiInstallBtn.IsEnabled = toInstall.Count > 0;
        AiInstallBtn.Content = toInstall.Count > 1 ? $"Install {toInstall.Count} selected" : "Install selected";
        AiSetupNote.Text = AiRestingText
            ?? (_aiFound.Count == 0
                ? "Tick the ones you want, then Install selected. Each opens its maker's official installer in a PowerShell window, then asks you to sign in. When that's done, close the window and click Check again."
                : "Installed ones are greyed out. If recaps say an app isn't signed in, use its Sign in button.");
    }

    void AiSetupOpen_Click(object sender, RoutedEventArgs e) => ShowAiSetup();

    void AiSetupClose_Click(object sender, RoutedEventArgs e) => AiSetupPopup.IsOpen = false;

    void AiCheck_Click(object sender, RoutedEventArgs e) => _ = FindAisAsync();

    void AiChoice_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AiRow row || row.Installed) return;
        if (!_aiChosen.Remove(row.Kind)) _aiChosen.Add(row.Kind);
        UpdateAiSetup();
    }

    void AiUse_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AiRow row) return;
        _settings.AiApp = AiApps.For(row.Kind).Key;
        _settings.Save();
        PlaybackLog.Write("ai: recaps use " + AiApps.For(row.Kind).Name);
        UpdateRecapsPanel();
        PumpCatalog(force: true);
    }

    void AiInstall_Click(object sender, RoutedEventArgs e)
    {
        foreach (var kind in _aiChosen.Where(k => !_aiFound.ContainsKey(k)).ToList())
        {
            var app = AiApps.For(kind);
            string script =
                $"Write-Host 'Installing {app.Name} ({app.Maker}) with its official installer...' -ForegroundColor Cyan\n" +
                app.Install + "Write-Host ''\n" + app.SignIn;
            StartPowerShell(script);
            PlaybackLog.Write($"ai: installing {app.Name}");
        }
        AiSetupNote.Text = "Follow each PowerShell window: it installs, then asks you to sign in. When that's done, close it and click Check again.";
    }

    void AiSignIn_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is AiRow row) SignInAi(row.Kind);
    }

    void AiSignInActive_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveAi is { } app) SignInAi(app.Kind);
    }

    void SignInAi(AiKind kind)
    {
        if (!_aiFound.TryGetValue(kind, out var path)) return;
        if (path.StartsWith("wsl:", StringComparison.Ordinal)) // Claude Code inside WSL
            StartTerminal("wsl.exe", "-e sh -lc \"" + path[4..] + "\"");
        else
            StartPowerShell(AiApps.For(kind).SignIn);
    }

    void StartPowerShell(string script) =>
        StartTerminal("powershell.exe", "-NoExit -NoProfile -ExecutionPolicy Bypass -EncodedCommand " +
                                        Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)));

    void WholeBookToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.CatalogWholeBook = WholeBookToggle.IsChecked == true;
        _settings.Save();
        UpdateRecapsPanel();
        PumpCatalog(force: true);
    }

    /// <summary>For the test remote: a small web question through the AI app in use, logged with its answer and time.</summary>
    async Task TestAiAsync(bool web)
    {
        var backend = RunnableBackend;
        if (backend == null)
        {
            PlaybackLog.Write("ai test: no AI app" + (AiRestingText is { } resting ? " (" + resting + ")" : ""));
            return;
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var answer = await ClaudeRecaps.TestAsync(backend, web, _recapCts.Token);
            PlaybackLog.Write($"ai test ({backend.Name}, {(web ? "web" : "no web")}): {clock.Elapsed.TotalSeconds:0} s: " +
                              $"'{answer.Text}' sources=[{string.Join(", ", answer.Sources)}]");
        }
        catch (Exception ex)
        {
            RestAi(ex);
            PlaybackLog.Write($"ai test ({backend.Name}) failed after {clock.Elapsed.TotalSeconds:0} s: {ex.Message}");
        }
    }
}
