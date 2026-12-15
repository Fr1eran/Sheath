using System.CommandLine;
using System.Globalization;
using Sheath.Core;
using Sheath.Orchestration;

namespace Sheath.Cli;

internal static class ServiceCommand
{
    private const int DefaultTimeoutSeconds = 30;
    private const int DefaultLogLines = 50;

    public static Command Build(SheathRuntime runtime, Option<bool> yesOption)
    {
        var serviceCommand = new Command("service", "Manage sheath sing-box system or user service")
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
        Option<string?> scopeOption = CreateScopeOption();
        var noEnableOption = new Option<bool>("--no-enable")
        {
            Description = "Do not enable automatic startup at boot/login"
        };

        var command = new Command("install", "Install or update the sheath service unit")
        {
            configFileOption,
            configDirOption,
            workingDirOption,
            scopeOption,
            noEnableOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            string? configFile = CliParsing.GetOptionalNonEmptyOption(parseResult, configFileOption);
            string? configDir = CliParsing.GetOptionalNonEmptyOption(parseResult, configDirOption);
            string? workingDir = CliParsing.GetOptionalNonEmptyOption(parseResult, workingDirOption);
            ServiceScope? scope = ParseScope(CliParsing.GetOptionalNonEmptyOption(parseResult, scopeOption));
            bool noEnable = parseResult.GetValue(noEnableOption);

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceInstallResult result = await manager.InstallAsync(
                new ServiceInstallCommandRequest(
                    ConfigFilePath: configFile,
                    ConfigDirectoryPath: configDir,
                    WorkingDirectory: workingDir,
                    Scope: scope,
                    NoEnable: noEnable
                ),
                ct
            );

            string scopeName = ServiceManager.FormatScope(result.Scope);
            runtime.Output.WriteSuccess($"Installed {scopeName} service ({result.Outcome.UnitFilePath}).");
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
        Option<string?> scopeOption = CreateScopeOption();
        var command = new Command("remove", "Stop and remove the installed sheath service")
        {
            scopeOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            ServiceScope? scope = ParseScope(CliParsing.GetOptionalNonEmptyOption(parseResult, scopeOption));
            bool assumeYes = parseResult.GetValue(yesOption);

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceScope targetScope = manager.ResolveExistingScope(scope);
            string scopeName = ServiceManager.FormatScope(targetScope);

            bool confirmed = await runtime.Output.PromptConfirmAsync(
                $"Remove {scopeName} service?",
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

            await manager.RemoveAsync(targetScope, ct);
            runtime.Output.WriteSuccess($"Removed {scopeName} service.");
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildStartCommand(SheathRuntime runtime)
    {
        Option<string?> scopeOption = CreateScopeOption();
        var noWaitOption = CreateNoWaitOption();
        Option<int> timeoutOption = CreateTimeoutOption();

        var command = new Command("start", "Validate bound config and start the sheath service")
        {
            scopeOption,
            noWaitOption,
            timeoutOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            ServiceScope? scope = ParseScope(CliParsing.GetOptionalNonEmptyOption(parseResult, scopeOption));
            bool noWait = parseResult.GetValue(noWaitOption);
            TimeSpan timeout = ParseTimeout(parseResult.GetValue(timeoutOption));

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceControlResult result = await manager.StartAsync(scope, timeout, noWait, ct);

            if (result.Drift is not null)
            {
                runtime.Output.WriteWarning(result.Drift.WarningMessage);
            }

            string scopeName = ServiceManager.FormatScope(result.Scope);
            runtime.Output.WriteSuccess(
                noWait
                    ? $"Triggered start for {scopeName} service."
                    : $"Started {scopeName} service."
            );
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildStopCommand(SheathRuntime runtime)
    {
        Option<string?> scopeOption = CreateScopeOption();
        var noWaitOption = CreateNoWaitOption();
        Option<int> timeoutOption = CreateTimeoutOption();
        var forceOption = new Option<bool>("--force")
        {
            Description = "Forcefully terminate the service with SIGKILL if needed"
        };

        var command = new Command("stop", "Stop the running sheath service")
        {
            scopeOption,
            noWaitOption,
            timeoutOption,
            forceOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            ServiceScope? scope = ParseScope(CliParsing.GetOptionalNonEmptyOption(parseResult, scopeOption));
            bool noWait = parseResult.GetValue(noWaitOption);
            TimeSpan timeout = ParseTimeout(parseResult.GetValue(timeoutOption));
            bool force = parseResult.GetValue(forceOption);

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceControlResult result = await manager.StopAsync(scope, timeout, noWait, force, ct);

            string scopeName = ServiceManager.FormatScope(result.Scope);
            runtime.Output.WriteSuccess(
                noWait
                    ? $"Triggered stop for {scopeName} service."
                    : $"Stopped {scopeName} service."
            );
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildRestartCommand(SheathRuntime runtime)
    {
        Option<string?> scopeOption = CreateScopeOption();
        var noWaitOption = CreateNoWaitOption();
        Option<int> timeoutOption = CreateTimeoutOption();

        var command = new Command("restart", "Validate bound config and restart the sheath service")
        {
            scopeOption,
            noWaitOption,
            timeoutOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            ServiceScope? scope = ParseScope(CliParsing.GetOptionalNonEmptyOption(parseResult, scopeOption));
            bool noWait = parseResult.GetValue(noWaitOption);
            TimeSpan timeout = ParseTimeout(parseResult.GetValue(timeoutOption));

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceControlResult result = await manager.RestartAsync(scope, timeout, noWait, ct);

            if (result.Drift is not null)
            {
                runtime.Output.WriteWarning(result.Drift.WarningMessage);
            }

            string scopeName = ServiceManager.FormatScope(result.Scope);
            runtime.Output.WriteSuccess(
                noWait
                    ? $"Triggered restart for {scopeName} service."
                    : $"Restarted {scopeName} service."
            );
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildStatusCommand(SheathRuntime runtime)
    {
        Option<string?> scopeOption = CreateScopeOption();
        var verboseOption = new Option<bool>("--verbose")
        {
            Description = "Display detailed service, core, and configuration tree"
        };

        var command = new Command("status", "Show sheath service status and bound configuration")
        {
            scopeOption,
            verboseOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            ServiceScope? scope = ParseScope(CliParsing.GetOptionalNonEmptyOption(parseResult, scopeOption));
            bool verbose = parseResult.GetValue(verboseOption);

            ServiceManager manager = runtime.CreateServiceManager();
            ServiceStatusResult result = await manager.GetStatusAsync(scope, ct);
            string scopeName = ServiceManager.FormatScope(result.Scope);
            string pidText = result.Status.MainPid?.ToString(CultureInfo.InvariantCulture) ?? "-";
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
                    $"sheath.service ({scopeName})",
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
                    ("Scope", scopeName),
                    ("State", $"{result.Status.ActiveState} ({result.Status.SubState})"),
                    ("Enabled", result.Status.UnitFileState),
                    ("PID", pidText),
                    ("Since", sinceText),
                    ("Core", coreText),
                    ("Config", result.Manifest.ConfigPath),
                ];

                runtime.Output.WriteKeyValuePanel($"Service Status ({scopeName})", rows);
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
        Option<string?> scopeOption = CreateScopeOption();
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
            scopeOption,
            followOption,
            linesOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            ServiceScope? scope = ParseScope(CliParsing.GetOptionalNonEmptyOption(parseResult, scopeOption));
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
            return await manager.StreamLogsAsync(scope, follow, lines, ct);
        });

        return command;
    }

    private static Option<string?> CreateScopeOption() =>
        new("--scope")
        {
            Description = "Service scope: system or user"
        };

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

    private static ServiceScope? ParseScope(string? rawScope)
    {
        if (rawScope is null)
        {
            return null;
        }

        if (rawScope.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            return ServiceScope.System;
        }

        if (rawScope.Equals("user", StringComparison.OrdinalIgnoreCase))
        {
            return ServiceScope.User;
        }

        throw new CliCommandException(
            ExitCodes.InvalidArguments,
            $"Invalid service scope '{rawScope}'.",
            "Specify '--scope system' or '--scope user'."
        );
    }

    private static TimeSpan ParseTimeout(int seconds)
    {
        if (seconds <= 0)
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                "Timeout must be greater than 0 seconds."
            );
        }

        return TimeSpan.FromSeconds(seconds);
    }
}
