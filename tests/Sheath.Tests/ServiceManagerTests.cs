using System.Security.Cryptography;
using System.Text;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Orchestration;
using Sheath.Platform;

namespace Sheath.Tests;

public sealed class ServiceManagerTests : IDisposable
{
    private readonly SheathPaths _paths;
    private readonly string _tempRoot;

    public ServiceManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-sm-test-{Guid.NewGuid():N}");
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
    [InlineData(null, null)]
    [InlineData("a.json", "dir")]
    public async Task InstallAsync_InvalidConfigFlags_ThrowsExitCode2(
        string? configFile,
        string? configDir
    )
    {
        var platform = new FakeServicePlatform();
        var manager = CreateManager(platform);

        CliCommandException ex = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.InstallAsync(
                new ServiceInstallCommandRequest(configFile, configDir),
                TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(ExitCodes.InvalidArguments, ex.ExitCode);
        Assert.Empty(platform.Calls);
    }

    [Fact]
    public async Task InstallAsync_ConfigCheckFails_ThrowsExitCode3WithoutInstallingOrSavingManifest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SeedManagedCoreAsync(_paths, "1.14.5", ct);
        string configPath = await CreateConfigFileAsync("bad.json", ct);

        var platform = new FakeServicePlatform();
        var runner = new FakeProcessRunner(new ProcessResult(1, string.Empty, "invalid config"));
        var manager = CreateManager(platform, runner: runner);

        CliCommandException ex = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.InstallAsync(new ServiceInstallCommandRequest(ConfigFilePath: configPath), ct)
        );

