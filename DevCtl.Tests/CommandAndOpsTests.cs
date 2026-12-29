using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Persistence;
using Xunit;

namespace DevCtl.Tests;

public sealed class CommandAndOpsTests
{
    private static ProjectInfo SampleProject(string name = "RSNA", ProjectTrustState trust = ProjectTrustState.Untrusted)
        => new(
            Name: name,
            FullPath: $@"C:\Users\Hp\dev\python\genai\{name}",
            Category: "python/genai",
            Stack: ProjectStack.PythonMl,
            Git: new GitRepoStatus(true, Branch: "main", ShortSha: "abc1234"),
            Governance: new ProjectGovernance(true, true, true, true, false, true),
            Conversations: Array.Empty<AntigravityConversation>(),
            LatestMlRun: null,
            TrustState: trust);

    [Fact]
    public void CommandRegistry_BoostsActiveProjectAndExtractsTrailingParameters()
    {
        var reg = new CommandRegistry();
        reg.Register(new DevCommandDescriptor(
            "nav.dashboard", "Go to Dashboard", "Open Forge", "Navigation", new[] { "home" },
            CommandRiskLevel.ReadOnly, false, false, false, "1", Array.Empty<CommandParamSpec>(),
            (_, _) => Task.FromResult(new CommandExecutionResult(true, "ok"))));
        reg.Register(new DevCommandDescriptor(
            "git.gsw-switch", "Switch Git Account", "Switch gsw profile", "Git", new[] { "gsw", "switch account" },
            CommandRiskLevel.Mutating, true, false, true, null,
            new[] { new CommandParamSpec("profile", "Profile", "personal|academic", true, AllowedValues: new[] { "personal", "academic", "reset" }) },
            (_, _) => Task.FromResult(new CommandExecutionResult(true, "ok"))));

        // Without active project, project-scoped command is hidden
        var globalOnly = reg.Search("", activeProject: null, "Dashboard");
        Assert.DoesNotContain(globalOnly, m => m.Descriptor.Id == "git.gsw-switch");

        // With active project, project-scoped command is boosted to top
        var proj = SampleProject("devctl");
        var inVector = reg.Search("", activeProject: proj, "Vector");
        Assert.Equal("git.gsw-switch", inVector[0].Descriptor.Id);
        Assert.True(inVector[0].IsContextBoosted);

        // Trailing token auto-extraction: "gsw academic" -> profile="academic"
        var extracted = reg.Search("gsw academic", activeProject: proj, "Vector");
        Assert.NotEmpty(extracted);
        Assert.Equal("git.gsw-switch", extracted[0].Descriptor.Id);
        Assert.Equal("academic", extracted[0].ExtractedFirstParam);

        // Parameter validation rejects unallowed profile values
        var (okBad, errBad) = reg.ValidateParameters(extracted[0].Descriptor, new Dictionary<string, string> { ["profile"] = "evil;calc" });
        Assert.False(okBad);
        Assert.Contains("Invalid value", errBad);

        var (okGood, _) = reg.ValidateParameters(extracted[0].Descriptor, new Dictionary<string, string> { ["profile"] = "academic" });
        Assert.True(okGood);
    }

    [Fact]
    public void CommandRegistry_RanksFrequentlyUsedCommandsHigherViaMruStats()
    {
        var reg = new CommandRegistry();
        reg.Register(new DevCommandDescriptor(
            "cmd.alpha", "Alpha Action", "Test", "Forge", Array.Empty<string>(),
            CommandRiskLevel.ReadOnly, false, false, false, null, Array.Empty<CommandParamSpec>(),
            (_, _) => Task.FromResult(new CommandExecutionResult(true, "ok"))));
        reg.Register(new DevCommandDescriptor(
            "cmd.zebra", "Zebra Action", "Test", "Forge", Array.Empty<string>(),
            CommandRiskLevel.ReadOnly, false, false, false, null, Array.Empty<CommandParamSpec>(),
            (_, _) => Task.FromResult(new CommandExecutionResult(true, "ok"))));

        var stats = new Dictionary<string, CommandUsageStat>(StringComparer.OrdinalIgnoreCase)
        {
            ["cmd.zebra"] = new("cmd.zebra", UseCount: 8, LastUsedUtc: DateTime.UtcNow)
        };

        var matches = reg.Search("", null, "Dashboard", stats);
        Assert.Equal("cmd.zebra", matches[0].Descriptor.Id);
        Assert.Equal(8, matches[0].UseCount);
    }

