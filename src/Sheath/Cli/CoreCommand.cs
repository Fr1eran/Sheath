using System.CommandLine;
using System.Globalization;
using Sheath.Core;
using Sheath.Orchestration;
using Spectre.Console;

namespace Sheath.Cli;

internal static class CoreCommand
{
    private const string ApplyNowChoice = "Apply now (activate immediately)";
    private const string DeferChoice = "Defer (stage as pending for next run/re-pin)";

    public static Command Build(SheathRuntime runtime, Option<bool> yesOption)
    {
        var coreCommand = new Command("core", "Manage sing-box core binaries and channels")
        {
            BuildInstallCommand(runtime),
            BuildUpgradeCommand(runtime),
            BuildListCommand(runtime),
            BuildUseCommand(runtime),
            BuildVerifyCommand(runtime),
            BuildDowngradeCommand(runtime),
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
        var stableOption = CreateStableOption("Install from the stable channel");
        var unstableOption = CreateUnstableOption("Install from the unstable (prerelease) channel");
        var mirrorOption = CreateMirrorOption();
        var noMirrorOption = CreateNoMirrorOption();
        var reinstallOption = new Option<bool>("--reinstall")
        {
            Description = "Re-download and re-verify even if the version is already installed"
        };

        var command = new Command("install", "Download, verify, and install a sing-box core")
        {
            versionArg,
            stableOption,
            unstableOption,
            mirrorOption,
            noMirrorOption,
            reinstallOption,
        };

        command.SetAction(async (parseResult, token) =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));
            string? rawVersion = CliParsing.GetOptionalNonEmptyArgument(parseResult, versionArg);
            string? mirror = CliParsing.GetOptionalNonEmptyOption(parseResult, mirrorOption);
            bool noMirror = parseResult.GetValue(noMirrorOption);
            bool reinstall = parseResult.GetValue(reinstallOption);

            CoreManager manager = CreateManager(runtime);

            CoreInstallResult? cachedResult = await manager.TryActivateCachedInstallAsync(
                rawVersion,
                requestedChannel,
                reinstall,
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
                    requestedChannel,
                    mirror,
                    noMirror,
                    reinstall,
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

    private static Command BuildUpgradeCommand(SheathRuntime runtime)
    {
        var stableOption = CreateStableOption("Upgrade the stable channel");
        var unstableOption = CreateUnstableOption("Upgrade the unstable channel");
        var applyOption = new Option<bool>("--apply")
        {
            Description = "Activate the downloaded upgrade immediately"
        };
        var deferOption = new Option<bool>("--defer")
        {
            Description = "Stage the upgrade as pending without switching the active binary"
        };
        var mirrorOption = CreateMirrorOption();
        var noMirrorOption = CreateNoMirrorOption();

        var command = new Command("upgrade", "Upgrade a channel to its latest sing-box release")
        {
            stableOption,
            unstableOption,
            applyOption,
            deferOption,
            mirrorOption,
            noMirrorOption,
        };

        command.SetAction(async (parseResult, token) =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));
            bool apply = parseResult.GetValue(applyOption);
            bool defer = parseResult.GetValue(deferOption);
            if (apply && defer)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "Cannot specify both '--apply' and '--defer'.",
                    "Choose either '--apply' or '--defer'.");
            }

            string? mirror = CliParsing.GetOptionalNonEmptyOption(parseResult, mirrorOption);
            bool noMirror = parseResult.GetValue(noMirrorOption);

            CoreManager manager = CreateManager(runtime);
            using HttpClient httpClient = runtime.GitHubHttpClientFactory();
            var releaseClient = new GitHubReleaseClient(httpClient, runtime.TokenResolver());

            CoreUpgradePlan plan = await runtime.Output.RunStatusAsync(
                "Checking latest release...",
                (_, innerCt) => manager.PrepareUpgradeAsync(
                    releaseClient,
                    requestedChannel,
                    mirror,
                    noMirror,
                    innerCt),
                token);

