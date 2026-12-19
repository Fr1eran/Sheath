using Sheath.Core;

namespace Sheath.Tests;

public sealed class SheathPathsTests
{
    [Fact]
    public void CreateForPlatform_LinuxDefaults_MatchRoadmapSection31Table5()
    {
        SheathPaths paths = SheathPaths.CreateForPlatform(isWindows: false);

        Assert.Equal("/usr/local/lib/sheath", paths.SystemScopeLibDir);
        Assert.Equal("/usr/local/libexec/sheath", paths.SystemScopeLibexecDir);
        Assert.Equal(
            Path.Combine("/usr/local/libexec/sheath", "sing-box"),
            paths.SystemServiceBinaryPath
        );
        Assert.Equal(
            Path.Combine("/usr/local/lib/sheath", "service-manifest.json"),
            paths.SystemServiceManifestPath
        );
        Assert.Equal("/etc/systemd/system/sheath.service", paths.SystemSystemdUnitPath);
        Assert.Equal("/var/lib/sheath", paths.SystemDefaultStateDir);
        Assert.Equal("/etc/sheath/config", paths.SystemConfigDir);
    }

    [Fact]
    public void CreateForPlatform_WindowsDefaults_MatchRoadmapSection31Table5()
    {
        const string programData = @"C:\ProgramData";
        SheathPaths paths = SheathPaths.CreateForPlatform(
            isWindows: true,
            programDataDir: programData
        );

        string expectedRoot = Path.Combine(programData, "sheath");
        string expectedBin = Path.Combine(expectedRoot, "bin");

        Assert.Equal(expectedRoot, paths.SystemScopeLibDir);
        Assert.Equal(expectedBin, paths.SystemScopeLibexecDir);
        Assert.Equal(
            Path.Combine(expectedBin, "sing-box.exe"),
            paths.SystemServiceBinaryPath
        );
        Assert.Equal(
            Path.Combine(expectedBin, SheathPaths.HostExecutableName),
            paths.SystemServiceHostBinaryPath
        );
        Assert.Equal("sheath-host.exe", SheathPaths.HostExecutableName);
        Assert.Equal(
            Path.Combine(expectedRoot, "service-manifest.json"),
            paths.SystemServiceManifestPath
        );
        Assert.Equal(
            Path.Combine(expectedRoot, "state"),
            paths.SystemDefaultStateDir
        );
        Assert.Equal(
            Path.Combine(expectedRoot, "config"),
            paths.SystemConfigDir
        );
    }

    [Fact]
    public void CreateForPlatform_WindowsCustomProgramData_MapsAllSystemPathsUnderCustomRoot()
    {
        const string customProgramData = @"D:\CustomProgramData";
        SheathPaths paths = SheathPaths.CreateForPlatform(
            isWindows: true,
            programDataDir: customProgramData
        );

        string expectedRoot = Path.Combine(customProgramData, "sheath");
        Assert.Equal(expectedRoot, paths.SystemScopeLibDir);
        Assert.Equal(Path.Combine(expectedRoot, "bin"), paths.SystemScopeLibexecDir);
        Assert.Equal(Path.Combine(expectedRoot, "bin", "sing-box.exe"), paths.SystemServiceBinaryPath);
        Assert.Equal(Path.Combine(expectedRoot, "bin", "sheath-host.exe"), paths.SystemServiceHostBinaryPath);
        Assert.Equal(Path.Combine(expectedRoot, "service-manifest.json"), paths.SystemServiceManifestPath);
        Assert.Equal(Path.Combine(expectedRoot, "state"), paths.SystemDefaultStateDir);
        Assert.Equal(Path.Combine(expectedRoot, "config"), paths.SystemConfigDir);
    }

