namespace Sheath.Core;

internal sealed record ResolvedCoreBinary(
    string BinaryPath,
    CoreSource Source,
    CoreChannel? Channel = null,
    string? Version = null
);

internal sealed class CoreBinaryResolver(
    SheathPaths paths,
    CoreLocator? coreLocator = null,
    string coreId = SheathPaths.DefaultCoreId
)
{
    public async Task<ResolvedCoreBinary> ResolveAsync(
        bool verifyIntegrity = false,
        CancellationToken ct = default
    )
    {
        var settings = await new SettingsStore(paths).LoadAsync(ct);
        var coreStore = new CoreStore(paths, coreId);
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
                manifest.ActiveChannel,
                SettingsStore.GetPreferSystemCore(settings, coreId),
                coreId
            ) ?? throw new FileNotFoundException("No active sing-box core was found. Run 'sheath core install' first.");

        string? version = null;
        if (located.Source == CoreSource.Managed && located.Channel is { } managedChannel)
        {
            ChannelManifestDto chManifest = manifest.GetChannel(managedChannel);
            if (!string.IsNullOrWhiteSpace(chManifest.CurrentVersion))
            {
                if (verifyIntegrity)
                {
                    await coreStore.EnsureVersionIntegrityAsync(
                        managedChannel,
                        chManifest,
                        chManifest.CurrentVersion,
                        ct
                    );
                }

                version = chManifest.CurrentVersion;
            }
        }

        return new ResolvedCoreBinary(located.BinaryPath, located.Source, located.Channel, version);
    }
}