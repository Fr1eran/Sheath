using System.Diagnostics;
using System.Security;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Platform.Windows;

namespace Sheath.Tests;

public sealed class WindowsProcessPlatformTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly WindowsProcessPlatform _platform = new();

    public WindowsProcessPlatformTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-win-platform-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempRoot))
        {
            return;
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(50);
            }
            catch (IOException)
            {
                // Best-effort cleanup if a child handle is still tearing down.
            }
        }
    }

    [Fact]
    public void SudoAndCallerPaths_UseWindowsDefaults()
    {
        var defaultPaths = new SheathPaths(
            Path.Combine(_tempRoot, "data"),
            Path.Combine(_tempRoot, "config")
        );

        Assert.False(_platform.IsSudoInvocation());
        _platform.EnsureNotSudoInvocation();
        Assert.Same(defaultPaths, _platform.ResolveCallerPaths(defaultPaths));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ElevationHelper_Win11_24H2WithNonZeroRegistryValue_ReturnsTrue(int enabledValue)
    {
        bool enabled = WindowsElevationHelper.IsNativeSudoEnabled(
            isWin11_24H2OrLater: static () => true,
            readSudoEnabledValue: () => enabledValue
        );

        Assert.True(enabled);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("unexpected")]
    public void ElevationHelper_Win11_24H2WithDisabledOrMissingValue_ReturnsFalse(object? rawValue)
    {
        bool enabled = WindowsElevationHelper.IsNativeSudoEnabled(
            isWin11_24H2OrLater: static () => true,
            readSudoEnabledValue: () => rawValue
        );

        Assert.False(enabled);
    }

    [Fact]
    public void ElevationHelper_OlderWindows_ReturnsFalseWithoutReadingRegistry()
    {
        bool registryQueried = false;
        bool enabled = WindowsElevationHelper.IsNativeSudoEnabled(
            isWin11_24H2OrLater: static () => false,
            readSudoEnabledValue: () =>
            {
                registryQueried = true;
                return 3;
            }
        );

        Assert.False(enabled);
        Assert.False(registryQueried);
    }

    [Fact]
    public void ElevationHelper_RegistryAccessError_ReturnsFalseWithoutThrowing()
    {
        bool securityResult = WindowsElevationHelper.IsNativeSudoEnabled(
            isWin11_24H2OrLater: static () => true,
            readSudoEnabledValue: static () => throw new SecurityException("denied")
        );
        bool unauthorizedResult = WindowsElevationHelper.IsNativeSudoEnabled(
            isWin11_24H2OrLater: static () => true,
            readSudoEnabledValue: static () => throw new UnauthorizedAccessException("denied")
        );

        Assert.False(securityResult);
        Assert.False(unauthorizedResult);

        // Live probe should never throw on any OS or sandboxed environment.
        _ = WindowsElevationHelper.IsNativeSudoEnabled();
        Assert.Equal(Environment.IsPrivilegedProcess, WindowsElevationHelper.IsElevated());
    }

    [Fact]
    public void ElevationHelper_BuildHints_ReflectNativeSudoAvailability()
    {
        string cmdWithSudo = WindowsElevationHelper.BuildElevationHint(
            "sheath service install -c config.json",
            nativeSudoEnabled: true
        );
        Assert.Contains("sudo sheath service install -c config.json", cmdWithSudo, StringComparison.Ordinal);
        Assert.Contains("Administrator", cmdWithSudo, StringComparison.Ordinal);

        string cmdWithoutSudo = WindowsElevationHelper.BuildElevationHint(
            "sheath service install -c config.json",
            nativeSudoEnabled: false
        );
        Assert.DoesNotContain("sudo", cmdWithoutSudo, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sheath service install -c config.json", cmdWithoutSudo, StringComparison.Ordinal);
        Assert.Contains("Administrator", cmdWithoutSudo, StringComparison.Ordinal);

        string generalWithSudo = WindowsElevationHelper.BuildGeneralElevationHint(nativeSudoEnabled: true);
        Assert.Contains("sudo", generalWithSudo, StringComparison.Ordinal);
        Assert.Contains("Administrator", generalWithSudo, StringComparison.Ordinal);

        string generalWithoutSudo = WindowsElevationHelper.BuildGeneralElevationHint(nativeSudoEnabled: false);
        Assert.DoesNotContain("sudo", generalWithoutSudo, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Administrator", generalWithoutSudo, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureStateDirectoryWritable_CreatesMissingDirectoryAndCleansProbeFile()
    {
        string stateDir = Path.Combine(_tempRoot, "nested", "state");
        Assert.False(Directory.Exists(stateDir));

        _platform.EnsureStateDirectoryWritable(stateDir);

        Assert.True(Directory.Exists(stateDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(stateDir));

        // Calling again on existing writable directory also succeeds cleanly.
        _platform.EnsureStateDirectoryWritable(stateDir);
        Assert.Empty(Directory.EnumerateFileSystemEntries(stateDir));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnsureStateDirectoryWritable_UnauthorizedAccess_ThrowsExitCode4WithElevationHint(
        bool nativeSudoEnabled
    )
    {
        string stateDir = Path.Combine(_tempRoot, "protected-state");

        CliCommandException ex = Assert.Throws<CliCommandException>(() =>
            WindowsProcessPlatform.EnsureStateDirectoryWritable(
                stateDir,
                probeWrite: static _ => throw new UnauthorizedAccessException("access denied"),
                isNativeSudoEnabled: () => nativeSudoEnabled
            )
        );

        Assert.Equal(ExitCodes.PermissionDenied, ex.ExitCode);
        Assert.Contains(stateDir, ex.Message, StringComparison.Ordinal);
        Assert.Equal(
            WindowsElevationHelper.BuildGeneralElevationHint(nativeSudoEnabled),
            ex.Hint
        );
    }

    [Fact]
    public void BuildForegroundStartInfo_KeepsCreateNewProcessGroupFalseAndDirectStdio()
    {
        ProcessStartInfo startInfo = WindowsProcessPlatform.BuildForegroundStartInfo(
            @"C:\ProgramData\sheath\bin\sing-box.exe",
            ["run", "-c", @"C:\config\config.json", "-D", _tempRoot],
            _tempRoot
        );

        Assert.Equal(@"C:\ProgramData\sheath\bin\sing-box.exe", startInfo.FileName);
        Assert.Equal(_tempRoot, startInfo.WorkingDirectory);
        Assert.False(startInfo.UseShellExecute);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(startInfo.CreateNewProcessGroup);
        }
        Assert.False(startInfo.RedirectStandardInput);
        Assert.False(startInfo.RedirectStandardOutput);
        Assert.False(startInfo.RedirectStandardError);
        Assert.Equal(
            ["run", "-c", @"C:\config\config.json", "-D", _tempRoot],
            startInfo.ArgumentList
        );
    }

    [Fact]
    public void HandleCancelKeyPress_FirstAllowsGracefulExit_SecondKillsProcessTree()
    {
        int cancelCount = 0;
        int killCalls = 0;

        bool firstCancel = WindowsProcessPlatform.HandleCancelKeyPress(
            ref cancelCount,
            () => killCalls++
        );
        Assert.True(firstCancel);
        Assert.Equal(1, cancelCount);
        Assert.Equal(0, killCalls);

        bool secondCancel = WindowsProcessPlatform.HandleCancelKeyPress(
            ref cancelCount,
            () => killCalls++
        );
        Assert.True(secondCancel);
        Assert.Equal(2, cancelCount);
        Assert.Equal(1, killCalls);
    }

    [Fact]
    public async Task RunForegroundAsync_OnWindows_ReturnsChildExitCode()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        int exitCode = await _platform.RunForegroundAsync(
            "cmd.exe",
            ["/c", "exit", "7"],
            _tempRoot,
            ct
        );

        Assert.Equal(7, exitCode);
    }

    [Fact]
    public async Task RunForegroundAsync_OnWindows_WhenCancelled_KillsChildProcessTree()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _platform.RunForegroundAsync(
                "cmd.exe",
                ["/c", "ping -n 30 127.0.0.1 >nul"],
                Path.GetTempPath(),
                cts.Token
            )
        );
    }
}
