namespace Sheath.Core
{
    internal sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

    internal interface IProcessRunner
    {
        Task<ProcessResult> RunAsync(
            string programName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken ct = default
        );
    }
}
