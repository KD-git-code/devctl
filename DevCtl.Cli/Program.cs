using System.Diagnostics;
using DevCtl.Cli;
using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Commands;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Meridian;
using DevCtl.Infrastructure.Persistence;

ConsoleUi.Init();
var db = new DevCtlDb();
var config = DevCtlConfig.CreateDefault(db.GetConfiguredDevRoot(), db.GetConfiguredVaultsRoot());
var stateStore = new DevCtlStateStore();
var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "ui";

return cmd switch
{
    "help" or "-h" or "--help" => PrintHelp(),
    "version" or "-v" or "--version" => PrintVersion(),
    "ui" or "gui" or "dashboard" => LaunchUi(args.Skip(1).ToArray()),
    "list" or "ls" => await RunListAsync(config, stateStore, db, args.Skip(1).ToArray()),
    "doctor" or "health" => await RunDoctorAsync(config, stateStore, db),
    "convs" or "conversations" or "ag" => await RunConvsAsync(config, stateStore, db, args.Skip(1).ToArray()),
    "runs" or "ml" => await RunMlRunsAsync(config, args.Skip(1).ToArray()),
    "envs" or "python" => await RunEnvsAsync(config, stateStore, db),
    "kaggle" => await RunKaggleAsync(args.Skip(1).ToArray()),
    "audit" => RunAudit(db, args.Skip(1).ToArray()),
    "commands" or "cmd" => RunCommandsCatalog(config, db, args.Skip(1).ToArray()),
    "sync" => await RunMorningSyncAsync(config, stateStore, db),
    "roadmap" => await RunRoadmapAsync(config, stateStore, db, args.Skip(1).ToArray()),
    "tasks" or "todo" => await RunTasksAsync(config, stateStore, db, args.Skip(1).ToArray()),
    "open" => await RunOpenAsync(config, stateStore, db, args.Skip(1).ToArray()),
    "run" or "exec" => await RunActionAsync(config, stateStore, db, args.Skip(1).ToArray()),
    "trust" => await RunTrustAsync(config, stateStore, db, args.Skip(1).ToArray(), ProjectTrustState.Trusted),
    "untrust" => await RunTrustAsync(config, stateStore, db, args.Skip(1).ToArray(), ProjectTrustState.Untrusted),
    "pin" => await RunToggleStateAsync(config, stateStore, db, args.Skip(1).ToArray(), isPin: true, value: true),
    "unpin" => await RunToggleStateAsync(config, stateStore, db, args.Skip(1).ToArray(), isPin: true, value: false),
    "ignore" or "archive" => await RunToggleStateAsync(config, stateStore, db, args.Skip(1).ToArray(), isPin: false, value: true),
    "unignore" or "unarchive" => await RunToggleStateAsync(config, stateStore, db, args.Skip(1).ToArray(), isPin: false, value: false),
    "new" => await RunNewAsync(config, db, args.Skip(1).ToArray()),
    "clone" => await RunCloneAsync(config, db, args.Skip(1).ToArray()),
    _ => PrintUnknown(cmd)
};

static int PrintUnknown(string cmd)
{
    Console.WriteLine($"\n  {ConsoleUi.Red("✕ Unknown command:")} {ConsoleUi.Bold(cmd)}");
    PrintHelp();
    return 1;
}

static int PrintHelp()
{
    var ver = typeof(DevCtlConfig).Assembly.GetName().Version?.ToString(3) ?? "0.8.5";
    ConsoleUi.Banner("Engineering Control Center · Forge / Vector / Meridian", $"v{ver}");

    var rows = new List<string[]>
    {
        new[] { ConsoleUi.Accent("devctl [ui] [--view V] [--project P] [--tab T]"), "Launch native WPF Workstation UI (optionally deep-linked)" },
        new[] { ConsoleUi.Accent("devctl list [--stack S] [--dirty] [--pinned] [--all]"), "List repositories with branch, trust & governance" },
        new[] { ConsoleUi.Accent("devctl doctor"), "Run Meridian telemetry, PATH, Python, Vault & Git checks" },
        new[] { ConsoleUi.Accent("devctl envs"), "Inspect discovered Python environments & .dist-info package counts" },
        new[] { ConsoleUi.Accent("devctl kaggle [status <slug>]"), "List your Kaggle notebooks or query live Save & Run All status" },
        new[] { ConsoleUi.Accent("devctl commands [search]"), "List or search Universal Command Registry descriptors" },
        new[] { ConsoleUi.Accent("devctl sync"), "Morning Sync: fetch all active Git repos via Operations Engine" },
        new[] { ConsoleUi.Accent("devctl clone <url> [--scope personal|academic] [--stack S] [--name N] [--branch B]"), "Securely clone HTTPS/SSH .git repo into canonical dev\\ (Untrusted)" },
        new[] { ConsoleUi.Accent("devctl roadmap <project>"), "Inspect ProjectStage.md implementation roadmap & progress" },
        new[] { ConsoleUi.Accent("devctl tasks <project> [add \"<text>\" [--group G]]"), "View or add lightweight project tasks (devctl.db)" },
        new[] { ConsoleUi.Accent("devctl convs [project] [--limit N]"), "Browse Antigravity conversations (all or per project)" },
        new[] { ConsoleUi.Accent("devctl runs [project] [--limit N]"), "Inspect recent mlbridge Kaggle & local experiment runs" },
        new[] { ConsoleUi.Accent("devctl audit [--limit N] [--search Q]"), "Inspect redacted SQLite operational audit history" },
        new[] { ConsoleUi.Accent("devctl open <project> [--ide agy|code|wt|bash|lazygit|explorer|github]"), "Fuzzy-match a project and open it securely" },
        new[] { ConsoleUi.Accent("devctl run <project> <test|lint|ruff-fix|prek|fetch|status>"), "Run audited verification or safe Ruff auto-fix command" },
        new[] { ConsoleUi.Accent("devctl trust|untrust <project>"), "Grant or revoke project execution trust boundary" },
        new[] { ConsoleUi.Accent("devctl pin|unpin <project>"), "Star or unstar a favorite project" },
        new[] { ConsoleUi.Accent("devctl ignore|unignore <project>"), "Archive or restore a retired project" },
        new[] { ConsoleUi.Accent("devctl new <name> [--stack python-ml|dotnet|web] [--scope personal|academic]"), "Scaffold a canonical repo with AGENTS.md + prek" }
    };

    ConsoleUi.PrintTable(new[] { "COMMAND", "DESCRIPTION" }, rows);
    Console.WriteLine($"  {ConsoleUi.Muted("Tip: All commands run non-elevated (asInvoker) with ArgumentList isolation & secret redaction.")}\n");
    return 0;
}

