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

    public string DataRoot { get; }
    public string ConfigRoot { get; }
    public string CoresDir => Path.Combine(DataRoot, "cores");
    public string CoreVersionsDir => Path.Combine(CoresDir, "versions");
    public string CoreManifestPath => Path.Combine(CoresDir, "manifest.json");
    public string StateDir => Path.Combine(DataRoot, "state");
    public string SettingsFilePath => Path.Combine(ConfigRoot, "settings.json");

    public static string CoreExecutableName =>
        OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box";

    public string GetCoreVersionDir(string version) =>
        Path.Combine(CoreVersionsDir, version);

    public string GetCoreVersionBinaryPath(string version) =>
        Path.Combine(GetCoreVersionDir(version), CoreExecutableName);
}
