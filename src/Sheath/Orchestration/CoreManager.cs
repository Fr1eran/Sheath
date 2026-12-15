using Sheath.Core;

namespace Sheath.Orchestration;

internal sealed record CoreInstallPlan(
    ResolvedReleaseAsset Asset,
    SheathSettingsDto Settings,
    CoreManifestDto Manifest,
    bool AlreadyCached
)
{
    public bool PreferSystemCore => Settings.PreferSystemCore;
}

internal sealed record CoreInstallResult(
    string Version,
    bool AlreadyCached,
    bool PreferSystemCore,
    IReadOnlyList<string> PrunedVersions,
    IReadOnlyList<string> SkippedPruneVersions
);

internal sealed record CoreListEntry(
    string Version,
    string Sha256,
    DateTimeOffset InstalledAtUtc,
    bool IsCurrent,
    bool IsPrevious
);

internal sealed record CoreListResult(
    bool PreferSystemCore,
    LocatedCore? ExternalCore,
    IReadOnlyList<CoreListEntry> Entries
);

internal sealed record CoreUseResult(
    string? Version,
    bool PreferSystemCore,
    LocatedCore? ExternalCore = null
);

internal sealed record CoreCleanupResult(
    bool DryRun,
    IReadOnlyList<string> PlannedVersions,
    IReadOnlyList<string> RemovedVersions,
    IReadOnlyList<string> SkippedVersions
);

