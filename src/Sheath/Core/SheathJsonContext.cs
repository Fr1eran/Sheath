using System.Text.Json.Serialization;

namespace Sheath.Core;

internal sealed class CoreSettingsDto
{
    public const int DefaultMaxKeepVersions = 5;

    public bool PreferSystemCore { get; set; }

    public int MaxKeepVersions { get; set; } = DefaultMaxKeepVersions;
}

internal sealed class SheathSettingsDto
{
    public int SchemaVersion { get; set; } = SheathJsonContext.SupportedSchemaVersion;

    public string DefaultCore { get; set; } = SheathPaths.DefaultCoreId;

    [JsonPropertyName("github_mirror_url")]
    public string? GitHubMirrorUrl { get; set; }

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, CoreSettingsDto> Cores { get; }
        = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record InstalledCoreEntry(
    string Version,
    string Sha256,
    DateTimeOffset InstalledAtUtc,
    Dictionary<string, string>? CompanionSha256 = null
);

internal sealed class ChannelManifestDto
{
    public string? CurrentVersion { get; set; }
    public string? PreviousVersion { get; set; }
    public string? PendingVersion { get; set; }

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, InstalledCoreEntry> Versions { get; }
        = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class CoreManifestDto
{
    public int SchemaVersion { get; set; } = SheathJsonContext.SupportedSchemaVersion;
    public CoreChannel ActiveChannel { get; set; } = CoreChannel.Stable;
    public ChannelManifestDto Stable { get; set; } = new();
    public ChannelManifestDto Unstable { get; set; } = new();

    public ChannelManifestDto GetChannel(CoreChannel channel) =>
        channel switch
        {
            CoreChannel.Stable => Stable,
            CoreChannel.Unstable => Unstable,
            _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, null)
        };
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

internal sealed record ProfileRemoteMetadataDto(
    string Url,
    DateTimeOffset UpdatedAtUtc
);

internal sealed record ProfileEntryDto(
    string FileName,
    ProfileRemoteMetadataDto? Remote = null
);

internal sealed class ProfilesManifestDto
{
    public int SchemaVersion { get; set; } = SheathJsonContext.SupportedSchemaVersion;

    public string? ActiveProfile { get; set; }

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, ProfileEntryDto> Profiles { get; }
        = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class RunStateDto
{
    public int SchemaVersion { get; set; } = SheathJsonContext.SupportedSchemaVersion;
    public int Pid { get; set; }
    public long StartTimeTicks { get; set; }
    public string ConfigPath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public string? WorkingDirectory { get; set; }
    public bool Elevated { get; set; }
    public string? LogPath { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public string? CoreVersion { get; set; }
    public CoreChannel? CoreChannel { get; set; }
}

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
[JsonSerializable(typeof(ProfilesManifestDto))]
[JsonSerializable(typeof(RunStateDto))]
internal sealed partial class SheathJsonContext : JsonSerializerContext
{
    internal const int SupportedSchemaVersion = 1;
}