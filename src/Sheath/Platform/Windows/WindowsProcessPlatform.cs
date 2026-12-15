namespace Sheath.Platform.Windows;

internal sealed class WindowsProcessPlatform : IProcessPlatform
{
    private static PlatformNotSupportedException NotImplemented() =>
        new("Windows process platform support is planned for M5.");

    public bool IsSudoInvocation() => throw NotImplemented();

    public void EnsureNotSudoInvocation() => throw NotImplemented();

    public void EnsureStateDirectoryWritable(string stateDir, IReadOnlyList<string>? userWritableFilesOnly = null) =>
        throw NotImplemented();

    public (long StartTimeTicks, long RssBytes)? ProbeProcess(int pid) => throw NotImplemented();

    public Task ValidateElevationCredentialsAsync(bool allowInteractivePrompt, CancellationToken ct = default) =>
        throw NotImplemented();

    public Task<ForegroundRunResult> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool elevate,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task<DetachedStartResult> StartDetachedAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string logFilePath,
        bool elevate,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task<bool> SendSignalAsync(
        int pid,
        bool forceKill,
        bool elevated,
        bool allowInteractivePrompt = false,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public bool RequiresPrivilegedSignal(int pid) => throw NotImplemented();

    public bool MatchesPermissionDeniedSignature(IReadOnlyList<string> lines) => throw NotImplemented();
}
