using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Sheath.Core;
using Spectre.Console;

namespace Sheath.Cli;

internal static class CoreCommand
{
    private const string ApplyNowChoice = "Apply now (activate immediately)";
    private const string DeferChoice = "Defer (stage as pending for next run/re-pin)";

    public static Command Build(
        SheathPaths paths,
        CliOutput output,
        Option<bool> yesOption,
        Func<HttpClient>? httpClientFactory = null,
        Func<string?>? tokenResolver = null,
        IProcessRunner? processRunner = null)
    {
        Func<HttpClient> resolvedHttpFactory = httpClientFactory ?? GitHubReleaseClient.CreateHttpClient;
        Func<string?> resolvedTokenResolver = tokenResolver ?? (() => GitHubReleaseClient.ResolveGitHubToken());
        IProcessRunner resolvedProcessRunner = processRunner ?? new ProcessRunner();

        var coreCommand = new Command("core", "Manage sing-box core binaries and channels")
        {
            BuildInstallCommand(paths, output, resolvedHttpFactory, resolvedTokenResolver, resolvedProcessRunner),
            BuildUpgradeCommand(paths, output, resolvedHttpFactory, resolvedTokenResolver, resolvedProcessRunner),
            BuildListCommand(paths, output),
            BuildUseCommand(paths, output),
            BuildVerifyCommand(paths, output, resolvedProcessRunner),
            BuildDowngradeCommand(paths, output),
            BuildCleanupCommand(paths, output, yesOption),
        };

        return coreCommand;
    }

