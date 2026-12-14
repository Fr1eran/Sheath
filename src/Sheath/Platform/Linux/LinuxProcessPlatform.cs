using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Sheath.Platform.Linux;

internal sealed partial class LinuxProcessPlatform : IProcessPlatform
{
    private const int DefaultTailCapacity = 32;
    private const int SigInt = 2;
    private const int SigKill = 9;
    private const int SigTerm = 15;
    private const int WOk = 2;
    private const int XOk = 1;
    private const int EPerm = 1;
    private const int ESrch = 3;
    private const int EAcces = 13;
    private const int ERofs = 30;

    private static readonly string[] PermissionDeniedSignatures =
    [
        "operation not permitted",
        "permission denied",
        "cap_net_admin",
        "cap_net_bind_service",
        "insufficient permissions",
    ];

    public bool IsSudoInvocation() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SUDO_UID"));

    public void EnsureNotSudoInvocation()
    {
        if (IsSudoInvocation())
        {
            throw new UnauthorizedAccessException(
                "Running sheath under sudo is not supported. Run sheath directly (use 'sheath run --elevate' to elevate sing-box)."
            );
        }
    }

    public void EnsureStateDirectoryWritable(string stateDir)
    {
        if (!Directory.Exists(stateDir))
        {
            return;
        }

        if (Access(stateDir, WOk | XOk) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (IsPermissionErrno(errno))
            {
                throw CreateUnwritableStateException(stateDir, stateDir);
            }
        }

        EnumerationOptions options = new()
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        foreach (string file in Directory.EnumerateFiles(stateDir, "*", options))
        {
            if (Access(file, WOk) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (IsPermissionErrno(errno))
                {
                    throw CreateUnwritableStateException(file, stateDir);
                }
            }
        }
    }

    public (long StartTimeTicks, long RssBytes)? ProbeProcess(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        string statPath = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat";
        try
        {
            string content = File.ReadAllText(statPath);
            return ParseProcStat(content);
        }
        catch (Exception ex)
            when (ex is FileNotFoundException
                or DirectoryNotFoundException
                or IOException
                or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static (long StartTimeTicks, long RssBytes)? ParseProcStat(
        ReadOnlySpan<char> content,
        int? pageSize = null
    )
    {
        int commEnd = content.LastIndexOf(')');
        if (commEnd < 0 || commEnd + 2 >= content.Length)
        {
            return null;
        }

        ReadOnlySpan<char> rest = content[(commEnd + 1)..].TrimStart();
        if (rest.IsEmpty)
        {
            return null;
        }

        // Field 3 (index 0 after ')') is process state; 'Z' indicates a zombie process.
        if (rest[0] == 'Z')
        {
            return null;
        }

        long startTimeTicks = 0;
        long rssPages = 0;
        bool hasStartTime = false;
        bool hasRss = false;

        int index = 0;
        foreach (Range range in rest.Split(' '))
        {
            ReadOnlySpan<char> token = rest[range];
            if (token.IsEmpty)
            {
                continue;
            }

            if (index == 19)
            {
                if (!long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out startTimeTicks))
                {
                    return null;
                }

                hasStartTime = true;
            }
            else if (index == 21)
            {
                if (!long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out rssPages))
                {
                    return null;
                }

                hasRss = true;
                break;
            }

            index++;
        }

        if (!hasStartTime || !hasRss || rssPages < 0)
        {
            return null;
        }

        long effectivePageSize = pageSize ?? Environment.SystemPageSize;
        return (startTimeTicks, checked(rssPages * effectivePageSize));
    }

