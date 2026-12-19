using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class ArchiveExtractorTests : IDisposable
{
    private const UnixFileMode ExpectedExecutableMode =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead
        | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead
        | UnixFileMode.OtherExecute;

    private const UnixFileMode ExpectedRegularFileMode =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead
        | UnixFileMode.OtherRead;

    private readonly string _tempRoot;

    public ArchiveExtractorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-extractor-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(".tar.gz", "sing-box-1.14.9-linux-amd64")]
    [InlineData(".zip", "sing-box-1.14.9-windows-amd64")]
    public async Task ExtractAllAsync_SingleTopLevelFolder_StripsFolderAndSetsPermissions(
        string extension,
        string outerDir
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_tempRoot, $"sing-box{extension}");
        string destDir = Path.Combine(_tempRoot, $"out-{extension.TrimStart('.')}");

        if (extension == ".tar.gz")
        {
            await CreateTarGzAsync(
                archivePath,
                [
                    new TarFixtureEntry(TarEntryType.Directory, $"{outerDir}/"),
                    new TarFixtureEntry(TarEntryType.RegularFile, $"{outerDir}/{SheathPaths.CoreExecutableName}",
                        "binary-data"),
                    new TarFixtureEntry(TarEntryType.RegularFile, $"{outerDir}/libcronet.so", "cronet-lib"),
                    new TarFixtureEntry(TarEntryType.RegularFile, $"{outerDir}/LICENSE", "mit-license"),
                ],
                ct
            );
        }
        else
        {
            await CreateZipAsync(
                archivePath,
                [
                    new ZipFixtureEntry($"{outerDir}/"),
                    new ZipFixtureEntry($"{outerDir}/{SheathPaths.CoreExecutableName}", "binary-data"),
                    new ZipFixtureEntry($"{outerDir}/libcronet.so", "cronet-lib"),
                    new ZipFixtureEntry($"{outerDir}/LICENSE", "mit-license"),
                ],
                ct
            );
        }

        await ArchiveExtractor.ExtractAllAsync(archivePath, destDir, ct);

        Assert.False(Directory.Exists(Path.Combine(destDir, outerDir)));
        Assert.Equal("binary-data",
            await File.ReadAllTextAsync(Path.Combine(destDir, SheathPaths.CoreExecutableName), ct));
        Assert.Equal("cronet-lib", await File.ReadAllTextAsync(Path.Combine(destDir, "libcronet.so"), ct));
        Assert.Equal("mit-license", await File.ReadAllTextAsync(Path.Combine(destDir, "LICENSE"), ct));

        AssertExtractedUnixPermissions(destDir, SheathPaths.CoreExecutableName, "libcronet.so", "LICENSE");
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

    [Theory]
    [InlineData(".tar.gz")]
    [InlineData(".zip")]
    public async Task ExtractAllAsync_FlatArchiveWithoutOuterFolder_ExtractsAllFilesDirectly(string extension)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_tempRoot, $"flat{extension}");
        string destDir = Path.Combine(_tempRoot, $"out-flat-{extension.TrimStart('.')}");

        if (extension == ".tar.gz")
        {
            await CreateTarGzAsync(
                archivePath,
                [
                    new TarFixtureEntry(TarEntryType.RegularFile, SheathPaths.CoreExecutableName, "flat-bin"),
                    new TarFixtureEntry(TarEntryType.RegularFile, "libcronet.so", "flat-lib"),
                    new TarFixtureEntry(TarEntryType.RegularFile, $"nested/{SheathPaths.CoreExecutableName}",
                        "nested-copy"),
                ],
                ct
            );
        }
        else
        {
            await CreateZipAsync(
                archivePath,
                [
                    new ZipFixtureEntry(SheathPaths.CoreExecutableName, "flat-bin"),
                    new ZipFixtureEntry("libcronet.so", "flat-lib"),
                    new ZipFixtureEntry($"nested/{SheathPaths.CoreExecutableName}", "nested-copy"),
                ],
                ct
            );
        }

        await ArchiveExtractor.ExtractAllAsync(archivePath, destDir, ct);

        Assert.Equal("flat-bin",
            await File.ReadAllTextAsync(Path.Combine(destDir, SheathPaths.CoreExecutableName), ct));
        Assert.Equal("flat-lib", await File.ReadAllTextAsync(Path.Combine(destDir, "libcronet.so"), ct));
        Assert.Equal("nested-copy",
            await File.ReadAllTextAsync(Path.Combine(destDir, "nested", SheathPaths.CoreExecutableName), ct));

        AssertExtractedUnixPermissions(
            destDir,
            SheathPaths.CoreExecutableName,
            "libcronet.so",
            Path.Combine("nested", SheathPaths.CoreExecutableName)
        );
    }

    [Theory]
    [InlineData(".tar.gz")]
    [InlineData(".zip")]
    public async Task ExtractAllAsync_MissingCoreExecutable_ThrowsFileNotFoundException(string extension)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_tempRoot, $"missing{extension}");
        string destDir = Path.Combine(_tempRoot, $"out-missing-{extension.TrimStart('.')}");

        if (extension == ".tar.gz")
        {
            await CreateTarGzAsync(
                archivePath,
                [
                    new TarFixtureEntry(TarEntryType.RegularFile, "pkg/libcronet.so", "cronet-lib"),
                    new TarFixtureEntry(TarEntryType.RegularFile, "pkg/LICENSE", "mit-license"),
                ],
                ct
            );
        }
        else
        {
            await CreateZipAsync(
                archivePath,
                [
                    new ZipFixtureEntry("pkg/libcronet.so", "cronet-lib"),
                    new ZipFixtureEntry("pkg/LICENSE", "mit-license"),
                ],
                ct
            );
        }

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            ArchiveExtractor.ExtractAllAsync(archivePath, destDir, ct)
        );
    }

    [Theory]
    [InlineData(".tar.gz", "../evil")]
    [InlineData(".tar.gz", "/etc/passwd")]
    [InlineData(".tar.gz", "C:evil")]
    [InlineData(".tar.gz", "./sing-box")]
    [InlineData(".zip", "../evil")]
    [InlineData(".zip", "\\evil")]
    [InlineData(".zip", "C:\\evil")]
    [InlineData(".zip", "pkg//evil")]
    public async Task ExtractAllAsync_PathTraversalEntry_ThrowsInvalidDataException(
        string extension,
        string unsafeEntryPath
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_tempRoot, $"traversal-{Guid.NewGuid():N}{extension}");
        string destDir = Path.Combine(_tempRoot, "nested", $"out-{Guid.NewGuid():N}");

        if (extension == ".tar.gz")
        {
            await CreateTarGzAsync(
                archivePath,
                [new TarFixtureEntry(TarEntryType.RegularFile, unsafeEntryPath, "pwned")],
                ct
            );
        }
        else
        {
            await CreateZipAsync(
                archivePath,
                [new ZipFixtureEntry(unsafeEntryPath, "pwned")],
                ct
            );
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ArchiveExtractor.ExtractAllAsync(archivePath, destDir, ct)
        );

        Assert.False(File.Exists(Path.Combine(_tempRoot, "nested", "evil")));
    }

    [Fact]
    public async Task ExtractAllAsync_TarGzWithSymlinkEntry_SkipsSymlinkAndExtractsRegularFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_tempRoot, "symlink.tar.gz");
        string destDir = Path.Combine(_tempRoot, "out-symlink");
        const string outerDir = "sing-box-1.14.9";

        await CreateTarGzAsync(
            archivePath,
            [
                new TarFixtureEntry(TarEntryType.RegularFile, $"{outerDir}/{SheathPaths.CoreExecutableName}",
                    "binary-data"),
                new TarFixtureEntry(TarEntryType.RegularFile, $"{outerDir}/libcronet.so", "cronet-lib"),
                new TarFixtureEntry(TarEntryType.SymbolicLink, $"{outerDir}/evil-link", LinkName: "../outside-secret"),
                new TarFixtureEntry(TarEntryType.HardLink, $"{outerDir}/hard-link",
                    LinkName: $"{outerDir}/{SheathPaths.CoreExecutableName}"),
            ],
            ct
        );

        await ArchiveExtractor.ExtractAllAsync(archivePath, destDir, ct);

        Assert.True(File.Exists(Path.Combine(destDir, SheathPaths.CoreExecutableName)));
        Assert.True(File.Exists(Path.Combine(destDir, "libcronet.so")));
        Assert.False(Path.Exists(Path.Combine(destDir, "evil-link")));
        Assert.False(Path.Exists(Path.Combine(destDir, "hard-link")));
    }

    [Fact]
    public async Task ExtractAllAsync_ZipWithUnixSymlinkEntry_SkipsSymlink()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_tempRoot, "symlink.zip");
        string destDir = Path.Combine(_tempRoot, "out-zip-symlink");
        const int unixSymlinkAttributes = unchecked((int)(0xA1FFu << 16));

        await CreateZipAsync(
            archivePath,
            [
                new ZipFixtureEntry($"pkg/{SheathPaths.CoreExecutableName}", "binary-data"),
                new ZipFixtureEntry("pkg/evil-link", "../outside-secret", unixSymlinkAttributes),
            ],
            ct
        );

        await ArchiveExtractor.ExtractAllAsync(archivePath, destDir, ct);

        Assert.True(File.Exists(Path.Combine(destDir, SheathPaths.CoreExecutableName)));
        Assert.False(Path.Exists(Path.Combine(destDir, "evil-link")));
    }

    private static void AssertExtractedUnixPermissions(
        string destDir,
        string executableRelativePath,
        params string[] regularRelativePaths
    )
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(
            ExpectedExecutableMode,
            File.GetUnixFileMode(Path.Combine(destDir, executableRelativePath))
        );

        foreach (string relativePath in regularRelativePaths)
        {
            Assert.Equal(
                ExpectedRegularFileMode,
                File.GetUnixFileMode(Path.Combine(destDir, relativePath))
            );
        }
    }

    private static async Task CreateTarGzAsync(
        string archivePath,
        IEnumerable<TarFixtureEntry> entries,
        CancellationToken ct
    )
    {
        await using FileStream fs = File.Create(archivePath);
        await using var gzip = new GZipStream(fs, CompressionMode.Compress);
        await using var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true);

        foreach (TarFixtureEntry item in entries)
        {
            var entry = new PaxTarEntry(item.EntryType, item.Name);
            if (item.LinkName is not null)
            {
                entry.LinkName = item.LinkName;
            }

            if (item.Content is not null)
            {
                await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(item.Content));
                entry.DataStream = ms;
                await tar.WriteEntryAsync(entry, ct);
            }
            else
            {
                await tar.WriteEntryAsync(entry, ct);
            }
        }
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

    private sealed record TarFixtureEntry(
        TarEntryType EntryType,
        string Name,
        string? Content = null,
        string? LinkName = null
    );

    private sealed record ZipFixtureEntry(
        string Name,
        string? Content = null,
        int ExternalAttributes = 0
    );
}