using System.Diagnostics;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure;

/// <summary>
/// Hardened application/URI/editor launcher.
/// Eliminates cmd.exe /c and pwsh -Command string interpolation completely:
/// all executables receive ArgumentList parameters and strict PathGuard validation.
/// </summary>
public static class AppLauncher
{
    public static (bool Ok, string Message) OpenInAntigravity(
        string folderPath,
        string? latestConversationId = null,
        string? projectName = null)
    {
        if (!string.IsNullOrWhiteSpace(latestConversationId))
            return OpenConversation(folderPath, latestConversationId);

        return StartNewAntigravityChat(folderPath, projectName ?? Path.GetFileName(folderPath));
    }

    public static (bool Ok, string Message) StartNewAntigravityChat(string folderPath, string projectName)
    {
        var prompt = $"Work on project '{projectName}' located at {folderPath}. Check AGENTS.md first for project rules and setup.";
        var uri = $"antigravity://open?prompt={Uri.EscapeDataString(prompt)}";
        if (PathGuard.IsSafeAntigravityUri(uri))
        {
            var (ok, _) = LaunchProtocolUri(uri);
            if (ok) return (true, $"Started new Antigravity prompt for {projectName}");
        }

        var agyExe = GetAntigravityExe();
        if (File.Exists(agyExe))
            return LaunchExecutable(agyExe, new[] { folderPath });
        return (false, $"Antigravity not found at {agyExe}");
    }

    public static (bool Ok, string Message) OpenConversation(string? workspacePath, string conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            var uri = $"antigravity://conversation/{Uri.EscapeDataString(conversationId.Trim())}";
            if (PathGuard.IsSafeAntigravityUri(uri))
            {
                var (ok, _) = LaunchProtocolUri(uri);
                if (ok)
                    return (true, $"Routed antigravity://conversation/{conversationId[..Math.Min(8, conversationId.Length)]}");
            }
        }

        var agyExe = GetAntigravityExe();
        if (!File.Exists(agyExe))
            return (false, "Antigravity.exe not found.");