    [Fact]
    public async Task OperationExecutor_EnforcesTrustGateRedactsStreamsAndPersistsAudit()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), "devctl_ops_test_" + Guid.NewGuid().ToString("N"), "devctl.db");
        try
        {
            var db = new DevCtlDb(dbFile);
            var reg = new CommandRegistry();
            reg.Register(new DevCommandDescriptor(
                "project.test", "Run Tests", "Execute tests", "Project", new[] { "test" },
                CommandRiskLevel.ReadOnly, RequiresProjectContext: true, ExecutesProjectCode: true, TrackInOperations: true,
                DefaultShortcut: null, Parameters: Array.Empty<CommandParamSpec>(),
                Handler: (ctx, _) =>
                {
                    ctx.EmitLine?.Invoke("Running tests with KAGGLE_KEY=supersecretvalue123456");
                    return Task.FromResult(new CommandExecutionResult(true, "Passed with token ghp_1234567890abcdef1234567890abcdef1234"));
                }));

            var exec = new OperationExecutor(reg, db);
            var proj = SampleProject("UntrustedRepo", ProjectTrustState.Untrusted);

            // 1. Default (no prompter / Cancelled) MUST block Untrusted repo code execution
            exec.PermissionPrompter = _ => PermissionPromptOutcome.Cancelled;
            var (opBlocked, resBlocked) = await exec.ExecuteAsync("project.test", new CommandExecutionContext { ActiveProject = proj });
            Assert.Null(opBlocked);
            Assert.True(resBlocked.Cancelled);
            Assert.Equal(ProjectTrustState.Untrusted, db.GetTrustState("UntrustedRepo"));

            // 2. TrustAndAllow persists trust, executes, redacts streamed line + summary, logs audit & MRU
            var streamed = new List<string>();
            exec.PermissionPrompter = _ => PermissionPromptOutcome.TrustAndAllow;
            var (opOk, resOk) = await exec.ExecuteAsync("project.test", new CommandExecutionContext
            {
                ActiveProject = proj,
                EmitLine = l => streamed.Add(l)
            });

            Assert.NotNull(opOk);
            Assert.Equal(OperationState.Succeeded, opOk.State);
            Assert.True(resOk.Ok);
            Assert.Equal(ProjectTrustState.Trusted, db.GetTrustState("UntrustedRepo"));
            Assert.Single(streamed);
            Assert.DoesNotContain("supersecretvalue123456", streamed[0]);
            Assert.Contains("[REDACTED]", streamed[0]);
            Assert.DoesNotContain("ghp_1234567890", resOk.Summary);

            var stats = db.GetCommandUsageStats();
            Assert.True(stats.TryGetValue("project.test", out var st) && st.UseCount == 1);

            var audit = db.ReadAuditLog(10);
            Assert.Contains(audit, a => a.CommandId == "project.test" && a.Outcome == "Succeeded" && !a.SummaryRedacted.Contains("ghp_1234567890"));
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
    public async Task OperationExecutor_SupportsLiveCancellation()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), "devctl_cancel_test_" + Guid.NewGuid().ToString("N"), "devctl.db");
        try
        {
            var db = new DevCtlDb(dbFile);
            var reg = new CommandRegistry();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            reg.Register(new DevCommandDescriptor(
                "ops.long", "Long Job", "Waits until cancelled", "Operations", Array.Empty<string>(),
                CommandRiskLevel.ReadOnly, false, false, true, null, Array.Empty<CommandParamSpec>(),
                Handler: async (ctx, ct) =>
                {
                    started.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(15), ct);
                    return new CommandExecutionResult(true, "finished");
                }));

            var exec = new OperationExecutor(reg, db);
            var runTask = exec.ExecuteAsync("ops.long", new CommandExecutionContext());
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var runningOps = exec.GetOperations().Where(o => o.IsActive).ToList();
            Assert.Single(runningOps);
            Assert.True(exec.Cancel(runningOps[0].Id));

            var (op, res) = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(op);
            Assert.Equal(OperationState.Cancelled, op.State);
            Assert.True(res.Cancelled);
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
    public async Task OperationExecutor_AlwaysPromptsForDestructiveEvenWhenMutatingPromptBypassed()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), "devctl_destr_test_" + Guid.NewGuid().ToString("N"), "devctl.db");
        try
        {
            var db = new DevCtlDb(dbFile);
            var reg = new CommandRegistry();
            bool ran = false;
            reg.Register(new DevCommandDescriptor(
                "ops.purge", "Purge Cache", "Destructive test", "Operations", Array.Empty<string>(),
                CommandRiskLevel.Destructive, false, false, true, null, Array.Empty<CommandParamSpec>(),
                Handler: (_, _) => { ran = true; return Task.FromResult(new CommandExecutionResult(true, "purged")); }));

            var exec = new OperationExecutor(reg, db)
            {
                PermissionPrompter = _ => PermissionPromptOutcome.Cancelled
            };

            var (op, res) = await exec.ExecuteAsync("ops.purge", new CommandExecutionContext(), promptOnMutating: false);
            Assert.Null(op);
            Assert.True(res.Cancelled);
            Assert.False(ran);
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
    public async Task OperationExecutor_PersistsAndHydratesFullRedactedLogsAcrossRestarts()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), "devctl_persist_ops_" + Guid.NewGuid().ToString("N"), "devctl.db");
        try
        {
            var db1 = new DevCtlDb(dbFile);
            var reg1 = new CommandRegistry();
            reg1.Register(new DevCommandDescriptor(
                "demo.lint", "Run Demo Lint", "Test persistence", "Project", Array.Empty<string>(),
                CommandRiskLevel.ReadOnly, false, false, true, null, Array.Empty<CommandParamSpec>(),
                Handler: (ctx, _) =>
                {
                    ctx.EmitLine?.Invoke("line 1: checked src/model.py");
                    ctx.EmitLine?.Invoke("line 2: leak KAGGLE_KEY=secretvalue987654321");
                    return Task.FromResult(new CommandExecutionResult(false, "Lint found 2 issues", ExitCode: 1));
                }));

            var exec1 = new OperationExecutor(reg1, db1);
            var (op1, _) = await exec1.ExecuteAsync("demo.lint", new CommandExecutionContext());
            Assert.NotNull(op1);

            // Simulate app restart: brand new DevCtlDb + OperationExecutor instances
            var db2 = new DevCtlDb(dbFile);
            var exec2 = new OperationExecutor(new CommandRegistry(), db2);
            var hydrated = exec2.GetOperations();
            Assert.Single(hydrated);
            Assert.Equal(op1!.Id, hydrated[0].Id);
            Assert.Equal(OperationState.Failed, hydrated[0].State);
            Assert.Equal(2, hydrated[0].OutputLines.Count);
            Assert.Contains("checked src/model.py", hydrated[0].OutputLines[0]);
            Assert.DoesNotContain("secretvalue987654321", hydrated[0].OutputLines[1]);
            Assert.Contains("[REDACTED]", hydrated[0].OutputLines[1]);

            // Audit Log output lookup also resolves full redacted log
            var audit = db2.ReadAuditLog(5);
            Assert.Single(audit);
            var linked = db2.FindOperationOutputForAudit(audit[0].CommandId, audit[0].Target, audit[0].TimestampUtc);
            Assert.NotNull(linked);
            Assert.Contains("checked src/model.py", linked);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            var dir = Path.GetDirectoryName(dbFile);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
