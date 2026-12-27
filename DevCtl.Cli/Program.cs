using System.Diagnostics;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;

var config = DevCtlConfig.CreateDefault();
var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "ui";

switch (cmd)
{
    case "help" or "-h" or "--help":
        PrintHelp();
        return 0;

    case "ui" or "gui" or "dashboard":
        return LaunchUi();

    case "list" or "ls":
        return await RunListAsync(config, args.Skip(1).ToArray());

    case "doctor" or "health":
        return await RunDoctorAsync(config);

    case "convs" or "conversations" or "ag":
        return await RunConvsAsync(config, args.Skip(1).ToArray());

    case "open":
        return await RunOpenAsync(config, args.Skip(1).ToArray());

    case "new":
        return await RunNewAsync(config, args.Skip(1).ToArray());

    default:
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"Unknown command: {cmd}");
        Console.ResetColor();
        PrintHelp();
        return 1;
}

static void PrintHelp()
{
    Console.ForegroundColor = ConsoleColor.DarkYellow;
    Console.WriteLine("devctl — Project Manager, Environment Doctor & Antigravity Hub");
    Console.ResetColor();
    Console.WriteLine("""

    Usage:
      devctl [ui]                                   Launch the native WPF Dashboard UI
      devctl list [--stack ml|dotnet|web] [--dirty] List auto-discovered projects in C:\Users\Hp\dev
      devctl doctor                                 Run full system, PATH, Python, Vault & Git health checks
      devctl convs [project] [--limit N]            List Antigravity conversations (all or per project)
      devctl open <project> [--ide agy|code|wt|bash|explorer]
                                                    Fuzzy-match project and open it directly
      devctl new <name> [--stack python-ml|dotnet|web] [--scope personal|academic]
                                                    Scaffold a clean canonical repo with AGENTS.md + prek
      devctl help                                   Show this help message
    """);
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
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("DevCtl.UI.exe not found. Build the solution first: dotnet build -c Release");
        Console.ResetColor();
        return 1;
    }

    Process.Start(new ProcessStartInfo { FileName = uiExe, UseShellExecute = true });
    Console.WriteLine($"Launched DevCtl Dashboard ({uiExe})");
    return 0;
}

static async Task<int> RunListAsync(DevCtlConfig cfg, string[] rest)
{
    string? stackFilter = null;
    bool dirtyOnly = false;
    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--stack" or "-s" && i + 1 < rest.Length) stackFilter = rest[++i];
        else if (rest[i] is "--dirty" or "-d") dirtyOnly = true;
    }

    var scanner = new WorkspaceScanner(cfg);
    var (projects, _) = await scanner.ScanAsync();

    var filtered = projects.Where(p =>
        (!dirtyOnly || p.Git.DirtyCount > 0) &&
        (string.IsNullOrEmpty(stackFilter) ||
         p.StackLabel.Contains(stackFilter, StringComparison.OrdinalIgnoreCase) ||
         p.Stack.ToString().Contains(stackFilter, StringComparison.OrdinalIgnoreCase))
    ).ToList();

    Console.WriteLine($"{"PROJECT",-24} {"STACK",-12} {"BRANCH",-10} {"DIRTY",-6} {"ID",-9} {"AG",-4} {"FLAGS",-14} PATH");
    Console.WriteLine(new string('-', 108));
    foreach (var p in filtered)
    {
        var branch = p.Git.IsGitRepo ? p.Git.Branch : "(no git)";
        var dirty = p.Git.IsGitRepo ? (p.Git.DirtyCount > 0 ? $"{p.Git.DirtyCount}*" : "clean") : "-";
        var id = p.Git.IdentityStatus switch
        {
            GitIdentityStatus.PersonalOk => "personal",
            GitIdentityStatus.AcademicOk => "academic",
            GitIdentityStatus.Mismatch => "MISMATCH!",
            GitIdentityStatus.NotGit => "-",
            _ => "other"
        };
        var flags = $"{(p.Governance.HasAgentsMd ? "A" : ".")}{(p.Governance.HasPreCommit ? "P" : ".")}{(p.Governance.HasMlBridgeToml ? "M" : ".")}{(p.Governance.HasTests ? "T" : ".")}";

        if (p.Git.IdentityStatus == GitIdentityStatus.Mismatch) Console.ForegroundColor = ConsoleColor.Red;
        else if (p.Git.DirtyCount > 0) Console.ForegroundColor = ConsoleColor.Yellow;

        Console.WriteLine($"{p.Name,-24} {p.StackLabel,-12} {branch,-10} {dirty,-6} {id,-9} {p.ConversationCount,-4} {flags,-14} {p.FullPath}");
        Console.ResetColor();
    }
    Console.WriteLine($"\nTotal: {filtered.Count} project(s)  [Flags: A=AGENTS.md, P=prek, M=mlbridge, T=tests]");
    return 0;
}

