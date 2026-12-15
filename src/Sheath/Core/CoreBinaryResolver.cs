namespace Sheath.Core;

internal sealed record ResolvedCoreBinary(
    string BinaryPath,
    CoreSource Source,
    string? Version = null
);

internal sealed class CoreBinaryResolver(
    SheathPaths paths,
    CoreLocator? coreLocator = null
)
{
    public async Task<ResolvedCoreBinary> ResolveAsync(
        bool verifyIntegrity = false,
        CancellationToken ct = default
    )
    {
        var settings = await new SettingsStore(paths).LoadAsync(ct);
        var coreStore = new CoreStore(paths);
        var manifest = await coreStore.LoadManifestAsync(ct);
        return await ResolveAsync(settings, coreStore, manifest, verifyIntegrity, ct);
    }

    public async Task<ResolvedCoreBinary> ResolveAsync(
        SheathSettingsDto settings,
        CoreStore coreStore,
        CoreManifestDto manifest,
        bool verifyIntegrity = false,
        CancellationToken ct = default
    )
    {
        LocatedCore located =
            (coreLocator ?? new CoreLocator(paths)).Locate(
                manifest.CurrentVersion,
                settings.PreferSystemCore
            ) ?? throw new FileNotFoundException("No active sing-box core was found. Run 'sheath core install' first.");

        string? version = null;
        if (located.Source == CoreSource.Managed && !string.IsNullOrWhiteSpace(manifest.CurrentVersion))
        {
            if (verifyIntegrity)
            {
                await coreStore.EnsureVersionIntegrityAsync(
                    manifest,
                    manifest.CurrentVersion,
                    ct
                );
            }

            version = manifest.CurrentVersion;
        }

        return new ResolvedCoreBinary(located.BinaryPath, located.Source, version);
    }
}
