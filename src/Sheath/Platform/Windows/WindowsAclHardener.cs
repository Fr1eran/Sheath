using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Sheath.Core;

namespace Sheath.Platform.Windows;

internal static class WindowsAclHardener
{
    private static readonly EnumerationOptions SafeRecursiveEnumeration = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };

    [SupportedOSPlatform("windows")]
    private static class WellKnownSids
    {
        public static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
        public static readonly SecurityIdentifier BuiltinAdministrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        public static readonly SecurityIdentifier BuiltinUsers = new(WellKnownSidType.BuiltinUsersSid, null);
    }

    public static void HardenServicePaths(SheathPaths paths)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Windows ACL hardening is only supported on Windows."
            );
        }

        HardenDirectory(paths.SystemScopeLibDir);
        HardenDirectoryRecursive(paths.SystemScopeLibexecDir);
        HardenDirectoryRecursive(paths.SystemConfigDir);
        if (File.Exists(paths.SystemServiceManifestPath))
        {
            HardenFile(paths.SystemServiceManifestPath);
        }
    }

    [SupportedOSPlatform("windows")]
    private static DirectoryInfo HardenDirectory(string directoryPath)
    {
        DirectoryInfo rootDir = new(directoryPath);
        if (!rootDir.Exists)
        {
            throw new DirectoryNotFoundException(
                $"Cannot harden ACLs because directory does not exist: {directoryPath}"
            );
        }

        DirectorySecurity rootSecurity = BuildProtectedDirectorySecurity();
        rootDir.SetAccessControl(rootSecurity);
        return rootDir;
    }

    [SupportedOSPlatform("windows")]
    private static void HardenDirectoryRecursive(string directoryPath)
    {
        DirectoryInfo rootDir = HardenDirectory(directoryPath);

        foreach (
            FileSystemInfo entry in rootDir.EnumerateFileSystemInfos("*", SafeRecursiveEnumeration)
        )
        {
            if (entry is DirectoryInfo subDir)
            {
                DirectorySecurity inheritedDirSecurity = new();
                inheritedDirSecurity.SetAccessRuleProtection(
                    isProtected: false,
                    preserveInheritance: false
                );
                subDir.SetAccessControl(inheritedDirSecurity);
            }
            else if (entry is FileInfo file)
            {
                FileSecurity inheritedFileSecurity = new();
                inheritedFileSecurity.SetAccessRuleProtection(
                    isProtected: false,
                    preserveInheritance: false
                );
                file.SetAccessControl(inheritedFileSecurity);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void HardenFile(string filePath)
    {
        FileInfo file = new(filePath);
        if (!file.Exists)
        {
            throw new FileNotFoundException(
                $"Cannot harden ACLs because file does not exist: {filePath}",
                filePath
            );
        }

        FileSecurity security = BuildProtectedFileSecurity();
        file.SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity BuildProtectedDirectorySecurity()
    {
        DirectorySecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        const InheritanceFlags inheritAll =
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        security.AddAccessRule(
            new FileSystemAccessRule(
                WellKnownSids.LocalSystem,
                FileSystemRights.FullControl,
                inheritAll,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        );
        security.AddAccessRule(
            new FileSystemAccessRule(
                WellKnownSids.BuiltinAdministrators,
                FileSystemRights.FullControl,
                inheritAll,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        );
        security.AddAccessRule(
            new FileSystemAccessRule(
                WellKnownSids.BuiltinUsers,
                FileSystemRights.ReadAndExecute,
                inheritAll,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        );

        return security;
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity BuildProtectedFileSecurity()
    {
        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        security.AddAccessRule(
            new FileSystemAccessRule(
                WellKnownSids.LocalSystem,
                FileSystemRights.FullControl,
                AccessControlType.Allow
            )
        );
        security.AddAccessRule(
            new FileSystemAccessRule(
                WellKnownSids.BuiltinAdministrators,
                FileSystemRights.FullControl,
                AccessControlType.Allow
            )
        );
        security.AddAccessRule(
            new FileSystemAccessRule(
                WellKnownSids.BuiltinUsers,
                FileSystemRights.Read,
                AccessControlType.Allow
            )
        );

        return security;
    }
}
