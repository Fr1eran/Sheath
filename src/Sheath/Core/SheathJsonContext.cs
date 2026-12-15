using System.Text.Json.Serialization;

namespace Sheath.Core;

internal sealed class SheathSettingsDto
{
    public const int DefaultMaxKeepVersions = 5;

    public int SchemaVersion { get; set; } = SheathJsonContext.SupportedSchemaVersion;

    [JsonPropertyName("github_mirror_url")]
    public string? GitHubMirrorUrl { get; set; }

    public bool PreferSystemCore { get; set; }

    public int MaxKeepVersions { get; set; } = DefaultMaxKeepVersions;
}

internal sealed record InstalledCoreEntry(
    string Version,
    string Sha256,
    DateTimeOffset InstalledAtUtc
);

internal sealed class CoreManifestDto
{
    public int SchemaVersion { get; set; } = SheathJsonContext.SupportedSchemaVersion;
    public string? CurrentVersion { get; set; }
    public string? PreviousVersion { get; set; }

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, InstalledCoreEntry> Versions { get; }
        = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record GitHubAssetDto(
    string Name,
    string BrowserDownloadUrl,
    long Size,
    string? Digest
);

internal sealed record GitHubReleaseDto(
    string TagName,
    string? Body,
    bool Prerelease,
    bool Draft,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<GitHubAssetDto> Assets
);

[JsonSourceGenerationOptions(
    AllowDuplicateProperties = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true
)]
[JsonSerializable(typeof(SheathSettingsDto))]
[JsonSerializable(typeof(CoreManifestDto))]
[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(GitHubReleaseDto[]))]
internal sealed partial class SheathJsonContext : JsonSerializerContext
{
    internal const int SupportedSchemaVersion = 1;
}