        Assert.Equal(ExitCodes.ConfigCheckFailed, ex.ExitCode);
        Assert.Empty(platform.Calls);
        Assert.False(File.Exists(_paths.SystemServiceManifestPath));
    }

    [Fact]
    public async Task InstallAsync_UnderSudo_ResolvesCallerPathsAndSavesEffectiveConfigPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var callerPaths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "caller-data"),
            configRoot: Path.Combine(_tempRoot, "caller-config")
        );
        (string callerBinary, string callerSha) = await SeedManagedCoreAsync(callerPaths, "1.14.6", ct);
        string configPath = await CreateConfigFileAsync("system.json", ct);
        string mirroredPath = Path.Combine(_paths.SystemConfigDir, "system.json");

        var platform = new FakeServicePlatform { EffectiveConfigPathOverride = mirroredPath };
        var manager = CreateManager(
            platform,
            processPlatform: new FakeProcessPlatform(isSudo: true, callerPaths: callerPaths)
        );

        ServiceInstallResult result = await manager.InstallAsync(
            new ServiceInstallCommandRequest(ConfigFilePath: configPath, NoEnable: true),
            ct
        );

        Assert.Equal(callerBinary, platform.LastInstallRequest?.CoreBinaryPath);
        Assert.False(platform.LastInstallRequest?.Enable);
        Assert.Equal(callerSha, result.CoreSha256);
        Assert.Equal(mirroredPath, result.ConfigPath);

        var store = new ServiceManifestStore(_paths);
        ServiceManifestDto? saved = await store.LoadAsync(ct);
        Assert.NotNull(saved);
        Assert.Equal("1.14.6", saved.CoreVersion);
        Assert.Equal(callerSha, saved.CoreSha256);
        Assert.Equal(mirroredPath, saved.ConfigPath);
    }

    [Fact]
    public async Task Operations_WhenNotInstalled_ThrowServiceUnavailable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var platform = new FakeServicePlatform();
        var manager = CreateManager(platform);

        CliCommandException stopEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.StopAsync(TimeSpan.FromSeconds(5), false, false, ct)
        );
        Assert.Equal(ExitCodes.ServiceUnavailable, stopEx.ExitCode);
        Assert.Equal(ServiceManager.FormatInstallFirstHint(), stopEx.Hint);

        CliCommandException removeEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.RemoveAsync(ct)
        );
        Assert.Equal(ExitCodes.ServiceUnavailable, removeEx.ExitCode);

        platform.SetInstalled(true);
        await manager.StopAsync(
            TimeSpan.FromSeconds(10),
            noWait: true,
            force: true,
            ct
        );
        Assert.Contains("stop:10:True:True", platform.Calls);
    }

    [Fact]
    public async Task StartAndRestart_ValidateSystemConfigFailure_ThrowsExitCode3()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string binaryPath, string sha) = await SeedManagedCoreAsync(_paths, "1.14.5", ct);
        string configDir = Path.Combine(_tempRoot, "confdir");
        Directory.CreateDirectory(configDir);

        var platform = new FakeServicePlatform();
        platform.SetInstalled(true);
        await new ServiceManifestStore(_paths).SaveAsync(
            new ServiceManifestDto
            {
                CoreVersion = "1.14.5",
                CoreSha256 = sha,
                CoreBinaryPath = binaryPath,
                ConfigPath = configDir,
                IsConfigDirectory = true,
                WorkingDirectory = _paths.SystemDefaultStateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var runner = new FakeProcessRunner(new ProcessResult(1, string.Empty, "check failed"));
        var manager = CreateManager(platform, runner: runner);

        CliCommandException startEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.StartAsync(TimeSpan.FromSeconds(30), false, ct)
        );
        Assert.Equal(ExitCodes.ConfigCheckFailed, startEx.ExitCode);

        CliCommandException restartEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.RestartAsync(TimeSpan.FromSeconds(30), false, ct)
        );
        Assert.Equal(ExitCodes.ConfigCheckFailed, restartEx.ExitCode);
        Assert.DoesNotContain(platform.Calls, c => c.StartsWith("start:", StringComparison.Ordinal));
        Assert.DoesNotContain(platform.Calls, c => c.StartsWith("restart:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartRestartAndStatus_DetectSha256DriftAgainstUserActiveCore()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string oldBinary, string oldSha) = await SeedManagedCoreAsync(_paths, "1.14.5", ct);
        await SeedManagedCoreAsync(_paths, "1.14.6", ct);
        string configPath = await CreateConfigFileAsync("config.json", ct);

        var platform = new FakeServicePlatform();
        platform.SetInstalled(true);
        await new ServiceManifestStore(_paths).SaveAsync(
            new ServiceManifestDto
            {
                CoreVersion = "1.14.5",
                CoreSha256 = oldSha,
                CoreBinaryPath = oldBinary,
                ConfigPath = configPath,
                IsConfigDirectory = false,
                WorkingDirectory = _paths.SystemDefaultStateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var manager = CreateManager(platform);

        ServiceControlResult startResult = await manager.StartAsync(
            TimeSpan.FromSeconds(15),
            noWait: false,
            ct
        );
        Assert.NotNull(startResult.Drift);
        Assert.Contains("Core drift detected", startResult.Drift.WarningMessage, StringComparison.Ordinal);

        ServiceControlResult restartResult = await manager.RestartAsync(
            TimeSpan.FromSeconds(15),
            noWait: true,
            ct
        );
        Assert.NotNull(restartResult.Drift);

        ServiceStatusResult statusResult = await manager.GetStatusAsync(ct);
        Assert.NotNull(statusResult.Drift);
        Assert.Equal("1.14.6", statusResult.Drift.ActiveCoreVersion);
        Assert.Equal("active", statusResult.Status.ActiveState);
    }

    [Fact]
    public async Task RemoveAsync_CallsPlatformDeletesManifestAndCleansEmptyConfigDirs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string binaryPath, string sha) = await SeedManagedCoreAsync(_paths, "1.14.5", ct);
        string configPath = await CreateConfigFileAsync("config.json", ct);
        Directory.CreateDirectory(_paths.SystemConfigDir);

        var platform = new FakeServicePlatform();
        platform.SetInstalled(true);
        var manifestStore = new ServiceManifestStore(_paths);
        await manifestStore.SaveAsync(
            new ServiceManifestDto
            {
                CoreVersion = "1.14.5",
                CoreSha256 = sha,
                CoreBinaryPath = binaryPath,
                ConfigPath = configPath,
                IsConfigDirectory = false,
                WorkingDirectory = _paths.SystemDefaultStateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var manager = CreateManager(platform);
        await manager.RemoveAsync(ct);

        Assert.Contains("remove", platform.Calls);
        Assert.False(File.Exists(_paths.SystemServiceManifestPath));
        Assert.False(Directory.Exists(_paths.SystemConfigDir));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_paths.SystemConfigDir)!));
    }

    [Fact]
    public void FormatInstallFirstHint_AdaptsToPlatformAndWindowsNativeSudo()
    {
        string linuxHint = ServiceManager.FormatInstallFirstHint(
            isWindows: false,
            windowsNativeSudoEnabled: false
        );
        Assert.Equal(
            "Run 'sudo sheath service install (-c <file> | -C <dir>)' first.",
            linuxHint
        );

        string winSudoHint = ServiceManager.FormatInstallFirstHint(
            isWindows: true,
            windowsNativeSudoEnabled: true
        );
        Assert.Contains(
            "sudo sheath service install (-c <file> | -C <dir>)",
            winSudoHint,
            StringComparison.Ordinal
        );
        Assert.Contains("Administrator", winSudoHint, StringComparison.Ordinal);

        string winNoSudoHint = ServiceManager.FormatInstallFirstHint(
            isWindows: true,
            windowsNativeSudoEnabled: false
        );
        Assert.DoesNotContain("sudo", winNoSudoHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "sheath service install (-c <file> | -C <dir>)",
            winNoSudoHint,
            StringComparison.Ordinal
        );
        Assert.Contains("Administrator", winNoSudoHint, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatCoreDriftWarning_AdaptsToPlatformAndWindowsNativeSudo()
    {
        const string serviceSha = "111111111111aaaa";
        const string activeSha = "222222222222bbbb";

        string linuxWarning = ServiceManager.FormatCoreDriftWarning(
            serviceSha,
            activeSha,
            "/etc/sheath/config/config.json",
            isConfigDirectory: false,
            isWindows: false,
            windowsNativeSudoEnabled: false
        );
        Assert.Equal(
            "Core drift detected: system service is locked to SHA-256 111111111111, "
            + "while active core is 222222222222. "
            + "Re-run 'sudo sheath service install -c /etc/sheath/config/config.json' to update.",
            linuxWarning
        );

        string winSudoWarning = ServiceManager.FormatCoreDriftWarning(
            serviceSha,
            activeSha,
            @"C:\ProgramData\sheath\config",
            isConfigDirectory: true,
            isWindows: true,
            windowsNativeSudoEnabled: true
        );
        Assert.Contains("Core drift detected", winSudoWarning, StringComparison.Ordinal);
        Assert.Contains(
            @"sudo sheath service install -C C:\ProgramData\sheath\config",
            winSudoWarning,
            StringComparison.Ordinal
        );
        Assert.Contains("Administrator", winSudoWarning, StringComparison.Ordinal);

        string winNoSudoWarning = ServiceManager.FormatCoreDriftWarning(
            serviceSha,
            activeSha,
            @"C:\ProgramData\sheath\config\config.json",
            isConfigDirectory: false,
            isWindows: true,
            windowsNativeSudoEnabled: false
        );
        Assert.Contains("Core drift detected", winNoSudoWarning, StringComparison.Ordinal);
        Assert.DoesNotContain("sudo", winNoSudoWarning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            @"sheath service install -c C:\ProgramData\sheath\config\config.json",
            winNoSudoWarning,
            StringComparison.Ordinal
        );
        Assert.Contains("Administrator", winNoSudoWarning, StringComparison.Ordinal);
    }

    private ServiceManager CreateManager(
        FakeServicePlatform platform,
        IProcessRunner? runner = null,
        IProcessPlatform? processPlatform = null
    )
    {
        IProcessRunner effectiveRunner =
            runner ?? new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty));
        return new ServiceManager(
            _paths,
            processPlatform ?? new FakeProcessPlatform(isSudo: false),
            platform,
            new ServiceManifestStore(_paths),
            new SingBoxConfigChecker(effectiveRunner),
            new CoreLocator(_paths, pathOverride: string.Empty, defaultCandidatesOverride: [])
        );
    }

    private async Task<string> CreateConfigFileAsync(string name, CancellationToken ct)
    {
        string path = Path.Combine(_tempRoot, name);
        await File.WriteAllTextAsync(path, "{}", ct);
        return path;
    }

    internal static async Task<(string BinaryPath, string Sha256)> SeedManagedCoreAsync(
        SheathPaths paths,
        string version,
        CancellationToken ct
    )
    {
        string versionDir = paths.GetCoreVersionDir(version);
        Directory.CreateDirectory(versionDir);

        string binaryPath = paths.GetCoreVersionBinaryPath(version);
        byte[] bytes = Encoding.UTF8.GetBytes($"sing-box-{version}");
        await File.WriteAllBytesAsync(binaryPath, bytes, ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                binaryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var store = new CoreStore(paths);
        await store.CommitInstallAsync(version, sha256, ct: ct);
        return (binaryPath, sha256);
    }
}

