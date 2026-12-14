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
    public void SudoInvocationGuard_DetectsSudoUidAndAllowsPureRoot()
    {
        string? original = Environment.GetEnvironmentVariable("SUDO_UID");
        try
        {
            Environment.SetEnvironmentVariable("SUDO_UID", null);
            Assert.False(_platform.IsSudoInvocation());
            _platform.EnsureNotSudoInvocation();

            Environment.SetEnvironmentVariable("SUDO_UID", "1000");
            Assert.True(_platform.IsSudoInvocation());
            Assert.Throws<UnauthorizedAccessException>(() => _platform.EnsureNotSudoInvocation());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SUDO_UID", original);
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
                ct
            );
            Assert.True(signaled);

            // Wait briefly for the detached process to terminate and be reaped.
            for (int i = 0; i < 40 && _platform.ProbeProcess(started.Pid) is not null; i++)
            {
                await Task.Delay(25, ct);
            }

            Assert.Null(_platform.ProbeProcess(started.Pid));
            Assert.False(await _platform.SendSignalAsync(-1, forceKill: true, elevated: false, ct));
            Assert.Contains("detached-ok", await File.ReadAllTextAsync(logPath, ct));
        }
        finally
        {
            await _platform.SendSignalAsync(started.Pid, forceKill: true, elevated: false, CancellationToken.None);
        }
    }
}
