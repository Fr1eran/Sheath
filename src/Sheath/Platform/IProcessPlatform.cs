namespace Sheath.Platform;

internal interface IProcessPlatform
{
    void EnsureNotSudoInvocation();

    void EnsureStateDirectoryWritable(string stateDir);

    Task<int> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool elevate,
        bool nonInteractive = false,
        CancellationToken ct = default
    );
}
