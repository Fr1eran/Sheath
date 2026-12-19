using System.CommandLine;
using System.Globalization;
using Sheath.Core;
using Sheath.Orchestration;
using Spectre.Console;

namespace Sheath.Cli;

internal static class CoreCommand
{
    public static Command Build(SheathRuntime runtime, Option<bool> yesOption)
    {
        var coreCommand = new Command("core", "Manage sing-box core binaries")
        {
            BuildInstallCommand(runtime),
            BuildListCommand(runtime),
            BuildUseCommand(runtime),
            BuildCleanupCommand(runtime, yesOption),
        };

        return coreCommand;
    }

    private static Command BuildInstallCommand(SheathRuntime runtime)
    {
        var versionArg = CreateOptionalNonEmptyArgument(
            "version",
            "Specific sing-box version to install (defaults to latest)");
        var preOption = new Option<bool>("--pre")
        {
            Description = "Allow installing the latest prerelease instead of stable"
        };
        var mirrorOption = new Option<string?>("--mirror")
        {
            Description = "Override the GitHub download mirror URL for this command"
        };
        mirrorOption.Validators.Add(result =>
        {
            if (result.Tokens.Count > 0 && string.IsNullOrWhiteSpace(result.Tokens[0].Value))
            {
                result.AddError($"Option '{mirrorOption.Name}' cannot be empty.");
            }
        });
        var noMirrorOption = new Option<bool>("--no-mirror")
        {
            Description = "Bypass configured mirror and download directly from github.com"
        };

        var command = new Command("install", "Download, verify, and install a sing-box core")
        {
            versionArg,
            preOption,
            mirrorOption,
            noMirrorOption,
        };

        command.Validators.Add(result =>
        {
            if (result.GetValue(noMirrorOption) && result.GetResult(mirrorOption) is not null)
            {
                result.AddError("Cannot specify both '--mirror' and '--no-mirror'.");
            }
        });

        command.SetAction(async (parseResult, token) =>
        {
            runtime.ProcessPlatform.EnsureNotSudoInvocation();

            bool prerelease = parseResult.GetValue(preOption);
            string? rawVersion = parseResult.GetValue(versionArg)?.Trim();
            string? mirror = parseResult.GetValue(mirrorOption)?.Trim();
            bool noMirror = parseResult.GetValue(noMirrorOption);

            CoreManager manager = runtime.CreateCoreManager();

            CoreInstallResult? cachedResult = await manager.TryActivateCachedInstallAsync(
                rawVersion,
                token);
            if (cachedResult is not null)
            {
                ReportInstallActivation(runtime.Output, cachedResult);
                return ExitCodes.Success;
            }

            HttpClient? ownedHttpClient = runtime.GitHubHttpClientFactory?.Invoke();
            try
            {
                var releaseClient = new GitHubReleaseClient(
                    ownedHttpClient ?? GitHubReleaseClient.SharedHttpClient,
                    runtime.TokenResolver());

                string statusMessage = rawVersion is not null
                    ? $"Fetching release {CoreManager.NormalizeVersion(rawVersion)}..."
                    : "Fetching latest release...";

                CoreInstallPlan plan = await runtime.Output.RunStatusAsync(
                    statusMessage,
                    (_, innerCt) => manager.ResolveInstallReleaseAsync(
                        releaseClient,
                        rawVersion,
                        prerelease,
                        mirror,
                        noMirror,
                        innerCt),
                    token);

                CoreInstallResult result;
                if (plan.AlreadyCached)
                {
                    result = await manager.ExecuteInstallAsync(releaseClient, plan, progress: null, token);
                }
                else
                {
                    result = null!;
                    await runtime.Output.RunProgressAsync(
                        $"Downloading {plan.Asset.AssetName}...",
                        async (progress, innerCt) =>
                        {
                            result = await manager.ExecuteInstallAsync(
                                releaseClient,
                                plan,
                                progress,
                                innerCt);
                        },
                        token);
                }

                ReportInstallActivation(runtime.Output, result);
                return ExitCodes.Success;
            }
            finally
            {
                ownedHttpClient?.Dispose();
            }
        });

        return command;
    }