            string channelName = SheathPaths.GetChannelFolderName(plan.TargetChannel);
            if (plan.IsUpToDate)
            {
                runtime.Output.WriteSuccess(
                    $"Channel '{channelName}' is already up to date ({plan.CurrentVersion}).");
                WarnIfPreferSystemCore(runtime.Output, plan.PreferSystemCore);
                return ExitCodes.Success;
            }

            CoreDownloadedUpgrade? downloaded = null;
            if (!plan.AlreadyCached)
            {
                await runtime.Output.RunProgressAsync(
                    $"Downloading {plan.Asset.AssetName}...",
                    async (progress, innerCt) =>
                    {
                        downloaded = await manager.DownloadUpgradeAsync(
                            releaseClient,
                            plan,
                            new DirectDownloadProgress(progress),
                            innerCt);
                    },
                    token);
            }

            CoreUpgradeApplyMode mode;
            if (defer)
            {
                mode = CoreUpgradeApplyMode.Defer;
            }
            else if (apply || !runtime.Output.CanPrompt)
            {
                mode = CoreUpgradeApplyMode.Apply;
            }
            else
            {
                string choice = await runtime.Output.PromptSelectAsync(
                    $"sing-box {plan.Asset.Version} ({channelName}) is ready. How should it be applied?",
                    [ApplyNowChoice, DeferChoice],
                    "Pass '--apply' or '--defer' in non-interactive mode.",
                    ct: token);
                mode = choice == DeferChoice ? CoreUpgradeApplyMode.Defer : CoreUpgradeApplyMode.Apply;
            }

            CoreUpgradeResult result = await manager.ApplyUpgradeAsync(plan, mode, downloaded, token);
            if (result.ApplyMode == CoreUpgradeApplyMode.Defer)
            {
                runtime.Output.WriteSuccess(
                    $"Staged sing-box {result.Version} as pending for channel '{channelName}'.");
            }
            else
            {
                runtime.Output.WriteSuccess($"Upgraded {channelName} core to {result.Version}.");
            }

            WarnIfPreferSystemCore(runtime.Output, result.PreferSystemCore);
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildListCommand(SheathRuntime runtime)
    {
        var stableOption = CreateStableOption("List only the stable channel");
        var unstableOption = CreateUnstableOption("List only the unstable channel");

        var command = new Command("list", "List installed managed sing-box versions and external core info")
        {
            stableOption,
            unstableOption,
        };

        command.SetAction(async (parseResult, token) =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));

            CoreListResult result = await CreateManager(runtime).ListAsync(requestedChannel, token);

