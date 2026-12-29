using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Meridian;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure.Commands;

/// <summary>
/// Hooks injected by UI or CLI hosts so BuiltInCommands stay cleanly decoupled from WPF.
/// </summary>
public sealed record CommandHostHooks(
    Func<IReadOnlyList<ProjectInfo>> GetProjects,
    Func<Task> RefreshWorkspaceAsync,
    Action<string> Navigate,
    Action<ProjectInfo> OpenProject,
    Action OpenNewProjectWizard,
    Action<ProjectInfo, ProjectTrustState> SetTrust,
    Action<ProjectInfo> TogglePin,
    Action<ProjectInfo> ToggleArchive,
    Func<int> CancelAllOperations,
    Func<int> ClearCompletedOperations,
    Action? OpenCloneRepoWizard = null,
    Func<DevCtlConfig>? GetConfig = null
);

/// <summary>
/// Registers all canonical DevCtl commands into the shared ICommandRegistry.
/// Used identically by Command Palette (Ctrl+K), UI buttons, hotkeys, and DevCtl.Cli.
/// </summary>
public static class BuiltInCommands
{
    public static void RegisterAll(
        ICommandRegistry registry,
        DevCtlConfig config,
        GswService gsw,
        DevCtlDb db,
        CommandHostHooks host)
    {
        DevCtlConfig Cfg() => host.GetConfig?.Invoke() ?? config;

        // ==================== NAVIGATION ====================
        RegisterNav(registry, "nav.dashboard", "Go to Forge Dashboard", "Global Engineering Control Deck & repository triage", "Navigation", new[] { "home", "overview", "forge", "dashboard" }, "1", "Dashboard", host);
        RegisterNav(registry, "nav.repositories", "Go to Repositories", "Filterable repository directory & status", "Navigation", new[] { "projects", "repos", "list" }, "2", "Repositories", host);
        RegisterNav(registry, "nav.conversations", "Go to AG Chats", "Browse & resume Antigravity conversations", "Navigation", new[] { "chats", "convs", "antigravity" }, "3", "Conversations", host);
        RegisterNav(registry, "nav.mlruns", "Go to ML Runs", "MLBridge Kaggle & local experiment ledger", "Navigation", new[] { "ml", "kaggle", "mlbridge" }, "4", "MlRuns", host);
        RegisterNav(registry, "nav.operations", "Go to Operations Center", "Live background job queue, streaming logs & cancellation", "Navigation", new[] { "ops", "jobs", "queue", "tasks" }, "5", "Operations", host);
        RegisterNav(registry, "nav.doctor", "Go to Meridian Doctor", "System telemetry, PATH, Python, Vaults & Git hygiene", "Navigation", new[] { "doctor", "health", "meridian", "diagnostics" }, "6", "Doctor", host);
        RegisterNav(registry, "nav.intelligence", "Go to Intelligence (Dependency Canvas)", "Draggable cross-project dependency & reverse impact graph with uv tooling and OSV scan", "Navigation", new[] { "intelligence", "graph", "deps", "impact", "osv" }, "7", "Intelligence", host);
        RegisterNav(registry, "nav.audit", "Go to Audit Log", "Searchable redacted SQLite operational audit history", "Navigation", new[] { "audit", "history", "security log" }, "8", "Audit", host);
        RegisterNav(registry, "nav.settings", "Go to Security & Settings", "Trust boundaries, archived projects & motion prefs", "Navigation", new[] { "settings", "prefs", "trust", "config" }, "9", "Settings", host);

        // ==================== WORKSPACE & GLOBAL ACTIONS ====================
        registry.Register(new DevCommandDescriptor(
            Id: "workspace.refresh",
            DisplayName: "Refresh Workstation & Telemetry",
            Description: "Rescan all repositories, Antigravity chats, MLBridge runs & hardware diagnostics",
            Category: "Forge",
            Aliases: new[] { "refresh", "reload", "rescan", "doctor scan" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: "R",
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: async (ctx, ct) =>
            {
                ctx.ReportProgress?.Invoke(20, "Scanning repositories & diagnostics…");
                ctx.EmitLine?.Invoke($"Scanning {Cfg().DevRoot}, connectors & {Environment.MachineName} telemetry…");
                await host.RefreshWorkspaceAsync().ConfigureAwait(false);
                var count = host.GetProjects().Count(p => !p.IsArchived);
                ctx.EmitLine?.Invoke($"Synced {count} active repositories.");
                return new CommandExecutionResult(true, $"Synced {count} active repositories", RequestFullRefresh: false);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "project.new",
            DisplayName: "New Project Wizard",
            Description: "Scaffold a canonical repository under your configured dev workspace with AGENTS.md & prek",
            Category: "Forge",
            Aliases: new[] { "new", "create", "scaffold", "init repo" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: "N",
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (_, _) =>
            {
                host.OpenNewProjectWizard();
                return Task.FromResult(new CommandExecutionResult(true, "Opened New Project Wizard"));
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.clone-wizard",
            DisplayName: "Clone Git Repository (Wizard)",
            Description: "Paste a .git HTTPS or SSH URL to clone into canonical dev\\ (personal or academic)",
            Category: "Git",
            Aliases: new[] { "clone", "git clone", "clone repo", "pull online repo" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (_, _) =>
            {
                if (host.OpenCloneRepoWizard is null)
                    return Task.FromResult(new CommandExecutionResult(false, "Clone wizard is only available in UI mode. Use `devctl clone <url>` in CLI."));
                host.OpenCloneRepoWizard();
                return Task.FromResult(new CommandExecutionResult(true, "Opened Clone Repository Wizard"));
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "project.open",
            DisplayName: "Open Vector Project Workspace",
            Description: "Jump directly into a repository's dedicated Vector workspace",
            Category: "Vector",
            Aliases: new[] { "open", "project open", "vector", "cd" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("project", "Repository Name", "e.g. devctl, RSNA, task-dash", Required: true)
            },
            Handler: (ctx, _) =>
            {
                var q = ctx.GetParam("project");
                var projects = host.GetProjects();
                var match = projects.FirstOrDefault(p => p.Name.Equals(q, StringComparison.OrdinalIgnoreCase))
                            ?? projects.FirstOrDefault(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                    return Task.FromResult(new CommandExecutionResult(false, $"No repository matching '{q}'.", ExitCode: 1));
                host.OpenProject(match);
                return Task.FromResult(new CommandExecutionResult(true, $"Opened Vector workspace: {match.Name}", OpenProject: match));
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.fetch-all",
            DisplayName: "Morning Sync — Fetch All Active Repos",
            Description: "Run `git fetch --all --prune` across all active Git repositories with live progress",
            Category: "Git",
            Aliases: new[] { "morning sync", "fetch all", "sync repos", "git sync" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: _ => "git fetch --all --prune (across all active Git repos)",
            Handler: async (ctx, ct) =>
            {
                var repos = host.GetProjects().Where(p => !p.IsArchived && p.Git.IsGitRepo).ToList();
                if (repos.Count == 0)
                    return new CommandExecutionResult(true, "No active Git repositories to fetch.");

                int done = 0, okCount = 0, failCount = 0;
                ctx.EmitLine?.Invoke($"Starting Morning Sync across {repos.Count} active Git repositories…");

                using var gate = new SemaphoreSlim(4);
                var tasks = repos.Select(async repo =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        var fetchArgs = new List<string>();
                        // Resolve account via gsw ONLY when gsw identity mode is active; Native GCM mode lets Git handle auth untouched!
                        bool useGsw = db.GetGitIdentityMode() != GitIdentityMode.NativeGcm;
                        if (useGsw && !string.IsNullOrWhiteSpace(repo.Git.RemoteUrl) &&
                            repo.Git.RemoteUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
                        {
                            var pinRes = await ProcessRunner.RunGitReadOnlyAsync(
                                new[] { "config", "--local", "--get", "credential.https://github.com.username" },
                                repo.FullPath, 3000, ct: ct).ConfigureAwait(false);
                            var localPin = pinRes.Ok ? pinRes.StdOut.Trim() : null;
                            var gcmUser = gsw.ResolveEffectiveGcmUsername(repo.FullPath, repo.Git.RemoteUrl, localPin);
                            if (!string.IsNullOrWhiteSpace(gcmUser))
                            {
                                fetchArgs.Add("-c");
                                fetchArgs.Add($"credential.https://github.com.username={gcmUser}");
                            }
                        }
                        fetchArgs.Add("fetch");
                        fetchArgs.Add("--all");
                        fetchArgs.Add("--prune");

                        var res = await GitActionService.RunSerializedGitWriteAsync(
                            repo.FullPath, fetchArgs, timeoutMs: 25_000, ct: ct).ConfigureAwait(false);
                        var current = Interlocked.Increment(ref done);
                        if (res.Ok)
                        {
                            Interlocked.Increment(ref okCount);
                            ctx.EmitLine?.Invoke($"  ✓ {repo.Name} ({res.DurationSec:F1}s)");
                        }
                        else
                        {
                            Interlocked.Increment(ref failCount);
                            var detail = string.IsNullOrWhiteSpace(res.StdErr) ? $"exit {res.ExitCode}" : res.StdErr.Split('\n')[0];
                            if (detail.Contains("interactivity has been disabled", StringComparison.OrdinalIgnoreCase))
                                detail = $"Auth required (unpinned/missing GCM token) — run `gsw {(GswService.IsAcademicRepoPath(repo.FullPath) ? "academic" : "personal")}`";
                            ctx.EmitLine?.Invoke($"  ✕ {repo.Name}: {detail}");
                        }
                        ctx.ReportProgress?.Invoke((int)Math.Round(100.0 * current / repos.Count), $"Fetched {current}/{repos.Count} ({repo.Name})");
                    }
                    finally
                    {
                        gate.Release();
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
                var summary = $"Fetched {okCount}/{repos.Count} repos" + (failCount > 0 ? $" ({failCount} failed)" : " cleanly");
                return new CommandExecutionResult(failCount == 0, summary, ExitCode: failCount == 0 ? 0 : 1, RequestFullRefresh: true);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "shell.pw7",
            DisplayName: "Open PowerShell 7 in Workspace",
            Description: "Launch PowerShell 7 in your configured workspace root",
            Category: "Forge",
            Aliases: new[] { "terminal", "pwsh", "pw7", "shell" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (_, _) =>
            {
                var (ok, msg) = AppLauncher.OpenInTerminal(Cfg().DevRoot, gitBash: false);
                return Task.FromResult(new CommandExecutionResult(ok, msg, ExitCode: ok ? 0 : 1));
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "shell.gitbash",
            DisplayName: "Open Git Bash in Workspace",
            Description: "Launch Git Bash in your configured workspace root",
            Category: "Forge",
            Aliases: new[] { "bash", "git bash", "linux shell" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (_, _) =>
            {
                var (ok, msg) = AppLauncher.OpenInTerminal(Cfg().DevRoot, gitBash: true);
                return Task.FromResult(new CommandExecutionResult(ok, msg, ExitCode: ok ? 0 : 1));
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "vaults.open",
            DisplayName: "Open Obsidian Vaults Folder",
            Description: "Open your configured Obsidian vaults folder in Explorer",
            Category: "Forge",
            Aliases: new[] { "vaults", "obsidian", "notes" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (_, _) =>
            {
                var (ok, msg) = AppLauncher.OpenInExplorer(Cfg().VaultsRoot);
                return Task.FromResult(new CommandExecutionResult(ok, msg, ExitCode: ok ? 0 : 1));
            }));

        // ==================== VECTOR PROJECT COMMANDS ====================
        RegisterProjectRunnerCmd(registry, "project.test", "Run Project Tests", "Execute repository test suite (dotnet test / uv run pytest / npm build)", "Project", new[] { "test", "pytest", "dotnet test", "run tests" }, "test", CommandRiskLevel.ReadOnly, executesCode: true);
        RegisterProjectRunnerCmd(registry, "project.lint", "Run Linter / Build Check", "Execute stack linter or build check (ruff / dotnet build / npm lint)", "Project", new[] { "lint", "ruff", "build", "check" }, "lint", CommandRiskLevel.Mutating, executesCode: true);

        registry.Register(new DevCommandDescriptor(
            Id: "project.ruff-fix",
            DisplayName: "Ruff Auto-Fix (Safe Fixes Only)",
            Description: "Run `ruff check . --fix` to cleanly repair safe Python lint issues (never --unsafe-fixes)",
            Category: "Project",
            Aliases: new[] { "ruff fix", "ruff --fix", "auto fix", "fix lint" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: _ => "ruff check . --fix (safe fixes only)",
            Handler: async (ctx, ct) =>
            {
                var proj = ctx.ActiveProject!;
                var res = await ProjectCommandRunner.RunActionAsync(
                    proj,
                    "ruff-fix",
                    auditDb: null,
                    onOutputLine: line => ctx.EmitLine?.Invoke(line),
                    ct: ct).ConfigureAwait(false);

                var (fixedCount, remainingCount) = RuffDiagnosticsHelper.ParseFixOutcome(res.Output);
                if (res.Ok)
                {
                    var okMsg = fixedCount > 0
                        ? $"Ruff applied {fixedCount} safe fix(es) — lint clean!"
                        : "Ruff check clean — no safe fixes needed.";
                    return new CommandExecutionResult(true, okMsg, res.Output, ExitCode: 0, DurationSec: res.DurationSec, RequestGitRefresh: true);
                }

                if (fixedCount > 0)
                {
                    var partialMsg = remainingCount > 0
                        ? $"Applied {fixedCount} safe Ruff fix(es) ({remainingCount} manual/unsafe issue(s) remain)"
                        : $"Applied {fixedCount} safe Ruff fix(es) (manual issues remain)";
                    return new CommandExecutionResult(true, partialMsg, res.Output, ExitCode: res.ExitCode, DurationSec: res.DurationSec, RequestGitRefresh: true);
                }

                var firstLine = res.Output.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "Ruff --fix exited with remaining errors";
                if (firstLine.Length > 140) firstLine = firstLine[..140] + "…";
                return new CommandExecutionResult(false, firstLine, res.Output, ExitCode: res.ExitCode, DurationSec: res.DurationSec, Cancelled: res.Cancelled, RequestGitRefresh: true);
            }));
        RegisterProjectRunnerCmd(registry, "project.prek", "Run Pre-Commit Hooks (prek)", "Run `prek run --all-files` in the active repository", "Project", new[] { "prek", "hooks", "pre-commit" }, "prek", CommandRiskLevel.Mutating, executesCode: true);
        RegisterProjectRunnerCmd(registry, "git.fetch", "Git Fetch (--all --prune)", "Fetch remote tracking branches and prune stale refs", "Git", new[] { "fetch", "git fetch", "remote sync" }, "fetch", CommandRiskLevel.Mutating, executesCode: false);
        RegisterProjectRunnerCmd(registry, "git.status", "Git Status (-sb)", "Inspect short branch and working-tree status", "Git", new[] { "status", "git status" }, "status", CommandRiskLevel.ReadOnly, executesCode: false);

        registry.Register(new DevCommandDescriptor(
            Id: "git.gsw-switch",
            DisplayName: "Switch Git Account (gsw + Pin GCM)",
            Description: "Switch local Git author, active gh CLI account, and pin Git Credential Manager username",
            Category: "Git",
            Aliases: new[] { "gsw", "switch account", "git identity", "switch identity" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("profile", "Identity Profile", "personal | academic | <custom> | reset", Required: true, ValidationPattern: @"^[a-z0-9][a-z0-9\-_]{0,23}$")
            },
            PreviewCommandLine: ctx => $"pwsh -NoProfile -File gsw.ps1 {ctx.GetParam("profile")} (+pin GCM)",
            Handler: async (ctx, ct) =>
            {
                var proj = ctx.ActiveProject!;
                var profile = ctx.GetParam("profile");
                ctx.EmitLine?.Invoke($"Switching Git/GitHub identity for '{proj.Name}' -> {profile}…");
                var (ok, msg) = await gsw.SwitchProfileAsync(proj.FullPath, profile, alignGcmUsername: true, writeAudit: false, ct: ct).ConfigureAwait(false);
                ctx.EmitLine?.Invoke(msg);
                return new CommandExecutionResult(ok, msg, msg, ExitCode: ok ? 0 : 1, RequestGitRefresh: true);
            }));

        var gitActions = new GitActionService();

        registry.Register(new DevCommandDescriptor(
            Id: "git.clone",
            DisplayName: "Clone Repository from .git URL",
            Description: "Securely clone an HTTPS/SSH repository into C:\\Users\\Hp\\dev (Untrusted by default + GCM aligned)",
            Category: "Git",
            Aliases: new[] { "clone url", "git clone url" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("url", "Repository .git URL", "https://github.com/owner/repo.git", Required: true)
            },
            PreviewCommandLine: ctx =>
            {
                var url = ctx.GetParam("url");
                var scope = ctx.GetParam("scope", GitActionService.InferScopeFromUrl(url));
                var stack = ctx.GetParam("stack", "systems");
                var name = ctx.GetParam("name", GitActionService.ExtractRepoNameFromUrl(url) ?? "<repo>");
                var dest = ProjectScaffolder.ResolveTargetDirectory(Cfg().DevRoot, name, stack, scope);
                return $"git clone --progress -- {url} \"{dest}\"";
            },
            Handler: async (ctx, ct) =>
            {
                var url = ctx.GetParam("url");
                var scope = ctx.GetParam("scope", GitActionService.InferScopeFromUrl(url));
                var stack = ctx.GetParam("stack", "systems");
                var name = ctx.GetParam("name");
                var branch = ctx.GetParam("branch");

                var (ok, targetPath, msg, output) = await gitActions.CloneAsync(
                    Cfg().DevRoot,
                    url,
                    scope,
                    stack,
                    customFolderName: string.IsNullOrWhiteSpace(name) ? null : name,
                    branch: string.IsNullOrWhiteSpace(branch) ? null : branch,
                    db: db,
                    onLine: l => ctx.EmitLine?.Invoke(l),
                    ct: ct).ConfigureAwait(false);

                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1, RequestFullRefresh: ok);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.remote-add",
            DisplayName: "Link Remote Origin (.git URL)",
            Description: "Attach origin remote to a local repository without one and fetch remote branches",
            Category: "Git",
            Aliases: new[] { "add remote", "link remote", "set origin" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("url", "Remote .git URL", "https://github.com/owner/repo.git", Required: true)
            },
            PreviewCommandLine: ctx => $"git remote add origin {ctx.GetParam("url")} && git fetch --prune origin",
            Handler: async (ctx, ct) =>
            {
                var proj = ctx.ActiveProject!;
                var (ok, msg, output) = await gitActions.AddRemoteOriginAsync(
                    proj.FullPath,
                    ctx.GetParam("url"),
                    scope: ctx.GetParam("scope"),
                    onLine: l => ctx.EmitLine?.Invoke(l),
                    ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1, RequestGitRefresh: true);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.stage-all",
            DisplayName: "Git Stage All Changes",
            Description: "Stage all modified, deleted, and untracked files in the active repository",
            Category: "Git",
            Aliases: new[] { "stage all", "git add" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: _ => "git add -A",
            Handler: async (ctx, ct) =>
            {
                var (ok, msg) = await gitActions.StageAllAsync(ctx.ActiveProject!.FullPath, ct).ConfigureAwait(false);
                ctx.EmitLine?.Invoke(msg);
                return new CommandExecutionResult(ok, msg, msg, ExitCode: ok ? 0 : 1, RequestGitRefresh: true);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.unstage-all",
            DisplayName: "Git Unstage All Changes",
            Description: "Remove all staged changes from the Git index without modifying working files",
            Category: "Git",
            Aliases: new[] { "unstage all", "git unstage" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: _ => "git restore --staged .",
            Handler: async (ctx, ct) =>
            {
                var (ok, msg) = await gitActions.UnstageAllAsync(ctx.ActiveProject!.FullPath, ct).ConfigureAwait(false);
                ctx.EmitLine?.Invoke(msg);
                return new CommandExecutionResult(ok, msg, msg, ExitCode: ok ? 0 : 1, RequestGitRefresh: true);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.commit",
            DisplayName: "Git Commit Staged Changes",
            Description: "Create a Git commit from staged changes using stdin (`git commit -F -`)",
            Category: "Git",
            Aliases: new[] { "commit", "git commit" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: true, // Repo may have pre-commit / prek hooks
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("message", "Commit Subject", "Concise summary of staged changes", Required: true)
            },
            PreviewCommandLine: ctx => $"git commit -F -  ({ctx.GetParam("message")})",
            Handler: async (ctx, ct) =>
            {
                var proj = ctx.ActiveProject!;
                var (ok, msg, output) = await gitActions.CommitAsync(
                    proj.FullPath, ctx.GetParam("message"), ctx.GetParam("body"),
                    onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1, RequestGitRefresh: true);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.pull",
            DisplayName: "Git Pull (--ff-only)",
            Description: "Fast-forward pull latest remote commits into the active branch",
            Category: "Git",
            Aliases: new[] { "pull", "git pull" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: _ => "git pull --ff-only",
            Handler: async (ctx, ct) =>
            {
                var (ok, msg, output) = await gitActions.PullAsync(
                    ctx.ActiveProject!.FullPath, gsw, onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1, RequestGitRefresh: true);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.push",
            DisplayName: "Git Push (gsw Identity Guarded)",
            Description: "Verify Author + gh CLI vs origin owner via isolated gsw guard before pushing",
            Category: "Git",
            Aliases: new[] { "push", "git push" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: ctx => $"git push (origin: {ctx.ActiveProject?.Git.Branch ?? "current"})",
            Handler: async (ctx, ct) =>
            {
                var (ok, msg, output) = await gitActions.PushAsync(
                    ctx.ActiveProject!.FullPath, gsw, onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1, RequestGitRefresh: true);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.branch-switch",
            DisplayName: "Git Switch Branch",
            Description: "Switch the active repository to an existing local branch",
            Category: "Git",
            Aliases: new[] { "switch branch", "checkout", "git switch" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("branch", "Branch Name", "e.g. main or feature/ui", Required: true, ValidationPattern: @"^[A-Za-z0-9._/\-]+$")
            },
            PreviewCommandLine: ctx => $"git switch {ctx.GetParam("branch")}",
            Handler: async (ctx, ct) =>
            {
                var (ok, msg) = await gitActions.SwitchBranchAsync(ctx.ActiveProject!.FullPath, ctx.GetParam("branch"), ct).ConfigureAwait(false);
                ctx.EmitLine?.Invoke(msg);
                return new CommandExecutionResult(ok, msg, msg, ExitCode: ok ? 0 : 1, RequestGitRefresh: true);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "git.branch-create",
            DisplayName: "Git Create New Branch",
            Description: "Create and switch to a new branch (`git switch -c <name>`)",
            Category: "Git",
            Aliases: new[] { "new branch", "create branch", "git branch" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("branch", "New Branch Name", "e.g. feat/git-workbench", Required: true, ValidationPattern: @"^[A-Za-z0-9._/\-]+$")
            },
            PreviewCommandLine: ctx => $"git switch -c {ctx.GetParam("branch")}",
            Handler: async (ctx, ct) =>
            {
                var (ok, msg) = await gitActions.CreateBranchAsync(ctx.ActiveProject!.FullPath, ctx.GetParam("branch"), ct).ConfigureAwait(false);
                ctx.EmitLine?.Invoke(msg);
                return new CommandExecutionResult(ok, msg, msg, ExitCode: ok ? 0 : 1, RequestGitRefresh: true);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "project.trust",
            DisplayName: "Trust Active Repository",
            Description: "Approve this repository to execute tests, linters, and hooks",
            Category: "Security",
            Aliases: new[] { "trust", "approve repo" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (ctx, _) =>
            {
                var p = ctx.ActiveProject!;
                host.SetTrust(p, ProjectTrustState.Trusted);
                return Task.FromResult(new CommandExecutionResult(true, $"Marked '{p.Name}' as Trusted"));
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "project.untrust",
            DisplayName: "Revoke Repository Trust",
            Description: "Reset repository to Untrusted (prompts before running repo code)",
            Category: "Security",
            Aliases: new[] { "untrust", "revoke trust" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (ctx, _) =>
            {
                var p = ctx.ActiveProject!;
                host.SetTrust(p, ProjectTrustState.Untrusted);
                return Task.FromResult(new CommandExecutionResult(true, $"Revoked trust for '{p.Name}'"));
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "project.pin",
            DisplayName: "Toggle Pin (Favorite Star)",
            Description: "Pin or unpin the active repository to the top of Forge lists",
            Category: "Project",
            Aliases: new[] { "pin", "star", "favorite" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (ctx, _) =>
            {
                host.TogglePin(ctx.ActiveProject!);
                return Task.FromResult(new CommandExecutionResult(true, $"Toggled pin on '{ctx.ActiveProject!.Name}'"));
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "project.archive",
            DisplayName: "Toggle Archive / Ignore",
            Description: "Archive or restore the active repository",
            Category: "Project",
            Aliases: new[] { "archive", "ignore", "restore" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (ctx, _) =>
            {
                host.ToggleArchive(ctx.ActiveProject!);
                return Task.FromResult(new CommandExecutionResult(true, $"Toggled archive on '{ctx.ActiveProject!.Name}'"));
            }));

        RegisterProjectLauncher(registry, "project.open-ag", "Continue / Open Antigravity Chat", "Resume the latest Antigravity chat for this repository", new[] { "ag", "antigravity", "chat" }, p => AppLauncher.OpenInAntigravity(p.FullPath, p.Conversations.FirstOrDefault()?.ConversationId, p.Name));
        RegisterProjectLauncher(registry, "project.new-ag", "Start New Antigravity Chat", "Launch a fresh Antigravity prompt scoped to this repository", new[] { "new ag", "new chat" }, p => AppLauncher.StartNewAntigravityChat(p.FullPath, p.Name));
        RegisterProjectLauncher(registry, "project.open-vscode", "Open in VS Code", "Open active repository in Visual Studio Code", new[] { "code", "vscode", "editor" }, p => AppLauncher.OpenInVsCode(p.FullPath));
        RegisterProjectLauncher(registry, "project.open-pw7", "Open PowerShell 7 in Project", "Open Windows Terminal (PW7) inside this repository", new[] { "pw7", "terminal", "shell" }, p => AppLauncher.OpenInTerminal(p.FullPath, false));
        RegisterProjectLauncher(registry, "project.open-bash", "Open Git Bash in Project", "Open Git Bash inside this repository", new[] { "bash", "git bash" }, p => AppLauncher.OpenInTerminal(p.FullPath, true));
        RegisterProjectLauncher(registry, "project.open-lazygit", "Open LazyGit in Project", "Launch LazyGit terminal UI inside this repository", new[] { "lazygit", "lg" }, p => AppLauncher.OpenLazyGit(p.FullPath));
        RegisterProjectLauncher(registry, "project.open-explorer", "Open Project in Explorer", "Reveal repository folder in Windows Explorer", new[] { "explorer", "folder" }, p => AppLauncher.OpenInExplorer(p.FullPath));
        RegisterProjectLauncher(registry, "project.open-github", "Open GitHub Remote in Browser", "Open repository origin URL in default browser", new[] { "github", "remote", "browser" }, p => AppLauncher.OpenUrl(p.Git.WebRemoteUrl));

        // ==================== MLBRIDGE, ROADMAP & TASKS ====================
        var mlBridge = new MlBridgeService();
        var roadmapSvc = new RoadmapFileService();
        var pyEnvs = new PythonEnvService();
        var kaggleSvc = new KaggleConnectorService();
        var cacheSvc = new BuildCacheService();

        registry.Register(new DevCommandDescriptor(
            Id: "cache.clean-repo",
            DisplayName: "Clean Regenerable Build & Lint Caches",
            Description: "Safely delete allowlisted bin/obj/__pycache__/.ruff_cache/.pytest_cache/.next folders inside active repo",
            Category: "Project",
            Aliases: new[] { "clean cache", "sweep cache", "reclaim disk", "clean bin obj" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: ctx => $"Sweep safe build/lint caches inside {ctx.ActiveProject?.Name} (bin, obj, __pycache__, .ruff_cache, .next)",
            Handler: (ctx, _) =>
            {
                var proj = ctx.ActiveProject!;
                var (ok, _, _, _, msg) = cacheSvc.CleanProjectCaches(proj.FullPath, line => ctx.EmitLine?.Invoke(line));
                return Task.FromResult(new CommandExecutionResult(ok, msg, msg, ExitCode: ok ? 0 : 1));
            }));

        // ==================== PYTHON ENVIRONMENTS (GUARDED UV) ====================
        registry.Register(new DevCommandDescriptor(
            Id: "uv.install",
            DisplayName: "Install Python Package (uv pip)",
            Description: "Install a PEP 508 package into the selected Python interpreter (default: dev\\.venv)",
            Category: "Environment",
            Aliases: new[] { "uv install", "pip install", "add package" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("package", "Package Specifier", "e.g. polars>=1.0", Required: true)
            },
            PreviewCommandLine: ctx =>
            {
                var py = ctx.GetParam("python", PlatformEnv.GetVenvPythonPath(Path.Combine(Cfg().DevRoot, ".venv")));
                return $"uv pip install --python \"{py}\" {ctx.GetParam("package")}";
            },
            Handler: async (ctx, ct) =>
            {
                var py = ctx.GetParam("python", PlatformEnv.GetVenvPythonPath(Path.Combine(Cfg().DevRoot, ".venv")));
                var (ok, msg, output) = await pyEnvs.InstallOrUpgradeAsync(py, ctx.GetParam("package"), upgrade: false, onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "uv.upgrade",
            DisplayName: "Upgrade Python Package (uv pip)",
            Description: "Upgrade an installed Python package in the selected interpreter",
            Category: "Environment",
            Aliases: new[] { "uv upgrade", "pip upgrade" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("package", "Package Name", "e.g. ruff", Required: true)
            },
            PreviewCommandLine: ctx =>
            {
                var py = ctx.GetParam("python", PlatformEnv.GetVenvPythonPath(Path.Combine(Cfg().DevRoot, ".venv")));
                return $"uv pip install --upgrade --python \"{py}\" {ctx.GetParam("package")}";
            },
            Handler: async (ctx, ct) =>
            {
                var py = ctx.GetParam("python", PlatformEnv.GetVenvPythonPath(Path.Combine(Cfg().DevRoot, ".venv")));
                var (ok, msg, output) = await pyEnvs.InstallOrUpgradeAsync(py, ctx.GetParam("package"), upgrade: true, onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "uv.uninstall",
            DisplayName: "Uninstall Python Package (uv pip)",
            Description: "Remove an installed package from the selected Python environment",
            Category: "Environment",
            Aliases: new[] { "uv uninstall", "pip uninstall", "remove package" },
            Risk: CommandRiskLevel.Destructive,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("package", "Package Name", "e.g. old-pkg", Required: true)
            },
            PreviewCommandLine: ctx =>
            {
                var py = ctx.GetParam("python", PlatformEnv.GetVenvPythonPath(Path.Combine(Cfg().DevRoot, ".venv")));
                return $"uv pip uninstall --python \"{py}\" {ctx.GetParam("package")}";
            },
            Handler: async (ctx, ct) =>
            {
                var py = ctx.GetParam("python", PlatformEnv.GetVenvPythonPath(Path.Combine(Cfg().DevRoot, ".venv")));
                var (ok, msg, output) = await pyEnvs.UninstallAsync(py, ctx.GetParam("package"), onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "uv.check",
            DisplayName: "Verify Python Dependency Integrity (uv pip check)",
            Description: "Check all installed packages in dev\\.venv for broken or conflicting requirements",
            Category: "Environment",
            Aliases: new[] { "uv check", "pip check", "env check" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: ctx =>
            {
                var py = ctx.GetParam("python", PlatformEnv.GetVenvPythonPath(Path.Combine(Cfg().DevRoot, ".venv")));
                return $"uv pip check --python \"{py}\"";
            },
            Handler: async (ctx, ct) =>
            {
                var py = ctx.GetParam("python", PlatformEnv.GetVenvPythonPath(Path.Combine(Cfg().DevRoot, ".venv")));
                var (ok, msg, output) = await pyEnvs.CheckEnvironmentAsync(py, onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1);
            }));

        // ==================== KAGGLE LIVE BRIDGE ====================
        registry.Register(new DevCommandDescriptor(
            Id: "kaggle.status",
            DisplayName: "Kaggle — Check Kernel Run Status",
            Description: "Query live Kaggle worker status (`QUEUED / RUNNING / COMPLETE / ERROR`) via kaggle CLI",
            Category: "MLBridge",
            Aliases: new[] { "kaggle status", "kernel status", "kaggle live" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("slug", "Kaggle Kernel Slug", "e.g. krishnealdutta/08-ensemble-submit", Required: true)
            },
            PreviewCommandLine: ctx => $"kaggle kernels status {ctx.GetParam("slug")}",
            Handler: async (ctx, ct) =>
            {
                var slug = ctx.GetParam("slug");
                var (st, detail) = await kaggleSvc.GetKernelStatusAsync(slug, ct).ConfigureAwait(false);
                ctx.EmitLine?.Invoke(detail);
                bool ok = st is not ("INVALID" or "UNAVAILABLE" or "ERROR");
                return new CommandExecutionResult(ok, $"{slug} -> {st}", detail, ExitCode: ok ? 0 : 1);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "mlbridge.init",
            DisplayName: "MLBridge — Initialize .mlbridge.toml",
            Description: "Create a canonical .mlbridge.toml Kaggle sync configuration in this repository",
            Category: "MLBridge",
            Aliases: new[] { "mlbridge init", "init kaggle", "setup mlbridge" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: _ => "mlbridge init --user krishnealdutta",
            Handler: async (ctx, ct) =>
            {
                var (ok, msg, output) = await mlBridge.InitAsync(ctx.ActiveProject!.FullPath, onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1, RequestFullRefresh: ok);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "mlbridge.push-dry",
            DisplayName: "MLBridge — Dry-Run Dataset Sync",
            Description: "Stage & validate configured src/ and notebooks/ without uploading to Kaggle",
            Category: "MLBridge",
            Aliases: new[] { "mlbridge dry run", "kaggle dry run", "mlbridge preview" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: true,
            ExecutesProjectCode: true, // Runs repo lint_cmd/smoke_cmd pre-push checks
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("message", "Version Note", "Sync code & notebooks", Required: false, DefaultValue: "Sync code & notebooks")
            },
            PreviewCommandLine: ctx => $"mlbridge push --dry-run{(ctx.GetParam("skip_checks") == "true" ? " --skip-checks" : "")} -m \"{ctx.GetParam("message", "Sync code & notebooks")}\"",
            Handler: async (ctx, ct) =>
            {
                var skip = ctx.GetParam("skip_checks").Equals("true", StringComparison.OrdinalIgnoreCase);
                var (ok, msg, output) = await mlBridge.PushDatasetAsync(
                    ctx.ActiveProject!.FullPath, ctx.GetParam("message", "Sync code & notebooks"),
                    dryRun: true, skipChecks: skip, onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "mlbridge.push",
            DisplayName: "MLBridge — Push Dataset to Kaggle",
            Description: "Run pre-push checks and upload configured code & notebooks to Kaggle Dataset",
            Category: "MLBridge",
            Aliases: new[] { "mlbridge push", "mlbridge sync", "kaggle push" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: true,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("message", "Version Message", "Sync code & notebooks", Required: false, DefaultValue: "Sync code & notebooks")
            },
            PreviewCommandLine: ctx => $"mlbridge push{(ctx.GetParam("skip_checks") == "true" ? " --skip-checks" : "")} -m \"{ctx.GetParam("message", "Sync code & notebooks")}\"",
            Handler: async (ctx, ct) =>
            {
                var skip = ctx.GetParam("skip_checks").Equals("true", StringComparison.OrdinalIgnoreCase);
                var (ok, msg, output) = await mlBridge.PushDatasetAsync(
                    ctx.ActiveProject!.FullPath, ctx.GetParam("message", "Sync code & notebooks"),
                    dryRun: false, skipChecks: skip, onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1, RequestFullRefresh: ok);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "mlbridge.push-kernel",
            DisplayName: "MLBridge — Push Kaggle Kernel Notebook",
            Description: "Push a registered kernel from [kaggle.kernels.<name>] in .mlbridge.toml",
            Category: "MLBridge",
            Aliases: new[] { "push kernel", "mlbridge kernel" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("kernel", "Kernel Key", "e.g. train", Required: true, ValidationPattern: @"^[A-Za-z0-9._\-]+$")
            },
            PreviewCommandLine: ctx => $"mlbridge push-kernel {ctx.GetParam("kernel")}",
            Handler: async (ctx, ct) =>
            {
                var (ok, msg, output) = await mlBridge.PushKernelAsync(
                    ctx.ActiveProject!.FullPath, ctx.GetParam("kernel"), dryRun: false,
                    onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1, RequestFullRefresh: ok);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "mlbridge.pull",
            DisplayName: "MLBridge — Pull Finished Kaggle Outputs",
            Description: "Download finished Kaggle notebook outputs & summary into models/",
            Category: "MLBridge",
            Aliases: new[] { "mlbridge pull", "kaggle pull", "pull outputs" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("slug", "Kaggle Kernel Slug", "e.g. krishnealdutta/rsna-train", Required: true, ValidationPattern: @"^[A-Za-z0-9._/\-]+$")
            },
            PreviewCommandLine: ctx => $"mlbridge pull {ctx.GetParam("slug")}",
            Handler: async (ctx, ct) =>
            {
                var (ok, msg, output) = await mlBridge.PullKernelOutputsAsync(
                    ctx.ActiveProject!.FullPath, ctx.GetParam("slug"), ctx.GetParam("tag"),
                    onLine: l => ctx.EmitLine?.Invoke(l), ct: ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, output, ExitCode: ok ? 0 : 1, RequestFullRefresh: ok);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "roadmap.create",
            DisplayName: "Create ProjectStage.md Roadmap",
            Description: "Scaffold a structured ProjectStage.md implementation roadmap in the active repository",
            Category: "Roadmap",
            Aliases: new[] { "new roadmap", "init roadmap", "projectstage" },
            Risk: CommandRiskLevel.Mutating,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: ctx => $"Create {ctx.ActiveProject?.Name}/ProjectStage.md",
            Handler: async (ctx, ct) =>
            {
                var p = ctx.ActiveProject!;
                var (ok, _, msg) = await roadmapSvc.CreateDefaultAsync(p.FullPath, p.Name, ct).ConfigureAwait(false);
                return new CommandExecutionResult(ok, msg, ExitCode: ok ? 0 : 1);
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "tasks.add",
            DisplayName: "Add Project Task",
            Description: "Add a lightweight checklist task to the active repository (stored in devctl.db)",
            Category: "Tasks",
            Aliases: new[] { "add task", "todo", "new task" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: new[]
            {
                new CommandParamSpec("title", "Task Description", "e.g. Run ablation on fold 2", Required: true)
            },
            Handler: (ctx, _) =>
            {
                var p = ctx.ActiveProject!;
                var title = ctx.GetParam("title");
                db.AddProjectTask(p.FullPath, title, ctx.GetParam("group", "General"));
                return Task.FromResult(new CommandExecutionResult(true, $"Added task: {title}"));
            }));

        // ==================== OPERATIONS MANAGEMENT ====================
        registry.Register(new DevCommandDescriptor(
            Id: "ops.cancel-all",
            DisplayName: "Cancel All Running Operations",
            Description: "Send cancellation & process-tree termination to all active background jobs",
            Category: "Operations",
            Aliases: new[] { "stop all", "kill ops", "cancel jobs" },
            Risk: CommandRiskLevel.Destructive,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: _ => "Cancel all running Operations Center jobs",
            Handler: (_, _) =>
            {
                var n = host.CancelAllOperations();
                return Task.FromResult(new CommandExecutionResult(true, n > 0 ? $"Requested cancellation for {n} running operation(s)" : "No running operations."));
            }));

        registry.Register(new DevCommandDescriptor(
            Id: "ops.clear-finished",
            DisplayName: "Clear Completed Operations",
            Description: "Clear finished operations from the live queue (SQLite audit_log stays intact)",
            Category: "Operations",
            Aliases: new[] { "clear ops", "clean queue" },
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (_, _) =>
            {
                var n = host.ClearCompletedOperations();
                return Task.FromResult(new CommandExecutionResult(true, $"Cleared {n} completed operation(s) from live view"));
            }));
    }

    private static void RegisterNav(
        ICommandRegistry registry,
        string id,
        string name,
        string desc,
        string category,
        string[] aliases,
        string shortcut,
        string route,
        CommandHostHooks host)
    {
        registry.Register(new DevCommandDescriptor(
            Id: id,
            DisplayName: name,
            Description: desc,
            Category: category,
            Aliases: aliases,
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: false,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: shortcut,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (_, _) =>
            {
                host.Navigate(route);
                return Task.FromResult(new CommandExecutionResult(true, $"Navigated to {route}", NavigateToRoute: route));
            }));
    }

    private static void RegisterProjectRunnerCmd(
        ICommandRegistry registry,
        string id,
        string name,
        string desc,
        string category,
        string[] aliases,
        string runnerAction,
        CommandRiskLevel risk,
        bool executesCode)
    {
        registry.Register(new DevCommandDescriptor(
            Id: id,
            DisplayName: name,
            Description: desc,
            Category: category,
            Aliases: aliases,
            Risk: risk,
            RequiresProjectContext: true,
            ExecutesProjectCode: executesCode,
            TrackInOperations: true,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            PreviewCommandLine: ctx => ctx.ActiveProject is not null
                ? ProjectCommandRunner.ResolveSpec(ctx.ActiveProject, runnerAction).DisplayLabel
                : runnerAction,
            Handler: async (ctx, ct) =>
            {
                var proj = ctx.ActiveProject!;
                var res = await ProjectCommandRunner.RunActionAsync(
                    proj,
                    runnerAction,
                    auditDb: null, // OperationExecutor logs the canonical audit entry
                    onOutputLine: line => ctx.EmitLine?.Invoke(line),
                    ct: ct).ConfigureAwait(false);

                var firstLine = res.Output.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? (res.Ok ? "Passed" : "Failed");
                if (firstLine.Length > 140) firstLine = firstLine[..140] + "…";
                return new CommandExecutionResult(
                    Ok: res.Ok,
                    Summary: firstLine,
                    Output: res.Output,
                    ExitCode: res.ExitCode,
                    DurationSec: res.DurationSec,
                    Cancelled: res.Cancelled,
                    RequestGitRefresh: runnerAction == "fetch");
            }));
    }

    private static void RegisterProjectLauncher(
        ICommandRegistry registry,
        string id,
        string name,
        string desc,
        string[] aliases,
        Func<ProjectInfo, (bool Ok, string Message)> launcher)
    {
        registry.Register(new DevCommandDescriptor(
            Id: id,
            DisplayName: name,
            Description: desc,
            Category: "Project",
            Aliases: aliases,
            Risk: CommandRiskLevel.ReadOnly,
            RequiresProjectContext: true,
            ExecutesProjectCode: false,
            TrackInOperations: false,
            DefaultShortcut: null,
            Parameters: Array.Empty<CommandParamSpec>(),
            Handler: (ctx, _) =>
            {
                var (ok, msg) = launcher(ctx.ActiveProject!);
                return Task.FromResult(new CommandExecutionResult(ok, msg, ExitCode: ok ? 0 : 1));
            }));
    }
}
