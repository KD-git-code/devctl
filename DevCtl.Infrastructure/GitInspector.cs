using DevCtl.Core.Models;

namespace DevCtl.Infrastructure;

public sealed class GitInspector
{
    public const string PersonalEmail = "krishnealdutta20@gmail.com";
    public const string AcademicEmail = "24f2009374@ds.study.iitm.ac.in";

    public async Task<GitRepoStatus> InspectAsync(string repoPath, CancellationToken ct = default)
    {
        if (!Directory.Exists(Path.Combine(repoPath, ".git")) && !File.Exists(Path.Combine(repoPath, ".git")))
            return new GitRepoStatus(IsGitRepo: false);

        var branchTask = ProcessHelper.RunAsync("git", "rev-parse --abbrev-ref HEAD", repoPath, 4000, ct);
        var shaTask = ProcessHelper.RunAsync("git", "rev-parse --short HEAD", repoPath, 4000, ct);
        var statusTask = ProcessHelper.RunAsync("git", "status --porcelain", repoPath, 4000, ct);
        var remoteTask = ProcessHelper.RunAsync("git", "remote get-url origin", repoPath, 4000, ct);
        var nameTask = ProcessHelper.RunAsync("git", "config user.name", repoPath, 4000, ct);
        var emailTask = ProcessHelper.RunAsync("git", "config user.email", repoPath, 4000, ct);
        var logTask = ProcessHelper.RunAsync("git", "log -1 --format=%cs|%s", repoPath, 4000, ct);
        var aheadBehindTask = ProcessHelper.RunAsync("git", "rev-list --left-right --count HEAD...@{u}", repoPath, 4000, ct);

        await Task.WhenAll(branchTask, shaTask, statusTask, remoteTask, nameTask, emailTask, logTask, aheadBehindTask).ConfigureAwait(false);

        var branch = branchTask.Result.ExitCode == 0 ? branchTask.Result.StdOut : "unborn";
        var sha = shaTask.Result.ExitCode == 0 ? shaTask.Result.StdOut : "";
        var dirtyLines = statusTask.Result.ExitCode == 0 && !string.IsNullOrWhiteSpace(statusTask.Result.StdOut)
            ? statusTask.Result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length
            : 0;
        var remote = remoteTask.Result.ExitCode == 0 ? remoteTask.Result.StdOut : "";
        var userName = nameTask.Result.ExitCode == 0 ? nameTask.Result.StdOut : "";
        var userEmail = emailTask.Result.ExitCode == 0 ? emailTask.Result.StdOut : "";

        string lastDate = "", lastMsg = "";
        if (logTask.Result.ExitCode == 0 && logTask.Result.StdOut.Contains('|'))
        {
            var idx = logTask.Result.StdOut.IndexOf('|');
            lastDate = logTask.Result.StdOut[..idx];
            lastMsg = logTask.Result.StdOut[(idx + 1)..];
        }

        int ahead = 0, behind = 0;
        if (aheadBehindTask.Result.ExitCode == 0)
        {
            var parts = aheadBehindTask.Result.StdOut.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2)
            {
                int.TryParse(parts[0], out ahead);
                int.TryParse(parts[1], out behind);
            }
        }

        var (idStatus, warning) = EvaluateIdentity(remote, userName, userEmail);

        return new GitRepoStatus(
            IsGitRepo: true,
            Branch: branch,
            ShortSha: sha,
            DirtyCount: dirtyLines,
            Ahead: ahead,
            Behind: behind,
            RemoteUrl: remote,
            UserName: userName,
            UserEmail: userEmail,
            LastCommitDate: lastDate,
            LastCommitMessage: lastMsg,
            IdentityStatus: idStatus,
            IdentityWarning: warning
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

    public async Task<(bool Ok, string Output)> SwitchIdentityAsync(string repoPath, string profile, CancellationToken ct = default)
    {
        var gsw = ProcessHelper.FindOnPath("gsw");
        if (gsw is not null)
        {
            var res = await ProcessHelper.RunAsync("cmd.exe", $"/c gsw {profile}", repoPath, 8000, ct).ConfigureAwait(false);
            return (res.ExitCode == 0, string.IsNullOrEmpty(res.StdOut) ? res.StdErr : res.StdOut);
        }

        var (name, email) = profile.Equals("academic", StringComparison.OrdinalIgnoreCase)
            ? ("24f2009374", AcademicEmail)
            : ("Krishneal Dutta", PersonalEmail);

        var r1 = await ProcessHelper.RunAsync("git", $"config --local user.name \"{name}\"", repoPath, 4000, ct).ConfigureAwait(false);
        var r2 = await ProcessHelper.RunAsync("git", $"config --local user.email \"{email}\"", repoPath, 4000, ct).ConfigureAwait(false);
        return (r1.ExitCode == 0 && r2.ExitCode == 0, $"Set local Git identity to {name} <{email}>");
    }
}
