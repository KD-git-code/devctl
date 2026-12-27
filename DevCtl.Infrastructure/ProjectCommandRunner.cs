using System.Diagnostics;
using DevCtl.Core.Models;

namespace DevCtl.Infrastructure;

public sealed record ProjectCommandResult(
    bool Ok,
    string ActionName,
    string CommandLine,
    string Output,
    double DurationSec
);

public static class ProjectCommandRunner
{
    public static async Task<ProjectCommandResult> RunActionAsync(
        ProjectInfo project,
        string action,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var (fileName, args, label) = ResolveCommand(project, action);
        if (string.IsNullOrEmpty(fileName))
        {
            return new ProjectCommandResult(false, action, "(none)", label, 0);
        }

        var res = await ProcessHelper.RunAsync(fileName, args, project.FullPath, timeoutMs: 90_000, ct: ct)
            .ConfigureAwait(false);
        sw.Stop();

        var combined = string.Join("\n", new[] { res.StdOut, res.StdErr }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(combined))
            combined = res.ExitCode == 0 ? "(completed with no output)" : $"(exited with code {res.ExitCode})";

        return new ProjectCommandResult(
            Ok: res.ExitCode == 0,
            ActionName: action,
            CommandLine: label,
            Output: combined,
            DurationSec: Math.Round(sw.Elapsed.TotalSeconds, 2)
        );
    }

    private static (string FileName, string Args, string Label) ResolveCommand(ProjectInfo p, string action)
    {
        return action.ToLowerInvariant() switch
        {
            "test" => p.Stack switch
            {
                ProjectStack.DotNet => ("dotnet", "test --nologo --verbosity minimal", "dotnet test --nologo --verbosity minimal"),
                ProjectStack.PythonMl => ("uv", "run pytest -q", "uv run pytest -q"),
                ProjectStack.WebNode => ("cmd.exe", "/c npm run build", "npm run build"),
                _ => ("", "", $"No default test runner detected for stack '{p.StackLabel}'.")
            },
            "lint" => p.Stack switch
            {
                ProjectStack.PythonMl => ("ruff", "check .", "ruff check ."),
                ProjectStack.DotNet => ("dotnet", "build --nologo --verbosity minimal", "dotnet build --nologo --verbosity minimal"),
                ProjectStack.WebNode => ("cmd.exe", "/c npm run lint", "npm run lint"),
                _ => ("", "", $"No default linter detected for stack '{p.StackLabel}'.")
            },
            "prek" => p.Governance.HasPreCommit
                ? ("prek", "run --all-files", "prek run --all-files")
                : ("", "", "No .pre-commit-config.yaml found in this repository."),
            "fetch" => p.Git.IsGitRepo
                ? ("git", "fetch --all --prune", "git fetch --all --prune")
                : ("", "", "Not a Git repository."),
            "status" => p.Git.IsGitRepo
                ? ("git", "status -sb", "git status -sb")
                : ("", "", "Not a Git repository."),
            _ => ("", "", $"Unknown action '{action}'. Supported: test, lint, prek, fetch, status.")
        };
    }
}
