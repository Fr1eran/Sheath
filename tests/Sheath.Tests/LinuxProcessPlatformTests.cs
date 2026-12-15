using System.Diagnostics;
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

    [Fact]
    public async Task RunForegroundAsync_ReturnsProcessExitCode()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        int exitCode = await _platform.RunForegroundAsync(
            "/bin/sh",
            ["-c", "exit 7"],
            _tempRoot,
            elevate: false,
            ct: ct
        );

        Assert.Equal(7, exitCode);
    }

    [Fact]
    public void BuildForegroundStartInfo_UsesSudoSetprivWithMinimalCapabilitiesWhenElevated()
    {
        ProcessStartInfo interactiveElevated = LinuxProcessPlatform.BuildForegroundStartInfo(
            "/usr/bin/sing-box",
            ["run", "-c", "/etc/sing-box/config.json"],
            _tempRoot,
            elevate: true,
            nonInteractive: false,
            uid: 1000,
            gid: 1000
        );
        Assert.Equal("sudo", interactiveElevated.FileName);
        Assert.False(interactiveElevated.RedirectStandardOutput);
        Assert.False(interactiveElevated.RedirectStandardError);
        Assert.Equal(
            [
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
            interactiveElevated.ArgumentList
        );
        Assert.DoesNotContain("-n", interactiveElevated.ArgumentList);
        Assert.DoesNotContain(
            interactiveElevated.ArgumentList,
            static arg => arg.Contains("securebits", StringComparison.Ordinal)
                || arg.Contains("keep_caps", StringComparison.Ordinal)
        );

        ProcessStartInfo nonInteractiveElevated = LinuxProcessPlatform.BuildForegroundStartInfo(
            "/usr/bin/sing-box",
            ["run", "-c", "/etc/sing-box/config.json"],
            _tempRoot,
            elevate: true,
            nonInteractive: true,
            uid: 1000,
            gid: 1000
        );
        Assert.Equal("sudo", nonInteractiveElevated.FileName);
        Assert.Equal("-n", nonInteractiveElevated.ArgumentList[0]);
        Assert.Equal("--", nonInteractiveElevated.ArgumentList[1]);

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
        Assert.False(direct.RedirectStandardOutput);
        Assert.False(direct.RedirectStandardError);
        Assert.Equal(["run"], direct.ArgumentList);
    }
}
