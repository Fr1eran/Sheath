using System.CommandLine;
using System.Globalization;
using Sheath.Orchestration;

namespace Sheath.Cli;

internal static class ServiceCommand
{
    private const int DefaultTimeoutSeconds = 30;
    private const int DefaultLogLines = 50;

    public static Command Build(SheathRuntime runtime, Option<bool> yesOption)
    {
        var serviceCommand = new Command("service", "Manage sheath sing-box system service")
        {
            BuildInstallCommand(runtime),
            BuildRemoveCommand(runtime, yesOption),
            BuildControlCommand(
                runtime,
                name: "start",
                description: "Validate bound config and start the sheath service",
                execute: static (manager, timeout, noWait, ct) => manager.StartAsync(timeout, noWait, ct),
                triggeredMessage: "Triggered start for system service.",
                completedMessage: "Started system service."),
            BuildStopCommand(runtime),
            BuildControlCommand(
                runtime,
                name: "restart",
                description: "Validate bound config and restart the sheath service",
                execute: static (manager, timeout, noWait, ct) => manager.RestartAsync(timeout, noWait, ct),
                triggeredMessage: "Triggered restart for system service.",
                completedMessage: "Restarted system service."),
            BuildStatusCommand(runtime),
            BuildLogsCommand(runtime),
        };

        return serviceCommand;
    }

