using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Sheath.Platform.Linux;

internal sealed partial class LinuxProcessPlatform : IProcessPlatform
{
    private const int DefaultTailCapacity = 32;
    private static readonly TimeSpan PidFileWaitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProcStatWaitTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan DetachedPollInterval = TimeSpan.FromMilliseconds(20);
    private const int SigInt = 2;
    private const int SigKill = 9;
    private const int SigTerm = 15;
    private const int WOk = 2;
    private const int XOk = 1;
    private const int EPerm = 1;
    private const int ESrch = 3;
    private const int EAcces = 13;
    private const int ERofs = 30;
    private const string SetprivCaps = "-all,+net_admin,+net_bind_service,+sys_ptrace,+dac_read_search";

    private static readonly string[] PermissionDeniedSignatures =
    [
        "operation not permitted",
        "permission denied",
        "cap_net_admin",
        "cap_net_bind_service",
        "insufficient permissions",
    ];

    public bool IsSudoInvocation() =>
        IsSudoInvocation(Environment.IsPrivilegedProcess, Environment.GetEnvironmentVariable);

    internal static bool IsSudoInvocation(
        bool isPrivilegedProcess,
        Func<string, string?> getEnvironmentVariable
    ) =>
        isPrivilegedProcess
        && (!string.IsNullOrEmpty(getEnvironmentVariable("SUDO_UID"))
            || !string.IsNullOrEmpty(getEnvironmentVariable("DOAS_USER")));

    public void EnsureNotSudoInvocation()
    {
        if (IsSudoInvocation())
        {
            throw new UnauthorizedAccessException(
                "Running sheath under sudo is not supported. Run sheath directly (use 'sheath run --elevate' to elevate sing-box)."
            );
        }
    }

    public void EnsureStateDirectoryWritable(string stateDir, IReadOnlyList<string>? userWritableFilesOnly = null)
    {
        if (Directory.Exists(stateDir))
        {
            if (Access(stateDir, WOk | XOk) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (IsPermissionErrno(errno))
                {
                    throw CreateUnwritableStateException(stateDir, stateDir);
                }
            }

            if (userWritableFilesOnly is null)
            {
                EnumerationOptions options = new()
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                };

                foreach (string file in Directory.EnumerateFiles(stateDir, "*", options))
                {
                    EnsureFileWritable(file, stateDir);
                }

                return;
            }
        }

        if (userWritableFilesOnly is null)
        {
            return;
        }

