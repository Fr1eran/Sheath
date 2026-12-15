using Sheath.Core;
using Sheath.Platform;

namespace Sheath.Orchestration;

internal sealed class RuntimeAlreadyRunningException(int pid) : InvalidOperationException(
    $"sing-box is already running (PID {pid}). Stop it first with 'sheath stop'."
)
{
    public int Pid { get; } = pid;
}

internal sealed record RunRequest(
    string? ConfigFilePath = null,
    string? ConfigDirectoryPath = null,
    string? WorkingDirectory = null,
    string? ProfileName = null,
    bool Daemon = false,
    bool Elevate = false,
    bool AllowInteractivePrompt = false
);

internal sealed record RunResult(
    bool Daemon,
    int ExitCode,
    bool ElevationRequired = false,
    int? Pid = null,
    string? ConfigPath = null,
    bool IsDirectory = false,
    string? WorkingDirectory = null,
    string? LogPath = null,
    string? AppliedPendingVersion = null,
    string? PendingWarning = null,
    IReadOnlyList<string>? TailLines = null,
    string? ElevatedPermissionHint = null
);

internal sealed class RunManager(
    SheathPaths paths,
    ConfigResolver configResolver,
    CoreManager coreManager,
    IProcessPlatform processPlatform,
    IRuntimeBackend runtimeBackend,
    string coreId = SheathPaths.DefaultCoreId,
    TimeProvider? timeProvider = null,
    TimeSpan? startupProbeDelay = null,
    TimeSpan? fastExitThreshold = null
)
{
    private const long MaxLogFileBytes = 5L * 1024 * 1024;
    private const int DetachedFastExitTailLines = 32;
    internal const string MinimalCapabilitiesPermissionHint =
        "sing-box already ran with minimal elevated capabilities (net_admin, net_bind_service, sys_ptrace, dac_read_search) and --no-new-privs. Remaining permission errors may be due to unsupported capabilities or read-only or root-owned paths.";

    private const UnixFileMode StateDirMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode StateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly TimeSpan DefaultStartupProbeDelay = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan DefaultFastExitThreshold = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _startupProbeDelay = startupProbeDelay ?? DefaultStartupProbeDelay;
    private readonly TimeSpan _fastExitThreshold = fastExitThreshold ?? DefaultFastExitThreshold;

    public async Task<RunResult> RunAsync(RunRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        processPlatform.EnsureNotSudoInvocation();

        string stateDir = paths.GetCoreStateDir(coreId);
        string logPath = paths.GetRunLogFilePath(coreId);
        IReadOnlyList<string>? userWritableFilesOnly = request.Elevate
            ? [
                paths.GetRunLockFilePath(coreId),
                paths.GetRunStateFilePath(coreId),
                logPath,
                $"{logPath}.1",
            ]
            : null;
        processPlatform.EnsureStateDirectoryWritable(stateDir, userWritableFilesOnly);

        ResolvedConfig config = await configResolver.ResolveAsync(
            request.ConfigFilePath,
            request.ConfigDirectoryPath,
            request.ProfileName,
            selectProfileAsync: null,
            ct
        );

        string workingDirectory = !string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? Path.GetFullPath(request.WorkingDirectory.Trim())
            : stateDir;

        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory) && !Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException($"Working directory does not exist: '{workingDirectory}'.");
        }

        if (request.Elevate)
        {
            RuntimeStatusSnapshot preProbe = await runtimeBackend.ProbeAsync(ct);
            if (preProbe.IsRunning)
            {
                throw new RuntimeAlreadyRunningException(preProbe.Pid!.Value);
            }

            await processPlatform.ValidateElevationCredentialsAsync(request.AllowInteractivePrompt, ct);
        }

        CoreExecutionPreparationResult preparation;

        await using (FileLock _ = await FileLock.AcquireAsync(paths.GetRunLockFilePath(coreId), ct: ct))
        {
            RuntimeStatusSnapshot existing = await runtimeBackend.ProbeAsync(ct);
            if (existing.IsRunning)
            {
                throw new RuntimeAlreadyRunningException(existing.Pid!.Value);
            }

            if (existing.IsStale)
            {
                StoreHelper.TryDeleteFile(paths.GetRunStateFilePath(coreId));
            }

            preparation = await coreManager.PrepareForExecutionUnlockedAsync(ct);
            StoreHelper.EnsureDirectory(stateDir, StateDirMode);

            if (request.Daemon)
            {
                PrepareRunLogFile(logPath);

                string[] daemonArgs = BuildSingBoxRunArguments(config, workingDirectory);
                DetachedStartResult started;
                (long StartTimeTicks, long RssBytes)? probe;
                try
                {
                    started = await processPlatform.StartDetachedAsync(
                        preparation.CoreBinary.BinaryPath,
                        daemonArgs,
                        workingDirectory,
                        logPath,
                        request.Elevate,
                        ct
                    );

                    if (_startupProbeDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(_startupProbeDelay, ct);
                    }

                    probe = processPlatform.ProbeProcess(started.Pid);
                }
                catch (DetachedProcessStartException ex)
                {
                    IReadOnlyList<string> tailLines = await DetachedProcessBackend.ReadTailLinesAsync(
                        logPath,
                        DetachedFastExitTailLines,
                        ct
                    );
                    if (!ex.PidCaptured && tailLines.Count == 0)
                    {
                        throw;
                    }

                    return BuildDaemonFastExitResult(
                        config,
                        workingDirectory,
                        logPath,
                        preparation,
                        request.Elevate,
                        tailLines
                    );
                }

                if (probe is null || probe.Value.StartTimeTicks != started.StartTimeTicks)
                {
                    IReadOnlyList<string> tailLines = await DetachedProcessBackend.ReadTailLinesAsync(
                        logPath,
                        DetachedFastExitTailLines,
                        ct
                    );
                    return BuildDaemonFastExitResult(
                        config,
                        workingDirectory,
                        logPath,
                        preparation,
                        request.Elevate,
                        tailLines
                    );
                }

                RunStateDto runState = new()
                {
                    SchemaVersion = SheathJsonContext.SupportedSchemaVersion,
                    Pid = started.Pid,
                    StartTimeTicks = started.StartTimeTicks,
                    ConfigPath = config.Path,
                    IsDirectory = config.IsDirectory,
                    WorkingDirectory = workingDirectory,
                    Elevated = request.Elevate,
                    LogPath = logPath,
                    StartedAtUtc = _timeProvider.GetUtcNow(),
                    CoreVersion = preparation.CoreBinary.Version,
                    CoreChannel = preparation.CoreBinary.Channel,
                };

                await StoreHelper.SaveJsonAsync(
                    paths.GetRunStateFilePath(coreId),
                    runState,
                    SheathJsonContext.Default.RunStateDto,
                    fileUnixMode: StateFileMode,
                    directoryUnixMode: StateDirMode,
                    ct: ct
                );

                return new RunResult(
                    Daemon: true,
                    ExitCode: 0,
                    Pid: started.Pid,
                    ConfigPath: config.Path,
                    IsDirectory: config.IsDirectory,
                    WorkingDirectory: workingDirectory,
                    LogPath: logPath,
                    AppliedPendingVersion: preparation.AppliedPendingVersion,
                    PendingWarning: preparation.PendingWarning
                );
            }
        }

        string[] foregroundArgs = BuildSingBoxRunArguments(config, workingDirectory);
        ForegroundRunResult fg = await processPlatform.RunForegroundAsync(
            preparation.CoreBinary.BinaryPath,
            foregroundArgs,
            workingDirectory,
            request.Elevate,
            ct
        );

        bool matchesPermissionDenied =
            fg.ExitCode != 0
            && processPlatform.MatchesPermissionDeniedSignature(fg.TailLines);

        bool fgElevationRequired =
            !request.Elevate
            && fg.Elapsed < _fastExitThreshold
            && matchesPermissionDenied;

        string? elevatedPermissionHint =
            request.Elevate && matchesPermissionDenied
                ? MinimalCapabilitiesPermissionHint
                : null;

        return new RunResult(
            Daemon: false,
            ExitCode: fg.ExitCode,
            ElevationRequired: fgElevationRequired,
            ConfigPath: config.Path,
            IsDirectory: config.IsDirectory,
            WorkingDirectory: workingDirectory,
            AppliedPendingVersion: preparation.AppliedPendingVersion,
            PendingWarning: preparation.PendingWarning,
            TailLines: fg.TailLines,
            ElevatedPermissionHint: elevatedPermissionHint
        );
    }

    private RunResult BuildDaemonFastExitResult(
        ResolvedConfig config,
        string workingDirectory,
        string logPath,
        CoreExecutionPreparationResult preparation,
        bool elevated,
        IReadOnlyList<string> tailLines
    )
    {
        bool matchesPermissionDenied = processPlatform.MatchesPermissionDeniedSignature(tailLines);
        bool elevationRequired = !elevated && matchesPermissionDenied;
        string? elevatedPermissionHint = elevated && matchesPermissionDenied
            ? MinimalCapabilitiesPermissionHint
            : null;

        return new RunResult(
            Daemon: true,
            ExitCode: 1,
            ElevationRequired: elevationRequired,
            ConfigPath: config.Path,
            IsDirectory: config.IsDirectory,
            WorkingDirectory: workingDirectory,
            LogPath: logPath,
            AppliedPendingVersion: preparation.AppliedPendingVersion,
            PendingWarning: preparation.PendingWarning,
            TailLines: tailLines,
            ElevatedPermissionHint: elevatedPermissionHint
        );
    }

    private static string[] BuildSingBoxRunArguments(ResolvedConfig config, string workingDirectory) =>
    [
        "run",
        config.IsDirectory ? "-C" : "-c",
        config.Path,
        "-D",
        workingDirectory,
    ];

    private static void PrepareRunLogFile(string logPath)
    {
        string? dir = Path.GetDirectoryName(logPath);
        if (!string.IsNullOrEmpty(dir))
        {
            StoreHelper.EnsureDirectory(dir, StateDirMode);
        }

        if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxLogFileBytes)
        {
            File.Move(logPath, $"{logPath}.1", overwrite: true);
        }

        FileStreamOptions options = new()
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.ReadWrite | FileShare.Delete,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = StateFileMode;
        }

        using var _ = new FileStream(logPath, options);
    }
}