static int PrintVersion()
{
    var ver = typeof(DevCtlConfig).Assembly.GetName().Version?.ToString(3) ?? "0.9.9";
    var privSuffix = PlatformEnv.IsWindows ? " · asInvoker" : "";
    Console.WriteLine($"devctl {ver} (Forge / Vector / Meridian · .NET 10 · {PlatformEnv.OsDisplayLabel}{privSuffix})");
    return 0;
}

static int LaunchUi(string[] uiArgs)
{
    var cliDir = AppContext.BaseDirectory;
    var candidates = PlatformEnv.IsWindows
        ? new[]
        {
            Path.Combine(cliDir, "DevCtl.UI.exe"),
            Path.GetFullPath(Path.Combine(cliDir, "..", "..", "..", "..", "DevCtl.UI", "bin", "Release", "net10.0-windows", "DevCtl.UI.exe")),
            Path.GetFullPath(Path.Combine(cliDir, "..", "..", "..", "..", "DevCtl.UI", "bin", "Debug", "net10.0-windows", "DevCtl.UI.exe")),
            Path.Combine(cliDir, "DevCtl.UI.Avalonia.exe"),
            Path.GetFullPath(Path.Combine(cliDir, "..", "..", "..", "..", "DevCtl.UI.Avalonia", "bin", "Release", "net10.0", "DevCtl.UI.Avalonia.exe")),
        }
        : new[]
        {
            Path.Combine(cliDir, "DevCtl.UI.Avalonia"),
            Path.GetFullPath(Path.Combine(cliDir, "..", "..", "..", "..", "DevCtl.UI.Avalonia", "bin", "Release", "net10.0", "DevCtl.UI.Avalonia")),
            Path.GetFullPath(Path.Combine(cliDir, "..", "..", "..", "..", "DevCtl.UI.Avalonia", "bin", "Debug", "net10.0", "DevCtl.UI.Avalonia")),
        };

    var uiExe = candidates.FirstOrDefault(File.Exists);
    if (uiExe is null)
    {
        if (!PlatformEnv.IsWindows)
        {
            Console.WriteLine($"  {ConsoleUi.Cyan("ℹ")} DevCtl CLI active on {PlatformEnv.OsDisplayLabel} — use {ConsoleUi.Accent("'devctl list'")} or {ConsoleUi.Accent("'devctl doctor'")} (build `DevCtl.UI.Avalonia` for desktop UI).");
            return 0;
        }
        Console.WriteLine($"  {ConsoleUi.Red("✕ DevCtl.UI.exe not found.")} Run: {ConsoleUi.Accent("dotnet build DevCtl.sln -c Release")}");
        return 1;
    }

    var psi = new ProcessStartInfo { FileName = uiExe, UseShellExecute = false };
    for (int i = 0; i < uiArgs.Length; i++)
    {
        if (uiArgs[i].Equals("--onboarding", StringComparison.OrdinalIgnoreCase)
            || uiArgs[i].Equals("--wizard", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add(uiArgs[i]);
            continue;
        }
        if (i + 1 < uiArgs.Length && (
            uiArgs[i].Equals("--view", StringComparison.OrdinalIgnoreCase)
            || uiArgs[i].Equals("--project", StringComparison.OrdinalIgnoreCase)
            || uiArgs[i].Equals("--tab", StringComparison.OrdinalIgnoreCase)))
        {
            psi.ArgumentList.Add(uiArgs[i]);
            psi.ArgumentList.Add(uiArgs[++i]);
        }
    }

    Process.Start(psi);
    Console.WriteLine($"  {ConsoleUi.Green("✓")} Launched {ConsoleUi.Bold("DevCtl Workstation")} {ConsoleUi.Muted("(" + Path.GetFileName(uiExe) + ")")}");
    return 0;
}

static async Task<int> RunListAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db, string[] rest)
{
    string? stackFilter = null;
    bool dirtyOnly = false;
    bool pinnedOnly = false;
    bool includeArchived = false;
    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--stack" or "-s" && i + 1 < rest.Length) stackFilter = rest[++i];
        else if (rest[i] is "--dirty" or "-d") dirtyOnly = true;
        else if (rest[i] is "--pinned" or "-p") pinnedOnly = true;
        else if (rest[i] is "--all" or "-a" or "--archived") includeArchived = true;
    }

    var scanner = new WorkspaceScanner(cfg, store, db);
    var (projects, _) = await scanner.ScanAsync();

    var archivedTotal = projects.Count(p => p.IsArchived);
    var filtered = projects.Where(p =>
        (includeArchived || !p.IsArchived) &&
        (!dirtyOnly || p.Git.DirtyCount > 0) &&
        (!pinnedOnly || p.IsPinned) &&
        (string.IsNullOrEmpty(stackFilter) ||
         p.StackLabel.Contains(stackFilter, StringComparison.OrdinalIgnoreCase) ||
         p.Stack.ToString().Contains(stackFilter, StringComparison.OrdinalIgnoreCase))
    ).ToList();

    ConsoleUi.Banner("Workspace Repositories", $"{filtered.Count} shown · {archivedTotal} archived");

    if (filtered.Count == 0)
    {
        Console.WriteLine($"  {ConsoleUi.Muted("No projects matched your filters.")}\n");
        return 0;
    }

    var rows = new List<string[]>();
    foreach (var p in filtered)
    {
        var prefix = p.IsPinned ? ConsoleUi.Yellow("★ ") : p.IsArchived ? ConsoleUi.Muted("◌ ") : "  ";
        var nameStyled = p.IsArchived ? ConsoleUi.Muted(p.Name) : ConsoleUi.Bold(ConsoleUi.White(p.Name));
        var stackStyled = p.Stack switch
        {
            ProjectStack.DotNet => ConsoleUi.Secondary(p.StackLabel),
            ProjectStack.PythonMl => ConsoleUi.Cyan(p.StackLabel),
            ProjectStack.WebNode => ConsoleUi.Accent(p.StackLabel),
            _ => ConsoleUi.Muted(p.StackLabel)
        };

        string gitCell;
        if (!p.Git.IsGitRepo) gitCell = ConsoleUi.Muted("no git");
        else
        {
            var dirtyStr = p.Git.DirtyCount > 0 ? ConsoleUi.Yellow($" ●{p.Git.DirtyCount}") : ConsoleUi.Green(" ✓");
            var syncStr = (p.Git.Ahead > 0 ? ConsoleUi.Secondary($" ↑{p.Git.Ahead}") : "") +
                          (p.Git.Behind > 0 ? ConsoleUi.Red($" ↓{p.Git.Behind}") : "");
            gitCell = ConsoleUi.White(ConsoleUi.Truncate(p.Git.Branch, 12)) + dirtyStr + syncStr;
        }

        var idCell = p.Git.IdentityStatus switch
        {
            GitIdentityStatus.PersonalOk => ConsoleUi.Green("personal"),
            GitIdentityStatus.AcademicOk => ConsoleUi.Cyan("academic"),
            GitIdentityStatus.Mismatch => ConsoleUi.Red("MISMATCH!"),
            GitIdentityStatus.NotGit => ConsoleUi.Muted("—"),
            _ => ConsoleUi.Muted("other")
        };

        var trustCell = p.TrustState == ProjectTrustState.Trusted
            ? ConsoleUi.Green("trusted")
            : ConsoleUi.Muted("untrusted");

        var agCell = p.ConversationCount > 0 ? ConsoleUi.Accent(p.ConversationCount.ToString()) : ConsoleUi.Muted("0");
        var flags =
            (p.Governance.HasAgentsMd ? ConsoleUi.Green("A") : ConsoleUi.Muted("·")) +
            (p.Governance.HasPreCommit ? ConsoleUi.Green("P") : ConsoleUi.Muted("·")) +
            (p.Governance.HasMlBridgeToml ? ConsoleUi.Cyan("M") : ConsoleUi.Muted("·")) +
            (p.Governance.HasTests ? ConsoleUi.Secondary("T") : ConsoleUi.Muted("·"));

        rows.Add(new[]
        {
            prefix + nameStyled,
            stackStyled,
            gitCell,
            idCell,
            trustCell,
            agCell,
            flags,
            ConsoleUi.Muted(ConsoleUi.Truncate(Path.GetRelativePath(cfg.DevRoot, p.FullPath), 34))
        });
    }

    ConsoleUi.PrintTable(
        new[] { "PROJECT", "STACK", "GIT", "IDENTITY", "TRUST", "AG", "GOV", "LOCATION" },
        rows,
        new[] { false, false, false, false, false, true, false, false });

    Console.WriteLine($"  {ConsoleUi.Muted("GOV: A=AGENTS.md  P=prek  M=mlbridge  T=tests   ·   Use `devctl trust <repo>` to trust execution.")}\n");
    return 0;
}

