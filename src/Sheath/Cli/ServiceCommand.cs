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
            BuildStartCommand(runtime),
            BuildStopCommand(runtime),
            BuildRestartCommand(runtime),
            BuildStatusCommand(runtime),
            BuildLogsCommand(runtime),
        };

        return serviceCommand;
    }

    private static Command BuildInstallCommand(SheathRuntime runtime)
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

        command.SetAction(async (parseResult, ct) =>
        {
            string? configFile = CliParsing.GetOptionalNonEmptyOption(parseResult, configFileOption);
            string? configDir = CliParsing.GetOptionalNonEmptyOption(parseResult, configDirOption);
            string? workingDir = CliParsing.GetOptionalNonEmptyOption(parseResult, workingDirOption);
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

    private static Command BuildStartCommand(SheathRuntime runtime)
    {
        var noWaitOption = CreateNoWaitOption();
        Option<int> timeoutOption = CreateTimeoutOption();

        var command = new Command("start", "Validate bound config and start the sheath service")
        {
            noWaitOption,
            timeoutOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            bool noWait = parseResult.GetValue(noWaitOption);
            TimeSpan timeout = ParseTimeout(parseResult.GetValue(timeoutOption));

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceControlResult result = await manager.StartAsync(timeout, noWait, ct);

            if (result.Drift is not null)
            {
                runtime.Output.WriteWarning(result.Drift.WarningMessage);
            }

            runtime.Output.WriteSuccess(
                noWait
                    ? "Triggered start for system service."
                    : "Started system service."
            );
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
            TimeSpan timeout = ParseTimeout(parseResult.GetValue(timeoutOption));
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

    private static Command BuildRestartCommand(SheathRuntime runtime)
    {
        var noWaitOption = CreateNoWaitOption();
        Option<int> timeoutOption = CreateTimeoutOption();

        var command = new Command("restart", "Validate bound config and restart the sheath service")
        {
            noWaitOption,
            timeoutOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            bool noWait = parseResult.GetValue(noWaitOption);
            TimeSpan timeout = ParseTimeout(parseResult.GetValue(timeoutOption));

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceControlResult result = await manager.RestartAsync(timeout, noWait, ct);

            if (result.Drift is not null)
            {
                runtime.Output.WriteWarning(result.Drift.WarningMessage);
            }

            runtime.Output.WriteSuccess(
                noWait
                    ? "Triggered restart for system service."
                    : "Restarted system service."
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
            string restartsText = result.Status.RestartCount.ToString(CultureInfo.InvariantCulture);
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

                var root = new CliTreeNode(
                    "sheath.service (system)",
                    Children:
                    [
                        new CliTreeNode(
                            "Runtime",
                            Children:
                            [
                                new CliTreeNode("LoadState", result.Status.LoadState),
                                new CliTreeNode("ActiveState", result.Status.ActiveState),
                                new CliTreeNode("SubState", result.Status.SubState),
                                new CliTreeNode("UnitFileState", result.Status.UnitFileState),
                                new CliTreeNode("PID", pidText),
                                new CliTreeNode("Restarts", restartsText),
                                new CliTreeNode("ActiveSince", sinceText),
                            ]
                        ),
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
                IReadOnlyList<(string Key, string Value)> rows =
                [
                    ("State", $"{result.Status.ActiveState} ({result.Status.SubState})"),
                    ("Enabled", result.Status.UnitFileState),
                    ("PID", pidText),
                    ("Restarts", restartsText),
                    ("Since", sinceText),
                    ("Core", coreText),
                    ("Config", result.Manifest.ConfigPath),
                ];

                runtime.Output.WriteKeyValuePanel("Service Status (system)", rows);
            }

            if (result.Status.RestartCount > 0)
            {
                runtime.Output.WriteWarning(
                    $"Service has restarted {result.Status.RestartCount} time(s); run 'sheath service logs' to inspect crash details."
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

        var command = new Command("logs", "Show or follow sheath service logs")
        {
            followOption,
            linesOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            bool follow = parseResult.GetValue(followOption);
            int lines = parseResult.GetValue(linesOption);
            if (lines <= 0)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "Line count must be greater than 0."
                );
            }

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

    private static Option<int> CreateTimeoutOption() =>
        new("--timeout")
        {
            Description = "Timeout in seconds to wait for service state transition",
            DefaultValueFactory = static _ => DefaultTimeoutSeconds
        };

    private static TimeSpan ParseTimeout(int timeoutSeconds)
    {
        if (timeoutSeconds <= 0)
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                "Timeout must be greater than 0 seconds."
            );
        }

        return TimeSpan.FromSeconds(timeoutSeconds);
    }
}
