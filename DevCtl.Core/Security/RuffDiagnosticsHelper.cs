using System.Text.RegularExpressions;

namespace DevCtl.Core.Security;

public sealed record RuffDiagnosticsSummary(
    bool Detected,
    int TotalErrors,
    int SafeFixableCount,
    int UnsafeFixableCount
)
{
    public bool CanSafeAutoFix => Detected && SafeFixableCount > 0;

    public string ShortLabel => SafeFixableCount > 0
        ? $"{SafeFixableCount} safe fix{(SafeFixableCount == 1 ? "" : "es")} available"
        : TotalErrors > 0
            ? $"{TotalErrors} Ruff issue{(TotalErrors == 1 ? "" : "s")} (manual)"
            : "No Ruff issues";
}

/// <summary>
/// Deterministic analyzer for Ruff lint output (from `ruff check`, `mlbridge push --dry-run`, or `prek`).
/// Identifies strictly SAFE auto-fixable diagnostics (`[*] ... fixable with --fix`) and never recommends `--unsafe-fixes`.
/// </summary>
public static partial class RuffDiagnosticsHelper
{
    public static RuffDiagnosticsSummary Analyze(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return new RuffDiagnosticsSummary(false, 0, 0, 0);

        int totalErrors = 0;
        int safeFixable = 0;
        int unsafeFixable = 0;

        var mTotal = FoundErrorsRegex().Match(output);
        if (mTotal.Success)
            int.TryParse(mTotal.Groups[1].Value, out totalErrors);

        var mSafe = SafeFixableRegex().Match(output);
        if (mSafe.Success)
            int.TryParse(mSafe.Groups[1].Value, out safeFixable);

        var mUnsafe = UnsafeFixableRegex().Match(output);
        if (mUnsafe.Success)
            int.TryParse(mUnsafe.Groups[1].Value, out unsafeFixable);

        // Fallback for truncated logs where the summary footer was clipped
        var markerMatches = SafeRuleMarkerRegex().Matches(output);
        if (safeFixable == 0 && markerMatches.Count > 0)
            safeFixable = markerMatches.Count;

        bool hasRuffShape = mSafe.Success
            || markerMatches.Count > 0
            || (mTotal.Success && (RuffPointerRegex().IsMatch(output) || RuffRuleLineRegex().IsMatch(output) || output.Contains("Pre-push lint check failed", StringComparison.OrdinalIgnoreCase)));

        if (!hasRuffShape)
            return new RuffDiagnosticsSummary(false, 0, 0, 0);

        if (totalErrors == 0 && safeFixable > 0)
            totalErrors = safeFixable;

        return new RuffDiagnosticsSummary(
            Detected: true,
            TotalErrors: totalErrors,
            SafeFixableCount: safeFixable,
            UnsafeFixableCount: unsafeFixable);
    }

    public static RuffDiagnosticsSummary AnalyzeLines(IEnumerable<string>? lines)
        => lines is null ? new RuffDiagnosticsSummary(false, 0, 0, 0) : Analyze(string.Join("\n", lines));

    public static bool HasSafeFixableIssues(string? output) => Analyze(output).CanSafeAutoFix;

    public static (int FixedCount, int RemainingCount) ParseFixOutcome(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return (0, 0);

        int fixedCount = 0;
        int remaining = 0;

        var mPair = FixedAndRemainingRegex().Match(output);
        if (mPair.Success)
        {
            int.TryParse(mPair.Groups[1].Value, out fixedCount);
            int.TryParse(mPair.Groups[2].Value, out remaining);
            return (fixedCount, remaining);
        }

        var mFixed = FixedCountRegex().Match(output);
        if (mFixed.Success)
            int.TryParse(mFixed.Groups[1].Value, out fixedCount);

        var mTotal = FoundErrorsRegex().Match(output);
        if (mTotal.Success)
            int.TryParse(mTotal.Groups[1].Value, out remaining);

        return (fixedCount, remaining);
    }

    [GeneratedRegex(@"Found\s+(\d+)\s+errors?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FoundErrorsRegex();

    [GeneratedRegex(@"\[\*\]\s+(\d+)\s+fixable\s+with\s+`?--fix`?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SafeFixableRegex();

    [GeneratedRegex(@"(\d+)\s+unsafe\s+fix(?:es)?\s+available", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UnsafeFixableRegex();

    [GeneratedRegex(@"(?m)^\s*[A-Z]{1,6}\d{3,4}\s+\[\*\]\s+", RegexOptions.Compiled)]
    private static partial Regex SafeRuleMarkerRegex();

    [GeneratedRegex(@"(?m)^\s*[A-Z]{1,6}\d{3,4}\s+\S", RegexOptions.Compiled)]
    private static partial Regex RuffRuleLineRegex();

    [GeneratedRegex(@"-->\s+[^\s:]+\.py:\d+:\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RuffPointerRegex();

    [GeneratedRegex(@"Fixed\s+(\d+)\s+errors?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FixedCountRegex();

    [GeneratedRegex(@"\((\d+)\s+fixed,\s+(\d+)\s+remaining\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FixedAndRemainingRegex();
}
