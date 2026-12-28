using System.Text;
using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Core.Security;

namespace DevCtl.Infrastructure.Integrations;

/// <summary>
/// Auto-detects, parses, and non-destructively round-trips ProjectStage.md (or ROADMAP.md)
/// implementation roadmaps strictly inside the registered project root.
/// </summary>
public sealed partial class RoadmapFileService
{
    private static readonly string[] CandidateRelativePaths =
    {
        "ProjectStage.md",
        "PROJECTSTAGE.md",
        "ROADMAP.md",
        Path.Combine("docs", "ProjectStage.md"),
        Path.Combine("docs", "ROADMAP.md")
    };

    public string? FindRoadmapFile(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return null;

        foreach (var rel in CandidateRelativePaths)
        {
            var full = Path.Combine(projectRoot, rel);
            if (PathGuard.IsWithinRoot(projectRoot, full) && File.Exists(full))
                return full;
        }
        return null;
    }

    public RoadmapDocument? Load(string projectRoot)
    {
        var path = FindRoadmapFile(projectRoot);
        if (path is null) return null;

        var raw = File.ReadAllText(path, Encoding.UTF8);
        return Parse(path, raw, Path.GetFileName(projectRoot));
    }

    public async Task<(bool Ok, RoadmapDocument? Doc, string Message)> CreateDefaultAsync(
        string projectRoot,
        string projectName,
        CancellationToken ct = default)
    {
        var target = Path.Combine(projectRoot, "ProjectStage.md");
        if (!PathGuard.IsWithinRoot(projectRoot, target))
            return (false, null, "Blocked: roadmap path escapes project root.");

        if (File.Exists(target))
            return (true, Load(projectRoot), "ProjectStage.md already exists.");

        var template = $"""
            # {projectName} — Implementation Roadmap

            Track active implementation stages, milestones, and next steps directly from DevCtl.

            ## Stage 1: Foundation & Setup [active]
            - [x] Repository layout, AGENTS.md, and tooling verified
            - [ ] Core pipeline & baseline verification passing

            ## Stage 2: Core Feature Delivery [upcoming]
            - [ ] Implement primary workflow & integration tests
            - [ ] Benchmark & document findings

            ## Stage 3: Polish & Release [upcoming]
            - [ ] Code review, security check & final validation
            """;

        await File.WriteAllTextAsync(target, template.Replace("\r\n", "\n") + "\n", Encoding.UTF8, ct).ConfigureAwait(false);
        return (true, Load(projectRoot), "Created ProjectStage.md");
    }

    public async Task<(bool Ok, string Message)> SaveAsync(
        string projectRoot,
        RoadmapDocument doc,
        CancellationToken ct = default)
    {
        if (!PathGuard.IsWithinRoot(projectRoot, doc.FilePath))
            return (false, "Blocked: roadmap path escapes project root.");
        if (!PathGuard.IsSafeReadableFile(doc.FilePath))
            return (false, "Blocked: roadmap target must be a safe Markdown/text file.");

        var rendered = Render(doc);
        await File.WriteAllTextAsync(doc.FilePath, rendered, Encoding.UTF8, ct).ConfigureAwait(false);
        return (true, $"Saved {doc.FileName}");
    }

    public async Task<(bool Ok, string Message)> SaveRawAsync(
        string projectRoot,
        string filePath,
        string rawMarkdown,
        CancellationToken ct = default)
    {
        if (!PathGuard.IsWithinRoot(projectRoot, filePath))
            return (false, "Blocked: roadmap path escapes project root.");
        if (!PathGuard.IsSafeReadableFile(filePath))
            return (false, "Blocked: roadmap target must be a safe Markdown/text file.");

        var normalized = (rawMarkdown ?? "").Replace("\r\n", "\n").TrimEnd() + "\n";
        await File.WriteAllTextAsync(filePath, normalized, Encoding.UTF8, ct).ConfigureAwait(false);
        return (true, $"Saved {Path.GetFileName(filePath)}");
    }