static async Task<int> RunDoctorAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db)
{
    var scanner = new WorkspaceScanner(cfg, store, db);
    var (projects, _) = await scanner.ScanAsync();
    var healthSvc = new SystemHealthService(cfg, db: db);
    var snap = await healthSvc.CaptureAsync(projects);

    ConsoleUi.Banner($"Meridian Environment Doctor · {snap.EffectiveMachineName}", snap.CapturedAtLocal.ToString("yyyy-MM-dd HH:mm:ss"));

    Console.WriteLine($"  {ConsoleUi.Bold(ConsoleUi.Cyan("SYSTEM TELEMETRY"))}");
    Console.WriteLine($"  {"RAM",-14} {ConsoleUi.Bar(snap.RamUsedPercent, 20, 75, 85)}  {ConsoleUi.Bold($"{snap.RamUsedGb:F2}/{snap.RamTotalGb:F2} GB")} {ConsoleUi.Muted($"({snap.RamUsedPercent:F1}% · Commit {snap.CommitUsedPercent:F1}%)")}");
    foreach (var d in snap.Drives)
        Console.WriteLine($"  {ConsoleUi.Truncate(d.DisplayLabel, 14),-14} {ConsoleUi.Bar(d.UsedPercent, 20, 80, 90)}  {ConsoleUi.Bold($"{d.FreeGb:F1} GB free")} {ConsoleUi.Muted($"/ {d.TotalGb:F1} GB ({d.UsedPercent:F1}% used)")}");
    if (snap.Gpu.Available)
        Console.WriteLine($"  {ConsoleUi.Truncate(snap.Gpu.ShortName, 14),-14} {ConsoleUi.Bar(snap.Gpu.MemoryUsedPercent, 20, 75, 90)}  {ConsoleUi.Bold($"{snap.Gpu.MemoryUsedMb}/{snap.Gpu.MemoryTotalMb} MiB")} {ConsoleUi.Muted($"· {snap.Gpu.TemperatureC}°C · {snap.Gpu.UtilizationPercent}% util")}");
    Console.WriteLine();

    var rows = snap.Checks.Select(c =>
    {
        var badge = c.Severity switch
        {
            DoctorSeverity.Pass => ConsoleUi.Green("● PASS"),
            DoctorSeverity.Warn => ConsoleUi.Yellow("▲ WARN"),
            _ => ConsoleUi.Red("✕ FAIL")
        };
        var summary = c.Severity == DoctorSeverity.Pass
            ? ConsoleUi.White(ConsoleUi.Truncate(c.Summary, 56))
            : ConsoleUi.Yellow(ConsoleUi.Truncate(c.Summary, 56));
        return new[] { badge, ConsoleUi.Muted(c.Category), ConsoleUi.Bold(c.Name), summary };
    }).ToList();

    ConsoleUi.PrintTable(new[] { "STATUS", "GROUP", "CHECK", "DETAILS" }, rows);

    var score = snap.Checks.Count > 0
        ? (int)Math.Round(100.0 * (snap.PassCount + 0.5 * snap.WarnCount) / snap.Checks.Count)
        : 100;
    var scoreStyled = snap.FailCount > 0 ? ConsoleUi.Red($"{score}%")
        : snap.WarnCount > 0 ? ConsoleUi.Yellow($"{score}%")
        : ConsoleUi.Green($"{score}%");

    Console.WriteLine($"  Health Score: {ConsoleUi.Bold(scoreStyled)}   " +
                      $"{ConsoleUi.Green($"{snap.PassCount} pass")}  " +
                      $"{ConsoleUi.Yellow($"{snap.WarnCount} warn")}  " +
                      $"{ConsoleUi.Red($"{snap.FailCount} fail")}\n");
    return snap.FailCount > 0 ? 1 : 0;
}

