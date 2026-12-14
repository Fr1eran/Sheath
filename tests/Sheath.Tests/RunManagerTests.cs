using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sheath.Core;
using Sheath.Orchestration;
using Sheath.Platform;

namespace Sheath.Tests;

public sealed class RunManagerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SheathPaths _paths;
    private readonly CoreStore _coreStore;
    private readonly SettingsStore _settingsStore;
    private readonly ProfileStore _profileStore;

    public RunManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-rm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
        _coreStore = new CoreStore(_paths);
        _settingsStore = new SettingsStore(_paths);
        _profileStore = new ProfileStore(_paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_WhenSudoInvocation_ThrowsUnauthorizedAccess()
    {
        var platform = new FakeProcessPlatform { RejectSudoInvocation = true };
        RunManager manager = CreateRunManager(platform);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => manager.RunAsync(new RunRequest(), TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task RunAsync_WhenStateDirUnwritable_ThrowsUnauthorizedAccess()
    {
        var platform = new FakeProcessPlatform { RejectStateDirWritable = true };
        RunManager manager = CreateRunManager(platform);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => manager.RunAsync(new RunRequest(), TestContext.Current.CancellationToken)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_WhenAlreadyRunning_ThrowsBeforePendingConsumptionOrLogRotation(bool daemon)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configFile = await CreateDummyConfigFileAsync(ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await _coreStore.StagePendingAsync(CoreChannel.Stable, "1.14.1", ct);

        string logPath = _paths.GetRunLogFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        await File.WriteAllTextAsync(logPath, "existing-log-line\n", ct);

        await StoreHelper.SaveJsonAsync(
            _paths.GetRunStateFilePath(),
            new RunStateDto
            {
                SchemaVersion = 1,
                Pid = 9001,
                StartTimeTicks = 777,
                ConfigPath = configFile,
                StartedAtUtc = DateTimeOffset.UtcNow,
            },
            SheathJsonContext.Default.RunStateDto,
            ct: ct
        );

        var platform = new FakeProcessPlatform
        {
            ProbeResult = (777, 1024),
        };
        RunManager manager = CreateRunManager(platform);

        var ex = await Assert.ThrowsAsync<RuntimeAlreadyRunningException>(
            () => manager.RunAsync(new RunRequest(ConfigFilePath: configFile, Daemon: daemon), ct)
        );

        Assert.Equal(9001, ex.Pid);
        CoreManifestDto afterManifest = await _coreStore.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", afterManifest.Stable.PendingVersion);
        Assert.Equal("1.14.0", afterManifest.Stable.CurrentVersion);
        Assert.Equal("existing-log-line\n", await File.ReadAllTextAsync(logPath, ct));
    }

    [Fact]
    public async Task RunAsync_Foreground_FastExitWithPermissionDenied_SetsElevationRequired()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configFile = await CreateDummyConfigFileAsync(ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        var platform = new FakeProcessPlatform
        {
            ForegroundResult = new ForegroundRunResult(
                ExitCode: 1,
                TailLines: ["FATAL[0000] configure tun: operation not permitted"],
                Elapsed: TimeSpan.FromMilliseconds(120)
            ),
        };
        RunManager manager = CreateRunManager(platform);

        RunResult nonElevated = await manager.RunAsync(
            new RunRequest(ConfigFilePath: configFile, Daemon: false, Elevate: false),
            ct
        );
        Assert.Equal(1, nonElevated.ExitCode);
        Assert.True(nonElevated.ElevationRequired);

        RunResult elevated = await manager.RunAsync(
            new RunRequest(ConfigFilePath: configFile, Daemon: false, Elevate: true),
            ct
        );
        Assert.Equal(1, elevated.ExitCode);
        Assert.False(elevated.ElevationRequired);
    }

    [Fact]
    public async Task RunAsync_Daemon_Alive_ValidatesSudoRotatesLargeLogAndWritesRunState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configFile = await CreateDummyConfigFileAsync(ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        string logPath = _paths.GetRunLogFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        await File.WriteAllBytesAsync(logPath, new byte[(5 * 1024 * 1024) + 128], ct);

        var platform = new FakeProcessPlatform
        {
            StartDetachedResult = new DetachedStartResult(Pid: 31337, StartTimeTicks: 424242),
            ProbeResult = (424242, 2048),
        };
        RunManager manager = CreateRunManager(platform);

        RunResult result = await manager.RunAsync(
            new RunRequest(ConfigFilePath: configFile, Daemon: true, Elevate: true),
            ct
        );

        Assert.True(result.Daemon);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(31337, result.Pid);
        Assert.True(platform.ValidatedElevation);
        Assert.True(File.Exists($"{logPath}.1"));
        Assert.Equal(0, new FileInfo(logPath).Length);
        Assert.True(File.Exists(_paths.GetRunStateFilePath()));

        await using FileStream stream = File.OpenRead(_paths.GetRunStateFilePath());
        RunStateDto? saved = await JsonSerializer.DeserializeAsync(
            stream,
            SheathJsonContext.Default.RunStateDto,
            ct
        );
        Assert.NotNull(saved);
        Assert.Equal(31337, saved.Pid);
        Assert.Equal(424242, saved.StartTimeTicks);
        Assert.True(saved.Elevated);
        Assert.Equal(configFile, saved.ConfigPath);
        Assert.Equal("1.14.0", saved.CoreVersion);
        Assert.Equal(CoreChannel.Stable, saved.CoreChannel);
    }

    [Fact]
    public async Task RunAsync_Daemon_FastExit_ReadsLogTailForElevationRequiredWithoutWritingRunState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configFile = await CreateDummyConfigFileAsync(ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        var platform = new FakeProcessPlatform
        {
            StartDetachedResult = new DetachedStartResult(Pid: 31337, StartTimeTicks: 424242),
            DetachedLogOutput = "FATAL[0000] listen tcp :443: permission denied\n",
            ProbeResult = null,
        };
        RunManager manager = CreateRunManager(platform);

        RunResult result = await manager.RunAsync(
            new RunRequest(ConfigFilePath: configFile, Daemon: true, Elevate: false),
            ct
        );

        Assert.True(result.Daemon);
        Assert.Equal(1, result.ExitCode);
        Assert.True(result.ElevationRequired);
        Assert.False(File.Exists(_paths.GetRunStateFilePath()));
    }

    private RunManager CreateRunManager(IProcessPlatform platform)
    {
        var processRunner = new NoOpProcessRunner();
        var coreManager = new CoreManager(
            _paths,
            _coreStore,
            _settingsStore,
            new CoreInspector(processRunner)
        );
        var configResolver = new ConfigResolver(_profileStore);
        var backend = new DetachedProcessBackend(_paths, platform);

        return new RunManager(
            _paths,
            configResolver,
            coreManager,
            platform,
            backend,
            startupProbeDelay: TimeSpan.Zero
        );
    }

    private async Task<string> CreateDummyConfigFileAsync(CancellationToken ct)
    {
        string path = Path.Combine(_tempRoot, "config.json");
        await File.WriteAllTextAsync(path, "{}", ct);
        return path;
    }

    private async Task InstallDummyVersionAsync(CoreChannel channel, string version, CancellationToken ct)
    {
        string binPath = _paths.GetChannelVersionBinaryPath(channel, version);
        Directory.CreateDirectory(Path.GetDirectoryName(binPath)!);
        byte[] content = Encoding.UTF8.GetBytes($"dummy-{version}");
        await File.WriteAllBytesAsync(binPath, content, ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                binPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        await _coreStore.RegisterInstalledAsync(channel, version, sha256, ct: ct);
    }

    private sealed class NoOpProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken ct = default
        ) => Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private sealed class FakeProcessPlatform : IProcessPlatform
    {
        public bool RejectSudoInvocation { get; set; }
        public bool RejectStateDirWritable { get; set; }
        public bool ValidatedElevation { get; private set; }
        public (long StartTimeTicks, long RssBytes)? ProbeResult { get; set; }
        public ForegroundRunResult ForegroundResult { get; set; } = new(0, [], TimeSpan.Zero);
        public DetachedStartResult StartDetachedResult { get; set; } = new(1234, 5678);
        public string? DetachedLogOutput { get; set; }

        public bool IsSudoInvocation() => RejectSudoInvocation;

        public void EnsureNotSudoInvocation()
        {
            if (RejectSudoInvocation)
            {
                throw new UnauthorizedAccessException("sudo sheath is forbidden");
            }
        }

        public void EnsureStateDirectoryWritable(string stateDir)
        {
            if (RejectStateDirWritable)
            {
                throw new UnauthorizedAccessException("state dir unwritable");
            }
        }

        public (long StartTimeTicks, long RssBytes)? ProbeProcess(int pid) => ProbeResult;

        public Task ValidateElevationCredentialsAsync(CancellationToken ct = default)
        {
            ValidatedElevation = true;
            return Task.CompletedTask;
        }

        public Task<ForegroundRunResult> RunForegroundAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            bool elevate,
            CancellationToken ct = default
        ) => Task.FromResult(ForegroundResult);

        public async Task<DetachedStartResult> StartDetachedAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            string logFilePath,
            bool elevate,
            CancellationToken ct = default
        )
        {
            if (DetachedLogOutput is not null)
            {
                await File.WriteAllTextAsync(logFilePath, DetachedLogOutput, ct);
            }

            return StartDetachedResult;
        }

        public Task<bool> SendSignalAsync(
            int pid,
            bool forceKill,
            bool elevated,
            CancellationToken ct = default
        ) => Task.FromResult(true);

        public bool MatchesPermissionDeniedSignature(IReadOnlyList<string> lines) =>
            lines.Any(static line =>
                line.Contains("operation not permitted", StringComparison.OrdinalIgnoreCase)
                || line.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
            );
    }
}
