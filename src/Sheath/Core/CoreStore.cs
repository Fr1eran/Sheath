using System.Text.Json;

namespace Sheath.Core;

internal sealed class CoreStore(SheathPaths paths, string coreId = SheathPaths.DefaultCoreId)
{
    private string ManifestPath => paths.GetCoreManifestPath(coreId);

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

    public async Task RegisterInstalledAsync(
        CoreChannel channel,
        string version,
        string sha256,
        Dictionary<string, string>? companionSha256 = null,
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);
        RegisterInMemory(channelManifest, version, sha256, companionSha256);
        await SaveManifestAsync(manifest, ct);
    }

    internal static async Task<Dictionary<string, string>?> ComputeCompanionLibraryHashesAsync(
        string versionDir,
        CancellationToken ct = default
    )
    {
        Dictionary<string, string>? hashes = null;
        foreach (var filePath in Directory.EnumerateFiles(versionDir, "*", SearchOption.AllDirectories))
        {
            if (!IsDynamicLibrary(filePath))
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(versionDir, filePath).Replace('\\', '/');
            hashes ??= new Dictionary<string, string>(StringComparer.Ordinal);
            hashes[relativePath] = await CoreInspector.ComputeSha256Async(filePath, ct);
        }

        return hashes;
    }

    /// <summary>
    /// Switch the installed version in <paramref name="channel"/> to the currently active version,
    /// retaining the old version under <see cref="ChannelManifestDto.PreviousVersion"/>
    /// for downgrading.
    /// </summary>
    public async Task ActivateAsync(
        CoreChannel channel,
        string version,
        bool switchActiveChannel = false,
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);
        await ActivateInMemoryAsync(manifest, channel, channelManifest, version, switchActiveChannel, ct);
        await SaveManifestAsync(manifest, ct);
    }

    /// <summary>
    /// Atomically registers a newly installed version, activates it on <paramref name="channel"/>,
    /// and prunes excess old versions in a single manifest load and save cycle.
    /// </summary>
    public async Task<IReadOnlyList<string>> CommitInstallAsync(
        CoreChannel channel,
        string version,
        string sha256,
        Dictionary<string, string>? companionSha256 = null,
        bool switchActiveChannel = false,
        int maxKeep = CoreSettingsDto.DefaultMaxKeepVersions,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxKeep);

        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);
        RegisterInMemory(channelManifest, version, sha256, companionSha256);
        await ActivateInMemoryAsync(manifest, channel, channelManifest, version, switchActiveChannel, ct);
        List<string> removed = PruneInMemory(channel, channelManifest, maxKeep);
        await SaveManifestAsync(manifest, ct);
        return removed;
    }

    /// <summary>
    /// Activates an already-registered version on <paramref name="channel"/> and prunes excess old versions
    /// in a single manifest load and save cycle.
    /// </summary>
    public async Task<IReadOnlyList<string>> ActivateAndPruneAsync(
        CoreChannel channel,
        string version,
        bool switchActiveChannel = false,
        int maxKeep = CoreSettingsDto.DefaultMaxKeepVersions,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxKeep);

        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);
        await ActivateInMemoryAsync(manifest, channel, channelManifest, version, switchActiveChannel, ct);
        List<string> removed = PruneInMemory(channel, channelManifest, maxKeep);
        await SaveManifestAsync(manifest, ct);
        return removed;
    }

    /// <summary>
    /// Registers a newly installed version and stages it as pending in a single manifest load and save cycle.
    /// </summary>
    public async Task RegisterAndStagePendingAsync(
        CoreChannel channel,
        string version,
        string sha256,
        Dictionary<string, string>? companionSha256 = null,
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);
        RegisterInMemory(channelManifest, version, sha256, companionSha256);
        _ = await EnsureVersionIntegrityAsync(channel, channelManifest, version, ct);
        channelManifest.PendingVersion = version;
        await SaveManifestAsync(manifest, ct);
    }

    /// <summary>
    /// Mark <paramref name="version"/> in <paramref name="channel"/> as pending
    /// so it will be applied before the next user-mode launch or service pin.
    /// </summary>
    public async Task StagePendingAsync(
        CoreChannel channel,
        string version,
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);
        _ = await EnsureVersionIntegrityAsync(channel, channelManifest, version, ct);
        channelManifest.PendingVersion = version;
        await SaveManifestAsync(manifest, ct);
    }

    /// <summary>
    /// Apply any pending upgrade for <paramref name="channel"/>.
    /// If the pending entry is missing or corrupt, safely clears <see cref="ChannelManifestDto.PendingVersion"/>
    /// and returns a warning instead of throwing.
    /// </summary>
    public async Task<(string? AppliedVersion, string? Warning)> ApplyPendingIfAnyAsync(
        CoreChannel channel,
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);
        if (string.IsNullOrWhiteSpace(channelManifest.PendingVersion))
        {
            return (null, null);
        }

        var pending = channelManifest.PendingVersion;
        try
        {
            await ActivateAsync(channel, pending, ct: ct);
            return (pending, null);
        }
        catch (Exception ex)
            when (ex
                      is KeyNotFoundException
                      or FileNotFoundException
                      or DirectoryNotFoundException
                      or InvalidDataException)
        {
            channelManifest.PendingVersion = null;
            await SaveManifestAsync(manifest, ct);
            return (null, $"Cleared invalid pending version '{pending}': {ex.Message}");
        }
    }

    public async Task<string> DowngradeAsync(
        CoreChannel channel,
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);
        if (string.IsNullOrWhiteSpace(channelManifest.PreviousVersion))
        {
            throw new InvalidOperationException(
                "There is no record of a previous version to roll back to"
            );
        }

        var previous = channelManifest.PreviousVersion;
        await ActivateAsync(channel, previous, ct: ct);
        return previous;
    }

    public async Task<IReadOnlyList<string>> PruneChannelAsync(
        CoreChannel channel,
        int maxKeep = CoreSettingsDto.DefaultMaxKeepVersions,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxKeep);

        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);

        List<string> removed = PruneInMemory(channel, channelManifest, maxKeep);
        if (removed.Count > 0)
        {
            await SaveManifestAsync(manifest, ct);
        }

        return removed;
    }

    public async Task<IReadOnlyList<string>> CleanupChannelAsync(
        CoreChannel channel,
        bool dryRun = false,
        CancellationToken ct = default
    )
    {
        var manifest = await LoadManifestAsync(ct);
        var channelManifest = manifest.GetChannel(channel);

        var protectedVersions = BuildProtectedSet(
            channelManifest.CurrentVersion,
            channelManifest.PendingVersion
        );

        List<KeyValuePair<string, InstalledCoreEntry>> targets =
        [
            .. channelManifest.Versions.Where(kv => !IsProtected(kv, protectedVersions)),
        ];

        if (dryRun)
        {
            return [.. targets.Select(kv => kv.Value.Version)];
        }

        List<string> removed = RemoveEntries(channel, channelManifest, targets);
        bool clearedPrevious = false;
        if (channelManifest.PreviousVersion is { } prev && !channelManifest.Versions.ContainsKey(prev))
        {
            channelManifest.PreviousVersion = null;
            clearedPrevious = true;
        }

        if (removed.Count > 0 || clearedPrevious)
        {
            await SaveManifestAsync(manifest, ct);
        }

        return removed;
    }

    public static CoreChannel? FindChannelForVersion(CoreManifestDto manifest, string version)
    {
        var otherChannel =
            manifest.ActiveChannel == CoreChannel.Stable
                ? CoreChannel.Unstable
                : CoreChannel.Stable;

        if (manifest.GetChannel(manifest.ActiveChannel).Versions.ContainsKey(version))
        {
            return manifest.ActiveChannel;
        }

        return manifest.GetChannel(otherChannel).Versions.ContainsKey(version)
            ? otherChannel
            : null;
    }

    public async Task<string> EnsureVersionIntegrityAsync(
        CoreChannel channel,
        ChannelManifestDto channelManifest,
        string version,
        CancellationToken ct = default
    )
    {
        if (!channelManifest.Versions.TryGetValue(version, out InstalledCoreEntry? entry))
        {
            throw new KeyNotFoundException(
                $"Version {version} is not recorded in channel {SheathPaths.GetChannelFolderName(channel)}"
            );
        }

        var binaryPath = paths.GetChannelVersionBinaryPath(channel, entry.Version, coreId);
        var actualSha = await CoreInspector.ComputeSha256Async(binaryPath, ct);
        if (!actualSha.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Version {entry.Version} SHA-256 checksum error. record: {entry.Sha256} actual: {actualSha}"
            );
        }

        if (entry.CompanionSha256 is { Count: > 0 } companions)
        {
            var versionDir = paths.GetChannelVersionDir(channel, entry.Version, coreId);
            foreach (var (relativePath, expectedSha) in companions)
            {
                var companionPath = ResolveCompanionPath(versionDir, relativePath);
                var actualCompanionSha = await CoreInspector.ComputeSha256Async(companionPath, ct);
                if (!actualCompanionSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Companion library '{relativePath}' for version {entry.Version} SHA-256 checksum error. record: {expectedSha} actual: {actualCompanionSha}"
                    );
                }
            }
        }

        return binaryPath;
    }

    private static void RegisterInMemory(
        ChannelManifestDto channelManifest,
        string version,
        string sha256,
        Dictionary<string, string>? companionSha256
    ) =>
        channelManifest.Versions[version] = new InstalledCoreEntry(
            version,
            sha256,
            DateTimeOffset.UtcNow,
            companionSha256 is { Count: > 0 } ? companionSha256 : null
        );

    private async Task ActivateInMemoryAsync(
        CoreManifestDto manifest,
        CoreChannel channel,
        ChannelManifestDto channelManifest,
        string version,
        bool switchActiveChannel,
        CancellationToken ct
    )
    {
        _ = await EnsureVersionIntegrityAsync(channel, channelManifest, version, ct);

        var linkPath = paths.GetChannelCurrentDir(channel, coreId);
        var targetDir = paths.GetChannelVersionDir(channel, version, coreId);
        DirectoryLink.ReplaceLink(linkPath, targetDir);

        bool isFirstInstall =
            string.IsNullOrWhiteSpace(manifest.Stable.CurrentVersion)
            && string.IsNullOrWhiteSpace(manifest.Unstable.CurrentVersion);

        if (
            !string.IsNullOrWhiteSpace(channelManifest.CurrentVersion)
            && !channelManifest.CurrentVersion.Equals(version, StringComparison.OrdinalIgnoreCase)
        )
        {
            channelManifest.PreviousVersion = channelManifest.CurrentVersion;
        }

        channelManifest.CurrentVersion = version;
        if (string.Equals(channelManifest.PendingVersion, version, StringComparison.OrdinalIgnoreCase))
        {
            channelManifest.PendingVersion = null;
        }

        if (switchActiveChannel || isFirstInstall)
        {
            manifest.ActiveChannel = channel;
        }
    }

    private List<string> PruneInMemory(
        CoreChannel channel,
        ChannelManifestDto channelManifest,
        int maxKeep
    )
    {
        var protectedVersions = BuildProtectedSet(
            channelManifest.CurrentVersion,
            channelManifest.PreviousVersion,
            channelManifest.PendingVersion
        );

        var protectedCount = channelManifest.Versions.Count(kv =>
            IsProtected(kv, protectedVersions)
        );
        var keepUnprotected = Math.Max(0, maxKeep - protectedCount);

        List<KeyValuePair<string, InstalledCoreEntry>> excess =
        [
            .. channelManifest
                .Versions.Where(kv => !IsProtected(kv, protectedVersions))
                .OrderByDescending(kv => kv.Value.InstalledAtUtc)
                .Skip(keepUnprotected),
        ];

        return RemoveEntries(channel, channelManifest, excess);
    }

    private Task SaveManifestAsync(CoreManifestDto manifest, CancellationToken ct) =>
        StoreHelper.SaveJsonAsync(
            ManifestPath,
            manifest,
            SheathJsonContext.Default.CoreManifestDto,
            ct: ct
        );

    private List<string> RemoveEntries(
        CoreChannel channel,
        ChannelManifestDto channelManifest,
        List<KeyValuePair<string, InstalledCoreEntry>> entries
    )
    {
        var removed = new List<string>(entries.Count);
        foreach (var (key, entry) in entries)
        {
            var versionDir = paths.GetChannelVersionDir(channel, entry.Version, coreId);
            if (!StoreHelper.TryDeleteDirectory(versionDir))
            {
                continue;
            }

            channelManifest.Versions.Remove(key);
            removed.Add(entry.Version);
        }

        return removed;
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

    private static bool IsDynamicLibrary(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return ext.Equals(".so", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".dylib", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveCompanionPath(string versionDir, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException($"Invalid companion library path '{relativePath}'.");
        }

        var normalizedRelative = relativePath.Replace('\\', Path.DirectorySeparatorChar);
        var baseDir =
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(versionDir))
            + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(normalizedRelative, baseDir);

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(baseDir, comparison) || fullPath.Length == baseDir.Length)
        {
            throw new InvalidDataException(
                $"Companion library path '{relativePath}' escapes version directory."
            );
        }

        return fullPath;
    }
}