static async Task<int> RunConvsAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db, string[] rest)
{
    string? projFilter = null;
    int limit = 15;
    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--limit" or "-n" && i + 1 < rest.Length) int.TryParse(rest[++i], out limit);
        else if (!rest[i].StartsWith('-')) projFilter = rest[i];
    }

    var scanner = new WorkspaceScanner(cfg, store, db);
    var (projects, allConvs) = await scanner.ScanAsync();

    IReadOnlyList<AntigravityConversation> list;
    string subtitle;
    if (!string.IsNullOrWhiteSpace(projFilter))
    {
        var proj = projects.FirstOrDefault(p => p.Name.Contains(projFilter, StringComparison.OrdinalIgnoreCase));
        list = proj is not null
            ? proj.Conversations
            : allConvs.Where(c => c.Title.Contains(projFilter, StringComparison.OrdinalIgnoreCase) ||
                                  c.NormalizedWorkspacePath.Contains(projFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        subtitle = $"Filtered by '{projFilter}' · {list.Count} match(es)";
    }
    else
    {
        list = allConvs;
        subtitle = $"{list.Count} top-level conversation(s)";
    }

    ConsoleUi.Banner("Antigravity Conversations", subtitle);
    if (list.Count == 0)
    {
        Console.WriteLine($"  {ConsoleUi.Muted("No matching conversations found.")}\n");
        return 0;
    }

    var rows = list.Take(limit).Select(c =>
    {
        var wsName = string.IsNullOrEmpty(c.NormalizedWorkspacePath)
            ? ConsoleUi.Muted("global")
            : ConsoleUi.Cyan(ConsoleUi.Truncate(Path.GetFileName(c.NormalizedWorkspacePath), 22));
        var shortId = c.ConversationId.Length >= 8 ? c.ConversationId[..8] : c.ConversationId;
        return new[]
        {
            ConsoleUi.Muted(ConsoleUi.RelativeTime(c.LastModifiedUtc)),
            ConsoleUi.Secondary(c.StepCount.ToString()),
            ConsoleUi.Muted(shortId),
            wsName,
            ConsoleUi.White(ConsoleUi.Truncate(c.Title, 46))
        };
    }).ToList();

    ConsoleUi.PrintTable(new[] { "WHEN", "STEPS", "ID", "WORKSPACE", "TITLE" }, rows, new[] { false, true, false, false, false });
    Console.WriteLine();
    return 0;
}

static Task<int> RunMlRunsAsync(DevCtlConfig cfg, string[] rest)
{
    string? projFilter = null;
    int limit = 20;
    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--limit" or "-n" && i + 1 < rest.Length) int.TryParse(rest[++i], out limit);
        else if (!rest[i].StartsWith('-')) projFilter = rest[i];
    }

    var reader = new MlBridgeReader(cfg.MlBridgeDbPath);
    var runs = reader.ReadRecentRuns(200);
    if (!string.IsNullOrWhiteSpace(projFilter))
        runs = runs.Where(r => r.Project.Contains(projFilter, StringComparison.OrdinalIgnoreCase)).ToList();

    ConsoleUi.Banner("MLBridge Experiment & Kaggle Runs", $"{runs.Count} logged run(s)");
    if (runs.Count == 0)
    {
        Console.WriteLine($"  {ConsoleUi.Muted("No runs logged in ~/.local/share/mlbridge/runs.db yet.")}\n");
        return Task.FromResult(0);
    }

    var rows = runs.Take(limit).Select(r =>
    {
        var status = r.Status.Equals("ok", StringComparison.OrdinalIgnoreCase) || r.Status.Equals("success", StringComparison.OrdinalIgnoreCase)
            ? ConsoleUi.Green("✓ " + r.Status)
            : ConsoleUi.Red("✕ " + r.Status);
        return new[]
        {
            ConsoleUi.Muted($"#{r.Id}"),
            ConsoleUi.Bold(ConsoleUi.White(r.Project)),
            ConsoleUi.Accent(r.Action),
            status,
            ConsoleUi.Muted(ConsoleUi.Truncate(r.GitSha, 8)),
            ConsoleUi.Cyan(ConsoleUi.Truncate(r.KaggleRef, 28)),
            ConsoleUi.Muted($"{r.DurationSec:F1}s")
        };
    }).ToList();

    ConsoleUi.PrintTable(new[] { "ID", "PROJECT", "ACTION", "STATUS", "SHA", "KAGGLE REF", "TIME" }, rows);
    Console.WriteLine();
    return Task.FromResult(0);
}

