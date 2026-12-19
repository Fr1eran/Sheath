using System.ComponentModel;
using System.Diagnostics;
using Sheath.Cli;
using Sheath.Core;

namespace Sheath.Platform.Windows;

internal sealed class WindowsProcessPlatform : IProcessPlatform
{
    public bool IsSudoInvocation() => false;

    public void EnsureNotSudoInvocation()
    {
    }

    public SheathPaths ResolveCallerPaths(SheathPaths defaultPaths) => defaultPaths;

    public void EnsureStateDirectoryWritable(string stateDir) =>
        EnsureStateDirectoryWritable(
            stateDir,
            ProbeDirectoryWritable,
            WindowsElevationHelper.IsNativeSudoEnabled
        );

    internal static void EnsureStateDirectoryWritable(
        string stateDir,
        Action<string> probeWrite,
        Func<bool> isNativeSudoEnabled
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDir);
        ArgumentNullException.ThrowIfNull(probeWrite);
        ArgumentNullException.ThrowIfNull(isNativeSudoEnabled);

        try
        {
            probeWrite(stateDir);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new CliCommandException(
                ExitCodes.PermissionDenied,
                $"State directory '{stateDir}' is not writable.",
                WindowsElevationHelper.BuildGeneralElevationHint(isNativeSudoEnabled()),
                ex
            );
        }
    }

    internal static ProcessStartInfo BuildForegroundStartInfo(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };

        if (OperatingSystem.IsWindows())
        {
            // Keep CreateNewProcessGroup = false so Windows delivers CTRL_C_EVENT
            // naturally to sing-box.exe for graceful shutdown (e.g. Wintun teardown).
            startInfo.CreateNewProcessGroup = false;
        }

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    internal static bool HandleCancelKeyPress(ref int cancelCount, Action killProcessTree)
    {
        ArgumentNullException.ThrowIfNull(killProcessTree);

        int count = Interlocked.Increment(ref cancelCount);
        if (count >= 2)
        {
            killProcessTree();
        }

        return true;
    }

    public async Task<int> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct = default
    )
    {
        ProcessStartInfo startInfo = BuildForegroundStartInfo(
            executablePath,
            arguments,
            workingDirectory
        );

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Cannot start process '{startInfo.FileName}'.");
        }

        int cancelCount = 0;

        void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = HandleCancelKeyPress(ref cancelCount, () => TryKillProcessTree(process));
        }

        Console.CancelKeyPress += OnCancelKeyPress;
        try
        {
            await process.WaitForExitAsync(ct);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            TryWaitForExit(process, 5000);
            throw;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
        }
    }

    private static void ProbeDirectoryWritable(string stateDir)
    {
        Directory.CreateDirectory(stateDir);
        string probePath = Path.Combine(stateDir, $".sheath-write-probe-{Guid.NewGuid():N}.tmp");

        try
        {
            using var stream = new FileStream(
                probePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None
            );
        }
        finally
        {
            TryDeleteProbeFile(probePath);
        }
    }

    private static void TryDeleteProbeFile(string probePath)
    {
        try
        {
            if (File.Exists(probePath))
            {
                File.Delete(probePath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    private static void TryWaitForExit(Process process, int timeoutMs)
    {
        try
        {
            if (!process.HasExited)
            {
                process.WaitForExit(timeoutMs);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }
}
