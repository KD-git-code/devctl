using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DevCtl.Cli;

internal static class ConsoleUi
{
    private const int STD_OUTPUT_HANDLE = -11;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    private static readonly Regex AnsiRegex = new(@"\x1B\[[0-9;]*m", RegexOptions.Compiled);

    public static bool UseColor { get; private set; }

    public static void Init()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var noColor = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
        UseColor = !noColor && !Console.IsOutputRedirected;

        if (UseColor && OperatingSystem.IsWindows())
        {
            try
            {
                var handle = GetStdHandle(STD_OUTPUT_HANDLE);
                if (GetConsoleMode(handle, out uint mode))
                    SetConsoleMode(handle, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
            }
            catch { }
        }
    }

    public static string Style(string text, string ansiCode)
        => UseColor ? $"\x1b[{ansiCode}m{text}\x1b[0m" : text;

    public static string Bold(string s) => Style(s, "1");
    public static string Dim(string s) => Style(s, "2");
    public static string Muted(string s) => Style(s, "90");
    public static string Accent(string s) => Style(s, "1;38;2;200;125;85");    // Forge Copper
    public static string Secondary(string s) => Style(s, "38;2;110;155;194");  // Vector Steel-Blue
    public static string Cyan(string s) => Style(s, "38;2;82;166;158");        // Meridian Teal
    public static string Green(string s) => Style(s, "38;2;95;168;118");       // Restrained Olive-Sage
    public static string Yellow(string s) => Style(s, "38;2;212;155;75");      // Warm Amber
    public static string Red(string s) => Style(s, "38;2;201;95;106");         // Muted Crimson
    public static string White(string s) => Style(s, "38;2;242;239;234");      // Warm Off-White

    public static string StripAnsi(string s) => AnsiRegex.Replace(s, "");
    public static int VisibleLen(string s) => StripAnsi(s).Length;

    public static string Truncate(string s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= maxLen ? s : s[..Math.Max(1, maxLen - 1)] + "…";
    }

    public static string PadVisibleRight(string styled, int width)
    {
        var pad = width - VisibleLen(styled);
        return pad > 0 ? styled + new string(' ', pad) : styled;
    }

    public static string PadVisibleLeft(string styled, int width)
    {
        var pad = width - VisibleLen(styled);
        return pad > 0 ? new string(' ', pad) + styled : styled;
    }

    public static void Banner(string title, string? subtitle = null)
    {
        Console.WriteLine();
        var badge = UseColor
            ? "\x1b[1;38;2;18;18;20;48;2;200;125;85m DEVCTL // FORGE \x1b[0m"
            : "[DEVCTL // FORGE]";
        Console.Write($"  {badge}  {Bold(White(title))}");
        if (!string.IsNullOrWhiteSpace(subtitle))
            Console.Write($"  {Muted("·  " + subtitle)}");
        Console.WriteLine("\n");
    }

    public static string Bar(double percent, int width = 18, double warnAt = 75, double failAt = 85)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        var filled = (int)Math.Round(clamped / 100.0 * width);
        var empty = width - filled;
        var fillStr = new string('█', filled);
        var emptyStr = new string('░', empty);
        var coloredFill = clamped >= failAt ? Red(fillStr)
            : clamped >= warnAt ? Yellow(fillStr)
            : Accent(fillStr);
        return coloredFill + Muted(emptyStr);
    }

    public static void PrintTable(string[] headers, List<string[]> rows, bool[]? rightAlign = null)
    {
        int cols = headers.Length;
        var widths = new int[cols];
        for (int c = 0; c < cols; c++)
            widths[c] = VisibleLen(headers[c]);

        foreach (var r in rows)
        {
            for (int c = 0; c < Math.Min(cols, r.Length); c++)
                widths[c] = Math.Max(widths[c], VisibleLen(r[c]));
        }

        string HRule(string left, string mid, string right)
        {
            var sb = new StringBuilder("  ").Append(left);
            for (int c = 0; c < cols; c++)
            {
                sb.Append(new string('─', widths[c] + 2));
                sb.Append(c == cols - 1 ? right : mid);
            }
            return Muted(sb.ToString());
        }

        Console.WriteLine(HRule("╭", "┬", "╮"));

        // Header row
        Console.Write("  " + Muted("│"));
        for (int c = 0; c < cols; c++)
        {
            var cell = Bold(Secondary(headers[c]));
            var padded = (rightAlign is not null && rightAlign[c])
                ? PadVisibleLeft(cell, widths[c])
                : PadVisibleRight(cell, widths[c]);
            Console.Write($" {padded} " + Muted("│"));
        }
        Console.WriteLine();
        Console.WriteLine(HRule("├", "┼", "┤"));

        foreach (var r in rows)
        {
            Console.Write("  " + Muted("│"));
            for (int c = 0; c < cols; c++)
            {
                var raw = c < r.Length ? r[c] : "";
                var padded = (rightAlign is not null && rightAlign[c])
                    ? PadVisibleLeft(raw, widths[c])
                    : PadVisibleRight(raw, widths[c]);
                Console.Write($" {padded} " + Muted("│"));
            }
            Console.WriteLine();
        }

        Console.WriteLine(HRule("╰", "┴", "╯"));
    }

    public static string RelativeTime(DateTime utc)
    {
        if (utc == default) return "—";
        var diff = DateTime.UtcNow - utc.ToUniversalTime();
        if (diff.TotalMinutes < 1) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        if (diff.TotalDays < 14) return $"{(int)diff.TotalDays}d ago";
        return utc.ToLocalTime().ToString("yyyy-MM-dd");
    }
}
