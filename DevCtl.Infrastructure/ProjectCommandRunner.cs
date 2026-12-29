using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure;

public sealed record ProjectActionSpec(
    string ActionId,
    string Executable,
    IReadOnlyList<string> Arguments,
    CommandRiskLevel RiskLevel,
    bool ExecutesProjectCode,
    string DisplayLabel,
    string? ErrorMessage = null
)
{
    public bool IsSupported => string.IsNullOrEmpty(ErrorMessage) && !string.IsNullOrEmpty(Executable);
}

public sealed record ProjectCommandResult(
    bool Ok,
    string ActionName,
    string CommandLine,
    string Output,
    double DurationSec,
    int ExitCode = 0,
    bool Cancelled = false
);

public static class ProjectCommandRunner
{
    public static ProjectActionSpec ResolveSpec(ProjectInfo p, string action)
    {
        return action.ToLowerInvariant() switch
        {
            "test" => p.Stack switch
            {
                ProjectStack.DotNet => new("project.test", "dotnet", new[] { "test", "--nologo", "--verbosity", "minimal" },
                    CommandRiskLevel.ReadOnly, ExecutesProjectCode: true, "dotnet test --nologo --verbosity minimal"),
                ProjectStack.PythonMl => new("project.test", "uv", new[] { "run", "pytest", "-q" },
                    CommandRiskLevel.ReadOnly, ExecutesProjectCode: true, "uv run pytest -q"),
                ProjectStack.WebNode => ResolveNpmAction("project.test", new[] { "run", "build" }, CommandRiskLevel.Mutating, "npm run build"),
                _ => new("project.test", "", Array.Empty<string>(), CommandRiskLevel.ReadOnly, false, "", $"No default test runner detected for stack '{p.StackLabel}'.")
            },
            "lint" => p.Stack switch
            {
                ProjectStack.PythonMl => new("project.lint", "ruff", new[] { "check", "." },
                    CommandRiskLevel.ReadOnly, ExecutesProjectCode: false, "ruff check ."),
                ProjectStack.DotNet => new("project.lint", "dotnet", new[] { "build", "--nologo", "--verbosity", "minimal" },
                    CommandRiskLevel.Mutating, ExecutesProjectCode: true, "dotnet build --nologo --verbosity minimal"),
                ProjectStack.WebNode => ResolveNpmAction("project.lint", new[] { "run", "lint" }, CommandRiskLevel.ReadOnly, "npm run lint"),
                _ => new("project.lint", "", Array.Empty<string>(), CommandRiskLevel.ReadOnly, false, "", $"No default linter detected for stack '{p.StackLabel}'.")
            },
            "ruff-fix" => ResolveRuffFixAction(p),
            "prek" => p.Governance.HasPreCommit
                ? new("project.prek", "prek", new[] { "run", "--all-files" },
                    CommandRiskLevel.Mutating, ExecutesProjectCode: true, "prek run --all-files")
                : new("project.prek", "", Array.Empty<string>(), CommandRiskLevel.Mutating, true, "", "No .pre-commit-config.yaml found in this repository."),
            "fetch" => p.Git.IsGitRepo
                ? new("git.fetch", "git", BuildFetchArgs(p),
                    CommandRiskLevel.Mutating, ExecutesProjectCode: false, "git fetch --all --prune")
                : new("git.fetch", "", Array.Empty<string>(), CommandRiskLevel.Mutating, false, "", "Not a Git repository."),
            "status" => p.Git.IsGitRepo
                ? new("git.status", "git", new[] { "--no-optional-locks", "status", "-sb" },
                    CommandRiskLevel.ReadOnly, ExecutesProjectCode: false, "git --no-optional-locks status -sb")
                : new("git.status", "", Array.Empty<string>(), CommandRiskLevel.ReadOnly, false, "", "Not a Git repository."),
            _ => new("project.unknown", "", Array.Empty<string>(), CommandRiskLevel.ReadOnly, false, "", $"Unknown action '{action}'. Supported: test, lint, ruff-fix, prek, fetch, status.")
        };
    }

