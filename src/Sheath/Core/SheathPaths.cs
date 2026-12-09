namespace Sheath.Core;

internal sealed class SheathPaths
{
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

    public string DataRoot { get; init; }
    public string ConfigRoot { get; init; }
    public string CoresDir => Path.Combine(DataRoot, "cores");
    public string CoreVersionsDir => Path.Combine(CoresDir, "versions");
    public string CurrentCoreDir => Path.Combine(CoresDir, "current");
    public string CoresManifestPath => Path.Combine(CoresDir, "cores.json");
    public string ProfilesDir => Path.Combine(ConfigRoot, "profiles");
    public string SettingsFilePath => Path.Combine(ConfigRoot, "settings.json");

    public static string CoreExecutableName =>
        OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box";

    public string CurrentCoreBinaryPath =>
        Path.Combine(CurrentCoreDir, CoreExecutableName);

    public string GetCoreVersionBinaryPath(string version) =>
        Path.Combine(CoreVersionsDir, version, CoreExecutableName);
}