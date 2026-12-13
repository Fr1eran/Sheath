using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Sheath.Core;

internal sealed record ProfileStatusRecord(
    string Name,
    ProfileEntryDto Entry,
    bool IsActive,
    bool Exists,
    string FilePath
);

internal sealed class ProfileStore(SheathPaths paths, string coreId = SheathPaths.DefaultCoreId)
{
    internal const UnixFileMode ProfilesDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal const UnixFileMode ProfileFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private string ManifestPath => paths.GetProfilesManifestPath(coreId);

    public async Task<ProfilesManifestDto> LoadManifestAsync(CancellationToken ct = default)
    {
        if (!File.Exists(ManifestPath))
        {
            return new ProfilesManifestDto();
        }

        await using var stream = File.OpenRead(ManifestPath);
        var manifest =
            await JsonSerializer.DeserializeAsync(
                stream,
                SheathJsonContext.Default.ProfilesManifestDto,
                ct
            ) ?? throw new InvalidDataException("Profiles manifest file cannot be null.");

        if (manifest.SchemaVersion != SheathJsonContext.SupportedSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported profiles manifest schema version {manifest.SchemaVersion}. Expected {SheathJsonContext.SupportedSchemaVersion}."
            );
        }

        return manifest;
    }

    public async Task<ProfileEntryDto> ImportLocalAsync(
        string name,
        string sourceFilePath,
        bool overwrite = false,
        CancellationToken ct = default
    ) => (await ImportLocalWithStatusAsync(name, sourceFilePath, overwrite, ct)).Entry;

    internal Task<(ProfileEntryDto Entry, bool IsActive, bool AutoActivated)> ImportLocalWithStatusAsync(
        string name,
        string sourceFilePath,
        bool overwrite = false,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        string extension = ProfileName.NormalizeExtension(sourceFilePath);
        return SaveFromFileAsync(
            name,
            sourceFilePath,
            remote: null,
            extension,
            overwrite,
            ct
        );
    }

    public async Task<ProfileEntryDto> SaveRemoteAsync(
        string name,
        string stagingFilePath,
        string sourceUrl,
        string? extension = null,
        bool overwrite = false,
        CancellationToken ct = default
    ) => (await SaveRemoteWithStatusAsync(name, stagingFilePath, sourceUrl, extension, overwrite, ct)).Entry;

    internal Task<(ProfileEntryDto Entry, bool IsActive, bool AutoActivated)> SaveRemoteWithStatusAsync(
        string name,
        string stagingFilePath,
        string sourceUrl,
        string? extension = null,
        bool overwrite = false,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceUrl);
        string normalizedExtension = ProfileName.NormalizeExtension(extension ?? stagingFilePath);
        return SaveFromFileAsync(
            name,
            stagingFilePath,
            new ProfileRemoteMetadataDto(sourceUrl, DateTimeOffset.UtcNow),
            normalizedExtension,
            overwrite,
            ct
        );
    }

    public async Task<IReadOnlyList<ProfileStatusRecord>> ListAsync(CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(ct);

        return
        [
            .. manifest
                .Profiles.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => BuildStatusRecord(kv.Key, kv.Value, manifest.ActiveProfile))
        ];
    }

    public async Task<ProfileStatusRecord> GetAsync(string name, CancellationToken ct = default)
    {
        string validatedName = ProfileName.Validate(name);
        var manifest = await LoadManifestAsync(ct);
        if (!TryFindEntry(manifest, validatedName, out string? canonicalName, out ProfileEntryDto? entry))
        {
            throw new KeyNotFoundException($"Profile '{validatedName}' does not exist.");
        }

        ProfileStatusRecord record = BuildStatusRecord(canonicalName, entry, manifest.ActiveProfile);
        if (!record.Exists)
        {
            throw new FileNotFoundException(
                $"Profile '{canonicalName}' config file is missing on disk.",
                record.FilePath
            );
        }

        return record;
    }

    public async Task<ProfileStatusRecord?> ResolveActiveAsync(CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(ct);
        if (string.IsNullOrWhiteSpace(manifest.ActiveProfile))
        {
            return null;
        }

        if (!TryFindEntry(manifest, manifest.ActiveProfile, out string? canonicalName, out ProfileEntryDto? entry))
        {
            throw new InvalidDataException(
                $"Active profile '{manifest.ActiveProfile}' in profiles manifest does not exist."
            );
        }

        ProfileStatusRecord record = BuildStatusRecord(canonicalName, entry, canonicalName);
        if (!record.Exists)
        {
            throw new FileNotFoundException(
                $"Active profile '{canonicalName}' config file is missing on disk.",
                record.FilePath
            );
        }

        return record;
    }

    public async Task<(string Name, ProfileEntryDto Entry)> SetActiveAsync(
        string name,
        CancellationToken ct = default
    )
    {
        string validatedName = ProfileName.Validate(name);
        var manifest = await LoadManifestAsync(ct);
        if (!TryFindEntry(manifest, validatedName, out string? canonicalName, out ProfileEntryDto? entry))
        {
            throw new KeyNotFoundException($"Profile '{validatedName}' does not exist.");
        }

        string filePath = paths.GetProfileFilePath(entry.FileName, coreId);
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException(
                $"Cannot activate profile '{canonicalName}' because its config file is missing on disk.",
                filePath
            );
        }

        manifest.ActiveProfile = canonicalName;
        await SaveManifestAsync(manifest, ct);
        return (canonicalName, entry);
    }

    public async Task<(string Name, ProfileEntryDto Entry, bool WasActive)> RemoveAsync(
        string name,
        CancellationToken ct = default
    )
    {
        string validatedName = ProfileName.Validate(name);
        var manifest = await LoadManifestAsync(ct);
        if (!TryFindEntry(manifest, validatedName, out string? canonicalName, out ProfileEntryDto? entry))
        {
            throw new KeyNotFoundException($"Profile '{validatedName}' does not exist.");
        }

        string filePath = paths.GetProfileFilePath(entry.FileName, coreId);

        manifest.Profiles.Remove(canonicalName);
        bool wasActive = string.Equals(manifest.ActiveProfile, canonicalName, StringComparison.OrdinalIgnoreCase);
        if (wasActive)
        {
            manifest.ActiveProfile = null;
        }

        await SaveManifestAsync(manifest, ct);
        StoreHelper.TryDeleteFile(filePath);
        return (canonicalName, entry, wasActive);
    }

    internal async Task<ProfileStatusRecord> FindRecordAsync(string name, CancellationToken ct = default)
    {
        string validatedName = ProfileName.Validate(name);
        var manifest = await LoadManifestAsync(ct);
        if (!TryFindEntry(manifest, validatedName, out string? canonicalName, out ProfileEntryDto? entry))
        {
            throw new KeyNotFoundException($"Profile '{validatedName}' does not exist.");
        }

        return BuildStatusRecord(canonicalName, entry, manifest.ActiveProfile);
    }

    private async Task<(ProfileEntryDto Entry, bool IsActive, bool AutoActivated)> SaveFromFileAsync(
        string name,
        string sourceFilePath,
        ProfileRemoteMetadataDto? remote,
        string extension,
        bool overwrite,
        CancellationToken ct
    )
    {
        string validatedName = ProfileName.Validate(name);
        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Source profile config file does not exist.", sourceFilePath);
        }

        var manifest = await LoadManifestAsync(ct);

        bool hasActiveConfigured = !string.IsNullOrWhiteSpace(manifest.ActiveProfile);
        bool wasActive = string.Equals(
            manifest.ActiveProfile,
            validatedName,
            StringComparison.OrdinalIgnoreCase
        );

        ProfileEntryDto? existing = EnsureWritableTarget(
            manifest,
            validatedName,
            extension,
            overwrite
        );

        string fileName = $"{validatedName}{extension}";
        string destinationPath = paths.GetProfileFilePath(fileName, coreId);

        StoreHelper.CopyReplace(
            sourceFilePath,
            destinationPath,
            ProfileFileMode,
            ProfilesDirectoryMode
        );

        var entry = new ProfileEntryDto(fileName, remote);

        // Remove first so dictionary key reflects canonical casing when overwriting with changed case.
        manifest.Profiles.Remove(validatedName);
        manifest.Profiles[validatedName] = entry;

        bool autoActivated = !hasActiveConfigured;
        bool isActive = autoActivated || wasActive;
        if (isActive)
        {
            manifest.ActiveProfile = validatedName;
        }

        await SaveManifestAsync(manifest, ct);

        if (existing is not null)
        {
            DeleteSupersededFileIfNeeded(existing.FileName, fileName);
        }

        return (entry, isActive, autoActivated);
    }

    private void DeleteSupersededFileIfNeeded(string oldFileName, string newFileName)
    {
        // Linux filesystems are case-sensitive, whereas Windows/macOS treat case-only renames as the same file.
        StringComparison comparison = OperatingSystem.IsLinux()
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        if (!oldFileName.Equals(newFileName, comparison))
        {
            StoreHelper.TryDeleteFile(paths.GetProfileFilePath(oldFileName, coreId));
        }
    }

    private ProfileStatusRecord BuildStatusRecord(
        string name,
        ProfileEntryDto entry,
        string? effectiveActive
    )
    {
        string filePath = paths.GetProfileFilePath(entry.FileName, coreId);
        bool exists = File.Exists(filePath);
        bool isActive =
            effectiveActive is not null
            && name.Equals(effectiveActive, StringComparison.OrdinalIgnoreCase);

        return new ProfileStatusRecord(name, entry, isActive, exists, filePath);
    }

    internal ProfileEntryDto? EnsureWritableTarget(
        ProfilesManifestDto manifest,
        string validatedName,
        string extension,
        bool overwrite
    )
    {
        ProfileEntryDto? existing = TryFindEntry(
            manifest,
            validatedName,
            out string? existingKey,
            out ProfileEntryDto? found
        )
            ? found
            : null;

        if (!overwrite)
        {
            if (existing is not null)
            {
                throw new InvalidOperationException(
                    $"Profile '{existingKey}' already exists. Pass '--force' to replace it."
                );
            }

            string fileName = $"{validatedName}{extension}";
            if (File.Exists(paths.GetProfileFilePath(fileName, coreId)))
            {
                throw new InvalidOperationException(
                    $"An unmanaged file '{fileName}' already exists on disk. Pass '--force' to replace it."
                );
            }
        }

        return existing;
    }

    internal static bool TryFindEntry(
        ProfilesManifestDto manifest,
        string? targetName,
        [NotNullWhen(true)] out string? canonicalName,
        [NotNullWhen(true)] out ProfileEntryDto? entry
    )
    {
        if (!string.IsNullOrWhiteSpace(targetName))
        {
            foreach (var (key, value) in manifest.Profiles)
            {
                if (key.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    canonicalName = key;
                    entry = value;
                    return true;
                }
            }
        }

        canonicalName = null;
        entry = null;
        return false;
    }

    private Task SaveManifestAsync(ProfilesManifestDto manifest, CancellationToken ct) =>
        StoreHelper.SaveJsonAsync(
            ManifestPath,
            manifest,
            SheathJsonContext.Default.ProfilesManifestDto,
            ProfileFileMode,
            ProfilesDirectoryMode,
            ct
        );
}