    private static IReadOnlyList<string> BuildFetchArgs(ProjectInfo p)
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(p.Git.RemoteUrl) &&
            p.Git.RemoteUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            var gcmUser = new DevCtl.Infrastructure.Git.GswService().ResolveEffectiveGcmUsername(p.FullPath, p.Git.RemoteUrl);
            if (!string.IsNullOrWhiteSpace(gcmUser))
            {
                args.Add("-c");
                args.Add($"credential.https://github.com.username={gcmUser}");
            }
        }
        args.Add("fetch");
        args.Add("--all");
        args.Add("--prune");
        return args;
    }

    /// <summary>
    /// Strictly applies SAFE Ruff fixes only (`ruff check . --fix`, NEVER `--unsafe-fixes`).
    /// Ruff parses Python ASTs statically without executing project code.
    /// </summary>
    private static ProjectActionSpec ResolveRuffFixAction(ProjectInfo p)
    {
        if (ProcessRunner.FindOnPath("ruff") is null)
            return new("project.ruff-fix", "", Array.Empty<string>(), CommandRiskLevel.Mutating, false, "", "Ruff CLI not found on PATH.");

        return new("project.ruff-fix", "ruff", new[] { "check", ".", "--fix" },
            CommandRiskLevel.Mutating, ExecutesProjectCode: false, "ruff check . --fix");
    }

    public static async Task<ProjectCommandResult> RunActionAsync(
        ProjectInfo project,
        string action,
        DevCtlDb? auditDb = null,
        Action<string>? onOutputLine = null,
        CancellationToken ct = default)
    {
        var spec = ResolveSpec(project, action);
        if (!spec.IsSupported)
            return new ProjectCommandResult(false, action, "(none)", spec.ErrorMessage ?? "Unsupported action.", 0, -1);

        var res = await ProcessRunner.RunAsync(
            spec.Executable,
            spec.Arguments,
            project.FullPath,
            timeoutMs: 120_000,
            redactOutput: true,
            onLine: onOutputLine,
            ct: ct).ConfigureAwait(false);

        var combined = string.Join("\n", new[] { res.StdOut, res.StdErr }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(combined))
            combined = res.Cancelled ? "(cancelled by user)"
                : res.TimedOut ? "(timed out)"
                : res.Ok ? "(completed with no output)" : $"(exited with code {res.ExitCode})";

        var outcome = res.Cancelled ? "Cancelled" : res.TimedOut ? "TimedOut" : res.Ok ? "Success" : "Failed";
        var summaryLine = combined.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? outcome;
        if (summaryLine.Length > 140) summaryLine = summaryLine[..140] + "…";

        auditDb?.LogAudit(
            commandId: spec.ActionId,
            category: spec.ActionId.StartsWith("git.", StringComparison.Ordinal) ? "Git" : "Project",
            target: project.Name,
            risk: spec.RiskLevel,
            argsRaw: spec.DisplayLabel,
            outcome: outcome,
            exitCode: res.ExitCode,
            durationSec: res.DurationSec,
            summaryRaw: summaryLine);

        return new ProjectCommandResult(
            Ok: res.Ok,
            ActionName: action,
            CommandLine: spec.DisplayLabel,
            Output: combined,
            DurationSec: res.DurationSec,
            ExitCode: res.ExitCode,
            Cancelled: res.Cancelled
        );
    }

    /// <summary>
    /// Invokes node.exe + npm-cli.js directly via ArgumentList to avoid Windows .cmd batch shell parsing.
    /// </summary>
    private static ProjectActionSpec ResolveNpmAction(string actionId, string[] npmArgs, CommandRiskLevel risk, string label)
    {
        var node = ProcessRunner.FindOnPath("node");
        if (node is not null)
        {
            var nodeDir = Path.GetDirectoryName(node) ?? "";
            var npmCli = Path.Combine(nodeDir, "node_modules", "npm", "bin", "npm-cli.js");
            if (File.Exists(npmCli))
            {
                var fullArgs = new List<string> { npmCli };
                fullArgs.AddRange(npmArgs);
                return new(actionId, node, fullArgs, risk, ExecutesProjectCode: true, label);
            }
        }
        return new(actionId, "", Array.Empty<string>(), risk, true, "", "Node.js / npm-cli.js not found on PATH.");
    }
}
