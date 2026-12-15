using System.Text.Json;

namespace Sheath.Core;

internal sealed record CorePruneResult(
    IReadOnlyList<string> RemovedVersions,
    IReadOnlyList<string> SkippedVersions
);

internal sealed class CoreStore(SheathPaths paths)
{
    private string ManifestPath => paths.CoreManifestPath;

    public async Task<CoreManifestDto> LoadManifestAsync(CancellationToken ct = default)
    {
        if (!File.Exists(ManifestPath))
        {
            return new CoreManifestDto();
        }

        await using var stream = File.OpenRead(ManifestPath);
        var manifest = await JsonSerializer.DeserializeAsync(
            stream,
            SheathJsonContext.Default.CoreManifestDto,
            ct
        ) ?? throw new InvalidDataException("Core manifest file cannot be null.");

        if (manifest.SchemaVersion != SheathJsonContext.SupportedSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported core manifest schema version {manifest.SchemaVersion}. Expected {SheathJsonContext.SupportedSchemaVersion}."
            );
        }

        return manifest;
    }

    /// <summary>
    /// Switch the installed version to the currently active version,
    /// retaining the old version under <see cref="CoreManifestDto.PreviousVersion"/>
    /// for downgrading.
    /// </summary>
    public async Task ActivateAsync(
        string version,
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        await ActivateInMemoryAsync(manifest, version, ct);
        await SaveManifestAsync(manifest, ct);
    }

    /// <summary>
    /// Atomically registers a newly installed version, activates it,
    /// and prunes excess old versions in a single manifest load and save cycle.
    /// </summary>
    public async Task<CorePruneResult> CommitInstallAsync(
        string version,
        string sha256,
        int maxKeep = SheathSettingsDto.DefaultMaxKeepVersions,
        IEnumerable<string>? additionalProtectedVersions = null,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxKeep);

        var manifest = await LoadManifestAsync(ct);
        RegisterInMemory(manifest, version, sha256);
        await ActivateInMemoryAsync(manifest, version, ct);
        CorePruneResult pruneResult = PruneInMemory(manifest, maxKeep, additionalProtectedVersions);
        await SaveManifestAsync(manifest, ct);
        return pruneResult;
    }

    /// <summary>
    /// Activates an already-registered version and prunes excess old versions
    /// in a single manifest load and save cycle.
    /// </summary>
    public async Task<CorePruneResult> ActivateAndPruneAsync(
        string version,
        int maxKeep = SheathSettingsDto.DefaultMaxKeepVersions,
        IEnumerable<string>? additionalProtectedVersions = null,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxKeep);

        var manifest = await LoadManifestAsync(ct);
        await ActivateInMemoryAsync(manifest, version, ct);
        CorePruneResult pruneResult = PruneInMemory(manifest, maxKeep, additionalProtectedVersions);
        await SaveManifestAsync(manifest, ct);
        return pruneResult;
    }

    public async Task<string> ActivatePreviousAsync(CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(ct);
        if (string.IsNullOrWhiteSpace(manifest.PreviousVersion))
        {
            throw new InvalidOperationException(
                "There is no record of a previous version to roll back to"
            );
        }

        var previous = manifest.PreviousVersion;
        await ActivateInMemoryAsync(manifest, previous, ct);
        await SaveManifestAsync(manifest, ct);
        return previous;
    }

    public async Task<IReadOnlyList<string>> GetCleanupCandidatesAsync(
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        var protectedVersions = BuildProtectedSet(manifest.CurrentVersion);
        return [
            .. manifest.Versions
                .Where(kv => !IsProtected(kv, protectedVersions))
                .Select(kv => kv.Value.Version),
        ];
    }

    public Task<CorePruneResult> CleanupAsync(CancellationToken ct = default) =>
        CleanupAsync(additionalProtectedVersions: null, ct);

    public async Task<CorePruneResult> CleanupAsync(
        IEnumerable<string>? additionalProtectedVersions,
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        var protectedVersions = BuildProtectedSet(manifest.CurrentVersion);
        if (additionalProtectedVersions is not null)
        {
            foreach (string version in additionalProtectedVersions)
            {
                if (!string.IsNullOrWhiteSpace(version))
                {
                    protectedVersions.Add(version);
                }
            }
        }

        List<KeyValuePair<string, InstalledCoreEntry>> targets =
        [
            .. manifest.Versions.Where(kv => !IsProtected(kv, protectedVersions)),
        ];

        CorePruneResult result = RemoveEntries(manifest, targets);
        bool clearedPrevious = false;
        if (manifest.PreviousVersion is { } prev && !manifest.Versions.ContainsKey(prev))
        {
            manifest.PreviousVersion = null;
            clearedPrevious = true;
        }

        if (result.RemovedVersions.Count > 0 || clearedPrevious)
        {
            await SaveManifestAsync(manifest, ct);
        }

        return result;
    }

    public async Task<string> EnsureVersionIntegrityAsync(
        CoreManifestDto manifest,
        string version,
        CancellationToken ct = default
    )
    {
        if (!manifest.Versions.TryGetValue(version, out InstalledCoreEntry? entry))
        {
            throw new KeyNotFoundException(
                $"Version {version} is not recorded in core manifest."
            );
        }

        var binaryPath = paths.GetCoreVersionBinaryPath(entry.Version);
        var actualSha = await CoreInspector.ComputeSha256Async(binaryPath, ct);
        if (!actualSha.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Version {entry.Version} SHA-256 checksum error. record: {entry.Sha256} actual: {actualSha}"
            );
        }

        return binaryPath;
    }

    private static void RegisterInMemory(
        CoreManifestDto manifest,
        string version,
        string sha256
    ) =>
        manifest.Versions[version] = new InstalledCoreEntry(
            version,
            sha256,
            DateTimeOffset.UtcNow
        );

    private async Task ActivateInMemoryAsync(
        CoreManifestDto manifest,
        string version,
        CancellationToken ct
    )
    {
        _ = await EnsureVersionIntegrityAsync(manifest, version, ct);

        if (
            !string.IsNullOrWhiteSpace(manifest.CurrentVersion)
            && !manifest.CurrentVersion.Equals(version, StringComparison.OrdinalIgnoreCase)
        )
        {
            manifest.PreviousVersion = manifest.CurrentVersion;
        }

        manifest.CurrentVersion = version;
    }

    private CorePruneResult PruneInMemory(
        CoreManifestDto manifest,
        int maxKeep,
        IEnumerable<string>? additionalProtectedVersions = null
    )
    {
        var protectedVersions = BuildProtectedSet(
            manifest.CurrentVersion,
            manifest.PreviousVersion
        );
        if (additionalProtectedVersions is not null)
        {
            foreach (string version in additionalProtectedVersions)
            {
                if (!string.IsNullOrWhiteSpace(version))
                {
                    protectedVersions.Add(version);
                }
            }
        }

        var protectedCount = manifest.Versions.Count(kv =>
            IsProtected(kv, protectedVersions)
        );
        var keepUnprotected = Math.Max(0, maxKeep - protectedCount);

        List<KeyValuePair<string, InstalledCoreEntry>> excess =
        [
            .. manifest
                .Versions.Where(kv => !IsProtected(kv, protectedVersions))
                .OrderByDescending(kv => kv.Value.InstalledAtUtc)
                .Skip(keepUnprotected),
        ];

        return RemoveEntries(manifest, excess);
    }

    private Task SaveManifestAsync(CoreManifestDto manifest, CancellationToken ct) =>
        StoreHelper.SaveJsonAsync(
            ManifestPath,
            manifest,
            SheathJsonContext.Default.CoreManifestDto,
            ct: ct
        );

    private CorePruneResult RemoveEntries(
        CoreManifestDto manifest,
        List<KeyValuePair<string, InstalledCoreEntry>> entries
    )
    {
        var removed = new List<string>(entries.Count);
        var skipped = new List<string>();
        foreach (var (key, entry) in entries)
        {
            var versionDir = paths.GetCoreVersionDir(entry.Version);
            if (!StoreHelper.TryDeleteDirectory(versionDir))
            {
                skipped.Add(entry.Version);
                continue;
            }

            manifest.Versions.Remove(key);
            removed.Add(entry.Version);
        }

        return new CorePruneResult(removed, skipped);
    }

    private static HashSet<string> BuildProtectedSet(params string?[] versions)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in versions)
        {
            if (!string.IsNullOrWhiteSpace(version))
            {
                set.Add(version);
            }
        }

        return set;
    }

    private static bool IsProtected(
        KeyValuePair<string, InstalledCoreEntry> entry,
        HashSet<string> protectedVersions
    ) => protectedVersions.Contains(entry.Key) || protectedVersions.Contains(entry.Value.Version);
}
