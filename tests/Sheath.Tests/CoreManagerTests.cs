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
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        CoreManager manager = CreateManager(new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)));

        CoreInstallResult? result = await manager.TryActivateCachedInstallAsync("v1.14.1", ct: ct);

        Assert.NotNull(result);
        Assert.True(result.AlreadyCached);
        Assert.Equal(CoreChannel.Stable, result.Channel);
        Assert.Equal("1.14.1", result.Version);

        CoreManifestDto manifest = await _coreStore.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", manifest.Stable.CurrentVersion);
        Assert.Equal("1.14.0", manifest.Stable.PreviousVersion);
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

        Assert.Null(await manager.TryActivateCachedInstallAsync(null, ct: ct));

        CoreInstallPlan plan = await manager.ResolveInstallReleaseAsync(
            releaseClient,
            rawVersion: null,
            ct: ct
        );
        Assert.Equal(CoreChannel.Stable, plan.TargetChannel);
        Assert.True(plan.IsFreshEnvironment);
        Assert.False(plan.AlreadyCached);

        var reported = new List<DownloadProgress>();
        var progress = new SyncProgress<DownloadProgress>(reported.Add);

        CoreInstallResult result = await manager.ExecuteInstallAsync(releaseClient, plan, progress, ct);

        Assert.Equal("1.14.9", result.Version);
        Assert.False(result.AlreadyCached);
        Assert.NotEmpty(reported);

        CoreManifestDto manifest = await _coreStore.LoadManifestAsync(ct);
        Assert.Equal("1.14.9", manifest.Stable.CurrentVersion);
        Assert.Equal(CoreChannel.Stable, manifest.ActiveChannel);
    }

    [Fact]
    public async Task Upgrade_PrepareDownloadApply_SupportsDeferApplyAndUpToDate()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        byte[] binBytes = "sing-box-1.14.2"u8.ToArray();
        (string assetName, byte[] archiveBytes, string archiveSha) =
            await CreateArchiveAsync("1.14.2", binBytes, ct);
        string downloadUrl = $"https://github.com/SagerNet/sing-box/releases/download/v1.14.2/{assetName}";

        using var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                return JsonResponse(CreateReleaseJson(
                    "v1.14.2",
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
            "sing-box version 1.14.2\n",
            string.Empty
        ));
        CoreManager manager = CreateManager(runner);

        CoreUpgradePlan plan = await manager.PrepareUpgradeAsync(releaseClient, ct: ct);
        Assert.False(plan.IsUpToDate);
        Assert.False(plan.AlreadyCached);
        Assert.Equal("1.14.2", plan.Asset.Version);

        CoreDownloadedUpgrade downloaded = await manager.DownloadUpgradeAsync(releaseClient, plan, ct: ct);

        // Defer: stages pending without switching CurrentVersion
        CoreUpgradeResult deferred = await manager.ApplyUpgradeAsync(
            plan,
            CoreUpgradeApplyMode.Defer,
            downloaded,
            ct
        );
        Assert.Equal(CoreUpgradeApplyMode.Defer, deferred.ApplyMode);

        CoreManifestDto afterDefer = await _coreStore.LoadManifestAsync(ct);
        Assert.Equal("1.14.0", afterDefer.Stable.CurrentVersion);
        Assert.Equal("1.14.2", afterDefer.Stable.PendingVersion);

        // Prepare again: now cached, Apply activates immediately
        CoreUpgradePlan cachedPlan = await manager.PrepareUpgradeAsync(releaseClient, ct: ct);
        Assert.True(cachedPlan.AlreadyCached);

        CoreUpgradeResult applied = await manager.ApplyUpgradeAsync(
            cachedPlan,
            CoreUpgradeApplyMode.Apply,
            ct: ct
        );
        Assert.Equal(CoreUpgradeApplyMode.Apply, applied.ApplyMode);

        CoreManifestDto afterApply = await _coreStore.LoadManifestAsync(ct);
        Assert.Equal("1.14.2", afterApply.Stable.CurrentVersion);
        Assert.Null(afterApply.Stable.PendingVersion);

        // Prepare again: now up to date
        CoreUpgradePlan upToDate = await manager.PrepareUpgradeAsync(releaseClient, ct: ct);
        Assert.True(upToDate.IsUpToDate);
        Assert.Equal("1.14.2", upToDate.CurrentVersion);
    }

    [Fact]
    public async Task List_ReturnsSortedEntriesWithFlagsAndExternalCore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.2", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.3", ct);
        await InstallDummyVersionAsync(CoreChannel.Unstable, "1.15.0-rc.1", ct);

        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.2", ct: ct);
        await _coreStore.StagePendingAsync(CoreChannel.Stable, "1.14.3", ct);

        CoreManager manager = CreateManager(
            new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)),
            new CoreLocator(_paths, pathOverride: string.Empty, defaultCandidatesOverride: [])
        );

        CoreListResult list = await manager.ListAsync(ct: ct);

        Assert.Equal(CoreChannel.Stable, list.ActiveChannel);
        Assert.False(list.PreferSystemCore);
        Assert.Null(list.ExternalCore);
        Assert.Equal(4, list.Entries.Count);

        // Stable entries sorted descending: 1.14.3 (pending), 1.14.2 (active+current), 1.14.0 (previous)
        Assert.Equal("1.14.3", list.Entries[0].Version);
        Assert.True(list.Entries[0].IsPending);
        Assert.Equal("1.14.2", list.Entries[1].Version);
        Assert.True(list.Entries[1].IsActive);
        Assert.True(list.Entries[1].IsCurrent);
        Assert.Equal("1.14.0", list.Entries[2].Version);
        Assert.True(list.Entries[2].IsPrevious);
        Assert.Equal("1.15.0-rc.1", list.Entries[3].Version);
    }

    [Fact]
    public async Task Use_SupportsVersionChannelPreviousSystemAndCandidates()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", ct);
        await InstallDummyVersionAsync(CoreChannel.Unstable, "1.15.0-rc.1", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.1", ct: ct);
        await _coreStore.ActivateAsync(CoreChannel.Unstable, "1.15.0-rc.1", switchActiveChannel: false, ct: ct);

        CoreManager manager = CreateManager(
            new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)),
            new CoreLocator(_paths, pathOverride: string.Empty, defaultCandidatesOverride: [])
        );

        // --system
        CoreUseSystemResult sysResult = await manager.UseSystemCoreAsync(ct);
        Assert.Null(sysResult.ExternalCore);
        Assert.True(SettingsStore.GetPreferSystemCore(await _settingsStore.LoadAsync(ct)));

        // --unstable (clears prefer_system_core and switches active channel)
        CoreUseResult channelResult = await manager.UseChannelAsync(CoreChannel.Unstable, ct);
        Assert.Equal(CoreChannel.Unstable, channelResult.Channel);
        Assert.Equal("1.15.0-rc.1", channelResult.Version);
        Assert.False(SettingsStore.GetPreferSystemCore(await _settingsStore.LoadAsync(ct)));

        // <version>
        CoreUseResult versionResult = await manager.UseVersionAsync("v1.14.1", ct);
        Assert.Equal(CoreChannel.Stable, versionResult.Channel);
        Assert.Equal("1.14.1", versionResult.Version);

        // --previous
        CoreUseResult prevResult = await manager.UsePreviousAsync(ct);
        Assert.Equal(CoreChannel.Stable, prevResult.Channel);
        Assert.Equal("1.14.0", prevResult.Version);

        // Candidates query + UseChoiceAsync
        IReadOnlyList<CoreVersionChoice> choices = await manager.GetUseCandidatesAsync(ct);
        Assert.Equal(3, choices.Count);
        CoreUseResult choiceResult = await manager.UseChoiceAsync(choices[^1], ct);
        Assert.Equal(CoreChannel.Unstable, choiceResult.Channel);
        Assert.Equal("1.15.0-rc.1", choiceResult.Version);
    }

    [Fact]
    public async Task Verify_ResolvesActiveOrExplicitAndChecksMinimumVersion()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.9", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.9", ct: ct);

        var runner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            "sing-box version 1.14.9\n\nTags: with_gvisor\n",
            string.Empty
        ));
        CoreManager manager = CreateManager(runner);

        CoreVerifyResult result = await manager.VerifyAsync(ct: ct);
        Assert.Equal(CoreSource.Managed, result.Source);
        Assert.Equal(CoreChannel.Stable, result.Channel);
        Assert.True(result.IsSupported);
        Assert.Equal("1.14.9", result.Metadata.Version.Raw);
        Assert.Contains("with_gvisor", result.Metadata.Tags);

        // Unsupported (< 1.14)
        var oldRunner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            "sing-box version 1.13.9\n",
            string.Empty
        ));
        CoreVerifyResult unsupported = await CreateManager(oldRunner).VerifyAsync("1.14.9", ct: ct);
        Assert.False(unsupported.IsSupported);
    }

    [Fact]
    public async Task Downgrade_And_Cleanup_PreviewAndExecute()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.2", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.1", ct: ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.2", ct: ct);

        CoreManager manager = CreateManager(new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)));

        CoreDowngradeResult downgraded = await manager.DowngradeAsync(CoreChannel.Stable, ct);
        Assert.Equal(CoreChannel.Stable, downgraded.Channel);
        Assert.Equal("1.14.1", downgraded.RestoredVersion);

        CoreCleanupPlan preview = await manager.PreviewCleanupAsync(CoreChannel.Stable, ct);
        Assert.Equal(2, preview.Candidates.Count);
        Assert.Contains("1.14.0", preview.Candidates);
        Assert.Contains("1.14.2", preview.Candidates);

        CoreCleanupResult cleanup = await manager.ExecuteCleanupAsync(preview, ct);
        Assert.Equal(2, cleanup.PlannedCount);
        Assert.Equal(2, cleanup.RemovedVersions.Count);

        CoreManifestDto manifest = await _coreStore.LoadManifestAsync(ct);
        Assert.Single(manifest.Stable.Versions);
        Assert.Equal("1.14.1", manifest.Stable.CurrentVersion);
        Assert.Null(manifest.Stable.PreviousVersion);
    }

    [Fact]
    public async Task PrepareForExecution_AppliesPendingUpgradeAndVerifiesIntegrity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await _coreStore.StagePendingAsync(CoreChannel.Stable, "1.14.1", ct);

        CoreManager manager = CreateManager(new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)));
        CoreExecutionPreparationResult result = await manager.PrepareForExecutionAsync(ct);

        Assert.Equal("1.14.1", result.AppliedPendingVersion);
        Assert.Null(result.PendingWarning);
        Assert.Equal(CoreSource.Managed, result.CoreBinary.Source);
        Assert.Equal(CoreChannel.Stable, result.CoreBinary.Channel);
        Assert.Equal("1.14.1", result.CoreBinary.Version);
        Assert.True(File.Exists(_paths.GetRunLockFilePath()));
    }

    [Fact]
    public async Task PrepareForExecution_CorruptPending_ClearsPendingWithWarningAndResolvesCurrent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await _coreStore.StagePendingAsync(CoreChannel.Stable, "1.14.1", ct);
        File.Delete(_paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.1"));

        CoreManager manager = CreateManager(new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)));
        CoreExecutionPreparationResult result = await manager.PrepareForExecutionAsync(ct);

        Assert.Null(result.AppliedPendingVersion);
        Assert.NotNull(result.PendingWarning);
        Assert.Contains("1.14.1", result.PendingWarning);
        Assert.Equal("1.14.0", result.CoreBinary.Version);

        CoreManifestDto manifest = await _coreStore.LoadManifestAsync(ct);
        Assert.Null(manifest.Stable.PendingVersion);
    }

    [Fact]
    public async Task PrepareForExecution_PreferSystemCore_SkipsPendingUpgradeAndResolvesSystem()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.1", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await _coreStore.StagePendingAsync(CoreChannel.Stable, "1.14.1", ct);
        await _settingsStore.SetPreferSystemCoreAsync(true, ct: ct);

        string systemDir = Path.Combine(_tempRoot, "sysbin");
        Directory.CreateDirectory(systemDir);
        string systemBin = Path.Combine(systemDir, SheathPaths.CoreExecutableName);
        await File.WriteAllTextAsync(systemBin, "system-sing-box", ct);
        File.SetUnixFileMode(
            systemBin,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );

        var locator = new CoreLocator(_paths, pathOverride: systemDir);
        CoreManager manager = CreateManager(
            new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)),
            locator
        );

        CoreExecutionPreparationResult result = await manager.PrepareForExecutionAsync(ct);

        Assert.Null(result.AppliedPendingVersion);
        Assert.Null(result.PendingWarning);
        Assert.Equal(CoreSource.Path, result.CoreBinary.Source);
        Assert.Equal(systemBin, result.CoreBinary.BinaryPath);

        CoreManifestDto manifest = await _coreStore.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", manifest.Stable.PendingVersion);
    }

    [Fact]
    public async Task PrepareForExecution_TamperedActiveBinary_ThrowsInvalidDataException()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallDummyVersionAsync(CoreChannel.Stable, "1.14.0", ct);
        await _coreStore.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await File.WriteAllTextAsync(
            _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.0"),
            "tampered",
            ct
        );

        CoreManager manager = CreateManager(new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)));

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.PrepareForExecutionAsync(ct));
    }

    private CoreManager CreateManager(IProcessRunner runner, CoreLocator? locator = null) =>
        new(
            _paths,
            _coreStore,
            _settingsStore,
            new CoreInspector(runner),
            locator,
            locator is not null ? new CoreBinaryResolver(_paths, locator) : null
        );

    private async Task InstallDummyVersionAsync(CoreChannel channel, string version, CancellationToken ct)
    {
        string binaryPath = _paths.GetChannelVersionBinaryPath(channel, version);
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
        await _coreStore.RegisterInstalledAsync(channel, version, sha256, ct: ct);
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
