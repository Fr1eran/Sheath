using System.ComponentModel;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Platform;
using Sheath.Platform.Linux;

namespace Sheath.Tests;

public sealed class LinuxServicePlatformTests : IDisposable
{
    private readonly string _configFilePath;
    private readonly SheathPaths _paths;
    private readonly string _sourceBinaryPath;
    private readonly string _sysusersConfPath;
    private readonly string _tempRoot;

    public LinuxServicePlatformTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-svc-platform-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);

        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"),
            systemScopeLibDir: Path.Combine(_tempRoot, "usr-local-lib-sheath"),
            systemSystemdUnitPath: Path.Combine(_tempRoot, "etc-systemd-system", "sheath.service"),
            systemDefaultStateDir: Path.Combine(_tempRoot, "var-lib-sheath"),
            systemScopeLibexecDir: Path.Combine(_tempRoot, "usr-local-libexec-sheath"),
            systemConfigDir: Path.Combine(_tempRoot, "etc-sheath", "config")
        );

        _sourceBinaryPath = Path.Combine(_tempRoot, "src-bin", SheathPaths.CoreExecutableName);
        Directory.CreateDirectory(Path.GetDirectoryName(_sourceBinaryPath)!);
        File.WriteAllText(_sourceBinaryPath, "fake-sing-box-binary");

        _configFilePath = Path.Combine(_tempRoot, "etc-sing-box", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_configFilePath)!);
        File.WriteAllText(_configFilePath, "{\"log\":{\"level\":\"info\"}}");

        _sysusersConfPath = Path.Combine(_tempRoot, "sysusers.d", "sheath.conf");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void IsUnitInstalled_ReflectsUnitFilePresence()
    {
        var platform = CreatePlatform(new RecordingRunner(), new StubProcessPlatform());

        Assert.False(platform.IsUnitInstalled());

        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SystemSystemdUnitPath)!);
        File.WriteAllText(_paths.SystemSystemdUnitPath, "[Unit]");
        Assert.True(platform.IsUnitInstalled());
    }

    [Fact]
    public async Task ManagementOps_ThrowUnauthorizedWhenNotPrivileged_WhileReadOpsSucceed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner((_, _) => new ProcessResult(
            0,
            "LoadState=loaded\nActiveState=active\nSubState=running\nUnitFileState=enabled\nMainPID=123\nActiveEnterTimestamp=Mon 2026-12-15 16:00:00 UTC\nNRestarts=0\n",
            string.Empty
        ));
        var procPlatform = new StubProcessPlatform();
        var platform = CreatePlatform(runner, procPlatform, isPrivileged: false);

        var request = new ServiceInstallRequest(
            _sourceBinaryPath,
            _configFilePath,
            IsConfigDirectory: false,
            StateDirectory: null,
            Enable: true
        );

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => platform.InstallAsync(request, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => platform.RemoveAsync(ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.StartAsync(TimeSpan.FromSeconds(5), noWait: true, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.StopAsync(TimeSpan.FromSeconds(5), noWait: true, force: false, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.RestartAsync(TimeSpan.FromSeconds(5), noWait: true, ct));

        ServiceStatusInfo status = await platform.GetStatusAsync(ct);
        Assert.Equal("active", status.ActiveState);
        Assert.Equal(123, status.MainPid);
        Assert.Equal(0, status.RestartCount);

        int logsExit = await platform.StreamLogsAsync(follow: false, lines: 20, ct);
        Assert.Equal(0, logsExit);
    }

    [Fact]
    public void BuildSystemUnitContent_IncludesAllFiveOfficialSingBoxCapabilities()
    {
        string unit = LinuxServicePlatform.BuildSystemUnitContent(
            "/usr/local/libexec/sheath/sing-box",
            "/etc/sheath/config/config.json",
            isConfigDirectory: false,
            "/var/lib/sheath",
            includeStateDirectoryDirective: true
        );

        const string expectedCaps =
            "CAP_NET_ADMIN CAP_NET_RAW CAP_NET_BIND_SERVICE CAP_SYS_PTRACE CAP_DAC_READ_SEARCH";

        Assert.Contains($"AmbientCapabilities={expectedCaps}", unit);
        Assert.Contains($"CapabilityBoundingSet={expectedCaps}", unit);
    }

    [Fact]
    public async Task Install_MirrorsConfigFile_CreatesSysusers_WritesUnitAndReloadsSystemd()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner((program, args) =>
        {
            if (program == "id")
            {
                return new ProcessResult(1, string.Empty, "id: 'sing-box': no such user");
            }

            if (program == "getenforce")
            {
                throw new Win32Exception(2, "No such file or directory");
            }

            return new ProcessResult(0, string.Empty, string.Empty);
        });
        var procPlatform = new StubProcessPlatform();
        var platform = CreatePlatform(runner, procPlatform, isPrivileged: true);

        var outcome = await platform.InstallAsync(
            new ServiceInstallRequest(
                _sourceBinaryPath,
                _configFilePath,
                IsConfigDirectory: false,
                StateDirectory: null,
                Enable: true
            ),
            ct
        );

        string expectedMirroredConfig = Path.Combine(_paths.SystemConfigDir, "config.json");
        Assert.Equal(_paths.SystemSystemdUnitPath, outcome.UnitFilePath);
        Assert.Equal(_paths.SystemServiceBinaryPath, outcome.EffectiveBinaryPath);
        Assert.Equal(expectedMirroredConfig, outcome.EffectiveConfigPath);
        Assert.Equal(_paths.SystemDefaultStateDir, outcome.EffectiveStateDirectory);
        Assert.True(outcome.Enabled);
        Assert.Empty(outcome.Warnings);

        Assert.True(File.Exists(_paths.SystemServiceBinaryPath));
        Assert.Equal("fake-sing-box-binary", File.ReadAllText(_paths.SystemServiceBinaryPath));

        Assert.True(File.Exists(expectedMirroredConfig));
        Assert.Equal("{\"log\":{\"level\":\"info\"}}", File.ReadAllText(expectedMirroredConfig));

        Assert.True(File.Exists(_sysusersConfPath));
        Assert.Contains("u sing-box - \"sing-box service user\"", File.ReadAllText(_sysusersConfPath));

        string unitText = File.ReadAllText(_paths.SystemSystemdUnitPath);
        Assert.Contains("User=sing-box", unitText);
        Assert.Contains(
            "AmbientCapabilities=CAP_NET_ADMIN CAP_NET_RAW CAP_NET_BIND_SERVICE CAP_SYS_PTRACE CAP_DAC_READ_SEARCH",
            unitText
        );
        Assert.Contains(
            "CapabilityBoundingSet=CAP_NET_ADMIN CAP_NET_RAW CAP_NET_BIND_SERVICE CAP_SYS_PTRACE CAP_DAC_READ_SEARCH",
            unitText
        );
        Assert.Contains("NoNewPrivileges=yes", unitText);
        Assert.Contains("StateDirectory=sheath", unitText);
        Assert.Contains(
            $"ExecStart={_paths.SystemServiceBinaryPath} run -c {expectedMirroredConfig} -D {_paths.SystemDefaultStateDir}",
            unitText);
        Assert.Contains("Restart=on-failure", unitText);
        Assert.Contains("WantedBy=multi-user.target", unitText);

        Assert.Contains(
            runner.Calls,
            c => c.Program == "runuser"
                 && c.Args.SequenceEqual([
                     "-u", "sing-box", "--", _paths.SystemServiceBinaryPath, "check", "-c", expectedMirroredConfig
                 ])
        );
        Assert.Contains(runner.Calls,
            c => c.Program == "systemd-sysusers" && c.Args.SequenceEqual([_sysusersConfPath]));
        Assert.Contains(runner.Calls, c => c.Program == "systemctl" && c.Args.SequenceEqual(["daemon-reload"]));
        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["enable", "sheath.service"]));
    }

    [Fact]
    public async Task Install_MirrorsConfigDirectoryRecursively_AndCleansStaleFilesOnReinstall()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDir = Path.Combine(_tempRoot, "conf-dir");
        string subDir = Path.Combine(sourceDir, "conf.d");
        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "00-base.json"), "{\"a\":1}", ct);
        await File.WriteAllTextAsync(Path.Combine(subDir, "10-outbounds.json"), "{\"b\":2}", ct);

        Directory.CreateDirectory(_paths.SystemConfigDir);
        string staleFile = Path.Combine(_paths.SystemConfigDir, "stale.json");
        await File.WriteAllTextAsync(staleFile, "stale", ct);

        string explicitStateDir = Path.Combine(_tempRoot, "custom-state");
        var runner = new RecordingRunner((program, _) =>
            program == "getenforce"
                ? new ProcessResult(0, "Disabled\n", string.Empty)
                : new ProcessResult(0, string.Empty, string.Empty));
        var procPlatform = new StubProcessPlatform();
        var platform = CreatePlatform(runner, procPlatform, isPrivileged: true);

        var outcome = await platform.InstallAsync(
            new ServiceInstallRequest(
                _sourceBinaryPath,
                sourceDir,
                IsConfigDirectory: true,
                StateDirectory: explicitStateDir,
                Enable: false
            ),
            ct
        );

        Assert.Equal(_paths.SystemConfigDir, outcome.EffectiveConfigPath);
        Assert.Equal(explicitStateDir, outcome.EffectiveStateDirectory);
        Assert.False(File.Exists(staleFile));
        Assert.Equal("{\"a\":1}", File.ReadAllText(Path.Combine(_paths.SystemConfigDir, "00-base.json")));
        Assert.Equal("{\"b\":2}", File.ReadAllText(Path.Combine(_paths.SystemConfigDir, "conf.d", "10-outbounds.json")));

        Assert.Contains(
            runner.Calls,
            c => c.Program == "runuser"
                 && c.Args.SequenceEqual([
                     "-u", "sing-box", "--", "test", "-w", explicitStateDir, "-a", "-x", explicitStateDir
                 ])
        );
        Assert.Contains(
            runner.Calls,
            c => c.Program == "runuser"
                 && c.Args.SequenceEqual([
                     "-u", "sing-box", "--", _paths.SystemServiceBinaryPath, "check", "-C",
                     _paths.SystemConfigDir, "-D", explicitStateDir
                 ])
        );

        string unitText = File.ReadAllText(_paths.SystemSystemdUnitPath);
        Assert.DoesNotContain("StateDirectory=sheath", unitText);
        Assert.Contains($" run -C {_paths.SystemConfigDir} -D {explicitStateDir}", unitText);
        Assert.DoesNotContain(runner.Calls, c => c.Program == "systemd-sysusers");
        Assert.DoesNotContain(runner.Calls, c => c.Program == "systemctl" && c.Args.Contains("enable"));
    }

    [Fact]
    public async Task Install_SeLinuxEnforcing_RunsRestoreconAndThrowsPermissionDeniedOnFailure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner((program, _) => program switch
        {
            "getenforce" => new ProcessResult(0, "Enforcing\n", string.Empty),
            "restorecon" => new ProcessResult(1, string.Empty, "restorecon: permission denied"),
            _ => new ProcessResult(0, string.Empty, string.Empty),
        });
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: true);

        var ex = await Assert.ThrowsAsync<CliCommandException>(() =>
            platform.InstallAsync(
                new ServiceInstallRequest(
                    _sourceBinaryPath,
                    _configFilePath,
                    IsConfigDirectory: false,
                    StateDirectory: null,
                    Enable: false
                ),
                ct
            )
        );

        Assert.Equal(ExitCodes.PermissionDenied, ex.ExitCode);
        Assert.Contains(
            runner.Calls,
            c => c.Program == "restorecon"
                 && c.Args.SequenceEqual(["-F", _paths.SystemServiceBinaryPath, _paths.SystemSystemdUnitPath])
        );
    }

    [Fact]
    public async Task StartAsync_PollsUntilActiveRunning_AndSurfacesJournalLogsOnCrashOrTimeout()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int showCount = 0;
        var runner = new RecordingRunner((program, args) =>
        {
            if (program == "systemctl" && args.Contains("show"))
            {
                showCount++;
                return showCount < 2
                    ? new ProcessResult(0, "ActiveState=activating\nSubState=start-pre\nMainPID=0\nNRestarts=0\n", string.Empty)
                    : new ProcessResult(0, "ActiveState=active\nSubState=running\nMainPID=900\nNRestarts=0\n", string.Empty);
            }

            return new ProcessResult(0, string.Empty, string.Empty);
        });
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: true);

        await platform.StartAsync(TimeSpan.FromSeconds(2), noWait: false, ct);
        Assert.Equal(2, showCount);

        var failedRunner = new RecordingRunner((program, args) =>
        {
            if (program == "systemctl" && args.Contains("show"))
            {
                return new ProcessResult(0, "ActiveState=failed\nSubState=failed\nMainPID=0\nNRestarts=1\n", string.Empty);
            }

            if (program == "journalctl")
            {
                return new ProcessResult(0, "FATAL[0000] configure tun interface: operation not permitted\n", string.Empty);
            }

            return new ProcessResult(0, string.Empty, string.Empty);
        });
        var failedPlatform = CreatePlatform(failedRunner, new StubProcessPlatform(), isPrivileged: true);

        var failedEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            failedPlatform.RestartAsync(TimeSpan.FromSeconds(2), noWait: false, ct));
        Assert.Equal(ExitCodes.GeneralError, failedEx.ExitCode);
        Assert.Contains("operation not permitted", failedEx.Hint, StringComparison.Ordinal);

        var autoRestartRunner = new RecordingRunner((program, args) =>
        {
            if (program == "systemctl" && args.Contains("show"))
            {
                return new ProcessResult(0, "ActiveState=activating\nSubState=auto-restart\nMainPID=0\nNRestarts=1\n", string.Empty);
            }

            if (program == "journalctl")
            {
                return new ProcessResult(0, "FATAL[0000] decode config: invalid json\n", string.Empty);
            }

            return new ProcessResult(0, string.Empty, string.Empty);
        });
        var autoRestartPlatform = CreatePlatform(autoRestartRunner, new StubProcessPlatform(), isPrivileged: true);

        var crashEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            autoRestartPlatform.StartAsync(TimeSpan.FromSeconds(2), noWait: false, ct));
        Assert.Equal(ExitCodes.GeneralError, crashEx.ExitCode);
        Assert.Contains("decode config: invalid json", crashEx.Hint, StringComparison.Ordinal);

        var timeoutRunner = new RecordingRunner((program, args) =>
            program == "systemctl" && args.Contains("show")
                ? new ProcessResult(0, "ActiveState=activating\nSubState=start\nMainPID=0\nNRestarts=0\n", string.Empty)
                : new ProcessResult(0, string.Empty, string.Empty));
        var timeoutPlatform = CreatePlatform(timeoutRunner, new StubProcessPlatform(), isPrivileged: true);

        var timeoutEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            timeoutPlatform.StartAsync(TimeSpan.FromMilliseconds(25), noWait: false, ct));
        Assert.Equal(ExitCodes.Timeout, timeoutEx.ExitCode);
    }

    [Fact]
    public async Task StopAsync_ForceSendsSigkillAndStops()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner();
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: true);

        await platform.StopAsync(TimeSpan.FromSeconds(5), noWait: false, force: true, ct);

        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["kill", "--signal=SIGKILL", "sheath.service"]));
        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["stop", "sheath.service"]));
    }

    [Fact]
    public async Task GetStatusAsync_ParsesSystemctlShowOutputIncludingNRestarts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner((_, _) => new ProcessResult(
            0,
            "LoadState=loaded\nActiveState=active\nSubState=running\nUnitFileState=enabled\nMainPID=4242\nActiveEnterTimestamp=Tue 2026-12-15 10:00:00 UTC\nNRestarts=3\n",
            string.Empty
        ));
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: false);

        ServiceStatusInfo status = await platform.GetStatusAsync(ct);

        Assert.True(status.IsInstalled);
        Assert.Equal("loaded", status.LoadState);
        Assert.Equal("active", status.ActiveState);
        Assert.Equal("running", status.SubState);
        Assert.Equal("enabled", status.UnitFileState);
        Assert.Equal(4242, status.MainPid);
        Assert.Equal("Tue 2026-12-15 10:00:00 UTC", status.ActiveEnterTimestamp);
        Assert.Equal(3, status.RestartCount);
        Assert.Contains(
            runner.Calls,
            c => c.Program == "systemctl" && c.Args.Contains("show") && c.Args.Contains("NRestarts")
        );
    }

    [Fact]
    public async Task StreamLogsAsync_PassesExpectedJournalctlArguments()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var procPlatform = new StubProcessPlatform { ForegroundExitCode = 0 };
        var platform = CreatePlatform(new RecordingRunner(), procPlatform, isPrivileged: false);

        int sysExit = await platform.StreamLogsAsync(follow: false, lines: 50, ct);
        Assert.Equal(0, sysExit);
        Assert.Equal("journalctl", procPlatform.LastForegroundExecutable);
        Assert.Equal(["-u", "sheath.service", "-n", "50", "--no-pager"], procPlatform.LastForegroundArgs);

        int followExit = await platform.StreamLogsAsync(follow: true, lines: 25, ct);
        Assert.Equal(0, followExit);
        Assert.Equal("journalctl", procPlatform.LastForegroundExecutable);
        Assert.Equal(["-u", "sheath.service", "-n", "25", "-f", "--no-pager"],
            procPlatform.LastForegroundArgs);
    }

    [Fact]
    public async Task RemoveAsync_DeletesUnitBinaryMirroredConfigAndEmptyParent_AndReloads()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SystemSystemdUnitPath)!);
        File.WriteAllText(_paths.SystemSystemdUnitPath, "[Unit]");
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SystemServiceBinaryPath)!);
        File.WriteAllText(_paths.SystemServiceBinaryPath, "bin");
        Directory.CreateDirectory(_paths.SystemConfigDir);
        File.WriteAllText(Path.Combine(_paths.SystemConfigDir, "config.json"), "{}");

        var runner = new RecordingRunner();
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: true);

        await platform.RemoveAsync(ct);

        Assert.False(File.Exists(_paths.SystemSystemdUnitPath));
        Assert.False(File.Exists(_paths.SystemServiceBinaryPath));
        Assert.False(Directory.Exists(_paths.SystemConfigDir));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_paths.SystemConfigDir)!));
        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["stop", "sheath.service"]));
        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["disable", "sheath.service"]));
        Assert.Contains(runner.Calls, c => c.Program == "systemctl" && c.Args.SequenceEqual(["daemon-reload"]));
    }

    private LinuxServicePlatform CreatePlatform(
        IProcessRunner runner,
        IProcessPlatform processPlatform,
        bool isPrivileged = false
    ) =>
        new(
            _paths,
            runner,
            processPlatform,
            () => isPrivileged,
            _sysusersConfPath,
            TimeSpan.FromMilliseconds(5)
        );

    private sealed record RecordedCall(string Program, IReadOnlyList<string> Args);

    private sealed class RecordingRunner(
        Func<string, IReadOnlyList<string>, ProcessResult>? handler = null
    ) : IProcessRunner
    {
        public List<RecordedCall> Calls { get; } = [];

        public Task<ProcessResult> RunAsync(
            string programName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken ct = default
        )
        {
            Calls.Add(new RecordedCall(programName, [.. arguments]));
            ProcessResult result = handler is not null
                ? handler(programName, arguments)
                : new ProcessResult(0, string.Empty, string.Empty);
            return Task.FromResult(result);
        }
    }

    private sealed class StubProcessPlatform : IProcessPlatform
    {
        public bool SudoInvocation { get; init; }
        public string? LastCheckedStateDir { get; private set; }
        public string? LastForegroundExecutable { get; private set; }
        public IReadOnlyList<string>? LastForegroundArgs { get; private set; }
        public int ForegroundExitCode { get; init; }

        public bool IsSudoInvocation() => SudoInvocation;

        public void EnsureNotSudoInvocation()
        {
            if (SudoInvocation)
            {
                throw new UnauthorizedAccessException("sudo invocation not allowed");
            }
        }

        public SheathPaths ResolveCallerPaths(SheathPaths defaultPaths) => defaultPaths;

        public void EnsureStateDirectoryWritable(string stateDir) =>
            LastCheckedStateDir = stateDir;

        public Task<int> RunForegroundAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken ct = default
        )
        {
            LastForegroundExecutable = executablePath;
            LastForegroundArgs = [.. arguments];
            return Task.FromResult(ForegroundExitCode);
        }
    }
}
