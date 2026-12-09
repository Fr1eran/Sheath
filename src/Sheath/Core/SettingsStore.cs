using System.Text.Json;

namespace Sheath.Core;

/// <summary>
/// Manage global settings.json
/// </summary>
/// <param name="paths"></param>
internal sealed class SettingsStore(SheathPaths paths)
{
    public async Task<SheathSettingsDto> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(paths.SettingsFilePath))
        {
            return new SheathSettingsDto();
        }

        await using var stream = File.OpenRead(paths.SettingsFilePath);
        return await JsonSerializer.DeserializeAsync(
            stream, SheathJsonContext.Default.SheathSettingsDto, ct
        ) ?? new SheathSettingsDto();
    }

    public async Task<string> SetMirrorAsync(string rawUrl, CancellationToken ct = default)
    {
        string normalizedUrl = ValidateAndNormalizeMirrorUrl(rawUrl);
        SheathSettingsDto settings = await LoadAsync(ct);
        settings.GitHubMirrorUrl = normalizedUrl;
        await StoreHelper.SaveJsonAsync(
            paths.SettingsFilePath, settings, SheathJsonContext.Default.SheathSettingsDto, ct
        );
        return normalizedUrl;
    }

    public async Task ClearMirrorAsync(CancellationToken ct = default)
    {
        var settings = await LoadAsync(ct);
        settings.GitHubMirrorUrl = null;
        await StoreHelper.SaveJsonAsync(
            paths.SettingsFilePath, settings, SheathJsonContext.Default.SheathSettingsDto, ct
        );
    }

    /// <summary>
    /// Only applies mirror to download links for resources
    /// on the github.com domain; api.github.com remains
    /// directly accessible.
    /// </summary>
    /// <param name="originalUrl"></param>
    /// <param name="mirrorBaseUrl"></param>
    /// <returns></returns>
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
            throw new ArgumentException($"The mirror url must be either 'http://' or 'https://' : '{rawUrl}'",
                nameof(rawUrl));
        }

        return trimmed.Contains("{url}", StringComparison.Ordinal)
            ? trimmed
            : trimmed.TrimEnd('/') + "/";
    }
}