using Sheath.Core;

namespace Sheath.Platform;

internal interface IProcessPlatform
{
    bool IsSudoInvocation();

    void EnsureNotSudoInvocation();

    SheathPaths ResolveCallerPaths(SheathPaths defaultPaths);

    void EnsureStateDirectoryWritable(string stateDir);

    Task<int> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct = default
    );
}