static int RunCommandsCatalog(DevCtlConfig cfg, DevCtlDb db, string[] rest)
{
    var q = string.Join(" ", rest).Trim();
    var registry = new CommandRegistry();
    BuiltInCommands.RegisterAll(registry, cfg, new GswService(db), db, new CommandHostHooks(
        GetProjects: () => Array.Empty<ProjectInfo>(),
        RefreshWorkspaceAsync: () => Task.CompletedTask,
        Navigate: _ => { },
        OpenProject: _ => { },
        OpenNewProjectWizard: () => { },
        SetTrust: (_, _) => { },
        TogglePin: _ => { },
        ToggleArchive: _ => { },
        CancelAllOperations: () => 0,
        ClearCompletedOperations: () => 0));

    var usage = db.GetCommandUsageStats();
    var matches = registry.Search(q, activeProject: new ProjectInfo("ctx", cfg.DevRoot, "systems", ProjectStack.DotNet, new GitRepoStatus(true), new ProjectGovernance(true, true, true, false, false, true), Array.Empty<AntigravityConversation>(), null), "Dashboard", usage, maxResults: 50);

    ConsoleUi.Banner("Universal Command Registry", $"{matches.Count} command(s)" + (string.IsNullOrEmpty(q) ? "" : $" matching '{q}'"));
    var rows = matches.Select(m =>
    {
        var d = m.Descriptor;
        var risk = d.Risk switch
        {
            CommandRiskLevel.Destructive => ConsoleUi.Red("DESTRUCTIVE"),
            CommandRiskLevel.Mutating => ConsoleUi.Yellow("WRITE"),
            _ => ConsoleUi.Muted("READ")
        };
        var scope = d.RequiresProjectContext ? ConsoleUi.Cyan("Vector") : ConsoleUi.Muted("Global");
        return new[]
        {
            ConsoleUi.Accent(d.Id),
            scope,
            risk,
            ConsoleUi.White(d.DisplayName),
            ConsoleUi.Muted(ConsoleUi.Truncate(d.Description, 46))
        };
    }).ToList();

    ConsoleUi.PrintTable(new[] { "COMMAND ID", "SCOPE", "RISK", "NAME", "DESCRIPTION" }, rows);
    Console.WriteLine();
    return 0;
}

static async Task<int> RunMorningSyncAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db)
{
    var scanner = new WorkspaceScanner(cfg, store, db);
    var (projects, _) = await scanner.ScanAsync();
    var registry = new CommandRegistry();
    var executor = new OperationExecutor(registry, db)
    {
        // CLI explicit `devctl sync` invocation serves as user consent for read-only remote fetch
        PermissionPrompter = _ => PermissionPromptOutcome.AllowOnce
    };
    BuiltInCommands.RegisterAll(registry, cfg, new GswService(db), db, new CommandHostHooks(
        GetProjects: () => projects,
        RefreshWorkspaceAsync: () => Task.CompletedTask,
        Navigate: _ => { },
        OpenProject: _ => { },
        OpenNewProjectWizard: () => { },
        SetTrust: (_, _) => { },
        TogglePin: _ => { },
        ToggleArchive: _ => { },
        CancelAllOperations: () => executor.CancelAllRunning(),
        ClearCompletedOperations: () => executor.ClearCompleted()));

    ConsoleUi.Banner("Morning Sync (git.fetch-all)", $"{projects.Count(p => !p.IsArchived && p.Git.IsGitRepo)} active Git repos");
    var (_, res) = await executor.ExecuteAsync("git.fetch-all", new CommandExecutionContext
    {
        EmitLine = line => Console.WriteLine("  " + line)
    }, promptOnMutating: false);

    Console.WriteLine();
    Console.WriteLine(res.Ok
        ? $"  {ConsoleUi.Green("✓ " + res.Summary)} {ConsoleUi.Muted($"({res.DurationSec:F2}s · logged to devctl.db)")}\n"
        : $"  {ConsoleUi.Red("✕ " + res.Summary)} {ConsoleUi.Muted($"({res.DurationSec:F2}s · logged to devctl.db)")}\n");
    return res.Ok ? 0 : 1;
}

static async Task<int> RunRoadmapAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db, string[] rest)
{
    if (rest.Length == 0)
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent("devctl roadmap <project>")}");
        return 1;
    }
    var match = await FindProjectAsync(cfg, store, db, rest[0]);
    if (match is null) return 1;

    var svc = new RoadmapFileService();
    var doc = svc.Load(match.FullPath);
    if (doc is null)
    {
        Console.WriteLine($"  {ConsoleUi.Yellow("No ProjectStage.md or ROADMAP.md found")} in {match.Name}. Open Vector → Roadmap tab to create one.\n");
        return 0;
    }

    ConsoleUi.Banner($"{match.Name} · {doc.FileName}", $"{doc.CompletedSteps}/{doc.TotalSteps} milestones ({doc.ProgressPercent:F0}%)");
    var rows = doc.Stages.Select((s, i) =>
    {
        var st = s.Status switch
        {
            RoadmapStageStatus.Done => ConsoleUi.Green("DONE"),
            RoadmapStageStatus.Active => ConsoleUi.Cyan("ACTIVE"),
            _ => ConsoleUi.Muted("UPCOMING")
        };
        return new[]
        {
            ConsoleUi.Muted($"Stage {i + 1}"),
            st,
            ConsoleUi.White(s.Title),
            ConsoleUi.Accent($"{s.DoneCount}/{s.TotalCount}")
        };
    }).ToList();
    ConsoleUi.PrintTable(new[] { "STAGE", "STATUS", "TITLE", "STEPS" }, rows);
    Console.WriteLine();
    return 0;
}

