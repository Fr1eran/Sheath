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
            userSystemdUnitPath: Path.Combine(_tempRoot, "user-systemd", "sheath.service"),
            systemScopeLibexecDir: Path.Combine(_tempRoot, "usr-local-libexec-sheath")
        );

        _sourceBinaryPath = Path.Combine(_tempRoot, "src-bin", SheathPaths.CoreExecutableName);
        Directory.CreateDirectory(Path.GetDirectoryName(_sourceBinaryPath)!);
        File.WriteAllText(_sourceBinaryPath, "fake-sing-box-binary");

        _configFilePath = Path.Combine(_tempRoot, "etc-sing-box", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_configFilePath)!);
        File.WriteAllText(_configFilePath, "{}");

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
    public void IsUnitInstalled_ReflectsUnitFilePresenceForSystemAndUser()
    {
        var platform = CreatePlatform(new RecordingRunner(), new StubProcessPlatform());

        Assert.False(platform.IsUnitInstalled(ServiceScope.System));
        Assert.False(platform.IsUnitInstalled(ServiceScope.User));

        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SystemSystemdUnitPath)!);
        File.WriteAllText(_paths.SystemSystemdUnitPath, "[Unit]");
        Assert.True(platform.IsUnitInstalled(ServiceScope.System));
        Assert.False(platform.IsUnitInstalled(ServiceScope.User));

        Directory.CreateDirectory(Path.GetDirectoryName(_paths.UserSystemdUnitPath)!);
        File.WriteAllText(_paths.UserSystemdUnitPath, "[Unit]");
        Assert.True(platform.IsUnitInstalled(ServiceScope.User));
    }

    [Fact]
    public async Task SystemManagementOps_ThrowUnauthorizedWhenNotPrivileged_WhileReadOpsSucceed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner((_, _) => new ProcessResult(
            0,
            "LoadState=loaded\nActiveState=active\nSubState=running\nUnitFileState=enabled\nMainPID=123\nActiveEnterTimestamp=Mon 2026-12-15 16:00:00 UTC\n",
            string.Empty
        ));
        var procPlatform = new StubProcessPlatform();
        var platform = CreatePlatform(runner, procPlatform, isPrivileged: false);

        var request = new ServiceInstallRequest(
            ServiceScope.System,
            _sourceBinaryPath,
            _configFilePath,
            IsConfigDirectory: false,
            StateDirectory: null,
            Enable: true
        );

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => platform.InstallAsync(request, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => platform.RemoveAsync(ServiceScope.System, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.StartAsync(ServiceScope.System, TimeSpan.FromSeconds(5), noWait: true, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.StopAsync(ServiceScope.System, TimeSpan.FromSeconds(5), noWait: true, force: false, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.RestartAsync(ServiceScope.System, TimeSpan.FromSeconds(5), noWait: true, ct));

        ServiceStatusInfo status = await platform.GetStatusAsync(ServiceScope.System, ct);
        Assert.Equal("active", status.ActiveState);
        Assert.Equal(123, status.MainPid);

        int logsExit = await platform.StreamLogsAsync(ServiceScope.System, follow: false, lines: 20, ct);
        Assert.Equal(0, logsExit);
    }

    [Fact]
    public async Task UserScopeOps_EnforceEnsureNotSudoInvocation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner();
        var procPlatform = new StubProcessPlatform { SudoInvocation = true };
        var platform = CreatePlatform(runner, procPlatform, isPrivileged: true);

        var request = new ServiceInstallRequest(
            ServiceScope.User,
            _sourceBinaryPath,
            _configFilePath,
            IsConfigDirectory: false,
            StateDirectory: null,
            Enable: false
        );

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => platform.InstallAsync(request, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => platform.RemoveAsync(ServiceScope.User, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.StartAsync(ServiceScope.User, TimeSpan.FromSeconds(5), noWait: true, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.StopAsync(ServiceScope.User, TimeSpan.FromSeconds(5), noWait: true, force: false, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.RestartAsync(ServiceScope.User, TimeSpan.FromSeconds(5), noWait: true, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => platform.GetStatusAsync(ServiceScope.User, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            platform.StreamLogsAsync(ServiceScope.User, follow: false, lines: 10, ct));
    }

    [Fact]
    public async Task InstallSystem_CreatesSysusersCopiesBinaryWritesUnitAndReloadsSystemd()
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
                ServiceScope.System,
                _sourceBinaryPath,
                _configFilePath,
                IsConfigDirectory: false,
                StateDirectory: null,
                Enable: true
            ),
            ct
        );

        Assert.Equal(_paths.SystemSystemdUnitPath, outcome.UnitFilePath);
        Assert.Equal(_paths.SystemServiceBinaryPath, outcome.EffectiveBinaryPath);
        Assert.Equal(_paths.SystemDefaultStateDir, outcome.EffectiveStateDirectory);
        Assert.True(outcome.Enabled);
        Assert.Empty(outcome.Warnings);

        Assert.True(File.Exists(_paths.SystemServiceBinaryPath));
        Assert.Equal("fake-sing-box-binary", File.ReadAllText(_paths.SystemServiceBinaryPath));

        Assert.True(File.Exists(_sysusersConfPath));
        Assert.Contains("u sing-box - \"sing-box service user\"", File.ReadAllText(_sysusersConfPath));

        string unitText = File.ReadAllText(_paths.SystemSystemdUnitPath);
        Assert.Contains("User=sing-box", unitText);
        Assert.Contains("AmbientCapabilities=CAP_NET_ADMIN CAP_NET_RAW CAP_NET_BIND_SERVICE", unitText);
        Assert.Contains("CapabilityBoundingSet=CAP_NET_ADMIN CAP_NET_RAW CAP_NET_BIND_SERVICE", unitText);
        Assert.Contains("NoNewPrivileges=yes", unitText);
        Assert.Contains("StateDirectory=sheath", unitText);
        Assert.Contains(
            $"ExecStart={_paths.SystemServiceBinaryPath} run -c {_configFilePath} -D {_paths.SystemDefaultStateDir}",
            unitText);
        Assert.Contains("Restart=on-failure", unitText);
        Assert.Contains("WantedBy=multi-user.target", unitText);

        Assert.Contains(runner.Calls,
            c => c.Program == "systemd-sysusers" && c.Args.SequenceEqual([_sysusersConfPath]));
        Assert.Contains(runner.Calls, c => c.Program == "systemctl" && c.Args.SequenceEqual(["daemon-reload"]));
        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["enable", "sheath.service"]));
    }

    [Fact]
    public async Task InstallSystem_WithExplicitStateDir_OmitsStateDirectoryDirectiveAndChecksWritable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string explicitStateDir = Path.Combine(_tempRoot, "custom-state");
        var runner = new RecordingRunner((program, _) =>
            program == "getenforce"
                ? new ProcessResult(0, "Disabled\n", string.Empty)
                : new ProcessResult(0, string.Empty, string.Empty));
        var procPlatform = new StubProcessPlatform();
        var platform = CreatePlatform(runner, procPlatform, isPrivileged: true);

        var outcome = await platform.InstallAsync(
            new ServiceInstallRequest(
                ServiceScope.System,
                _sourceBinaryPath,
                Path.Combine(_tempRoot, "conf-dir"),
                IsConfigDirectory: true,
                StateDirectory: explicitStateDir,
                Enable: false
            ),
            ct
        );

        Assert.Equal(explicitStateDir, outcome.EffectiveStateDirectory);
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
                     Path.Combine(_tempRoot, "conf-dir"), "-D", explicitStateDir
                 ])
        );

        string unitText = File.ReadAllText(_paths.SystemSystemdUnitPath);
        Assert.DoesNotContain("StateDirectory=sheath", unitText);
        Assert.Contains($" run -C {Path.Combine(_tempRoot, "conf-dir")} -D {explicitStateDir}", unitText);
        Assert.DoesNotContain(runner.Calls, c => c.Program == "systemd-sysusers");
        Assert.DoesNotContain(runner.Calls, c => c.Program == "systemctl" && c.Args.Contains("enable"));
    }

    [Fact]
    public async Task InstallSystem_SeLinuxEnforcing_RunsRestoreconAndThrowsPermissionDeniedOnFailure()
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
                    ServiceScope.System,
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
    public async Task InstallUser_DoesNotCopyBinary_AndWarnsWhenLingerIsDisabled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner((program, _) => program switch
        {
            "loginctl" => new ProcessResult(0, "Linger=no\n", string.Empty),
            _ => new ProcessResult(0, string.Empty, string.Empty),
        });
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: false, currentUser: "arch");

        var outcome = await platform.InstallAsync(
            new ServiceInstallRequest(
                ServiceScope.User,
                _sourceBinaryPath,
                _configFilePath,
                IsConfigDirectory: false,
                StateDirectory: null,
                Enable: true
            ),
            ct
        );

        Assert.Equal(_paths.UserSystemdUnitPath, outcome.UnitFilePath);
        Assert.Equal(_sourceBinaryPath, outcome.EffectiveBinaryPath);
        Assert.False(File.Exists(_paths.SystemServiceBinaryPath));

        string unitText = File.ReadAllText(_paths.UserSystemdUnitPath);
        Assert.Contains($"ExecStart={_sourceBinaryPath} run -c {_configFilePath} -D {_paths.StateDir}", unitText);
        Assert.Contains("WantedBy=default.target", unitText);
        Assert.DoesNotContain("User=sing-box", unitText);

        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["--user", "daemon-reload"]));
        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["--user", "enable", "sheath.service"]));
        Assert.Contains(runner.Calls,
            c => c.Program == "loginctl" && c.Args.SequenceEqual(["show-user", "arch", "-p", "Linger"]));

        Assert.Single(outcome.Warnings);
        Assert.Contains("Linger=no", outcome.Warnings[0]);
    }

    [Fact]
    public async Task StartAsync_PollsUntilActiveRunning_AndThrowsOnFailedOrTimeout()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int showCount = 0;
        var runner = new RecordingRunner((program, args) =>
        {
            if (program == "systemctl" && args.Contains("show"))
            {
                showCount++;
                return showCount < 2
                    ? new ProcessResult(0, "ActiveState=activating\nSubState=start-pre\nMainPID=0\n", string.Empty)
                    : new ProcessResult(0, "ActiveState=active\nSubState=running\nMainPID=900\n", string.Empty);
            }

            return new ProcessResult(0, string.Empty, string.Empty);
        });
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: true);

        await platform.StartAsync(ServiceScope.System, TimeSpan.FromSeconds(2), noWait: false, ct);
        Assert.Equal(2, showCount);

        var failedRunner = new RecordingRunner((program, args) =>
            program == "systemctl" && args.Contains("show")
                ? new ProcessResult(0, "ActiveState=failed\nSubState=failed\nMainPID=0\n", string.Empty)
                : new ProcessResult(0, string.Empty, string.Empty));
        var failedPlatform = CreatePlatform(failedRunner, new StubProcessPlatform(), isPrivileged: true);

        var failedEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            failedPlatform.RestartAsync(ServiceScope.System, TimeSpan.FromSeconds(2), noWait: false, ct));
        Assert.Equal(ExitCodes.GeneralError, failedEx.ExitCode);

        var timeoutRunner = new RecordingRunner((program, args) =>
            program == "systemctl" && args.Contains("show")
                ? new ProcessResult(0, "ActiveState=activating\nSubState=start\nMainPID=0\n", string.Empty)
                : new ProcessResult(0, string.Empty, string.Empty));
        var timeoutPlatform = CreatePlatform(timeoutRunner, new StubProcessPlatform(), isPrivileged: true);

        var timeoutEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            timeoutPlatform.StartAsync(ServiceScope.System, TimeSpan.FromMilliseconds(25), noWait: false, ct));
        Assert.Equal(ExitCodes.Timeout, timeoutEx.ExitCode);
    }

    [Fact]
    public async Task StopAsync_ForceSendsSigkillAndStops()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner();
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: true);

        await platform.StopAsync(ServiceScope.System, TimeSpan.FromSeconds(5), noWait: false, force: true, ct);

        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["kill", "--signal=SIGKILL", "sheath.service"]));
        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["stop", "sheath.service"]));
    }

    [Fact]
    public async Task GetStatusAsync_ParsesSystemctlShowOutput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingRunner((_, _) => new ProcessResult(
            0,
            "LoadState=loaded\nActiveState=active\nSubState=running\nUnitFileState=enabled\nMainPID=4242\nActiveEnterTimestamp=Tue 2026-12-15 10:00:00 UTC\n",
            string.Empty
        ));
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: false);

        ServiceStatusInfo status = await platform.GetStatusAsync(ServiceScope.User, ct);

        Assert.Equal(ServiceScope.User, status.Scope);
        Assert.True(status.IsInstalled);
        Assert.Equal("loaded", status.LoadState);
        Assert.Equal("active", status.ActiveState);
        Assert.Equal("running", status.SubState);
        Assert.Equal("enabled", status.UnitFileState);
        Assert.Equal(4242, status.MainPid);
        Assert.Equal("Tue 2026-12-15 10:00:00 UTC", status.ActiveEnterTimestamp);
        Assert.Contains(runner.Calls, c => c.Program == "systemctl" && c.Args[0] == "--user" && c.Args[1] == "show");
    }

    [Fact]
    public async Task StreamLogsAsync_PassesExpectedJournalctlArguments()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var procPlatform = new StubProcessPlatform { ForegroundExitCode = 0 };
        var platform = CreatePlatform(new RecordingRunner(), procPlatform, isPrivileged: false);

        int sysExit = await platform.StreamLogsAsync(ServiceScope.System, follow: false, lines: 50, ct);
        Assert.Equal(0, sysExit);
        Assert.Equal("journalctl", procPlatform.LastForegroundExecutable);
        Assert.Equal(["-u", "sheath.service", "-n", "50", "--no-pager"], procPlatform.LastForegroundArgs);

        int userExit = await platform.StreamLogsAsync(ServiceScope.User, follow: true, lines: 25, ct);
        Assert.Equal(0, userExit);
        Assert.Equal("journalctl", procPlatform.LastForegroundExecutable);
        Assert.Equal(["--user", "-u", "sheath.service", "-n", "25", "-f", "--no-pager"],
            procPlatform.LastForegroundArgs);
    }

    [Fact]
    public async Task RemoveAsync_DeletesUnitAndSystemBinaryAndReloads()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SystemSystemdUnitPath)!);
        File.WriteAllText(_paths.SystemSystemdUnitPath, "[Unit]");
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SystemServiceBinaryPath)!);
        File.WriteAllText(_paths.SystemServiceBinaryPath, "bin");

        var runner = new RecordingRunner();
        var platform = CreatePlatform(runner, new StubProcessPlatform(), isPrivileged: true);

        await platform.RemoveAsync(ServiceScope.System, ct);

        Assert.False(File.Exists(_paths.SystemSystemdUnitPath));
        Assert.False(File.Exists(_paths.SystemServiceBinaryPath));
        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["stop", "sheath.service"]));
        Assert.Contains(runner.Calls,
            c => c.Program == "systemctl" && c.Args.SequenceEqual(["disable", "sheath.service"]));
        Assert.Contains(runner.Calls, c => c.Program == "systemctl" && c.Args.SequenceEqual(["daemon-reload"]));
    }

    private LinuxServicePlatform CreatePlatform(
        IProcessRunner runner,
        IProcessPlatform processPlatform,
        bool isPrivileged = false,
        string currentUser = "tester"
    ) =>
        new(
            _paths,
            runner,
            processPlatform,
            () => isPrivileged,
            () => currentUser,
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