            if (result.Entries.Count > 0)
            {
                var table = new Table();
                table.AddColumn("Channel");
                table.AddColumn("Version");
                table.AddColumn("Status");
                table.AddColumn("Installed");
                table.AddColumn("SHA-256");

                foreach (CoreListEntry entry in result.Entries)
                {
                    var markers = new List<string>(4);
                    if (entry.IsActive)
                    {
                        markers.Add("active");
                    }

                    if (entry.IsCurrent)
                    {
                        markers.Add("current");
                    }

                    if (entry.IsPrevious)
                    {
                        markers.Add("previous");
                    }

                    if (entry.IsPending)
                    {
                        markers.Add("pending");
                    }

                    string status = markers.Count > 0 ? string.Join(", ", markers) : "-";
                    string shaPreview = entry.Sha256.Length > 12 ? entry.Sha256[..12] : entry.Sha256;
                    string installedAt = entry.InstalledAtUtc
                        .ToLocalTime()
                        .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

                    table.AddRow(
                        Markup.Escape(SheathPaths.GetChannelFolderName(entry.Channel)),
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
            runtime.Output.WriteInfo($"Active channel : {SheathPaths.GetChannelFolderName(result.ActiveChannel)}");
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
        var stableOption = CreateStableOption("Switch active channel to stable");
        var unstableOption = CreateUnstableOption("Switch active channel to unstable");
        var previousOption = new Option<bool>("--previous")
        {
            Description = "Switch back to the previous version in the active channel"
        };
        var systemOption = new Option<bool>("--system")
        {
            Description = "Prefer external sing-box binary from PATH or system directories"
        };

        var command = new Command("use", "Switch the active sing-box version, channel, or system preference")
        {
            versionArg,
            stableOption,
            unstableOption,
            previousOption,
            systemOption,
        };

        command.SetAction(async (parseResult, token) =>
        {
            string? rawVersion = CliParsing.GetOptionalNonEmptyArgument(parseResult, versionArg);
            bool stable = parseResult.GetValue(stableOption);
            bool unstable = parseResult.GetValue(unstableOption);
            bool previous = parseResult.GetValue(previousOption);
            bool system = parseResult.GetValue(systemOption);

            int selectorCount =
                (rawVersion is not null ? 1 : 0)
                + (stable ? 1 : 0)
                + (unstable ? 1 : 0)
                + (previous ? 1 : 0)
                + (system ? 1 : 0);

            if (selectorCount > 1)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "Cannot combine '<version>', '--stable', '--unstable', '--previous', or '--system'.",
                    "Specify at most one target for 'sheath core use'.");
            }

            CoreManager manager = CreateManager(runtime);

            if (system)
            {
                CoreUseSystemResult systemResult = await manager.UseSystemCoreAsync(token);
                runtime.Output.WriteSuccess("Switched to system core preference (prefer_system_core = true).");
                if (systemResult.ExternalCore is not null)
                {
                    runtime.Output.WriteInfo(
                        $"External core: {systemResult.ExternalCore.BinaryPath} ({systemResult.ExternalCore.Source})");
                }
                else
                {
                    runtime.Output.WriteWarning("No external sing-box binary was found in PATH or system directories.");
                }

                return ExitCodes.Success;
            }

            if (rawVersion is not null)
            {
                CoreUseResult result = await manager.UseVersionAsync(rawVersion, token);
                string channelName = SheathPaths.GetChannelFolderName(result.Channel);
                runtime.Output.WriteSuccess(
                    $"Switched active core to {result.Version} (channel: {channelName}).");
                return ExitCodes.Success;
            }

            if (stable || unstable)
            {
                CoreChannel targetChannel = stable ? CoreChannel.Stable : CoreChannel.Unstable;
                CoreUseResult result = await manager.UseChannelAsync(targetChannel, token);
                string channelName = SheathPaths.GetChannelFolderName(result.Channel);
                runtime.Output.WriteSuccess(
                    $"Switched active channel to '{channelName}' ({result.Version}).");
                return ExitCodes.Success;
            }

            if (previous)
            {
                CoreUseResult result = await manager.UsePreviousAsync(token);
                string channelName = SheathPaths.GetChannelFolderName(result.Channel);
                runtime.Output.WriteSuccess($"Switched '{channelName}' core back to {result.Version}.");
                return ExitCodes.Success;
            }

            IReadOnlyList<CoreVersionChoice> choices = await manager.GetUseCandidatesAsync(token);
            if (choices.Count == 0)
            {
                throw new CliCommandException(
                    ExitCodes.GeneralError,
                    "No managed sing-box versions are installed.",
                    "Run 'sheath core install' first or pass '--system'.");
            }

            CoreVersionChoice selected = await runtime.Output.PromptSelectAsync(
                "Select a sing-box version to activate:",
                choices,
                "Specify '<version>', '--stable', '--unstable', '--previous', or '--system'.",
                static item => $"{item.Version} ({SheathPaths.GetChannelFolderName(item.Channel)})",
                token);

            CoreUseResult selectedResult = await manager.UseChoiceAsync(selected, token);
            string selectedChannelName = SheathPaths.GetChannelFolderName(selectedResult.Channel);
            runtime.Output.WriteSuccess(
                $"Switched active core to {selectedResult.Version} (channel: {selectedChannelName}).");
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildVerifyCommand(SheathRuntime runtime)
    {
        var versionArg = new Argument<string?>("version")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Installed sing-box version to verify (defaults to active core)"
        };
        var stableOption = CreateStableOption("Verify the stable channel");
        var unstableOption = CreateUnstableOption("Verify the unstable channel");

        var command = new Command("verify", "Verify binary integrity, version (>= 1.14), and build tags")
        {
            versionArg,
            stableOption,
            unstableOption,
        };

        command.SetAction(async (parseResult, token) =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));
            string? rawVersion = CliParsing.GetOptionalNonEmptyArgument(parseResult, versionArg);

            CoreManager manager = CreateManager(runtime);
            CoreVerifyResult result = await runtime.Output.RunStatusAsync(
                "Verifying sing-box core...",
                (_, innerCt) => manager.VerifyAsync(rawVersion, requestedChannel, innerCt),
                token);

            string sourceLabel = result.Source == CoreSource.Managed && result.Channel is { } managedChannel
                ? $"managed ({SheathPaths.GetChannelFolderName(managedChannel)})"
                : result.Source.ToString();

            CoreMetadata metadata = result.Metadata;
            string tagsDisplay = metadata.Tags.Count > 0 ? string.Join(", ", metadata.Tags) : "(none)";
            string supportDisplay = result.IsSupported ? "yes (>= 1.14)" : "NO (< 1.14, unsupported)";

            runtime.Output.WriteKeyValuePanel(
                "sing-box Verification",
                [
                    ("Source", sourceLabel),
                    ("Path", metadata.BinaryPath),
                    ("Version", metadata.Version.Raw),
                    ("Supported", supportDisplay),
                    ("Tags", tagsDisplay),
                    ("SHA-256", metadata.Sha256),
                ]);

            if (!result.IsSupported)
            {
                runtime.Output.WriteError(
                    $"sing-box version '{metadata.Version.Raw}' is below minimum supported version 1.14.0.");
                return ExitCodes.GeneralError;
            }

            runtime.Output.WriteSuccess($"Verified sing-box {metadata.Version.Raw}.");
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildDowngradeCommand(SheathRuntime runtime)
    {
        var stableOption = CreateStableOption("Downgrade the stable channel");
        var unstableOption = CreateUnstableOption("Downgrade the unstable channel");

        var command = new Command("downgrade", "Roll back a channel to its previous installed version")
        {
            stableOption,
            unstableOption,
        };

        command.SetAction(async (parseResult, token) =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));

            CoreDowngradeResult result = await CreateManager(runtime).DowngradeAsync(requestedChannel, token);
            string channelName = SheathPaths.GetChannelFolderName(result.Channel);
            runtime.Output.WriteSuccess($"Downgraded {channelName} core to {result.RestoredVersion}.");
            return ExitCodes.Success;
        });