    public async Task ValidateElevationCredentialsAsync(CancellationToken ct = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "sudo",
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        startInfo.ArgumentList.Add("-v");

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Cannot execute 'sudo -v' to validate elevation credentials.");
        }

        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            throw new UnauthorizedAccessException(
                $"Elevation credential validation failed ('sudo -v' exited with code {process.ExitCode})."
            );
        }
    }

    public async Task<ForegroundRunResult> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool elevate,
        CancellationToken ct = default
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = elevate ? "sudo" : executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (elevate)
        {
            startInfo.ArgumentList.Add("--");
            startInfo.ArgumentList.Add(executablePath);
        }

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        long startTimestamp = Stopwatch.GetTimestamp();
        if (!process.Start())
        {
            throw new InvalidOperationException($"Cannot start process '{startInfo.FileName}'.");
        }

        int childPid = process.Id;
        var tailLines = new Queue<string>(DefaultTailCapacity);
        object tailLock = new();

        void ForwardSignal(PosixSignalContext context, int signal)
        {
            context.Cancel = true;
            TryForwardSignal(childPid, signal, elevate);
        }

        using var sigIntReg = PosixSignalRegistration.Create(
            PosixSignal.SIGINT,
            context => ForwardSignal(context, SigInt)
        );
        using var sigTermReg = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM,
            context => ForwardSignal(context, SigTerm)
        );

        Task stdoutTask = PumpStreamAsync(process.StandardOutput, Console.Out, tailLines, tailLock);
        Task stderrTask = PumpStreamAsync(process.StandardError, Console.Error, tailLines, tailLock);

        try
        {
            await process.WaitForExitAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask);
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startTimestamp);

            string[] tailSnapshot;
            lock (tailLock)
            {
                tailSnapshot = [.. tailLines];
            }

            return new ForegroundRunResult(process.ExitCode, tailSnapshot, elapsed);
        }
        catch (OperationCanceledException)
        {
            TryForwardSignal(childPid, SigTerm, elevate);
            throw;
        }
    }

    public async Task<DetachedStartResult> StartDetachedAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string logFilePath,
        bool elevate,
        CancellationToken ct = default
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = elevate ? "sudo" : "sh",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (elevate)
        {
            startInfo.ArgumentList.Add("-n");
            startInfo.ArgumentList.Add("sh");
        }

        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("log=\"$1\"; shift; setsid \"$@\" </dev/null >>\"$log\" 2>&1 & echo $!");
        startInfo.ArgumentList.Add("_");
        startInfo.ArgumentList.Add(logFilePath);
        startInfo.ArgumentList.Add(executablePath);
        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Cannot start detached process launcher.");
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct);
        string[] outputs = await Task.WhenAll(stdoutTask, stderrTask);

        if (process.ExitCode != 0)
        {
            string err = outputs[1].Trim();
            throw new InvalidOperationException(
                string.IsNullOrEmpty(err)
                    ? $"Detached launcher exited with code {process.ExitCode}."
                    : $"Detached launcher failed (exit code {process.ExitCode}): {err}"
            );
        }

        if (!int.TryParse(outputs[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
        {
            throw new InvalidOperationException(
                $"Detached launcher returned invalid PID output: '{outputs[0].Trim()}'."
            );
        }

        (long StartTimeTicks, long RssBytes)? probe = ProbeProcess(pid);
        return new DetachedStartResult(pid, probe?.StartTimeTicks ?? 0);
    }

    public async Task<bool> SendSignalAsync(
        int pid,
        bool forceKill,
        bool elevated,
        CancellationToken ct = default
    )
    {
        if (pid <= 0)
        {
            return false;
        }

        if (!elevated)
        {
            int sig = forceKill ? SigKill : SigTerm;
            if (Kill(pid, sig) == 0)
            {
                return true;
            }

            int errno = Marshal.GetLastPInvokeError();
            if (errno == ESrch)
            {
                return false;
            }

            if (errno != EPerm)
            {
                throw new Win32Exception(errno, $"Failed to send signal {sig} to process {pid}.");
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "sudo",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("kill");
        startInfo.ArgumentList.Add(forceKill ? "-KILL" : "-TERM");
        startInfo.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Cannot execute 'sudo kill'.");
        }

        Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        string stderr = await stderrTask;

        if (process.ExitCode == 0)
        {
            return true;
        }

        if (stderr.Contains("No such process", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        throw new UnauthorizedAccessException(
            string.IsNullOrWhiteSpace(stderr)
                ? $"Failed to signal elevated process {pid} ('sudo kill' exited with code {process.ExitCode})."
                : $"Failed to signal elevated process {pid}: {stderr.Trim()}"
        );
    }

    public bool MatchesPermissionDeniedSignature(IReadOnlyList<string> lines)
    {
        foreach (string line in lines)
        {
            foreach (string signature in PermissionDeniedSignatures)
            {
                if (line.Contains(signature, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task PumpStreamAsync(
        StreamReader reader,
        TextWriter destination,
        Queue<string> tailLines,
        object tailLock
    )
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            await destination.WriteLineAsync(line);
            lock (tailLock)
            {
                if (tailLines.Count == DefaultTailCapacity)
                {
                    tailLines.Dequeue();
                }

                tailLines.Enqueue(line);
            }
        }
    }

    private static void TryForwardSignal(int pid, int signal, bool elevated)
    {
        if (!elevated && Kill(pid, signal) == 0)
        {
            return;
        }

        if (elevated || Marshal.GetLastPInvokeError() == EPerm)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "sudo",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                startInfo.ArgumentList.Add("-n");
                startInfo.ArgumentList.Add("kill");
                startInfo.ArgumentList.Add(signal == SigInt ? "-INT" : "-TERM");
                startInfo.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
                using var process = Process.Start(startInfo);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // Best-effort signal forwarding during shutdown.
            }
        }
    }

    private static bool IsPermissionErrno(int errno) =>
        errno is EAcces or EPerm or ERofs;

    private static UnauthorizedAccessException CreateUnwritableStateException(string targetPath, string stateDir) =>
        new(
            $"State path '{targetPath}' is not writable by the current user. Fix ownership with: sudo chown -R {Environment.UserName} \"{stateDir}\""
        );

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "access", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string pathname, int mode);
}
