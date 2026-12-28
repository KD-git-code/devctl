using DevCtl.Core.Models;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Git;

/// <summary>
/// Isolated read-only Git repository status inspector (3 parallel ArgumentList calls).
/// </summary>
public sealed class GitInspector
{
    public const string PersonalEmail = GswService.PersonalEmail;
    public const string AcademicEmail = GswService.AcademicEmail;

    public async Task<GitRepoStatus> InspectAsync(string repoPath, CancellationToken ct = default)
    {
        if (!Directory.Exists(Path.Combine(repoPath, ".git")) && !File.Exists(Path.Combine(repoPath, ".git")))
            return new GitRepoStatus(IsGitRepo: false);

        var statusTask = ProcessRunner.RunAsync("git", new[] { "status", "--porcelain=v2", "--branch" }, repoPath, 4000, ct: ct);
        var configTask = ProcessRunner.RunAsync("git", new[] { "config", "--get-regexp", @"^(user\.name|user\.email|remote\.origin\.url)$" }, repoPath, 4000, ct: ct);
        var logTask = ProcessRunner.RunAsync("git", new[] { "log", "-1", "--format=%cs|%s" }, repoPath, 4000, ct: ct);

        await Task.WhenAll(statusTask, configTask, logTask).ConfigureAwait(false);

        string branch = "unborn", sha = "";
        int ahead = 0, behind = 0;
        var changedFiles = new List<string>();

        if (statusTask.Result.Ok && !string.IsNullOrWhiteSpace(statusTask.Result.StdOut))
        {
            foreach (var raw in statusTask.Result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.TrimEnd('\r');
                if (line.StartsWith("# branch.oid ", StringComparison.Ordinal))
                {
                    var oid = line["# branch.oid ".Length..].Trim();
                    sha = oid == "(initial)" ? "" : (oid.Length > 7 ? oid[..7] : oid);
                }
                else if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
                {
                    branch = line["# branch.head ".Length..].Trim();
                }
                else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
                {
                    var ab = line["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (ab.Length >= 2)
                    {
                        int.TryParse(ab[0].TrimStart('+'), out ahead);
                        int.TryParse(ab[1].TrimStart('-'), out behind);
                    }
                }
                else if (!line.StartsWith("#", StringComparison.Ordinal))
                {
                    if (line.StartsWith("? ", StringComparison.Ordinal))
                        changedFiles.Add("?? " + line[2..]);
                    else if (line.StartsWith("1 ", StringComparison.Ordinal) || line.StartsWith("2 ", StringComparison.Ordinal))
                    {
                        var parts = line.Split(' ');
                        var xy = parts.Length > 1 ? parts[1].Replace(".", " ") : "M ";
                        var pathPart = parts.Length > 8 ? string.Join(" ", parts.Skip(8)) : line;
                        changedFiles.Add($"{xy} {pathPart}");
                    }
                    else
                    {
                        changedFiles.Add(line);
                    }
                }
            }
        }

        string remote = "", userName = "", userEmail = "";
        if (!string.IsNullOrWhiteSpace(configTask.Result.StdOut))
        {
            foreach (var raw in configTask.Result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.TrimEnd('\r');
                var sp = line.IndexOf(' ');
                if (sp <= 0) continue;
                var key = line[..sp].Trim().ToLowerInvariant();
                var val = line[(sp + 1)..].Trim();
                if (key == "user.name") userName = val;
                else if (key == "user.email") userEmail = val;
                else if (key == "remote.origin.url") remote = val;
            }
        }

        string lastDate = "", lastMsg = "";
        if (logTask.Result.Ok && logTask.Result.StdOut.Contains('|'))
        {
            var idx = logTask.Result.StdOut.IndexOf('|');
            lastDate = logTask.Result.StdOut[..idx];
            lastMsg = logTask.Result.StdOut[(idx + 1)..];
        }

        var (idStatus, warning) = EvaluateIdentity(remote, userName, userEmail);

        return new GitRepoStatus(
            IsGitRepo: true,
            Branch: branch,
            ShortSha: sha,
            DirtyCount: changedFiles.Count,
            Ahead: ahead,
            Behind: behind,
            RemoteUrl: remote,
            UserName: userName,
            UserEmail: userEmail,
            LastCommitDate: lastDate,
            LastCommitMessage: lastMsg,
            IdentityStatus: idStatus,
            IdentityWarning: warning,
            ChangedFiles: changedFiles.Take(25).ToList()
        );
    }

    public static (GitIdentityStatus Status, string Warning) EvaluateIdentity(string remoteUrl, string userName, string userEmail)
    {
        var remoteLower = remoteUrl.ToLowerInvariant();
        var emailLower = userEmail.ToLowerInvariant();
        var nameLower = userName.ToLowerInvariant();

        bool remoteIsPersonal = remoteLower.Contains("kd-git-code");
        bool remoteIsAcademic = remoteLower.Contains("24f2009374") || remoteLower.Contains("se-sep");

        bool emailIsPersonal = emailLower == PersonalEmail;
        bool emailIsAcademic = emailLower == AcademicEmail;

        if (remoteIsPersonal && (emailIsAcademic || nameLower == "24f2009374"))
            return (GitIdentityStatus.Mismatch, "Personal remote (KD-git-code) has academic Git identity! Run: gsw personal");

        if (remoteIsAcademic && emailIsPersonal)
            return (GitIdentityStatus.Mismatch, "Academic remote has personal Git identity! Run: gsw academic");

        if (emailIsPersonal)
            return (GitIdentityStatus.PersonalOk, "");

        if (emailIsAcademic)
            return (GitIdentityStatus.AcademicOk, "");

        return (GitIdentityStatus.Unknown, string.IsNullOrEmpty(userEmail) ? "Git user.email unset" : "");
    }
}
