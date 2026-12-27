using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Threading;
using DevCtl.UI.Motion;

namespace DevCtl.UI.Themes.Observatory;

/// <summary>
/// WPF port of KD Observatory's GlyphScramble effect:
/// cycles characters through technical ASCII glyphs over ~280ms before locking left-to-right.
/// </summary>
public static class GlyphScramble
{
    private const string Glyphs = " .:-=+*#%@/_[]";
    private static readonly Random Rng = new();
    private static readonly Dictionary<TextBlock, DispatcherTimer> ActiveTimers = new();

    public static void Run(TextBlock target, string finalText, int durationMs = 280)
    {
        if (target is null) return;
        Stop(target);

        if (!MotionService.EffectiveEnabled || string.IsNullOrEmpty(finalText))
        {
            target.Text = finalText;
            return;
        }

        var sw = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(22) };
        timer.Tick += (_, _) =>
        {
            var progress = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / Math.Max(60, durationMs));
            var locked = (int)Math.Floor(progress * finalText.Length);

            var chars = new char[finalText.Length];
            for (int i = 0; i < finalText.Length; i++)
            {
                var ch = finalText[i];
                if (ch == ' ' || i < locked)
                    chars[i] = ch;
                else
                    chars[i] = Glyphs[Rng.Next(Glyphs.Length)];
            }

            target.Text = new string(chars);

            if (progress >= 1.0)
            {
                target.Text = finalText;
                Stop(target);
            }
        };

        ActiveTimers[target] = timer;
        timer.Start();
    }

    public static void Stop(TextBlock target)
    {
        if (ActiveTimers.TryGetValue(target, out var existing))
        {
            existing.Stop();
            ActiveTimers.Remove(target);
        }
    }
}
