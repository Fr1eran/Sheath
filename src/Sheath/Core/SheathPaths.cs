namespace Sheath.Core;

internal sealed class SheathPaths
{
    private const string DefaultSystemScopeLibDir = "/usr/local/lib/sheath";
    private const string DefaultSystemScopeLibexecDir = "/usr/local/libexec/sheath";
    private const string DefaultSystemSystemdUnitPath = "/etc/systemd/system/sheath.service";
    private const string DefaultSystemStateDir = "/var/lib/sheath";
    private const string DefaultSystemConfigDir = "/etc/sheath/config";
    private const string ServiceManifestFileName = "service-manifest.json";

    public SheathPaths(
        string? dataRoot = null,
        string? configRoot = null,
        string? systemScopeLibDir = null,
        string? systemSystemdUnitPath = null,
        string? systemDefaultStateDir = null,
        string? systemScopeLibexecDir = null,
        string? systemConfigDir = null
    )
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
        SystemScopeLibDir = systemScopeLibDir ?? DefaultSystemScopeLibDir;
        SystemScopeLibexecDir = systemScopeLibexecDir ?? DefaultSystemScopeLibexecDir;
        SystemSystemdUnitPath = systemSystemdUnitPath ?? DefaultSystemSystemdUnitPath;
        SystemDefaultStateDir = systemDefaultStateDir ?? DefaultSystemStateDir;
        SystemConfigDir = systemConfigDir ?? DefaultSystemConfigDir;
    }

    public string DataRoot { get; }
    public string ConfigRoot { get; }
    public string CoresDir => Path.Combine(DataRoot, "cores");
    public string CoreVersionsDir => Path.Combine(CoresDir, "versions");
    public string CoreManifestPath => Path.Combine(CoresDir, "manifest.json");
    public string StateDir => Path.Combine(DataRoot, "state");
    public string SettingsFilePath => Path.Combine(ConfigRoot, "settings.json");

    public string SystemScopeLibDir { get; }
    public string SystemScopeLibexecDir { get; }
    public string SystemServiceBinaryPath => Path.Combine(SystemScopeLibexecDir, CoreExecutableName);
    public string SystemServiceManifestPath => Path.Combine(SystemScopeLibDir, ServiceManifestFileName);
    public string SystemSystemdUnitPath { get; }
    public string SystemDefaultStateDir { get; }
    public string SystemConfigDir { get; }

    public static string CoreExecutableName =>
        OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box";

    public string GetCoreVersionDir(string version) =>
        Path.Combine(CoreVersionsDir, version);

    public string GetCoreVersionBinaryPath(string version) =>
        Path.Combine(GetCoreVersionDir(version), CoreExecutableName);
}