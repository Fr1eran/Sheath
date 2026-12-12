using Sheath.Core;

namespace Sheath.Orchestration;

internal sealed record ResolvedConfig(
    string Path,
    bool IsDirectory,
    string? ProfileName = null
)
{
    public bool IsManaged => ProfileName is not null;
}

internal sealed class ConfigDisambiguationRequiredException(
    IReadOnlyList<ProfileStatusRecord> availableProfiles
) : InvalidOperationException(
    "Multiple profiles are available. Specify '-p <name>' or run 'sheath profile use <name>'."
)
{
    public IReadOnlyList<ProfileStatusRecord> AvailableProfiles { get; } = availableProfiles;
}

internal sealed class ConfigResolver(ProfileStore profileStore)
{
    public async Task<ResolvedConfig> ResolveAsync(
        string? configFilePath = null,
        string? configDirectoryPath = null,
        string? profileName = null,
        Func<IReadOnlyList<ProfileStatusRecord>, CancellationToken, Task<ProfileStatusRecord>>? selectProfileAsync = null,
        CancellationToken ct = default
    )
    {
        bool hasFile = !string.IsNullOrWhiteSpace(configFilePath);
        bool hasDir = !string.IsNullOrWhiteSpace(configDirectoryPath);
        bool hasProfile = !string.IsNullOrWhiteSpace(profileName);

        if ((hasFile || hasDir) && hasProfile)
        {
            throw new ArgumentException("Options '-c'/'-C' and '-p/--profile' are mutually exclusive.");
        }

        if (hasFile && hasDir)
        {
            throw new ArgumentException("Options '-c' and '-C' are mutually exclusive.");
        }

        // Level 1: Explicit hand-written file (-c) or directory (-C), read-only zero modification.
        if (hasFile)
        {
            string fullPath = Path.GetFullPath(configFilePath!.Trim());
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("Config file does not exist.", fullPath);
            }

            return new ResolvedConfig(fullPath, IsDirectory: false);
        }

        if (hasDir)
        {
            string fullPath = Path.GetFullPath(configDirectoryPath!.Trim());
            if (!Directory.Exists(fullPath))
            {
                throw new DirectoryNotFoundException($"Config directory does not exist: '{fullPath}'.");
            }

            return new ResolvedConfig(fullPath, IsDirectory: true);
        }

        // Level 2: Explicit managed profile (-p/--profile).
        if (hasProfile)
        {
            ProfileStatusRecord record = await profileStore.GetAsync(profileName!.Trim(), ct);
            return new ResolvedConfig(record.FilePath, IsDirectory: false, record.Name);
        }

        // Level 3: Persisted active profile (throws on dangling or missing-file active_profile).
        if (await profileStore.ResolveActiveAsync(ct) is { } active)
        {
            return new ResolvedConfig(active.FilePath, IsDirectory: false, active.Name);
        }

        // Level 4 & 5: Available local profiles auto-selection or interactive disambiguation.
        IReadOnlyList<ProfileStatusRecord> all = await profileStore.ListAsync(ct);
        List<ProfileStatusRecord> available = [.. all.Where(static r => r.Exists)];

        if (available.Count == 0)
        {
            throw new FileNotFoundException(
                all.Count == 0
                    ? "No profiles found. Run 'sheath profile add <path|url>' or pass '-c <file>'."
                    : "No usable profiles found on disk; all registered profile files are missing."
            );
        }

        if (available.Count == 1)
        {
            return new ResolvedConfig(available[0].FilePath, IsDirectory: false, available[0].Name);
        }

        if (selectProfileAsync is null)
        {
            throw new ConfigDisambiguationRequiredException(available);
        }

        ProfileStatusRecord chosen = await selectProfileAsync(available, ct);
        return new ResolvedConfig(chosen.FilePath, IsDirectory: false, chosen.Name);
    }
}