static async Task<int> RunTasksAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db, string[] rest)
{
    if (rest.Length == 0)
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent("devctl tasks <project> [add \"<title>\" [--group G]]")}");
        return 1;
    }
    var match = await FindProjectAsync(cfg, store, db, rest[0]);
    if (match is null) return 1;

    if (rest.Length >= 3 && rest[1].Equals("add", StringComparison.OrdinalIgnoreCase))
    {
        string group = "General";
        var parts = new List<string>();
        for (int i = 2; i < rest.Length; i++)
        {
            if (rest[i] is "--group" or "-g" && i + 1 < rest.Length) group = rest[++i];
            else parts.Add(rest[i]);
        }
        var title = string.Join(" ", parts).Trim();
        if (string.IsNullOrWhiteSpace(title)) return 1;
        var added = db.AddProjectTask(match.FullPath, title, group);
        Console.WriteLine($"  {ConsoleUi.Green("✓")} Added task [{ConsoleUi.Cyan(added.GroupName)}]: {ConsoleUi.Bold(added.Title)}\n");
        return 0;
    }

    var tasks = db.GetProjectTasks(match.FullPath);
    ConsoleUi.Banner($"{match.Name} · Project Tasks", $"{tasks.Count(t => !t.IsCompleted)} active · {tasks.Count(t => t.IsCompleted)} completed");
    if (tasks.Count == 0)
    {
        Console.WriteLine($"  {ConsoleUi.Muted("No tasks recorded yet.")} Add one via `devctl tasks {match.Name} add \"...\"`.\n");
        return 0;
    }
    var rows = tasks.Select(t => new[]
    {
        t.IsCompleted ? ConsoleUi.Green("[x]") : ConsoleUi.Yellow("[ ]"),
        ConsoleUi.Cyan(t.GroupName),
        t.IsCompleted ? ConsoleUi.Muted(t.Title) : ConsoleUi.White(t.Title)
    }).ToList();
    ConsoleUi.PrintTable(new[] { "DONE", "GROUP", "TASK" }, rows);
    Console.WriteLine();
    return 0;
}

static int RunAudit(DevCtlDb db, string[] rest)
{
    int limit = 20;
    string? search = null;
    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--limit" or "-n" && i + 1 < rest.Length) int.TryParse(rest[++i], out limit);
        else if (rest[i] is "--search" or "-q" && i + 1 < rest.Length) search = rest[++i];
    }

    var entries = db.ReadAuditLog(limit, search);
    ConsoleUi.Banner("Operational Audit Log", $"{entries.Count} record(s) · {db.DbPath}");
    if (entries.Count == 0)
    {
        Console.WriteLine($"  {ConsoleUi.Muted("No audited operations recorded yet.")}\n");
        return 0;
    }

    var rows = entries.Select(e =>
    {
        var outStyled = (e.Outcome.Equals("Success", StringComparison.OrdinalIgnoreCase) ||
                         e.Outcome.Equals("Succeeded", StringComparison.OrdinalIgnoreCase))
            ? ConsoleUi.Green("✓ " + e.Outcome)
            : ConsoleUi.Red("✕ " + e.Outcome);
        var riskStyled = e.RiskLevel switch
        {
            "Destructive" => ConsoleUi.Red(e.RiskLevel),
            "Mutating" => ConsoleUi.Yellow(e.RiskLevel),
            _ => ConsoleUi.Muted(e.RiskLevel)
        };
        return new[]
        {
            ConsoleUi.Muted(ConsoleUi.RelativeTime(e.TimestampUtc)),
            ConsoleUi.Secondary(e.CommandId),
            ConsoleUi.White(e.Target),
            riskStyled,
            outStyled,
            ConsoleUi.Muted($"{e.DurationSec:F1}s"),
            ConsoleUi.Muted(ConsoleUi.Truncate(e.SummaryRedacted, 42))
        };
    }).ToList();

    ConsoleUi.PrintTable(new[] { "WHEN", "COMMAND", "TARGET", "RISK", "OUTCOME", "DUR", "SUMMARY" }, rows);
    Console.WriteLine();
    return 0;
}

static async Task<int> RunOpenAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db, string[] rest)
{
    string? query = null;
    string ide = "agy";
    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--ide" or "-i" && i + 1 < rest.Length) ide = rest[++i].ToLowerInvariant();
        else if (!rest[i].StartsWith('-')) query = rest[i];
    }
    if (string.IsNullOrWhiteSpace(query))
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent("devctl open <project> [--ide agy|code|wt|bash|lazygit|explorer|github]")}");
        return 1;
    }

    var match = await FindProjectAsync(cfg, store, db, query);
    if (match is null) return 1;

    var (ok, msg) = ide switch
    {
        "code" or "vscode" => AppLauncher.OpenInVsCode(match.FullPath),
        "wt" or "pwsh" or "term" => AppLauncher.OpenInTerminal(match.FullPath, gitBash: false),
        "bash" or "gitbash" => AppLauncher.OpenInTerminal(match.FullPath, gitBash: true),
        "lazygit" or "lg" => AppLauncher.OpenLazyGit(match.FullPath),
        "explorer" or "dir" => AppLauncher.OpenInExplorer(match.FullPath),
        "github" or "gh" or "web" => AppLauncher.OpenUrl(match.Git.WebRemoteUrl),
        _ => AppLauncher.OpenInAntigravity(match.FullPath, match.Conversations.FirstOrDefault()?.ConversationId, match.Name)
    };
    if (ok) store.RecordOpen(match.Name);
    Console.WriteLine(ok
        ? $"  {ConsoleUi.Green("✓")} Opened {ConsoleUi.Bold(match.Name)} {ConsoleUi.Muted("(" + match.FullPath + ")")} → {msg}"
        : $"  {ConsoleUi.Red("✕")} {msg}");
    return ok ? 0 : 1;
}

