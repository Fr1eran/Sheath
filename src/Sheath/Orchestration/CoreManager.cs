using Sheath.Core;

namespace Sheath.Orchestration;

internal enum CoreUpgradeApplyMode
{
    Apply,
    Defer,
}

internal sealed record CoreInstallPlan(
    CoreChannel TargetChannel,
    ResolvedReleaseAsset Asset,
    bool IsFreshEnvironment,
    CoreChannel ActiveChannelAfter,
    bool PreferSystemCore,
    bool AlreadyCached
);

internal sealed record CoreInstallResult(
    CoreChannel Channel,
    CoreChannel ActiveChannelAfter,
    string Version,
    bool AlreadyCached,
    bool PreferSystemCore
);

internal sealed record CoreUpgradePlan(
    CoreChannel TargetChannel,
    ResolvedReleaseAsset Asset,
    string? CurrentVersion,
    bool IsUpToDate,
    bool AlreadyCached,
    bool PreferSystemCore
);

internal sealed record CoreDownloadedUpgrade(
    string Version,
    string Sha256,
    Dictionary<string, string>? CompanionSha256
);

internal sealed record CoreUpgradeResult(
    CoreChannel Channel,
    string Version,
    CoreUpgradeApplyMode ApplyMode,
    bool PreferSystemCore
);

internal sealed record CoreListEntry(
    CoreChannel Channel,
    string Version,
    string Sha256,
    DateTimeOffset InstalledAtUtc,
    bool IsActive,
    bool IsCurrent,
    bool IsPrevious,
    bool IsPending
);

internal sealed record CoreListResult(
    CoreChannel ActiveChannel,
    bool PreferSystemCore,
    LocatedCore? ExternalCore,
    IReadOnlyList<CoreListEntry> Entries
);

internal sealed record CoreVersionChoice(CoreChannel Channel, string Version);

internal sealed record CoreUseResult(CoreChannel Channel, string Version);

internal sealed record CoreUseSystemResult(LocatedCore? ExternalCore);

internal sealed record CoreVerifyResult(
    CoreSource Source,
    CoreChannel? Channel,
    CoreMetadata Metadata
)
{
    public bool IsSupported => Metadata.Version.IsSupported;
}

internal sealed record CoreDowngradeResult(CoreChannel Channel, string RestoredVersion);

internal sealed record CoreCleanupPlan(CoreChannel Channel, IReadOnlyList<string> Candidates);

internal sealed record CoreCleanupResult(
    CoreChannel Channel,
    int PlannedCount,
    IReadOnlyList<string> RemovedVersions
);

internal sealed record CoreExecutionPreparationResult(
    ResolvedCoreBinary CoreBinary,
    string? AppliedPendingVersion,
    string? PendingWarning
);

