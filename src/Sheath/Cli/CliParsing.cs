using System.CommandLine;

namespace Sheath.Cli;

internal static class CliParsing
{
    public static string? GetOptionalNonEmptyArgument(
        ParseResult parseResult,
        Argument<string?> argument)
    {
        string? value = parseResult.GetValue(argument);
        if (parseResult.GetResult(argument) is not null && string.IsNullOrWhiteSpace(value))
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                $"Argument '{argument.Name}' cannot be empty.");
        }

        return value?.Trim();
    }

    public static string? GetOptionalNonEmptyOption(
        ParseResult parseResult,
        Option<string?> option)
    {
        string? value = parseResult.GetValue(option);
        if (parseResult.GetResult(option) is not null && string.IsNullOrWhiteSpace(value))
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                $"Option '{option.Name}' cannot be empty.");
        }

        return value?.Trim();
    }
}