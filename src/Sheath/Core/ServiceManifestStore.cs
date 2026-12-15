using System.Text.Json;

namespace Sheath.Core;

internal sealed class ServiceManifestStore(SheathPaths paths)
{
    private static readonly UnixFileMode SystemManifestFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private static readonly UnixFileMode SystemLibDirectoryMode =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead
        | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead
        | UnixFileMode.OtherExecute;

    public async Task<ServiceManifestDto?> LoadAsync(
        ServiceScope scope,
        CancellationToken ct = default
    )
    {
        string manifestPath = paths.GetServiceManifestPath(scope);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        await using var stream = File.OpenRead(manifestPath);
        ServiceManifestDto manifest =
            await JsonSerializer.DeserializeAsync(
                stream,
                SheathJsonContext.Default.ServiceManifestDto,
                ct
            ) ?? throw new InvalidDataException("Service manifest file cannot be null.");

        if (manifest.SchemaVersion != SheathJsonContext.SupportedSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported service manifest schema version {manifest.SchemaVersion}. Expected {SheathJsonContext.SupportedSchemaVersion}."
            );
        }

        if (manifest.Scope != scope)
        {
            throw new InvalidDataException(
                $"Service manifest scope '{manifest.Scope}' does not match expected scope '{scope}'."
            );
        }

        return manifest;
    }

    public Task SaveAsync(
        ServiceManifestDto manifest,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (manifest.SchemaVersion != SheathJsonContext.SupportedSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported service manifest schema version {manifest.SchemaVersion}. Expected {SheathJsonContext.SupportedSchemaVersion}."
            );
        }

        string manifestPath = paths.GetServiceManifestPath(manifest.Scope);
        (UnixFileMode? fileMode, UnixFileMode? dirMode) = manifest.Scope switch
        {
            ServiceScope.System => ((UnixFileMode?)SystemManifestFileMode, (UnixFileMode?)SystemLibDirectoryMode),
            ServiceScope.User => ((UnixFileMode?)null, (UnixFileMode?)null),
            _ => throw new ArgumentOutOfRangeException(
                nameof(manifest),
                manifest.Scope,
                "Unsupported service scope."
            ),
        };

        return StoreHelper.SaveJsonAsync(
            manifestPath,
            manifest,
            SheathJsonContext.Default.ServiceManifestDto,
            fileMode,
            dirMode,
            ct
        );
    }

    public void Delete(ServiceScope scope)
    {
        string manifestPath = paths.GetServiceManifestPath(scope);
        if (File.Exists(manifestPath))
        {
            File.Delete(manifestPath);
        }
    }

    public async Task<string?> GetUserServiceCoreVersionAsync(CancellationToken ct = default)
    {
        ServiceManifestDto? manifest = await LoadAsync(ServiceScope.User, ct);
        return string.IsNullOrWhiteSpace(manifest?.CoreVersion) ? null : manifest.CoreVersion;
    }

    public async Task<bool> IsCoreVersionReferencedByUserServiceAsync(
        string version,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        string? referencedVersion = await GetUserServiceCoreVersionAsync(ct);
        return referencedVersion is not null
            && string.Equals(referencedVersion, version.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
