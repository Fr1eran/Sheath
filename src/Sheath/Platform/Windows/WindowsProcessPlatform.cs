namespace Sheath.Platform.Windows;

internal sealed class WindowsProcessPlatform : IProcessPlatform
{
    private static PlatformNotSupportedException NotImplemented() =>
        new("Windows process platform support is planned for M5.");

    public void EnsureNotSudoInvocation() => throw NotImplemented();

    public void EnsureStateDirectoryWritable(string stateDir) =>
        throw NotImplemented();

    public Task<int> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool elevate,
        bool nonInteractive = false,
        CancellationToken ct = default
    ) => throw NotImplemented();
}
