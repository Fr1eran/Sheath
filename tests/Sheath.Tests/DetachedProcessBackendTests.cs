using System.Text.Json;
using Sheath.Core;
using Sheath.Orchestration;
using Sheath.Platform;

namespace Sheath.Tests;

public sealed class DetachedProcessBackendTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SheathPaths _paths;

    public DetachedProcessBackendTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-dpb-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ProbeAsync_WhenStateMissing_ReturnsNotRunning()
    {
        var platform = new FakeProcessPlatform();
        var backend = new DetachedProcessBackend(_paths, platform);

        RuntimeStatusSnapshot snapshot = await backend.ProbeAsync(TestContext.Current.CancellationToken);

        Assert.Equal(RuntimeInstanceState.NotRunning, snapshot.State);
        Assert.False(snapshot.IsRunning);
        Assert.Null(snapshot.Pid);
    }

    [Fact]
    public async Task ProbeAsync_WhenAliveAndFingerprintMatches_ReturnsRunningWithUptimeRssAndWarnings()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset startedAt = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset now = startedAt.AddMinutes(15);
        var timeProvider = new FixedTimeProvider(now);

        string logPath = _paths.GetRunLogFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        await File.WriteAllLinesAsync(
            logPath,
            [
                "INFO[0000] router: started",
                "WARN[0001] dns: fallback used",
                "ERROR[0002] outbound: dial timeout",
            ],
            ct
        );

        await WriteRunStateAsync(
            new RunStateDto
            {
                SchemaVersion = 1,
                Pid = 4242,
                StartTimeTicks = 987654,
                ConfigPath = "/tmp/config.json",
                IsDirectory = false,
                WorkingDirectory = _paths.GetCoreStateDir(),
                Elevated = true,
                LogPath = logPath,
                StartedAtUtc = startedAt,
                CoreVersion = "1.14.0",
                CoreChannel = CoreChannel.Stable,
            },
            ct
        );

        var platform = new FakeProcessPlatform
        {
            ProbeResult = (987654, 64 * 1024 * 1024),
        };
        var backend = new DetachedProcessBackend(_paths, platform, timeProvider: timeProvider);

        RuntimeStatusSnapshot snapshot = await backend.ProbeAsync(ct);

        Assert.Equal(RuntimeInstanceState.Running, snapshot.State);
        Assert.True(snapshot.IsRunning);
        Assert.Equal(4242, snapshot.Pid);
        Assert.Equal(TimeSpan.FromMinutes(15), snapshot.Uptime);
        Assert.Equal(64 * 1024 * 1024, snapshot.RssBytes);
        Assert.True(snapshot.Elevated);
        Assert.Equal("1.14.0", snapshot.CoreVersion);
        Assert.Equal(CoreChannel.Stable, snapshot.CoreChannel);
        Assert.Equal("/tmp/config.json", snapshot.ConfigPath);
        Assert.Equal(2, snapshot.Warnings.Count);
        Assert.Contains("WARN[0001] dns: fallback used", snapshot.Warnings);
        Assert.Contains("ERROR[0002] outbound: dial timeout", snapshot.Warnings);
    }

    [Fact]
    public async Task ProbeAsync_WhenPidReused_ReturnsStale()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await WriteRunStateAsync(
            new RunStateDto
            {
                SchemaVersion = 1,
                Pid = 4242,
                StartTimeTicks = 100,
                ConfigPath = "/tmp/config.json",
                StartedAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var platform = new FakeProcessPlatform
        {
            ProbeResult = (999, 1024),
        };
        var backend = new DetachedProcessBackend(_paths, platform);

        RuntimeStatusSnapshot snapshot = await backend.ProbeAsync(ct);

        Assert.Equal(RuntimeInstanceState.Stale, snapshot.State);
        Assert.True(snapshot.IsStale);
    }

    [Fact]
    public async Task StopAsync_GracefulExit_SendsSigTermAndCleansState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await WriteRunStateAsync(
            new RunStateDto
            {
                SchemaVersion = 1,
                Pid = 4242,
                StartTimeTicks = 555,
                ConfigPath = "/tmp/config.json",
                Elevated = true,
                StartedAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var platform = new FakeProcessPlatform
        {
            ProbeResult = (555, 1024),
            OnSignal = (_, forceKill, _) => !forceKill,
        };
        var backend = new DetachedProcessBackend(
            _paths,
            platform,
            pollInterval: TimeSpan.FromMilliseconds(5)
        );

        RuntimeStopResult result = await backend.StopAsync(TimeSpan.FromSeconds(1), force: false, ct: ct);

        Assert.Equal(RuntimeStopOutcome.Stopped, result.Outcome);
        Assert.False(result.ForcedKill);
        Assert.Equal([(4242, false, true)], platform.SentSignals);
        Assert.False(File.Exists(_paths.GetRunStateFilePath()));
    }

    [Fact]
    public async Task StopAsync_TimeoutEscalatesToSigKill()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await WriteRunStateAsync(
            new RunStateDto
            {
                SchemaVersion = 1,
                Pid = 4242,
                StartTimeTicks = 555,
                ConfigPath = "/tmp/config.json",
                StartedAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var platform = new FakeProcessPlatform
        {
            ProbeResult = (555, 1024),
            OnSignal = (_, forceKill, _) => forceKill,
        };
        var backend = new DetachedProcessBackend(
            _paths,
            platform,
            pollInterval: TimeSpan.FromMilliseconds(5)
        );

        RuntimeStopResult result = await backend.StopAsync(TimeSpan.FromMilliseconds(25), force: false, ct: ct);

        Assert.Equal(RuntimeStopOutcome.Stopped, result.Outcome);
        Assert.True(result.ForcedKill);
        Assert.Equal([(4242, false, false), (4242, true, false)], platform.SentSignals);
        Assert.False(File.Exists(_paths.GetRunStateFilePath()));
    }

    [Fact]
    public async Task StopAsync_Force_SendsSigKillImmediately()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await WriteRunStateAsync(
            new RunStateDto
            {
                SchemaVersion = 1,
                Pid = 4242,
                StartTimeTicks = 555,
                ConfigPath = "/tmp/config.json",
                StartedAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var platform = new FakeProcessPlatform
        {
            ProbeResult = (555, 1024),
            OnSignal = (_, forceKill, _) => forceKill,
        };
        var backend = new DetachedProcessBackend(
            _paths,
            platform,
            pollInterval: TimeSpan.FromMilliseconds(5)
        );

        RuntimeStopResult result = await backend.StopAsync(TimeSpan.FromSeconds(1), force: true, ct: ct);

        Assert.Equal(RuntimeStopOutcome.Stopped, result.Outcome);
        Assert.True(result.ForcedKill);
        Assert.Equal([(4242, true, false)], platform.SentSignals);
        Assert.False(File.Exists(_paths.GetRunStateFilePath()));
    }

    [Fact]
    public async Task StopAsync_PidReused_DoesNotSignalAndCleansStaleState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await WriteRunStateAsync(
            new RunStateDto
            {
                SchemaVersion = 1,
                Pid = 4242,
                StartTimeTicks = 555,
                ConfigPath = "/tmp/config.json",
                StartedAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var platform = new FakeProcessPlatform
        {
            ProbeResult = (888, 1024),
        };
        var backend = new DetachedProcessBackend(_paths, platform);

        RuntimeStopResult result = await backend.StopAsync(ct: ct);

        Assert.Equal(RuntimeStopOutcome.NotRunning, result.Outcome);
        Assert.True(result.StaleStateCleaned);
        Assert.Empty(platform.SentSignals);
        Assert.False(File.Exists(_paths.GetRunStateFilePath()));
    }

    [Fact]
    public async Task StopAsync_ElevatedProcess_ValidatesCredentialsBeforeFileLockAndForwardsAllowInteractivePrompt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await WriteRunStateAsync(
            new RunStateDto
            {
                SchemaVersion = 1,
                Pid = 4321,
                StartTimeTicks = 888,
                Elevated = true,
                StartedAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var platform = new FakeProcessPlatform
        {
            ProbeResult = (888, 1024),
            ValidationException = new UnauthorizedAccessException("sudo validation failed"),
        };
        var backend = new DetachedProcessBackend(_paths, platform);

        // Hold FileLock externally; credential validation must fail immediately before trying to acquire FileLock.
        await using (await FileLock.AcquireAsync(_paths.GetRunLockFilePath(), ct: ct))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(
                () => backend.StopAsync(allowInteractivePrompt: true, ct: ct)
            );
        }

        Assert.Equal([true], platform.ValidatedElevationCalls);

        platform.ValidationException = null;
        platform.OnSignal = (_, _, _) => true;
        RuntimeStopResult stopped = await backend.StopAsync(allowInteractivePrompt: false, ct: ct);

        Assert.Equal(RuntimeStopOutcome.Stopped, stopped.Outcome);
        Assert.Equal([true, false], platform.ValidatedElevationCalls);
        Assert.Equal([(4321, false, true, false)], platform.SentSignalsWithPrompt);
    }

    [Fact]
    public async Task StopAsync_ElevatedSameUidProcess_SkipsPreLockElevationValidation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await WriteRunStateAsync(
            new RunStateDto
            {
                SchemaVersion = 1,
                Pid = 4322,
                StartTimeTicks = 889,
                Elevated = true,
                StartedAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        var platform = new FakeProcessPlatform
        {
            ProbeResult = (889, 1024),
            RequiresPrivilegedSignalResult = false,
            ValidationException = new UnauthorizedAccessException("should not validate sudo for same-uid process"),
            OnSignal = (_, _, _) => true,
        };
        var backend = new DetachedProcessBackend(_paths, platform);

        RuntimeStopResult stopped = await backend.StopAsync(allowInteractivePrompt: false, ct: ct);

        Assert.Equal(RuntimeStopOutcome.Stopped, stopped.Outcome);
        Assert.Empty(platform.ValidatedElevationCalls);
        Assert.Equal([4322], platform.RequiresPrivilegedSignalCalls);
        Assert.Equal([(4322, false, true, false)], platform.SentSignalsWithPrompt);
    }

    [Fact]
    public async Task ReadLogsAsync_ReadsLastNLinesAndFollowsAppendedLines()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string logPath = _paths.GetRunLogFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        await File.WriteAllLinesAsync(logPath, ["line1", "line2", "line3", "line4"], ct);

        var backend = new DetachedProcessBackend(_paths, new FakeProcessPlatform());

        List<string> tailLines = [];
        await backend.ReadLogsAsync(
            lines: 2,
            follow: false,
            onLine: (line, _) =>
            {
                tailLines.Add(line);
                return ValueTask.CompletedTask;
            },
            ct: ct
        );
        Assert.Equal(["line3", "line4"], tailLines);

        using var followCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        List<string> followedLines = [];
        var gotAppended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task followTask = backend.ReadLogsAsync(
            lines: 1,
            follow: true,
            onLine: (line, _) =>
            {
                followedLines.Add(line);
                if (line == "line5")
                {
                    gotAppended.TrySetResult();
                    followCts.Cancel();
                }

                return ValueTask.CompletedTask;
            },
            ct: followCts.Token
        );

        await Task.Delay(50, ct);
        await File.AppendAllTextAsync(logPath, "line5\n", ct);
        await gotAppended.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        await followTask;

        Assert.Equal(["line4", "line5"], followedLines);
    }

    private Task WriteRunStateAsync(RunStateDto state, CancellationToken ct) =>
        StoreHelper.SaveJsonAsync(
            _paths.GetRunStateFilePath(),
            state,
            SheathJsonContext.Default.RunStateDto,
            ct: ct
        );

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeProcessPlatform : IProcessPlatform
    {
        public (long StartTimeTicks, long RssBytes)? ProbeResult { get; set; }
        public Func<int, bool, bool, bool>? OnSignal { get; set; }
        public Exception? ValidationException { get; set; }
        public bool RequiresPrivilegedSignalResult { get; set; } = true;
        public List<(int Pid, bool ForceKill, bool Elevated)> SentSignals { get; } = [];
        public List<(int Pid, bool ForceKill, bool Elevated, bool AllowInteractivePrompt)> SentSignalsWithPrompt { get; } = [];
        public List<bool> ValidatedElevationCalls { get; } = [];
        public List<int> RequiresPrivilegedSignalCalls { get; } = [];

        public bool IsSudoInvocation() => false;
        public void EnsureNotSudoInvocation() { }
        public void EnsureStateDirectoryWritable(string stateDir, IReadOnlyList<string>? userWritableFilesOnly = null) { }
        public (long StartTimeTicks, long RssBytes)? ProbeProcess(int pid) => ProbeResult;
        public Task ValidateElevationCredentialsAsync(bool allowInteractivePrompt, CancellationToken ct = default)
        {
            ValidatedElevationCalls.Add(allowInteractivePrompt);
            if (ValidationException is not null)
            {
                throw ValidationException;
            }

            return Task.CompletedTask;
        }

        public Task<ForegroundRunResult> RunForegroundAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            bool elevate,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<DetachedStartResult> StartDetachedAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            string logFilePath,
            bool elevate,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<bool> SendSignalAsync(
            int pid,
            bool forceKill,
            bool elevated,
            bool allowInteractivePrompt = false,
            CancellationToken ct = default
        )
        {
            SentSignals.Add((pid, forceKill, elevated));
            SentSignalsWithPrompt.Add((pid, forceKill, elevated, allowInteractivePrompt));
            if (OnSignal?.Invoke(pid, forceKill, elevated) == true)
            {
                ProbeResult = null;
            }

            return Task.FromResult(true);
        }

        public bool RequiresPrivilegedSignal(int pid)
        {
            RequiresPrivilegedSignalCalls.Add(pid);
            return RequiresPrivilegedSignalResult;
        }

        public bool MatchesPermissionDeniedSignature(IReadOnlyList<string> lines) => false;
    }
}