internal sealed class CoreManager(
    SheathPaths paths,
    CoreStore coreStore,
    SettingsStore settingsStore,
    CoreInspector inspector,
    CoreLocator? coreLocator = null,
    ServiceManifestStore? serviceManifestStore = null
)
{
    private readonly CoreLocator _coreLocator = coreLocator ?? new CoreLocator(paths);
    private readonly ServiceManifestStore _serviceManifestStore =
        serviceManifestStore ?? new ServiceManifestStore(paths);

    internal static string NormalizeVersion(string rawVersion) =>
        rawVersion.Trim().TrimStart('v', 'V');

    public async Task<CoreInstallResult> InstallAsync(
        GitHubReleaseClient releaseClient,
        string? rawVersion = null,
        bool prerelease = false,
        string? mirror = null,
        bool noMirror = false,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default
    )
    {
        SheathSettingsDto settings = await settingsStore.LoadAsync(ct);
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);

        CoreInstallResult? cached = await TryActivateCachedInstallAsync(
            rawVersion,
            settings,
            manifest,
            ct
        );
        if (cached is not null)
        {
            return cached;
        }

        CoreInstallPlan plan = await ResolveInstallReleaseAsync(
            releaseClient,
            rawVersion,
            prerelease,
            mirror,
            noMirror,
            settings,
            manifest,
            ct
        );

        return await ExecuteInstallAsync(releaseClient, plan, progress, ct);
    }

    internal Task<CoreInstallResult?> TryActivateCachedInstallAsync(
        string? rawVersion,
        CancellationToken ct = default
    ) => TryActivateCachedInstallAsync(rawVersion, settings: null, manifest: null, ct);

    private async Task<CoreInstallResult?> TryActivateCachedInstallAsync(
        string? rawVersion,
        SheathSettingsDto? settings,
        CoreManifestDto? manifest,
        CancellationToken ct
    )
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return null;
        }

        string normalizedVersion = NormalizeVersion(rawVersion);
        manifest ??= await coreStore.LoadManifestAsync(ct);
        if (!manifest.Versions.ContainsKey(normalizedVersion))
        {
            return null;
        }

        settings ??= await settingsStore.LoadAsync(ct);

        await coreStore.EnsureVersionIntegrityAsync(manifest, normalizedVersion, ct);
        IReadOnlyList<string> serviceProtected = await GetUserServiceProtectedVersionsAsync(ct);
        CorePruneResult pruneResult = await coreStore.ActivateAndPruneAsync(
            normalizedVersion,
            settings.MaxKeepVersions,
            serviceProtected,
            ct
        );

        return new CoreInstallResult(
            normalizedVersion,
            AlreadyCached: true,
            settings.PreferSystemCore,
            pruneResult.RemovedVersions,
            pruneResult.SkippedVersions
        );
    }

    internal Task<CoreInstallPlan> ResolveInstallReleaseAsync(
        GitHubReleaseClient releaseClient,
        string? rawVersion,
        bool prerelease = false,
        string? mirror = null,
        bool noMirror = false,
        CancellationToken ct = default
    ) =>
        ResolveInstallReleaseAsync(
            releaseClient,
            rawVersion,
            prerelease,
            mirror,
            noMirror,
            settings: null,
            manifest: null,
            ct
        );

    private async Task<CoreInstallPlan> ResolveInstallReleaseAsync(
        GitHubReleaseClient releaseClient,
        string? rawVersion,
        bool prerelease,
        string? mirror,
        bool noMirror,
        SheathSettingsDto? settings,
        CoreManifestDto? manifest,
        CancellationToken ct
    )
    {
        settings ??= await settingsStore.LoadAsync(ct);
        string? effectiveMirror = SettingsStore.ResolveEffectiveMirrorUrl(mirror, noMirror, settings);

        manifest ??= await coreStore.LoadManifestAsync(ct);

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
        }
        else
        {
            release = await releaseClient.GetLatestReleaseAsync(prerelease, ct);
        }

        ResolvedReleaseAsset asset = GitHubReleaseClient.ResolvePlatformAsset(release, effectiveMirror);
        bool alreadyCached = manifest.Versions.ContainsKey(asset.Version);

        return new CoreInstallPlan(
            asset,
            settings,
            manifest,
            alreadyCached
        );
    }

    internal async Task<CoreInstallResult> ExecuteInstallAsync(
        GitHubReleaseClient releaseClient,
        CoreInstallPlan plan,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default
    )
    {
        CorePruneResult pruneResult;
        IReadOnlyList<string> serviceProtected = await GetUserServiceProtectedVersionsAsync(ct);
        if (plan.AlreadyCached)
        {
            await coreStore.EnsureVersionIntegrityAsync(plan.Manifest, plan.Asset.Version, ct);
            pruneResult = await coreStore.ActivateAndPruneAsync(
                plan.Asset.Version,
                plan.Settings.MaxKeepVersions,
                serviceProtected,
                ct
            );
        }
        else
        {
            string sha256 = await DownloadExtractAndInspectAsync(
                releaseClient,
                plan.Asset,
                progress,
                ct
            );

            pruneResult = await coreStore.CommitInstallAsync(
                plan.Asset.Version,
                sha256,
                maxKeep: plan.Settings.MaxKeepVersions,
                serviceProtected,
                ct
            );
        }

        return new CoreInstallResult(
            plan.Asset.Version,
            plan.AlreadyCached,
            plan.Settings.PreferSystemCore,
            pruneResult.RemovedVersions,
            pruneResult.SkippedVersions
        );
    }

    public async Task<CoreListResult> ListAsync(CancellationToken ct = default)
    {
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        SheathSettingsDto settings = await settingsStore.LoadAsync(ct);
        LocatedCore? external = _coreLocator.LocateExternal();

        var entries = new List<CoreListEntry>();
        foreach (InstalledCoreEntry entry in manifest.Versions.Values
                     .OrderByDescending(static e => CoreVersion.Parse(e.Version)))
        {
            entries.Add(new CoreListEntry(
                entry.Version,
                entry.Sha256,
                entry.InstalledAtUtc,
                IsCurrent: MatchesVersion(manifest.CurrentVersion, entry.Version),
                IsPrevious: MatchesVersion(manifest.PreviousVersion, entry.Version)
            ));
        }

        return new CoreListResult(
            settings.PreferSystemCore,
            external,
            entries
        );
    }

    public async Task<CoreUseResult> UseAsync(
        string? rawVersion = null,
        bool previous = false,
        bool system = false,
        CancellationToken ct = default
    )
    {
        bool hasVersion = !string.IsNullOrWhiteSpace(rawVersion);
        int selectorCount = (hasVersion ? 1 : 0) + (previous ? 1 : 0) + (system ? 1 : 0);
        if (selectorCount != 1)
        {
            throw new ArgumentException(
                "Specify exactly one of version, previous, or system."
            );
        }

        if (system)
        {
            await settingsStore.SetPreferSystemCoreAsync(true, ct);
            LocatedCore? external = _coreLocator.LocateExternal();
            return new CoreUseResult(Version: null, PreferSystemCore: true, external);
        }

        if (previous)
        {
            string restoredVersion = await coreStore.ActivatePreviousAsync(ct);
            await settingsStore.SetPreferSystemCoreAsync(false, ct);
            return new CoreUseResult(restoredVersion, PreferSystemCore: false);
        }

        string normalizedVersion = NormalizeVersion(rawVersion!);
        CoreManifestDto manifest = await coreStore.LoadManifestAsync(ct);
        if (!manifest.Versions.ContainsKey(normalizedVersion))
        {
            throw new KeyNotFoundException($"Version '{normalizedVersion}' is not installed.");
        }

        await coreStore.ActivateAsync(normalizedVersion, ct);
        await settingsStore.SetPreferSystemCoreAsync(false, ct);
        return new CoreUseResult(normalizedVersion, PreferSystemCore: false);
    }

    public async Task<CoreCleanupResult> CleanupAsync(
        bool dryRun = false,
        CancellationToken ct = default
    )
    {
        IReadOnlyList<string> candidates = await coreStore.GetCleanupCandidatesAsync(ct);
        string? referencedVersion = await _serviceManifestStore.GetUserServiceCoreVersionAsync(ct);
        List<string> plannedCandidates = [];
        List<string> protectedByService = [];

        foreach (string candidate in candidates)
        {
            if (
                !string.IsNullOrWhiteSpace(referencedVersion)
                && string.Equals(candidate, referencedVersion, StringComparison.OrdinalIgnoreCase)
            )
            {
                protectedByService.Add(candidate);
            }
            else
            {
                plannedCandidates.Add(candidate);
            }
        }

        if (dryRun)
        {
            return new CoreCleanupResult(
                DryRun: true,
                PlannedVersions: plannedCandidates,
                RemovedVersions: [],
                SkippedVersions: protectedByService
            );
        }

        CorePruneResult result = await coreStore.CleanupAsync(protectedByService, ct);
        List<string> skipped = [.. result.SkippedVersions, .. protectedByService];
        List<string> planned = [.. result.RemovedVersions, .. skipped];
        return new CoreCleanupResult(
            DryRun: false,
            PlannedVersions: planned,
            RemovedVersions: result.RemovedVersions,
            SkippedVersions: skipped
        );
    }

    private async Task<IReadOnlyList<string>> GetUserServiceProtectedVersionsAsync(
        CancellationToken ct
    )
    {
        string? referenced = await _serviceManifestStore.GetUserServiceCoreVersionAsync(ct);
        return string.IsNullOrWhiteSpace(referenced) ? [] : [referenced];
    }

    private async Task<string> DownloadExtractAndInspectAsync(
        GitHubReleaseClient releaseClient,
        ResolvedReleaseAsset asset,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct
    )
    {
        string tempArchivePath = Path.Combine(
            Path.GetTempPath(),
            $"sheath-{Guid.NewGuid():N}-{asset.AssetName}"
        );
        string versionDir = paths.GetCoreVersionDir(asset.Version);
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

            SwapStagingDirectory(stagingDir, versionDir);
            return metadata.Sha256;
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

    private static bool MatchesVersion(string? left, string right) =>
        !string.IsNullOrWhiteSpace(left) && left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