internal sealed class CoreManager(
    SheathPaths paths,
    CoreStore coreStore,
    SettingsStore settingsStore,
    CoreInspector inspector,
    CoreLocator? coreLocator = null,
    CoreBinaryResolver? coreResolver = null,
    string coreId = SheathPaths.DefaultCoreId
)
{
    private readonly CoreLocator _coreLocator = coreLocator ?? new CoreLocator(paths);
    private readonly CoreBinaryResolver _coreResolver =
        coreResolver ?? new CoreBinaryResolver(paths, coreLocator, coreId);

    internal static string NormalizeVersion(string rawVersion) =>
        rawVersion.Trim().TrimStart('v', 'V');

    public async Task<CoreInstallResult?> TryActivateCachedInstallAsync(
        string? rawVersion,
        CoreChannel? requestedChannel = null,
        bool reinstall = false,
        CancellationToken ct = default
    )
    {
        if (reinstall || string.IsNullOrWhiteSpace(rawVersion))
        {
            return null;
        }

        string normalizedVersion = NormalizeVersion(rawVersion);
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        if (!TryFindCachedChannel(manifest, normalizedVersion, requestedChannel, out CoreChannel cachedChannel))
        {
            return null;
        }

        SheathSettingsDto settings = await settingsStore.LoadAsync(ct);
        bool preferSystemCore = SettingsStore.GetPreferSystemCore(settings, coreId);

        await coreStore.EnsureVersionIntegrityAsync(
            cachedChannel,
            manifest.GetChannel(cachedChannel),
            normalizedVersion,
            ct
        );

        await ActivateAndPruneCachedAsync(
            cachedChannel,
            normalizedVersion,
            switchActiveChannel: false,
            ct
        );

        return new CoreInstallResult(
            cachedChannel,
            manifest.ActiveChannel,
            normalizedVersion,
            AlreadyCached: true,
            preferSystemCore
        );
    }

    public async Task<CoreInstallPlan> ResolveInstallReleaseAsync(
        GitHubReleaseClient releaseClient,
        string? rawVersion,
        CoreChannel? requestedChannel = null,
        string? mirror = null,
        bool noMirror = false,
        bool reinstall = false,
        CancellationToken ct = default
    )
    {
        SheathSettingsDto settings = await settingsStore.LoadAsync(ct);
        bool preferSystemCore = SettingsStore.GetPreferSystemCore(settings, coreId);
        string? effectiveMirror = SettingsStore.ResolveEffectiveMirrorUrl(mirror, noMirror, settings);

        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        bool isFreshEnvironment =
            manifest.Stable.Versions.Count == 0
            && manifest.Unstable.Versions.Count == 0;

        CoreChannel targetChannel;
        GitHubReleaseDto release;

        if (!string.IsNullOrWhiteSpace(rawVersion))
        {
            string normalizedVersion = NormalizeVersion(rawVersion);
            release = await releaseClient.GetReleaseAsync(normalizedVersion, ct);

            if (release.Draft)
            {
                throw new InvalidDataException(
                    $"Release '{release.TagName}' is a draft release and cannot be installed."
                );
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
            release = await releaseClient.GetLatestReleaseAsync(targetChannel, ct);
        }

        ResolvedReleaseAsset asset = GitHubReleaseClient.ResolvePlatformAsset(release, effectiveMirror);
        bool alreadyCached =
            !reinstall && manifest.GetChannel(targetChannel).Versions.ContainsKey(asset.Version);

        return new CoreInstallPlan(
            targetChannel,
            asset,
            isFreshEnvironment,
            isFreshEnvironment ? targetChannel : manifest.ActiveChannel,
            preferSystemCore,
            alreadyCached
        );
    }

    public async Task<CoreInstallResult> ExecuteInstallAsync(
        GitHubReleaseClient releaseClient,
        CoreInstallPlan plan,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default
    )
    {
        if (plan.AlreadyCached)
        {
            CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
            await coreStore.EnsureVersionIntegrityAsync(
                plan.TargetChannel,
                manifest.GetChannel(plan.TargetChannel),
                plan.Asset.Version,
                ct
            );
            await ActivateAndPruneCachedAsync(
                plan.TargetChannel,
                plan.Asset.Version,
                plan.IsFreshEnvironment,
                ct
            );
        }
        else
        {
            (string sha256, Dictionary<string, string>? companionSha256) =
                await DownloadExtractAndInspectAsync(
                    releaseClient,
                    plan.TargetChannel,
                    plan.Asset,
                    progress,
                    ct
                );

            SheathSettingsDto settings = await settingsStore.EnsureCoreInitializedAsync(coreId, ct);
            await coreStore.CommitInstallAsync(
                plan.TargetChannel,
                plan.Asset.Version,
                sha256,
                companionSha256,
                switchActiveChannel: plan.IsFreshEnvironment,
                maxKeep: SettingsStore.GetMaxKeepVersions(settings, coreId),
                ct
            );
        }

        return new CoreInstallResult(
            plan.TargetChannel,
            plan.ActiveChannelAfter,
            plan.Asset.Version,
            plan.AlreadyCached,
            plan.PreferSystemCore
        );
    }

    public async Task<CoreUpgradePlan> PrepareUpgradeAsync(
        GitHubReleaseClient releaseClient,
        CoreChannel? requestedChannel = null,
        string? mirror = null,
        bool noMirror = false,
        CancellationToken ct = default
    )
    {
        SheathSettingsDto settings = await settingsStore.LoadAsync(ct);
        bool preferSystemCore = SettingsStore.GetPreferSystemCore(settings, coreId);
        string? effectiveMirror = SettingsStore.ResolveEffectiveMirrorUrl(mirror, noMirror, settings);

        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        CoreChannel targetChannel = requestedChannel ?? manifest.ActiveChannel;
        ChannelManifestDto channelManifest = manifest.GetChannel(targetChannel);

        GitHubReleaseDto release = await releaseClient.GetLatestReleaseAsync(targetChannel, ct);
        ResolvedReleaseAsset asset = GitHubReleaseClient.ResolvePlatformAsset(release, effectiveMirror);

        if (!string.IsNullOrWhiteSpace(channelManifest.CurrentVersion))
        {
            CoreVersion currentVer = CoreVersion.Parse(channelManifest.CurrentVersion);
            CoreVersion latestVer = CoreVersion.Parse(asset.Version);
            if (latestVer.CompareTo(currentVer) <= 0)
            {
                return new CoreUpgradePlan(
                    targetChannel,
                    asset,
                    channelManifest.CurrentVersion,
                    IsUpToDate: true,
                    AlreadyCached: true,
                    preferSystemCore
                );
            }
        }

        bool alreadyCached = false;
        if (channelManifest.Versions.ContainsKey(asset.Version))
        {
            try
            {
                await coreStore.EnsureVersionIntegrityAsync(
                    targetChannel,
                    channelManifest,
                    asset.Version,
                    ct
                );
                alreadyCached = true;
            }
            catch (Exception ex)
                when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
            {
                alreadyCached = false;
            }
        }

        return new CoreUpgradePlan(
            targetChannel,
            asset,
            channelManifest.CurrentVersion,
            IsUpToDate: false,
            alreadyCached,
            preferSystemCore
        );
    }

    public async Task<CoreDownloadedUpgrade> DownloadUpgradeAsync(
        GitHubReleaseClient releaseClient,
        CoreUpgradePlan plan,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default
    )
    {
        (string sha256, Dictionary<string, string>? companionSha256) =
            await DownloadExtractAndInspectAsync(
                releaseClient,
                plan.TargetChannel,
                plan.Asset,
                progress,
                ct
            );

        return new CoreDownloadedUpgrade(plan.Asset.Version, sha256, companionSha256);
    }

    public async Task<CoreUpgradeResult> ApplyUpgradeAsync(
        CoreUpgradePlan plan,
        CoreUpgradeApplyMode mode,
        CoreDownloadedUpgrade? downloaded = null,
        CancellationToken ct = default
    )
    {
        if (!plan.AlreadyCached && downloaded is null)
        {
            throw new InvalidOperationException("Upgrade binary must be downloaded before applying.");
        }

        if (mode == CoreUpgradeApplyMode.Defer)
        {
            if (downloaded is not null)
            {
                await coreStore.RegisterAndStagePendingAsync(
                    plan.TargetChannel,
                    downloaded.Version,
                    downloaded.Sha256,
                    downloaded.CompanionSha256,
                    ct
                );
            }
            else
            {
                await coreStore.StagePendingAsync(plan.TargetChannel, plan.Asset.Version, ct);
            }
        }
        else if (downloaded is not null)
        {
            SheathSettingsDto settings = await settingsStore.EnsureCoreInitializedAsync(coreId, ct);
            await coreStore.CommitInstallAsync(
                plan.TargetChannel,
                downloaded.Version,
                downloaded.Sha256,
                downloaded.CompanionSha256,
                switchActiveChannel: false,
                maxKeep: SettingsStore.GetMaxKeepVersions(settings, coreId),
                ct
            );
        }
        else
        {
            await ActivateAndPruneCachedAsync(
                plan.TargetChannel,
                plan.Asset.Version,
                switchActiveChannel: false,
                ct
            );
        }

        return new CoreUpgradeResult(
            plan.TargetChannel,
            plan.Asset.Version,
            mode,
            plan.PreferSystemCore
        );
    }

    public async Task<CoreListResult> ListAsync(
        CoreChannel? requestedChannel = null,
        CancellationToken ct = default
    )
    {
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        SheathSettingsDto settings = await settingsStore.LoadAsync(ct);
        LocatedCore? external = _coreLocator.LocateExternal();

        CoreChannel[] channels = requestedChannel is { } single
            ? [single]
            : [CoreChannel.Stable, CoreChannel.Unstable];

        var entries = new List<CoreListEntry>();
        foreach (CoreChannel channel in channels)
        {
            ChannelManifestDto chManifest = manifest.GetChannel(channel);
            foreach (InstalledCoreEntry entry in chManifest.Versions.Values
                         .OrderByDescending(static e => CoreVersion.Parse(e.Version)))
            {
                bool isCurrent = MatchesVersion(chManifest.CurrentVersion, entry.Version);
                entries.Add(new CoreListEntry(
                    channel,
                    entry.Version,
                    entry.Sha256,
                    entry.InstalledAtUtc,
                    IsActive: channel == manifest.ActiveChannel && isCurrent,
                    IsCurrent: isCurrent,
                    IsPrevious: MatchesVersion(chManifest.PreviousVersion, entry.Version),
                    IsPending: MatchesVersion(chManifest.PendingVersion, entry.Version)
                ));
            }
        }

        return new CoreListResult(
            manifest.ActiveChannel,
            SettingsStore.GetPreferSystemCore(settings, coreId),
            external,
            entries
        );
    }

    public async Task<CoreUseSystemResult> UseSystemCoreAsync(CancellationToken ct = default)
    {
        await settingsStore.SetPreferSystemCoreAsync(true, coreId, ct);
        LocatedCore? external = _coreLocator.LocateExternal();
        return new CoreUseSystemResult(external);
    }

    public async Task<CoreUseResult> UseVersionAsync(string rawVersion, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawVersion);

        string normalizedVersion = NormalizeVersion(rawVersion);
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        CoreChannel targetChannel = CoreStore.FindChannelForVersion(manifest, normalizedVersion)
            ?? throw new KeyNotFoundException(
                $"Version '{normalizedVersion}' is not installed in any channel."
            );

        return await ActivateAndClearSystemPreferenceAsync(targetChannel, normalizedVersion, ct);
    }

    public async Task<CoreUseResult> UseChannelAsync(CoreChannel channel, CancellationToken ct = default)
    {
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        string channelName = SheathPaths.GetChannelFolderName(channel);
        string? currentVersion = manifest.GetChannel(channel).CurrentVersion;

        if (string.IsNullOrWhiteSpace(currentVersion))
        {
            throw new InvalidOperationException(
                $"Channel '{channelName}' has no installed version to activate."
            );
        }

        return await ActivateAndClearSystemPreferenceAsync(channel, currentVersion, ct);
    }

    public async Task<CoreUseResult> UsePreviousAsync(CancellationToken ct = default)
    {
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        string restoredVersion = await coreStore.DowngradeAsync(manifest.ActiveChannel, ct);
        await settingsStore.SetPreferSystemCoreAsync(false, coreId, ct);
        return new CoreUseResult(manifest.ActiveChannel, restoredVersion);
    }

    public async Task<IReadOnlyList<CoreVersionChoice>> GetUseCandidatesAsync(
        CancellationToken ct = default
    )
    {
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        var choices = new List<CoreVersionChoice>();
        foreach (CoreChannel channel in new[] { CoreChannel.Stable, CoreChannel.Unstable })
        {
            foreach (InstalledCoreEntry entry in manifest.GetChannel(channel).Versions.Values
                         .OrderByDescending(static e => CoreVersion.Parse(e.Version)))
            {
                choices.Add(new CoreVersionChoice(channel, entry.Version));
            }
        }

        return choices;
    }

    public Task<CoreUseResult> UseChoiceAsync(
        CoreVersionChoice choice,
        CancellationToken ct = default
    ) => ActivateAndClearSystemPreferenceAsync(choice.Channel, choice.Version, ct);

    public async Task<CoreExecutionPreparationResult> PrepareForExecutionAsync(
        CancellationToken ct = default
    )
    {
        await using FileLock _ = await FileLock.AcquireAsync(paths.GetRunLockFilePath(coreId), ct: ct);
        return await PrepareForExecutionUnlockedAsync(ct);
    }

    internal async Task<CoreExecutionPreparationResult> PrepareForExecutionUnlockedAsync(
        CancellationToken ct = default
    )
    {
        SheathSettingsDto settings = await settingsStore.LoadAsync(ct);
        bool preferSystemCore = SettingsStore.GetPreferSystemCore(settings, coreId);
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);

        string? appliedPendingVersion = null;
        string? pendingWarning = null;
        if (!preferSystemCore)
        {
            (appliedPendingVersion, pendingWarning) = await coreStore.ApplyPendingIfAnyAsync(
                manifest.ActiveChannel,
                ct
            );
            if (appliedPendingVersion is not null || pendingWarning is not null)
            {
                manifest = await coreStore.LoadManifestAsync(ct);
            }
        }

        ResolvedCoreBinary resolved = await _coreResolver.ResolveAsync(
            settings,
            coreStore,
            manifest,
            verifyIntegrity: true,
            ct
        );

        return new CoreExecutionPreparationResult(resolved, appliedPendingVersion, pendingWarning);
    }

    public async Task<CoreVerifyResult> VerifyAsync(
        string? rawVersion = null,
        CoreChannel? requestedChannel = null,
        CancellationToken ct = default
    )
    {
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        SheathSettingsDto settings = await settingsStore.LoadAsync(ct);

        string binaryPath;
        CoreSource source;
        CoreChannel? resolvedChannel;

        if (!string.IsNullOrWhiteSpace(rawVersion))
        {
            string normalizedVersion = NormalizeVersion(rawVersion);
            CoreChannel channel = requestedChannel
                ?? CoreStore.FindChannelForVersion(manifest, normalizedVersion)
                ?? throw new KeyNotFoundException(
                    $"Version '{normalizedVersion}' is not installed in any channel."
                );

            binaryPath = await coreStore.EnsureVersionIntegrityAsync(
                channel,
                manifest.GetChannel(channel),
                normalizedVersion,
                ct
            );
            source = CoreSource.Managed;
            resolvedChannel = channel;
        }
        else if (requestedChannel is { } explicitChannel)
        {
            ChannelManifestDto chManifest = manifest.GetChannel(explicitChannel);
            string channelName = SheathPaths.GetChannelFolderName(explicitChannel);
            if (string.IsNullOrWhiteSpace(chManifest.CurrentVersion))
            {
                throw new InvalidOperationException(
                    $"Channel '{channelName}' has no active version to verify."
                );
            }

            binaryPath = await coreStore.EnsureVersionIntegrityAsync(
                explicitChannel,
                chManifest,
                chManifest.CurrentVersion,
                ct
            );
            source = CoreSource.Managed;
            resolvedChannel = explicitChannel;
        }
        else
        {
            ResolvedCoreBinary resolved = await _coreResolver.ResolveAsync(
                settings,
                coreStore,
                manifest,
                verifyIntegrity: true,
                ct
            );
            binaryPath = resolved.BinaryPath;
            source = resolved.Source;
            resolvedChannel = resolved.Channel;
        }

        CoreMetadata metadata = await inspector.InspectAsync(binaryPath, ct);
        return new CoreVerifyResult(source, resolvedChannel, metadata);
    }

    public async Task<CoreDowngradeResult> DowngradeAsync(
        CoreChannel? requestedChannel = null,
        CancellationToken ct = default
    )
    {
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        CoreChannel targetChannel = requestedChannel ?? manifest.ActiveChannel;
        string restoredVersion = await coreStore.DowngradeAsync(targetChannel, ct);
        return new CoreDowngradeResult(targetChannel, restoredVersion);
    }

    public async Task<CoreCleanupPlan> PreviewCleanupAsync(
        CoreChannel? requestedChannel = null,
        CancellationToken ct = default
    )
    {
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        CoreChannel targetChannel = requestedChannel ?? manifest.ActiveChannel;
        IReadOnlyList<string> candidates = await coreStore.CleanupChannelAsync(
            targetChannel,
            dryRun: true,
            ct
        );
        return new CoreCleanupPlan(targetChannel, candidates);
    }

    public async Task<CoreCleanupResult> ExecuteCleanupAsync(
        CoreCleanupPlan plan,
        CancellationToken ct = default
    )
    {
        IReadOnlyList<string> removed = await coreStore.CleanupChannelAsync(
            plan.Channel,
            dryRun: false,
            ct
        );
        return new CoreCleanupResult(plan.Channel, plan.Candidates.Count, removed);
    }

    private async Task<CoreUseResult> ActivateAndClearSystemPreferenceAsync(
        CoreChannel channel,
        string version,
        CancellationToken ct
    )
    {
        await coreStore.ActivateAsync(channel, version, switchActiveChannel: true, ct);
        await settingsStore.SetPreferSystemCoreAsync(false, coreId, ct);
        return new CoreUseResult(channel, version);
    }

    private async Task ActivateAndPruneCachedAsync(
        CoreChannel channel,
        string version,
        bool switchActiveChannel,
        CancellationToken ct
    )
    {
        SheathSettingsDto settings = await settingsStore.EnsureCoreInitializedAsync(coreId, ct);
        await coreStore.ActivateAndPruneAsync(
            channel,
            version,
            switchActiveChannel,
            SettingsStore.GetMaxKeepVersions(settings, coreId),
            ct
        );
    }

    private async Task<(string Sha256, Dictionary<string, string>? CompanionSha256)> DownloadExtractAndInspectAsync(
        GitHubReleaseClient releaseClient,
        CoreChannel targetChannel,
        ResolvedReleaseAsset asset,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct
    )
    {
        string tempArchivePath = Path.Combine(
            Path.GetTempPath(),
            $"sheath-{Guid.NewGuid():N}-{asset.AssetName}"
        );
        string versionDir = paths.GetChannelVersionDir(targetChannel, asset.Version, coreId);
        string stagingDir = $"{versionDir}.{Guid.NewGuid():N}.tmp";
        string stagingBinaryPath = Path.Combine(stagingDir, SheathPaths.CoreExecutableName);

        try
        {
            try
            {
                await releaseClient.DownloadAndVerifyAsync(
                    asset.DownloadUrl,
                    tempArchivePath,
                    asset.ExpectedSha256,
                    progress,
                    ct
                );

                await ArchiveExtractor.ExtractAllAsync(tempArchivePath, stagingDir, ct);
            }
            finally
            {
                StoreHelper.TryDeleteFile(tempArchivePath);
            }

            CoreMetadata metadata = await inspector.InspectAsync(stagingBinaryPath, ct);
            if (!metadata.Version.IsSupported)
            {
                throw new InvalidOperationException(
                    $"sing-box version '{metadata.Version.Raw}' is below minimum supported version 1.14.0."
                );
            }

            Dictionary<string, string>? companionSha256 =
                await CoreStore.ComputeCompanionLibraryHashesAsync(stagingDir, ct);

            SwapStagingDirectory(stagingDir, versionDir);
            return (metadata.Sha256, companionSha256);
        }
        finally
        {
            StoreHelper.TryDeleteDirectory(stagingDir);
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

            StoreHelper.TryDeleteDirectory(backupDir);
        }
        else
        {
            Directory.Move(stagingDir, versionDir);
        }
    }

    private static void EnsureReleaseMatchesChannel(GitHubReleaseDto release, CoreChannel channel)
    {
        if (channel == CoreChannel.Stable && release.Prerelease)
        {
            throw new InvalidOperationException(
                $"Release '{release.TagName}' is a prerelease and cannot be installed to the stable channel. Use '--unstable' instead."
            );
        }

        if (channel == CoreChannel.Unstable && !release.Prerelease)
        {
            throw new InvalidOperationException(
                $"Release '{release.TagName}' is a stable release and cannot be installed to the unstable channel. Use '--stable' instead."
            );
        }
    }

    private static bool TryFindCachedChannel(
        CoreManifestDto manifest,
        string version,
        CoreChannel? requestedChannel,
        out CoreChannel channel
    )
    {
        if (requestedChannel is { } explicitChannel)
        {
            if (manifest.GetChannel(explicitChannel).Versions.ContainsKey(version))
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

    private static bool MatchesVersion(string? left, string right) =>
        !string.IsNullOrWhiteSpace(left) && left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
