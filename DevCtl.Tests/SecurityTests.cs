using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Persistence;
using Xunit;

namespace DevCtl.Tests;

public sealed class SecurityTests
{
    [Fact]
    public void SecretRedactor_MasksTokensUrlsAndKeyValueSecrets()
    {
        var raw = string.Join("\n", new[]
        {
            "remote: https://alice:super_secret_token@github.com/org/repo.git",
            "GH=ghp_1234567890abcdef1234567890abcdef1234",
            "PAT=github_pat_11ABCDEFGH0123456789_xyz987654321",
            "GOOGLE=AIzaSyA1234567890abcdefghijklmnopqrstuvwx",
            "ANTHROPIC=sk-ant-api03-1234567890abcdefghijklmnop",
            "Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9",
            "KAGGLE_KEY=abcd1234efgh5678ijkl"
        });

        var redacted = SecretRedactor.Redact(raw);

        Assert.DoesNotContain("super_secret_token", redacted);
        Assert.DoesNotContain("ghp_1234567890", redacted);
        Assert.DoesNotContain("github_pat_11", redacted);
        Assert.DoesNotContain("AIzaSyA", redacted);
        Assert.DoesNotContain("sk-ant-api03", redacted);
        Assert.DoesNotContain("eyJhbGciOi", redacted);
        Assert.DoesNotContain("abcd1234efgh5678", redacted);
        Assert.Contains("[REDACTED]", redacted);
        Assert.Contains("https://[REDACTED]@github.com/org/repo.git", redacted);
    }

    [Fact]
    public void SecretRedactor_MasksSensitiveEnvVarNames()
    {
        Assert.True(SecretRedactor.IsSensitiveEnvVarName("KAGGLE_KEY"));
        Assert.True(SecretRedactor.IsSensitiveEnvVarName("GITHUB_TOKEN"));
        Assert.True(SecretRedactor.IsSensitiveEnvVarName("GITHUB_PAT"));
        Assert.True(SecretRedactor.IsSensitiveEnvVarName("OPENAI_API_KEY"));
        Assert.False(SecretRedactor.IsSensitiveEnvVarName("PATH"));
        Assert.False(SecretRedactor.IsSensitiveEnvVarName("PYTHONPATH"));
        Assert.Equal("•••••••• (redacted)", SecretRedactor.RedactEnvValue("KAGGLE_KEY", "123456"));
    }

    [Fact]
    public void PathGuard_BlocksTraversalUnsafeSchemesAndExecutableExtensions()
    {
        var root = Path.Combine(Path.GetTempPath(), "devctl-pathguard-root");
        var nestedFile = Path.Combine(root, "systems", "devctl", "README.md");
        var escapedFile = Path.Combine(root, "..", "..", "etc", "passwd");
        Assert.True(PathGuard.IsWithinRoot(root, nestedFile));
        Assert.False(PathGuard.IsWithinRoot(root, escapedFile));

        Assert.True(PathGuard.IsSafeHttpUrl("https://github.com/KD-git-code/devctl"));
        Assert.False(PathGuard.IsSafeHttpUrl("file:///C:/Windows/System32/calc.exe"));
        Assert.False(PathGuard.IsSafeHttpUrl("javascript:alert(1)"));

        Assert.True(PathGuard.IsSafeAntigravityUri("antigravity://conversation/abc-123"));
        Assert.False(PathGuard.IsSafeAntigravityUri("http://evil.example"));

        Assert.True(PathGuard.IsSafeReadableFile(Path.Combine(root, "AGENTS.md")));
        Assert.True(PathGuard.IsSafeReadableFile(Path.Combine(root, ".mlbridge.toml")));
        Assert.False(PathGuard.IsSafeReadableFile(Path.Combine(root, "setup.bat")));
        Assert.False(PathGuard.IsSafeReadableFile(Path.Combine(root, "evil.ps1")));
        Assert.False(PathGuard.IsSafeReadableFile(Path.Combine(root, "payload.exe")));

        Assert.True(PathGuard.IsValidProjectName("my-ml-project"));
        Assert.False(PathGuard.IsValidProjectName("..\\escape"));
        Assert.False(PathGuard.IsValidProjectName("a/b"));
    }

