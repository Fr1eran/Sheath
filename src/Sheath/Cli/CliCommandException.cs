namespace Sheath.Cli;

internal sealed class CliCommandException(
    int exitCode,
    string message,
    string? hint = null,
    Exception? innerException = null)
    : Exception(message, innerException)
{
    public int ExitCode { get; } = exitCode;
    public string? Hint { get; } = hint;
}