static async Task<int> RunActionAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db, string[] rest)
{
    if (rest.Length < 2)
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent("devctl run <project> <test|lint|ruff-fix|prek|fetch|status>")}");
        return 1;
    }

    var match = await FindProjectAsync(cfg, store, db, rest[0]);
    if (match is null) return 1;

    var action = rest[1];
    var spec = ProjectCommandRunner.ResolveSpec(match, action);
    var decision = TrustPolicy.Evaluate(spec.RiskLevel, spec.ExecutesProjectCode, match.TrustState);
    if (decision == GuardrailDecision.Deny)
    {
        Console.WriteLine($"  {ConsoleUi.Red("✕ Guardrail denied:")} action '{action}' is not permitted on '{match.Name}'.\n");
        return 2;
    }
    if (decision == GuardrailDecision.RequireTrustAndConfirm)
    {
        Console.WriteLine($"  {ConsoleUi.Yellow("⚠ Guardrail blocked:")} '{match.Name}' is currently {ConsoleUi.Bold("Untrusted")} and `{action}` executes repository code/hooks.");
        Console.WriteLine($"  Run {ConsoleUi.Accent($"devctl trust \"{match.Name}\"")} first to approve this repository.\n");
        return 2;
    }

    ConsoleUi.Banner($"Running '{action}' on {match.Name}", match.FullPath);
    var res = await ProjectCommandRunner.RunActionAsync(match, action, auditDb: db);
    Console.WriteLine($"  {ConsoleUi.Muted("$ " + res.CommandLine)}\n");
    Console.WriteLine(res.Output);
    Console.WriteLine();
    Console.WriteLine(res.Ok
        ? $"  {ConsoleUi.Green("✓ Passed")} {ConsoleUi.Muted($"in {res.DurationSec:F2}s (logged to audit_log)")}\n"
        : $"  {ConsoleUi.Red("✕ Failed")} {ConsoleUi.Muted($"in {res.DurationSec:F2}s (logged to audit_log)")}\n");
    if (!res.Ok && !action.Equals("ruff-fix", StringComparison.OrdinalIgnoreCase))
    {
        var ruff = RuffDiagnosticsHelper.Analyze(res.Output);
        if (ruff.CanSafeAutoFix)
            Console.WriteLine($"  {ConsoleUi.Yellow("⚡ Tip:")} Ruff can safely auto-fix {ruff.SafeFixableCount} issue(s) -> run: {ConsoleUi.Accent($"devctl run \"{match.Name}\" ruff-fix")}\n");
    }
    return res.Ok ? 0 : 1;
}

static async Task<int> RunTrustAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db, string[] rest, ProjectTrustState state)
{
    if (rest.Length == 0)
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent($"devctl {(state == ProjectTrustState.Trusted ? "trust" : "untrust")} <project>")}");
        return 1;
    }
    var match = await FindProjectAsync(cfg, store, db, rest[0]);
    if (match is null) return 1;

    db.SetTrustState(match.Name, match.FullPath, state);
    db.LogAudit(
        commandId: state == ProjectTrustState.Trusted ? "security.trust" : "security.untrust",
        category: "Security",
        target: match.Name,
        risk: CommandRiskLevel.Mutating,
        argsRaw: $"trust={state}",
        outcome: "Success",
        exitCode: 0,
        durationSec: 0,
        summaryRaw: $"Set repository trust state to {state}");
    Console.WriteLine($"  {ConsoleUi.Green("✓")} Repository {ConsoleUi.Bold(match.Name)} is now {ConsoleUi.Accent(state.ToString())}");
    return 0;
}

static async Task<int> RunToggleStateAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db, string[] rest, bool isPin, bool value)
{
    if (rest.Length == 0)
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent($"devctl {(isPin ? (value ? "pin" : "unpin") : (value ? "ignore" : "unignore"))} <project>")}");
        return 1;
    }

    var match = await FindProjectAsync(cfg, store, db, rest[0]);
    var targetName = match?.Name ?? rest[0];

    if (isPin)
    {
        store.SetPin(targetName, value);
        Console.WriteLine($"  {ConsoleUi.Green("✓")} {(value ? "Pinned ★" : "Unpinned")} {ConsoleUi.Bold(targetName)}");
    }
    else
    {
        store.SetArchive(targetName, value);
        Console.WriteLine($"  {ConsoleUi.Green("✓")} {(value ? "Archived / ignored" : "Restored to active view")} {ConsoleUi.Bold(targetName)}");
    }
    return 0;
}

static async Task<int> RunNewAsync(DevCtlConfig cfg, DevCtlDb db, string[] rest)
{
    string? name = null;
    string stack = "python-ml";
    string scope = "personal";
    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--stack" or "-s" && i + 1 < rest.Length) stack = rest[++i];
        else if (rest[i] is "--scope" && i + 1 < rest.Length) scope = rest[++i];
        else if (!rest[i].StartsWith('-')) name = rest[i];
    }
    if (string.IsNullOrWhiteSpace(name))
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent("devctl new <name> [--stack python-ml|dotnet|web] [--scope personal|academic]")}");
        return 1;
    }
    var scaffolder = new ProjectScaffolder();
    var (ok, _, msg) = await scaffolder.CreateProjectAsync(cfg.DevRoot, name, stack, scope, auditDb: db);
    Console.WriteLine(ok ? $"  {ConsoleUi.Green("✓")} {msg}" : $"  {ConsoleUi.Red("✕")} {msg}");
    return ok ? 0 : 1;
}

