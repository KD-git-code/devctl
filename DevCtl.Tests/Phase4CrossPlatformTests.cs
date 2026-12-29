using DevCtl.Core.Platform;
using Xunit;

namespace DevCtl.Tests;

public sealed class Phase4CrossPlatformTests
{
    [Fact]
    public void ParseLinuxProcMemInfo_ParsesRealisticUbuntuSampleAccurately()
    {
        const string sample = """
            MemTotal:       16384000 kB
            MemFree:         2048000 kB
            MemAvailable:    6144000 kB
            Buffers:          512000 kB
            Cached:          3584000 kB
            SwapCached:            0 kB
            SwapTotal:       4194304 kB
            SwapFree:        3145728 kB
            """;

        var snap = PlatformEnv.ParseLinuxProcMemInfo(sample);

        double kbPerGb = 1024.0 * 1024.0;
        double expectedRamTotal = Math.Round(16384000 / kbPerGb, 2);
        double expectedRamUsed = Math.Round((16384000 - 6144000) / kbPerGb, 2);
        double expectedRamPct = Math.Round(100.0 * expectedRamUsed / expectedRamTotal, 1);

        double expectedCommitTotal = Math.Round((16384000 + 4194304) / kbPerGb, 2);
        double expectedCommitUsed = Math.Round(((16384000 + 4194304) - (6144000 + 3145728)) / kbPerGb, 2);
        double expectedCommitPct = Math.Round(100.0 * expectedCommitUsed / expectedCommitTotal, 1);

        Assert.Equal(expectedRamTotal, snap.RamTotalGb);
        Assert.Equal(expectedRamUsed, snap.RamUsedGb);
        Assert.Equal(expectedRamPct, snap.RamUsedPercent);
        Assert.Equal(expectedCommitTotal, snap.CommitTotalGb);
        Assert.Equal(expectedCommitUsed, snap.CommitUsedGb);
        Assert.Equal(expectedCommitPct, snap.CommitUsedPercent);
    }

    [Fact]
    public void ParseLinuxProcStatCpu_AndComputeCpuDeltaPercent_CalculatesExactBusyDelta()
    {
        const string snap1 = """
            cpu  1000 100 500 8000 400 0 0 0 0 0
            cpu0 500 50 250 4000 200 0 0 0 0 0
            """;
        const string snap2 = """
            cpu  1150 100 550 8150 450 0 0 0 0 0
            cpu0 575 50 275 4075 225 0 0 0 0 0
            """;

        var t1 = PlatformEnv.ParseLinuxProcStatCpu(snap1);
        var t2 = PlatformEnv.ParseLinuxProcStatCpu(snap2);

        Assert.NotNull(t1);
        Assert.NotNull(t2);
        Assert.Equal(10000UL, t1!.TotalTicks);
        Assert.Equal(8400UL, t1.IdleTicks);
        Assert.Equal(10400UL, t2!.TotalTicks);
        Assert.Equal(8600UL, t2.IdleTicks);

        // Delta total = 400, delta idle = 200 -> busy = 200 / 400 = 50.0%
        Assert.Equal(50.0, PlatformEnv.ComputeCpuDeltaPercent(t1, t2));
        // Equal or regressed snapshot returns 0
        Assert.Equal(0.0, PlatformEnv.ComputeCpuDeltaPercent(t2, t1));
    }

    [Theory]
    [InlineData("/run/user/1000", "tmpfs", true)]
    [InlineData("/snap/core22", "squashfs", true)]
    [InlineData("/var/lib/docker/overlay2/abc", "overlay", true)]
    [InlineData("/boot/efi", "vfat", true)]
    [InlineData("/dev/shm", "tmpfs", true)]
    [InlineData("/", "ext4", false)]
    [InlineData("/home", "btrfs", false)]
    [InlineData("/mnt/ssd", "ext4", false)]
    public void IsVirtualLinuxMount_ClassifiesVirtualAndPhysicalMountsCorrectly(
        string mountPoint,
        string driveFormat,
        bool expectedVirtual)
    {
        Assert.Equal(expectedVirtual, PlatformEnv.IsVirtualLinuxMount(mountPoint, driveFormat));
    }

    [Fact]
    public void ResolveDataDirectory_RespectsOverrideXdgAndDefaultLinuxHome()
    {
        var customDir = Path.Combine(Path.GetTempPath(), "devctl-custom-data-dir");
        Assert.Equal(Path.GetFullPath(customDir), PlatformEnv.ResolveDataDirectory(envDataDirOverride: customDir));

        var xdg = Path.Combine(Path.GetTempPath(), "xdg-data");
        Assert.Equal(Path.Combine(xdg, "devctl"), PlatformEnv.ResolveDataDirectory(envDataDirOverride: "", forceLinux: true, xdgDataHome: xdg));

        var fakeHome = Path.Combine(Path.GetTempPath(), "fake-home");
        Assert.Equal(
            Path.Combine(fakeHome, ".local", "share", "devctl"),
            PlatformEnv.ResolveDataDirectory(envDataDirOverride: "", forceLinux: true, xdgDataHome: "", homeOverride: fakeHome));
    }

    [Fact]
    public void VenvPaths_ResolveCorrectlyForWindowsAndPosix()
    {
        var tempVenv = Path.Combine(Path.GetTempPath(), $"devctl_venv_{Guid.NewGuid():N}");
        try
        {
            var posixSite = Path.Combine(tempVenv, "lib", "python3.12", "site-packages");
            Directory.CreateDirectory(posixSite);
            var posixBin = Path.Combine(tempVenv, "bin");
            Directory.CreateDirectory(posixBin);
            var posixPy = Path.Combine(posixBin, "python");
            File.WriteAllText(posixPy, "");

            // Windows layout
            Assert.Equal(
                Path.Combine(tempVenv, "Scripts", "python.exe"),
                PlatformEnv.GetVenvPythonPath(tempVenv, forceWindows: true));
            Assert.Equal(
                Path.Combine(tempVenv, "Lib", "site-packages"),
                PlatformEnv.GetVenvSitePackagesDir(tempVenv, forceWindows: true));

            // POSIX layout
            Assert.Equal(
                posixPy,
                PlatformEnv.GetVenvPythonPath(tempVenv, forceWindows: false));
            Assert.Equal(
                posixSite,
                PlatformEnv.GetVenvSitePackagesDir(tempVenv, forceWindows: false));
        }
        finally
        {
            if (Directory.Exists(tempVenv))
                Directory.Delete(tempVenv, recursive: true);
        }
    }
}
