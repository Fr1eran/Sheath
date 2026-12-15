using System.CommandLine;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Orchestration;
using Sheath.Platform;

namespace Sheath.Tests;

public sealed class RuntimeCommandsTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SheathPaths _paths;

    public RuntimeCommandsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-runtime-cmd-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Program_SudoGuard_AllowsHelpVersionAndParseErrors_BlocksNormalCommands()
    {
        var platform = new FakeProcessPlatform { IsSudo = true };
        var backend = new FakeRuntimeBackend();

        CommandResult help = await InvokeAsync(["--help"], platform, backend);
        Assert.Equal(ExitCodes.Success, help.ExitCode);

        CommandResult version = await InvokeAsync(["--version"], platform, backend);
        Assert.Equal(ExitCodes.Success, version.ExitCode);

        CommandResult parseError = await InvokeAsync(["status", "--unknown-flag"], platform, backend);
        Assert.Equal(ExitCodes.InvalidArguments, parseError.ExitCode);

        CommandResult blocked = await InvokeAsync(["status"], platform, backend);
        Assert.Equal(ExitCodes.PermissionDenied, blocked.ExitCode);
        Assert.Contains("sudo", blocked.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RuntimeCommands_DoNotExposeRemovedOptions()
    {
        var runtime = new SheathRuntime(
            _paths,
            new CliOutput(TextWriter.Null, TextWriter.Null, isInputRedirected: true),
            processPlatform: new FakeProcessPlatform(),
            runtimeBackend: new FakeRuntimeBackend());
        RootCommand root = Program.BuildRootCommand(runtime, out _);

        Command runCmd = root.Subcommands.Single(static c => c.Name == "run");
        Assert.DoesNotContain(runCmd.Options, static o => o.Name == "--dry-run");

        foreach (string name in new[] { "status", "stop", "logs" })
        {
            Command cmd = root.Subcommands.Single(c => c.Name == name);
            Assert.DoesNotContain(cmd.Options, static o => o.Name == "--scope");
        }
    }

    [Fact]
    public async Task RunCommand_Foreground_PassesThroughChildExitCode()
    {
        string configPath = await SeedExternalCoreAndConfigAsync();
        var platform = new FakeProcessPlatform
        {
            ForegroundResult = new ForegroundRunResult(42, [], TimeSpan.FromSeconds(10)),
        };

        CommandResult result = await InvokeAsync(["run", "-c", configPath], platform, new FakeRuntimeBackend());

        Assert.Equal(42, result.ExitCode);
    }

    [Fact]
    public async Task RunCommand_Daemon_PrintsPidConfigAndHints()
    {
        string configPath = await SeedExternalCoreAndConfigAsync();
        var platform = new FakeProcessPlatform
        {
            DetachedResult = new DetachedStartResult(12345, 999L),
            ProbeResult = (999L, 4096L),
        };

        CommandResult result = await InvokeAsync(["run", "-d", "-c", configPath], platform, new FakeRuntimeBackend());

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("12345", result.Stdout);
        Assert.Contains(configPath, result.Stdout);
        Assert.Contains("sheath status", result.Stdout);
    }

    [Fact]
    public async Task RunCommand_ConfigDisambiguation_NonInteractive_ReturnsExitCode2()
    {
        await SeedExternalCoreAndConfigAsync();
        await SeedProfileAsync("alpha");
        await SeedProfileAsync("beta");
        await File.WriteAllTextAsync(
            _paths.GetProfilesManifestPath(),
            """
            {
              "schema_version": 1,
              "active_profile": null,
              "profiles": {
                "alpha": { "file_name": "alpha.json" },
                "beta": { "file_name": "beta.json" }
              }
            }
            """,
            TestContext.Current.CancellationToken);

        CommandResult result = await InvokeAsync(["run"], new FakeProcessPlatform(), new FakeRuntimeBackend());

        Assert.Equal(ExitCodes.InvalidArguments, result.ExitCode);
        Assert.Contains("Multiple profiles", result.Stderr);
    }

    [Fact]
    public async Task RunCommand_ElevationRequired_RespectsYesFlagAndNonInteractiveDecline()
    {
        string configPath = await SeedExternalCoreAndConfigAsync();
        var platform = new FakeProcessPlatform
        {
            ForegroundHandler = (_, elevate) => elevate
                ? new ForegroundRunResult(0, [], TimeSpan.FromSeconds(1))
                : new ForegroundRunResult(1, ["operation not permitted"], TimeSpan.FromMilliseconds(100)),
        };

        CommandResult declined = await InvokeAsync(["run", "-c", configPath], platform, new FakeRuntimeBackend());
        Assert.Equal(ExitCodes.PermissionDenied, declined.ExitCode);
        Assert.Equal([false], platform.ForegroundElevateCalls);

        platform.ForegroundElevateCalls.Clear();
        CommandResult autoYes = await InvokeAsync(["-y", "run", "-c", configPath], platform, new FakeRuntimeBackend());
        Assert.Equal(ExitCodes.Success, autoYes.ExitCode);
        Assert.Equal([false, true], platform.ForegroundElevateCalls);
        Assert.Equal([false], platform.ElevationValidationCalls);
    }

    [Fact]
    public async Task RunCommand_ForegroundElevate_NonInteractive_PassesCanPromptFalse()
    {
        string configPath = await SeedExternalCoreAndConfigAsync();
        var platform = new FakeProcessPlatform();

        CommandResult result = await InvokeAsync(
            ["run", "--elevate", "-c", configPath],
            platform,
            new FakeRuntimeBackend());

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal([false], platform.ElevationValidationCalls);
        Assert.Equal([true], platform.ForegroundElevateCalls);
    }

    [Fact]
    public async Task RunCommand_ForegroundElevate_PermissionDenied_WritesMinimalCapabilityHint()
    {
        string configPath = await SeedExternalCoreAndConfigAsync();
        var platform = new FakeProcessPlatform
        {
            ForegroundResult = new ForegroundRunResult(
                1,
                ["FATAL[0000] configure tun: operation not permitted"],
                TimeSpan.FromMilliseconds(80)),
        };

        CommandResult result = await InvokeAsync(
            ["run", "--elevate", "-c", configPath],
            platform,
            new FakeRuntimeBackend());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("net_admin", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("net_bind_service", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("sys_ptrace", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("dac_read_search", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("read-only", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_DaemonElevate_PermissionDenied_WritesMinimalCapabilityHint()
    {
        string configPath = await SeedExternalCoreAndConfigAsync();
        var platform = new FakeProcessPlatform
        {
            DetachedResult = new DetachedStartResult(12345, 999L),
            ProbeResult = null,
            DetachedLogOutput = "FATAL[0000] configure tun: operation not permitted\n",
        };

        CommandResult result = await InvokeAsync(
            ["run", "-d", "--elevate", "-c", configPath],
            platform,
            new FakeRuntimeBackend());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("operation not permitted", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("net_admin", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("dac_read_search", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_PassiveElevationRetry_PreservesFirstRoundPendingVersionAndWarning()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configPath = Path.Combine(_tempRoot, "config.json");
        await File.WriteAllTextAsync(configPath, "{}", ct);

        string v1Dir = _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.0");
        string v2Dir = _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.1");
        Directory.CreateDirectory(v1Dir);
        Directory.CreateDirectory(v2Dir);
        string v1Bin = _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.0");
        string v2Bin = _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.1");
        byte[] v1Bytes = System.Text.Encoding.UTF8.GetBytes("core-1.14.0");
        byte[] v2Bytes = System.Text.Encoding.UTF8.GetBytes("core-1.14.1");
        await File.WriteAllBytesAsync(v1Bin, v1Bytes, ct);
        await File.WriteAllBytesAsync(v2Bin, v2Bytes, ct);
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode execMode =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(v1Bin, execMode);
            File.SetUnixFileMode(v2Bin, execMode);
        }

        var coreStore = new CoreStore(_paths);
        await coreStore.RegisterInstalledAsync(
            CoreChannel.Stable,
            "1.14.0",
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(v1Bytes)),
            ct: ct);
        await coreStore.RegisterInstalledAsync(
            CoreChannel.Stable,
            "1.14.1",
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(v2Bytes)),
            ct: ct);
        await coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await coreStore.StagePendingAsync(CoreChannel.Stable, "1.14.1", ct);

        var platform = new FakeProcessPlatform
        {
            ForegroundHandler = (_, elevate) => elevate
                ? new ForegroundRunResult(0, [], TimeSpan.FromSeconds(1))
                : new ForegroundRunResult(1, ["operation not permitted"], TimeSpan.FromMilliseconds(100)),
        };

        CommandResult result = await InvokeAsync(["-y", "run", "-c", configPath], platform, new FakeRuntimeBackend());

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("Applied pending core version 1.14.1.", result.Stdout);
    }

    [Fact]
    public async Task RunCommand_WhenAlreadyRunning_ReturnsExitCode1()
    {
        string configPath = await SeedExternalCoreAndConfigAsync();
        var backend = new FakeRuntimeBackend
        {
            StatusSnapshot = new RuntimeStatusSnapshot(RuntimeInstanceState.Running, Pid: 777),
        };

        CommandResult result = await InvokeAsync(["run", "-c", configPath], new FakeProcessPlatform(), backend);

        Assert.Equal(ExitCodes.GeneralError, result.ExitCode);
        Assert.Contains("already running", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StatusCommand_MapsStatesAndSupportsVerboseTree()
    {
        var backend = new FakeRuntimeBackend
        {
            StatusSnapshot = new RuntimeStatusSnapshot(RuntimeInstanceState.NotRunning, LogPath: "/tmp/run.log"),
        };

        CommandResult notRunning = await InvokeAsync(["status"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.ServiceUnavailable, notRunning.ExitCode);
        Assert.Contains("not running", notRunning.Stdout);

        backend.StatusSnapshot = new RuntimeStatusSnapshot(RuntimeInstanceState.Stale, Pid: 555);
        CommandResult stale = await InvokeAsync(["status"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.ServiceUnavailable, stale.ExitCode);
        Assert.Contains("stale", stale.Stdout);

        backend.StatusSnapshot = new RuntimeStatusSnapshot(
            RuntimeInstanceState.Running,
            Pid: 888,
            Uptime: TimeSpan.FromSeconds(95),
            RssBytes: 2048,
            Elevated: true,
            CoreVersion: "1.14.0",
            CoreChannel: CoreChannel.Stable,
            ConfigPath: "/etc/sing-box/config.json",
            WorkingDirectory: "/var/lib/sheath",
            LogPath: "/var/log/run.log",
            RecentWarnings: ["warn-line-1"]);

        CommandResult running = await InvokeAsync(["status"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.Success, running.ExitCode);
        Assert.Contains("running", running.Stdout);
        Assert.Contains("888", running.Stdout);
        Assert.Contains("Elevated", running.Stdout);
        Assert.Contains("yes", running.Stdout);
        Assert.Contains("Profile", running.Stdout);
        Assert.Contains("Warnings", running.Stdout);
        Assert.Contains("warn-line-1", running.Stdout);

        CommandResult verbose = await InvokeAsync(["status", "--verbose"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.Success, verbose.ExitCode);
        Assert.Contains("Core", verbose.Stdout);
        Assert.Contains("Channel: stable", verbose.Stdout);
        Assert.Contains("Pending: none", verbose.Stdout);
        Assert.Contains("Profile: none", verbose.Stdout);
        Assert.Contains("warn-line-1", verbose.Stdout);
    }

    [Fact]
    public async Task StatusCommand_NotRunning_ShowsCorePendingAndActiveProfileInDefaultView()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.GetCoreManifestPath())!);
        await File.WriteAllTextAsync(
            _paths.GetCoreManifestPath(),
            """
            {
              "schema_version": 1,
              "active_channel": "stable",
              "stable": {
                "current_version": "1.14.0",
                "pending_version": "1.14.1",
                "versions": {
                  "1.14.0": { "version": "1.14.0", "sha256": "aaa", "installed_at_utc": "2026-01-01T00:00:00Z" },
                  "1.14.1": { "version": "1.14.1", "sha256": "bbb", "installed_at_utc": "2026-01-02T00:00:00Z" }
                }
              }
            }
            """,
            ct);

        Directory.CreateDirectory(Path.GetDirectoryName(_paths.GetProfilesManifestPath())!);
        await File.WriteAllTextAsync(
            _paths.GetProfilesManifestPath(),
            """
            {
              "schema_version": 1,
              "active_profile": "work",
              "profiles": {}
            }
            """,
            ct);

        var backend = new FakeRuntimeBackend
        {
            StatusSnapshot = new RuntimeStatusSnapshot(RuntimeInstanceState.NotRunning, LogPath: "/tmp/run.log"),
        };

        CommandResult result = await InvokeAsync(["status"], new FakeProcessPlatform(), backend);

        Assert.Equal(ExitCodes.ServiceUnavailable, result.ExitCode);
        Assert.Contains("1.14.0 (stable)", result.Stdout);
        Assert.Contains("1.14.1", result.Stdout);
        Assert.Contains("work", result.Stdout);
    }

    [Fact]
    public async Task StopCommand_MapsOutcomesAndValidatesTimeout()
    {
        var backend = new FakeRuntimeBackend
        {
            StopResult = new RuntimeStopResult(RuntimeStopOutcome.Stopped, Pid: 321),
        };

        CommandResult stopped = await InvokeAsync(["stop", "--timeout", "15", "--force"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.Success, stopped.ExitCode);
        Assert.Equal(TimeSpan.FromSeconds(15), backend.LastStopTimeout);
        Assert.True(backend.LastStopForce);
        Assert.False(backend.LastStopAllowInteractivePrompt);

        backend.StopResult = new RuntimeStopResult(RuntimeStopOutcome.NotRunning);
        CommandResult notRunning = await InvokeAsync(["stop"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.ServiceUnavailable, notRunning.ExitCode);
        Assert.Equal(TimeSpan.FromSeconds(10), backend.LastStopTimeout);

        backend.StopResult = new RuntimeStopResult(RuntimeStopOutcome.TimedOut, Pid: 321);
        CommandResult timedOut = await InvokeAsync(["stop"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.Timeout, timedOut.ExitCode);

        CommandResult invalid = await InvokeAsync(["stop", "--timeout", "-1"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.InvalidArguments, invalid.ExitCode);
    }

    [Fact]
    public async Task LogsCommand_HandlesMissingLogAndStreamsLines()
    {
        var backend = new FakeRuntimeBackend
        {
            LogException = new FileNotFoundException("Log file does not exist."),
        };

        CommandResult missing = await InvokeAsync(["logs"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.ServiceUnavailable, missing.ExitCode);

        backend.LogException = null;
        backend.LogLines = ["line-1", "line-2"];
        CommandResult ok = await InvokeAsync(["logs", "-n", "25", "-f"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.Success, ok.ExitCode);
        Assert.Equal(25, backend.LastLogLines);
        Assert.True(backend.LastLogFollow);
        Assert.Contains("line-1", ok.Stdout);
        Assert.Contains("line-2", ok.Stdout);

        CommandResult invalid = await InvokeAsync(["logs", "-n", "-5"], new FakeProcessPlatform(), backend);
        Assert.Equal(ExitCodes.InvalidArguments, invalid.ExitCode);
    }

    private async Task<CommandResult> InvokeAsync(
        string[] args,
        FakeProcessPlatform platform,
        FakeRuntimeBackend backend)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);

        string fakeBinDir = Path.Combine(_tempRoot, "bin");
        var locator = new CoreLocator(_paths, pathOverride: fakeBinDir, defaultCandidatesOverride: []);
        var runner = new FakeProcessRunner(new ProcessResult(0, "sing-box version 1.14.0\n", string.Empty));

        var runtime = new SheathRuntime(
            _paths,
            output,
            processRunner: runner,
            coreLocator: locator,
            processPlatform: platform,
            runtimeBackend: backend);

        RootCommand root = Program.BuildRootCommand(runtime, out _);
        var config = new InvocationConfiguration
        {
            Output = stdout,
            Error = stderr,
        };

        int exitCode = await Program.InvokeAsync(
            root,
            args,
            output,
            config,
            TestContext.Current.CancellationToken,
            platform);

        return new CommandResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    private async Task<string> SeedExternalCoreAndConfigAsync()
    {
        string binDir = Path.Combine(_tempRoot, "bin");
        Directory.CreateDirectory(binDir);
        string exePath = Path.Combine(binDir, "sing-box");
        await File.WriteAllTextAsync(exePath, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                exePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var settingsStore = new SettingsStore(_paths);
        await settingsStore.SetPreferSystemCoreAsync(true);

        string configPath = Path.Combine(_tempRoot, "config.json");
        await File.WriteAllTextAsync(configPath, "{}");
        return configPath;
    }

    private async Task SeedProfileAsync(string name)
    {
        var store = new ProfileStore(_paths);
        string src = Path.Combine(_tempRoot, $"{name}.json");
        await File.WriteAllTextAsync(src, "{}");
        await store.ImportLocalAsync(name, src);
    }

    private sealed record CommandResult(int ExitCode, string Stdout, string Stderr);

    private sealed class FakeProcessPlatform : IProcessPlatform
    {
        public bool IsSudo { get; set; }
        public ForegroundRunResult ForegroundResult { get; set; } = new(0, [], TimeSpan.Zero);
        public Func<string, bool, ForegroundRunResult>? ForegroundHandler { get; set; }
        public string? DetachedLogOutput { get; set; }
        public DetachedStartResult DetachedResult { get; set; } = new(1, 1);
        public (long StartTimeTicks, long RssBytes)? ProbeResult { get; set; }
        public List<bool> ForegroundElevateCalls { get; } = [];
        public List<bool> ElevationValidationCalls { get; } = [];

        public bool IsSudoInvocation() => IsSudo;

        public void EnsureNotSudoInvocation()
        {
            if (IsSudo)
            {
                throw new UnauthorizedAccessException("Running sheath under sudo is not supported.");
            }
        }

        public void EnsureStateDirectoryWritable(string stateDir, IReadOnlyList<string>? userWritableFilesOnly = null)
        {
        }

        public (long StartTimeTicks, long RssBytes)? ProbeProcess(int pid) => ProbeResult;

        public Task ValidateElevationCredentialsAsync(bool allowInteractivePrompt, CancellationToken ct = default)
        {
            ElevationValidationCalls.Add(allowInteractivePrompt);
            return Task.CompletedTask;
        }

        public Task<ForegroundRunResult> RunForegroundAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            bool elevate,
            CancellationToken ct = default)
        {
            ForegroundElevateCalls.Add(elevate);
            ForegroundRunResult result = ForegroundHandler is not null
                ? ForegroundHandler(executablePath, elevate)
                : ForegroundResult;
            return Task.FromResult(result);
        }

        public async Task<DetachedStartResult> StartDetachedAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            string logFilePath,
            bool elevate,
            CancellationToken ct = default)
        {
            if (DetachedLogOutput is not null)
            {
                await File.WriteAllTextAsync(logFilePath, DetachedLogOutput, ct);
            }

            return DetachedResult;
        }

        public Task<bool> SendSignalAsync(
            int pid,
            bool forceKill,
            bool elevated,
            bool allowInteractivePrompt = false,
            CancellationToken ct = default) =>
            Task.FromResult(true);

        public bool RequiresPrivilegedSignal(int pid) => false;

        public bool MatchesPermissionDeniedSignature(IReadOnlyList<string> lines) =>
            lines.Any(static l => l.Contains("operation not permitted", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FakeRuntimeBackend : IRuntimeBackend
    {
        public RuntimeStatusSnapshot StatusSnapshot { get; set; } = new(RuntimeInstanceState.NotRunning);
        public RuntimeStopResult StopResult { get; set; } = new(RuntimeStopOutcome.NotRunning);
        public TimeSpan? LastStopTimeout { get; private set; }
        public bool LastStopForce { get; private set; }
        public bool? LastStopAllowInteractivePrompt { get; private set; }
        public IReadOnlyList<string> LogLines { get; set; } = [];
        public Exception? LogException { get; set; }
        public int? LastLogLines { get; private set; }
        public bool LastLogFollow { get; private set; }

        public Task<RuntimeStatusSnapshot> ProbeAsync(CancellationToken ct = default) =>
            Task.FromResult(StatusSnapshot);

        public Task<RuntimeStopResult> StopAsync(
            TimeSpan? timeout = null,
            bool force = false,
            bool allowInteractivePrompt = false,
            CancellationToken ct = default)
        {
            LastStopTimeout = timeout;
            LastStopForce = force;
            LastStopAllowInteractivePrompt = allowInteractivePrompt;
            return Task.FromResult(StopResult);
        }

        public async Task ReadLogsAsync(
            int lines = 100,
            bool follow = false,
            Func<string, CancellationToken, ValueTask>? onLine = null,
            CancellationToken ct = default)
        {
            LastLogLines = lines;
            LastLogFollow = follow;
            if (LogException is not null)
            {
                throw LogException;
            }

            if (onLine is not null)
            {
                foreach (string line in LogLines)
                {
                    await onLine(line, ct);
                }
            }
        }
    }
}
