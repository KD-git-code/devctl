using System.Diagnostics;
using DevCtl.Cli;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;

ConsoleUi.Init();
var config = DevCtlConfig.CreateDefault();
var stateStore = new DevCtlStateStore();
var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "ui";

return cmd switch
{
    "help" or "-h" or "--help" => PrintHelp(),
    "ui" or "gui" or "dashboard" => LaunchUi(),
    "list" or "ls" => await RunListAsync(config, stateStore, args.Skip(1).ToArray()),
    "doctor" or "health" => await RunDoctorAsync(config, stateStore),
    "convs" or "conversations" or "ag" => await RunConvsAsync(config, stateStore, args.Skip(1).ToArray()),
    "runs" or "ml" => await RunMlRunsAsync(config, args.Skip(1).ToArray()),
    "open" => await RunOpenAsync(config, stateStore, args.Skip(1).ToArray()),
    "run" or "exec" => await RunActionAsync(config, stateStore, args.Skip(1).ToArray()),
    "pin" => await RunToggleStateAsync(config, stateStore, args.Skip(1).ToArray(), isPin: true, value: true),
    "unpin" => await RunToggleStateAsync(config, stateStore, args.Skip(1).ToArray(), isPin: true, value: false),
    "ignore" or "archive" => await RunToggleStateAsync(config, stateStore, args.Skip(1).ToArray(), isPin: false, value: true),
    "unignore" or "unarchive" => await RunToggleStateAsync(config, stateStore, args.Skip(1).ToArray(), isPin: false, value: false),
    "new" => await RunNewAsync(config, args.Skip(1).ToArray()),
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
    ConsoleUi.Banner("Project Hub, Environment Doctor & Antigravity Control Center", "v0.2.0");

    var rows = new List<string[]>
    {
        new[] { ConsoleUi.Accent("devctl [ui]"), "Launch the native .NET 8 WPF Dashboard UI" },
        new[] { ConsoleUi.Accent("devctl list [--stack S] [--dirty] [--pinned] [--all]"), "Show discovered repos in C:\\Users\\Hp\\dev" },
        new[] { ConsoleUi.Accent("devctl doctor"), "Run system telemetry, PATH, Python, Vault & Git checks" },
        new[] { ConsoleUi.Accent("devctl convs [project] [--limit N]"), "Browse Antigravity conversations (all or per project)" },
        new[] { ConsoleUi.Accent("devctl runs [project] [--limit N]"), "Inspect recent mlbridge Kaggle & local experiment runs" },
        new[] { ConsoleUi.Accent("devctl open <project> [--ide agy|code|wt|bash|lazygit|explorer|github]"), "Fuzzy-match a project and open it directly" },
        new[] { ConsoleUi.Accent("devctl run <project> <test|lint|prek|fetch|status>"), "Run verification or Git command inside a project" },
        new[] { ConsoleUi.Accent("devctl pin|unpin <project>"), "Star or unstar a favorite project in Hub & CLI" },
        new[] { ConsoleUi.Accent("devctl ignore|unignore <project>"), "Archive or restore a retired project from active views" },
        new[] { ConsoleUi.Accent("devctl new <name> [--stack python-ml|dotnet|web] [--scope personal|academic]"), "Scaffold a canonical repo with AGENTS.md + prek" }
    };

    ConsoleUi.PrintTable(new[] { "COMMAND", "DESCRIPTION" }, rows);
    Console.WriteLine($"  {ConsoleUi.Muted("Tip: Press Ctrl+K inside the DevCtl UI for instant fuzzy jump across all projects & chats.")}\n");
    return 0;
}

static int LaunchUi()
{
    var cliDir = AppContext.BaseDirectory;
    var candidates = new[]
    {
        Path.Combine(cliDir, "DevCtl.UI.exe"),
        Path.GetFullPath(Path.Combine(cliDir, "..", "..", "..", "..", "DevCtl.UI", "bin", "Release", "net8.0-windows", "DevCtl.UI.exe")),
        Path.GetFullPath(Path.Combine(cliDir, "..", "..", "..", "..", "DevCtl.UI", "bin", "Debug", "net8.0-windows", "DevCtl.UI.exe")),
    };

    var uiExe = candidates.FirstOrDefault(File.Exists);
    if (uiExe is null)
    {
        Console.WriteLine($"  {ConsoleUi.Red("✕ DevCtl.UI.exe not found.")} Run: {ConsoleUi.Accent("dotnet build DevCtl.sln -c Release")}");
        return 1;
    }

    Process.Start(new ProcessStartInfo { FileName = uiExe, UseShellExecute = true });
    Console.WriteLine($"  {ConsoleUi.Green("✓")} Launched {ConsoleUi.Bold("DevCtl Dashboard")} {ConsoleUi.Muted("(" + Path.GetFileName(uiExe) + ")")}");
    return 0;
}

