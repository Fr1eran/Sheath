using System.Text.Json;

namespace Sheath.Core;

internal enum CoreApplyOutcome
{
    Activated,
    StageDueToFileLock
}

internal sealed class CoreStore(SheathPaths paths)
{
    public async Task<CoreManifestDto> LoadManifestAsync(CancellationToken ct = default)
    {
        if (!File.Exists(paths.CoresManifestPath))
        {
            return new CoreManifestDto();
        }

        await using var stream = File.OpenRead(paths.CoresManifestPath);
        return await JsonSerializer.DeserializeAsync(
            stream,
            SheathJsonContext.Default.CoreManifestDto,
            ct
        ) ?? new CoreManifestDto();
    }

    public async Task RegisterInstalledAsync(string version, string sha256, CancellationToken ct)
    {
        var manifest = await LoadManifestAsync(ct);
        manifest.Versions[version] = new InstalledCoreEntry(version, sha256, DateTimeOffset.UtcNow);
        await StoreHelper.SaveJsonAsync(
            paths.CoresManifestPath, manifest, SheathJsonContext.Default.CoreManifestDto, ct
        );
    }

    /// <summary>
    /// Switch the installed version to the currently active version,
    /// meanwhile retain the old version under "PreviousVersion"
    /// for downgrading. If the core is locked by running process on
    /// Windows, it will be automatically sustained under "PendingVersion"
    /// </summary>
    /// <param name="version"></param>
    /// <param name="ct"></param>
    /// <returns></returns>
    public async Task<CoreApplyOutcome> ActivateAsync(string version, CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(ct);
        var sourceBinary = await EnsureVersionIntegrityAsync(manifest, version, ct);

        if (!StoreHelper.TryCopyReplace(sourceBinary, paths.CurrentCoreBinaryPath))
        {
            manifest.PendingVersion = version;
            await StoreHelper.SaveJsonAsync(
                paths.CoresManifestPath, manifest, SheathJsonContext.Default.CoreManifestDto, ct
            );
            return CoreApplyOutcome.StageDueToFileLock;
        }

        if (!string.IsNullOrWhiteSpace(manifest.CurrentVersion)
            && !manifest.CurrentVersion.Equals(version, StringComparison.OrdinalIgnoreCase))
        {
            manifest.PreviousVersion = manifest.CurrentVersion;
        }

        manifest.CurrentVersion = version;
        manifest.PendingVersion = null;

        await StoreHelper.SaveJsonAsync(
            paths.CoresManifestPath, manifest, SheathJsonContext.Default.CoreManifestDto, ct
        );
        return CoreApplyOutcome.Activated;
    }

    /// <summary>
    /// If user chooses not to replace the version
    /// during an upgrade, it is marked as "PendingVersion"
    /// and will be automatically upgraded the next time
    /// the application is launched.
    /// </summary>
    /// <param name="version"></param>
    /// <param name="ct"></param>
    public async Task StagePendingAsync(string version, CancellationToken ct = default)
    {
        CoreManifestDto manifest = await LoadManifestAsync(ct);
        await EnsureVersionIntegrityAsync(manifest, version, ct);
        manifest.PendingVersion = version;
        await StoreHelper.SaveJsonAsync(
            paths.CoresManifestPath, manifest, SheathJsonContext.Default.CoreManifestDto, ct
        );
    }

    /// <summary>
    /// Check for any pending upgrades. If found,
    /// automatically replace the current version
    /// before startup and back up the old version
    /// </summary>
    /// <param name="ct"></param>
    /// <returns></returns>
    public async Task<string?> ApplyPendingIfAnyAsync(CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(ct);
        if (string.IsNullOrWhiteSpace(manifest.PendingVersion))
        {
            return null;
        }

        var pending = manifest.PendingVersion;
        var outcome = await ActivateAsync(pending, ct);
        return outcome == CoreApplyOutcome.Activated ? pending : null;
    }

    public async Task<(string RestoredVersion, CoreApplyOutcome Outcome)> DowngradeAsync(
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        if (string.IsNullOrWhiteSpace(manifest.PreviousVersion))
        {
            throw new InvalidOperationException("There is no record of a previous version to roll back to");
        }

        var previous = manifest.PreviousVersion;
        var outcome = await ActivateAsync(previous, ct);
        return (previous, outcome);
    }

    public async Task<string> EnsureVersionIntegrityAsync(
        CoreManifestDto manifest,
        string version,
        CancellationToken ct = default
    )
    {
        if (!manifest.Versions.TryGetValue(version, out var entry))
        {
            throw new KeyNotFoundException($"Version {version} is not recorded in the local cache");
        }

        var binaryPath = paths.GetCoreVersionBinaryPath(version);
        if (!File.Exists(binaryPath))
        {
            throw new FileNotFoundException($"Missing core file: {binaryPath}", binaryPath);
        }

        var actualSha = await CoreInspector.ComputeSha256Async(binaryPath, ct);
        if (!actualSha.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Version {version} SHA-256 checksum error. record: {entry.Sha256} actual: {actualSha}");
        }

        return binaryPath;
    }
}