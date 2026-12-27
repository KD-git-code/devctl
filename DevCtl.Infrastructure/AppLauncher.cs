using System.Diagnostics;

namespace DevCtl.Infrastructure;

public static class AppLauncher
{
    /// <summary>
    /// Opens a project in Antigravity via the registered antigravity:// protocol.
    /// If a recent conversation ID exists, deep-links to that conversation;
    /// otherwise opens a fresh Antigravity prompt prefilled with project context.
    /// </summary>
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
        var (ok, _) = LaunchDetached(uri, "");
        if (ok)
            return (true, $"Started new Antigravity prompt for {projectName}");

        // Fallback to executable if protocol handler is unavailable
        var agyExe = GetAntigravityExe();
        if (File.Exists(agyExe))
            return LaunchDetached(agyExe, $"\"{folderPath}\"");
        return (false, $"Antigravity not found at {agyExe}");
    }

    public static (bool Ok, string Message) OpenConversation(string? workspacePath, string conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            var uri = $"antigravity://conversation/{Uri.EscapeDataString(conversationId.Trim())}";
            var (ok, _) = LaunchDetached(uri, "");
            if (ok)
                return (true, $"Routed antigravity://conversation/{conversationId[..Math.Min(8, conversationId.Length)]}");
        }

        var agyExe = GetAntigravityExe();
        if (!File.Exists(agyExe))
            return (false, "Antigravity.exe not found.");

        if (!string.IsNullOrWhiteSpace(workspacePath) && Directory.Exists(workspacePath))
            return LaunchDetached(agyExe, $"\"{workspacePath}\"");

        return LaunchDetached(agyExe, "");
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
        var codeCmd = ProcessHelper.FindOnPath("code");
        if (codeCmd is not null)
            return LaunchDetached("cmd.exe", $"/c code \"{folderPath}\"");
        return (false, "VS Code CLI (`code`) not found on PATH.");
    }

    public static (bool Ok, string Message) OpenInTerminal(string folderPath, bool gitBash = false)
    {
        var wt = ProcessHelper.FindOnPath("wt");
        if (wt is not null)
        {
            if (gitBash)
            {
                var bash = @"C:\Program Files\Git\bin\bash.exe";
                return File.Exists(bash)
                    ? LaunchDetached(wt, $"-d \"{folderPath}\" \"{bash}\" -l -i")
                    : LaunchDetached(wt, $"-p \"Git Bash\" -d \"{folderPath}\"");
            }
            return LaunchDetached(wt, $"-d \"{folderPath}\" pwsh.exe");
        }
        if (gitBash)
            return LaunchDetached(@"C:\Program Files\Git\git-bash.exe", $"--cd=\"{folderPath}\"");
        return LaunchDetached("pwsh.exe", $"-NoExit -Command \"Set-Location '{folderPath}'\"");
    }

    public static (bool Ok, string Message) OpenInExplorer(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
            return (false, $"Path does not exist: {path}");
        return LaunchDetached("explorer.exe", $"\"{path}\"");
    }

    public static (bool Ok, string Message) OpenLazyGit(string folderPath)
    {
        var lazy = ProcessHelper.FindOnPath("lazygit");
        if (lazy is null)
            return (false, "lazygit not found on PATH.");
        var wt = ProcessHelper.FindOnPath("wt");
        if (wt is not null)
            return LaunchDetached(wt, $"-d \"{folderPath}\" lazygit");
        return LaunchDetached("pwsh.exe", $"-NoExit -Command \"Set-Location '{folderPath}'; lazygit\"");
    }

    public static (bool Ok, string Message) OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return (false, "No valid HTTP/HTTPS remote URL configured.");
        return LaunchDetached(url, "");
    }

    public static (bool Ok, string Message) OpenFile(string filePath)
    {
        if (!File.Exists(filePath))
            return (false, $"File not found: {Path.GetFileName(filePath)}");
        var code = ProcessHelper.FindOnPath("code");
        if (code is not null)
            return LaunchDetached("cmd.exe", $"/c code \"{filePath}\"");
        return LaunchDetached(filePath, "");
    }

    private static string GetAntigravityExe()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "antigravity", "Antigravity.exe");

    private static (bool Ok, string Message) LaunchDetached(string fileName, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true
            });
            return (true, $"Launched {Path.GetFileName(fileName)}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
