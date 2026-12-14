using System.CommandLine;

namespace Sheath.Cli;

internal static class LogsCommand
{
    private const int DefaultLines = 100;

    public static Command Build(SheathRuntime runtime)
    {
        var followOption = new Option<bool>("--follow", "-f")
        {
            Description = "Follow log output as new lines are written"
        };
        var linesOption = new Option<int>("--lines", "-n")
        {
            DefaultValueFactory = _ => DefaultLines,
            Description = "Number of trailing log lines to display"
        };

        var command = new Command("logs", "Show or follow sing-box background logs")
        {
            followOption,
            linesOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            int lines = parseResult.GetValue(linesOption);
            if (lines < 0)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "Option '--lines' cannot be negative.");
            }

            bool follow = parseResult.GetValue(followOption);

            try
            {
                await runtime.RuntimeBackend.ReadLogsAsync(
                    lines,
                    follow,
                    onLine: (line, _) =>
                    {
                        runtime.Output.WriteRawLine(line);
                        return ValueTask.CompletedTask;
                    },
                    ct: ct);
                return ExitCodes.Success;
            }
            catch (FileNotFoundException)
            {
                runtime.Output.WriteError(
                    "No log file found for sing-box.",
                    "Start sing-box in background with 'sheath run -d' first.");
                return ExitCodes.ServiceUnavailable;
            }
        });

        return command;
    }
}