    [Fact]
    public void TrustPolicy_EnforcesTrustGateBeforeExecutingProjectCode()
    {
        Assert.Equal(GuardrailDecision.RequireTrustAndConfirm,
            TrustPolicy.Evaluate(CommandRiskLevel.ReadOnly, executesProjectCode: true, ProjectTrustState.Untrusted));
        Assert.Equal(GuardrailDecision.Allow,
            TrustPolicy.Evaluate(CommandRiskLevel.ReadOnly, executesProjectCode: true, ProjectTrustState.Trusted));
        Assert.Equal(GuardrailDecision.RequireConfirm,
            TrustPolicy.Evaluate(CommandRiskLevel.Mutating, executesProjectCode: false, ProjectTrustState.Trusted));
        Assert.Equal(GuardrailDecision.RequireConfirm,
            TrustPolicy.Evaluate(CommandRiskLevel.Destructive, executesProjectCode: false, ProjectTrustState.Trusted));
    }

    [Fact]
    public async Task GswService_RejectsInjectionProfileNames()
    {
        var gsw = new GswService();
        var (ok, msg) = await gsw.SwitchProfileAsync(Path.GetTempPath(), "personal & calc.exe");
        Assert.False(ok);
        Assert.Contains("Rejected profile", msg);

        Assert.Equal("KD-git-code", GswService.ParseGitHubOwner("https://github.com/KD-git-code/devctl.git"));
        Assert.Equal("24f2009374", GswService.ParseGitHubOwner("git@github.com:24f2009374/se-project.git"));
    }

