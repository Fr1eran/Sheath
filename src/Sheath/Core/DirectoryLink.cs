namespace Sheath.Core;

internal static class DirectoryLink
{
    /// <summary>
    /// Replaces <paramref name="linkPath"/> with a directory symbolic link pointing to
    /// <paramref name="targetDirectory"/> (using a delete-then-create sequence because .NET BCL
    /// does not support atomically overwriting directory symlinks via Move).
    /// </summary>
    public static void ReplaceLink(string linkPath, string targetDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Windows directory junction support is not yet implemented."
            );
        }

        var parentDir = Path.GetDirectoryName(linkPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var info = new DirectoryInfo(linkPath);
        if (info.LinkTarget is not null)
        {
            // LinkTarget detects broken symlinks too (where Directory/File.Exists return false),
            // and File.Delete unlinks only the symlink itself without touching the target directory.
            File.Delete(linkPath);
        }
        else if (Directory.Exists(linkPath))
        {
            Directory.Delete(linkPath, recursive: true);
        }
        else
        {
            File.Delete(linkPath);
        }

        Directory.CreateSymbolicLink(linkPath, targetDirectory);
    }
}