using System.CommandLine;
using Sheath.Orchestration;

namespace Sheath.Cli;

internal static class RunCommand
{
    public static Command Build(SheathRuntime runtime)
    {
        var configFileOption = CreateNonEmptyOption("-c", "--config", "Path to a hand-written sing-box configuration file");
        var configDirOption = CreateNonEmptyOption("-C", "--config-directory", "Path to a hand-written sing-box configuration directory");
        var workingDirOption = CreateNonEmptyOption("-D", "--directory", "Working directory for sing-box");

        var command = new Command("run", "Run sing-box in the foreground using a hand-written config")
        {
            configFileOption,
            configDirOption,
            workingDirOption,
        };

        AddConfigSelectionValidator(command, configFileOption, configDirOption);

        command.SetAction(async (parseResult, ct) =>
        {
            string? configFile = parseResult.GetValue(configFileOption)?.Trim();
            string? configDir = parseResult.GetValue(configDirOption)?.Trim();
            string? workingDir = parseResult.GetValue(workingDirOption)?.Trim();

            RunManager manager = runtime.CreateRunManager();
            RunRequest request = new(
                ConfigFilePath: configFile,
                ConfigDirectoryPath: configDir,
                WorkingDirectory: workingDir);

            RunResult result = await manager.RunAsync(request, ct);
            return result.ExitCode;
        });

        return command;
    }

    internal static Option<string?> CreateNonEmptyOption(string name, string alias, string description)
    {
        var option = new Option<string?>(name, alias) { Description = description };
        option.Validators.Add(result =>
        {
            if (result.Tokens.Count > 0 && string.IsNullOrWhiteSpace(result.Tokens[0].Value))
            {
                result.AddError($"Option '{option.Name}' cannot be empty.");
            }
        });
        return option;
    }

    internal static void AddConfigSelectionValidator(
        Command command,
        Option<string?> configFileOption,
        Option<string?> configDirOption) =>
        command.Validators.Add(result =>
        {
            bool hasFile = result.GetResult(configFileOption) is not null;
            bool hasDir = result.GetResult(configDirOption) is not null;

            if (hasFile && hasDir)
            {
                result.AddError("Cannot specify both '-c/--config' and '-C/--config-directory'.");
            }
            else if (!hasFile && !hasDir)
            {
                result.AddError("Specify '-c/--config' or '-C/--config-directory'.");
            }
        });
}