    [Fact]
    public void DevCtlDb_PersistsTrustAndRedactsAuditEntries()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), "devctl_db_test_" + Guid.NewGuid().ToString("N"), "devctl.db");
        try
        {
            var db = new DevCtlDb(dbFile);
            Assert.Equal(ProjectTrustState.Untrusted, db.GetTrustState("demo"));
            db.SetTrustState("demo", @"C:\Users\Hp\dev\systems\demo", ProjectTrustState.Trusted);
            Assert.Equal(ProjectTrustState.Trusted, db.GetTrustState("demo"));

            db.LogAudit(
                commandId: "git.fetch",
                category: "Git",
                target: "demo",
                risk: CommandRiskLevel.Mutating,
                argsRaw: "remote=https://user:ghp_1234567890abcdef1234567890abcdef1234@github.com/a/b",
                outcome: "Success",
                exitCode: 0,
                durationSec: 1.2,
                summaryRaw: "token KAGGLE_KEY=secretvalue999999 leaked");

            var rows = db.ReadAuditLog(10);
            Assert.Single(rows);
            Assert.DoesNotContain("ghp_1234567890", rows[0].ArgsRedacted);
            Assert.DoesNotContain("secretvalue999999", rows[0].SummaryRedacted);
            Assert.Contains("[REDACTED]", rows[0].ArgsRedacted);
            Assert.Contains("[REDACTED]", rows[0].SummaryRedacted);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            var dir = Path.GetDirectoryName(dbFile);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void GitRepoStatus_WebRemoteUrl_StripsEmbeddedCredentialsAndBlocksUnsafeSchemes()
    {
        var withCreds = new GitRepoStatus(true, RemoteUrl: "https://alice:ghp_secret123@github.com/KD-git-code/devctl.git");
        Assert.Equal("https://github.com/KD-git-code/devctl", withCreds.WebRemoteUrl);

        var ssh = new GitRepoStatus(true, RemoteUrl: "git@github.com:KD-git-code/devctl.git");
        Assert.Equal("https://github.com/KD-git-code/devctl", ssh.WebRemoteUrl);

        var fileRemote = new GitRepoStatus(true, RemoteUrl: "file:///C:/Windows/System32/calc.exe");
        Assert.Null(fileRemote.WebRemoteUrl);
    }

    [Fact]
    public void SecretRedactor_MasksPemPrivateKeyBlocks()
    {
        var beginHeader = "-----BEGIN " + "RSA PRIVATE KEY-----";
        var endFooter = "-----END " + "RSA PRIVATE KEY-----";
        var pem = $"before\n{beginHeader}\nMIIEpAIBAAKCAQEA1234567890\n{endFooter}\nafter";
        var redacted = SecretRedactor.Redact(pem);
        Assert.DoesNotContain("MIIEpAIBAAKCAQEA", redacted);
        Assert.Contains("[REDACTED]", redacted);
        Assert.Contains("before", redacted);
        Assert.Contains("after", redacted);
    }

    [Fact]
    public void SecretRedactor_DoesNotFalsePositiveOnMlTokenVariables()
    {
        var code = "patch_tokens = feats[:, n_prefix:, :]\ncls_token = hidden[:, 0]\nGITHUB_TOKEN=super_secret_gh_val_99";
        var redacted = SecretRedactor.Redact(code);
        Assert.Contains("patch_tokens = feats[:, n_prefix:, :]", redacted);
        Assert.Contains("cls_token = hidden[:, 0]", redacted);
        Assert.DoesNotContain("super_secret_gh_val_99", redacted);
        Assert.Contains("GITHUB_TOKEN=[REDACTED]", redacted);
    }

    [Fact]
    public void RuffDiagnosticsHelper_DetectsSafeFixesAndNeverRecommendsUnsafeFixes()
    {
        var rsnaOutput = """
            Pre-push lint check failed (exit 1):
            I001 [*] Import block is un-sorted or un-formatted
             --> src\config.py:3:1
            F401 [*] `src.dataset._subsample_slices` imported but unused
             --> src\infer.py:28:74
            RUF046 Value being cast to `int` is already an integer
             --> src\dataset.py:66:13
            Found 38 errors.
            [*] 12 fixable with `--fix` (15 unsafe fixes available with `--fix --unsafe-fixes`).
            """;

        var summary = RuffDiagnosticsHelper.Analyze(rsnaOutput);
        Assert.True(summary.Detected);
        Assert.True(summary.CanSafeAutoFix);
        Assert.Equal(38, summary.TotalErrors);
        Assert.Equal(12, summary.SafeFixableCount);
        Assert.Equal(15, summary.UnsafeFixableCount);

        // Truncated log still detects [*] safe markers
        var truncated = "I001 [*] Import block is un-sorted\nPLR0402 [*] Use `from torch import nn`";
        var truncSummary = RuffDiagnosticsHelper.Analyze(truncated);
        Assert.True(truncSummary.CanSafeAutoFix);
        Assert.Equal(2, truncSummary.SafeFixableCount);

        // Non-Ruff output must NOT trigger
        Assert.False(RuffDiagnosticsHelper.HasSafeFixableIssues("Build succeeded. 0 Warning(s) 0 Error(s)"));

        // Fix outcome parser handles Ruff's "(F fixed, R remaining)" summary
        var (fixedCount, remaining) = RuffDiagnosticsHelper.ParseFixOutcome("Found 38 errors (12 fixed, 26 remaining).");
        Assert.Equal(12, fixedCount);
        Assert.Equal(26, remaining);
    }

    [Fact]
    public void ProjectCommandRunner_RuffFixUsesSafeFixOnlyNeverUnsafeFixes()
    {
        var proj = new ProjectInfo(
            Name: "RSNA",
            FullPath: @"C:\Users\Hp\dev\python\genai\RSNA",
            Category: "ML & Research",
            Stack: ProjectStack.PythonMl,
            Git: new GitRepoStatus(true),
            Governance: new ProjectGovernance(true, true, true, true, false, true),
            Conversations: Array.Empty<AntigravityConversation>(),
            LatestMlRun: null);

        var spec = ProjectCommandRunner.ResolveSpec(proj, "ruff-fix");
        if (spec.IsSupported)
        {
            Assert.Equal("project.ruff-fix", spec.ActionId);
            Assert.Equal(CommandRiskLevel.Mutating, spec.RiskLevel);
            Assert.False(spec.ExecutesProjectCode);
            Assert.Contains("--fix", spec.Arguments);
            Assert.DoesNotContain("--unsafe-fixes", spec.Arguments);
        }
    }

    [Fact]
    public async Task ProjectCommandRunner_RuffFixRepairsSafeIssuesInTempPythonRepo()
    {
        if (DevCtl.Infrastructure.Execution.ProcessRunner.FindOnPath("ruff") is null)
            return;

        var temp = Path.Combine(Path.GetTempPath(), "devctl_ruff_fix_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var pyFile = Path.Combine(temp, "sample.py");
            await File.WriteAllTextAsync(pyFile, "import os\nimport sys\n\nprint(sys.version)\n");

            var proj = new ProjectInfo(
                Name: "TempPy",
                FullPath: temp,
                Category: "Python",
                Stack: ProjectStack.PythonMl,
                Git: new GitRepoStatus(false),
                Governance: new ProjectGovernance(false, false, false, false, false, false),
                Conversations: Array.Empty<AntigravityConversation>(),
                LatestMlRun: null);

            var lintBefore = await ProjectCommandRunner.RunActionAsync(proj, "lint");
            Assert.False(lintBefore.Ok);
            var diag = RuffDiagnosticsHelper.Analyze(lintBefore.Output);
            Assert.True(diag.CanSafeAutoFix);

            var fixRes = await ProjectCommandRunner.RunActionAsync(proj, "ruff-fix");
            Assert.True(fixRes.Ok);
            var cleaned = await File.ReadAllTextAsync(pyFile);
            Assert.DoesNotContain("import os", cleaned);
            Assert.Contains("import sys", cleaned);
        }
        finally
        {
            if (Directory.Exists(temp))
                try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }
}
