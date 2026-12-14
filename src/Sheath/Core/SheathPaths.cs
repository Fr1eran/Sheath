using System.Text.Json.Serialization;

namespace Sheath.Core;

[JsonConverter(typeof(JsonStringEnumConverter<CoreChannel>))]
internal enum CoreChannel
{
    [JsonStringEnumMemberName("stable")] Stable,

    [JsonStringEnumMemberName("unstable")] Unstable,
}

internal sealed class SheathPaths
{
    public const string DefaultCoreId = "sing-box";

    public SheathPaths(string? dataRoot = null, string? configRoot = null)
    {
        DataRoot =
            dataRoot
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "sheath"
            );
        ConfigRoot =
            configRoot
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "sheath"
            );
    }

    public string DataRoot { get; }
    public string ConfigRoot { get; }
    public string CoresDir => Path.Combine(DataRoot, "cores");
    public string SettingsFilePath => Path.Combine(ConfigRoot, "settings.json");

    public static string CoreExecutableName =>
        OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box";

    public static string GetChannelFolderName(CoreChannel channel) =>
        channel switch
        {
            CoreChannel.Stable => "stable",
            CoreChannel.Unstable => "unstable",
            _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, null)
        };

    public string GetCoreDir(string coreId = DefaultCoreId) =>
        Path.Combine(CoresDir, coreId);

    public string GetCoreManifestPath(string coreId = DefaultCoreId) =>
        Path.Combine(GetCoreDir(coreId), "manifest.json");

    public string GetCoreStateDir(string coreId = DefaultCoreId) =>
        Path.Combine(DataRoot, "state", coreId);

    public string GetRunStateFilePath(string coreId = DefaultCoreId) =>
        Path.Combine(GetCoreStateDir(coreId), "run-state.json");

    public string GetRunLogFilePath(string coreId = DefaultCoreId) =>
        Path.Combine(GetCoreStateDir(coreId), "sing-box.log");

    public string GetRunLockFilePath(string coreId = DefaultCoreId) =>
        Path.Combine(GetCoreStateDir(coreId), ".lock");

    public string GetProfilesDir(string coreId = DefaultCoreId) =>
        Path.Combine(ConfigRoot, "profiles", coreId);

    public string GetProfilesManifestPath(string coreId = DefaultCoreId) =>
        Path.Combine(GetProfilesDir(coreId), "profiles.json");

    public string GetProfileFilePath(string fileName, string coreId = DefaultCoreId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (
            fileName.IndexOfAny(['/', '\\']) >= 0
            || fileName is "." or ".."
            || Path.GetFileName(fileName) != fileName
        )
        {
            throw new ArgumentException($"Invalid profile file name '{fileName}'.", nameof(fileName));
        }

        return Path.Combine(GetProfilesDir(coreId), fileName);
    }

    public string GetChannelDir(CoreChannel channel, string coreId = DefaultCoreId) =>
        Path.Combine(GetCoreDir(coreId), GetChannelFolderName(channel));

    public string GetChannelVersionsDir(CoreChannel channel, string coreId = DefaultCoreId) =>
        Path.Combine(GetChannelDir(channel, coreId), "versions");

    public string GetChannelCurrentDir(CoreChannel channel, string coreId = DefaultCoreId) =>
        Path.Combine(GetChannelDir(channel, coreId), "current");

    public string GetChannelCurrentBinaryPath(CoreChannel channel, string coreId = DefaultCoreId) =>
        Path.Combine(GetChannelCurrentDir(channel, coreId), CoreExecutableName);

    public string GetChannelVersionDir(
        CoreChannel channel,
        string version,
        string coreId = DefaultCoreId
    ) => Path.Combine(GetChannelVersionsDir(channel, coreId), version);

    public string GetChannelVersionBinaryPath(
        CoreChannel channel,
        string version,
        string coreId = DefaultCoreId
    ) => Path.Combine(GetChannelVersionDir(channel, version, coreId), CoreExecutableName);
}