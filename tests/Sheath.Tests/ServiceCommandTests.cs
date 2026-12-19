using System.CommandLine;
using Sheath.Cli;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class ServiceCommandTests : IDisposable
{
    private readonly SheathPaths _paths;
    private readonly string _tempRoot;

    public ServiceCommandTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-svc-cmd-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"),
            systemScopeLibDir: Path.Combine(_tempRoot, "sys-lib"),
            systemSystemdUnitPath: Path.Combine(_tempRoot, "etc-systemd", "sheath.service"),
            systemDefaultStateDir: Path.Combine(_tempRoot, "var-lib-sheath"),
            systemScopeLibexecDir: Path.Combine(_tempRoot, "sys-libexec"),
            systemConfigDir: Path.Combine(_tempRoot, "etc-sheath", "config")
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("service", "install")]
    [InlineData("service", "install", "-c", "a.json", "-C", "dir")]
    [InlineData("service", "start", "--timeout", "0")]
    [InlineData("service", "logs", "-n", "0")]
    public async Task ServiceCommands_InvalidArguments_ReturnExitCode2(params string[] args)
    {
        (int exitCode, _, string stderr) = await InvokeAsync(
            args,
            new FakeServicePlatform()
        );

        Assert.Equal(ExitCodes.InvalidArguments, exitCode);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
    }

    [Fact]
    public async Task ServiceInstall_PreflightFailureReturnsExit3_AndSuccessPrintsSummaryAndWarnings()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await TestCoreSeeder.SeedManagedCoreAsync(_paths, "1.14.5", ct: ct);
        string configPath = Path.Combine(_tempRoot, "config.json");
        await File.WriteAllTextAsync(configPath, "{}", ct);

        var platform = new FakeServicePlatform();
        (int failCode, _, string failErr) = await InvokeAsync(
            ["service", "install", "-c", configPath],
            platform,
            runner: new FakeProcessRunner(new ProcessResult(1, string.Empty, "syntax error"))
        );
        Assert.Equal(ExitCodes.ConfigCheckFailed, failCode);
        Assert.Contains("Configuration check failed", failErr, StringComparison.Ordinal);

        platform.InstallWarnings = ["SELinux permissive warning"];
        (int okCode, string okOut, string okErr) = await InvokeAsync(
            ["service", "install", "-c", configPath, "--no-enable"],
            platform
        );

        Assert.Equal(ExitCodes.Success, okCode);
        Assert.Contains("OK: Installed system service", okOut, StringComparison.Ordinal);
        Assert.Contains("Enabled: no", okOut, StringComparison.Ordinal);
        Assert.Contains("WARN: SELinux permissive warning", okErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServiceRemove_RequiresYesWhenNonInteractive_AndDeletesWhenConfirmed()
    {
        var platform = new FakeServicePlatform();
        platform.SetInstalled(true);

        (int noYesCode, _, string noYesErr) = await InvokeAsync(
            ["service", "remove"],
            platform,
            isInputRedirected: true
        );
        Assert.Equal(ExitCodes.InvalidArguments, noYesCode);
        Assert.Contains("--yes", noYesErr, StringComparison.Ordinal);
        Assert.True(platform.IsUnitInstalled());

        (int yesCode, string yesOut, _) = await InvokeAsync(
            ["service", "remove", "-y"],
            platform,
            isInputRedirected: true
        );
        Assert.Equal(ExitCodes.Success, yesCode);
        Assert.Contains("OK: Removed system service", yesOut, StringComparison.Ordinal);
        Assert.False(platform.IsUnitInstalled());

        (int missingCode, _, _) = await InvokeAsync(
            ["service", "remove", "-y"],
            platform,
            isInputRedirected: true
        );
        Assert.Equal(ExitCodes.ServiceUnavailable, missingCode);
    }

    [Fact]
    public async Task ServiceStartStopRestart_ForwardFlagsAndWarnOnDrift()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string oldBin, string oldSha) = await TestCoreSeeder.SeedManagedCoreAsync(_paths, "1.14.5", "sing-box-1.14.5", ct: ct);
        await TestCoreSeeder.SeedManagedCoreAsync(_paths, "1.14.6", "sing-box-1.14.6", ct: ct);
        string configPath = Path.Combine(_tempRoot, "config.json");
        await File.WriteAllTextAsync(configPath, "{}", ct);

        var platform = new FakeServicePlatform();
        platform.SetInstalled(true);
        await new ServiceManifestStore(_paths).SaveAsync(
            new ServiceManifestDto
            {
                CoreVersion = "1.14.5",
                CoreSha256 = oldSha,
                CoreBinaryPath = oldBin,
                ConfigPath = configPath,
                IsConfigDirectory = false,
                WorkingDirectory = _paths.SystemDefaultStateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        (int startCode, string startOut, string startErr) = await InvokeAsync(
            ["service", "start", "--timeout", "12", "--no-wait"],
            platform
        );
        Assert.Equal(ExitCodes.Success, startCode);
        Assert.Contains("OK:", startOut, StringComparison.Ordinal);
        Assert.Contains("Core drift detected", startErr, StringComparison.Ordinal);
        Assert.Contains("start:12:True", platform.Calls);

        (int restartCode, string restartOut, string restartErr) = await InvokeAsync(
            ["service", "restart", "--timeout", "20"],
            platform
        );
        Assert.Equal(ExitCodes.Success, restartCode);
        Assert.Contains("OK:", restartOut, StringComparison.Ordinal);
        Assert.Contains("Core drift detected", restartErr, StringComparison.Ordinal);
        Assert.Contains("restart:20:False", platform.Calls);

        (int stopCode, string stopOut, _) = await InvokeAsync(
            ["service", "stop", "--timeout", "10", "--no-wait", "--force"],
            platform
        );
        Assert.Equal(ExitCodes.Success, stopCode);
        Assert.Contains("OK:", stopOut, StringComparison.Ordinal);
        Assert.Contains("stop:10:True:True", platform.Calls);
    }

    [Fact]
    public async Task ServiceStatus_DefaultAndVerboseModes_RenderOutputRestartsAndWarnings()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string oldBin, string oldSha) = await TestCoreSeeder.SeedManagedCoreAsync(_paths, "1.14.5", "sing-box-1.14.5", ct: ct);
        await TestCoreSeeder.SeedManagedCoreAsync(_paths, "1.14.6", "sing-box-1.14.6", ct: ct);
        string configPath = Path.Combine(_tempRoot, "config.json");
        await File.WriteAllTextAsync(configPath, "{}", ct);

        var platform = new FakeServicePlatform { RestartCount = 2 };
        platform.SetInstalled(true);
        await new ServiceManifestStore(_paths).SaveAsync(
            new ServiceManifestDto
            {
                CoreVersion = "1.14.5",
                CoreSha256 = oldSha,
                CoreBinaryPath = oldBin,
                ConfigPath = configPath,
                IsConfigDirectory = false,
                WorkingDirectory = _paths.SystemDefaultStateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        (int panelCode, string panelOut, string panelErr) = await InvokeAsync(
            ["service", "status"],
            platform
        );
        Assert.Equal(ExitCodes.Success, panelCode);
        Assert.Contains("active (running)", panelOut, StringComparison.Ordinal);
        Assert.Contains("Restarts", panelOut, StringComparison.Ordinal);
        Assert.Contains("1.14.5 (drift detected)", panelOut, StringComparison.Ordinal);
        Assert.Contains("restarted 2", panelErr, StringComparison.Ordinal);
        Assert.Contains("Core drift detected", panelErr, StringComparison.Ordinal);

        (int treeCode, string treeOut, string treeErr) = await InvokeAsync(
            ["service", "status", "--verbose"],
            platform
        );
        Assert.Equal(ExitCodes.Success, treeCode);
        Assert.Contains("sheath.service (system)", treeOut, StringComparison.Ordinal);
        Assert.Contains("Runtime", treeOut, StringComparison.Ordinal);
        Assert.Contains("ActiveState: active", treeOut, StringComparison.Ordinal);
        Assert.Contains("Restarts: 2", treeOut, StringComparison.Ordinal);
        Assert.Contains("Drift: detected", treeOut, StringComparison.Ordinal);
        Assert.Contains("restarted 2", treeErr, StringComparison.Ordinal);
        Assert.Contains("Core drift detected", treeErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServiceStatus_WhenRestartCountIsNull_OmitsRestartsRowInPanelAndTree()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string bin, string sha) = await TestCoreSeeder.SeedManagedCoreAsync(_paths, "1.14.5", "sing-box-1.14.5", ct: ct);
        string configPath = Path.Combine(_tempRoot, "config.json");
        await File.WriteAllTextAsync(configPath, "{}", ct);

        var platform = new FakeServicePlatform { RestartCount = null };
        platform.SetInstalled(true);
        await new ServiceManifestStore(_paths).SaveAsync(
            new ServiceManifestDto
            {
                CoreVersion = "1.14.5",
                CoreSha256 = sha,
                CoreBinaryPath = bin,
                ConfigPath = configPath,
                IsConfigDirectory = false,
                WorkingDirectory = _paths.SystemDefaultStateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        (int panelCode, string panelOut, string panelErr) = await InvokeAsync(
            ["service", "status"],
            platform
        );
        Assert.Equal(ExitCodes.Success, panelCode);
        Assert.Contains("State", panelOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Restarts", panelOut, StringComparison.Ordinal);
        Assert.DoesNotContain("has restarted", panelErr, StringComparison.Ordinal);

        (int treeCode, string treeOut, string treeErr) = await InvokeAsync(
            ["service", "status", "--verbose"],
            platform
        );
        Assert.Equal(ExitCodes.Success, treeCode);
        Assert.Contains("Runtime", treeOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Restarts", treeOut, StringComparison.Ordinal);
        Assert.DoesNotContain("has restarted", treeErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServiceLogs_ForwardsFollowAndLinesAndExitCode()
    {
        var platform = new FakeServicePlatform { LogsExitCode = 0 };
        platform.SetInstalled(true);

        (int code, _, _) = await InvokeAsync(
            ["service", "logs", "-f", "-n", "25"],
            platform
        );

        Assert.Equal(ExitCodes.Success, code);
        Assert.Contains("logs:True:25", platform.Calls);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        string[] args,
        FakeServicePlatform servicePlatform,
        IProcessRunner? runner = null,
        bool isInputRedirected = true
    )
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected);
        var runtime = new SheathRuntime(
            paths: _paths,
            output: output,
            processRunner: runner ?? new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)),
            coreLocator: new CoreLocator(_paths, pathOverride: string.Empty, defaultCandidatesOverride: []),
            processPlatform: new FakeProcessPlatform(),
            servicePlatform: servicePlatform
        );

        RootCommand root = Program.BuildRootCommand(runtime, out _);
        int exitCode = await Program.InvokeAsync(
            root,
            args,
            output,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken
        );

        return (exitCode, stdout.ToString(), stderr.ToString());
    }
}