static async Task<int> RunDoctorAsync(DevCtlConfig cfg)
{
    var scanner = new WorkspaceScanner(cfg);
    var (projects, _) = await scanner.ScanAsync();
    var healthSvc = new SystemHealthService(cfg);
    var snap = await healthSvc.CaptureAsync(projects);

    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"=== VICTUS Environment Doctor ({snap.CapturedAtLocal:yyyy-MM-dd HH:mm:ss}) ===");
    Console.ResetColor();
    Console.WriteLine($"RAM: {snap.RamUsedGb:F2}/{snap.RamTotalGb:F2} GB ({snap.RamUsedPercent:F1}%) | Commit: {snap.CommitUsedGb:F2}/{snap.CommitTotalGb:F2} GB ({snap.CommitUsedPercent:F1}%)");
    if (snap.Gpu.Available)
        Console.WriteLine($"GPU: {snap.Gpu.Name} | VRAM: {snap.Gpu.MemoryUsedMb}/{snap.Gpu.MemoryTotalMb} MiB | Temp: {snap.Gpu.TemperatureC}°C | Util: {snap.Gpu.UtilizationPercent}%");
    Console.WriteLine();

    foreach (var c in snap.Checks)
    {
        var (tag, color) = c.Severity switch
        {
            DoctorSeverity.Pass => ("[PASS]", ConsoleColor.Green),
            DoctorSeverity.Warn => ("[WARN]", ConsoleColor.Yellow),
            _ => ("[FAIL]", ConsoleColor.Red)
        };
        Console.ForegroundColor = color;
        Console.Write($"{tag} ");
        Console.ResetColor();
        Console.WriteLine($"{c.Category,-12} {c.Name,-24} {c.Summary}");
        if (c.Severity != DoctorSeverity.Pass && !string.IsNullOrWhiteSpace(c.Detail))
            Console.WriteLine($"       -> {c.Detail}");
    }

    Console.WriteLine($"\nSummary: {snap.PassCount} pass, {snap.WarnCount} warn, {snap.FailCount} fail");
    return snap.FailCount > 0 ? 1 : 0;
}

static async Task<int> RunConvsAsync(DevCtlConfig cfg, string[] rest)
{
    string? projFilter = null;
    int limit = 15;
    for (int i = 0; i < rest.Length; i++)
    {
        if (rest[i] is "--limit" or "-n" && i + 1 < rest.Length) int.TryParse(rest[++i], out limit);
        else if (!rest[i].StartsWith('-')) projFilter = rest[i];
    }

    var scanner = new WorkspaceScanner(cfg);
    var (projects, allConvs) = await scanner.ScanAsync();

    IReadOnlyList<AntigravityConversation> list;
    if (!string.IsNullOrWhiteSpace(projFilter))
    {
        var proj = projects.FirstOrDefault(p => p.Name.Contains(projFilter, StringComparison.OrdinalIgnoreCase));
        list = proj is not null
            ? proj.Conversations
            : allConvs.Where(c => c.Title.Contains(projFilter, StringComparison.OrdinalIgnoreCase) ||
                                  c.NormalizedWorkspacePath.Contains(projFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        Console.WriteLine($"Antigravity Conversations matching '{projFilter}': {list.Count}");
    }
    else
    {
        list = allConvs;
        Console.WriteLine($"Recent Antigravity Conversations (total top-level: {list.Count}):");
    }

    Console.WriteLine($"{"MODIFIED",-17} {"STEPS",-6} {"ID",-10} {"WORKSPACE",-22} TITLE");
    Console.WriteLine(new string('-', 105));
    foreach (var c in list.Take(limit))
    {
        var wsName = string.IsNullOrEmpty(c.NormalizedWorkspacePath)
            ? "(global)"
            : Path.GetFileName(c.NormalizedWorkspacePath);
        var shortId = c.ConversationId.Length >= 8 ? c.ConversationId[..8] : c.ConversationId;
        var title = c.Title.Length > 48 ? c.Title[..48] + "..." : c.Title;
        Console.WriteLine($"{c.LastModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {c.StepCount,-6} {shortId,-10} {wsName,-22} {title}");
    }
    return 0;
}

static async Task<int> RunOpenAsync(DevCtlConfig cfg, string[] rest)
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
        Console.WriteLine("Usage: devctl open <project-name> [--ide agy|code|wt|bash|explorer]");
        return 1;
    }

    var scanner = new WorkspaceScanner(cfg);
    var (projects, _) = await scanner.ScanAsync();
    var match = projects.FirstOrDefault(p => p.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
             ?? projects.FirstOrDefault(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase));

    if (match is null)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"No project matching '{query}' under {cfg.DevRoot}");
        Console.ResetColor();
        return 1;
    }

    var (ok, msg) = ide switch
    {
        "code" or "vscode" => AppLauncher.OpenInVsCode(match.FullPath),
        "wt" or "pwsh" or "term" => AppLauncher.OpenInTerminal(match.FullPath, gitBash: false),
        "bash" or "gitbash" => AppLauncher.OpenInTerminal(match.FullPath, gitBash: true),
        "explorer" or "dir" => AppLauncher.OpenInExplorer(match.FullPath),
        _ => AppLauncher.OpenInAntigravity(match.FullPath)
    };
    Console.WriteLine(ok ? $"Opened {match.Name} ({match.FullPath}) -> {msg}" : $"Error: {msg}");
    return ok ? 0 : 1;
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
        Console.WriteLine("Usage: devctl new <name> [--stack python-ml|dotnet|web] [--scope personal|academic]");
        return 1;
    }
    var scaffolder = new ProjectScaffolder();
    var (ok, path, msg) = await scaffolder.CreateProjectAsync(cfg.DevRoot, name, stack, scope);
    Console.ForegroundColor = ok ? ConsoleColor.Green : ConsoleColor.Red;
    Console.WriteLine(msg);
    Console.ResetColor();
    return ok ? 0 : 1;
}