    private static Command BuildListCommand(SheathRuntime runtime)
    {
        var command = new Command("list", "List installed managed sing-box versions and external core info");

        command.SetAction(async (_, token) =>
        {
            runtime.ProcessPlatform.EnsureNotSudoInvocation();

            CoreListResult result = await runtime.CreateCoreManager().ListAsync(token);

            if (result.Entries.Count > 0)
            {
                var table = new Table();
                table.AddColumn("Version");
                table.AddColumn("Status");
                table.AddColumn("Installed");
                table.AddColumn("SHA-256");

                foreach (CoreListEntry entry in result.Entries)
                {
                    var markers = new List<string>(2);
                    if (entry.IsCurrent)
                    {
                        markers.Add("current");
                    }

                    if (entry.IsPrevious)
                    {
                        markers.Add("previous");
                    }

                    string status = markers.Count > 0 ? string.Join(", ", markers) : "-";
                    string shaPreview = entry.Sha256.Length > 12 ? entry.Sha256[..12] : entry.Sha256;
                    string installedAt = entry.InstalledAtUtc
                        .ToLocalTime()
                        .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

                    table.AddRow(
                        Markup.Escape(entry.Version),
                        Markup.Escape(status),
                        Markup.Escape(installedAt),
                        Markup.Escape(shaPreview));
                }

                runtime.Output.WriteTable(table);
            }
            else
            {
                runtime.Output.WriteInfo("No managed sing-box versions installed.");
            }

            string modeDisplay = result.PreferSystemCore
                ? "system (PATH preferred)"
                : "managed";
            runtime.Output.WriteInfo($"Core mode      : {modeDisplay}");
            runtime.Output.WriteInfo(result.ExternalCore is not null
                ? $"External core  : {result.ExternalCore.BinaryPath} ({result.ExternalCore.Source})"
                : "External core  : not found");

            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildUseCommand(SheathRuntime runtime)
    {
        var versionArg = CreateOptionalNonEmptyArgument(
            "version",
            "Installed sing-box version to activate");
        var previousOption = new Option<bool>("--previous")
        {
            Description = "Switch back to the previous installed version"
        };
        var systemOption = new Option<bool>("--system")
        {
            Description = "Prefer external sing-box binary from PATH or system directories"
        };

        var command = new Command("use", "Switch the active sing-box version or system preference")
        {
            versionArg,
            previousOption,
            systemOption,
        };

        command.Validators.Add(result =>
        {
            bool hasVersion = result.GetResult(versionArg) is { Tokens.Count: > 0 };
            bool previous = result.GetValue(previousOption);
            bool system = result.GetValue(systemOption);

            int selectorCount =
                (hasVersion ? 1 : 0)
                + (previous ? 1 : 0)
                + (system ? 1 : 0);

            if (selectorCount == 0)
            {
                result.AddError(
                    "Missing target for 'sheath core use'. Specify '<version>', '--previous', or '--system'.");
            }
            else if (selectorCount > 1)
            {
                result.AddError(
                    "Cannot combine '<version>', '--previous', or '--system'. Specify exactly one target for 'sheath core use'.");
            }
        });

        command.SetAction(async (parseResult, token) =>
        {
            runtime.ProcessPlatform.EnsureNotSudoInvocation();

            string? rawVersion = parseResult.GetValue(versionArg)?.Trim();
            bool previous = parseResult.GetValue(previousOption);
            bool system = parseResult.GetValue(systemOption);

            CoreManager manager = runtime.CreateCoreManager();
            CoreUseResult result = await manager.UseAsync(rawVersion, previous, system, token);

            if (system)
            {
                runtime.Output.WriteSuccess("Switched to system core preference (prefer_system_core = true).");
                if (result.ExternalCore is not null)
                {
                    runtime.Output.WriteInfo(
                        $"External core: {result.ExternalCore.BinaryPath} ({result.ExternalCore.Source})");
                }
                else
                {
                    runtime.Output.WriteWarning("No external sing-box binary was found in PATH or system directories.");
                }

                return ExitCodes.Success;
            }

            runtime.Output.WriteSuccess(previous
                ? $"Switched core back to {result.Version}."
                : $"Switched active core to {result.Version}.");
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildCleanupCommand(SheathRuntime runtime, Option<bool> yesOption)
    {
        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Preview versions that would be removed without deleting files"
        };

        var command = new Command("cleanup",
            "Remove old cached versions (including previous) while keeping current")
        {
            dryRunOption,
        };

        command.SetAction(async (parseResult, token) =>
        {
            runtime.ProcessPlatform.EnsureNotSudoInvocation();

            bool dryRun = parseResult.GetValue(dryRunOption);
            bool assumeYes = parseResult.GetValue(yesOption);

            CoreManager manager = runtime.CreateCoreManager();
            CoreCleanupResult preview = await manager.CleanupAsync(dryRun: true, token);

            if (preview.PlannedVersions.Count == 0)
            {
                runtime.Output.WriteInfo("No old versions to clean up.");
                return ExitCodes.Success;
            }

            if (dryRun)
            {
                WriteCleanupPreviewTable(runtime.Output, preview.PlannedVersions);
                runtime.Output.WriteInfo(
                    $"Dry run: {preview.PlannedVersions.Count} version(s) would be removed.");
                return ExitCodes.Success;
            }

            bool confirmed = await runtime.Output.PromptConfirmAsync(
                $"Remove {preview.PlannedVersions.Count} old version(s) ({string.Join(", ", preview.PlannedVersions)})?",
                assumeYes,
                "Pass '--yes' ('-y') to confirm cleanup in non-interactive mode.",
                defaultValue: false,
                token);

            if (!confirmed)
            {
                runtime.Output.WriteInfo("Cleanup cancelled.");
                return ExitCodes.Success;
            }

            CoreCleanupResult result = await manager.CleanupAsync(dryRun: false, token);
            if (result.SkippedVersions.Count > 0)
            {
                runtime.Output.WriteWarning(
                    $"Removed {result.RemovedVersions.Count} of {result.PlannedVersions.Count} version(s); skipped locked version(s): {string.Join(", ", result.SkippedVersions)}.");
            }
            else
            {
                runtime.Output.WriteSuccess($"Cleaned up {result.RemovedVersions.Count} old version(s).");
            }

            return ExitCodes.Success;
        });

        return command;
    }

    private static Argument<string?> CreateOptionalNonEmptyArgument(string name, string description)
    {
        var argument = new Argument<string?>(name)
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = description
        };
        argument.Validators.Add(result =>
        {
            if (result.Tokens.Count > 0 && string.IsNullOrWhiteSpace(result.Tokens[0].Value))
            {
                result.AddError($"Argument '{argument.Name}' cannot be empty.");
            }
        });
        return argument;
    }

    private static void ReportInstallActivation(CliOutput output, CoreInstallResult result)
    {
        output.WriteSuccess(result.AlreadyCached
            ? $"sing-box {result.Version} is already installed and verified; activated."
            : $"Installed and activated sing-box {result.Version}.");
        output.WriteInfo("Next: run 'sheath core list' to inspect installed versions.");

        if (result.SkippedPruneVersions.Count > 0)
        {
            output.WriteWarning(
                $"Skipped pruning locked version(s): {string.Join(", ", result.SkippedPruneVersions)}.");
        }

        WarnIfPreferSystemCore(output, result.PreferSystemCore);
    }

    private static void WarnIfPreferSystemCore(CliOutput output, bool preferSystemCore)
    {
        if (preferSystemCore)
        {
            output.WriteWarning(
                "System core preference ('prefer_system_core') is active; run 'sheath core use <version>' to use the managed core.");
        }
    }

    private static void WriteCleanupPreviewTable(
        CliOutput output,
        IReadOnlyList<string> candidates)
    {
        var table = new Table();
        table.AddColumn("Version");
        table.AddColumn("Action");

        foreach (string version in candidates)
        {
            table.AddRow(Markup.Escape(version), "remove");
        }

        output.WriteTable(table);
    }
}
