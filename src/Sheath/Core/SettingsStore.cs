using System.Text.Json;

namespace Sheath.Core;

/// <summary>
/// Manages global settings stored in settings.json.
/// </summary>
internal sealed class SettingsStore(SheathPaths paths)
{
    public async Task<SheathSettingsDto> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(paths.SettingsFilePath))
        {
            return new SheathSettingsDto();
        }

        await using var stream = File.OpenRead(paths.SettingsFilePath);
        var settings = await JsonSerializer.DeserializeAsync(
            stream,
            SheathJsonContext.Default.SheathSettingsDto,
            ct) ?? throw new InvalidDataException("Settings file cannot be null.");

        if (settings.SchemaVersion != SheathJsonContext.SupportedSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported settings schema version {settings.SchemaVersion}. Expected {SheathJsonContext.SupportedSchemaVersion}.");
        }

        foreach ((string coreId, CoreSettingsDto coreSettings) in settings.Cores)
        {
            if (coreSettings.MaxKeepVersions < 0)
            {
                throw new InvalidDataException(
                    $"Invalid max_keep_versions {coreSettings.MaxKeepVersions} for core '{coreId}'. Value must be non-negative.");
            }
        }

        return settings;
    }

    public static bool GetPreferSystemCore(
        SheathSettingsDto settings,
        string coreId = SheathPaths.DefaultCoreId) =>
        settings.Cores.TryGetValue(coreId, out CoreSettingsDto? coreSettings)
        && coreSettings.PreferSystemCore;

    public static int GetMaxKeepVersions(
        SheathSettingsDto settings,
        string coreId = SheathPaths.DefaultCoreId) =>
        settings.Cores.TryGetValue(coreId, out CoreSettingsDto? coreSettings)
            ? coreSettings.MaxKeepVersions
            : CoreSettingsDto.DefaultMaxKeepVersions;

    public async Task<SheathSettingsDto> EnsureCoreInitializedAsync(
        string coreId = SheathPaths.DefaultCoreId,
        CancellationToken ct = default)
    {
        var settings = await LoadAsync(ct);
        if (settings.Cores.TryAdd(coreId, new CoreSettingsDto()))
        {
            await StoreHelper.SaveJsonAsync(
                paths.SettingsFilePath,
                settings,
                SheathJsonContext.Default.SheathSettingsDto,
                ct: ct);
        }

        return settings;
    }

    public Task SetPreferSystemCoreAsync(
        bool preferSystemCore,
        string coreId = SheathPaths.DefaultCoreId,
        CancellationToken ct = default) =>
        UpdateAsync(settings =>
        {
            if (!settings.Cores.TryGetValue(coreId, out CoreSettingsDto? coreSettings))
            {
                coreSettings = new CoreSettingsDto();
                settings.Cores[coreId] = coreSettings;
            }

            coreSettings.PreferSystemCore = preferSystemCore;
        }, ct);

    private async Task UpdateAsync(Action<SheathSettingsDto> mutate, CancellationToken ct)
    {
        var settings = await LoadAsync(ct);
        mutate(settings);
        await StoreHelper.SaveJsonAsync(
            paths.SettingsFilePath,
            settings,
            SheathJsonContext.Default.SheathSettingsDto,
            ct: ct);
    }

    public static string? ResolveEffectiveMirrorUrl(
        string? cliMirror,
        bool noMirror,
        SheathSettingsDto settings)
    {
        if (noMirror && !string.IsNullOrWhiteSpace(cliMirror))
        {
            throw new ArgumentException(
                "Cannot specify both '--mirror' and '--no-mirror'.",
                nameof(cliMirror));
        }

        if (noMirror)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(cliMirror))
        {
            return ValidateAndNormalizeMirrorUrl(cliMirror);
        }

        return string.IsNullOrWhiteSpace(settings.GitHubMirrorUrl)
            ? null
            : ValidateAndNormalizeMirrorUrl(settings.GitHubMirrorUrl);
    }

    /// <summary>
    /// Only applies mirror to download links for resources
    /// on the github.com domain; api.github.com remains
    /// directly accessible.
    /// </summary>
    public static string RewriteGitHubDownloadUrl(string originalUrl, string? mirrorBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(mirrorBaseUrl))
        {
            return originalUrl;
        }

        if (
            !Uri.TryCreate(originalUrl, UriKind.Absolute, out Uri? targetUri)
            || !targetUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        )
        {
            return originalUrl;
        }

        string trimmedMirror = mirrorBaseUrl.Trim();
        return trimmedMirror.Contains("{url}", StringComparison.Ordinal)
            ? trimmedMirror.Replace("{url}", originalUrl, StringComparison.Ordinal)
            : $"{trimmedMirror.TrimEnd('/')}/{originalUrl}";
    }

    internal static string ValidateAndNormalizeMirrorUrl(string rawUrl)
    {
        string trimmed = rawUrl.Trim();
        if (
            !Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        )
        {
            throw new ArgumentException(
                $"The mirror url must be a valid 'http://' or 'https://' URL: '{rawUrl}'",
                nameof(rawUrl));
        }

        return trimmed.Contains("{url}", StringComparison.Ordinal)
            ? trimmed
            : trimmed.TrimEnd('/') + "/";
    }
}