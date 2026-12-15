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
        var versionArg = new Argument<string?>("version")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Specific sing-box version to install (defaults to latest)"
        };
        var preOption = new Option<bool>("--pre")
        {
            Description = "Allow installing the latest prerelease instead of stable"
        };
        var mirrorOption = new Option<string?>("--mirror")
        {
            Description = "Override the GitHub download mirror URL for this command"
        };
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

        command.SetAction(async (parseResult, token) =>
        {
            runtime.ProcessPlatform.EnsureNotSudoInvocation();

            bool prerelease = parseResult.GetValue(preOption);
            string? rawVersion = CliParsing.GetOptionalNonEmptyArgument(parseResult, versionArg);
            string? mirror = CliParsing.GetOptionalNonEmptyOption(parseResult, mirrorOption);
            bool noMirror = parseResult.GetValue(noMirrorOption);

            CoreManager manager = CreateManager(runtime);

            CoreInstallResult? cachedResult = await manager.TryActivateCachedInstallAsync(
                rawVersion,
                token);
            if (cachedResult is not null)
            {
                ReportInstallActivation(runtime.Output, cachedResult);
                return ExitCodes.Success;
            }

            using HttpClient httpClient = runtime.GitHubHttpClientFactory();
            var releaseClient = new GitHubReleaseClient(httpClient, runtime.TokenResolver());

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
                            new DirectDownloadProgress(progress),
                            innerCt);
                    },
                    token);
            }

            ReportInstallActivation(runtime.Output, result);
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildListCommand(SheathRuntime runtime)
    {
        var command = new Command("list", "List installed managed sing-box versions and external core info");

        command.SetAction(async (_, token) =>
        {
            runtime.ProcessPlatform.EnsureNotSudoInvocation();

            CoreListResult result = await CreateManager(runtime).ListAsync(token);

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
        var versionArg = new Argument<string?>("version")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Installed sing-box version to activate"
        };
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

        command.SetAction(async (parseResult, token) =>
        {
            runtime.ProcessPlatform.EnsureNotSudoInvocation();

            string? rawVersion = CliParsing.GetOptionalNonEmptyArgument(parseResult, versionArg);
            bool previous = parseResult.GetValue(previousOption);
            bool system = parseResult.GetValue(systemOption);

            int selectorCount =
                (rawVersion is not null ? 1 : 0)
                + (previous ? 1 : 0)
                + (system ? 1 : 0);

            if (selectorCount == 0)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "Missing target for 'sheath core use'.",
                    "Specify '<version>', '--previous', or '--system'.");
            }

            if (selectorCount > 1)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "Cannot combine '<version>', '--previous', or '--system'.",
                    "Specify exactly one target for 'sheath core use'.");
            }

            CoreManager manager = CreateManager(runtime);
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

            CoreManager manager = CreateManager(runtime);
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

    private static CoreManager CreateManager(SheathRuntime runtime) =>
        new(
            runtime.Paths,
            runtime.CoreStore,
            runtime.SettingsStore,
            new CoreInspector(runtime.ProcessRunner),
            runtime.CoreLocator);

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

    private sealed class DirectDownloadProgress(IProgress<(long Completed, long? Total)> inner)
        : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => inner.Report((value.BytesRead, value.TotalBytes));
    }
}
