using System.ComponentModel;
using System.Diagnostics;

namespace Sheath.Core;

internal sealed class ProcessRunner : IProcessRunner
{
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

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    public async Task<ProcessResult> RunAsync(
        string programName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        CancellationToken ct = default
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = programName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process();
        process.StartInfo = startInfo;
        if (!process.Start())
        {
            throw new InvalidOperationException($"Cannot execute outer program: {programName}");
        }

        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;

        try
        {
            stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            await process.WaitForExitAsync(ct);
            string[] outputs = await Task.WhenAll(stdoutTask, stderrTask);
            return new ProcessResult(process.ExitCode, outputs[0], outputs[1]);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // Process has terminated or cannot be killed
                }
            }

            try
            {
                await process.WaitForExitAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }

            if (stdoutTask is not null && stderrTask is not null)
            {
                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                {
                    // Drain output tasks to avoid unobserved exceptions on cancellation
                }
            }

            throw;
        }
    }
}