    private static Command BuildInstallCommand(SheathRuntime runtime)
    {
        var configFileOption = RunCommand.CreateNonEmptyOption("-c", "--config", "Path to a hand-written sing-box configuration file");
        var configDirOption = RunCommand.CreateNonEmptyOption("-C", "--config-directory", "Path to a hand-written sing-box configuration directory");
        var workingDirOption = RunCommand.CreateNonEmptyOption("-D", "--directory", "Working directory for sing-box");
        var noEnableOption = new Option<bool>("--no-enable")
        {
            Description = "Do not enable automatic startup at boot"
        };

        var command = new Command("install", "Install or update the sheath service unit")
        {
            configFileOption,
            configDirOption,
            workingDirOption,
            noEnableOption,
        };

        RunCommand.AddConfigSelectionValidator(command, configFileOption, configDirOption);

        command.SetAction(async (parseResult, ct) =>
        {
            string? configFile = parseResult.GetValue(configFileOption)?.Trim();
            string? configDir = parseResult.GetValue(configDirOption)?.Trim();
            string? workingDir = parseResult.GetValue(workingDirOption)?.Trim();
            bool noEnable = parseResult.GetValue(noEnableOption);

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceInstallResult result = await manager.InstallAsync(
                new ServiceInstallCommandRequest(
                    ConfigFilePath: configFile,
                    ConfigDirectoryPath: configDir,
                    WorkingDirectory: workingDir,
                    NoEnable: noEnable
                ),
                ct
            );

            runtime.Output.WriteSuccess($"Installed system service ({result.Outcome.UnitFilePath}).");
            runtime.Output.WriteInfo($"Binary : {result.Outcome.EffectiveBinaryPath}");
            runtime.Output.WriteInfo($"Config : {result.ConfigPath}");
            runtime.Output.WriteInfo($"State  : {result.Outcome.EffectiveStateDirectory}");
            runtime.Output.WriteInfo($"Enabled: {(result.Outcome.Enabled ? "yes" : "no")}");

            foreach (string warning in result.Outcome.Warnings)
            {
                runtime.Output.WriteWarning(warning);
            }

            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildRemoveCommand(SheathRuntime runtime, Option<bool> yesOption)
    {
        var command = new Command("remove", "Stop and remove the installed sheath service");

        command.SetAction(async (parseResult, ct) =>
        {
            bool assumeYes = parseResult.GetValue(yesOption);

            ServiceManager manager = runtime.CreateServiceManager();
            manager.EnsureInstalled();

            bool confirmed = await runtime.Output.PromptConfirmAsync(
                "Remove system service?",
                assumeYes,
                "Pass '--yes' ('-y') to confirm removal in non-interactive mode.",
                defaultValue: false,
                ct
            );

            if (!confirmed)
            {
                runtime.Output.WriteInfo("Removal cancelled.");
                return ExitCodes.Success;
            }

            await manager.RemoveAsync(ct);
            runtime.Output.WriteSuccess("Removed system service.");
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildControlCommand(
        SheathRuntime runtime,
        string name,
        string description,
        Func<ServiceManager, TimeSpan, bool, CancellationToken, Task<CoreDriftInfo?>> execute,
        string triggeredMessage,
        string completedMessage)
    {
        var noWaitOption = CreateNoWaitOption();
        Option<int> timeoutOption = CreateTimeoutOption();

        var command = new Command(name, description)
        {
            noWaitOption,
            timeoutOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            bool noWait = parseResult.GetValue(noWaitOption);
            TimeSpan timeout = TimeSpan.FromSeconds(parseResult.GetValue(timeoutOption));

            ServiceManager manager = runtime.CreateServiceManager();
            CoreDriftInfo? drift = await execute(manager, timeout, noWait, ct);

            if (drift is not null)
            {
                runtime.Output.WriteWarning(drift.WarningMessage);
            }

            runtime.Output.WriteSuccess(noWait ? triggeredMessage : completedMessage);
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildStopCommand(SheathRuntime runtime)
    {
        var noWaitOption = CreateNoWaitOption();
        Option<int> timeoutOption = CreateTimeoutOption();
        var forceOption = new Option<bool>("--force")
        {
            Description = "Forcefully terminate the service with SIGKILL if needed"
        };

        var command = new Command("stop", "Stop the running sheath service")
        {
            noWaitOption,
            timeoutOption,
            forceOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            bool noWait = parseResult.GetValue(noWaitOption);
            TimeSpan timeout = TimeSpan.FromSeconds(parseResult.GetValue(timeoutOption));
            bool force = parseResult.GetValue(forceOption);

            ServiceManager manager = runtime.CreateServiceManager();
            await manager.StopAsync(timeout, noWait, force, ct);

            runtime.Output.WriteSuccess(
                noWait
                    ? "Triggered stop for system service."
                    : "Stopped system service."
            );
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildStatusCommand(SheathRuntime runtime)
    {
        var verboseOption = new Option<bool>("--verbose")
        {
            Description = "Display detailed service, core, and configuration tree"
        };

        var command = new Command("status", "Show sheath service status and bound configuration")
        {
            verboseOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            bool verbose = parseResult.GetValue(verboseOption);

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceStatusResult result = await manager.GetStatusAsync(ct);
            string pidText = result.Status.MainPid?.ToString(CultureInfo.InvariantCulture) ?? "-";
            string? restartsText = result.Status.RestartCount?.ToString(CultureInfo.InvariantCulture);
            string sinceText = string.IsNullOrWhiteSpace(result.Status.ActiveEnterTimestamp)
                ? "-"
                : result.Status.ActiveEnterTimestamp;
            string coreText = result.Manifest.CoreVersion ?? "external";
            if (result.Drift is not null)
            {
                coreText += " (drift detected)";
            }

            if (verbose)
            {
                var driftChildren = result.Drift is null
                    ? Array.Empty<CliTreeNode>()
                    : new[]
                    {
                        new CliTreeNode("ActiveSHA256", result.Drift.ActiveCoreSha256),
                        new CliTreeNode("ActiveVersion", result.Drift.ActiveCoreVersion ?? "external"),
                    };

                var coreChildren = new List<CliTreeNode>
                {
                    new("Version", result.Manifest.CoreVersion ?? "external"),
                    new("Binary", result.Manifest.CoreBinaryPath),
                    new("SHA-256", result.Manifest.CoreSha256),
                };
                if (driftChildren.Length > 0)
                {
                    coreChildren.Add(new CliTreeNode("Drift", "detected", driftChildren));
                }

                var runtimeChildren = new List<CliTreeNode>
                {
                    new("LoadState", result.Status.LoadState),
                    new("ActiveState", result.Status.ActiveState),
                    new("SubState", result.Status.SubState),
                    new("UnitFileState", result.Status.UnitFileState),
                    new("PID", pidText),
                };
                if (restartsText is not null)
                {
                    runtimeChildren.Add(new CliTreeNode("Restarts", restartsText));
                }

                runtimeChildren.Add(new CliTreeNode("ActiveSince", sinceText));

                var root = new CliTreeNode(
                    "sheath.service (system)",
                    Children:
                    [
                        new CliTreeNode("Runtime", Children: runtimeChildren),
                        new CliTreeNode("Core", Children: coreChildren),
                        new CliTreeNode(
                            "Config",
                            Children:
                            [
                                new CliTreeNode("Path", result.Manifest.ConfigPath),
                                new CliTreeNode("Type", result.Manifest.IsConfigDirectory ? "directory" : "file"),
                                new CliTreeNode("StateDir", result.Manifest.WorkingDirectory),
                                new CliTreeNode(
                                    "InstalledAt",
                                    result.Manifest.InstalledAtUtc.ToString("O", CultureInfo.InvariantCulture)
                                ),
                            ]
                        ),
                    ]
                );

                runtime.Output.WriteTree(root);
            }
            else
            {
                var rows = new List<(string Key, string Value)>
                {
                    ("State", $"{result.Status.ActiveState} ({result.Status.SubState})"),
                    ("Enabled", result.Status.UnitFileState),
                    ("PID", pidText),
                };
                if (restartsText is not null)
                {
                    rows.Add(("Restarts", restartsText));
                }

                rows.Add(("Since", sinceText));
                rows.Add(("Core", coreText));
                rows.Add(("Config", result.Manifest.ConfigPath));

                runtime.Output.WriteKeyValuePanel("Service Status (system)", rows);
            }

            if (result.Status.RestartCount is int restartCount && restartCount > 0)
            {
                runtime.Output.WriteWarning(
                    $"Service has restarted {restartCount} time(s); run 'sheath service logs' to inspect crash details."
                );
            }

            if (result.Drift is not null)
            {
                runtime.Output.WriteWarning(result.Drift.WarningMessage);
            }

            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildLogsCommand(SheathRuntime runtime)
    {
        var followOption = new Option<bool>("-f", "--follow")
        {
            Description = "Follow log output continuously"
        };
        var linesOption = new Option<int>("-n", "--lines")
        {
            Description = "Number of recent log lines to show",
            DefaultValueFactory = static _ => DefaultLogLines
        };
        linesOption.Validators.Add(result =>
        {
            if (result.GetValue(linesOption) <= 0)
            {
                result.AddError("Line count must be greater than 0.");
            }
        });

        var command = new Command("logs", "Show or follow sheath service logs")
        {
            followOption,
            linesOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            bool follow = parseResult.GetValue(followOption);
            int lines = parseResult.GetValue(linesOption);

            ServiceManager manager = runtime.CreateServiceManager();
            return await manager.StreamLogsAsync(follow, lines, ct);
        });

        return command;
    }

    private static Option<bool> CreateNoWaitOption() =>
        new("--no-wait")
        {
            Description = "Do not wait for service state transition to complete"
        };

    private static Option<int> CreateTimeoutOption()
    {
        var option = new Option<int>("--timeout")
        {
            Description = "Timeout in seconds to wait for service state transition",
            DefaultValueFactory = static _ => DefaultTimeoutSeconds
        };
        option.Validators.Add(result =>
        {
            if (result.GetValue(option) <= 0)
            {
                result.AddError("Timeout must be greater than 0 seconds.");
            }
        });
        return option;
    }
}