internal sealed class FakeProcessPlatform(bool isSudo, SheathPaths? callerPaths = null)
    : IProcessPlatform
{
    public bool IsSudoInvocation() => isSudo;

    public void EnsureNotSudoInvocation()
    {
        if (isSudo)
        {
            throw new CliCommandException(
                ExitCodes.PermissionDenied,
                "This operation cannot be run under sudo or doas."
            );
        }
    }

    public SheathPaths ResolveCallerPaths(SheathPaths defaultPaths) =>
        callerPaths ?? defaultPaths;

    public void EnsureStateDirectoryWritable(string stateDir)
    {
    }

    public Task<int> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct = default
    ) => Task.FromResult(0);
}

internal sealed class FakeServicePlatform : IServicePlatform
{
    private bool _installed;
    public List<string> Calls { get; } = [];
    public ServiceInstallRequest? LastInstallRequest { get; private set; }
    public IReadOnlyList<string> InstallWarnings { get; set; } = [];
    public string? EffectiveConfigPathOverride { get; set; }
    public int RestartCount { get; set; }
    public int LogsExitCode { get; set; }

    public bool IsUnitInstalled() => _installed;

    public Task<ServiceInstallOutcome> InstallAsync(
        ServiceInstallRequest request,
        CancellationToken ct = default
    )
    {
        Calls.Add("install");
        LastInstallRequest = request;
        _installed = true;
        return Task.FromResult(
            new ServiceInstallOutcome(
                UnitFilePath: "/tmp/system/sheath.service",
                EffectiveBinaryPath: request.CoreBinaryPath,
                EffectiveConfigPath: EffectiveConfigPathOverride ?? request.ConfigPath,
                EffectiveStateDirectory: request.StateDirectory ?? "/tmp/state",
                Enabled: request.Enable,
                Warnings: InstallWarnings
            )
        );
    }

