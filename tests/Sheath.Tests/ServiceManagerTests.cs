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
            userSystemdUnitPath: Path.Combine(_tempRoot, "user-systemd", "sheath.service"),
            systemScopeLibexecDir: Path.Combine(_tempRoot, "sys-libexec")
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
    public async Task InstallAsync_DefaultsToUserForNonPrivileged_AndSystemForDirectRoot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string binaryPath, _) = await SeedManagedCoreAsync(_paths, "1.14.5", ct);
        string configPath = await CreateConfigFileAsync("config.json", ct);

        var userPlatform = new FakeServicePlatform();
        var userManager = CreateManager(
            userPlatform,
            processPlatform: new FakeProcessPlatform(isSudo: false),
            isPrivilegedProcess: () => false
        );

        ServiceInstallResult userResult = await userManager.InstallAsync(
            new ServiceInstallCommandRequest(ConfigFilePath: configPath),
            ct
        );
        Assert.Equal(ServiceScope.User, userResult.Scope);
        Assert.Equal(binaryPath, userPlatform.LastInstallRequest?.CoreBinaryPath);
        Assert.True(userPlatform.LastInstallRequest?.Enable);

        var rootPlatform = new FakeServicePlatform();
        var rootManager = CreateManager(
            rootPlatform,
            processPlatform: new FakeProcessPlatform(isSudo: false),
            isPrivilegedProcess: () => true
        );

        ServiceInstallResult rootResult = await rootManager.InstallAsync(
            new ServiceInstallCommandRequest(ConfigFilePath: configPath, NoEnable: true),
            ct
        );
        Assert.Equal(ServiceScope.System, rootResult.Scope);
        Assert.False(rootPlatform.LastInstallRequest?.Enable);
    }

    [Fact]
    public async Task InstallAsync_UserScopeUnderSudo_ThrowsExitCode4()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configPath = await CreateConfigFileAsync("config.json", ct);

        var platform = new FakeServicePlatform();
        var manager = CreateManager(
            platform,
            processPlatform: new FakeProcessPlatform(isSudo: true),
            isPrivilegedProcess: () => true
        );

        CliCommandException ex = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.InstallAsync(
                new ServiceInstallCommandRequest(ConfigFilePath: configPath, Scope: ServiceScope.User),
                ct
            )
        );

        Assert.Equal(ExitCodes.PermissionDenied, ex.ExitCode);
        Assert.Empty(platform.Calls);
    }

    [Fact]
    public async Task StartAsync_UserScopeUnderSudo_ThrowsExitCode4BeforeServiceUnavailable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var platform = new FakeServicePlatform();
        var manager = CreateManager(
            platform,
            processPlatform: new FakeProcessPlatform(isSudo: true),
            isPrivilegedProcess: () => true
        );

        CliCommandException ex = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.StartAsync(
                ServiceScope.User,
                TimeSpan.FromSeconds(5),
                noWait: false,
                ct
            )
        );
        Assert.Equal(ExitCodes.PermissionDenied, ex.ExitCode);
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
        Assert.False(File.Exists(_paths.UserServiceManifestPath));
    }

    [Fact]
    public async Task InstallAsync_UnderSudoSystemScope_ResolvesCallerPathsAndSavesManifest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var callerPaths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "caller-data"),
            configRoot: Path.Combine(_tempRoot, "caller-config")
        );
        (string callerBinary, string callerSha) = await SeedManagedCoreAsync(callerPaths, "1.14.6", ct);
        string configPath = await CreateConfigFileAsync("system.json", ct);

        var platform = new FakeServicePlatform();
        var manager = CreateManager(
            platform,
            processPlatform: new FakeProcessPlatform(isSudo: true, callerPaths: callerPaths),
            isPrivilegedProcess: () => true
        );

        ServiceInstallResult result = await manager.InstallAsync(
            new ServiceInstallCommandRequest(ConfigFilePath: configPath, Scope: ServiceScope.System),
            ct
        );

        Assert.Equal(ServiceScope.System, result.Scope);
        Assert.Equal(callerBinary, platform.LastInstallRequest?.CoreBinaryPath);
        Assert.Equal(callerSha, result.CoreSha256);

        var store = new ServiceManifestStore(_paths);
        ServiceManifestDto? saved = await store.LoadAsync(ServiceScope.System, ct);
        Assert.NotNull(saved);
        Assert.Equal("1.14.6", saved.CoreVersion);
        Assert.Equal(callerSha, saved.CoreSha256);
        Assert.Equal(configPath, saved.ConfigPath);
    }

    [Fact]
    public async Task ScopeResolution_ExplicitMissing_NeitherInstalled_BothInstalled_AndAutoDetect()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var platform = new FakeServicePlatform();
        var manager = CreateManager(platform);

        CliCommandException missingExplicit = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.StopAsync(ServiceScope.User, TimeSpan.FromSeconds(5), false, false, ct)
        );
        Assert.Equal(ExitCodes.ServiceUnavailable, missingExplicit.ExitCode);

        CliCommandException neitherInstalled = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.StopAsync(null, TimeSpan.FromSeconds(5), false, false, ct)
        );
        Assert.Equal(ExitCodes.ServiceUnavailable, neitherInstalled.ExitCode);

        platform.SetInstalled(ServiceScope.User, true);
        ServiceControlResult autoDetected = await manager.StopAsync(
            null,
            TimeSpan.FromSeconds(10),
            noWait: true,
            force: true,
            ct
        );
        Assert.Equal(ServiceScope.User, autoDetected.Scope);
        Assert.Contains("stop:User:10:True:True", platform.Calls);

        platform.SetInstalled(ServiceScope.System, true);
        CliCommandException conflict = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.StopAsync(null, TimeSpan.FromSeconds(5), false, false, ct)
        );
        Assert.Equal(ExitCodes.InvalidArguments, conflict.ExitCode);
    }

    [Fact]
    public async Task StartAndRestart_ConfigCheckFailure_ThrowsExitCode3WithoutCallingPlatform()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string binaryPath, string sha) = await SeedManagedCoreAsync(_paths, "1.14.5", ct);
        string configDir = Path.Combine(_tempRoot, "confdir");
        Directory.CreateDirectory(configDir);

        var platform = new FakeServicePlatform();
        platform.SetInstalled(ServiceScope.User, true);
        await new ServiceManifestStore(_paths).SaveAsync(
            new ServiceManifestDto
            {
                Scope = ServiceScope.User,
                CoreVersion = "1.14.5",
                CoreSha256 = sha,
                CoreBinaryPath = binaryPath,
                ConfigPath = configDir,
                IsConfigDirectory = true,
                WorkingDirectory = _paths.StateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var runner = new FakeProcessRunner(new ProcessResult(1, string.Empty, "check failed"));
        var manager = CreateManager(platform, runner: runner);

        CliCommandException startEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.StartAsync(null, TimeSpan.FromSeconds(30), false, ct)
        );
        Assert.Equal(ExitCodes.ConfigCheckFailed, startEx.ExitCode);

        CliCommandException restartEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            manager.RestartAsync(null, TimeSpan.FromSeconds(30), false, ct)
        );
        Assert.Equal(ExitCodes.ConfigCheckFailed, restartEx.ExitCode);
        Assert.Empty(platform.Calls);
    }

    [Fact]
    public async Task StartRestartAndStatus_DetectSha256DriftAgainstUserActiveCore()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string oldBinary, string oldSha) = await SeedManagedCoreAsync(_paths, "1.14.5", ct);
        await SeedManagedCoreAsync(_paths, "1.14.6", ct);
        string configPath = await CreateConfigFileAsync("config.json", ct);

        var platform = new FakeServicePlatform();
        platform.SetInstalled(ServiceScope.System, true);
        await new ServiceManifestStore(_paths).SaveAsync(
            new ServiceManifestDto
            {
                Scope = ServiceScope.System,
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
            ServiceScope.System,
            TimeSpan.FromSeconds(15),
            noWait: false,
            ct
        );
        Assert.NotNull(startResult.Drift);
        Assert.Contains("Core drift detected", startResult.Drift.WarningMessage, StringComparison.Ordinal);

        ServiceControlResult restartResult = await manager.RestartAsync(
            ServiceScope.System,
            TimeSpan.FromSeconds(15),
            noWait: true,
            ct
        );
        Assert.NotNull(restartResult.Drift);

        ServiceStatusResult statusResult = await manager.GetStatusAsync(ServiceScope.System, ct);
        Assert.NotNull(statusResult.Drift);
        Assert.Equal("1.14.6", statusResult.Drift.ActiveCoreVersion);
        Assert.Equal("active", statusResult.Status.ActiveState);
    }

    [Fact]
    public async Task RemoveAsync_CallsPlatformAndDeletesManifest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string binaryPath, string sha) = await SeedManagedCoreAsync(_paths, "1.14.5", ct);
        string configPath = await CreateConfigFileAsync("config.json", ct);

        var platform = new FakeServicePlatform();
        platform.SetInstalled(ServiceScope.User, true);
        var manifestStore = new ServiceManifestStore(_paths);
        await manifestStore.SaveAsync(
            new ServiceManifestDto
            {
                Scope = ServiceScope.User,
                CoreVersion = "1.14.5",
                CoreSha256 = sha,
                CoreBinaryPath = binaryPath,
                ConfigPath = configPath,
                IsConfigDirectory = false,
                WorkingDirectory = _paths.StateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var manager = CreateManager(platform);
        ServiceScope removed = await manager.RemoveAsync(null, ct);

        Assert.Equal(ServiceScope.User, removed);
        Assert.Contains("remove:User", platform.Calls);
        Assert.False(File.Exists(_paths.UserServiceManifestPath));
    }

    [Fact]
    public async Task CoreManagerCleanupAsync_ProtectsVersionReferencedByUserService()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SeedManagedCoreAsync(_paths, "1.14.0", ct);
        (string svcBin, string svcSha) = await SeedManagedCoreAsync(_paths, "1.14.1", ct);
        await SeedManagedCoreAsync(_paths, "1.14.2", ct);

        await new ServiceManifestStore(_paths).SaveAsync(
            new ServiceManifestDto
            {
                Scope = ServiceScope.User,
                CoreVersion = "1.14.1",
                CoreSha256 = svcSha,
                CoreBinaryPath = svcBin,
                ConfigPath = Path.Combine(_tempRoot, "config.json"),
                IsConfigDirectory = false,
                WorkingDirectory = _paths.StateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var coreManager = new CoreManager(
            _paths,
            new CoreStore(_paths),
            new SettingsStore(_paths),
            new CoreInspector(new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)))
        );

        CoreCleanupResult preview = await coreManager.CleanupAsync(dryRun: true, ct);
        Assert.Equal(["1.14.0"], preview.PlannedVersions);
        Assert.Equal(["1.14.1"], preview.SkippedVersions);

        CoreCleanupResult cleanup = await coreManager.CleanupAsync(dryRun: false, ct);
        Assert.Equal(["1.14.0"], cleanup.RemovedVersions);
        Assert.Equal(["1.14.1"], cleanup.SkippedVersions);
        Assert.True(Directory.Exists(_paths.GetCoreVersionDir("1.14.1")));
        Assert.False(Directory.Exists(_paths.GetCoreVersionDir("1.14.0")));
        Assert.True(Directory.Exists(_paths.GetCoreVersionDir("1.14.2")));
    }

    private ServiceManager CreateManager(
        FakeServicePlatform platform,
        IProcessRunner? runner = null,
        IProcessPlatform? processPlatform = null,
        Func<bool>? isPrivilegedProcess = null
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
            new CoreLocator(_paths, pathOverride: string.Empty, defaultCandidatesOverride: []),
            isPrivilegedProcess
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
    private readonly HashSet<ServiceScope> _installed = [];
    public List<string> Calls { get; } = [];
    public ServiceInstallRequest? LastInstallRequest { get; private set; }
    public IReadOnlyList<string> InstallWarnings { get; set; } = [];
    public int LogsExitCode { get; set; }

    public bool IsUnitInstalled(ServiceScope scope) => _installed.Contains(scope);

    public Task<ServiceInstallOutcome> InstallAsync(
        ServiceInstallRequest request,
        CancellationToken ct = default
    )
    {
        Calls.Add($"install:{request.Scope}");
        LastInstallRequest = request;
        _installed.Add(request.Scope);
        return Task.FromResult(
            new ServiceInstallOutcome(
                UnitFilePath: $"/tmp/{request.Scope}/sheath.service",
                EffectiveBinaryPath: request.CoreBinaryPath,
                EffectiveStateDirectory: request.StateDirectory ?? "/tmp/state",
                Enabled: request.Enable,
                Warnings: InstallWarnings
            )
        );
    }

    public Task RemoveAsync(ServiceScope scope, CancellationToken ct = default)
    {
        Calls.Add($"remove:{scope}");
        _installed.Remove(scope);
        return Task.CompletedTask;
    }

    public Task StartAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        Calls.Add($"start:{scope}:{(int)timeout.TotalSeconds}:{noWait}");
        return Task.CompletedTask;
    }

    public Task StopAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    )
    {
        Calls.Add($"stop:{scope}:{(int)timeout.TotalSeconds}:{noWait}:{force}");
        return Task.CompletedTask;
    }

    public Task RestartAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        Calls.Add($"restart:{scope}:{(int)timeout.TotalSeconds}:{noWait}");
        return Task.CompletedTask;
    }

    public Task<ServiceStatusInfo> GetStatusAsync(ServiceScope scope, CancellationToken ct = default)
    {
        Calls.Add($"status:{scope}");
        return Task.FromResult(
            new ServiceStatusInfo(
                scope,
                _installed.Contains(scope),
                "loaded",
                "active",
                "running",
                "enabled",
                4242,
                "2026-12-15 10:00:00 UTC"
            )
        );
    }

    public Task<int> StreamLogsAsync(
        ServiceScope scope,
        bool follow,
        int lines,
        CancellationToken ct = default
    )
    {
        Calls.Add($"logs:{scope}:{follow}:{lines}");
        return Task.FromResult(LogsExitCode);
    }

    public Task<IReadOnlyList<string>> ValidateSystemConfigAsync(
        string coreBinaryPath,
        string configPath,
        bool isConfigDirectory,
        string? workingDirectory,
        CancellationToken ct = default
    )
    {
        Calls.Add($"validate:{coreBinaryPath}");
        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    public void SetInstalled(ServiceScope scope, bool installed)
    {
        if (installed)
        {
            _installed.Add(scope);
        }
        else
        {
            _installed.Remove(scope);
        }
    }
}