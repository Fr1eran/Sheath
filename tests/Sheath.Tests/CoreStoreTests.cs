using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class CoreStoreTests : IDisposable
{
    private readonly SheathPaths _paths;
    private readonly CoreStore _store;
    private readonly string _tempRoot;

    public CoreStoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-store-test-{Guid.NewGuid():N}");
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
        _store = new CoreStore(_paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ActivateAsync_CreatesAndReplacesChannelSymlinkAndTracksPrevious()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", "bin-1.14.0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", "bin-1.14.1", ct);

        if (OperatingSystem.IsWindows())
        {
            await Assert.ThrowsAsync<PlatformNotSupportedException>(() =>
                _store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct)
            );
            return;
        }

        await _store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        string currentDir = _paths.GetChannelCurrentDir(CoreChannel.Stable);
        Assert.Equal(
            _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.0"),
            new DirectoryInfo(currentDir).LinkTarget
        );
        Assert.True(File.Exists(_paths.GetChannelCurrentBinaryPath(CoreChannel.Stable)));

        await _store.ActivateAsync(CoreChannel.Stable, "1.14.1", ct: ct);
        Assert.Equal(
            _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.1"),
            new DirectoryInfo(currentDir).LinkTarget
        );

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", manifest.Stable.CurrentVersion);
        Assert.Equal("1.14.0", manifest.Stable.PreviousVersion);
        Assert.Null(manifest.Stable.PendingVersion);
    }

    [Fact]
    public void ReplaceLink_ReplacesRegularDirectoryAndBrokenSymlink()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() =>
                DirectoryLink.ReplaceLink(
                    Path.Combine(_tempRoot, "link"),
                    Path.Combine(_tempRoot, "target")
                )
            );
            return;
        }

        string linkPath = Path.Combine(_tempRoot, "cores", "stable", "current");
        string target1 = Path.Combine(_tempRoot, "target1");
        string target2 = Path.Combine(_tempRoot, "target2");
        Directory.CreateDirectory(target1);
        Directory.CreateDirectory(target2);

        // Pre-existing regular directory with leftover file
        Directory.CreateDirectory(linkPath);
        File.WriteAllText(Path.Combine(linkPath, "stale"), "old");

        DirectoryLink.ReplaceLink(linkPath, target1);
        Assert.Equal(target1, new DirectoryInfo(linkPath).LinkTarget);

        // Delete target1 so linkPath becomes a broken symlink, then replace with target2
        Directory.Delete(target1);
        DirectoryLink.ReplaceLink(linkPath, target2);
        Assert.Equal(target2, new DirectoryInfo(linkPath).LinkTarget);
    }

    [Fact]
    public async Task ActivateAsync_SetsActiveChannelOnFirstInstallOnlyUnlessSwitched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Unstable, "1.14.0-rc.1", "rc1", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", "stable1", ct);

        // First install ever on Unstable -> ActiveChannel switches to Unstable automatically
        await _store.ActivateAsync(CoreChannel.Unstable, "1.14.0-rc.1", ct: ct);
        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal(CoreChannel.Unstable, manifest.ActiveChannel);

        // Installing Stable without switchActiveChannel keeps ActiveChannel as Unstable
        await _store.ActivateAsync(
            CoreChannel.Stable,
            "1.14.0",
            switchActiveChannel: false,
            ct: ct
        );
        manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal(CoreChannel.Unstable, manifest.ActiveChannel);

        // Explicit switchActiveChannel updates ActiveChannel to Stable
        await _store.ActivateAsync(
            CoreChannel.Stable,
            "1.14.0",
            switchActiveChannel: true,
            ct: ct
        );
        manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal(CoreChannel.Stable, manifest.ActiveChannel);
    }

    [Fact]
    public async Task ApplyPendingIfAnyAsync_AppliesValidAndRecoversFromCorruptOrMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", "v0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", "v1", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.2", "v2", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.3", "v3", ct);

        await _store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        // 1. Valid pending
        await _store.StagePendingAsync(CoreChannel.Stable, "1.14.1", ct);
        (string? applied, string? warning) = await _store.ApplyPendingIfAnyAsync(
            CoreChannel.Stable,
            ct
        );
        Assert.Equal("1.14.1", applied);
        Assert.Null(warning);

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", manifest.Stable.CurrentVersion);
        Assert.Equal("1.14.0", manifest.Stable.PreviousVersion);
        Assert.Null(manifest.Stable.PendingVersion);

        // 2. Corrupt pending binary -> clears PendingVersion and returns warning
        await _store.StagePendingAsync(CoreChannel.Stable, "1.14.2", ct);
        await File.WriteAllTextAsync(
            _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.2"),
            "tampered-bytes",
            ct
        );
        (applied, warning) = await _store.ApplyPendingIfAnyAsync(CoreChannel.Stable, ct);
        Assert.Null(applied);
        Assert.NotNull(warning);

        manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", manifest.Stable.CurrentVersion);
        Assert.Null(manifest.Stable.PendingVersion);

        // 3. Missing pending binary -> clears PendingVersion and returns warning
        await _store.StagePendingAsync(CoreChannel.Stable, "1.14.3", ct);
        File.Delete(_paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.3"));
        (applied, warning) = await _store.ApplyPendingIfAnyAsync(CoreChannel.Stable, ct);
        Assert.Null(applied);
        Assert.NotNull(warning);

        manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", manifest.Stable.CurrentVersion);
        Assert.Null(manifest.Stable.PendingVersion);
    }

    [Fact]
    public async Task DowngradeAsync_RestoresPreviousAndThrowsWhenMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", "v0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", "v1", ct);

        await _store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _store.DowngradeAsync(CoreChannel.Stable, ct)
        );

        await _store.ActivateAsync(CoreChannel.Stable, "1.14.1", ct: ct);
        string restored = await _store.DowngradeAsync(
            CoreChannel.Stable,
            ct
        );

        Assert.Equal("1.14.0", restored);

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.0", manifest.Stable.CurrentVersion);
        Assert.Equal("1.14.1", manifest.Stable.PreviousVersion);
        Assert.Equal(
            _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.0"),
            new DirectoryInfo(_paths.GetChannelCurrentDir(CoreChannel.Stable)).LinkTarget
        );
    }

    [Fact]
    public async Task PruneChannelAsync_KeepsFiveAndProtectsCurrentPreviousAndPending()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        for (int i = 1; i <= 8; i++)
        {
            await InstallDummyVersionAsync(CoreChannel.Stable, $"1.14.{i}", $"v{i}", ct);
            await Task.Delay(5, ct);
        }

        // Current = 1.14.2 (old), Previous = 1.14.1 (oldest), Pending = 1.14.3
        await _store.ActivateAsync(CoreChannel.Stable, "1.14.1", ct: ct);
        await _store.ActivateAsync(CoreChannel.Stable, "1.14.2", ct: ct);
        await _store.StagePendingAsync(CoreChannel.Stable, "1.14.3", ct);

        IReadOnlyList<string> removed = await _store.PruneChannelAsync(
            CoreChannel.Stable,
            maxKeep: 5,
            ct: ct
        );

        // Protected: 1.14.1, 1.14.2, 1.14.3 (3); remaining budget 2 keeps newest 1.14.8, 1.14.7
        Assert.Equal(3, removed.Count);
        Assert.Contains("1.14.4", removed);
        Assert.Contains("1.14.5", removed);
        Assert.Contains("1.14.6", removed);

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal(5, manifest.Stable.Versions.Count);
        foreach (string kept in new[] { "1.14.1", "1.14.2", "1.14.3", "1.14.7", "1.14.8" })
        {
            Assert.True(manifest.Stable.Versions.ContainsKey(kept));
            Assert.True(Directory.Exists(_paths.GetChannelVersionDir(CoreChannel.Stable, kept)));
        }

        foreach (string deleted in removed)
        {
            Assert.False(manifest.Stable.Versions.ContainsKey(deleted));
            Assert.False(
                Directory.Exists(_paths.GetChannelVersionDir(CoreChannel.Stable, deleted))
            );
        }
    }

    [Fact]
    public async Task CleanupChannelAsync_DryRunAndExecution_RemovesPreviousAndKeepsCurrentAndPending()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", "v0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", "v1", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.2", "v2", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.3", "v3", ct);

        await _store.ActivateAsync(CoreChannel.Stable, "1.14.1", ct: ct);
        await _store.ActivateAsync(CoreChannel.Stable, "1.14.2", ct: ct); // Previous = 1.14.1
        await _store.StagePendingAsync(CoreChannel.Stable, "1.14.3", ct); // Pending = 1.14.3

        // Dry run: lists 1.14.0 and 1.14.1 without modifying files or manifest
        IReadOnlyList<string> planned = await _store.CleanupChannelAsync(
            CoreChannel.Stable,
            dryRun: true,
            ct: ct
        );
        Assert.Equal(2, planned.Count);
        Assert.Contains("1.14.0", planned);
        Assert.Contains("1.14.1", planned);

        CoreManifestDto afterDryRun = await _store.LoadManifestAsync(ct);
        Assert.Equal(4, afterDryRun.Stable.Versions.Count);
        Assert.Equal("1.14.1", afterDryRun.Stable.PreviousVersion);
        Assert.True(Directory.Exists(_paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.1")));

        // Actual cleanup: removes 1.14.0 & 1.14.1, clears PreviousVersion, preserves Current & Pending
        IReadOnlyList<string> removed = await _store.CleanupChannelAsync(
            CoreChannel.Stable,
            dryRun: false,
            ct: ct
        );
        Assert.Equal(2, removed.Count);
        Assert.Contains("1.14.0", removed);
        Assert.Contains("1.14.1", removed);

        CoreManifestDto afterCleanup = await _store.LoadManifestAsync(ct);
        Assert.Null(afterCleanup.Stable.PreviousVersion);
        Assert.Equal("1.14.2", afterCleanup.Stable.CurrentVersion);
        Assert.Equal("1.14.3", afterCleanup.Stable.PendingVersion);
        Assert.Equal(2, afterCleanup.Stable.Versions.Count);
        Assert.False(Directory.Exists(_paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.0")));
        Assert.False(Directory.Exists(_paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.1")));
        Assert.True(Directory.Exists(_paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.2")));
        Assert.True(Directory.Exists(_paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.3")));
    }

    [Fact]
    public async Task FindChannelForVersion_LocatesAcrossChannelsAndPrefersActiveChannel()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", "s0", ct);
        await InstallDummyVersionAsync(CoreChannel.Unstable, "1.15.0-alpha.1", "u0", ct);

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal(CoreChannel.Stable, CoreStore.FindChannelForVersion(manifest, "1.14.0"));
        Assert.Equal(
            CoreChannel.Unstable,
            CoreStore.FindChannelForVersion(manifest, "1.15.0-alpha.1")
        );
        Assert.Null(CoreStore.FindChannelForVersion(manifest, "9.9.9"));
    }

    [Fact]
    public async Task ComputeCompanionLibraryHashesAsync_RecordsDynamicLibrariesOnlyAndReturnsNullWhenNone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string emptyDir = Path.Combine(_tempRoot, "no-companions");
        Directory.CreateDirectory(emptyDir);
        await File.WriteAllTextAsync(Path.Combine(emptyDir, SheathPaths.CoreExecutableName), "bin", ct);
        await File.WriteAllTextAsync(Path.Combine(emptyDir, "LICENSE"), "mit", ct);

        Assert.Null(await CoreStore.ComputeCompanionLibraryHashesAsync(emptyDir, ct));

        string versionDir = Path.Combine(_tempRoot, "with-companions");
        Directory.CreateDirectory(Path.Combine(versionDir, "sub"));
        Directory.CreateDirectory(Path.Combine(versionDir, "native"));

        await File.WriteAllTextAsync(Path.Combine(versionDir, SheathPaths.CoreExecutableName), "bin", ct);
        await File.WriteAllTextAsync(Path.Combine(versionDir, "LICENSE"), "mit", ct);
        await File.WriteAllTextAsync(Path.Combine(versionDir, "README.txt"), "readme", ct);
        await File.WriteAllTextAsync(Path.Combine(versionDir, "sub", "notes.md"), "notes", ct);

        byte[] soBytes = "so-bytes"u8.ToArray();
        byte[] dllBytes = "dll-bytes"u8.ToArray();
        byte[] dylibBytes = "dylib-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(Path.Combine(versionDir, "libcronet.so"), soBytes, ct);
        await File.WriteAllBytesAsync(Path.Combine(versionDir, "sub", "helper.DLL"), dllBytes, ct);
        await File.WriteAllBytesAsync(Path.Combine(versionDir, "native", "libextra.dylib"), dylibBytes, ct);

        Dictionary<string, string>? hashes = await CoreStore.ComputeCompanionLibraryHashesAsync(versionDir, ct);

        Assert.NotNull(hashes);
        Assert.Equal(StringComparer.Ordinal, hashes.Comparer);
        Assert.Equal(3, hashes.Count);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(soBytes)), hashes["libcronet.so"]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(dllBytes)), hashes["sub/helper.DLL"]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(dylibBytes)), hashes["native/libextra.dylib"]);
    }

    [Fact]
    public async Task EnsureVersionIntegrityAsync_VerifiesCompanionLibrariesAndIgnoresLicenseChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string versionDir = _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.9");
        Directory.CreateDirectory(versionDir);

        byte[] binBytes = "sing-box-bin"u8.ToArray();
        byte[] cronetBytes = "cronet-so"u8.ToArray();
        string binaryPath = _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.9");
        string licensePath = Path.Combine(versionDir, "LICENSE");

        await File.WriteAllBytesAsync(binaryPath, binBytes, ct);
        await File.WriteAllBytesAsync(Path.Combine(versionDir, "libcronet.so"), cronetBytes, ct);
        await File.WriteAllTextAsync(licensePath, "original-license", ct);

        Dictionary<string, string>? companions = await CoreStore.ComputeCompanionLibraryHashesAsync(versionDir, ct);
        string binSha = Convert.ToHexStringLower(SHA256.HashData(binBytes));
        await _store.RegisterInstalledAsync(CoreChannel.Stable, "1.14.9", binSha, companions, ct);

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.NotNull(manifest.Stable.Versions["1.14.9"].CompanionSha256);

        await File.WriteAllTextAsync(licensePath, "modified-license", ct);
        Assert.Equal(
            binaryPath,
            await _store.EnsureVersionIntegrityAsync(CoreChannel.Stable, manifest.Stable, "1.14.9", ct)
        );

        File.Delete(licensePath);
        Assert.Equal(
            binaryPath,
            await _store.EnsureVersionIntegrityAsync(CoreChannel.Stable, manifest.Stable, "1.14.9", ct)
        );
    }

    [Fact]
    public async Task EnsureVersionIntegrityAsync_ThrowsWhenCompanionMissingTamperedOrEscaping()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string versionDir = _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.10");
        Directory.CreateDirectory(versionDir);

        byte[] binBytes = "sing-box-bin"u8.ToArray();
        byte[] cronetBytes = "cronet-so"u8.ToArray();
        string binaryPath = _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.10");
        string cronetPath = Path.Combine(versionDir, "libcronet.so");

        await File.WriteAllBytesAsync(binaryPath, binBytes, ct);
        await File.WriteAllBytesAsync(cronetPath, cronetBytes, ct);

        Dictionary<string, string>? companions = await CoreStore.ComputeCompanionLibraryHashesAsync(versionDir, ct);
        string binSha = Convert.ToHexStringLower(SHA256.HashData(binBytes));
        await _store.RegisterInstalledAsync(CoreChannel.Stable, "1.14.10", binSha, companions, ct);

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);

        await File.WriteAllTextAsync(cronetPath, "tampered-cronet", ct);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.EnsureVersionIntegrityAsync(CoreChannel.Stable, manifest.Stable, "1.14.10", ct)
        );

        File.Delete(cronetPath);
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            _store.EnsureVersionIntegrityAsync(CoreChannel.Stable, manifest.Stable, "1.14.10", ct)
        );

        manifest.Stable.Versions["1.14.10"] = manifest.Stable.Versions["1.14.10"] with
        {
            CompanionSha256 = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["../escape.so"] = "0000"
            }
        };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.EnsureVersionIntegrityAsync(CoreChannel.Stable, manifest.Stable, "1.14.10", ct)
        );
    }

    [Fact]
    public async Task LoadManifestAndEnsureIntegrity_SupportsLegacyEntryWithoutCompanionSha256s()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] binBytes = "legacy-bin"u8.ToArray();
        string binaryPath = _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.0");
        Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
        await File.WriteAllBytesAsync(binaryPath, binBytes, ct);

        string binSha = Convert.ToHexStringLower(SHA256.HashData(binBytes));
        string legacyJson = $$"""
                              {
                                "active_channel": "stable",
                                "stable": {
                                  "current_version": "1.14.0",
                                  "versions": {
                                    "1.14.0": {
                                      "version": "1.14.0",
                                      "sha256": "{{binSha}}",
                                      "installed_at_utc": "2026-01-01T00:00:00Z"
                                    }
                                  }
                                },
                                "unstable": {
                                  "versions": {}
                                }
                              }
                              """;

        Directory.CreateDirectory(Path.GetDirectoryName(_paths.GetCoreManifestPath())!);
        await File.WriteAllTextAsync(_paths.GetCoreManifestPath(), legacyJson, ct);

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal(SheathJsonContext.SupportedSchemaVersion, manifest.SchemaVersion);
        InstalledCoreEntry entry = manifest.Stable.Versions["1.14.0"];
        Assert.Null(entry.CompanionSha256);
        Assert.Equal(
            binaryPath,
            await _store.EnsureVersionIntegrityAsync(CoreChannel.Stable, manifest.Stable, "1.14.0", ct)
        );

        await _store.RegisterInstalledAsync(
            CoreChannel.Stable,
            "1.14.1",
            binSha,
            new Dictionary<string, string>(),
            ct
        );
        CoreManifestDto updated = await _store.LoadManifestAsync(ct);
        Assert.Null(updated.Stable.Versions["1.14.1"].CompanionSha256);
        string savedJson = await File.ReadAllTextAsync(_paths.GetCoreManifestPath(), ct);
        Assert.DoesNotContain("companion_sha256", savedJson, StringComparison.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(savedJson);
        Assert.Equal(1, doc.RootElement.GetProperty("schema_version").GetInt32());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"schema_version": 0}""")]
    [InlineData("""{"schema_version": 2}""")]
    public async Task LoadManifestAsync_InvalidSchemaVersionOrNullJson_ThrowsInvalidDataException(string json)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string manifestPath = _paths.GetCoreManifestPath();
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await File.WriteAllTextAsync(manifestPath, json, ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => _store.LoadManifestAsync(ct));
    }

    [Fact]
    public void SheathPaths_MultiCoreLayout_ResolvesExpectedPaths()
    {
        Assert.Equal("sing-box", SheathPaths.DefaultCoreId);
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "cores", "sing-box"),
            _paths.GetCoreDir()
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "cores", "sing-box", "manifest.json"),
            _paths.GetCoreManifestPath()
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "state", "sing-box"),
            _paths.GetCoreStateDir()
        );
        Assert.Equal(
            Path.Combine(_paths.ConfigRoot, "profiles", "sing-box"),
            _paths.GetProfilesDir()
        );

        Assert.Equal(
            Path.Combine(_paths.DataRoot, "cores", "mihomo", "manifest.json"),
            _paths.GetCoreManifestPath("mihomo")
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "state", "mihomo"),
            _paths.GetCoreStateDir("mihomo")
        );
        Assert.Equal(
            Path.Combine(_paths.ConfigRoot, "profiles", "mihomo"),
            _paths.GetProfilesDir("mihomo")
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "cores", "mihomo", "stable", "versions", "1.19.0"),
            _paths.GetChannelVersionDir(CoreChannel.Stable, "1.19.0", "mihomo")
        );
    }

    [Fact]
    public async Task CoreStore_IsolatesManifestsAndDirectoriesByCoreId()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", "sing-box-bin", ct);
        await _store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        var mihomoStore = new CoreStore(_paths, "mihomo");
        string mihomoBin = _paths.GetChannelVersionBinaryPath(CoreChannel.Unstable, "1.19.0-alpha.1", "mihomo");
        Directory.CreateDirectory(Path.GetDirectoryName(mihomoBin)!);
        byte[] mihomoBytes = "mihomo-bin"u8.ToArray();
        await File.WriteAllBytesAsync(mihomoBin, mihomoBytes, ct);
        await mihomoStore.RegisterInstalledAsync(
            CoreChannel.Unstable,
            "1.19.0-alpha.1",
            Convert.ToHexStringLower(SHA256.HashData(mihomoBytes)),
            ct: ct
        );
        await mihomoStore.ActivateAsync(CoreChannel.Unstable, "1.19.0-alpha.1", ct: ct);

        CoreManifestDto singBoxManifest = await _store.LoadManifestAsync(ct);
        CoreManifestDto mihomoManifest = await mihomoStore.LoadManifestAsync(ct);

        Assert.Equal(CoreChannel.Stable, singBoxManifest.ActiveChannel);
        Assert.Equal("1.14.0", singBoxManifest.Stable.CurrentVersion);
        Assert.Empty(singBoxManifest.Unstable.Versions);

        Assert.Equal(CoreChannel.Unstable, mihomoManifest.ActiveChannel);
        Assert.Equal("1.19.0-alpha.1", mihomoManifest.Unstable.CurrentVersion);
        Assert.Empty(mihomoManifest.Stable.Versions);
    }

    [Fact]
    public async Task CommitInstallAsync_RegistersActivatesAndPrunesAndRollsBackOnIntegrityFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 5; i++)
        {
            await InstallDummyVersionAsync(CoreChannel.Stable, $"1.14.{i}", $"v{i}", ct);
            await Task.Delay(5, ct);
        }

        await _store.ActivateAsync(CoreChannel.Stable, "1.14.4", ct: ct);

        // Prepare 1.14.5 on disk without registering it first
        string binPath = _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.5");
        Directory.CreateDirectory(Path.GetDirectoryName(binPath)!);
        byte[] binBytes = "v5"u8.ToArray();
        await File.WriteAllBytesAsync(binPath, binBytes, ct);
        string binSha = Convert.ToHexStringLower(SHA256.HashData(binBytes));

        // Wrong SHA must fail integrity before saving anything to manifest
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.CommitInstallAsync(CoreChannel.Stable, "1.14.5", "0000", maxKeep: 5, ct: ct)
        );
        CoreManifestDto afterFailed = await _store.LoadManifestAsync(ct);
        Assert.False(afterFailed.Stable.Versions.ContainsKey("1.14.5"));
        Assert.Equal("1.14.4", afterFailed.Stable.CurrentVersion);

        IReadOnlyList<string> pruned = await _store.CommitInstallAsync(
            CoreChannel.Stable,
            "1.14.5",
            binSha,
            switchActiveChannel: true,
            maxKeep: 5,
            ct: ct
        );

        Assert.Equal(["1.14.0"], pruned);
        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal(CoreChannel.Stable, manifest.ActiveChannel);
        Assert.Equal("1.14.5", manifest.Stable.CurrentVersion);
        Assert.Equal("1.14.4", manifest.Stable.PreviousVersion);
        Assert.Equal(5, manifest.Stable.Versions.Count);
        Assert.False(Directory.Exists(_paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.0")));
        Assert.Equal(
            _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.5"),
            new DirectoryInfo(_paths.GetChannelCurrentDir(CoreChannel.Stable)).LinkTarget
        );
    }

    [Fact]
    public async Task RegisterAndStagePendingAsync_RegistersAndSetsPendingVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string binPath = _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.6");
        Directory.CreateDirectory(Path.GetDirectoryName(binPath)!);
        byte[] binBytes = "v6"u8.ToArray();
        await File.WriteAllBytesAsync(binPath, binBytes, ct);
        string binSha = Convert.ToHexStringLower(SHA256.HashData(binBytes));

        await _store.RegisterAndStagePendingAsync(CoreChannel.Stable, "1.14.6", binSha, ct: ct);

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.True(manifest.Stable.Versions.ContainsKey("1.14.6"));
        Assert.Equal("1.14.6", manifest.Stable.PendingVersion);
        Assert.Null(manifest.Stable.CurrentVersion);
    }

    private async Task InstallDummyVersionAsync(
        CoreChannel channel,
        string version,
        string content,
        CancellationToken ct
    )
    {
        string binaryPath = _paths.GetChannelVersionBinaryPath(channel, version);
        Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        await File.WriteAllBytesAsync(binaryPath, bytes, ct);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                binaryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await _store.RegisterInstalledAsync(channel, version, sha256, ct: ct);
    }
}