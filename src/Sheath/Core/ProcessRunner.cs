using System.Diagnostics;

namespace Sheath.Core
{
    internal sealed class ProcessRunner : IProcessRunner
    {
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

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                throw new InvalidOperationException($"无法启动外部进程：{programName}");
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);

            try
            {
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
                    catch (InvalidOperationException)
                    {
                        // Process has terminated before Kill method be called
                    }
                }
                throw;
            }
        }
    }
}
