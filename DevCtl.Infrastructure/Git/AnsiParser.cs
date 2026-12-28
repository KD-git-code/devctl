using System.Text;
using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Core.Security;

namespace DevCtl.Infrastructure.Git;

/// <summary>
/// Converts git-delta / git ANSI SGR color sequences into structured, secret-redacted
/// native spans for dark-charcoal WPF rendering (zero WebView2 overhead).
/// </summary>
public static partial class AnsiParser
{
    private static readonly string[] Basic16 =
    {
        "#1E1D22", // 0 black
        "#D46A74", // 1 red (restrained crimson)
        "#68B480", // 2 green (sage)
        "#DDA355", // 3 yellow (warm amber)
        "#74A1C8", // 4 blue (Vector steel-blue)
        "#B986C4", // 5 magenta (muted lavender)
        "#5CB4AC", // 6 cyan (Meridian teal)
        "#E6E1DA", // 7 white
        "#6C6870", // 8 bright black (muted)
        "#E57C86", // 9 bright red
        "#7DC994", // 10 bright green
        "#E8B56C", // 11 bright yellow
        "#8EB9DE", // 12 bright blue
        "#CCA0D6", // 13 bright magenta
        "#74CAC2", // 14 bright cyan
        "#F5F2ED"  // 15 bright white
    };

    public static IReadOnlyList<AnsiLine> ParseRedacted(string? rawAnsiText)
    {
        if (string.IsNullOrEmpty(rawAnsiText))
            return Array.Empty<AnsiLine>();

        var redacted = SecretRedactor.Redact(rawAnsiText);
        var lines = redacted.Replace("\r\n", "\n").Split('\n');
        var result = new List<AnsiLine>(lines.Length);

        foreach (var line in lines)
            result.Add(ParseLine(line));

        return result;
    }

    private static AnsiLine ParseLine(string line)
    {
        var spans = new List<AnsiSpan>();
        var plain = new StringBuilder(line.Length);

        string? fg = null, bg = null;
        bool bold = false, dim = false, italic = false;
        int pos = 0;

        foreach (Match m in AnsiSeqRegex().Matches(line))
        {
            if (m.Index > pos)
            {
                var text = line[pos..m.Index];
                plain.Append(text);
                spans.Add(new AnsiSpan(text, fg, bg, bold, dim, italic));
            }

            if (m.Groups["sgr"].Success)
                ApplySgr(m.Groups["sgr"].Value, ref fg, ref bg, ref bold, ref dim, ref italic);

            pos = m.Index + m.Length;
        }

        if (pos < line.Length)
        {
            var tail = line[pos..];
            plain.Append(tail);
            spans.Add(new AnsiSpan(tail, fg, bg, bold, dim, italic));
        }

        return new AnsiLine(spans, plain.ToString());
    }

    private static void ApplySgr(string codeStr, ref string? fg, ref string? bg, ref bool bold, ref bool dim, ref bool italic)
    {
        if (string.IsNullOrEmpty(codeStr))
        {
            fg = null; bg = null; bold = false; dim = false; italic = false;
            return;
        }

        var parts = codeStr.Split(';');
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out int c)) continue;

            if (c == 0) { fg = null; bg = null; bold = false; dim = false; italic = false; }
            else if (c == 1) bold = true;
            else if (c == 2) dim = true;
            else if (c == 3) italic = true;
            else if (c == 22) { bold = false; dim = false; }
            else if (c == 23) italic = false;
            else if (c >= 30 && c <= 37) fg = Basic16[c - 30];
            else if (c == 39) fg = null;
            else if (c >= 40 && c <= 47) bg = DarkenBg(Basic16[c - 40]);
            else if (c == 49) bg = null;
            else if (c >= 90 && c <= 97) fg = Basic16[c - 90 + 8];
            else if (c >= 100 && c <= 107) bg = DarkenBg(Basic16[c - 100 + 8]);
            else if ((c == 38 || c == 48) && i + 1 < parts.Length && int.TryParse(parts[i + 1], out int mode))
            {
                bool isFg = c == 38;
                if (mode == 5 && i + 2 < parts.Length && int.TryParse(parts[i + 2], out int idx))
                {
                    var hex = Color256ToHex(idx);
                    if (isFg) fg = hex; else bg = hex;
                    i += 2;
                }
                else if (mode == 2 && i + 4 < parts.Length
                         && int.TryParse(parts[i + 2], out int r)
                         && int.TryParse(parts[i + 3], out int g)
                         && int.TryParse(parts[i + 4], out int b))
                {
                    var hex = $"#{Math.Clamp(r, 0, 255):X2}{Math.Clamp(g, 0, 255):X2}{Math.Clamp(b, 0, 255):X2}";
                    if (isFg) fg = hex; else bg = hex;
                    i += 4;
                }
            }
        }
    }

    private static string DarkenBg(string hex)
        => hex switch
        {
            "#D46A74" or "#E57C86" => "#381B1F",
            "#68B480" or "#7DC994" => "#183324",
            "#74A1C8" or "#8EB9DE" => "#1B2A38",
            _ => "#25232A"
        };

    private static string Color256ToHex(int idx)
    {
        if (idx < 0) return "#E6E1DA";
        if (idx < 16) return Basic16[idx];
        if (idx < 232)
        {
            int n = idx - 16;
            int r = n / 36;
            int g = (n / 6) % 6;
            int b = n % 6;
            int[] levels = { 0, 95, 135, 175, 215, 255 };
            return $"#{levels[r]:X2}{levels[g]:X2}{levels[b]:X2}";
        }
        int gray = 8 + (idx - 232) * 10;
        gray = Math.Clamp(gray, 0, 255);
        return $"#{gray:X2}{gray:X2}{gray:X2}";
    }

    // Matches SGR (\x1b[...m) or strips any other CSI/OSC control sequences safely
    [GeneratedRegex(@"\x1B\[(?<sgr>[0-9;]*)m|\x1B\[[0-9;?]*[A-Za-z]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)", RegexOptions.Compiled)]
    private static partial Regex AnsiSeqRegex();
}
