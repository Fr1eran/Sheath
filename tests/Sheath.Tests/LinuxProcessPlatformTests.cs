using System.Diagnostics;
using Sheath.Core;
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
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires Linux libc access() and POSIX file modes.");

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
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires Linux /bin/sh and POSIX signal handling.");

        CancellationToken ct = TestContext.Current.CancellationToken;

        int exitCode = await _platform.RunForegroundAsync(
            "/bin/sh",
            ["-c", "exit 7"],
            _tempRoot,
            ct: ct
        );

        Assert.Equal(7, exitCode);
    }

    [Fact]
    public void BuildForegroundStartInfo_RunsExecutableDirectlyInForeground()
    {
        ProcessStartInfo direct = LinuxProcessPlatform.BuildForegroundStartInfo(
            "/usr/bin/sing-box",
            ["run", "-c", "/etc/sing-box/config.json"],
            _tempRoot
        );
        Assert.Equal("/usr/bin/sing-box", direct.FileName);
        Assert.Equal(_tempRoot, direct.WorkingDirectory);
        Assert.False(direct.UseShellExecute);
        Assert.False(direct.RedirectStandardOutput);
        Assert.False(direct.RedirectStandardError);
        Assert.Equal(["run", "-c", "/etc/sing-box/config.json"], direct.ArgumentList);
    }

    [Fact]
    public void ResolveCallerPaths_WhenNotPrivilegedOrNoCallerEnv_ReturnsDefaultPaths()
    {
        var defaultPaths = new SheathPaths("/root/.local/share/sheath", "/root/.config/sheath");

        SheathPaths nonPriv = LinuxProcessPlatform.ResolveCallerPaths(
            defaultPaths,
            isPrivilegedProcess: false,
            name => name == "SUDO_UID" ? "1000" : null);
        Assert.Same(defaultPaths, nonPriv);

        SheathPaths pureRoot = LinuxProcessPlatform.ResolveCallerPaths(
            defaultPaths,
            isPrivilegedProcess: true,
            _ => null);
        Assert.Same(defaultPaths, pureRoot);
    }

    [Fact]
    public void ResolveCallerPaths_WhenXdgEnvPreserved_UsesXdgDirectories()
    {
        var defaultPaths = new SheathPaths("/root/.local/share/sheath", "/root/.config/sheath");

        SheathPaths resolved = LinuxProcessPlatform.ResolveCallerPaths(
            defaultPaths,
            isPrivilegedProcess: true,
            name => name switch
            {
                "SUDO_UID" => "1000",
                "XDG_DATA_HOME" => "/home/alice/custom-data",
                "XDG_CONFIG_HOME" => "/home/alice/custom-config",
                _ => null,
            },
            _ => throw new InvalidOperationException("getent should not be called when both XDG vars are set"));

        Assert.Equal(Path.Combine("/home/alice/custom-data", "sheath"), resolved.DataRoot);
        Assert.Equal(Path.Combine("/home/alice/custom-config", "sheath"), resolved.ConfigRoot);
    }

    [Fact]
    public void ResolveCallerPaths_WhenNoXdg_UsesGetentThenEtcPasswdFallback()
    {
        var defaultPaths = new SheathPaths("/root/.local/share/sheath", "/root/.config/sheath");

        SheathPaths fromGetent = LinuxProcessPlatform.ResolveCallerPaths(
            defaultPaths,
            isPrivilegedProcess: true,
            name => name == "SUDO_UID" ? "1000" : null,
            tryGetentPasswd: key => key == "1000"
                ? "alice:x:1000:1000:Alice:/home/alice:/bin/bash"
                : null,
            readEtcPasswd: () => []);

        Assert.Equal(Path.Combine("/home/alice", ".local", "share", "sheath"), fromGetent.DataRoot);
        Assert.Equal(Path.Combine("/home/alice", ".config", "sheath"), fromGetent.ConfigRoot);

        SheathPaths fromEtcPasswd = LinuxProcessPlatform.ResolveCallerPaths(
            defaultPaths,
            isPrivilegedProcess: true,
            name => name == "DOAS_USER" ? "bob" : null,
            tryGetentPasswd: _ => null,
            readEtcPasswd: () =>
            [
                "root:x:0:0:root:/root:/bin/bash",
                "bob:x:1001:1001:Bob:/home/bob:/bin/zsh",
            ]);

        Assert.Equal(Path.Combine("/home/bob", ".local", "share", "sheath"), fromEtcPasswd.DataRoot);
        Assert.Equal(Path.Combine("/home/bob", ".config", "sheath"), fromEtcPasswd.ConfigRoot);
    }
}
