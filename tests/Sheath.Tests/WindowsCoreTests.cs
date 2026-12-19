using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class WindowsCoreTests : IDisposable
{
    private readonly string _tempRoot;

    public WindowsCoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-win-core-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractAllAsync_WindowsReleaseZipLayout_StripsTopLevelFolderAndSkipsDosDirectoryEntries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_tempRoot, "sing-box-1.14.9-windows-amd64.zip");
        string destDir = Path.Combine(_tempRoot, "out-win-zip");
        const string outerDir = "sing-box-1.14.9-windows-amd64";
        const int dosDirectoryAttribute = 0x10;

        await CreateZipAsync(
            archivePath,
            [
                new ZipFixtureEntry($"{outerDir}/", ExternalAttributes: dosDirectoryAttribute),
                new ZipFixtureEntry($"{outerDir}/{SheathPaths.CoreExecutableName}", "mz-sing-box-binary"),
                new ZipFixtureEntry($"{outerDir}/LICENSE", "gpl-v3-license"),
            ],
            ct
        );

        await ArchiveExtractor.ExtractAllAsync(archivePath, destDir, ct);

        Assert.False(Directory.Exists(Path.Combine(destDir, outerDir)));
        Assert.Equal(
            "mz-sing-box-binary",
            await File.ReadAllTextAsync(Path.Combine(destDir, SheathPaths.CoreExecutableName), ct)
        );
        Assert.Equal(
            "gpl-v3-license",
            await File.ReadAllTextAsync(Path.Combine(destDir, "LICENSE"), ct)
        );
    }

    [Fact]
    public async Task ExtractAllAsync_WindowsZipWithBackslashSeparators_ExtractsAndFlattensCleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_tempRoot, "sing-box-1.14.9-windows-arm64.zip");
        string destDir = Path.Combine(_tempRoot, "out-win-backslash-zip");
        const string outerDir = "sing-box-1.14.9-windows-arm64";

        await CreateZipAsync(
            archivePath,
            [
                new ZipFixtureEntry($"{outerDir}\\"),
                new ZipFixtureEntry($"{outerDir}\\{SheathPaths.CoreExecutableName}", "arm64-binary"),
                new ZipFixtureEntry($"{outerDir}\\LICENSE", "license-text"),
            ],
            ct
        );

        await ArchiveExtractor.ExtractAllAsync(archivePath, destDir, ct);

        Assert.False(Directory.Exists(Path.Combine(destDir, outerDir)));
        Assert.Equal(
            "arm64-binary",
            await File.ReadAllTextAsync(Path.Combine(destDir, SheathPaths.CoreExecutableName), ct)
        );
        Assert.Equal(
            "license-text",
            await File.ReadAllTextAsync(Path.Combine(destDir, "LICENSE"), ct)
        );
    }

    [Fact]
    public async Task ExtractAllAsync_WindowsReleaseZip_ContainsSingBoxExeOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_tempRoot, "sing-box-1.14.9-windows-amd64-exe.zip");
        string destDir = Path.Combine(_tempRoot, "out-win-exe");
        const string outerDir = "sing-box-1.14.9-windows-amd64";

        await CreateZipAsync(
            archivePath,
            [
                new ZipFixtureEntry($"{outerDir}/sing-box.exe", "pe-executable-bytes"),
                new ZipFixtureEntry($"{outerDir}/LICENSE", "license"),
            ],
            ct
        );

        await ArchiveExtractor.ExtractAllAsync(archivePath, destDir, ct);

        string extractedExe = Path.Combine(destDir, "sing-box.exe");
        Assert.True(File.Exists(extractedExe));
        Assert.Equal("pe-executable-bytes", await File.ReadAllTextAsync(extractedExe, ct));
    }

    [Fact]
    public async Task CommitInstallAsync_LockedOldVersionDirectoryOnWindows_SkipsLockedVersionWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
        var store = new CoreStore(paths);

        await InstallDummyVersionAsync(paths, store, "1.14.0", "bin-0", ct);
        await Task.Delay(5, ct);
        await InstallDummyVersionAsync(paths, store, "1.14.1", "bin-1", ct);
        await Task.Delay(5, ct);
        await InstallDummyVersionAsync(paths, store, "1.14.2", "bin-2", ct);

        // Prepare 1.14.3 on disk before committing install.
        // With maxKeep: 2, Current (1.14.3) and Previous (1.14.2) are protected;
        // 1.14.0 and 1.14.1 are excess and targeted for pruning.
        string newBinaryPath = paths.GetCoreVersionBinaryPath("1.14.3");
        Directory.CreateDirectory(Path.GetDirectoryName(newBinaryPath)!);
        byte[] newBytes = "bin-3"u8.ToArray();
        await File.WriteAllBytesAsync(newBinaryPath, newBytes, ct);
        string newSha = Convert.ToHexStringLower(SHA256.HashData(newBytes));

        string lockedFilePath = paths.GetCoreVersionBinaryPath("1.14.0");
        CorePruneResult pruneResult;
        using (new FileStream(lockedFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            pruneResult = await store.CommitInstallAsync("1.14.3", newSha, maxKeep: 2, ct: ct);
        }

        Assert.Equal(["1.14.1"], pruneResult.RemovedVersions);
        Assert.Equal(["1.14.0"], pruneResult.SkippedVersions);
        Assert.True(Directory.Exists(paths.GetCoreVersionDir("1.14.0")));
        Assert.False(Directory.Exists(paths.GetCoreVersionDir("1.14.1")));

        CoreManifestDto manifest = await store.LoadManifestAsync(ct);
        Assert.Equal("1.14.3", manifest.CurrentVersion);
        Assert.Equal("1.14.2", manifest.PreviousVersion);
        Assert.True(manifest.Versions.ContainsKey("1.14.0"));
        Assert.False(manifest.Versions.ContainsKey("1.14.1"));
        Assert.True(manifest.Versions.ContainsKey("1.14.2"));
        Assert.True(manifest.Versions.ContainsKey("1.14.3"));

        // Once the file lock is released, cleanup removes the previously skipped version cleanly.
        CorePruneResult cleanupResult = await store.CleanupAsync(ct);
        Assert.Contains("1.14.0", cleanupResult.RemovedVersions);
        Assert.Empty(cleanupResult.SkippedVersions);
        Assert.False(Directory.Exists(paths.GetCoreVersionDir("1.14.0")));
    }

    private static async Task InstallDummyVersionAsync(
        SheathPaths paths,
        CoreStore store,
        string version,
        string content,
        CancellationToken ct
    )
    {
        string binaryPath = paths.GetCoreVersionBinaryPath(version);
        Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        await File.WriteAllBytesAsync(binaryPath, bytes, ct);

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await store.CommitInstallAsync(version, sha256, maxKeep: int.MaxValue, ct: ct);
    }

    private static async Task CreateZipAsync(
        string archivePath,
        IEnumerable<ZipFixtureEntry> entries,
        CancellationToken ct
    )
    {
        await using FileStream fs = File.Create(archivePath);
        await using var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);

        foreach (ZipFixtureEntry item in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(item.Name);
            if (item.ExternalAttributes != 0)
            {
                entry.ExternalAttributes = item.ExternalAttributes;
            }

            if (item.Content is not null)
            {
                await using Stream entryStream = await entry.OpenAsync(ct);
                byte[] bytes = Encoding.UTF8.GetBytes(item.Content);
                await entryStream.WriteAsync(bytes, ct);
            }
        }
    }

    private sealed record ZipFixtureEntry(
        string Name,
        string? Content = null,
        int ExternalAttributes = 0
    );
}
