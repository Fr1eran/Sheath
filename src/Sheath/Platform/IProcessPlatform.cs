namespace Sheath.Platform;

internal sealed record ForegroundRunResult(
    int ExitCode,
    IReadOnlyList<string> TailLines,
    TimeSpan Elapsed
);

internal sealed record DetachedStartResult(
    int Pid,
    long StartTimeTicks
);

internal sealed class DetachedProcessStartException(string message, bool pidCaptured = false)
    : InvalidOperationException(message)
{
    public bool PidCaptured { get; } = pidCaptured;
}

internal interface IProcessPlatform
{
    bool IsSudoInvocation();

    void EnsureNotSudoInvocation();

    void EnsureStateDirectoryWritable(string stateDir, IReadOnlyList<string>? userWritableFilesOnly = null);

    (long StartTimeTicks, long RssBytes)? ProbeProcess(int pid);

    Task ValidateElevationCredentialsAsync(bool allowInteractivePrompt, CancellationToken ct = default);

    Task<ForegroundRunResult> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool elevate,
        CancellationToken ct = default
    );

    Task<DetachedStartResult> StartDetachedAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string logFilePath,
        bool elevate,
        CancellationToken ct = default
    );

    Task<bool> SendSignalAsync(
        int pid,
        bool forceKill,
        bool elevated,
        bool allowInteractivePrompt = false,
        CancellationToken ct = default
    );

    bool RequiresPrivilegedSignal(int pid);

    bool MatchesPermissionDeniedSignature(IReadOnlyList<string> lines);
}
