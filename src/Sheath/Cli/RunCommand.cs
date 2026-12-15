using System.CommandLine;
using Sheath.Core;
using Sheath.Orchestration;

namespace Sheath.Cli;

internal static class RunCommand
{
    public static Command Build(SheathRuntime runtime, Option<bool> yesOption)
    {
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
        var profileOption = new Option<string?>("-p", "--profile")
        {
            Description = "Managed profile name to run"
        };
        var daemonOption = new Option<bool>("--daemon", "-d")
        {
            Description = "Start sing-box in the background"
        };
        var elevateOption = new Option<bool>("--elevate")
        {
            Description = "Run sing-box with elevated privileges (sudo)"
        };

        var command = new Command("run", "Run sing-box using a profile or hand-written config")
        {
            configFileOption,
            configDirOption,
            workingDirOption,
            profileOption,
            daemonOption,
            elevateOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            string? configFile = CliParsing.GetOptionalNonEmptyOption(parseResult, configFileOption);
            string? configDir = CliParsing.GetOptionalNonEmptyOption(parseResult, configDirOption);
            string? workingDir = CliParsing.GetOptionalNonEmptyOption(parseResult, workingDirOption);
            string? profileName = CliParsing.GetOptionalNonEmptyOption(parseResult, profileOption);
            bool daemon = parseResult.GetValue(daemonOption);
            bool elevate = parseResult.GetValue(elevateOption);
            bool assumeYes = parseResult.GetValue(yesOption);

            RunManager manager = runtime.CreateRunManager();
            RunRequest request = new(
                ConfigFilePath: configFile,
                ConfigDirectoryPath: configDir,
                WorkingDirectory: workingDir,
                ProfileName: profileName,
                Daemon: daemon,
                Elevate: elevate,
                AllowInteractivePrompt: runtime.Output.CanPrompt);

            RunResult result;
            try
            {
                result = await manager.RunAsync(request, ct);
            }
            catch (ConfigDisambiguationRequiredException ex)
            {
                if (!runtime.Output.CanPrompt)
                {
                    runtime.Output.WriteError(ex.Message);
                    return ExitCodes.InvalidArguments;
                }

                ProfileStatusRecord selected = await runtime.Output.PromptSelectAsync(
                    "Multiple profiles are available. Select a profile to run:",
                    ex.AvailableProfiles,
                    "Specify '-p <name>' or run 'sheath profile use <name>'.",
                    converter: static p => p.Name,
                    ct: ct);

                request = request with { ProfileName = selected.Name };
                result = await manager.RunAsync(request, ct);
            }

            if (result.ElevationRequired && !request.Elevate)
            {
                bool shouldElevate = assumeYes || (
                    runtime.Output.CanPrompt && await runtime.Output.PromptConfirmAsync(
                        "sing-box requires elevated privileges. Retry with '--elevate'?",
                        assumeYes: false,
                        "Re-run with 'sheath run --elevate'.",
                        ct: ct));

                if (!shouldElevate)
                {
                    runtime.Output.WriteError(
                        "Elevated privileges are required to start sing-box.",
                        "Re-run with 'sheath run --elevate'.");
                    return ExitCodes.PermissionDenied;
                }

                string? firstAppliedPending = result.AppliedPendingVersion;
                string? firstPendingWarning = result.PendingWarning;

                request = request with { Elevate = true };
                result = await manager.RunAsync(request, ct);
                result = result with
                {
                    AppliedPendingVersion = result.AppliedPendingVersion ?? firstAppliedPending,
                    PendingWarning = result.PendingWarning ?? firstPendingWarning,
                };
            }

            if (!string.IsNullOrWhiteSpace(result.AppliedPendingVersion))
            {
                runtime.Output.WriteInfo($"Applied pending core version {result.AppliedPendingVersion}.");
            }

            if (!string.IsNullOrWhiteSpace(result.PendingWarning))
            {
                runtime.Output.WriteWarning(result.PendingWarning);
            }

            if (!result.Daemon)
            {
                if (!string.IsNullOrWhiteSpace(result.ElevatedPermissionHint))
                {
                    runtime.Output.WriteWarning(result.ElevatedPermissionHint);
                }

                return result.ExitCode;
            }

            if (result.ExitCode != ExitCodes.Success)
            {
                runtime.Output.WriteError(
                    $"sing-box exited immediately with code {result.ExitCode}.",
                    result.LogPath is null ? null : $"Check log: {result.LogPath}");

                if (result.TailLines is { Count: > 0 } tailLines)
                {
                    foreach (string line in tailLines)
                    {
                        runtime.Output.WriteErrorRawLine(line);
                    }
                }

                if (!string.IsNullOrWhiteSpace(result.ElevatedPermissionHint))
                {
                    runtime.Output.WriteWarning(result.ElevatedPermissionHint);
                }

                return result.ExitCode;
            }

            runtime.Output.WriteSuccess($"sing-box started in background (PID {result.Pid}).");
            if (!string.IsNullOrWhiteSpace(result.ConfigPath))
            {
                string label = result.IsDirectory ? "Config dir" : "Config";
                runtime.Output.WriteInfo($"{label}: {result.ConfigPath}");
            }

            if (!string.IsNullOrWhiteSpace(result.LogPath))
            {
                runtime.Output.WriteInfo($"Log: {result.LogPath}");
            }

            runtime.Output.WriteInfo(
                "Next: 'sheath status' to inspect, 'sheath logs -f' to follow logs, 'sheath stop' to stop.");
            return ExitCodes.Success;
        });

        return command;
    }
}