static async Task<int> RunListAsync(DevCtlConfig cfg, DevCtlStateStore store, string[] rest)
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

    var scanner = new WorkspaceScanner(cfg, store);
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

    ConsoleUi.Banner("Workspace Projects", $"{filtered.Count} shown · {archivedTotal} archived");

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
            ProjectStack.PythonMl => ConsoleUi.Accent(p.StackLabel),
            ProjectStack.WebNode => ConsoleUi.Cyan(p.StackLabel),
            _ => ConsoleUi.Muted(p.StackLabel)
        };

        string gitCell;
        if (!p.Git.IsGitRepo)
        {
            gitCell = ConsoleUi.Muted("no git");
        }
        else
        {
            var dirtyStr = p.Git.DirtyCount > 0
                ? ConsoleUi.Yellow($" ●{p.Git.DirtyCount}")
                : ConsoleUi.Green(" ✓");
            var syncStr = (p.Git.Ahead > 0 ? ConsoleUi.Cyan($" ↑{p.Git.Ahead}") : "") +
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

        var agCell = p.ConversationCount > 0
            ? ConsoleUi.Accent(p.ConversationCount.ToString())
            : ConsoleUi.Muted("0");

        var flags =
            (p.Governance.HasAgentsMd ? ConsoleUi.Green("A") : ConsoleUi.Muted("·")) +
            (p.Governance.HasPreCommit ? ConsoleUi.Green("P") : ConsoleUi.Muted("·")) +
            (p.Governance.HasMlBridgeToml ? ConsoleUi.Cyan("M") : ConsoleUi.Muted("·")) +
            (p.Governance.HasTests ? ConsoleUi.Secondary("T") : ConsoleUi.Muted("·"));

        var relPath = Path.GetRelativePath(cfg.DevRoot, p.FullPath);

        rows.Add(new[]
        {
            prefix + nameStyled,
            stackStyled,
            gitCell,
            idCell,
            agCell,
            flags,
            ConsoleUi.Muted(ConsoleUi.Truncate(relPath, 38))
        });
    }

    ConsoleUi.PrintTable(
        new[] { "PROJECT", "STACK", "GIT", "IDENTITY", "AG", "GOV", "LOCATION" },
        rows,
        new[] { false, false, false, false, true, false, false });

    Console.WriteLine($"  {ConsoleUi.Muted("GOV: A=AGENTS.md  P=prek  M=mlbridge  T=tests   ·   Use --all to include archived repos.")}\n");
    return 0;
}

static async Task<int> RunDoctorAsync(DevCtlConfig cfg, DevCtlStateStore store)
{
    var scanner = new WorkspaceScanner(cfg, store);
    var (projects, _) = await scanner.ScanAsync();
    var healthSvc = new SystemHealthService(cfg);
    var snap = await healthSvc.CaptureAsync(projects);

    ConsoleUi.Banner("VICTUS Environment Doctor", snap.CapturedAtLocal.ToString("yyyy-MM-dd HH:mm:ss"));

    // Telemetry card
    Console.WriteLine($"  {ConsoleUi.Bold(ConsoleUi.Secondary("SYSTEM TELEMETRY"))}");
    Console.WriteLine($"  RAM       {ConsoleUi.Bar(snap.RamUsedPercent, 20, 75, 85)}  {ConsoleUi.Bold($"{snap.RamUsedGb:F2}/{snap.RamTotalGb:F2} GB")} {ConsoleUi.Muted($"({snap.RamUsedPercent:F1}% · Commit {snap.CommitUsedPercent:F1}%)")}");
    foreach (var d in snap.Drives)
    {
        Console.WriteLine($"  Drive {d.DriveLetter,-3} {ConsoleUi.Bar(d.UsedPercent, 20, 80, 90)}  {ConsoleUi.Bold($"{d.FreeGb:F1} GB free")} {ConsoleUi.Muted($"/ {d.TotalGb:F1} GB ({d.UsedPercent:F1}% used)")}");
    }
    if (snap.Gpu.Available)
    {
        Console.WriteLine($"  RTX 4050  {ConsoleUi.Bar(snap.Gpu.MemoryUsedPercent, 20, 75, 90)}  {ConsoleUi.Bold($"{snap.Gpu.MemoryUsedMb}/{snap.Gpu.MemoryTotalMb} MiB")} {ConsoleUi.Muted($"· {snap.Gpu.TemperatureC}°C · {snap.Gpu.UtilizationPercent}% util")}");
    }
    Console.WriteLine();

    var rows = new List<string[]>();
    foreach (var c in snap.Checks)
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
        rows.Add(new[] { badge, ConsoleUi.Muted(c.Category), ConsoleUi.Bold(c.Name), summary });
    }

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