    [Fact]
    public void CreateForPlatform_WindowsBlankProgramData_FallsBackToEnvironmentOrDefaultProgramData()
    {
        SheathPaths paths = SheathPaths.CreateForPlatform(
            isWindows: true,
            programDataDir: "   "
        );

        string envProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string expectedBase = string.IsNullOrWhiteSpace(envProgramData)
            ? @"C:\ProgramData"
            : envProgramData;
        string expectedRoot = Path.Combine(expectedBase, "sheath");

        Assert.Equal(expectedRoot, paths.SystemScopeLibDir);
        Assert.Equal(Path.Combine(expectedRoot, "bin"), paths.SystemScopeLibexecDir);
        Assert.Equal(Path.Combine(expectedRoot, "state"), paths.SystemDefaultStateDir);
        Assert.Equal(Path.Combine(expectedRoot, "config"), paths.SystemConfigDir);
    }

    [Fact]
    public void DefaultConstructor_MatchesCurrentOperatingSystem()
    {
        var paths = new SheathPaths();

        if (OperatingSystem.IsWindows())
        {
            string envProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string expectedBase = string.IsNullOrWhiteSpace(envProgramData)
                ? @"C:\ProgramData"
                : envProgramData;
            string expectedRoot = Path.Combine(expectedBase, "sheath");

            Assert.Equal(expectedRoot, paths.SystemScopeLibDir);
            Assert.Equal(Path.Combine(expectedRoot, "bin"), paths.SystemScopeLibexecDir);
            Assert.Equal(Path.Combine(expectedRoot, "bin", "sing-box.exe"), paths.SystemServiceBinaryPath);
            Assert.Equal(Path.Combine(expectedRoot, "bin", "sheath-host.exe"), paths.SystemServiceHostBinaryPath);
            Assert.Equal(Path.Combine(expectedRoot, "service-manifest.json"), paths.SystemServiceManifestPath);
            Assert.Equal(Path.Combine(expectedRoot, "state"), paths.SystemDefaultStateDir);
            Assert.Equal(Path.Combine(expectedRoot, "config"), paths.SystemConfigDir);
        }
        else
        {
            Assert.Equal("/usr/local/lib/sheath", paths.SystemScopeLibDir);
            Assert.Equal("/usr/local/libexec/sheath", paths.SystemScopeLibexecDir);
            Assert.Equal(Path.Combine("/usr/local/libexec/sheath", "sing-box"), paths.SystemServiceBinaryPath);
            Assert.Equal(Path.Combine("/usr/local/lib/sheath", "service-manifest.json"), paths.SystemServiceManifestPath);
            Assert.Equal("/etc/systemd/system/sheath.service", paths.SystemSystemdUnitPath);
            Assert.Equal("/var/lib/sheath", paths.SystemDefaultStateDir);
            Assert.Equal("/etc/sheath/config", paths.SystemConfigDir);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreateForPlatform_ExplicitOverrides_TakePrecedenceOverPlatformDefaults(bool isWindows)
    {
        SheathPaths paths = SheathPaths.CreateForPlatform(
            isWindows: isWindows,
            programDataDir: @"C:\ProgramData",
            systemScopeLibDir: "/custom/lib",
            systemScopeLibexecDir: "/custom/bin",
            systemSystemdUnitPath: "/custom/sheath.service",
            systemDefaultStateDir: "/custom/state",
            systemConfigDir: "/custom/config"
        );

        Assert.Equal("/custom/lib", paths.SystemScopeLibDir);
        Assert.Equal("/custom/bin", paths.SystemScopeLibexecDir);
        Assert.Equal("/custom/sheath.service", paths.SystemSystemdUnitPath);
        Assert.Equal("/custom/state", paths.SystemDefaultStateDir);
        Assert.Equal("/custom/config", paths.SystemConfigDir);
        Assert.Equal(Path.Combine("/custom/lib", "service-manifest.json"), paths.SystemServiceManifestPath);
        Assert.Equal(Path.Combine("/custom/bin", "sheath-host.exe"), paths.SystemServiceHostBinaryPath);
    }
}
