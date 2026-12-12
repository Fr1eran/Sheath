using Sheath.Core;

namespace Sheath.Orchestration;

internal sealed record ProfileOperationResult(
    ConfigCheckResult CheckResult,
    ProfileEntryDto? Entry
)
{
    public bool IsSuccess => CheckResult.IsValid;
}

internal sealed class ProfileManager(
    SheathPaths paths,
    ProfileStore profileStore,
    ProfileFetcher profileFetcher,
    SingBoxConfigChecker configChecker,
    CoreBinaryResolver? coreResolver = null,
    string coreId = SheathPaths.DefaultCoreId
)
{
    private readonly CoreBinaryResolver _coreResolver =
        coreResolver ?? new CoreBinaryResolver(paths, coreId: coreId);

    public async Task<ProfileOperationResult> AddLocalAsync(
        string name,
        string sourceFilePath,
        bool overwrite = false,
        CancellationToken ct = default
    )
    {
        string validatedName = ProfileName.Validate(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Source profile config file does not exist.", sourceFilePath);
        }

        string extension = ProfileName.NormalizeExtension(sourceFilePath);
        var manifest = await profileStore.LoadManifestAsync(ct);
        profileStore.EnsureWritableTarget(manifest, validatedName, extension, overwrite);

        ResolvedCoreBinary core = await _coreResolver.ResolveAsync(ct: ct);
        ConfigCheckResult checkResult = await configChecker.CheckFileAsync(
            core.BinaryPath,
            sourceFilePath,
            ResolveExistingStateDirectory(),
            ct
        );

        if (!checkResult.IsValid)
        {
            return new ProfileOperationResult(checkResult, Entry: null);
        }

        ProfileEntryDto entry = await profileStore.ImportLocalAsync(
            validatedName,
            sourceFilePath,
            overwrite,
            ct
        );
        return new ProfileOperationResult(checkResult, entry);
    }

    public async Task<ProfileOperationResult> AddRemoteAsync(
        string name,
        string sourceUrl,
        bool overwrite = false,
        CancellationToken ct = default
    )
    {
        string validatedName = ProfileName.Validate(name);
        Uri sourceUri = ProfileFetcher.ValidateAndParseUrl(sourceUrl);
        string extension = ResolveRemoteExtension(sourceUri);

        var manifest = await profileStore.LoadManifestAsync(ct);
        profileStore.EnsureWritableTarget(manifest, validatedName, extension, overwrite);

        ResolvedCoreBinary core = await _coreResolver.ResolveAsync(ct: ct);
        return await FetchAndCheckRemoteAsync(
            validatedName,
            sourceUri,
            extension,
            core,
            overwrite,
            ct
        );
    }

    public async Task<ProfileOperationResult> UpdateAsync(
        string name,
        CancellationToken ct = default
    )
    {
        string validatedName = ProfileName.Validate(name);
        var manifest = await profileStore.LoadManifestAsync(ct);
        if (!ProfileStore.TryFindEntry(manifest, validatedName, out string? canonicalName,
                out ProfileEntryDto? existingEntry))
        {
            throw new KeyNotFoundException($"Profile '{validatedName}' does not exist.");
        }

        if (existingEntry.Remote is null)
        {
            throw new InvalidOperationException(
                $"Profile '{canonicalName}' is a local profile and cannot be updated from a remote URL."
            );
        }

        Uri sourceUri = ProfileFetcher.ValidateAndParseUrl(existingEntry.Remote.Url);
        string extension = ProfileName.NormalizeExtension(existingEntry.FileName);
        ResolvedCoreBinary core = await _coreResolver.ResolveAsync(ct: ct);

        return await FetchAndCheckRemoteAsync(
            canonicalName,
            sourceUri,
            extension,
            core,
            overwrite: true,
            ct
        );
    }

    private async Task<ProfileOperationResult> FetchAndCheckRemoteAsync(
        string validatedName,
        Uri sourceUri,
        string extension,
        ResolvedCoreBinary core,
        bool overwrite,
        CancellationToken ct
    )
    {
        string stagingDir = Path.Combine(Path.GetTempPath(), $"sheath-profile-stage-{Guid.NewGuid():N}");
        StoreHelper.EnsureDirectory(stagingDir, ProfileStore.ProfilesDirectoryMode);

        try
        {
            string stagingPath = Path.Combine(stagingDir, $"{validatedName}{extension}");
            await profileFetcher.FetchToFileAsync(sourceUri, stagingPath, core.Version, ct);

            ConfigCheckResult checkResult = await configChecker.CheckFileAsync(
                core.BinaryPath,
                stagingPath,
                ResolveExistingStateDirectory(),
                ct
            );

            if (!checkResult.IsValid)
            {
                return new ProfileOperationResult(checkResult, Entry: null);
            }

            ProfileEntryDto entry = await profileStore.SaveRemoteAsync(
                validatedName,
                stagingPath,
                sourceUri.AbsoluteUri,
                extension,
                overwrite,
                ct
            );
            return new ProfileOperationResult(checkResult, entry);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private string? ResolveExistingStateDirectory()
    {
        string stateDir = paths.GetCoreStateDir(coreId);
        return Directory.Exists(stateDir) ? stateDir : null;
    }

    private static string ResolveRemoteExtension(Uri sourceUri) =>
        sourceUri.AbsolutePath.EndsWith(ProfileName.JsoncExtension, StringComparison.OrdinalIgnoreCase)
            ? ProfileName.JsoncExtension
            : ProfileName.DefaultExtension;

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}