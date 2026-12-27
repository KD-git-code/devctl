using System.Diagnostics;

namespace DevCtl.Infrastructure;

public static class AppLauncher
{
    public static (bool Ok, string Message) OpenInAntigravity(string folderPath)
    {
        var agyExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "antigravity", "Antigravity.exe");

        if (File.Exists(agyExe))
        {
            return LaunchDetached(agyExe, $"\"{folderPath}\"");
        }
        return (false, $"Antigravity.exe not found at {agyExe}");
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

    public static (bool Ok, string Message) OpenConversation(string? workspacePath, string conversationId)
    {
        // Try launching Antigravity in the conversation's project folder (or opening Antigravity directly)
        var agyExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "antigravity", "Antigravity.exe");

        if (!File.Exists(agyExe))
            return (false, "Antigravity.exe not found.");

        if (!string.IsNullOrWhiteSpace(workspacePath) && Directory.Exists(workspacePath))
            return LaunchDetached(agyExe, $"\"{workspacePath}\"");

        return LaunchDetached(agyExe, "");
    }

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