static async Task<int> RunCloneAsync(DevCtlConfig cfg, DevCtlDb db, string[] rest)
{
    string? url = null;
    string? scope = null;
    string stack = "dotnet";
    string? name = null;
    string? branch = null;

    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--scope" && i + 1 < rest.Length) scope = rest[++i];
        else if (rest[i] is "--stack" or "-s" && i + 1 < rest.Length) stack = rest[++i];
        else if (rest[i] is "--name" or "-n" && i + 1 < rest.Length) name = rest[++i];
        else if (rest[i] is "--branch" or "-b" && i + 1 < rest.Length) branch = rest[++i];
        else if (!rest[i].StartsWith('-')) url = rest[i];
    }

    if (string.IsNullOrWhiteSpace(url))
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent("devctl clone <https-or-ssh-git-url> [--scope personal|academic] [--stack python-ml|dotnet|web] [--name <dir>] [--branch <br>]")}");
        return 1;
    }

    var effectiveScope = string.IsNullOrWhiteSpace(scope) ? GitActionService.InferScopeFromUrl(url) : scope;
    ConsoleUi.Banner("Clone Remote Repository", $"scope={effectiveScope} · Untrusted by default");
    var actions = new GitActionService();
    var (ok, targetPath, msg, _) = await actions.CloneAsync(
        cfg.DevRoot,
        url,
        effectiveScope,
        stack,
        customFolderName: name,
        branch: branch,
        db: db,
        onLine: line => Console.WriteLine("  " + line));

    db.LogAudit(
        commandId: "git.clone",
        category: "Git",
        target: name ?? GitActionService.ExtractRepoNameFromUrl(url) ?? "clone",
        risk: CommandRiskLevel.Mutating,
        argsRaw: $"url={url} scope={effectiveScope}",
        outcome: ok ? "Success" : "Failed",
        exitCode: ok ? 0 : 1,
        durationSec: 0,
        summaryRaw: msg);

    Console.WriteLine(ok
        ? $"\n  {ConsoleUi.Green("✓")} {msg}\n  {ConsoleUi.Muted("Path: " + targetPath)}\n"
        : $"\n  {ConsoleUi.Red("✕")} {msg}\n");
    return ok ? 0 : 1;
}

static async Task<int> RunEnvsAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db)
{
    var scanner = new WorkspaceScanner(cfg, store, db);
    var (projects, _) = await scanner.ScanAsync();
    var svc = new PythonEnvService();
    var envs = svc.DiscoverEnvironments(cfg.DevRoot, projects);

    ConsoleUi.Banner("Meridian Python Environments", $"{envs.Count} environment(s) · direct .dist-info scan");
    if (envs.Count == 0)
    {
        Console.WriteLine($"  {ConsoleUi.Muted("No uv or .venv environments found.")}\n");
        return 0;
    }

    var rows = envs.Select(e => new[]
    {
        ConsoleUi.Bold(ConsoleUi.White(e.DisplayName)),
        ConsoleUi.Cyan($"Py {e.PythonVersion}"),
        ConsoleUi.Accent(e.PackageCount.ToString()),
        ConsoleUi.Muted($"{e.ScanMs:F0} ms"),
        ConsoleUi.Muted(e.BoundProjects.Count > 0 ? string.Join(", ", e.BoundProjects.Take(4)) : e.Kind)
    }).ToList();

    ConsoleUi.PrintTable(new[] { "ENVIRONMENT", "PYTHON", "PKGS", "SCAN", "BOUND REPOS / KIND" }, rows, new[] { false, false, true, true, false });
    Console.WriteLine();
    return 0;
}

static async Task<int> RunKaggleAsync(string[] rest)
{
    var svc = new KaggleConnectorService();
    if (rest.Length >= 2 && rest[0].Equals("status", StringComparison.OrdinalIgnoreCase))
    {
        var (st, detail) = await svc.GetKernelStatusAsync(rest[1]);
        var color = st == "COMPLETE" ? ConsoleUi.Green(st) : st == "RUNNING" ? ConsoleUi.Cyan(st) : ConsoleUi.Yellow(st);
        Console.WriteLine($"\n  {ConsoleUi.Bold(rest[1])}  →  {color}\n  {ConsoleUi.Muted(detail)}\n");
        return st is "INVALID" or "UNAVAILABLE" or "ERROR" ? 1 : 0;
    }

    var kernels = await svc.ListMyKernelsAsync(limit: 12, probeTopStatuses: true);
    ConsoleUi.Banner("Kaggle Live Bridge", $"{kernels.Count} recent notebook(s) · official kaggle CLI");
    if (kernels.Count == 0)
    {
        Console.WriteLine($"  {ConsoleUi.Muted("No kernels returned (verify `kaggle` CLI authentication).")}\n");
        return 0;
    }

    var rows = kernels.Select(k =>
    {
        var st = k.Status switch
        {
            "COMPLETE" => ConsoleUi.Green("✓ COMPLETE"),
            "RUNNING" => ConsoleUi.Cyan("● RUNNING"),
            "QUEUED" => ConsoleUi.Yellow("◷ QUEUED"),
            "ERROR" => ConsoleUi.Red("✕ ERROR"),
            _ => ConsoleUi.Muted("—")
        };
        var ran = k.LastRunTime.Length >= 16 ? k.LastRunTime[..16].Replace("T", " ") : k.LastRunTime;
        return new[] { ConsoleUi.White(k.Title), ConsoleUi.Accent(k.Ref), ConsoleUi.Muted(ran), st };
    }).ToList();

    ConsoleUi.PrintTable(new[] { "TITLE", "SLUG", "LAST RUN", "STATUS" }, rows);
    Console.WriteLine($"  {ConsoleUi.Muted("Tip: Stream live logs via `mlbridge logs -f <slug>` or open Meridian → 03 Kaggle Live.")}\n");
    return 0;
}

static async Task<ProjectInfo?> FindProjectAsync(DevCtlConfig cfg, DevCtlStateStore store, DevCtlDb db, string query)
{
    var scanner = new WorkspaceScanner(cfg, store, db);
    var (projects, _) = await scanner.ScanAsync();
    var match = projects.FirstOrDefault(p => p.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
             ?? projects.FirstOrDefault(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
    if (match is null)
        Console.WriteLine($"  {ConsoleUi.Red("✕")} No project matching '{query}' under {cfg.DevRoot}");
    return match;
}
