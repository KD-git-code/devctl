namespace DevCtl.Core.Security;

/// <summary>
/// Strict path, URI scheme, and safe file-extension validation to prevent
/// directory traversal, unsafe ShellExecute execution, and protocol injection.
/// </summary>
public static class PathGuard
{
    private static readonly HashSet<string> SafeTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".toml", ".json", ".jsonc", ".ipynb", ".yaml", ".yml",
        ".py", ".cs", ".xaml", ".csproj", ".sln", ".props", ".targets",
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".css", ".scss", ".html", ".xml",
        ".gitignore", ".gitattributes", ".editorconfig", ".cfg", ".ini", ".log", ".csv"
    };

    private static readonly HashSet<string> SafeDotFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitignore", ".gitattributes", ".editorconfig", ".mlbridge.toml",
        ".pre-commit-config.yaml", "Makefile", "Dockerfile", "justfile", "LICENSE"
    };

    public static bool IsWithinRoot(string rootPath, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(candidatePath))
            return false;
        try
        {
            var fullRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;
            var fullCand = Path.GetFullPath(candidatePath);
            return fullCand.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(
                       fullCand.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                       fullRoot.TrimEnd(Path.DirectorySeparatorChar),
                       StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSafeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSafeAntigravityUri(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals("antigravity", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true ONLY for non-executable text/code/config files (blocks .exe, .bat, .cmd, .ps1, .vbs, etc.).
    /// </summary>
    public static bool IsSafeReadableFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        var name = Path.GetFileName(filePath);
        if (SafeDotFileNames.Contains(name)) return true;
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && SafeTextExtensions.Contains(ext);
    }

    public static bool IsValidProjectName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        if (trimmed is "." or ".." || trimmed.Contains("..") || trimmed.Contains('/') || trimmed.Contains('\\'))
            return false;
        return trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }
}