    private static Command BuildInstallCommand(
        SheathPaths paths,
        CliOutput output,
        Func<HttpClient> httpClientFactory,
        Func<string?> tokenResolver,
        IProcessRunner processRunner)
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

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));
            string? rawVersion = GetOptionalNonEmptyArgument(parseResult, versionArg);
            string? normalizedVersion = rawVersion is not null ? NormalizeVersion(rawVersion) : null;
            string? mirror = parseResult.GetValue(mirrorOption);
            bool noMirror = parseResult.GetValue(noMirrorOption);
            bool reinstall = parseResult.GetValue(reinstallOption);

            var settingsStore = new SettingsStore(paths);
            SheathSettingsDto settings = await settingsStore.LoadAsync(token);
            bool preferSystemCore = SettingsStore.GetPreferSystemCore(settings);
            string? effectiveMirror = SettingsStore.ResolveEffectiveMirrorUrl(mirror, noMirror, settings);

            var coreStore = new CoreStore(paths);
            CoreManifestDto manifest = await coreStore.LoadManifestAsync(token);
            bool isFreshEnvironment =
                manifest.Stable.Versions.Count == 0
                && manifest.Unstable.Versions.Count == 0;

            if (normalizedVersion is not null)
            {
                if (!reinstall && TryFindCachedChannel(manifest, normalizedVersion, requestedChannel,
                        out CoreChannel cachedChannel))
                {
                    return await ActivateCachedVersionAsync(
                        output,
                        coreStore,
                        settingsStore,
                        manifest,
                        cachedChannel,
                        normalizedVersion,
                        switchActiveChannel: isFreshEnvironment,
                        preferSystemCore,
                        token);
                }
            }

            using HttpClient httpClient = httpClientFactory();
            var releaseClient = new GitHubReleaseClient(httpClient, tokenResolver());
            var inspector = new CoreInspector(processRunner);

            CoreChannel targetChannel;
            GitHubReleaseDto release;

            if (normalizedVersion is not null)
            {
                release = await output.RunStatusAsync(
                    $"Fetching release {normalizedVersion}...",
                    (_, innerCt) => releaseClient.GetReleaseAsync(normalizedVersion, innerCt),
                    token);

                if (release.Draft)
                {
                    throw new InvalidDataException(
                        $"Release '{release.TagName}' is a draft release and cannot be installed.");
                }

                if (requestedChannel is { } explicitChannel)
                {
                    EnsureReleaseMatchesChannel(release, explicitChannel);
                    targetChannel = explicitChannel;
                }
                else
                {
                    targetChannel = release.Prerelease ? CoreChannel.Unstable : CoreChannel.Stable;
                }
            }
            else
            {
                targetChannel = requestedChannel ?? manifest.ActiveChannel;
                string channelLabel = SheathPaths.GetChannelFolderName(targetChannel);
                release = await output.RunStatusAsync(
                    $"Fetching latest {channelLabel} release...",
                    (_, innerCt) => releaseClient.GetLatestReleaseAsync(targetChannel, innerCt),
                    token);
            }

            ResolvedReleaseAsset asset = GitHubReleaseClient.ResolvePlatformAsset(release, effectiveMirror);

            if (!reinstall && HasInstalledVersion(manifest.GetChannel(targetChannel), asset.Version))
            {
                return await ActivateCachedVersionAsync(
                    output,
                    coreStore,
                    settingsStore,
                    manifest,
                    targetChannel,
                    asset.Version,
                    switchActiveChannel: isFreshEnvironment,
                    preferSystemCore,
                    token);
            }

            await DownloadInspectAndRegisterAsync(
                paths,
                output,
                releaseClient,
                coreStore,
                inspector,
                targetChannel,
                asset,
                token);

            CoreApplyOutcome outcome = await ActivateAndPruneAsync(
                coreStore,
                settingsStore,
                targetChannel,
                asset.Version,
                switchActiveChannel: isFreshEnvironment,
                token);

            ReportInstallActivation(output, targetChannel, asset.Version, outcome, alreadyCached: false,
                preferSystemCore);
            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildUpgradeCommand(
        SheathPaths paths,
        CliOutput output,
        Func<HttpClient> httpClientFactory,
        Func<string?> tokenResolver,
        IProcessRunner processRunner)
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

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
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

            string? mirror = parseResult.GetValue(mirrorOption);
            bool noMirror = parseResult.GetValue(noMirrorOption);

            var settingsStore = new SettingsStore(paths);
            SheathSettingsDto settings = await settingsStore.LoadAsync(token);
            bool preferSystemCore = SettingsStore.GetPreferSystemCore(settings);
            string? effectiveMirror = SettingsStore.ResolveEffectiveMirrorUrl(mirror, noMirror, settings);

            var coreStore = new CoreStore(paths);
            CoreManifestDto manifest = await coreStore.LoadManifestAsync(token);
            CoreChannel targetChannel = requestedChannel ?? manifest.ActiveChannel;
            ChannelManifestDto channelManifest = manifest.GetChannel(targetChannel);
            string channelName = SheathPaths.GetChannelFolderName(targetChannel);

            using HttpClient httpClient = httpClientFactory();
            var releaseClient = new GitHubReleaseClient(httpClient, tokenResolver());
            var inspector = new CoreInspector(processRunner);

            GitHubReleaseDto release = await output.RunStatusAsync(
                $"Checking latest {channelName} release...",
                (_, innerCt) => releaseClient.GetLatestReleaseAsync(targetChannel, innerCt),
                token);

            ResolvedReleaseAsset asset = GitHubReleaseClient.ResolvePlatformAsset(release, effectiveMirror);

            if (!string.IsNullOrWhiteSpace(channelManifest.CurrentVersion))
            {
                CoreVersion currentVer = CoreVersion.Parse(channelManifest.CurrentVersion);
                CoreVersion latestVer = CoreVersion.Parse(asset.Version);
                if (latestVer.CompareTo(currentVer) <= 0)
                {
                    output.WriteSuccess(
                        $"Channel '{channelName}' is already up to date ({channelManifest.CurrentVersion}).");
                    WarnIfPreferSystemCore(output, preferSystemCore);
                    return ExitCodes.Success;
                }
            }

            bool alreadyCached = false;
            if (HasInstalledVersion(channelManifest, asset.Version))
            {
                try
                {
                    await coreStore.EnsureVersionIntegrityAsync(
                        targetChannel,
                        channelManifest,
                        asset.Version,
                        token);
                    alreadyCached = true;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                                               or InvalidDataException)
                {
                    alreadyCached = false;
                }
            }

            if (!alreadyCached)
            {
                await DownloadInspectAndRegisterAsync(
                    paths,
                    output,
                    releaseClient,
                    coreStore,
                    inspector,
                    targetChannel,
                    asset,
                    token);
            }

            bool shouldDefer;
            if (defer)
            {
                shouldDefer = true;
            }
            else if (apply || !output.CanPrompt)
            {
                shouldDefer = false;
            }
            else
            {
                string choice = await output.PromptSelectAsync(
                    $"sing-box {asset.Version} ({channelName}) is ready. How should it be applied?",
                    [ApplyNowChoice, DeferChoice],
                    "Pass '--apply' or '--defer' in non-interactive mode.",
                    ct: token);
                shouldDefer = choice == DeferChoice;
            }

            if (shouldDefer)
            {
                await coreStore.StagePendingAsync(targetChannel, asset.Version, token);
                output.WriteSuccess(
                    $"Staged sing-box {asset.Version} as pending for channel '{channelName}'.");
            }
            else
            {
                CoreApplyOutcome outcome = await ActivateAndPruneAsync(
                    coreStore,
                    settingsStore,
                    targetChannel,
                    asset.Version,
                    switchActiveChannel: false,
                    token);

                if (outcome == CoreApplyOutcome.StageDueToFileLock)
                {
                    output.WriteWarning(
                        $"Core binary is locked; staged sing-box {asset.Version} as pending for channel '{channelName}'.");
                }
                else
                {
                    output.WriteSuccess(
                        $"Upgraded {channelName} core to {asset.Version}.");
                }
            }

            WarnIfPreferSystemCore(output, preferSystemCore);
            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildListCommand(SheathPaths paths, CliOutput output)
    {
        var stableOption = CreateStableOption("List only the stable channel");
        var unstableOption = CreateUnstableOption("List only the unstable channel");

        var command = new Command("list", "List installed managed sing-box versions and external core info")
        {
            stableOption,
            unstableOption,
        };

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));

            CoreManifestDto manifest = await new CoreStore(paths).LoadManifestAsync(token);
            SheathSettingsDto settings = await new SettingsStore(paths).LoadAsync(token);

            CoreChannel[] channels = requestedChannel is { } single
                ? [single]
                : [CoreChannel.Stable, CoreChannel.Unstable];

            var table = new Table();
            table.AddColumn("Channel");
            table.AddColumn("Version");
            table.AddColumn("Status");
            table.AddColumn("Installed (UTC)");
            table.AddColumn("SHA-256");

            int rowCount = 0;
            foreach (CoreChannel channel in channels)
            {
                ChannelManifestDto chManifest = manifest.GetChannel(channel);
                string channelLabel = SheathPaths.GetChannelFolderName(channel);
                if (channel == manifest.ActiveChannel)
                {
                    channelLabel = $"{channelLabel} *";
                }

                List<InstalledCoreEntry> sorted =
                [
                    .. chManifest.Versions.Values.OrderByDescending(static e => CoreVersion.Parse(e.Version))
                ];

                foreach (InstalledCoreEntry entry in sorted)
                {
                    var markers = new List<string>(3);
                    if (MatchesVersion(chManifest.CurrentVersion, entry.Version))
                    {
                        markers.Add("current");
                    }

                    if (MatchesVersion(chManifest.PreviousVersion, entry.Version))
                    {
                        markers.Add("previous");
                    }

                    if (MatchesVersion(chManifest.PendingVersion, entry.Version))
                    {
                        markers.Add("pending");
                    }

                    string status = markers.Count > 0 ? string.Join(", ", markers) : "-";
                    string shaPreview = entry.Sha256.Length > 12 ? entry.Sha256[..12] : entry.Sha256;
                    string installedAt = entry.InstalledAtUtc
                        .ToUniversalTime()
                        .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

                    table.AddRow(
                        Markup.Escape(channelLabel),
                        Markup.Escape(entry.Version),
                        Markup.Escape(status),
                        Markup.Escape(installedAt),
                        Markup.Escape(shaPreview));
                    rowCount++;
                }
            }

            if (rowCount > 0)
            {
                output.WriteTable(table);
            }
            else
            {
                output.WriteInfo("No managed sing-box versions installed.");
            }

            string modeDisplay = SettingsStore.GetPreferSystemCore(settings)
                ? "system (PATH preferred)"
                : "managed";
            output.WriteInfo($"Active channel : {SheathPaths.GetChannelFolderName(manifest.ActiveChannel)}");
            output.WriteInfo($"Core mode      : {modeDisplay}");

            LocatedCore? external = new CoreLocator(paths).LocateExternal();
            output.WriteInfo(external is not null
                ? $"External core  : {external.BinaryPath} ({external.Source})"
                : "External core  : not found");

            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildUseCommand(SheathPaths paths, CliOutput output)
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

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            string? rawVersion = GetOptionalNonEmptyArgument(parseResult, versionArg);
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

            var settingsStore = new SettingsStore(paths);
            var coreStore = new CoreStore(paths);

            if (system)
            {
                await settingsStore.SetPreferSystemCoreAsync(true, ct: token);
                output.WriteSuccess("Switched to system core preference (prefer_system_core = true).");

                LocatedCore? external = new CoreLocator(paths).LocateExternal();
                if (external is not null)
                {
                    output.WriteInfo($"External core: {external.BinaryPath} ({external.Source})");
                }
                else
                {
                    output.WriteWarning("No external sing-box binary was found in PATH or system directories.");
                }

                return ExitCodes.Success;
            }

            CoreManifestDto manifest = await coreStore.LoadManifestAsync(token);

            if (rawVersion is not null)
            {
                string normalizedVersion = NormalizeVersion(rawVersion);
                CoreChannel targetChannel = CoreStore.FindChannelForVersion(manifest, normalizedVersion)
                                            ?? throw new KeyNotFoundException(
                                                $"Version '{normalizedVersion}' is not installed in any channel.");

                CoreApplyOutcome outcome = await coreStore.ActivateAsync(
                    targetChannel,
                    normalizedVersion,
                    switchActiveChannel: true,
                    token);

                string channelName = SheathPaths.GetChannelFolderName(targetChannel);
                await FinalizeApplyOutcomeAsync(
                    output,
                    coreStore,
                    settingsStore,
                    targetChannel,
                    normalizedVersion,
                    outcome,
                    $"Switched active core to {normalizedVersion} (channel: {channelName}).",
                    $"Core binary is locked; staged {normalizedVersion} ({channelName}) as pending.",
                    token);

                return ExitCodes.Success;
            }

            if (stable || unstable)
            {
                CoreChannel targetChannel = stable ? CoreChannel.Stable : CoreChannel.Unstable;
                string channelName = SheathPaths.GetChannelFolderName(targetChannel);
                string? currentVersion = manifest.GetChannel(targetChannel).CurrentVersion;

                if (string.IsNullOrWhiteSpace(currentVersion))
                {
                    throw new InvalidOperationException(
                        $"Channel '{channelName}' has no installed version to activate.");
                }

                CoreApplyOutcome outcome = await coreStore.ActivateAsync(
                    targetChannel,
                    currentVersion,
                    switchActiveChannel: true,
                    token);

                await FinalizeApplyOutcomeAsync(
                    output,
                    coreStore,
                    settingsStore,
                    targetChannel,
                    currentVersion,
                    outcome,
                    $"Switched active channel to '{channelName}' ({currentVersion}).",
                    $"Core binary is locked; staged {currentVersion} ({channelName}) as pending.",
                    token);

                return ExitCodes.Success;
            }

            if (previous)
            {
                (string restoredVersion, CoreApplyOutcome outcome) = await coreStore.DowngradeAsync(
                    manifest.ActiveChannel,
                    token);

                string activeName = SheathPaths.GetChannelFolderName(manifest.ActiveChannel);
                await FinalizeApplyOutcomeAsync(
                    output,
                    coreStore,
                    settingsStore,
                    manifest.ActiveChannel,
                    restoredVersion,
                    outcome,
                    $"Switched '{activeName}' core back to {restoredVersion}.",
                    $"Core binary is locked; staged previous version {restoredVersion} ({activeName}) as pending.",
                    token);

                return ExitCodes.Success;
            }

            if (!output.CanPrompt)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "A target version or option is required in non-interactive mode.",
                    "Specify '<version>', '--stable', '--unstable', '--previous', or '--system'.");
            }

            List<UseTargetChoice> choices = BuildUseChoices(manifest);
            if (choices.Count == 0)
            {
                throw new InvalidOperationException(
                    "No managed sing-box versions are installed. Run 'sheath core install' first or pass '--system'.");
            }

            UseTargetChoice selected = await output.PromptSelectAsync(
                "Select a sing-box version to activate:",
                choices,
                "Specify '<version>', '--stable', '--unstable', '--previous', or '--system'.",
                static item => $"{item.Version} ({SheathPaths.GetChannelFolderName(item.Channel)})",
                token);

            CoreApplyOutcome selectedOutcome = await coreStore.ActivateAsync(
                selected.Channel,
                selected.Version,
                switchActiveChannel: true,
                token);

            string selectedChannelName = SheathPaths.GetChannelFolderName(selected.Channel);
            await FinalizeApplyOutcomeAsync(
                output,
                coreStore,
                settingsStore,
                selected.Channel,
                selected.Version,
                selectedOutcome,
                $"Switched active core to {selected.Version} (channel: {selectedChannelName}).",
                $"Core binary is locked; staged {selected.Version} ({selectedChannelName}) as pending.",
                token);

            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildVerifyCommand(
        SheathPaths paths,
        CliOutput output,
        IProcessRunner processRunner)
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

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));
            string? rawVersion = GetOptionalNonEmptyArgument(parseResult, versionArg);

            var coreStore = new CoreStore(paths);
            CoreManifestDto manifest = await coreStore.LoadManifestAsync(token);
            SheathSettingsDto settings = await new SettingsStore(paths).LoadAsync(token);
            var inspector = new CoreInspector(processRunner);

            string binaryPath;
            string sourceLabel;

            if (rawVersion is not null)
            {
                string normalizedVersion = NormalizeVersion(rawVersion);
                CoreChannel channel = requestedChannel
                                      ?? CoreStore.FindChannelForVersion(manifest, normalizedVersion)
                                      ?? throw new KeyNotFoundException(
                                          $"Version '{normalizedVersion}' is not installed in any channel.");

                binaryPath = await coreStore.EnsureVersionIntegrityAsync(
                    channel,
                    manifest.GetChannel(channel),
                    normalizedVersion,
                    token);
                sourceLabel = $"managed ({SheathPaths.GetChannelFolderName(channel)})";
            }
            else if (requestedChannel is { } explicitChannel)
            {
                ChannelManifestDto chManifest = manifest.GetChannel(explicitChannel);
                string channelName = SheathPaths.GetChannelFolderName(explicitChannel);
                if (string.IsNullOrWhiteSpace(chManifest.CurrentVersion))
                {
                    throw new InvalidOperationException(
                        $"Channel '{channelName}' has no active version to verify.");
                }

                binaryPath = await coreStore.EnsureVersionIntegrityAsync(
                    explicitChannel,
                    chManifest,
                    chManifest.CurrentVersion,
                    token);
                sourceLabel = $"managed ({channelName})";
            }
            else
            {
                LocatedCore located = new CoreLocator(paths).Locate(
                                          manifest.ActiveChannel,
                                          SettingsStore.GetPreferSystemCore(settings))
                                      ?? throw new FileNotFoundException("No active sing-box core was found.");

                if (located.Source == CoreSource.Managed && located.Channel is { } managedChannel)
                {
                    ChannelManifestDto chManifest = manifest.GetChannel(managedChannel);
                    if (!string.IsNullOrWhiteSpace(chManifest.CurrentVersion))
                    {
                        await coreStore.EnsureVersionIntegrityAsync(
                            managedChannel,
                            chManifest,
                            chManifest.CurrentVersion,
                            token);
                    }

                    sourceLabel = $"managed ({SheathPaths.GetChannelFolderName(managedChannel)})";
                }
                else
                {
                    sourceLabel = located.Source.ToString();
                }

                binaryPath = located.BinaryPath;
            }

            CoreMetadata metadata = await inspector.InspectAsync(binaryPath, token);
            string tagsDisplay = metadata.Tags.Count > 0 ? string.Join(", ", metadata.Tags) : "(none)";
            string supportDisplay = metadata.Version.IsSupported ? "yes (>= 1.14)" : "NO (< 1.14, unsupported)";

            if (output.IsInteractive)
            {
                var panel = new Panel(
                        new Markup(
                            $"Source   : {Markup.Escape(sourceLabel)}\n"
                            + $"Path     : {Markup.Escape(metadata.BinaryPath)}\n"
                            + $"Version  : {Markup.Escape(metadata.Version.Raw)}\n"
                            + $"Supported: {Markup.Escape(supportDisplay)}\n"
                            + $"Tags     : {Markup.Escape(tagsDisplay)}\n"
                            + $"SHA-256  : {Markup.Escape(metadata.Sha256)}"))
                    .Header("sing-box Verification");
                output.WriteRenderable(panel);
            }
            else
            {
                output.WriteInfo($"Source   : {sourceLabel}");
                output.WriteInfo($"Path     : {metadata.BinaryPath}");
                output.WriteInfo($"Version  : {metadata.Version.Raw}");
                output.WriteInfo($"Supported: {supportDisplay}");
                output.WriteInfo($"Tags     : {tagsDisplay}");
                output.WriteInfo($"SHA-256  : {metadata.Sha256}");
            }

            if (!metadata.Version.IsSupported)
            {
                output.WriteError(
                    $"sing-box version '{metadata.Version.Raw}' is below minimum supported version 1.14.0.");
                return ExitCodes.GeneralError;
            }

            output.WriteSuccess($"Verified sing-box {metadata.Version.Raw}.");
            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildDowngradeCommand(SheathPaths paths, CliOutput output)
    {
        var stableOption = CreateStableOption("Downgrade the stable channel");
        var unstableOption = CreateUnstableOption("Downgrade the unstable channel");

        var command = new Command("downgrade", "Roll back a channel to its previous installed version")
        {
            stableOption,
            unstableOption,
        };

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));

            var coreStore = new CoreStore(paths);
            CoreManifestDto manifest = await coreStore.LoadManifestAsync(token);
            CoreChannel targetChannel = requestedChannel ?? manifest.ActiveChannel;
            string channelName = SheathPaths.GetChannelFolderName(targetChannel);

            (string restoredVersion, CoreApplyOutcome outcome) = await coreStore.DowngradeAsync(
                targetChannel,
                token);

            await FinalizeApplyOutcomeAsync(
                output,
                coreStore,
                settingsStore: null,
                targetChannel,
                restoredVersion,
                outcome,
                $"Downgraded {channelName} core to {restoredVersion}.",
                $"Core binary is locked; staged downgrade to {restoredVersion} ({channelName}) as pending.",
                token);

            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildCleanupCommand(
        SheathPaths paths,
        CliOutput output,
        Option<bool> yesOption)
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

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            CoreChannel? requestedChannel = ResolveChannelOption(
                parseResult.GetValue(stableOption),
                parseResult.GetValue(unstableOption));
            bool dryRun = parseResult.GetValue(dryRunOption);
            bool assumeYes = parseResult.GetValue(yesOption);

            var coreStore = new CoreStore(paths);
            CoreManifestDto manifest = await coreStore.LoadManifestAsync(token);
            CoreChannel targetChannel = requestedChannel ?? manifest.ActiveChannel;
            string channelName = SheathPaths.GetChannelFolderName(targetChannel);

            IReadOnlyList<string> candidates = await coreStore.CleanupChannelAsync(
                targetChannel,
                dryRun: true,
                token);

            if (candidates.Count == 0)
            {
                output.WriteInfo($"No old versions to clean up in channel '{channelName}'.");
                return ExitCodes.Success;
            }

            if (dryRun)
            {
                WriteCleanupPreviewTable(output, channelName, candidates);
                output.WriteInfo(
                    $"Dry run: {candidates.Count} version(s) in '{channelName}' would be removed.");
                return ExitCodes.Success;
            }

            bool confirmed = await output.PromptConfirmAsync(
                $"Remove {candidates.Count} old version(s) from '{channelName}' ({string.Join(", ", candidates)})?",
                assumeYes,
                "Pass '--yes' ('-y') to confirm cleanup in non-interactive mode.",
                defaultValue: false,
                token);

            if (!confirmed)
            {
                output.WriteInfo("Cleanup cancelled.");
                return ExitCodes.Success;
            }

            IReadOnlyList<string> removed = await coreStore.CleanupChannelAsync(
                targetChannel,
                dryRun: false,
                token);

            if (removed.Count < candidates.Count)
            {
                output.WriteWarning(
                    $"Removed {removed.Count} of {candidates.Count} version(s) from '{channelName}'; some directories may be in use.");
            }
            else
            {
                output.WriteSuccess($"Cleaned up {removed.Count} old version(s) from '{channelName}'.");
            }

            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static async Task<int> ExecuteAsync(
        CliOutput output,
        Func<CancellationToken, Task<int>> action,
        CancellationToken ct)
    {
        try
        {
            return await action(ct);
        }
        catch (CliCommandException ex)
        {
            output.WriteError(ex.Message, ex.Hint);
            return ex.ExitCode;
        }
        catch (ArgumentException ex)
        {
            output.WriteError(ex.Message);
            return ExitCodes.InvalidArguments;
        }
        catch (Exception ex) when (
            ex is FormatException
                or KeyNotFoundException
                or FileNotFoundException
                or DirectoryNotFoundException
                or InvalidDataException
                or JsonException
                or InvalidOperationException
                or HttpRequestException
                or NotSupportedException
                or TimeoutException)
        {
            output.WriteError(ex.Message);
            return ExitCodes.GeneralError;
        }
    }

    private static async Task DownloadInspectAndRegisterAsync(
        SheathPaths paths,
        CliOutput output,
        GitHubReleaseClient releaseClient,
        CoreStore coreStore,
        CoreInspector inspector,
        CoreChannel targetChannel,
        ResolvedReleaseAsset asset,
        CancellationToken ct)
    {
        string tempArchivePath = Path.Combine(
            Path.GetTempPath(),
            $"sheath-{Guid.NewGuid():N}-{asset.AssetName}");
        string versionDir = paths.GetChannelVersionDir(targetChannel, asset.Version);
        string stagingDir = $"{versionDir}.{Guid.NewGuid():N}.tmp";
        string stagingBinaryPath = Path.Combine(stagingDir, SheathPaths.CoreExecutableName);

        try
        {
            try
            {
                await output.RunProgressAsync(
                    $"Downloading {asset.AssetName}...",
                    (progress, innerCt) => releaseClient.DownloadAndVerifyAsync(
                        asset.DownloadUrl,
                        tempArchivePath,
                        asset.ExpectedSha256,
                        new DirectDownloadProgress(progress),
                        innerCt),
                    ct);

                await ArchiveExtractor.ExtractAllAsync(tempArchivePath, stagingDir, ct);
            }
            finally
            {
                TryDeleteFile(tempArchivePath);
            }

            CoreMetadata metadata = await inspector.InspectAsync(stagingBinaryPath, ct);
            if (!metadata.Version.IsSupported)
            {
                throw new InvalidOperationException(
                    $"sing-box version '{metadata.Version.Raw}' is below minimum supported version 1.14.0.");
            }

            Dictionary<string, string>? companionSha256 =
                await CoreStore.ComputeCompanionLibraryHashesAsync(stagingDir, ct);

            SwapStagingDirectory(stagingDir, versionDir);

            await coreStore.RegisterInstalledAsync(
                targetChannel,
                asset.Version,
                metadata.Sha256,
                companionSha256,
                ct);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private static void SwapStagingDirectory(string stagingDir, string versionDir)
    {
        if (Directory.Exists(versionDir))
        {
            string backupDir = $"{versionDir}.{Guid.NewGuid():N}.bak";
            Directory.Move(versionDir, backupDir);
            try
            {
                Directory.Move(stagingDir, versionDir);
            }
            catch
            {
                try
                {
                    Directory.Move(backupDir, versionDir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                throw;
            }

            TryDeleteDirectory(backupDir);
        }
        else
        {
            Directory.Move(stagingDir, versionDir);
        }
    }

    private static async Task<int> ActivateCachedVersionAsync(
        CliOutput output,
        CoreStore coreStore,
        SettingsStore settingsStore,
        CoreManifestDto manifest,
        CoreChannel channel,
        string version,
        bool switchActiveChannel,
        bool preferSystemCore,
        CancellationToken ct)
    {
        await coreStore.EnsureVersionIntegrityAsync(
            channel,
            manifest.GetChannel(channel),
            version,
            ct);

        CoreApplyOutcome outcome = await ActivateAndPruneAsync(
            coreStore,
            settingsStore,
            channel,
            version,
            switchActiveChannel,
            ct);

        ReportInstallActivation(output, channel, version, outcome, alreadyCached: true, preferSystemCore);
        return ExitCodes.Success;
    }

    private static async Task FinalizeApplyOutcomeAsync(
        CliOutput output,
        CoreStore coreStore,
        SettingsStore? settingsStore,
        CoreChannel channel,
        string version,
        CoreApplyOutcome outcome,
        string successMessage,
        string stagedWarningMessage,
        CancellationToken ct)
    {
        if (settingsStore is not null)
        {
            await settingsStore.SetPreferSystemCoreAsync(false, ct: ct);
        }

        if (outcome == CoreApplyOutcome.StageDueToFileLock)
        {
            await coreStore.StagePendingAsync(channel, version, ct);
            output.WriteWarning(stagedWarningMessage);
        }
        else
        {
            output.WriteSuccess(successMessage);
        }
    }

    private static async Task<CoreApplyOutcome> ActivateAndPruneAsync(
        CoreStore coreStore,
        SettingsStore settingsStore,
        CoreChannel channel,
        string version,
        bool switchActiveChannel,
        CancellationToken ct)
    {
        CoreApplyOutcome outcome = await coreStore.ActivateAsync(
            channel,
            version,
            switchActiveChannel,
            ct);

        if (outcome == CoreApplyOutcome.StageDueToFileLock)
        {
            await coreStore.StagePendingAsync(channel, version, ct);
            return outcome;
        }

        SheathSettingsDto settings = await settingsStore.EnsureCoreInitializedAsync(ct: ct);
        await coreStore.PruneChannelAsync(channel, SettingsStore.GetMaxKeepVersions(settings), ct);
        return outcome;
    }

    private static void ReportInstallActivation(
        CliOutput output,
        CoreChannel channel,
        string version,
        CoreApplyOutcome outcome,
        bool alreadyCached,
        bool preferSystemCore)
    {
        string channelName = SheathPaths.GetChannelFolderName(channel);
        if (outcome == CoreApplyOutcome.StageDueToFileLock)
        {
            output.WriteWarning(
                $"Core binary is locked; staged sing-box {version} ({channelName}) as pending.");
        }
        else if (alreadyCached)
        {
            output.WriteSuccess(
                $"sing-box {version} is already installed and verified; activated in channel '{channelName}'.");
        }
        else
        {
            output.WriteSuccess(
                $"Installed and activated sing-box {version} in channel '{channelName}'.");
        }

        WarnIfPreferSystemCore(output, preferSystemCore);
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

    private static List<UseTargetChoice> BuildUseChoices(CoreManifestDto manifest)
    {
        var choices = new List<UseTargetChoice>();
        foreach (CoreChannel channel in new[] { CoreChannel.Stable, CoreChannel.Unstable })
        {
            foreach (InstalledCoreEntry entry in manifest.GetChannel(channel).Versions.Values
                         .OrderByDescending(static e => CoreVersion.Parse(e.Version)))
            {
                choices.Add(new UseTargetChoice(channel, entry.Version));
            }
        }

        return choices;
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

    private static string? GetOptionalNonEmptyArgument(ParseResult parseResult, Argument<string?> argument)
    {
        string? value = parseResult.GetValue(argument);
        if (parseResult.GetResult(argument) is not null && string.IsNullOrWhiteSpace(value))
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                $"Argument '{argument.Name}' cannot be empty.");
        }

        return value?.Trim();
    }

    private static string NormalizeVersion(string rawVersion) =>
        rawVersion.Trim().TrimStart('v', 'V');

    private static void EnsureReleaseMatchesChannel(GitHubReleaseDto release, CoreChannel channel)
    {
        if (channel == CoreChannel.Stable && release.Prerelease)
        {
            throw new InvalidOperationException(
                $"Release '{release.TagName}' is a prerelease and cannot be installed to the stable channel. Use '--unstable' instead.");
        }

        if (channel == CoreChannel.Unstable && !release.Prerelease)
        {
            throw new InvalidOperationException(
                $"Release '{release.TagName}' is a stable release and cannot be installed to the unstable channel. Use '--stable' instead.");
        }
    }

    private static bool TryFindCachedChannel(
        CoreManifestDto manifest,
        string version,
        CoreChannel? requestedChannel,
        out CoreChannel channel)
    {
        if (requestedChannel is { } explicitChannel)
        {
            if (HasInstalledVersion(manifest.GetChannel(explicitChannel), version))
            {
                channel = explicitChannel;
                return true;
            }

            channel = default;
            return false;
        }

        if (CoreStore.FindChannelForVersion(manifest, version) is { } found)
        {
            channel = found;
            return true;
        }

        channel = default;
        return false;
    }

    private static bool HasInstalledVersion(ChannelManifestDto channelManifest, string version) =>
        channelManifest.Versions.ContainsKey(version);

    private static bool MatchesVersion(string? left, string right) =>
        !string.IsNullOrWhiteSpace(left) && left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static Option<bool> CreateStableOption(string description) =>
        new("--stable") { Description = description };

    private static Option<bool> CreateUnstableOption(string description) =>
        new("--unstable") { Description = description };

    private static Option<string?> CreateMirrorOption() =>
        new("--mirror") { Description = "Override the GitHub download mirror URL for this command" };

    private static Option<bool> CreateNoMirrorOption() =>
        new("--no-mirror") { Description = "Bypass configured mirror and download directly from github.com" };

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record UseTargetChoice(CoreChannel Channel, string Version);

    private sealed class DirectDownloadProgress(IProgress<(long Completed, long? Total)> inner)
        : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => inner.Report((value.BytesRead, value.TotalBytes));
    }
}