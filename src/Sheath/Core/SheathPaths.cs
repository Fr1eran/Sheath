namespace Sheath.Core
{
    internal sealed class SheathPaths
    {
        public string DataRoot { get; init; }
        public string ConfigRoot { get; init; }
        public string CoresDir => Path.Combine(DataRoot, "cores");
        public string ProfilesDir => Path.Combine(DataRoot, "profiles");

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

        public static string CoreExecutableName =>
            OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box";

        public string CurrentCoreBinaryPath =>
            Path.Combine(CoresDir, "current", CoreExecutableName);
    }
}
