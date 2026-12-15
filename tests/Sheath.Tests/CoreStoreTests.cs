using System.Security.Cryptography;
using System.Text;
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
    public async Task ActivateAsync_TracksCurrentAndPrevious()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync("1.14.0", "bin-1.14.0", ct);
        CoreManifestDto afterFirst = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.0", afterFirst.CurrentVersion);
        Assert.Null(afterFirst.PreviousVersion);

        await InstallDummyVersionAsync("1.14.1", "bin-1.14.1", ct);
        CoreManifestDto afterSecond = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", afterSecond.CurrentVersion);
        Assert.Equal("1.14.0", afterSecond.PreviousVersion);

        await _store.ActivateAsync("1.14.0", ct);
        CoreManifestDto afterThird = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.0", afterThird.CurrentVersion);
        Assert.Equal("1.14.1", afterThird.PreviousVersion);
    }

    [Fact]
    public async Task ActivatePreviousAsync_RestoresPreviousAndThrowsWhenMissing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _store.ActivatePreviousAsync(ct)
        );

        await InstallDummyVersionAsync("1.14.0", "v0", ct);
        await InstallDummyVersionAsync("1.14.1", "v1", ct);
        await _store.ActivateAsync("1.14.0", ct);
        await _store.ActivateAsync("1.14.1", ct);

        string restored = await _store.ActivatePreviousAsync(ct);
        Assert.Equal("1.14.0", restored);

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.0", manifest.CurrentVersion);
        Assert.Equal("1.14.1", manifest.PreviousVersion);
    }

    [Fact]
    public async Task CleanupAsync_DryRunAndExecution_RemovesPreviousAndKeepsCurrent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync("1.14.0", "v0", ct);
        await InstallDummyVersionAsync("1.14.1", "v1", ct);
        await InstallDummyVersionAsync("1.14.2", "v2", ct);

        await _store.ActivateAsync("1.14.0", ct);
        await _store.ActivateAsync("1.14.1", ct); // Current = 1.14.1, Previous = 1.14.0

        IReadOnlyList<string> dryRun = await _store.GetCleanupCandidatesAsync(ct);
        Assert.Equal(2, dryRun.Count);
        Assert.Contains("1.14.0", dryRun);
        Assert.Contains("1.14.2", dryRun);
        Assert.True(Directory.Exists(_paths.GetCoreVersionDir("1.14.0")));

        CorePruneResult cleanupResult = await _store.CleanupAsync(ct);
        Assert.Equal(2, cleanupResult.RemovedVersions.Count);
        Assert.Empty(cleanupResult.SkippedVersions);
        Assert.Contains("1.14.0", cleanupResult.RemovedVersions);
        Assert.Contains("1.14.2", cleanupResult.RemovedVersions);

        CoreManifestDto afterCleanup = await _store.LoadManifestAsync(ct);
        Assert.Single(afterCleanup.Versions);
        Assert.True(afterCleanup.Versions.ContainsKey("1.14.1"));
        Assert.Equal("1.14.1", afterCleanup.CurrentVersion);
        Assert.Null(afterCleanup.PreviousVersion);
        Assert.False(Directory.Exists(_paths.GetCoreVersionDir("1.14.0")));
    }

    [Fact]
    public async Task EnsureVersionIntegrityAsync_VerifiesSha256AndThrowsOnTamperOrMissing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync("1.14.0", "good-binary", ct);
        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);

        string verifiedPath = await _store.EnsureVersionIntegrityAsync(manifest, "1.14.0", ct);
        Assert.Equal(_paths.GetCoreVersionBinaryPath("1.14.0"), verifiedPath);

        // Tamper binary
        await File.WriteAllBytesAsync(verifiedPath, "tampered"u8.ToArray(), ct);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.EnsureVersionIntegrityAsync(manifest, "1.14.0", ct)
        );

        // Missing binary
        File.Delete(verifiedPath);
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            _store.EnsureVersionIntegrityAsync(manifest, "1.14.0", ct)
        );

        // Unregistered version
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _store.EnsureVersionIntegrityAsync(manifest, "9.9.9", ct)
        );
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"schema_version": 0}""")]
    [InlineData("""{"schema_version": 2}""")]
    public async Task LoadManifestAsync_InvalidSchemaVersionOrNullJson_ThrowsInvalidDataException(string json)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string manifestPath = _paths.CoreManifestPath;
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await File.WriteAllTextAsync(manifestPath, json, ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => _store.LoadManifestAsync(ct));
    }

    [Fact]
    public void SheathPaths_FlatLayout_ResolvesExpectedPaths()
    {
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "cores"),
            _paths.CoresDir
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "cores", "versions"),
            _paths.CoreVersionsDir
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "cores", "versions", "1.14.0"),
            _paths.GetCoreVersionDir("1.14.0")
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "cores", "versions", "1.14.0", SheathPaths.CoreExecutableName),
            _paths.GetCoreVersionBinaryPath("1.14.0")
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "cores", "manifest.json"),
            _paths.CoreManifestPath
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "state"),
            _paths.StateDir
        );
        Assert.Equal(
            Path.Combine(_paths.ConfigRoot, "settings.json"),
            _paths.SettingsFilePath
        );
    }

    [Fact]
    public async Task CommitInstallAsync_RegistersActivatesAndPrunesAndRollsBackOnIntegrityFailure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 5; i++)
        {
            await InstallDummyVersionAsync($"1.14.{i}", $"v{i}", ct);
            await Task.Delay(5, ct);
        }

        await _store.ActivateAsync("1.14.4", ct);

        // Prepare 1.14.5 on disk without registering it first
        string binPath = _paths.GetCoreVersionBinaryPath("1.14.5");
        Directory.CreateDirectory(Path.GetDirectoryName(binPath)!);
        byte[] binBytes = "v5"u8.ToArray();
        await File.WriteAllBytesAsync(binPath, binBytes, ct);
        string binSha = Convert.ToHexStringLower(SHA256.HashData(binBytes));

        // Wrong SHA must fail integrity before saving anything to manifest
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.CommitInstallAsync("1.14.5", "0000", maxKeep: 5, ct: ct)
        );
        CoreManifestDto afterFailed = await _store.LoadManifestAsync(ct);
        Assert.False(afterFailed.Versions.ContainsKey("1.14.5"));
        Assert.Equal("1.14.4", afterFailed.CurrentVersion);

        CorePruneResult pruned = await _store.CommitInstallAsync(
            "1.14.5",
            binSha,
            maxKeep: 5,
            ct: ct
        );

        Assert.Equal(["1.14.0"], pruned.RemovedVersions);
        Assert.Empty(pruned.SkippedVersions);
        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("1.14.5", manifest.CurrentVersion);
        Assert.Equal("1.14.4", manifest.PreviousVersion);
        Assert.Equal(5, manifest.Versions.Count);
        Assert.False(Directory.Exists(_paths.GetCoreVersionDir("1.14.0")));
    }

    [Fact]
    public async Task PruneAndCleanup_LockedDirectoryOnWindows_SkipsAndReportsSkippedVersions()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync("1.14.0", "v0", ct);
        await Task.Delay(5, ct);
        await InstallDummyVersionAsync("1.14.1", "v1", ct);
        await Task.Delay(5, ct);
        await InstallDummyVersionAsync("1.14.2", "v2", ct);

        await _store.ActivateAsync("1.14.1", ct);
        await _store.ActivateAsync("1.14.2", ct);

        using (File.Open(_paths.GetCoreVersionBinaryPath("1.14.0"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            CorePruneResult pruneResult = await _store.ActivateAndPruneAsync("1.14.2", maxKeep: 2, ct: ct);
            Assert.Empty(pruneResult.RemovedVersions);
            Assert.Equal(["1.14.0"], pruneResult.SkippedVersions);

            CorePruneResult cleanupResult = await _store.CleanupAsync(ct);
            Assert.Equal(["1.14.1"], cleanupResult.RemovedVersions);
            Assert.Equal(["1.14.0"], cleanupResult.SkippedVersions);
        }

        CoreManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.True(manifest.Versions.ContainsKey("1.14.0"));
        Assert.False(manifest.Versions.ContainsKey("1.14.1"));
        Assert.True(manifest.Versions.ContainsKey("1.14.2"));
        Assert.Null(manifest.PreviousVersion);
    }

    private async Task InstallDummyVersionAsync(
        string version,
        string content,
        CancellationToken ct
    )
    {
        string binaryPath = _paths.GetCoreVersionBinaryPath(version);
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
        await _store.CommitInstallAsync(version, sha256, maxKeep: int.MaxValue, ct: ct);
    }
}
