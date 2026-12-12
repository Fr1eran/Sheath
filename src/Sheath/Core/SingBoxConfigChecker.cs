namespace Sheath.Core;

internal sealed record ConfigCheckResult(
    bool IsValid,
    string Output
);

internal sealed class SingBoxConfigChecker(
    IProcessRunner processRunner,
    TimeSpan? checkTimeout = null
)
{
    private static readonly TimeSpan DefaultCheckTimeout = TimeSpan.FromSeconds(15);

    private readonly TimeSpan _checkTimeout = checkTimeout ?? DefaultCheckTimeout;

    public Task<ConfigCheckResult> CheckFileAsync(
        string binaryPath,
        string configFilePath,
        string? workingDirectory = null,
        CancellationToken ct = default
    ) => RunCheckAsync(binaryPath, "-c", configFilePath, workingDirectory, ct);

    public Task<ConfigCheckResult> CheckDirectoryAsync(
        string binaryPath,
        string configDirectoryPath,
        string? workingDirectory = null,
        CancellationToken ct = default
    ) => RunCheckAsync(binaryPath, "-C", configDirectoryPath, workingDirectory, ct);

    private async Task<ConfigCheckResult> RunCheckAsync(
        string binaryPath,
        string targetFlag,
        string targetPath,
        string? workingDirectory,
        CancellationToken ct
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        string[] arguments = string.IsNullOrWhiteSpace(workingDirectory)
            ? ["check", targetFlag, targetPath]
            : ["check", targetFlag, targetPath, "-D", workingDirectory];

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_checkTimeout);

        ProcessResult result;
        try
        {
            result = await processRunner.RunAsync(binaryPath, arguments, ct: timeoutCts.Token);
        }
        catch (OperationCanceledException) when (
            !ct.IsCancellationRequested && timeoutCts.IsCancellationRequested
        )
        {
            throw new TimeoutException(
                $"Checking config '{targetPath}' with '{binaryPath}' timed out after {_checkTimeout.TotalSeconds:0.###}s."
            );
        }

        string output = CombineOutput(result.StandardOutput, result.StandardError);
        return new ConfigCheckResult(result.ExitCode == 0, output);
    }

    private static string CombineOutput(string standardOutput, string standardError)
    {
        string trimmedOut = standardOutput.Trim();
        string trimmedErr = standardError.Trim();

        return (trimmedOut.Length > 0, trimmedErr.Length > 0) switch
        {
            (false, false) => string.Empty,
            (true, false) => trimmedOut,
            (false, true) => trimmedErr,
            (true, true) => $"{trimmedErr}{Environment.NewLine}{trimmedOut}",
        };
    }
}