using System.CommandLine;
using Sheath.Orchestration;

namespace Sheath.Cli;

internal static class RunCommand
{
    public static Command Build(SheathRuntime runtime, Option<bool> yesOption)
    {
        _ = yesOption;

        var configFileOption = new Option<string?>("-c", "--config")
        {
            Description = "Path to a hand-written sing-box configuration file"
        };
        var configDirOption = new Option<string?>("-C", "--config-directory")
        {
            Description = "Path to a hand-written sing-box configuration directory"
        };
        var workingDirOption = new Option<string?>("-D", "--directory")
        {
            Description = "Working directory for sing-box"
        };
        var elevateOption = new Option<bool>("--elevate")
        {
            Description = "Run sing-box with elevated privileges (sudo)"
        };

        var command = new Command("run", "Run sing-box in the foreground using a hand-written config")
        {
            configFileOption,
            configDirOption,
            workingDirOption,
            elevateOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            string? configFile = CliParsing.GetOptionalNonEmptyOption(parseResult, configFileOption);
            string? configDir = CliParsing.GetOptionalNonEmptyOption(parseResult, configDirOption);
            string? workingDir = CliParsing.GetOptionalNonEmptyOption(parseResult, workingDirOption);
            bool elevate = parseResult.GetValue(elevateOption);

            RunManager manager = runtime.CreateRunManager();
            RunRequest request = new(
                ConfigFilePath: configFile,
                ConfigDirectoryPath: configDir,
                WorkingDirectory: workingDir,
                Elevate: elevate,
                NonInteractive: !runtime.Output.CanPrompt);

            RunResult result = await manager.RunAsync(request, ct);
            return result.ExitCode;
        });

        return command;
    }
}
