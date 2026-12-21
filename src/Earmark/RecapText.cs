using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Earmark;

/// <summary>A name, place or term to mark in recap text, with what its tooltip says.</summary>
sealed record RecapTerm(string Text, string Kind, string Tip);

/// <summary>
/// Shows recap text with the book's characters in bold, places in italics and its own terms dotted-underlined, each
/// with a short tooltip, and a "Who's who:" line laid out as bold names. Used everywhere a recap is shown.
/// </summary>
static class RecapText
{
    static readonly Brush WhoLabel = Frozen(Color.FromRgb(0xB3, 0xB3, 0xB3));
    static readonly Brush Faint = Frozen(Color.FromRgb(0xB8, 0xB8, 0xC0));
    static readonly TextDecorationCollection Dotted = MakeDotted();

    static IReadOnlyList<RecapTerm>? _patternFor;
    static Regex? _pattern;
    static Dictionary<string, RecapTerm> _byText = new();

    public static void Render(TextBlock block, string? text, IReadOnlyList<RecapTerm> terms)
    {
        block.Inlines.Clear();
        if (string.IsNullOrEmpty(text)) return;
        var pattern = PatternFor(terms);
        var lines = text.Replace("\r", "").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) block.Inlines.Add(new LineBreak());
            var who = Regex.Match(lines[i], @"^\s*(who'?s who\s*:)\s*(.*)$", RegexOptions.IgnoreCase);
            if (who.Success) AddWhosWho(block, who.Groups[1].Value, who.Groups[2].Value);
            else AddMarked(block, lines[i], pattern);
        }
    }

    // "Who's who: Name (who they are); Name (…)": names in bold, each with its description as a tooltip too.
    static void AddWhosWho(TextBlock block, string label, string entries)
    {
        block.Inlines.Add(new Run(label + " ") { FontWeight = FontWeights.SemiBold, Foreground = WhoLabel });
        var parts = entries.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) block.Inlines.Add(new Run("; ") { Foreground = Faint });
            var m = Regex.Match(parts[i], @"^(.+?)\s*\((.+)\)\s*\.?$");
            if (!m.Success)
            {
                block.Inlines.Add(new Run(parts[i]) { FontWeight = FontWeights.Bold });
                continue;
            }
            var name = new Run(m.Groups[1].Value.Trim()) { FontWeight = FontWeights.Bold };
            Tip(name, m.Groups[2].Value.Trim());
            block.Inlines.Add(name);
            block.Inlines.Add(new Run(" (" + m.Groups[2].Value.Trim() + ")") { Foreground = Faint });
        }
    }

    static void AddMarked(TextBlock block, string line, Regex? pattern)
    {
        if (pattern == null)
        {
            block.Inlines.Add(new Run(line));
            return;
        }
        int at = 0;
        foreach (Match m in pattern.Matches(line))
        {
            if (m.Index > at) block.Inlines.Add(new Run(line[at..m.Index]));
            var run = new Run(m.Value);
            if (_byText.TryGetValue(m.Value, out var term))
            {
                switch (term.Kind)
                {
                    case "character": run.FontWeight = FontWeights.Bold; break;
                    case "place": run.FontStyle = FontStyles.Italic; break;
                    default: run.TextDecorations = Dotted; break;
                }
                Tip(run, term.Tip);
            }
            block.Inlines.Add(run);
            at = m.Index + m.Length;
        }
        if (at < line.Length) block.Inlines.Add(new Run(line[at..]));
    }

    static void Tip(Run run, string tip)
    {
        if (tip.Length == 0) return;
        run.ToolTip = tip;
        ToolTipService.SetInitialShowDelay(run, 250);
    }

    /// <summary>One pattern for all the terms (longest first, whole words), rebuilt only when the terms change.</summary>
    static Regex? PatternFor(IReadOnlyList<RecapTerm> terms)
    {
        if (ReferenceEquals(terms, _patternFor)) return _pattern;
        _patternFor = terms;
        _byText = new Dictionary<string, RecapTerm>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            _byText.TryAdd(term.Text, term);
            // A term may start a sentence ("Daysdeath came…").
            if (term.Kind == "term" && term.Text.Length > 1 && char.IsLower(term.Text[0]))
                _byText.TryAdd(char.ToUpperInvariant(term.Text[0]) + term.Text[1..], term);
        }
        if (_byText.Count == 0)
            return _pattern = null;
        var alternatives = _byText.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape);
        _pattern = new Regex(@"(?<![\p{L}\p{N}])(?:" + string.Join("|", alternatives) + @")(?![\p{L}\p{N}])",
            RegexOptions.CultureInvariant);
        return _pattern;
    }

    static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    static TextDecorationCollection MakeDotted()
    {
        var pen = new Pen(Frozen(Color.FromRgb(0xA0, 0xA0, 0xA8)), 1) { DashStyle = DashStyles.Dot };
        pen.Freeze();
        var decorations = new TextDecorationCollection { new TextDecoration(TextDecorationLocation.Underline, pen, 1.5,
            TextDecorationUnit.FontRecommended, TextDecorationUnit.FontRecommended) };
        decorations.Freeze();
        return decorations;
    }
}
