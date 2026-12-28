using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Meridian;
using Xunit;

namespace DevCtl.Tests;

public sealed class Phase5MeridianTests
{
    [Fact]
    public void PythonEnvService_ParsesDistInfoMetadataAndValidatesPep508Specs()
    {
        var tempSite = Path.Combine(Path.GetTempPath(), "devctl_pymeta_" + Guid.NewGuid().ToString("N"));
        var distDir = Path.Combine(tempSite, "torch-2.10.0.dist-info");
        Directory.CreateDirectory(distDir);
        try
        {
            var meta = """
                Metadata-Version: 2.1
                Name: torch
                Version: 2.10.0+cu130
                Summary: Tensors and Dynamic neural networks in Python
                License: BSD-3-Clause
                Requires-Dist: sympy>=1.13.3
                Requires-Dist: networkx
                Requires-Dist: pytest; extra == "dev"

                Long body description that should not be parsed as headers.
                Name: FakeOverride
                """;
            File.WriteAllText(Path.Combine(distDir, "METADATA"), meta);

            var svc = new PythonEnvService();
            var pkgs = svc.ReadSitePackagesMetadata(tempSite);
            Assert.Single(pkgs);
            Assert.Equal("torch", pkgs[0].Name);
            Assert.Equal("2.10.0+cu130", pkgs[0].Version);
            Assert.Equal("ML / DL", pkgs[0].Category);
            Assert.Contains("sympy", pkgs[0].RequiresDist);
            Assert.Contains("networkx", pkgs[0].RequiresDist);
            Assert.DoesNotContain("pytest", pkgs[0].RequiresDist);

            // PEP 508 security allowlist
            Assert.True(PythonEnvService.IsSafePackageSpec("polars>=1.0,<2.0"));
            Assert.True(PythonEnvService.IsSafePackageSpec("uvicorn[standard]==0.40.0"));
            Assert.False(PythonEnvService.IsSafePackageSpec("--index-url=https://evil.example"));
            Assert.False(PythonEnvService.IsSafePackageSpec("https://evil.example/payload.whl"));
            Assert.False(PythonEnvService.IsSafePackageSpec("numpy;calc.exe"));
            Assert.False(PythonEnvService.IsSafePackageSpec("../local_wheel"));
        }
        finally
        {
            if (Directory.Exists(tempSite))
                try { Directory.Delete(tempSite, recursive: true); } catch { }
        }
    }

    [Fact]
    public void KaggleConnectorService_ValidatesSlugsParsesListStatusAndFiltersPydevdNoise()
    {
        // Slug allowlist
        Assert.True(KaggleConnectorService.IsValidKernelSlug("krishnealdutta/08-ensemble-submit"));
        Assert.True(KaggleConnectorService.IsValidKernelSlug("krishnealdutta/rsna-train/3"));
        Assert.False(KaggleConnectorService.IsValidKernelSlug("--mine"));
        Assert.False(KaggleConnectorService.IsValidKernelSlug("owner/slug;calc"));
        Assert.False(KaggleConnectorService.IsValidKernelSlug("owner/../secret"));
        Assert.False(KaggleConnectorService.IsValidKernelSlug("onlyonepart"));

        // JSON parsing with leading Kaggle CLI version warning line
        var rawList = """
            Warning: Looks like you're using an outdated `kaggle` version (installed: 2.2.5)
            [
              {"ref": "krishnealdutta/08-ensemble-submit", "title": "08_ensemble_submit", "author": "Krishneal", "lastRunTime": "2026-12-28T10:13:31", "totalVotes": 0}
            ]
            """;
        var kernels = KaggleConnectorService.ParseKernelListJson(rawList);
        Assert.Single(kernels);
        Assert.Equal("krishnealdutta/08-ensemble-submit", kernels[0].Ref);
        Assert.Equal("08_ensemble_submit", kernels[0].Title);

        // Status parser
        var (stComplete, _) = KaggleConnectorService.ParseStatusOutput(
            "Warning: Looks like you're using an outdated `kaggle` version\nkrishnealdutta/08-ensemble-submit has status \"KernelWorkerStatus.COMPLETE\"",
            exitOk: true);
        Assert.Equal("COMPLETE", stComplete);

        var (stRunning, _) = KaggleConnectorService.ParseStatusOutput(
            "krishnealdutta/07-train has status \"KernelWorkerStatus.RUNNING\"",
            exitOk: true);
        Assert.Equal("RUNNING", stRunning);

        // Log parser + pydevd noise classifier
        var noiseEntry = KaggleConnectorService.ParseLogLine(
            "{\"stream_name\":\"stderr\",\"time\":7.65,\"data\":\"0.00s - Debugger warning: It seems that frozen modules are being used\\n\"}");
        Assert.NotNull(noiseEntry);
        Assert.True(noiseEntry!.IsNoise);

        var trainEntry = KaggleConnectorService.ParseLogLine(
            ",{\"stream_name\":\"stdout\",\"time\":42.1,\"data\":\"Epoch 1/5 gold_val_auc=0.8584\\n\"}");
        Assert.NotNull(trainEntry);
        Assert.False(trainEntry!.IsNoise);
        Assert.Contains("42.1s OUT", trainEntry.Formatted);
        Assert.Contains("gold_val_auc=0.8584", trainEntry.Formatted);
    }

    [Fact]
    public async Task TelemetrySampler_SamplesWin32MemoryAndTopProcessesCleanly()
    {
        var sampler = new TelemetrySampler();
        var s = await sampler.SampleAsync(allowGpuProbe: false);
        Assert.True(s.RamTotalGb > 0);
        Assert.InRange(s.RamPercent, 0, 100);
        Assert.InRange(s.CpuPercent, 0, 100);

        var top = TelemetrySampler.GetTopRamProcesses(3);
        Assert.NotEmpty(top);
        Assert.True(top[0].WorkingSetMb > 0);
    }

    [Fact]
    public void ToolchainInspectorService_MasksSensitiveEnvironmentVariables()
    {
        var orig = Environment.GetEnvironmentVariable("DEVCTL_TEST_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("DEVCTL_TEST_API_KEY", "super_secret_value_12345");
            var vault = ToolchainInspectorService.InspectEnvironmentVault();
            var match = vault.FirstOrDefault(e => e.Name.Equals("DEVCTL_TEST_API_KEY", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(match);
            Assert.True(match!.IsSensitive);
            Assert.DoesNotContain("super_secret_value_12345", match.ValueRedacted);
            Assert.Contains("redacted", match.ValueRedacted, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEVCTL_TEST_API_KEY", orig);
        }
    }

    [Fact]
    public async Task ProjectScaffolder_WritesMlTunedRuffTomlForPythonProjects()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "devctl_scaf_ruff_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var scaffolder = new ProjectScaffolder();
            var (ok, target, _) = await scaffolder.CreateProjectAsync(tempRoot, "ml-demo", "python-ml", "personal");
            Assert.True(ok);
            var ruffToml = Path.Combine(target, "ruff.toml");
            Assert.True(File.Exists(ruffToml));
            var content = await File.ReadAllTextAsync(ruffToml);
            Assert.Contains("select = [\"E\", \"F\", \"I\", \"W\", \"B\"]", content);
            Assert.Contains("\"B905\"", content);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                foreach (var f in Directory.EnumerateFiles(tempRoot, "*", SearchOption.AllDirectories))
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }
}
