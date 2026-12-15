using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sheath.Core;
using Sheath.Orchestration;

namespace Sheath.Tests;

public sealed class CoreManagerTests : IDisposable
{
    private readonly SheathPaths _paths;
    private readonly CoreStore _coreStore;
    private readonly SettingsStore _settingsStore;
    private readonly string _tempRoot;

    public CoreManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-cm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
        _coreStore = new CoreStore(_paths);
        _settingsStore = new SettingsStore(_paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Install_CachedVersion_ActivatesWithoutNetworkAndReportsAlreadyCached()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync("1.14.0", ct);
        await InstallDummyVersionAsync("1.14.1", ct);
        await _coreStore.ActivateAsync("1.14.0", ct);

        CoreManager manager = CreateManager(new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)));
        int httpCalls = 0;
        using var handler = new FakeHttpMessageHandler(_ =>
        {
            httpCalls++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        using var httpClient = new HttpClient(handler);
        var releaseClient = new GitHubReleaseClient(httpClient);

        CoreInstallResult result = await manager.InstallAsync(releaseClient, "v1.14.1", ct: ct);

        Assert.Equal(0, httpCalls);
        Assert.True(result.AlreadyCached);
        Assert.Equal("1.14.1", result.Version);

        CoreManifestDto manifest = await _coreStore.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", manifest.CurrentVersion);
        Assert.Equal("1.14.0", manifest.PreviousVersion);
    }

    [Fact]
    public async Task Install_RemoteRelease_DownloadsExtractsInspectsCommitsAndReportsProgress()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] binBytes = "sing-box-1.14.9"u8.ToArray();
        (string assetName, byte[] archiveBytes, string archiveSha) =
            await CreateArchiveAsync("1.14.9", binBytes, ct);
        string downloadUrl = $"https://github.com/SagerNet/sing-box/releases/download/v1.14.9/{assetName}";

        using var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                return JsonResponse(CreateReleaseJson(
                    "v1.14.9",
                    prerelease: false,
                    assetName,
                    downloadUrl,
                    archiveSha,
                    archiveBytes.Length
                ));
            }

            if (url == downloadUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(archiveBytes),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var httpClient = new HttpClient(handler);
        var releaseClient = new GitHubReleaseClient(httpClient);

        var runner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            "sing-box version 1.14.9\n\nEnvironment: go1.24.0 linux/amd64\nTags: with_gvisor,with_utls\n",
            string.Empty
        ));
        CoreManager manager = CreateManager(runner);

        var reported = new List<DownloadProgress>();
        var progress = new SyncProgress<DownloadProgress>(reported.Add);

        CoreInstallResult result = await manager.InstallAsync(
            releaseClient,
            progress: progress,
            ct: ct
        );

        Assert.Equal("1.14.9", result.Version);
        Assert.False(result.AlreadyCached);
        Assert.NotEmpty(reported);

        CoreManifestDto manifest = await _coreStore.LoadManifestAsync(ct);
        Assert.Equal("1.14.9", manifest.CurrentVersion);
    }

    [Fact]
    public async Task List_ReturnsSortedEntriesWithFlagsAndExternalCore()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync("1.14.0", ct);
        await InstallDummyVersionAsync("1.14.2", ct);
        await InstallDummyVersionAsync("1.15.0-rc.1", ct);

        await _coreStore.ActivateAsync("1.14.0", ct);
        await _coreStore.ActivateAsync("1.14.2", ct);

        CoreManager manager = CreateManager(
            new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)),
            new CoreLocator(_paths, pathOverride: string.Empty, defaultCandidatesOverride: [])
        );

        CoreListResult list = await manager.ListAsync(ct);

        Assert.False(list.PreferSystemCore);
        Assert.Null(list.ExternalCore);
        Assert.Equal(3, list.Entries.Count);

        // Sorted descending: 1.15.0-rc.1, 1.14.2 (current), 1.14.0 (previous)
        Assert.Equal("1.15.0-rc.1", list.Entries[0].Version);
        Assert.Equal("1.14.2", list.Entries[1].Version);
        Assert.True(list.Entries[1].IsCurrent);
        Assert.Equal("1.14.0", list.Entries[2].Version);
        Assert.True(list.Entries[2].IsPrevious);
    }

    [Fact]
    public async Task Use_SupportsVersionPreviousSystemAndRejectsInvalidSelectors()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync("1.14.0", ct);
        await InstallDummyVersionAsync("1.14.1", ct);
        await InstallDummyVersionAsync("1.15.0-rc.1", ct);
        await _coreStore.ActivateAsync("1.14.0", ct);
        await _coreStore.ActivateAsync("1.14.1", ct);

        CoreManager manager = CreateManager(
            new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)),
            new CoreLocator(_paths, pathOverride: string.Empty, defaultCandidatesOverride: [])
        );

        // --system
        CoreUseResult sysResult = await manager.UseAsync(system: true, ct: ct);
        Assert.True(sysResult.PreferSystemCore);
        Assert.Null(sysResult.ExternalCore);
        Assert.True((await _settingsStore.LoadAsync(ct)).PreferSystemCore);

        // <version> (clears prefer_system_core)
        CoreUseResult versionResult = await manager.UseAsync(rawVersion: "v1.14.1", ct: ct);
        Assert.Equal("1.14.1", versionResult.Version);
        Assert.False(versionResult.PreferSystemCore);
        Assert.False((await _settingsStore.LoadAsync(ct)).PreferSystemCore);

        // --previous
        CoreUseResult prevResult = await manager.UseAsync(previous: true, ct: ct);
        Assert.Equal("1.14.0", prevResult.Version);
        Assert.False(prevResult.PreferSystemCore);

        // Invalid selector combinations
        await Assert.ThrowsAsync<ArgumentException>(() => manager.UseAsync(ct: ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            manager.UseAsync(rawVersion: "1.14.0", previous: true, ct: ct));
    }

    [Fact]
    public async Task Cleanup_DryRunAndExecute_RemovesOldAndPreviousWhileKeepingCurrent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync("1.14.0", ct);
        await InstallDummyVersionAsync("1.14.1", ct);
        await InstallDummyVersionAsync("1.14.2", ct);
        await _coreStore.ActivateAsync("1.14.1", ct);
        await _coreStore.ActivateAsync("1.14.2", ct);

        CoreManager manager = CreateManager(new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)));

        CoreCleanupResult preview = await manager.CleanupAsync(dryRun: true, ct);
        Assert.True(preview.DryRun);
        Assert.Equal(2, preview.PlannedVersions.Count);
        Assert.Contains("1.14.0", preview.PlannedVersions);
        Assert.Contains("1.14.1", preview.PlannedVersions);

        CoreCleanupResult cleanup = await manager.CleanupAsync(dryRun: false, ct);
        Assert.False(cleanup.DryRun);
        Assert.Equal(2, cleanup.PlannedVersions.Count);
        Assert.Equal(2, cleanup.RemovedVersions.Count);
        Assert.Empty(cleanup.SkippedVersions);

        CoreManifestDto manifest = await _coreStore.LoadManifestAsync(ct);
        Assert.Single(manifest.Versions);
        Assert.Equal("1.14.2", manifest.CurrentVersion);
        Assert.Null(manifest.PreviousVersion);
    }

    private CoreManager CreateManager(IProcessRunner runner, CoreLocator? locator = null) =>
        new(
            _paths,
            _coreStore,
            _settingsStore,
            new CoreInspector(runner),
            locator
        );

    private async Task InstallDummyVersionAsync(string version, CancellationToken ct)
    {
        string binaryPath = _paths.GetCoreVersionBinaryPath(version);
        Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
        byte[] bytes = Encoding.UTF8.GetBytes($"dummy-{version}");
        await File.WriteAllBytesAsync(binaryPath, bytes, ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                binaryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await _coreStore.CommitInstallAsync(version, sha256, maxKeep: int.MaxValue, ct: ct);
    }

    private static async Task<(string AssetName, byte[] ArchiveBytes, string Sha256)> CreateArchiveAsync(
        string version,
        byte[] binaryBytes,
        CancellationToken ct
    )
    {
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            var other => throw new PlatformNotSupportedException($"Unsupported arch: {other}"),
        };

        string os = OperatingSystem.IsWindows() ? "windows" : "linux";
        string ext = OperatingSystem.IsWindows() ? "zip" : "tar.gz";
        string baseName = $"sing-box-{version}-{os}-{arch}";
        string assetName = $"{baseName}.{ext}";

        await using var ms = new MemoryStream();
        if (OperatingSystem.IsWindows())
        {
            using var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true);
            ZipArchiveEntry entry = zip.CreateEntry($"{baseName}/{SheathPaths.CoreExecutableName}");
            await using Stream entryStream = await entry.OpenAsync(ct);
            await entryStream.WriteAsync(binaryBytes, ct);
        }
        else
        {
            await using var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true);
            await using var tar = new TarWriter(gzip, leaveOpen: true);
            await using var dataStream = new MemoryStream(binaryBytes);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, $"{baseName}/{SheathPaths.CoreExecutableName}")
            {
                DataStream = dataStream,
            };
            await tar.WriteEntryAsync(entry, ct);
        }

        byte[] archiveBytes = ms.ToArray();
        string sha = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        return (assetName, archiveBytes, sha);
    }

    private static string CreateReleaseJson(
        string tagName,
        bool prerelease,
        string assetName,
        string downloadUrl,
        string sha256,
        long size
    ) =>
        JsonSerializer.Serialize(new
        {
            tag_name = tagName,
            body = string.Empty,
            prerelease,
            draft = false,
            published_at = "2026-12-01T00:00:00Z",
            assets = new[]
            {
                new
                {
                    name = assetName,
                    browser_download_url = downloadUrl,
                    size,
                    digest = $"sha256:{sha256}",
                },
            },
        });

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
