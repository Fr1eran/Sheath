using System.Diagnostics;
using System.Text.Json;
using Sheath.Core;
using Sheath.Platform;

namespace Sheath.Orchestration;

internal sealed class DetachedProcessBackend(
    SheathPaths paths,
    IProcessPlatform processPlatform,
    string coreId = SheathPaths.DefaultCoreId,
    TimeProvider? timeProvider = null,
    TimeSpan? pollInterval = null
) : IRuntimeBackend
{
    private const int DefaultWarningScanLines = 100;
    private const int MaxRecentWarnings = 10;
    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultKillWaitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan DefaultFollowPollInterval = TimeSpan.FromMilliseconds(150);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _pollInterval = pollInterval ?? DefaultPollInterval;

    public async Task<RuntimeStatusSnapshot> ProbeAsync(CancellationToken ct = default)
    {
        string statePath = paths.GetRunStateFilePath(coreId);
        string defaultLogPath = paths.GetRunLogFilePath(coreId);

        (bool exists, RunStateDto? state) = await TryReadRunStateAsync(statePath, ct);
        if (!exists)
        {
            return new RuntimeStatusSnapshot(
                RuntimeInstanceState.NotRunning,
                LogPath: defaultLogPath
            );
        }

        if (!IsValidRunState(state))
        {
            return new RuntimeStatusSnapshot(
                RuntimeInstanceState.Stale,
                LogPath: defaultLogPath
            );
        }

        string effectiveLogPath = string.IsNullOrWhiteSpace(state.LogPath) ? defaultLogPath : state.LogPath;
        (long StartTimeTicks, long RssBytes)? proc = processPlatform.ProbeProcess(state.Pid);
        if (proc is null || proc.Value.StartTimeTicks != state.StartTimeTicks)
        {
            return new RuntimeStatusSnapshot(
                RuntimeInstanceState.Stale,
                Pid: state.Pid,
                StartedAtUtc: state.StartedAtUtc,
                Elevated: state.Elevated,
                CoreVersion: state.CoreVersion,
                CoreChannel: state.CoreChannel,
                ConfigPath: state.ConfigPath,
                IsDirectory: state.IsDirectory,
                WorkingDirectory: state.WorkingDirectory,
                LogPath: effectiveLogPath
            );
        }

        TimeSpan uptime = _timeProvider.GetUtcNow() - state.StartedAtUtc;
        if (uptime < TimeSpan.Zero)
        {
            uptime = TimeSpan.Zero;
        }

        IReadOnlyList<string> recentWarnings = await ReadRecentWarningsAsync(effectiveLogPath, ct);

        return new RuntimeStatusSnapshot(
            RuntimeInstanceState.Running,
            Pid: state.Pid,
            StartedAtUtc: state.StartedAtUtc,
            Uptime: uptime,
            RssBytes: proc.Value.RssBytes,
            Elevated: state.Elevated,
            CoreVersion: state.CoreVersion,
            CoreChannel: state.CoreChannel,
            ConfigPath: state.ConfigPath,
            IsDirectory: state.IsDirectory,
            WorkingDirectory: state.WorkingDirectory,
            LogPath: effectiveLogPath,
            RecentWarnings: recentWarnings
        );
    }

    public async Task<RuntimeStopResult> StopAsync(
        TimeSpan? timeout = null,
        bool force = false,
        bool allowInteractivePrompt = false,
        CancellationToken ct = default
    )
    {
        TimeSpan effectiveTimeout = timeout ?? DefaultStopTimeout;
        if (effectiveTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout cannot be negative.");
        }

        string statePath = paths.GetRunStateFilePath(coreId);
        (bool preExists, RunStateDto? preState) = await TryReadRunStateAsync(statePath, ct);
        if (preExists
            && IsValidRunState(preState)
            && IsProcessMatching(preState.Pid, preState.StartTimeTicks)
            && preState.Elevated
            && processPlatform.RequiresPrivilegedSignal(preState.Pid))
        {
            await processPlatform.ValidateElevationCredentialsAsync(allowInteractivePrompt, ct);
        }

        await using FileLock _ = await FileLock.AcquireAsync(paths.GetRunLockFilePath(coreId), ct: ct);

        (bool exists, RunStateDto? state) = await TryReadRunStateAsync(statePath, ct);
        if (!exists)
        {
            return new RuntimeStopResult(RuntimeStopOutcome.NotRunning);
        }

        if (!IsValidRunState(state))
        {
            StoreHelper.TryDeleteFile(statePath);
            return new RuntimeStopResult(RuntimeStopOutcome.NotRunning, StaleStateCleaned: true);
        }

        if (!IsProcessMatching(state.Pid, state.StartTimeTicks))
        {
            StoreHelper.TryDeleteFile(statePath);
            return new RuntimeStopResult(
                RuntimeStopOutcome.NotRunning,
                Pid: state.Pid,
                StaleStateCleaned: true
            );
        }

        if (force)
        {
            bool killDelivered = await processPlatform.SendSignalAsync(
                state.Pid,
                forceKill: true,
                state.Elevated,
                allowInteractivePrompt,
                ct
            );

            TimeSpan killWait = timeout ?? DefaultKillWaitTimeout;
            if (!killDelivered || await WaitForExitAsync(state.Pid, state.StartTimeTicks, killWait, ct))
            {
                StoreHelper.TryDeleteFile(statePath);
                return new RuntimeStopResult(
                    RuntimeStopOutcome.Stopped,
                    Pid: state.Pid,
                    ForcedKill: true
                );
            }

            return new RuntimeStopResult(
                RuntimeStopOutcome.TimedOut,
                Pid: state.Pid,
                ForcedKill: true
            );
        }

        bool termDelivered = await processPlatform.SendSignalAsync(
            state.Pid,
            forceKill: false,
            state.Elevated,
            allowInteractivePrompt,
            ct
        );

        if (!termDelivered || await WaitForExitAsync(state.Pid, state.StartTimeTicks, effectiveTimeout, ct))
        {
            StoreHelper.TryDeleteFile(statePath);
            return new RuntimeStopResult(
                RuntimeStopOutcome.Stopped,
                Pid: state.Pid,
                ForcedKill: false
            );
        }

        // Re-verify fingerprint before escalating to SIGKILL.
        if (!IsProcessMatching(state.Pid, state.StartTimeTicks))
        {
            StoreHelper.TryDeleteFile(statePath);
            return new RuntimeStopResult(
                RuntimeStopOutcome.Stopped,
                Pid: state.Pid,
                ForcedKill: false
            );
        }

        bool escalatedKillDelivered = await processPlatform.SendSignalAsync(
            state.Pid,
            forceKill: true,
            state.Elevated,
            allowInteractivePrompt,
            ct
        );

        if (!escalatedKillDelivered
            || await WaitForExitAsync(state.Pid, state.StartTimeTicks, DefaultKillWaitTimeout, ct))
        {
            StoreHelper.TryDeleteFile(statePath);
            return new RuntimeStopResult(
                RuntimeStopOutcome.Stopped,
                Pid: state.Pid,
                ForcedKill: true
            );
        }

        return new RuntimeStopResult(
            RuntimeStopOutcome.TimedOut,
            Pid: state.Pid,
            ForcedKill: true
        );
    }

    public async Task ReadLogsAsync(
        int lines = 100,
        bool follow = false,
        Func<string, CancellationToken, ValueTask>? onLine = null,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lines);

        string logPath = paths.GetRunLogFilePath(coreId);
        if (!File.Exists(logPath))
        {
            throw new FileNotFoundException("Log file does not exist.", logPath);
        }

        FileStreamOptions options = new()
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 4096,
            Options = FileOptions.Asynchronous,
        };

        await using var stream = new FileStream(logPath, options);
        using var reader = new StreamReader(stream);

        if (lines > 0)
        {
            Queue<string> tail = new(lines);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (tail.Count == lines)
                {
                    tail.Dequeue();
                }

                tail.Enqueue(line);
            }

            if (onLine is not null)
            {
                foreach (string line in tail)
                {
                    await onLine(line, ct);
                }
            }
        }
        else if (follow)
        {
            stream.Seek(0, SeekOrigin.End);
        }

        if (!follow)
        {
            return;
        }

        long lastPosition = stream.Position;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (stream.Length < lastPosition)
                {
                    stream.Seek(0, SeekOrigin.Begin);
                    reader.DiscardBufferedData();
                    lastPosition = 0;
                }

                string? nextLine = await reader.ReadLineAsync(ct);
                if (nextLine is not null)
                {
                    lastPosition = stream.Position;
                    if (onLine is not null)
                    {
                        await onLine(nextLine, ct);
                    }

                    continue;
                }

                lastPosition = stream.Position;
                await Task.Delay(DefaultFollowPollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal static async Task<IReadOnlyList<string>> ReadTailLinesAsync(
        string logPath,
        int maxLines,
        CancellationToken ct = default
    )
    {
        if (maxLines <= 0 || !File.Exists(logPath))
        {
            return [];
        }

        FileStreamOptions options = new()
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 4096,
            Options = FileOptions.Asynchronous,
        };

        try
        {
            await using var stream = new FileStream(logPath, options);
            using var reader = new StreamReader(stream);
            Queue<string> tail = new(maxLines);

            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (tail.Count == maxLines)
                {
                    tail.Dequeue();
                }

                tail.Enqueue(line);
            }

            return [.. tail];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            return [];
        }
    }

    private bool IsProcessMatching(int pid, long expectedStartTimeTicks)
    {
        (long StartTimeTicks, long RssBytes)? proc = processPlatform.ProbeProcess(pid);
        return proc is { } p && p.StartTimeTicks == expectedStartTimeTicks;
    }

    private async Task<bool> WaitForExitAsync(
        int pid,
        long expectedStartTimeTicks,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        if (!IsProcessMatching(pid, expectedStartTimeTicks))
        {
            return true;
        }

        if (timeout <= TimeSpan.Zero)
        {
            return false;
        }

        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < timeout)
        {
            await Task.Delay(_pollInterval, ct);
            if (!IsProcessMatching(pid, expectedStartTimeTicks))
            {
                return true;
            }
        }

        return !IsProcessMatching(pid, expectedStartTimeTicks);
    }

    private static async Task<IReadOnlyList<string>> ReadRecentWarningsAsync(
        string logPath,
        CancellationToken ct
    )
    {
        IReadOnlyList<string> lines = await ReadTailLinesAsync(logPath, DefaultWarningScanLines, ct);
        if (lines.Count == 0)
        {
            return [];
        }

        List<string> warnings = [];
        foreach (string line in lines)
        {
            if (line.Contains("WARN", StringComparison.OrdinalIgnoreCase)
                || line.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
                || line.Contains("FATAL", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(line);
            }
        }

        if (warnings.Count <= MaxRecentWarnings)
        {
            return warnings;
        }

        return warnings.GetRange(warnings.Count - MaxRecentWarnings, MaxRecentWarnings);
    }

    private static async Task<(bool Exists, RunStateDto? State)> TryReadRunStateAsync(
        string statePath,
        CancellationToken ct
    )
    {
        if (!File.Exists(statePath))
        {
            return (false, null);
        }

        try
        {
            FileStreamOptions options = new()
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 4096,
                Options = FileOptions.Asynchronous,
            };

            await using var stream = new FileStream(statePath, options);
            RunStateDto? state = await JsonSerializer.DeserializeAsync(
                stream,
                SheathJsonContext.Default.RunStateDto,
                ct
            );
            return (true, state);
        }
        catch (FileNotFoundException)
        {
            return (false, null);
        }
        catch (JsonException)
        {
            return (true, null);
        }
    }

    private static bool IsValidRunState([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] RunStateDto? state) =>
        state is not null
        && state.SchemaVersion == SheathJsonContext.SupportedSchemaVersion
        && state.Pid > 0
        && state.StartTimeTicks > 0;
}