    public static RoadmapDocument Parse(string filePath, string markdown, string fallbackProjectName)
    {
        var lines = (markdown ?? "").Replace("\r\n", "\n").Split('\n');
        string docTitle = $"{fallbackProjectName} — Implementation Roadmap";
        var preamble = new List<string>();
        var stages = new List<RoadmapStage>();

        int? curOrder = null;
        string curTitle = "";
        RoadmapStageStatus curStatus = RoadmapStageStatus.Upcoming;
        bool explicitStatus = false;
        var curSteps = new List<RoadmapStepItem>();
        var curNotes = new List<string>();
        bool seenFirstStage = false;
        bool seenDocTitle = false;

        void FlushStage()
        {
            if (curOrder is null) return;
            var resolvedStatus = curStatus;
            if (!explicitStatus && curSteps.Count > 0)
            {
                if (curSteps.All(s => s.IsDone)) resolvedStatus = RoadmapStageStatus.Done;
                else if (curSteps.Any(s => s.IsDone)) resolvedStatus = RoadmapStageStatus.Active;
            }
            // Trim empty trailing note lines
            while (curNotes.Count > 0 && string.IsNullOrWhiteSpace(curNotes[^1]))
                curNotes.RemoveAt(curNotes.Count - 1);

            stages.Add(new RoadmapStage(
                Id: Guid.NewGuid().ToString("N")[..8],
                OrderNumber: curOrder.Value,
                Title: curTitle,
                Status: resolvedStatus,
                Steps: curSteps.ToList(),
                Notes: curNotes.ToList()));

            curSteps = new List<RoadmapStepItem>();
            curNotes = new List<string>();
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');

            if (!seenFirstStage && !seenDocTitle && line.StartsWith("# ", StringComparison.Ordinal))
            {
                docTitle = line[2..].Trim();
                seenDocTitle = true;
                continue;
            }

            var stageMatch = StageHeaderRegex().Match(line);
            if (stageMatch.Success)
            {
                FlushStage();
                seenFirstStage = true;
                curOrder = stageMatch.Groups["num"].Success && int.TryParse(stageMatch.Groups["num"].Value, out int n)
                    ? n : stages.Count + 1;
                curTitle = stageMatch.Groups["title"].Value.Trim();

                var tag = stageMatch.Groups["tag"].Value.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(tag))
                {
                    explicitStatus = true;
                    curStatus = tag switch
                    {
                        "done" or "completed" or "complete" or "shipped" => RoadmapStageStatus.Done,
                        "active" or "in progress" or "in-progress" or "current" or "wip" => RoadmapStageStatus.Active,
                        _ => RoadmapStageStatus.Upcoming
                    };
                }
                else
                {
                    explicitStatus = false;
                    curStatus = RoadmapStageStatus.Upcoming;
                }
                continue;
            }

            if (!seenFirstStage)
            {
                preamble.Add(line);
                continue;
            }

            var taskMatch = CheckboxRegex().Match(line);
            if (taskMatch.Success)
            {
                bool isDone = taskMatch.Groups["chk"].Value.Equals("x", StringComparison.OrdinalIgnoreCase);
                curSteps.Add(new RoadmapStepItem(Guid.NewGuid().ToString("N")[..8], taskMatch.Groups["text"].Value.Trim(), isDone));
            }
            else
            {
                // Preserve non-checkbox prose/notes inside each stage
                if (curNotes.Count > 0 || !string.IsNullOrWhiteSpace(line))
                    curNotes.Add(line);
            }
        }

        FlushStage();

        // Trim leading/trailing blank lines on preamble
        while (preamble.Count > 0 && string.IsNullOrWhiteSpace(preamble[0])) preamble.RemoveAt(0);
        while (preamble.Count > 0 && string.IsNullOrWhiteSpace(preamble[^1])) preamble.RemoveAt(preamble.Count - 1);

        return new RoadmapDocument(
            FilePath: filePath,
            FileName: Path.GetFileName(filePath),
            DocumentTitle: docTitle,
            PreambleLines: preamble,
            Stages: stages,
            TrailingLines: Array.Empty<string>());
    }

    public static string Render(RoadmapDocument doc)
    {
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(doc.DocumentTitle);
        sb.AppendLine();

        if (doc.PreambleLines.Count > 0)
        {
            foreach (var p in doc.PreambleLines)
                sb.AppendLine(p);
            sb.AppendLine();
        }

        for (int i = 0; i < doc.Stages.Count; i++)
        {
            var st = doc.Stages[i];
            var tag = st.Status switch
            {
                RoadmapStageStatus.Done => "done",
                RoadmapStageStatus.Active => "active",
                _ => "upcoming"
            };

            sb.Append("## Stage ").Append(i + 1).Append(": ").Append(st.Title).Append(" [").Append(tag).AppendLine("]");

            foreach (var note in st.Notes)
                sb.AppendLine(note);

            foreach (var step in st.Steps)
                sb.Append(step.IsDone ? "- [x] " : "- [ ] ").AppendLine(step.Text);

            if (i < doc.Stages.Count - 1)
                sb.AppendLine();
        }

        return sb.ToString().Replace("\r\n", "\n").TrimEnd() + "\n";
    }

    [GeneratedRegex(@"^##\s+(?:(?:Stage|Phase)\s+(?<num>\d+)\s*[:\-–—]\s*)?(?<title>.+?)(?:\s*[\[\(](?<tag>done|completed|complete|shipped|active|in[\s\-]progress|current|wip|upcoming|planned|todo)[\]\)])?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex StageHeaderRegex();

    [GeneratedRegex(@"^\s*[-*]\s+\[(?<chk>[ xX])\]\s+(?<text>.+?)\s*$", RegexOptions.Compiled)]
    private static partial Regex CheckboxRegex();
}
