using System.ComponentModel;
using System.Diagnostics;
using Sheath.Platform;
using Sheath.Platform.Linux;

namespace Sheath.Tests;

public sealed class LinuxProcessPlatformTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly LinuxProcessPlatform _platform = new();

    public LinuxProcessPlatformTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-platform-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            if (!OperatingSystem.IsWindows())
            {
                foreach (string file in Directory.EnumerateFiles(_tempRoot, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    catch
                    {
                        // Best-effort cleanup
                    }
                }
            }

            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ParseProcStat_ParsesStartTimeAndRss_IncludingParensInComm()
    {
        const string stat =
            "1234 (my (weird) proc) S 1 1234 1234 0 -1 4194304 10 0 0 0 1 2 0 0 20 0 1 0 9876543 10485760 250 18446744073709551615 0 0 0 0 0 0 0 0 0 0 0 0 17 0 0 0 0 0 0";

        (long StartTimeTicks, long RssBytes)? parsed = LinuxProcessPlatform.ParseProcStat(stat, pageSize: 4096);

        Assert.NotNull(parsed);
        Assert.Equal(9876543L, parsed.Value.StartTimeTicks);
        Assert.Equal(250L * 4096L, parsed.Value.RssBytes);
    }

    [Fact]
    public void ParseProcStat_ReturnsNullForZombieOrMalformed()
    {
        const string zombie =
            "1234 (sing-box) Z 1 1234 1234 0 -1 4194304 10 0 0 0 1 2 0 0 20 0 1 0 9876543 0 0 0";

        Assert.Null(LinuxProcessPlatform.ParseProcStat(zombie, pageSize: 4096));
        Assert.Null(LinuxProcessPlatform.ParseProcStat("1234 (broken", pageSize: 4096));
        Assert.Null(LinuxProcessPlatform.ParseProcStat("1234 (short) S 1 2", pageSize: 4096));
    }

    [Fact]
    public void ProbeProcess_ProbesCurrentAndMissingProcess()
    {
        (long StartTimeTicks, long RssBytes)? self = _platform.ProbeProcess(Environment.ProcessId);

        Assert.NotNull(self);
        Assert.True(self.Value.StartTimeTicks > 0);
        Assert.True(self.Value.RssBytes > 0);
        Assert.Null(_platform.ProbeProcess(-1));
    }

    [Fact]
    public void SudoInvocationGuard_RequiresPrivilegedProcessAndSudoOrDoasEnv()
    {
        Assert.False(LinuxProcessPlatform.IsSudoInvocation(false, _ => "1000"));
        Assert.False(LinuxProcessPlatform.IsSudoInvocation(true, _ => null));
        Assert.True(LinuxProcessPlatform.IsSudoInvocation(true, name => name == "SUDO_UID" ? "1000" : null));
        Assert.True(LinuxProcessPlatform.IsSudoInvocation(true, name => name == "DOAS_USER" ? "alice" : null));

        if (!Environment.IsPrivilegedProcess)
        {
            string? original = Environment.GetEnvironmentVariable("SUDO_UID");
            try
            {
                Environment.SetEnvironmentVariable("SUDO_UID", "1000");
                Assert.False(_platform.IsSudoInvocation());
                _platform.EnsureNotSudoInvocation();
            }
            finally
            {
                Environment.SetEnvironmentVariable("SUDO_UID", original);
            }
        }
    }

    [Fact]
    public void EnsureStateDirectoryWritable_ThrowsWithHintForReadOnlyFile()
    {
        string missingDir = Path.Combine(_tempRoot, "missing");
        _platform.EnsureStateDirectoryWritable(missingDir);

        string stateDir = Path.Combine(_tempRoot, "state");
        Directory.CreateDirectory(stateDir);
        string writableFile = Path.Combine(stateDir, "ok.json");
        File.WriteAllText(writableFile, "{}");
        _platform.EnsureStateDirectoryWritable(stateDir);

        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        string readOnlyFile = Path.Combine(stateDir, "locked.db");
        File.WriteAllText(readOnlyFile, "data");
        File.SetUnixFileMode(readOnlyFile, UnixFileMode.UserRead);

        var ex = Assert.Throws<UnauthorizedAccessException>(
            () => _platform.EnsureStateDirectoryWritable(stateDir)
        );
        Assert.Contains("chown", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(readOnlyFile, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("FATAL[0000] configure tun interface: operation not permitted", true)]
    [InlineData("FATAL[0000] listen tcp :80: bind: permission denied", true)]
    [InlineData("ERROR[0000] netlink: Operation Not Permitted", true)]
    [InlineData("FATAL[0000] decode config: unexpected EOF", false)]
    [InlineData("FATAL[0000] listen tcp 127.0.0.1:1080: bind: address already in use", false)]
    public void MatchesPermissionDeniedSignature_MatchesExpectedPatterns(string line, bool expected)
    {
        Assert.Equal(expected, _platform.MatchesPermissionDeniedSignature([line]));
    }

    [Fact]
    public async Task RunForegroundAsync_CapturesBoundedTailAndExitCode()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        var result = await _platform.RunForegroundAsync(
            "/bin/sh",
            ["-c", "i=1; while [ $i -le 40 ]; do echo \"line-$i\"; i=$((i + 1)); done; exit 7"],
            _tempRoot,
            elevate: false,
            ct
        );

        Assert.Equal(7, result.ExitCode);
        Assert.Equal(32, result.TailLines.Count);
        Assert.True(result.Elapsed >= TimeSpan.Zero);
        Assert.Equal("line-9", result.TailLines[0]);
        Assert.Equal("line-40", result.TailLines[^1]);
    }

    [Fact]
    public async Task StartDetachedAndSendSignal_StartsProbesAndStopsProcess()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string logPath = Path.Combine(_tempRoot, "sing-box.log");
        File.WriteAllText(logPath, string.Empty);

        var started = await _platform.StartDetachedAsync(
            "/bin/sh",
            ["-c", "echo detached-ok; exec sleep 30"],
            _tempRoot,
            logPath,
            elevate: false,
            ct
        );

        try
        {
            Assert.True(started.Pid > 0);
            Assert.True(started.StartTimeTicks > 0);

            var probe = _platform.ProbeProcess(started.Pid);
            Assert.NotNull(probe);
            Assert.Equal(started.StartTimeTicks, probe.Value.StartTimeTicks);

            for (int i = 0; i < 40 && !File.ReadAllText(logPath).Contains("detached-ok", StringComparison.Ordinal); i++)
            {
                await Task.Delay(15, ct);
            }

            bool signaled = await _platform.SendSignalAsync(
                started.Pid,
                forceKill: false,
                elevated: false,
                ct: ct
            );
            Assert.True(signaled);

            // Wait briefly for the detached process to terminate and be reaped.
            for (int i = 0; i < 40 && _platform.ProbeProcess(started.Pid) is not null; i++)
            {
                await Task.Delay(25, ct);
            }

            Assert.Null(_platform.ProbeProcess(started.Pid));
            Assert.False(await _platform.SendSignalAsync(-1, forceKill: true, elevated: false, ct: ct));
            Assert.Contains("detached-ok", await File.ReadAllTextAsync(logPath, ct));
        }
        finally
        {
            await _platform.SendSignalAsync(started.Pid, forceKill: true, elevated: false, ct: CancellationToken.None);
        }
    }

    [Fact]
    public void BuildElevationValidationStartInfo_SelectsInteractiveOrNonInteractiveSudo()
    {
        ProcessStartInfo interactive = LinuxProcessPlatform.BuildElevationValidationStartInfo(allowInteractivePrompt: true);
        Assert.Equal("sudo", interactive.FileName);
        Assert.False(interactive.RedirectStandardOutput);
        Assert.False(interactive.RedirectStandardError);
        Assert.Equal(["-v"], interactive.ArgumentList);

        ProcessStartInfo nonInteractive = LinuxProcessPlatform.BuildElevationValidationStartInfo(allowInteractivePrompt: false);
        Assert.Equal("sudo", nonInteractive.FileName);
        Assert.True(nonInteractive.RedirectStandardOutput);
        Assert.True(nonInteractive.RedirectStandardError);
        Assert.Equal(["-n", "true"], nonInteractive.ArgumentList);
    }

    [Fact]
    public void BuildForegroundStartInfo_UsesSudoSetprivWithMinimalCapabilitiesWhenElevated()
    {
        ProcessStartInfo elevated = LinuxProcessPlatform.BuildForegroundStartInfo(
            "/usr/bin/sing-box",
            ["run", "-c", "/etc/sing-box/config.json"],
            _tempRoot,
            elevate: true,
            uid: 1000,
            gid: 1000
        );
        Assert.Equal("sudo", elevated.FileName);
        Assert.True(elevated.RedirectStandardOutput);
        Assert.True(elevated.RedirectStandardError);
        Assert.Equal(
            [
                "-n",
                "--",
                "setpriv",
                "--reuid=1000",
                "--regid=1000",
                "--init-groups",
                "--no-new-privs",
                "--reset-env",
                "--inh-caps=-all,+net_admin,+net_bind_service,+sys_ptrace,+dac_read_search",
                "--ambient-caps=-all,+net_admin,+net_bind_service,+sys_ptrace,+dac_read_search",
                "--bounding-set=-all,+net_admin,+net_bind_service,+sys_ptrace,+dac_read_search",
                "--",
                "/usr/bin/sing-box",
                "run",
                "-c",
                "/etc/sing-box/config.json",
            ],
            elevated.ArgumentList
        );
        Assert.DoesNotContain(
            elevated.ArgumentList,
            static arg => arg.Contains("securebits", StringComparison.Ordinal)
                || arg.Contains("keep_caps", StringComparison.Ordinal)
        );

        if (!OperatingSystem.IsWindows())
        {
            ProcessStartInfo currentUserElevated = LinuxProcessPlatform.BuildForegroundStartInfo(
                "/usr/bin/sing-box",
                ["run"],
                _tempRoot,
                elevate: true
            );
            Assert.Contains(currentUserElevated.ArgumentList, static a => a.StartsWith("--reuid=", StringComparison.Ordinal));
            Assert.Contains(currentUserElevated.ArgumentList, static a => a.StartsWith("--regid=", StringComparison.Ordinal));
            Assert.Contains("--no-new-privs", currentUserElevated.ArgumentList);
            Assert.Contains("--reset-env", currentUserElevated.ArgumentList);
        }

        ProcessStartInfo direct = LinuxProcessPlatform.BuildForegroundStartInfo(
            "/usr/bin/sing-box",
            ["run"],
            _tempRoot,
            elevate: false
        );
        Assert.Equal("/usr/bin/sing-box", direct.FileName);
        Assert.Equal(["run"], direct.ArgumentList);
    }

    [Fact]
    public void BuildDetachedStartInfo_UsesSetsidForkWithPidFileAndSudoSetpriv()
    {
        string pidFile = Path.Combine(_tempRoot, "pid");
        string logFile = Path.Combine(_tempRoot, "sing-box.log");

        ProcessStartInfo direct = LinuxProcessPlatform.BuildDetachedStartInfo(
            "/usr/bin/sing-box",
            ["run", "-c", "a.json"],
            _tempRoot,
            logFile,
            pidFile,
            elevate: false
        );
        Assert.Equal("setsid", direct.FileName);
        Assert.Equal("--fork", direct.ArgumentList[0]);
        Assert.Equal("/bin/sh", direct.ArgumentList[1]);
        Assert.Equal("-c", direct.ArgumentList[2]);
        Assert.Contains("exec \"$@\"", direct.ArgumentList[3], StringComparison.Ordinal);
        Assert.Equal(["_", pidFile, logFile, "/usr/bin/sing-box", "run", "-c", "a.json"], direct.ArgumentList.Skip(4));

        ProcessStartInfo elevated = LinuxProcessPlatform.BuildDetachedStartInfo(
            "/usr/bin/sing-box",
            ["run"],
            _tempRoot,
            logFile,
            pidFile,
            elevate: true,
            uid: 1000,
            gid: 1000
        );
        Assert.Equal("sudo", elevated.FileName);
        Assert.Equal(
            [
                "-n",
                "setsid",
                "--fork",
                "setpriv",
                "--reuid=1000",
                "--regid=1000",
                "--init-groups",
                "--no-new-privs",
                "--reset-env",
                "--inh-caps=-all,+net_admin,+net_bind_service,+sys_ptrace,+dac_read_search",
                "--ambient-caps=-all,+net_admin,+net_bind_service,+sys_ptrace,+dac_read_search",
                "--bounding-set=-all,+net_admin,+net_bind_service,+sys_ptrace,+dac_read_search",
                "--",
                "/bin/sh",
                "-c",
            ],
            elevated.ArgumentList.Take(15)
        );
        Assert.Contains("exec \"$@\"", elevated.ArgumentList[15], StringComparison.Ordinal);
        Assert.Equal(["_", pidFile, logFile, "/usr/bin/sing-box", "run"], elevated.ArgumentList.Skip(16));
        Assert.DoesNotContain(
            elevated.ArgumentList,
            static arg => arg.Contains("securebits", StringComparison.Ordinal)
                || arg.Contains("keep_caps", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task WaitForDetachedStartAsync_PollsPidFileAndProcStatUntilStartTimeTicksPositive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string pidFile = Path.Combine(_tempRoot, "delayed.pid");

        _ = Task.Run(async () =>
        {
            await Task.Delay(30, ct);
            await File.WriteAllTextAsync(pidFile, "4242\n", ct);
        }, ct);

        int probeCalls = 0;
        DetachedStartResult result = await LinuxProcessPlatform.WaitForDetachedStartAsync(
            pidFile,
            pid =>
            {
                Assert.Equal(4242, pid);
                probeCalls++;
                return probeCalls < 3 ? null : (987654L, 1024L);
            },
            pidTimeout: TimeSpan.FromMilliseconds(500),
            statTimeout: TimeSpan.FromMilliseconds(300),
            pollInterval: TimeSpan.FromMilliseconds(10),
            ct: ct
        );

        Assert.Equal(4242, result.Pid);
        Assert.Equal(987654L, result.StartTimeTicks);
        Assert.True(probeCalls >= 3);
    }

    [Fact]
    public async Task WaitForDetachedStartAsync_ThrowsInsteadOfReturningZero_WhenStatNeverBecomesPositive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string pidFile = Path.Combine(_tempRoot, "fast-exit.pid");
        await File.WriteAllTextAsync(pidFile, "5150\n", ct);

        DetachedProcessStartException ex = await Assert.ThrowsAsync<DetachedProcessStartException>(
            () => LinuxProcessPlatform.WaitForDetachedStartAsync(
                pidFile,
                _ => (0L, 1024L),
                pidTimeout: TimeSpan.FromMilliseconds(100),
                statTimeout: TimeSpan.FromMilliseconds(60),
                pollInterval: TimeSpan.FromMilliseconds(10),
                ct: ct
            )
        );

        Assert.True(ex.PidCaptured);
    }

    [Fact]
    public void BuildElevatedKillStartInfo_UsesSudoNonInteractiveKill()
    {
        ProcessStartInfo term = LinuxProcessPlatform.BuildElevatedKillStartInfo(1234, forceKill: false);
        Assert.Equal("sudo", term.FileName);
        Assert.True(term.RedirectStandardOutput);
        Assert.True(term.RedirectStandardError);
        Assert.Equal(["-n", "kill", "-TERM", "1234"], term.ArgumentList);

        ProcessStartInfo kill = LinuxProcessPlatform.BuildElevatedKillStartInfo(5678, forceKill: true);
        Assert.Equal(["-n", "kill", "-KILL", "5678"], kill.ArgumentList);
    }

    [Fact]
    public async Task WaitForDetachedStartAsync_ThrowsWithPidCapturedFalse_WhenPidFileTimesOut()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string missingPidFile = Path.Combine(_tempRoot, "missing.pid");

        DetachedProcessStartException ex = await Assert.ThrowsAsync<DetachedProcessStartException>(
            () => LinuxProcessPlatform.WaitForDetachedStartAsync(
                missingPidFile,
                _ => (1234L, 1024L),
                pidTimeout: TimeSpan.FromMilliseconds(60),
                statTimeout: TimeSpan.FromMilliseconds(60),
                pollInterval: TimeSpan.FromMilliseconds(10),
                ct: ct
            )
        );

        Assert.False(ex.PidCaptured);
    }

    [Theory]
    [InlineData("Name:\tsing-box\nUid:\t1000\t1000\t1000\t1000\nGid:\t1000\t1000\t1000\t1000\n", 1000u)]
    [InlineData("Uid:\t0\t0\t0\t0\n", 0u)]
    [InlineData("Uid:   42 42 42 42", 42u)]
    [InlineData("Name:\tsing-box\nGid:\t1000\t1000\t1000\t1000\n", null)]
    [InlineData("Uid:\t\n", null)]
    [InlineData("Uid:\tnot-a-uid\t1000\n", null)]
    public void ParseProcStatusUid_ParsesRealUidAndHandlesMalformed(string statusContent, uint? expectedUid)
    {
        Assert.Equal(expectedUid, LinuxProcessPlatform.ParseProcStatusUid(statusContent));
    }

    [Fact]
    public void RequiresPrivilegedSignal_ComparesProcessUidWithCurrentUidAndDefaultsTrueWhenUnreadable()
    {
        Assert.False(LinuxProcessPlatform.RequiresPrivilegedSignal(
            1234,
            _ => "Name:\tsing-box\nUid:\t1000\t1000\t1000\t1000\n",
            currentUid: 1000));

        Assert.True(LinuxProcessPlatform.RequiresPrivilegedSignal(
            1234,
            _ => "Name:\tsing-box\nUid:\t0\t0\t0\t0\n",
            currentUid: 1000));

        Assert.True(LinuxProcessPlatform.RequiresPrivilegedSignal(
            1234,
            _ => null,
            currentUid: 1000));

        Assert.True(LinuxProcessPlatform.RequiresPrivilegedSignal(
            1234,
            _ => "Name:\tsing-box\n",
            currentUid: 1000));

        Assert.True(LinuxProcessPlatform.RequiresPrivilegedSignal(
            0,
            _ => "Uid:\t1000\t1000\t1000\t1000\n",
            currentUid: 1000));

        if (!OperatingSystem.IsWindows())
        {
            Assert.False(_platform.RequiresPrivilegedSignal(Environment.ProcessId));
            Assert.True(_platform.RequiresPrivilegedSignal(-1));
        }
    }

    [Fact]
    public async Task SendSignalAsync_TriesUnprivilegedKillFirstEvenWhenElevated_AndFallsBackOnEPerm()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int validateCalls = 0;
        int elevatedKillCalls = 0;

        bool unprivilegedSuccess = await LinuxProcessPlatform.SendSignalAsync(
            pid: 4242,
            forceKill: false,
            elevated: true,
            allowInteractivePrompt: true,
            sendKill: (pid, sig) =>
            {
                Assert.Equal(4242, pid);
                Assert.Equal(15, sig);
                return (0, 0);
            },
            validateElevation: (_, _) =>
            {
                validateCalls++;
                return Task.CompletedTask;
            },
            sendElevatedKill: (_, _, _) =>
            {
                elevatedKillCalls++;
                return Task.FromResult(true);
            },
            ct: ct);

        Assert.True(unprivilegedSuccess);
        Assert.Equal(0, validateCalls);
        Assert.Equal(0, elevatedKillCalls);

        bool missingProcess = await LinuxProcessPlatform.SendSignalAsync(
            pid: 4242,
            forceKill: true,
            elevated: true,
            allowInteractivePrompt: false,
            sendKill: (_, sig) =>
            {
                Assert.Equal(9, sig);
                return (-1, 3); // ESRCH
            },
            validateElevation: (_, _) =>
            {
                validateCalls++;
                return Task.CompletedTask;
            },
            sendElevatedKill: (_, _, _) =>
            {
                elevatedKillCalls++;
                return Task.FromResult(true);
            },
            ct: ct);

        Assert.False(missingProcess);
        Assert.Equal(0, validateCalls);
        Assert.Equal(0, elevatedKillCalls);

        bool epermFallback = await LinuxProcessPlatform.SendSignalAsync(
            pid: 4242,
            forceKill: true,
            elevated: true,
            allowInteractivePrompt: true,
            sendKill: (_, _) => (-1, 1), // EPERM
            validateElevation: (prompt, _) =>
            {
                Assert.True(prompt);
                validateCalls++;
                return Task.CompletedTask;
            },
            sendElevatedKill: (pid, force, _) =>
            {
                Assert.Equal(4242, pid);
                Assert.True(force);
                elevatedKillCalls++;
                return Task.FromResult(true);
            },
            ct: ct);

        Assert.True(epermFallback);
        Assert.Equal(1, validateCalls);
        Assert.Equal(1, elevatedKillCalls);

        await Assert.ThrowsAsync<Win32Exception>(
            () => LinuxProcessPlatform.SendSignalAsync(
                pid: 4242,
                forceKill: false,
                elevated: true,
                allowInteractivePrompt: false,
                sendKill: (_, _) => (-1, 22), // EINVAL
                validateElevation: (_, _) =>
                {
                    validateCalls++;
                    return Task.CompletedTask;
                },
                sendElevatedKill: (_, _, _) =>
                {
                    elevatedKillCalls++;
                    return Task.FromResult(true);
                },
                ct: ct));
        Assert.Equal(1, validateCalls);
    }

    [Fact]
    public async Task SendSignalAsync_WhenNotElevatedAndEPerm_ThrowsUnauthorizedWithoutSudo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int validateCalls = 0;
        int elevatedKillCalls = 0;

        UnauthorizedAccessException ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => LinuxProcessPlatform.SendSignalAsync(
                pid: 4242,
                forceKill: false,
                elevated: false,
                allowInteractivePrompt: true,
                sendKill: (_, _) => (-1, 1), // EPERM
                validateElevation: (_, _) =>
                {
                    validateCalls++;
                    return Task.CompletedTask;
                },
                sendElevatedKill: (_, _, _) =>
                {
                    elevatedKillCalls++;
                    return Task.FromResult(true);
                },
                ct: ct));

        Assert.Equal("Process 4242 requires elevated privileges to signal (EPERM).", ex.Message);
        Assert.Equal(0, validateCalls);
        Assert.Equal(0, elevatedKillCalls);
    }

    [Fact]
    public void ParseProcStatPpid_ParsesParentPidAndRejectsZombieOrMalformed()
    {
        const string stat =
            "202 (sudo (pty)) S 101 202 202 0 -1 4194304 10 0 0 0 1 2 0 0 20 0 1 0 9876543 10485760 250";
        const string zombie =
            "202 (sing-box) Z 101 202 202 0 -1 4194304";

        Assert.Equal(101, LinuxProcessPlatform.ParseProcStatPpid(stat));
        Assert.Null(LinuxProcessPlatform.ParseProcStatPpid(zombie));
        Assert.Null(LinuxProcessPlatform.ParseProcStatPpid("202 (broken"));
        Assert.Null(LinuxProcessPlatform.ParseProcStatPpid("202 (short) S 0"));
    }

    [Fact]
    public void FindSameUidDescendantPids_WalksMultiHopSudoUsePtyTreeAndMatchesTargetUid()
    {
        // Tree: 100 (sudo, uid 0) -> 101 (sudo monitor, uid 0) -> 102 (sing-box, uid 1000) -> 103 (worker, uid 1000)
        //       100 -> 104 (helper, uid 1000)
        //       999 (unrelated, ppid 1, uid 1000)
        Dictionary<int, int> ppids = new()
        {
            [101] = 100,
            [102] = 101,
            [103] = 102,
            [104] = 100,
            [999] = 1,
        };
        Dictionary<int, string> statuses = new()
        {
            [101] = "Uid:\t0\t0\t0\t0\n",
            [102] = "Uid:\t1000\t1000\t1000\t1000\n",
            [103] = "Uid:\t1000\t1000\t1000\t1000\n",
            [104] = "Uid:\t1000\t1000\t1000\t1000\n",
            [999] = "Uid:\t1000\t1000\t1000\t1000\n",
        };

        IReadOnlyList<int> found = LinuxProcessPlatform.FindSameUidDescendantPids(
            rootPid: 100,
            targetUid: 1000,
            enumeratePids: () => [100, 101, 102, 103, 104, 999],
            readParentPid: pid => ppids.TryGetValue(pid, out int ppid) ? ppid : null,
            readProcStatus: pid => statuses.TryGetValue(pid, out string? status) ? status : null
        );

        Assert.Equal([104, 102], found);
        Assert.Empty(LinuxProcessPlatform.FindSameUidDescendantPids(
            rootPid: 0,
            targetUid: 1000,
            enumeratePids: () => [101],
            readParentPid: _ => 100,
            readProcStatus: _ => "Uid:\t1000\t1000\t1000\t1000\n"
        ));
    }

    [Fact]
    public void TryForwardSignal_KillsSameUidDescendantsWithoutSudo_AndNeverEscalatesWhenNotElevated()
    {
        // 1. Direct same-UID descendant killed without sudo
        List<(int Pid, int Sig)> directKills = [];
        int sudoCalls = 0;
        LinuxProcessPlatform.TryForwardSignal(
            pid: 100,
            signal: 15,
            elevated: true,
            findSameUidDescendants: _ => [200],
            sendKill: (pid, sig) =>
            {
                directKills.Add((pid, sig));
                return (0, 0);
            },
            sendSudoKill: (_, _) => sudoCalls++
        );
        Assert.Equal([(200, 15)], directKills);
        Assert.Equal(0, sudoCalls);

        // 2. Multi-hop use_pty descendant (sudo -> monitor -> sing-box) killed without sudo
        directKills.Clear();
        sudoCalls = 0;
        LinuxProcessPlatform.TryForwardSignal(
            pid: 100,
            signal: 2,
            elevated: true,
            findSameUidDescendants: root => LinuxProcessPlatform.FindSameUidDescendantPids(
                root,
                targetUid: 1000,
                enumeratePids: () => [101, 102],
                readParentPid: pid => pid switch { 101 => 100, 102 => 101, _ => null },
                readProcStatus: pid => pid switch
                {
                    101 => "Uid:\t0\t0\t0\t0\n",
                    102 => "Uid:\t1000\t1000\t1000\t1000\n",
                    _ => null,
                }
            ),
            sendKill: (pid, sig) =>
            {
                directKills.Add((pid, sig));
                return (0, 0);
            },
            sendSudoKill: (_, _) => sudoCalls++
        );
        Assert.Equal([(102, 2)], directKills);
        Assert.Equal(0, sudoCalls);

        // 3. Elevated fallback to sudo when no same-UID descendant is found
        directKills.Clear();
        List<(int Pid, int Sig)> sudoFallbacks = [];
        LinuxProcessPlatform.TryForwardSignal(
            pid: 100,
            signal: 15,
            elevated: true,
            findSameUidDescendants: _ => [],
            sendKill: (pid, sig) =>
            {
                directKills.Add((pid, sig));
                return (0, 0);
            },
            sendSudoKill: (pid, sig) => sudoFallbacks.Add((pid, sig))
        );
        Assert.Empty(directKills);
        Assert.Equal([(100, 15)], sudoFallbacks);

        // 4. Elevated fallback to sudo when Kill(descendant) fails with EPERM
        sudoFallbacks.Clear();
        LinuxProcessPlatform.TryForwardSignal(
            pid: 100,
            signal: 15,
            elevated: true,
            findSameUidDescendants: _ => [200],
            sendKill: (_, _) => (-1, 1), // EPERM
            sendSudoKill: (pid, sig) => sudoFallbacks.Add((pid, sig))
        );
        Assert.Equal([(100, 15)], sudoFallbacks);

        // 5. Non-elevated mode ONLY calls Kill(pid, sig) and NEVER falls back to sudo on EPERM
        directKills.Clear();
        sudoCalls = 0;
        LinuxProcessPlatform.TryForwardSignal(
            pid: 300,
            signal: 15,
            elevated: false,
            findSameUidDescendants: _ => throw new InvalidOperationException("Should not walk /proc when not elevated"),
            sendKill: (pid, sig) =>
            {
                directKills.Add((pid, sig));
                return (-1, 1); // EPERM
            },
            sendSudoKill: (_, _) => sudoCalls++
        );
        Assert.Equal([(300, 15)], directKills);
        Assert.Equal(0, sudoCalls);
    }

    [Theory]
    [InlineData(0, "Usage: setpriv [options]\n --no-new-privs\n --ambient-caps <caps>\n --reset-env\n", "", true)]
    [InlineData(0, " --NO-NEW-PRIVS --AMBIENT-CAPS --RESET-ENV", "", true)]
    [InlineData(1, " --no-new-privs --ambient-caps --reset-env", "", false)]
    [InlineData(0, " --no-new-privs --ambient-caps", "", false)]
    [InlineData(0, " --no-new-privs --reset-env", "", false)]
    [InlineData(0, " --ambient-caps --reset-env", "", false)]
    [InlineData(0, "Usage: setpriv", " --no-new-privs --ambient-caps --reset-env", false)]
    public void ValidateSetprivHelpOutput_ChecksExitZeroAndRequiredFlags(
        int exitCode,
        string stdout,
        string stderr,
        bool expected
    )
    {
        Assert.Equal(expected, LinuxProcessPlatform.ValidateSetprivHelpOutput(exitCode, stdout, stderr));
    }

    [Fact]
    public void FindSetprivExecutable_SearchesPathThenFallbacks()
    {
        string? fromPath = LinuxProcessPlatform.FindSetprivExecutable(
            name => name == "PATH" ? "/custom/bin:/usr/local/bin" : null,
            path => path == "/usr/local/bin/setpriv"
        );
        Assert.Equal("/usr/local/bin/setpriv", fromPath);

        string? fromFallback = LinuxProcessPlatform.FindSetprivExecutable(
            _ => "/custom/bin",
            path => path == "/bin/setpriv"
        );
        Assert.Equal("/bin/setpriv", fromFallback);

        string? missing = LinuxProcessPlatform.FindSetprivExecutable(
            _ => "/custom/bin",
            _ => false
        );
        Assert.Null(missing);
    }

    [Fact]
    public async Task EnsureSetprivAvailableAsync_ValidatesPresenceAndHelpFlags()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        InvalidOperationException missingEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => LinuxProcessPlatform.EnsureSetprivAvailableAsync(
                findSetpriv: () => null,
                runSetprivHelp: (_, _) => throw new InvalidOperationException("Should not execute"),
                ct: ct
            )
        );
        Assert.Contains("setpriv", missingEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("util-linux", missingEx.Message, StringComparison.OrdinalIgnoreCase);

        InvalidOperationException unsupportedEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => LinuxProcessPlatform.EnsureSetprivAvailableAsync(
                findSetpriv: () => "/usr/bin/setpriv",
                runSetprivHelp: (_, _) => Task.FromResult((0, " --no-new-privs --ambient-caps", string.Empty)),
                ct: ct
            )
        );
        Assert.Contains("setpriv", unsupportedEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--reset-env", unsupportedEx.Message, StringComparison.OrdinalIgnoreCase);

        await LinuxProcessPlatform.EnsureSetprivAvailableAsync(
            findSetpriv: () => "/usr/bin/setpriv",
            runSetprivHelp: (path, _) =>
            {
                Assert.Equal("/usr/bin/setpriv", path);
                return Task.FromResult((0, " --no-new-privs --ambient-caps --reset-env", string.Empty));
            },
            ct: ct
        );
    }
}
