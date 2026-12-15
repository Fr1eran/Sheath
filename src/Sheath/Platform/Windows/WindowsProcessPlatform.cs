using Sheath.Core;

namespace Sheath.Platform.Windows;

internal sealed class WindowsProcessPlatform : IProcessPlatform
{
    private static PlatformNotSupportedException NotImplemented() =>
        new("Windows process platform support is planned for M5.");

    public bool IsSudoInvocation() => false;

    public void EnsureNotSudoInvocation()
    {
    }

    public SheathPaths ResolveCallerPaths(SheathPaths defaultPaths) => defaultPaths;

    public void EnsureStateDirectoryWritable(string stateDir) =>
        throw NotImplemented();

    public Task<int> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct = default
    ) => throw NotImplemented();
}
