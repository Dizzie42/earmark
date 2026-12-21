using System.IO;

namespace Earmark.Lyrics;

/// <summary>The AI apps Earmark can use for recaps.</summary>
public enum AiKind { Claude, Codex }

/// <summary>
/// One AI app: what it is, what plan it needs, how to install it (its maker's official installer only) and how to
/// sign in. Earmark runs it in the background, signed in to the user's own account.
/// </summary>
/// <param name="Key">Settings name: claude or codex.</param>
/// <param name="FreeNote">For apps with a free plan: what that plan's small limits mean here (shown as a warning).</param>
/// <param name="Install">PowerShell that installs it (shown in a window the user watches).</param>
/// <param name="SignIn">PowerShell that signs in (run after installing, or from "Sign in").</param>
public sealed record AiApp(AiKind Kind, string Key, string Name, string Maker, string Plan, string? FreeNote,
    string Install, string SignIn, string[] Files, string[] Folders);

static class AiApps
{
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string Roaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    // (After an install, the new PATH isn't in that window yet: reload it, then sign in.)
    const string ReloadPath =
        "$env:Path = [Environment]::GetEnvironmentVariable('Path','User') + ';' + [Environment]::GetEnvironmentVariable('Path','Machine')\n";

    public static readonly AiApp Claude = new(AiKind.Claude, "claude", "Claude Code", "Anthropic",
        "Needs a paid Claude plan (Pro, Max, Team or Enterprise). Best results.", null,
        Install: "irm https://claude.ai/install.ps1 | iex\n",
        SignIn: ReloadPath +
                "Write-Host 'Sign in to Claude Code with your Claude account below. When you see its prompt, close this window and click Check again in Earmark.' -ForegroundColor Cyan\n" +
                "claude\n",
        Files: new[] { "claude.exe", "claude.cmd" },
        Folders: new[]
        {
            Path.Combine(Home, ".local", "bin"),
            Path.Combine(Local, "Microsoft", "WinGet", "Links"),
            Path.Combine(Roaming, "npm"),
            Path.Combine(Home, "scoop", "shims"),
            Path.Combine(Local, "Programs", "claude"),
        });

    public static readonly AiApp Codex = new(AiKind.Codex, "codex", "Codex", "OpenAI",
        "Works with any ChatGPT plan, including Free.",
        "On ChatGPT Free and Go, Codex's limits are small, so Earmark only looks up the chapters near where you are, a few at a time. A full book needs a paid plan (Plus or higher).",
        Install: "irm https://chatgpt.com/codex/install.ps1 | iex\n",
        SignIn: ReloadPath +
                "Write-Host 'Sign in to Codex with your ChatGPT account in the browser that opens. Then close this window and click Check again in Earmark.' -ForegroundColor Cyan\n" +
                "codex login\n",
        Files: new[] { "codex.exe", "codex.cmd" },
        Folders: new[]
        {
            Path.Combine(Home, ".codex", "bin"),
            Path.Combine(Local, "Programs", "OpenAI", "Codex", "bin"),
            Path.Combine(Local, "Microsoft", "WinGet", "Links"),
            Path.Combine(Roaming, "npm"),
            Path.Combine(Home, "scoop", "shims"),
        });

    public static IReadOnlyList<AiApp> All { get; } = new[] { Claude, Codex };

    public static AiApp For(AiKind kind) => kind == AiKind.Codex ? Codex : Claude;

    public static AiApp? ForKey(string? key) => All.FirstOrDefault(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Where the app is installed: its usual install folders, then anywhere on PATH (including PATH changes made since
    /// Earmark started). Claude Code may also live inside WSL. Null if it isn't installed.
    /// </summary>
    public static Task<string?> FindAsync(AiApp app) => Task.Run(async () =>
    {
        var folders = new List<string>(app.Folders);
        foreach (var path in new[]
        {
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
        })
            folders.AddRange((path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(f => Environment.ExpandEnvironmentVariables(f.Trim('"'))));

        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var name in app.Files)
            {
                try
                {
                    var candidate = Path.Combine(folder, name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }

        return app.Kind == AiKind.Claude ? await ClaudeRecaps.FindInWslAsync() : null;
    });
}