        return !string.IsNullOrWhiteSpace(workspacePath) && Directory.Exists(workspacePath)
            ? LaunchExecutable(agyExe, new[] { workspacePath })
            : LaunchExecutable(agyExe, Array.Empty<string>());
    }

    public static IReadOnlyList<string> ListConversationArtifacts(string brainDirPath)
    {
        if (string.IsNullOrWhiteSpace(brainDirPath) || !Directory.Exists(brainDirPath))
            return Array.Empty<string>();
        try
        {
            return Directory.EnumerateFiles(brainDirPath, "*.md", SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static (bool Ok, string Message) OpenInVsCode(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return (false, $"Directory not found: {folderPath}");

        var codeExe = FindVsCodeExe();
        if (codeExe is not null)
            return LaunchExecutable(codeExe, new[] { folderPath });
        return (false, "VS Code executable not found.");
    }

    public static (bool Ok, string Message) OpenInTerminal(string folderPath, bool gitBash = false)
    {
        if (!Directory.Exists(folderPath))
            return (false, $"Directory not found: {folderPath}");

        if (!OperatingSystem.IsWindows())
        {
            if (OperatingSystem.IsMacOS())
                return LaunchExecutable("open", new[] { "-a", "Terminal", folderPath }, folderPath);

            var envTerm = Environment.GetEnvironmentVariable("TERMINAL");
            var candidates = new[] { envTerm, "kitty", "alacritty", "wezterm", "ghostty", "konsole", "gnome-terminal", "xfce4-terminal", "x-terminal-emulator" };
            foreach (var term in candidates)
            {
                if (string.IsNullOrWhiteSpace(term)) continue;
                var exe = ProcessRunner.FindOnPath(term);
                if (exe is null) continue;
                var name = Path.GetFileName(exe).ToLowerInvariant();
                var args = name switch
                {
                    "kitty" => new[] { "--directory", folderPath },
                    "alacritty" => new[] { "--working-directory", folderPath },
                    "wezterm" => new[] { "start", "--cwd", folderPath },
                    "konsole" => new[] { "--workdir", folderPath },
                    "gnome-terminal" => new[] { $"--working-directory={folderPath}" },
                    _ => Array.Empty<string>()
                };
                return LaunchExecutable(exe, args, workingDirectory: folderPath);
            }
            return (false, "No supported Linux terminal emulator found on PATH.");
        }

        var wt = ProcessRunner.FindOnPath("wt");
        if (wt is not null)
        {
            if (gitBash)
            {
                var bash = @"C:\Program Files\Git\bin\bash.exe";
                return File.Exists(bash)
                    ? LaunchExecutable(wt, new[] { "-d", folderPath, bash, "-l", "-i" })
                    : LaunchExecutable(wt, new[] { "-p", "Git Bash", "-d", folderPath });
            }
            return LaunchExecutable(wt, new[] { "-d", folderPath, "pwsh.exe" });
        }

        if (gitBash)
        {
            var gitBashExe = @"C:\Program Files\Git\git-bash.exe";
            if (File.Exists(gitBashExe))
                return LaunchExecutable(gitBashExe, new[] { $"--cd={folderPath}" }, folderPath);
        }

        var pwsh = ProcessRunner.FindOnPath("pwsh") ?? "powershell.exe";
        return LaunchExecutable(pwsh, new[] { "-NoExit" }, workingDirectory: folderPath);
    }

    public static (bool Ok, string Message) OpenInExplorer(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
            return (false, $"Path does not exist: {path}");
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsLinux())
            return LaunchExecutable("xdg-open", new[] { Directory.Exists(full) ? full : (Path.GetDirectoryName(full) ?? full) });
        if (OperatingSystem.IsMacOS())
            return LaunchExecutable("open", new[] { full });
        return LaunchExecutable("explorer.exe", new[] { full });
    }

    public static (bool Ok, string Message) RevealInExplorer(string path, string? allowedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
            return (false, $"Path does not exist: {Path.GetFileName(path)}");

        var full = Path.GetFullPath(path);
        if (!string.IsNullOrWhiteSpace(allowedRoot) && !PathGuard.IsWithinRoot(allowedRoot, full))
            return (false, "Blocked: path escapes allowed project root.");

        if (OperatingSystem.IsLinux())
            return LaunchExecutable("xdg-open", new[] { File.Exists(full) ? (Path.GetDirectoryName(full) ?? full) : full });
        if (OperatingSystem.IsMacOS())
            return LaunchExecutable("open", File.Exists(full) ? new[] { "-R", full } : new[] { full });

        if (File.Exists(full))
            return LaunchExecutable("explorer.exe", new[] { $"/select,{full}" });

        return LaunchExecutable("explorer.exe", new[] { full });
    }

    public static (bool Ok, string Message) OpenLazyGit(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return (false, $"Directory not found: {folderPath}");

        var lazy = ProcessRunner.FindOnPath("lazygit");
        if (lazy is null)
            return (false, "lazygit not found on PATH.");

        var wt = ProcessRunner.FindOnPath("wt");
        if (wt is not null)
            return LaunchExecutable(wt, new[] { "-d", folderPath, lazy });

        return LaunchExecutable(lazy, Array.Empty<string>(), workingDirectory: folderPath);
    }

    public static (bool Ok, string Message) OpenUrl(string? url)
    {
        if (!PathGuard.IsSafeHttpUrl(url))
            return (false, "Blocked: URL must be a valid http:// or https:// address.");
        return LaunchProtocolUri(url!.Trim());
    }

    public static (bool Ok, string Message) OpenFile(string filePath, string? allowedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return (false, $"File not found: {Path.GetFileName(filePath)}");

        if (!string.IsNullOrWhiteSpace(allowedRoot) && !PathGuard.IsWithinRoot(allowedRoot, filePath))
            return (false, "Blocked: file path escapes allowed project root.");

        if (!PathGuard.IsSafeReadableFile(filePath))
            return (false, $"Blocked: '{Path.GetExtension(filePath)}' is not in the safe readable text/doc allowlist.");

        var codeExe = FindVsCodeExe();
        if (codeExe is not null)
            return LaunchExecutable(codeExe, new[] { Path.GetFullPath(filePath) });

        if (OperatingSystem.IsLinux())
            return LaunchExecutable("xdg-open", new[] { Path.GetFullPath(filePath) });
        if (OperatingSystem.IsMacOS())
            return LaunchExecutable("open", new[] { Path.GetFullPath(filePath) });

        return LaunchExecutable("notepad.exe", new[] { Path.GetFullPath(filePath) });
    }

    private static string? FindVsCodeExe()
    {
        if (!OperatingSystem.IsWindows())
            return ProcessRunner.FindOnPath("code");

        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Microsoft VS Code", "Code.exe");
        if (File.Exists(local)) return local;

        var prog = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Microsoft VS Code", "Code.exe");
        if (File.Exists(prog)) return prog;

        return ProcessRunner.FindOnPath("code");
    }

    private static string GetAntigravityExe()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "antigravity", "Antigravity.exe");

    private static (bool Ok, string Message) LaunchExecutable(
        string fileName,
        IReadOnlyList<string> args,
        string? workingDirectory = null)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);

            Process.Start(psi);
            return (true, $"Launched {Path.GetFileName(fileName)}");
        }
        catch (Exception ex)
        {
            return (false, SecretRedactor.Redact(ex.Message));
        }
    }

    private static (bool Ok, string Message) LaunchProtocolUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri,
                UseShellExecute = true
            });
            return (true, $"Opened {uri}");
        }
        catch (Exception ex)
        {
            return (false, SecretRedactor.Redact(ex.Message));
        }
    }
}
