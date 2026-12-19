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

    public async Task<int> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct = default
    )
    {
        ProcessStartInfo startInfo = ProcessRunner.BuildForegroundStartInfo(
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
            e.Cancel = true;
            if (Interlocked.Increment(ref cancelCount) >= 2)
            {
                TryKillProcessTree(process);
            }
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

        using var stream = new FileStream(
            probePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1,
            FileOptions.DeleteOnClose
        );
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
    }

    private static void TryWaitForExit(Process process, int timeoutMs)
    {
        try
        {
            process.WaitForExit(timeoutMs);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
    }
}
