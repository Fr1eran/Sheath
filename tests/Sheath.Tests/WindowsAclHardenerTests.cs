using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Sheath.Core;
using Sheath.Platform.Windows;

namespace Sheath.Tests;

public sealed class WindowsAclHardenerTests : IDisposable
{
    private readonly string _tempRoot;

    public WindowsAclHardenerTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "sheath-win-acl-tests-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempRoot))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            RestoreCurrentUserFullControl(_tempRoot);
        }

        Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task HardenServicePaths_SetsProtectedDaclsOnBinConfigAndManifest()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows ACL test requires Windows.");
            return;
        }

        SheathPaths paths = CreateTestPaths();
        Directory.CreateDirectory(paths.SystemScopeLibexecDir);
        Directory.CreateDirectory(paths.SystemConfigDir);
        Directory.CreateDirectory(Path.Combine(paths.SystemConfigDir, "sub"));

        string hostBin = paths.SystemServiceHostBinaryPath;
        string configFile = Path.Combine(paths.SystemConfigDir, "sub", "config.json");
        await File.WriteAllTextAsync(hostBin, "stub-host", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(configFile, "{}", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            paths.SystemServiceManifestPath,
            """{"schema_version":1}""",
            TestContext.Current.CancellationToken
        );

        WindowsAclHardener.HardenServicePaths(paths);

        AssertHardenedDirectoryDacl(paths.SystemScopeLibDir);
        AssertHardenedDirectoryDacl(paths.SystemScopeLibexecDir);
        AssertHardenedDirectoryDacl(paths.SystemConfigDir);
        AssertHardenedFileDacl(paths.SystemServiceManifestPath, FileSystemRights.Read);

        // Verify child entries inherited only the hardened parent rules (no stray explicit user write ACEs).
        AssertInheritedChildDacl(hostBin);
        AssertInheritedChildDacl(configFile);
    }

    [Fact]
    public void HardenServicePaths_MissingTargetDirectory_ThrowsDirectoryNotFoundException()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows ACL test requires Windows.");
            return;
        }

        SheathPaths paths = CreateTestPaths();

        Assert.Throws<DirectoryNotFoundException>(() =>
            WindowsAclHardener.HardenServicePaths(paths)
        );
    }

    [Fact]
    public async Task HardenServicePaths_MissingManifest_SkipsManifestAndHardensParentDir()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows ACL test requires Windows.");
            return;
        }

        SheathPaths paths = CreateTestPaths();
        Directory.CreateDirectory(paths.SystemScopeLibexecDir);
        Directory.CreateDirectory(paths.SystemConfigDir);

        WindowsAclHardener.HardenServicePaths(paths);

        AssertHardenedDirectoryDacl(paths.SystemScopeLibDir);
        AssertHardenedDirectoryDacl(paths.SystemScopeLibexecDir);
        AssertHardenedDirectoryDacl(paths.SystemConfigDir);

        if (Environment.IsPrivilegedProcess)
        {
            // An elevated installer creating the manifest immediately afterward inherits the protected parent DACL.
            await File.WriteAllTextAsync(
                paths.SystemServiceManifestPath,
                """{"schema_version":1}""",
                TestContext.Current.CancellationToken
            );
            AssertInheritedChildDacl(paths.SystemServiceManifestPath);
        }
        else
        {
            // Non-elevated users are blocked from creating or modifying files inside the hardened root directory.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                File.WriteAllTextAsync(
                    paths.SystemServiceManifestPath,
                    """{"schema_version":1}""",
                    TestContext.Current.CancellationToken
                )
            );
        }
    }

    private SheathPaths CreateTestPaths() =>
        SheathPaths.CreateForPlatform(
            isWindows: true,
            programDataDir: _tempRoot
        );

    [SupportedOSPlatform("windows")]
    private static void AssertHardenedDirectoryDacl(string directoryPath)
    {
        DirectorySecurity security = new DirectoryInfo(directoryPath).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);

        FileSystemAccessRule[] rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

        Assert.Equal(3, rules.Length);
        const InheritanceFlags expectedInheritance =
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        Assert.All(rules, rule => Assert.Equal(expectedInheritance, rule.InheritanceFlags));
        AssertHasRule(
            rules,
            WellKnownSidType.LocalSystemSid,
            FileSystemRights.FullControl,
            expectedInherited: false
        );
        AssertHasRule(
            rules,
            WellKnownSidType.BuiltinAdministratorsSid,
            FileSystemRights.FullControl,
            expectedInherited: false
        );
        AssertHasRule(
            rules,
            WellKnownSidType.BuiltinUsersSid,
            FileSystemRights.ReadAndExecute,
            expectedInherited: false
        );
    }

    [SupportedOSPlatform("windows")]
    private static void AssertHardenedFileDacl(string filePath, FileSystemRights expectedUsersRights)
    {
        FileSecurity security = new FileInfo(filePath).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);

        FileSystemAccessRule[] rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

        Assert.Equal(3, rules.Length);
        AssertHasRule(
            rules,
            WellKnownSidType.LocalSystemSid,
            FileSystemRights.FullControl,
            expectedInherited: false
        );
        AssertHasRule(
            rules,
            WellKnownSidType.BuiltinAdministratorsSid,
            FileSystemRights.FullControl,
            expectedInherited: false
        );
        AssertHasRule(
            rules,
            WellKnownSidType.BuiltinUsersSid,
            expectedUsersRights,
            expectedInherited: false
        );
    }

    [SupportedOSPlatform("windows")]
    private static void AssertInheritedChildDacl(string filePath)
    {
        FileSecurity security = new FileInfo(filePath).GetAccessControl();
        Assert.False(security.AreAccessRulesProtected);

        FileSystemAccessRule[] rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

        Assert.Equal(3, rules.Length);
        Assert.All(rules, rule => Assert.True(rule.IsInherited));
        AssertHasRule(
            rules,
            WellKnownSidType.LocalSystemSid,
            FileSystemRights.FullControl,
            expectedInherited: true
        );
        AssertHasRule(
            rules,
            WellKnownSidType.BuiltinAdministratorsSid,
            FileSystemRights.FullControl,
            expectedInherited: true
        );
        AssertHasRule(
            rules,
            WellKnownSidType.BuiltinUsersSid,
            FileSystemRights.ReadAndExecute,
            expectedInherited: true
        );
    }

    [SupportedOSPlatform("windows")]
    private static void AssertHasRule(
        IReadOnlyList<FileSystemAccessRule> rules,
        WellKnownSidType sidType,
        FileSystemRights expectedRights,
        bool expectedInherited
    )
    {
        SecurityIdentifier expectedSid = new(sidType, null);
        FileSystemAccessRule? match = rules.FirstOrDefault(r =>
            expectedSid.Equals(r.IdentityReference)
            && r.AccessControlType == AccessControlType.Allow
            && r.IsInherited == expectedInherited
        );

        Assert.NotNull(match);
        Assert.Equal(expectedRights | FileSystemRights.Synchronize, match.FileSystemRights | FileSystemRights.Synchronize);
        if ((expectedRights & FileSystemRights.Write) == 0)
        {
            Assert.Equal(0, (int)(match.FileSystemRights & FileSystemRights.Write));
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestoreCurrentUserFullControl(string rootPath)
    {
        SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is null)
        {
            return;
        }

        DirectoryInfo root = new(rootPath);
        DirectorySecurity rootSecurity = new();
        rootSecurity.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        rootSecurity.AddAccessRule(
            new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        );
        root.SetAccessControl(rootSecurity);

        foreach (
            FileSystemInfo entry in root.EnumerateFileSystemInfos(
                "*",
                new EnumerationOptions { RecurseSubdirectories = true }
            )
        )
        {
            if (entry is DirectoryInfo dir)
            {
                DirectorySecurity dirSec = new();
                dirSec.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                dir.SetAccessControl(dirSec);
            }
            else if (entry is FileInfo file)
            {
                FileSecurity fileSec = new();
                fileSec.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                file.SetAccessControl(fileSec);
            }
        }
    }
}
