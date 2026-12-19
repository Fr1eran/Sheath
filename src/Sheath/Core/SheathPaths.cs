namespace Sheath.Core;

internal sealed class SheathPaths
{
    private const string DefaultLinuxSystemScopeLibDir = "/usr/local/lib/sheath";
    private const string DefaultLinuxSystemScopeLibexecDir = "/usr/local/libexec/sheath";
    private const string DefaultSystemSystemdUnitPath = "/etc/systemd/system/sheath.service";
    private const string DefaultLinuxSystemStateDir = "/var/lib/sheath";
    private const string DefaultLinuxSystemConfigDir = "/etc/sheath/config";
    private const string DefaultWindowsProgramDataDir = @"C:\ProgramData";
    private const string ServiceManifestFileName = "service-manifest.json";
    private const string WindowsCoreExecutableName = "sing-box.exe";
    private const string LinuxCoreExecutableName = "sing-box";

    public const string HostExecutableName = "sheath-host.exe";

    private readonly bool _isWindows;

    public SheathPaths(
        string? dataRoot = null,
        string? configRoot = null,
        string? systemScopeLibDir = null,
        string? systemSystemdUnitPath = null,
        string? systemDefaultStateDir = null,
        string? systemScopeLibexecDir = null,
        string? systemConfigDir = null
    )
        : this(
            isWindows: OperatingSystem.IsWindows(),
            programDataDir: null,
            dataRoot: dataRoot,
            configRoot: configRoot,
            systemScopeLibDir: systemScopeLibDir,
            systemSystemdUnitPath: systemSystemdUnitPath,
            systemDefaultStateDir: systemDefaultStateDir,
            systemScopeLibexecDir: systemScopeLibexecDir,
            systemConfigDir: systemConfigDir
        )
    {
    }

    private SheathPaths(
        bool isWindows,
        string? programDataDir,
        string? dataRoot,
        string? configRoot,
        string? systemScopeLibDir,
        string? systemSystemdUnitPath,
        string? systemDefaultStateDir,
        string? systemScopeLibexecDir,
        string? systemConfigDir
    )
    {
        _isWindows = isWindows;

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

        if (isWindows)
        {
            string resolvedProgramData = string.IsNullOrWhiteSpace(programDataDir)
                ? ResolveDefaultProgramDataDir()
                : programDataDir;
            string windowsSystemRoot = Path.Combine(resolvedProgramData, "sheath");

            SystemScopeLibDir = systemScopeLibDir ?? windowsSystemRoot;
            SystemScopeLibexecDir = systemScopeLibexecDir ?? Path.Combine(windowsSystemRoot, "bin");
            SystemDefaultStateDir = systemDefaultStateDir ?? Path.Combine(windowsSystemRoot, "state");
            SystemConfigDir = systemConfigDir ?? Path.Combine(windowsSystemRoot, "config");
        }
        else
        {
            SystemScopeLibDir = systemScopeLibDir ?? DefaultLinuxSystemScopeLibDir;
            SystemScopeLibexecDir = systemScopeLibexecDir ?? DefaultLinuxSystemScopeLibexecDir;
            SystemDefaultStateDir = systemDefaultStateDir ?? DefaultLinuxSystemStateDir;
            SystemConfigDir = systemConfigDir ?? DefaultLinuxSystemConfigDir;
        }

        SystemSystemdUnitPath = systemSystemdUnitPath ?? DefaultSystemSystemdUnitPath;
    }

    internal static SheathPaths CreateForPlatform(
        bool isWindows,
        string? programDataDir = null,
        string? dataRoot = null,
        string? configRoot = null,
        string? systemScopeLibDir = null,
        string? systemSystemdUnitPath = null,
        string? systemDefaultStateDir = null,
        string? systemScopeLibexecDir = null,
        string? systemConfigDir = null
    ) =>
        new(
            isWindows: isWindows,
            programDataDir: programDataDir,
            dataRoot: dataRoot,
            configRoot: configRoot,
            systemScopeLibDir: systemScopeLibDir,
            systemSystemdUnitPath: systemSystemdUnitPath,
            systemDefaultStateDir: systemDefaultStateDir,
            systemScopeLibexecDir: systemScopeLibexecDir,
            systemConfigDir: systemConfigDir
        );

    public string DataRoot { get; }
    public string ConfigRoot { get; }
    public string CoresDir => Path.Combine(DataRoot, "cores");
    public string CoreVersionsDir => Path.Combine(CoresDir, "versions");
    public string CoreManifestPath => Path.Combine(CoresDir, "manifest.json");
    public string StateDir => Path.Combine(DataRoot, "state");
    public string SettingsFilePath => Path.Combine(ConfigRoot, "settings.json");

    public string SystemScopeLibDir { get; }
    public string SystemScopeLibexecDir { get; }
    public string SystemServiceBinaryPath =>
        Path.Combine(SystemScopeLibexecDir, _isWindows ? WindowsCoreExecutableName : LinuxCoreExecutableName);
    public string SystemServiceHostBinaryPath => Path.Combine(SystemScopeLibexecDir, HostExecutableName);
    public string SystemServiceManifestPath => Path.Combine(SystemScopeLibDir, ServiceManifestFileName);
    public string SystemSystemdUnitPath { get; }
    public string SystemDefaultStateDir { get; }
    public string SystemConfigDir { get; }

    public static string CoreExecutableName =>
        OperatingSystem.IsWindows() ? WindowsCoreExecutableName : LinuxCoreExecutableName;

    public string GetCoreVersionDir(string version) =>
        Path.Combine(CoreVersionsDir, version);

    public string GetCoreVersionBinaryPath(string version) =>
        Path.Combine(GetCoreVersionDir(version), CoreExecutableName);

    private static string ResolveDefaultProgramDataDir()
    {
        string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return string.IsNullOrWhiteSpace(commonAppData) ? DefaultWindowsProgramDataDir : commonAppData;
    }
}