static async Task<int> RunConvsAsync(DevCtlConfig cfg, DevCtlStateStore store, string[] rest)
{
    string? projFilter = null;
    int limit = 15;
    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--limit" or "-n" && i + 1 < rest.Length) int.TryParse(rest[++i], out limit);
        else if (!rest[i].StartsWith('-')) projFilter = rest[i];
    }

    var scanner = new WorkspaceScanner(cfg, store);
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

    ConsoleUi.PrintTable(
        new[] { "WHEN", "STEPS", "ID", "WORKSPACE", "TITLE" },
        rows,
        new[] { false, true, false, false, false });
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
        Console.WriteLine($"  {ConsoleUi.Muted("No runs logged in ~/.local/share/mlbridge/runs.db yet.")}");
        Console.WriteLine($"  {ConsoleUi.Muted("Tip: Run")} {ConsoleUi.Accent("mlbridge push")} {ConsoleUi.Muted("or")} {ConsoleUi.Accent("mlbridge pull <slug>")} {ConsoleUi.Muted("inside any ML repo.")}\n");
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

static async Task<int> RunOpenAsync(DevCtlConfig cfg, DevCtlStateStore store, string[] rest)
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

    var match = await FindProjectAsync(cfg, store, query);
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

static async Task<int> RunActionAsync(DevCtlConfig cfg, DevCtlStateStore store, string[] rest)
{
    if (rest.Length < 2)
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent("devctl run <project> <test|lint|prek|fetch|status>")}");
        return 1;
    }

    var match = await FindProjectAsync(cfg, store, rest[0]);
    if (match is null) return 1;

    var action = rest[1];
    ConsoleUi.Banner($"Running '{action}' on {match.Name}", match.FullPath);
    var res = await ProjectCommandRunner.RunActionAsync(match, action);
    Console.WriteLine($"  {ConsoleUi.Muted("$ " + res.CommandLine)}\n");
    Console.WriteLine(res.Output);
    Console.WriteLine();
    Console.WriteLine(res.Ok
        ? $"  {ConsoleUi.Green("✓ Passed")} {ConsoleUi.Muted($"in {res.DurationSec:F2}s")}\n"
        : $"  {ConsoleUi.Red("✕ Failed")} {ConsoleUi.Muted($"in {res.DurationSec:F2}s")}\n");
    return res.Ok ? 0 : 1;
}

static async Task<int> RunToggleStateAsync(DevCtlConfig cfg, DevCtlStateStore store, string[] rest, bool isPin, bool value)
{
    if (rest.Length == 0)
    {
        Console.WriteLine($"  Usage: {ConsoleUi.Accent($"devctl {(isPin ? (value ? "pin" : "unpin") : (value ? "ignore" : "unignore"))} <project>")}");
        return 1;
    }

    var match = await FindProjectAsync(cfg, store, rest[0]);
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

static async Task<int> RunNewAsync(DevCtlConfig cfg, string[] rest)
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
    var (ok, _, msg) = await scaffolder.CreateProjectAsync(cfg.DevRoot, name, stack, scope);
    Console.WriteLine(ok ? $"  {ConsoleUi.Green("✓")} {msg}" : $"  {ConsoleUi.Red("✕")} {msg}");
    return ok ? 0 : 1;
}

static async Task<ProjectInfo?> FindProjectAsync(DevCtlConfig cfg, DevCtlStateStore store, string query)
{
    var scanner = new WorkspaceScanner(cfg, store);
    var (projects, _) = await scanner.ScanAsync();
    var match = projects.FirstOrDefault(p => p.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
             ?? projects.FirstOrDefault(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
    if (match is null)
        Console.WriteLine($"  {ConsoleUi.Red("✕")} No project matching '{query}' under {cfg.DevRoot}");
    return match;
}
