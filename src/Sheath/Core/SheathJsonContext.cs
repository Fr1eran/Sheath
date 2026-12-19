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

internal sealed class ServiceManifestDto
{
    public int SchemaVersion { get; set; } = SheathJsonContext.SupportedSchemaVersion;
    public string? CoreVersion { get; set; }
    public required string CoreSha256 { get; set; }
    public required string CoreBinaryPath { get; set; }
    public required string ConfigPath { get; set; }
    public bool IsConfigDirectory { get; set; }
    public required string WorkingDirectory { get; set; }
    public DateTimeOffset InstalledAtUtc { get; set; }
}

internal sealed record GitHubAssetDto(
    string Name,
    string BrowserDownloadUrl,
    long Size,
    string? Digest = null
);

internal sealed record GitHubReleaseDto(
    string TagName,
    string? Body = null,
    bool Prerelease = false,
    bool Draft = false,
    DateTimeOffset? PublishedAt = null,
    IReadOnlyList<GitHubAssetDto>? Assets = null
);

[JsonSourceGenerationOptions(
    AllowDuplicateProperties = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true
)]
[JsonSerializable(typeof(SheathSettingsDto))]
[JsonSerializable(typeof(CoreManifestDto))]
[JsonSerializable(typeof(ServiceManifestDto))]
[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(GitHubReleaseDto[]))]
internal sealed partial class SheathJsonContext : JsonSerializerContext
{
    internal const int SupportedSchemaVersion = 1;
}
