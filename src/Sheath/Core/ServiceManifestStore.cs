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

    public bool Exists() => File.Exists(paths.SystemServiceManifestPath);

    public async Task<ServiceManifestDto?> LoadAsync(CancellationToken ct = default)
    {
        string manifestPath = paths.SystemServiceManifestPath;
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

        return manifest;
    }

    public Task SaveAsync(ServiceManifestDto manifest, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (manifest.SchemaVersion != SheathJsonContext.SupportedSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported service manifest schema version {manifest.SchemaVersion}. Expected {SheathJsonContext.SupportedSchemaVersion}."
            );
        }

        return StoreHelper.SaveJsonAsync(
            paths.SystemServiceManifestPath,
            manifest,
            SheathJsonContext.Default.ServiceManifestDto,
            SystemManifestFileMode,
            SystemLibDirectoryMode,
            ct
        );
    }

    public void Delete()
    {
        if (File.Exists(paths.SystemServiceManifestPath))
        {
            File.Delete(paths.SystemServiceManifestPath);
        }
    }
}
