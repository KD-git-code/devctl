using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure;

public sealed class ProjectScaffolder
{
    public const string DefaultMlRuffToml = """
        # ML/DL-tuned Ruff template (catches real bugs & imports without research-ML pedantry)
        target-version = "py314"
        line-length = 100

        [lint]
        select = ["E", "F", "I", "W", "B"]
        ignore = [
            "E501",   # long comments/log lines in research scripts
            "B905",   # zip() without explicit strict=
            "B007",   # unused loop control variable
            "B008",   # function calls in default arguments (Typer/FastAPI/PyTorch)
            "B023",   # synchronous lambda capturing loop variable
            "B028",   # warnings.warn without explicit stacklevel
        ]

        [lint.per-file-ignores]
        "notebooks/**/*.ipynb" = ["E402", "F401", "B018"]
        "tests/**/*.py" = ["F401", "F841"]
        """;

    public static string ResolveTargetDirectory(string devRoot, string name, string stack, string scope)
    {
        if (scope.Equals("academic", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(devRoot, "academic", name);

        return stack.ToLowerInvariant() switch
        {
            "python-ml" or "ml" or "python" => Path.Combine(devRoot, "python", "genai", name),
            "web" or "node" or "next" => Path.Combine(devRoot, "web", name),
            "dotnet" or "systems" or "tool" => Path.Combine(devRoot, "systems", name),
            _ => Path.Combine(devRoot, "systems", name)
        };
    }

    public async Task<(bool Ok, string TargetPath, string Message)> CreateProjectAsync(
        string devRoot,
        string name,
        string stack,
        string scope,
        DevCtlDb? auditDb = null,
        CancellationToken ct = default)
    {
        if (!PathGuard.IsValidProjectName(name))
            return (false, "", $"Invalid project name '{name}'. Avoid path separators or traversal segments.");

        var cleanName = name.Trim();
        var target = ResolveTargetDirectory(devRoot, cleanName, stack, scope);
        if (!PathGuard.IsWithinRoot(devRoot, target))
            return (false, target, "Blocked: resolved path escapes canonical dev root.");

        if (Directory.Exists(target))
            return (false, target, $"Directory already exists: {target}");

        Directory.CreateDirectory(target);

        var isPython = stack.ToLowerInvariant() is "python-ml" or "ml" or "python";
        var isDotNet = stack.ToLowerInvariant() is "dotnet" or "systems";
        var isWeb = stack.ToLowerInvariant() is "web" or "web-node" or "node" or "next";

        var gitignore = isPython
            ? "__pycache__/\n*.py[cod]\n.venv/\n.pytest_cache/\n.ruff_cache/\nmodels/\n*.pt\n*.ckpt\n*.parquet\n.env\n"
            : isDotNet
                ? "bin/\nobj/\ndist/\npublish/\n.vs/\n*.user\nTestResults/\n"
                : isWeb
                    ? "node_modules/\n.next/\ndist/\n.vercel/\n.env*\n"
                    : "target/\nbuild/\ndist/\n.env*\n";
        await File.WriteAllTextAsync(Path.Combine(target, ".gitignore"), gitignore, ct).ConfigureAwait(false);

        var matchedProfile = new GswProfileStore().FindByIdOrAlias(scope);
        var identityHint = matchedProfile is not null
            ? $"{matchedProfile.Label} (`{matchedProfile.UserEmail}`, verify via `gsw status`)"
            : $"{scope} (verify via `gsw status` or `git config user.email`)";
        var sharedVenvPath = Path.Combine(devRoot, ".venv");
        var agentsMd = $"""
            # {cleanName} — Agent Instructions

            - **Stack:** {stack} · **Scope:** {scope}
            - **Canonical Location:** `{target}`
            - **Git Identity:** {identityHint}
            - **Verification:** {(isPython ? $"`ruff check .` + `uv run pytest` (shared venv at `{sharedVenvPath}` or local `.venv`)" : isDotNet ? "`dotnet build` + `dotnet test`" : "`npm run lint` + `npm run build`")}
            """;
        await File.WriteAllTextAsync(Path.Combine(target, "AGENTS.md"), agentsMd + "\n", ct).ConfigureAwait(false);

        var preCommit = isPython
            ? """
              repos:
                - repo: builtin
                  hooks:
                    - id: trailing-whitespace
                    - id: end-of-file-fixer
                    - id: check-yaml
                    - id: check-merge-conflict
                    - id: detect-private-key
                    - id: check-added-large-files
                      args: ["--maxkb=5120"]
                - repo: local
                  hooks:
                    - id: ruff-check
                      name: ruff check
                      entry: ruff check --fix
                      language: system
                      types: [python]
                    - id: ruff-format
                      name: ruff format
                      entry: ruff format --check
                      language: system
                      types: [python]
              """
            : """
              repos:
                - repo: builtin
                  hooks:
                    - id: trailing-whitespace
                    - id: end-of-file-fixer
                    - id: check-yaml
                    - id: check-merge-conflict
                    - id: detect-private-key
                    - id: check-added-large-files
                      args: ["--maxkb=5120"]
              """;
        await File.WriteAllTextAsync(Path.Combine(target, ".pre-commit-config.yaml"), preCommit + "\n", ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(target, "README.md"), $"# {cleanName}\n", ct).ConfigureAwait(false);

        if (isPython)
        {
            Directory.CreateDirectory(Path.Combine(target, "src"));
            Directory.CreateDirectory(Path.Combine(target, "tests"));
            await File.WriteAllTextAsync(Path.Combine(target, "ruff.toml"), DefaultMlRuffToml + "\n", ct).ConfigureAwait(false);
        }

        await ProcessRunner.RunAsync("git", new[] { "init", "-b", "main" }, target, 5000, ct: ct).ConfigureAwait(false);
        var profile = new GswProfileStore().FindByIdOrAlias(scope);
        if (profile is not null && !profile.Id.Equals("personal", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessRunner.RunAsync("git", new[] { "config", "--local", "user.name", profile.UserName }, target, 5000, ct: ct).ConfigureAwait(false);
            await ProcessRunner.RunAsync("git", new[] { "config", "--local", "user.email", profile.UserEmail }, target, 5000, ct: ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(profile.GhAccount))
                await ProcessRunner.RunAsync("git", new[] { "config", "--local", "credential.https://github.com.username", profile.GhAccount }, target, 5000, ct: ct).ConfigureAwait(false);
        }
        var prek = ProcessRunner.FindOnPath("prek");
        if (prek is not null)
            await ProcessRunner.RunAsync(prek, new[] { "install" }, target, 5000, ct: ct).ConfigureAwait(false);

        // User-scaffolded projects are trusted by default & tagged with their chosen cluster
        auditDb?.SetTrustState(cleanName, target, ProjectTrustState.Trusted);
        var clusterId = Core.Models.ClusterCatalog.NormalizeId(stack);
        if (!string.IsNullOrWhiteSpace(clusterId))
            auditDb?.SetProjectClusters(cleanName, target, clusterId, null);
        auditDb?.LogAudit(
            commandId: "project.new",
            category: "Project",
            target: cleanName,
            risk: CommandRiskLevel.Mutating,
            argsRaw: $"stack={stack} scope={scope}",
            outcome: "Success",
            exitCode: 0,
            durationSec: 0,
            summaryRaw: $"Scaffolded at {target}");

        return (true, target, $"Scaffolded clean {stack} repo at {target}");
    }
}
