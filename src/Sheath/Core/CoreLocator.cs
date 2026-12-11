namespace Sheath.Core;

internal enum CoreSource
{
    Managed,
    Path,
    SystemDefault,
}

internal sealed record LocatedCore(
    string BinaryPath,
    CoreSource Source,
    CoreChannel? Channel = null
);

internal sealed class CoreLocator(
    SheathPaths paths,
    string? pathOverride = null,
    IReadOnlyList<string>? defaultCandidatesOverride = null)
{
    public LocatedCore? Locate(
        CoreChannel activeChannel,
        bool preferSystemCore = false,
        string coreId = SheathPaths.DefaultCoreId)
    {
        if (!preferSystemCore)
        {
            var managedPath = paths.GetChannelCurrentBinaryPath(activeChannel, coreId);
            if (IsRunnableFile(managedPath))
            {
                return new LocatedCore(managedPath, CoreSource.Managed, activeChannel);
            }
        }

        return LocateExternal();
    }

    public LocatedCore? LocateExternal()
    {
        var rawPath = pathOverride ?? Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            // Search executable core file in PATH
            foreach (
                var entry in rawPath.Split(
                    Path.PathSeparator,
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                )
            )
            {
                var dir = entry.Trim('"');
                if (string.IsNullOrWhiteSpace(dir))
                {
                    continue;
                }

                var candidate = Path.Combine(dir, SheathPaths.CoreExecutableName);
                if (IsRunnableFile(candidate))
                {
                    return new LocatedCore(candidate, CoreSource.Path);
                }
            }
        }

        // Cannot find in PATH, try search some platform specific directories
        IReadOnlyList<string> candidates =
            defaultCandidatesOverride ?? GetPlatformDefaultCandidates();
        foreach (var candidate in candidates)
        {
            if (IsRunnableFile(candidate))
            {
                return new LocatedCore(candidate, CoreSource.SystemDefault);
            }
        }

        return null;
    }

    private static IReadOnlyList<string> GetPlatformDefaultCandidates()
    {
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(
                Environment.SpecialFolder.ProgramFiles
            );
            return string.IsNullOrWhiteSpace(programFiles)
                ? []
                : [Path.Combine(programFiles, "sing-box", SheathPaths.CoreExecutableName)];
        }

        var candidates = new List<string>
        {
            Path.Combine("/usr/local/bin", SheathPaths.CoreExecutableName),
            Path.Combine("/usr/bin", SheathPaths.CoreExecutableName),
        };

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            candidates.Add(Path.Combine(home, ".local", "bin", SheathPaths.CoreExecutableName));
        }

        return candidates;
    }

    private static bool IsRunnableFile(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        // Additional examination for unix-like system
        try
        {
            UnixFileMode mode = File.GetUnixFileMode(path);
            const UnixFileMode executeMask =
                UnixFileMode.UserExecute
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherExecute;

            return (mode & executeMask) != 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}