        return command;
    }

    private static Command BuildCleanupCommand(SheathRuntime runtime, Option<bool> yesOption)
    {
        var stableOption = CreateStableOption("Clean up the stable channel");
        var unstableOption = CreateUnstableOption("Clean up the unstable channel");
        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Preview versions that would be removed without deleting files"
        };

        var command = new Command("cleanup",
            "Remove old cached versions (including previous) while keeping current and pending")
        {
            stableOption,
            unstableOption,
            dryRunOption,
        };

        command.SetAction(async (parseResult, token) =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));
            bool dryRun = parseResult.GetValue(dryRunOption);
            bool assumeYes = parseResult.GetValue(yesOption);

            CoreManager manager = CreateManager(runtime);
            CoreCleanupPlan plan = await manager.PreviewCleanupAsync(requestedChannel, token);
            string channelName = SheathPaths.GetChannelFolderName(plan.Channel);

            if (plan.Candidates.Count == 0)
            {
                runtime.Output.WriteInfo($"No old versions to clean up in channel '{channelName}'.");
                return ExitCodes.Success;
            }

            if (dryRun)
            {
                WriteCleanupPreviewTable(runtime.Output, channelName, plan.Candidates);
                runtime.Output.WriteInfo(
                    $"Dry run: {plan.Candidates.Count} version(s) in '{channelName}' would be removed.");
                return ExitCodes.Success;
            }

            bool confirmed = await runtime.Output.PromptConfirmAsync(
                $"Remove {plan.Candidates.Count} old version(s) from '{channelName}' ({string.Join(", ", plan.Candidates)})?",
                assumeYes,
                "Pass '--yes' ('-y') to confirm cleanup in non-interactive mode.",
                defaultValue: false,
                token);

            if (!confirmed)
            {
                runtime.Output.WriteInfo("Cleanup cancelled.");
                return ExitCodes.Success;
            }

            CoreCleanupResult result = await manager.ExecuteCleanupAsync(plan, token);
            if (result.RemovedVersions.Count < result.PlannedCount)
            {
                runtime.Output.WriteWarning(
                    $"Removed {result.RemovedVersions.Count} of {result.PlannedCount} version(s) from '{channelName}'; some directories may be in use.");
            }
            else
            {
                runtime.Output.WriteSuccess($"Cleaned up {result.RemovedVersions.Count} old version(s) from '{channelName}'.");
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
        string channelName = SheathPaths.GetChannelFolderName(result.Channel);
        bool isTargetChannelActive = result.Channel == result.ActiveChannelAfter;

        if (isTargetChannelActive)
        {
            output.WriteSuccess(result.AlreadyCached
                ? $"sing-box {result.Version} is already installed and verified; activated in channel '{channelName}'."
                : $"Installed and activated sing-box {result.Version} in channel '{channelName}'.");
            output.WriteInfo("Next: run 'sheath core list' or 'sheath core verify' to inspect it.");
        }
        else
        {
            string activeName = SheathPaths.GetChannelFolderName(result.ActiveChannelAfter);
            output.WriteSuccess(result.AlreadyCached
                ? $"sing-box {result.Version} is already installed and verified in channel '{channelName}' (active channel remains '{activeName}')."
                : $"Installed sing-box {result.Version} in channel '{channelName}' (active channel remains '{activeName}').");
            output.WriteInfo($"Next: run 'sheath core use --{channelName}' to switch to it.");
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
        string channelName,
        IReadOnlyList<string> candidates)
    {
        var table = new Table();
        table.AddColumn("Channel");
        table.AddColumn("Version");
        table.AddColumn("Action");

        foreach (string version in candidates)
        {
            table.AddRow(Markup.Escape(channelName), Markup.Escape(version), "remove");
        }

        output.WriteTable(table);
    }

    private static CoreChannel? ResolveChannelOption(bool stable, bool unstable)
    {
        if (stable && unstable)
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                "Cannot specify both '--stable' and '--unstable'.",
                "Specify at most one channel flag.");
        }

        return stable ? CoreChannel.Stable
            : unstable ? CoreChannel.Unstable
            : null;
    }

    private static Option<bool> CreateStableOption(string description) =>
        new("--stable") { Description = description };

    private static Option<bool> CreateUnstableOption(string description) =>
        new("--unstable") { Description = description };

    private static Option<string?> CreateMirrorOption() =>
        new("--mirror") { Description = "Override the GitHub download mirror URL for this command" };

    private static Option<bool> CreateNoMirrorOption() =>
        new("--no-mirror") { Description = "Bypass configured mirror and download directly from github.com" };

    private sealed class DirectDownloadProgress(IProgress<(long Completed, long? Total)> inner)
        : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => inner.Report((value.BytesRead, value.TotalBytes));
    }
}