    public Task RemoveAsync(CancellationToken ct = default)
    {
        Calls.Add("remove");
        _installed = false;
        return Task.CompletedTask;
    }

    public Task StartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        Calls.Add($"start:{(int)timeout.TotalSeconds}:{noWait}");
        return Task.CompletedTask;
    }

    public Task StopAsync(
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    )
    {
        Calls.Add($"stop:{(int)timeout.TotalSeconds}:{noWait}:{force}");
        return Task.CompletedTask;
    }

    public Task RestartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        Calls.Add($"restart:{(int)timeout.TotalSeconds}:{noWait}");
        return Task.CompletedTask;
    }

    public Task<ServiceStatusInfo> GetStatusAsync(CancellationToken ct = default)
    {
        Calls.Add("status");
        return Task.FromResult(
            new ServiceStatusInfo(
                _installed,
                "loaded",
                "active",
                "running",
                "enabled",
                4242,
                "2026-12-15 10:00:00 UTC",
                RestartCount
            )
        );
    }

    public Task<int> StreamLogsAsync(
        bool follow,
        int lines,
        CancellationToken ct = default
    )
    {
        Calls.Add($"logs:{follow}:{lines}");
        return Task.FromResult(LogsExitCode);
    }

    public void SetInstalled(bool installed) => _installed = installed;
}