        foreach (string file in userWritableFilesOnly)
        {
            if (File.Exists(file))
            {
                EnsureFileWritable(file, stateDir);
            }
        }
    }

    private static void EnsureFileWritable(string filePath, string stateDir)
    {
        if (Access(filePath, WOk) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (IsPermissionErrno(errno))
            {
                throw CreateUnwritableStateException(filePath, stateDir);
            }
        }
    }

    public (long StartTimeTicks, long RssBytes)? ProbeProcess(int pid) =>
        ReadProcFile(pid, "stat") is { } content ? ParseProcStat(content) : null;

    internal static (long StartTimeTicks, long RssBytes)? ParseProcStat(
        ReadOnlySpan<char> content,
        int? pageSize = null
    )
    {
        ReadOnlySpan<char> rest = SliceNonZombieProcStatFields(content);
        if (rest.IsEmpty)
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

    internal static int? ParseProcStatPpid(ReadOnlySpan<char> content)
    {
        ReadOnlySpan<char> rest = SliceNonZombieProcStatFields(content);
        if (rest.IsEmpty)
        {
            return null;
        }

        int index = 0;
        foreach (Range range in rest.Split(' '))
        {
            ReadOnlySpan<char> token = rest[range];
            if (token.IsEmpty)
            {
                continue;
            }

            if (index == 1)
            {
                return int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ppid) && ppid > 0
                    ? ppid
                    : null;
            }

            index++;
        }

        return null;
    }

    private static ReadOnlySpan<char> SliceNonZombieProcStatFields(ReadOnlySpan<char> content)
    {
        int commEnd = content.LastIndexOf(')');
        if (commEnd < 0 || commEnd + 2 >= content.Length)
        {
            return default;
        }

        ReadOnlySpan<char> rest = content[(commEnd + 1)..].TrimStart();
        // Field 3 (index 0 after ')') is process state; 'Z' indicates a zombie process.
        return rest.IsEmpty || rest[0] == 'Z' ? default : rest;
    }

    internal static ProcessStartInfo BuildElevationValidationStartInfo(bool allowInteractivePrompt)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "sudo",
            UseShellExecute = false,
            RedirectStandardOutput = !allowInteractivePrompt,
            RedirectStandardError = !allowInteractivePrompt,
            CreateNoWindow = !allowInteractivePrompt,
        };

        if (allowInteractivePrompt)
        {
            startInfo.ArgumentList.Add("-v");
        }
        else
        {
            startInfo.ArgumentList.Add("-n");
            startInfo.ArgumentList.Add("true");
        }

        return startInfo;
    }

    public async Task ValidateElevationCredentialsAsync(bool allowInteractivePrompt, CancellationToken ct = default)
    {
        ProcessStartInfo startInfo = BuildElevationValidationStartInfo(allowInteractivePrompt);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            string cmd = allowInteractivePrompt ? "sudo -v" : "sudo -n true";
            throw new InvalidOperationException($"Cannot execute '{cmd}' to validate elevation credentials.");
        }

        Task<string>? stdoutTask = !allowInteractivePrompt ? process.StandardOutput.ReadToEndAsync(ct) : null;
        Task<string>? stderrTask = !allowInteractivePrompt ? process.StandardError.ReadToEndAsync(ct) : null;

        await process.WaitForExitAsync(ct);

        string stderr = string.Empty;
        if (stdoutTask is not null && stderrTask is not null)
        {
            await stdoutTask;
            stderr = (await stderrTask).Trim();
        }

        if (process.ExitCode != 0)
        {
            if (allowInteractivePrompt)
            {
                throw new UnauthorizedAccessException(
                    $"Elevation credential validation failed ('sudo -v' exited with code {process.ExitCode})."
                );
            }

            string detail = string.IsNullOrEmpty(stderr) ? string.Empty : $": {stderr}";
            throw new UnauthorizedAccessException(
                $"Elevation credentials are not cached and interactive prompting is unavailable ('sudo -n true' exited with code {process.ExitCode}{detail}). Run 'sudo -v' in an interactive terminal or configure passwordless sudo."
            );
        }
    }

    internal static ProcessStartInfo BuildForegroundStartInfo(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool elevate,
        uint? uid = null,
        uint? gid = null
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
            startInfo.ArgumentList.Add("-n");
            startInfo.ArgumentList.Add("--");
            AddSetprivArguments(startInfo.ArgumentList, uid ?? GetUid(), gid ?? GetGid());
            startInfo.ArgumentList.Add(executablePath);
        }

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    public async Task<ForegroundRunResult> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool elevate,
        CancellationToken ct = default
    )
    {
        if (elevate)
        {
            await EnsureSetprivAvailableAsync(ct);
        }

        ProcessStartInfo startInfo = BuildForegroundStartInfo(executablePath, arguments, workingDirectory, elevate);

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

    internal static ProcessStartInfo BuildDetachedStartInfo(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string logFilePath,
        string pidFilePath,
        bool elevate,
        uint? uid = null,
        uint? gid = null
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = elevate ? "sudo" : "setsid",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (elevate)
        {
            startInfo.ArgumentList.Add("-n");
            startInfo.ArgumentList.Add("setsid");
        }

        startInfo.ArgumentList.Add("--fork");
        if (elevate)
        {
            AddSetprivArguments(startInfo.ArgumentList, uid ?? GetUid(), gid ?? GetGid());
        }

        startInfo.ArgumentList.Add("/bin/sh");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(
            "pidfile=\"$1\"; log=\"$2\"; shift 2; printf '%s\\n' \"$$\" > \"$pidfile\" && exec \"$@\" </dev/null >>\"$log\" 2>&1"
        );
        startInfo.ArgumentList.Add("_");
        startInfo.ArgumentList.Add(pidFilePath);
        startInfo.ArgumentList.Add(logFilePath);
        startInfo.ArgumentList.Add(executablePath);
        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    internal static async Task<DetachedStartResult> WaitForDetachedStartAsync(
        string pidFilePath,
        Func<int, (long StartTimeTicks, long RssBytes)?> probeProcess,
        TimeSpan pidTimeout,
        TimeSpan statTimeout,
        TimeSpan pollInterval,
        CancellationToken ct = default
    )
    {
        int pid = 0;
        long pidWaitStart = Stopwatch.GetTimestamp();
        while (true)
        {
            if (TryReadPidFile(pidFilePath, out int parsedPid))
            {
                pid = parsedPid;
                break;
            }

            if (Stopwatch.GetElapsedTime(pidWaitStart) >= pidTimeout)
            {
                throw new DetachedProcessStartException(
                    $"Detached launcher did not write a valid PID to '{pidFilePath}' within {pidTimeout.TotalMilliseconds:0}ms.",
                    pidCaptured: false
                );
            }

            await Task.Delay(pollInterval, ct);
        }

        long statWaitStart = Stopwatch.GetTimestamp();
        while (true)
        {
            (long StartTimeTicks, long RssBytes)? probe = probeProcess(pid);
            if (probe is { StartTimeTicks: > 0 })
            {
                return new DetachedStartResult(pid, probe.Value.StartTimeTicks);
            }

            if (Stopwatch.GetElapsedTime(statWaitStart) >= statTimeout)
            {
                throw new DetachedProcessStartException(
                    $"Detached process {pid} did not yield a valid StartTimeTicks in /proc/{pid}/stat within {statTimeout.TotalMilliseconds:0}ms.",
                    pidCaptured: true
                );
            }

            await Task.Delay(pollInterval, ct);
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
        if (elevate)
        {
            await EnsureSetprivAvailableAsync(ct);
        }

        DirectoryInfo tempDir = Directory.CreateTempSubdirectory("sheath-pid-");
        string pidFilePath = Path.Combine(tempDir.FullName, "pid");

        try
        {
            FileStreamOptions pidFileOptions = new()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.ReadWrite | FileShare.Delete,
            };
            if (!OperatingSystem.IsWindows())
            {
                pidFileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var _ = new FileStream(pidFilePath, pidFileOptions))
            {
            }

            ProcessStartInfo startInfo = BuildDetachedStartInfo(
                executablePath,
                arguments,
                workingDirectory,
                logFilePath,
                pidFilePath,
                elevate
            );

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                throw new InvalidOperationException("Cannot start detached process launcher.");
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);

            await process.WaitForExitAsync(ct);
            string[] outputs = await Task.WhenAll(stdoutTask, stderrTask);
            string launcherErr = outputs[1].Trim();

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(launcherErr)
                        ? $"Detached launcher exited with code {process.ExitCode}."
                        : $"Detached launcher failed (exit code {process.ExitCode}): {launcherErr}"
                );
            }

            return await WaitForDetachedStartAsync(
                pidFilePath,
                ProbeProcess,
                PidFileWaitTimeout,
                ProcStatWaitTimeout,
                DetachedPollInterval,
                ct
            );
        }
        finally
        {
            try
            {
                tempDir.Delete(recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temporary pid directory.
            }
        }
    }

    private static bool TryReadPidFile(string pidFilePath, out int pid)
    {
        pid = 0;
        try
        {
            if (!File.Exists(pidFilePath))
            {
                return false;
            }

            string raw = File.ReadAllText(pidFilePath).Trim();
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out pid) && pid > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static ProcessStartInfo BuildElevatedKillStartInfo(int pid, bool forceKill)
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
        startInfo.ArgumentList.Add(forceKill ? "-KILL" : "-TERM");
        startInfo.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
        return startInfo;
    }

    public Task<bool> SendSignalAsync(
        int pid,
        bool forceKill,
        bool elevated,
        bool allowInteractivePrompt = false,
        CancellationToken ct = default
    ) =>
        SendSignalAsync(
            pid,
            forceKill,
            elevated,
            allowInteractivePrompt,
            sendKill: static (targetPid, sig) =>
                Kill(targetPid, sig) == 0 ? (0, 0) : (-1, Marshal.GetLastPInvokeError()),
            validateElevation: ValidateElevationCredentialsAsync,
            sendElevatedKill: SendElevatedKillAsync,
            ct: ct
        );

    internal static async Task<bool> SendSignalAsync(
        int pid,
        bool forceKill,
        bool elevated,
        bool allowInteractivePrompt,
        Func<int, int, (int Result, int Errno)> sendKill,
        Func<bool, CancellationToken, Task> validateElevation,
        Func<int, bool, CancellationToken, Task<bool>> sendElevatedKill,
        CancellationToken ct = default
    )
    {
        if (pid <= 0)
        {
            return false;
        }

        int sig = forceKill ? SigKill : SigTerm;
        (int killResult, int errno) = sendKill(pid, sig);
        if (killResult == 0)
        {
            return true;
        }

        if (errno == ESrch)
        {
            return false;
        }

        if (errno != EPerm)
        {
            throw new Win32Exception(errno, $"Failed to send signal {sig} to process {pid}.");
        }

        if (!elevated)
        {
            throw new UnauthorizedAccessException(
                $"Process {pid} requires elevated privileges to signal (EPERM)."
            );
        }

        await validateElevation(allowInteractivePrompt, ct);
        return await sendElevatedKill(pid, forceKill, ct);
    }

    private static async Task<bool> SendElevatedKillAsync(int pid, bool forceKill, CancellationToken ct)
    {
        ProcessStartInfo startInfo = BuildElevatedKillStartInfo(pid, forceKill);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Cannot execute 'sudo -n kill'.");
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await stdoutTask;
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
                ? $"Failed to signal elevated process {pid} ('sudo -n kill' exited with code {process.ExitCode})."
                : $"Failed to signal elevated process {pid}: {stderr.Trim()}"
        );
    }

    public bool RequiresPrivilegedSignal(int pid) =>
        RequiresPrivilegedSignal(pid, ReadProcStatus, GetUid());

    internal static bool RequiresPrivilegedSignal(
        int pid,
        Func<int, string?> readProcStatus,
        uint currentUid
    )
    {
        if (pid <= 0)
        {
            return true;
        }

        string? content = readProcStatus(pid);
        if (content is null)
        {
            return true;
        }

        uint? processUid = ParseProcStatusUid(content);
        return processUid is null || processUid.Value != currentUid;
    }

    internal static uint? ParseProcStatusUid(ReadOnlySpan<char> content)
    {
        foreach (ReadOnlySpan<char> rawLine in content.EnumerateLines())
        {
            ReadOnlySpan<char> line = rawLine.Trim();
            if (!line.StartsWith("Uid:", StringComparison.Ordinal))
            {
                continue;
            }

            ReadOnlySpan<char> rest = line["Uid:".Length..].TrimStart();
            if (rest.IsEmpty)
            {
                return null;
            }

            int sep = rest.IndexOfAny(' ', '\t');
            ReadOnlySpan<char> firstUid = sep < 0 ? rest : rest[..sep];
            return uint.TryParse(firstUid, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint uid)
                ? uid
                : null;
        }

        return null;
    }

    private static string? ReadProcStatus(int pid) => ReadProcFile(pid, "status");

    private static int? ReadProcParentPid(int pid) =>
        ReadProcFile(pid, "stat") is { } content ? ParseProcStatPpid(content) : null;

    private static string? ReadProcFile(int pid, string fileName)
    {
        if (pid <= 0)
        {
            return null;
        }

        string path = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/{fileName}";
        try
        {
            return File.ReadAllText(path);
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

    private static IReadOnlyList<int> ListProcPids()
    {
        List<int> pids = [];
        try
        {
            foreach (string entry in Directory.EnumerateDirectories("/proc"))
            {
                ReadOnlySpan<char> name = Path.GetFileName(entry.AsSpan());
                if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid > 0)
                {
                    pids.Add(pid);
                }
            }
        }
        catch (Exception ex)
            when (ex is DirectoryNotFoundException
                or IOException
                or UnauthorizedAccessException)
        {
            // Best-effort /proc scan.
        }

        return pids;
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

    private static void TryForwardSignal(int pid, int signal, bool elevated) =>
        TryForwardSignal(
            pid,
            signal,
            elevated,
            findSameUidDescendants: static rootPid => FindSameUidDescendantPids(
                rootPid,
                GetUid(),
                ListProcPids,
                ReadProcParentPid,
                ReadProcStatus
            ),
            sendKill: static (targetPid, sig) =>
                Kill(targetPid, sig) == 0 ? (0, 0) : (-1, Marshal.GetLastPInvokeError()),
            sendSudoKill: TrySendSudoKill
        );

    internal static void TryForwardSignal(
        int pid,
        int signal,
        bool elevated,
        Func<int, IReadOnlyList<int>> findSameUidDescendants,
        Func<int, int, (int Result, int Errno)> sendKill,
        Action<int, int> sendSudoKill
    )
    {
        if (pid <= 0)
        {
            return;
        }

        if (!elevated)
        {
            _ = sendKill(pid, signal);
            return;
        }

        IReadOnlyList<int> descendants = findSameUidDescendants(pid);
        bool needsSudoFallback = descendants.Count == 0;

        foreach (int descendantPid in descendants)
        {
            (int killResult, int errno) = sendKill(descendantPid, signal);
            if (killResult != 0 && errno == EPerm)
            {
                needsSudoFallback = true;
            }
        }

        if (needsSudoFallback)
        {
            sendSudoKill(pid, signal);
        }
    }

    internal static IReadOnlyList<int> FindSameUidDescendantPids(
        int rootPid,
        uint targetUid,
        Func<IEnumerable<int>> enumeratePids,
        Func<int, int?> readParentPid,
        Func<int, string?> readProcStatus
    )
    {
        if (rootPid <= 0)
        {
            return [];
        }

        Dictionary<int, List<int>> childrenByParent = [];
        foreach (int pid in enumeratePids())
        {
            if (pid <= 0 || pid == rootPid)
            {
                continue;
            }

            if (readParentPid(pid) is int parentPid && parentPid > 0)
            {
                if (!childrenByParent.TryGetValue(parentPid, out List<int>? children))
                {
                    children = [];
                    childrenByParent[parentPid] = children;
                }

                children.Add(pid);
            }
        }

        if (!childrenByParent.ContainsKey(rootPid))
        {
            return [];
        }

        List<int> matches = [];
        Queue<int> queue = new();
        HashSet<int> visited = [rootPid];
        queue.Enqueue(rootPid);

        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out List<int>? children))
            {
                continue;
            }

            foreach (int childPid in children)
            {
                if (!visited.Add(childPid))
                {
                    continue;
                }

                string? status = readProcStatus(childPid);
                uint? uid = status is null ? null : ParseProcStatusUid(status);
                if (uid == targetUid)
                {
                    matches.Add(childPid);
                }
                else
                {
                    queue.Enqueue(childPid);
                }
            }
        }

        return matches;
    }

    private static void TrySendSudoKill(int pid, int signal)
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

    private static void AddSetprivArguments(IList<string> argumentList, uint uid, uint gid)
    {
        argumentList.Add("setpriv");
        argumentList.Add($"--reuid={uid.ToString(CultureInfo.InvariantCulture)}");
        argumentList.Add($"--regid={gid.ToString(CultureInfo.InvariantCulture)}");
        argumentList.Add("--init-groups");
        argumentList.Add("--no-new-privs");
        argumentList.Add("--reset-env");
        argumentList.Add($"--inh-caps={SetprivCaps}");
        argumentList.Add($"--ambient-caps={SetprivCaps}");
        argumentList.Add($"--bounding-set={SetprivCaps}");
        argumentList.Add("--");
    }

    internal static string? FindSetprivExecutable(
        Func<string, string?> getEnvironmentVariable,
        Func<string, bool> isExecutable
    )
    {
        string? pathEnv = getEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string entry in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = entry.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                string dir = trimmed.TrimEnd('/');
                string candidate = dir.Length == 0 ? "/setpriv" : $"{dir}/setpriv";
                if (isExecutable(candidate))
                {
                    return candidate;
                }
            }
        }

        string[] fallbacks = ["/usr/bin/setpriv", "/bin/setpriv"];
        foreach (string fallback in fallbacks)
        {
            if (isExecutable(fallback))
            {
                return fallback;
            }
        }

        return null;
    }

    internal static bool ValidateSetprivHelpOutput(int exitCode, string stdout, string stderr)
    {
        _ = stderr;
        return exitCode == 0
            && !string.IsNullOrEmpty(stdout)
            && stdout.Contains("--ambient-caps", StringComparison.OrdinalIgnoreCase)
            && stdout.Contains("--no-new-privs", StringComparison.OrdinalIgnoreCase)
            && stdout.Contains("--reset-env", StringComparison.OrdinalIgnoreCase);
    }

    private static Task EnsureSetprivAvailableAsync(CancellationToken ct) =>
        EnsureSetprivAvailableAsync(
            findSetpriv: static () => FindSetprivExecutable(
                Environment.GetEnvironmentVariable,
                static path => File.Exists(path) && Access(path, XOk) == 0
            ),
            runSetprivHelp: RunSetprivHelpAsync,
            ct: ct
        );

    internal static async Task EnsureSetprivAvailableAsync(
        Func<string?> findSetpriv,
        Func<string, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>> runSetprivHelp,
        CancellationToken ct = default
    )
    {
        string? setprivPath = findSetpriv();
        if (string.IsNullOrEmpty(setprivPath))
        {
            throw CreateSetprivFailureException(
                "Could not find 'setpriv' in PATH, '/usr/bin/setpriv', or '/bin/setpriv'."
            );
        }

        (int exitCode, string stdout, string stderr) = await runSetprivHelp(setprivPath, ct);
        if (!ValidateSetprivHelpOutput(exitCode, stdout, stderr))
        {
            string trimmedErr = stderr.Trim();
            string detail = string.IsNullOrEmpty(trimmedErr)
                ? $"'{setprivPath} --help' exited with code {exitCode} without required flags (--ambient-caps, --no-new-privs, --reset-env)."
                : trimmedErr;
            throw CreateSetprivFailureException(detail);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunSetprivHelpAsync(
        string setprivPath,
        CancellationToken ct
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = setprivPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--help");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw CreateSetprivFailureException($"Cannot execute '{setprivPath} --help'.");
            }
        }
        catch (Win32Exception ex)
        {
            throw CreateSetprivFailureException(ex.Message);
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        return (process.ExitCode, stdout, stderr);
    }

    internal static InvalidOperationException CreateSetprivFailureException(string? detail)
    {
        string trimmed = detail?.Trim() ?? string.Empty;
        string suffix = string.IsNullOrEmpty(trimmed) ? string.Empty : $" Details: {trimmed}";
        return new InvalidOperationException(
            $"Failed to run elevated sing-box via 'setpriv' (from 'util-linux'). Ensure 'util-linux' is installed and 'setpriv' supports '--ambient-caps', '--no-new-privs', and '--reset-env'.{suffix}"
        );
    }

    private static bool IsPermissionErrno(int errno) =>
        errno is EAcces or EPerm or ERofs;

    private static UnauthorizedAccessException CreateUnwritableStateException(string targetPath, string stateDir) =>
        new(
            $"State path '{targetPath}' is not writable by the current user. Fix ownership with: sudo chown -R {Environment.UserName} \"{stateDir}\""
        );

    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint GetUid();

    [LibraryImport("libc", EntryPoint = "getgid")]
    private static partial uint GetGid();

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "access", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string pathname, int mode);
}
