using System.CommandLine;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sheath.Cli;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class CoreCommandTests : IDisposable
{
    private readonly SheathPaths _paths;
    private readonly string _tempRoot;

    public CoreCommandTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-core-cmd-test-{Guid.NewGuid():N}");
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));
        Directory.CreateDirectory(_tempRoot);
    }

    public static TheoryData<string[]> MutuallyExclusiveCases => new()
    {
        new[] { "core", "install", "--stable", "--unstable" },
        new[] { "core", "install", "--mirror", "https://mirror.example/", "--no-mirror" },
        new[] { "core", "upgrade", "--stable", "--unstable" },
        new[] { "core", "upgrade", "--apply", "--defer" },
        new[] { "core", "upgrade", "--mirror", "https://mirror.example/", "--no-mirror" },
        new[] { "core", "list", "--stable", "--unstable" },
        new[] { "core", "use", "1.14.0", "--stable" },
        new[] { "core", "use", "--stable", "--unstable" },
        new[] { "core", "use", "--previous", "--system" },
        new[] { "core", "use" },
        new[] { "core", "verify", "--stable", "--unstable" },
        new[] { "core", "downgrade", "--stable", "--unstable" },
        new[] { "core", "cleanup", "--stable", "--unstable" },
    };

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(MutuallyExclusiveCases))]
    public async Task CoreCommands_MutuallyExclusiveOrMissingNonInteractiveArgs_ReturnExitCode2(string[] args)
    {
        CommandResult result = await InvokeAsync(args);

        Assert.Equal(ExitCodes.InvalidArguments, result.ExitCode);
        Assert.Contains("ERROR:", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Program_RunAsync_CoreList_IsWiredAndReturnsSuccess()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);

        int exitCode = await Program.RunAsync(
            ["core", "list"],
            output,
            _paths,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("Active channel", stdout.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(_paths.SettingsFilePath));
    }

    [Fact]
    public async Task List_SortsVersionsDescendingViaSemVerAndShowsExternalInfo()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.0", "b0", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.2", "b2", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.10", "b10", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Unstable, "1.15.0-alpha.1", "u1", ct);

        await store.ActivateAsync(CoreChannel.Stable, "1.14.2", ct: ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.10", ct: ct);

        CommandResult result = await InvokeAsync(["core", "list"]);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        int idx10 = result.Stdout.IndexOf("1.14.10", StringComparison.Ordinal);
        int idx2 = result.Stdout.IndexOf("1.14.2", StringComparison.Ordinal);
        int idx0 = result.Stdout.IndexOf("1.14.0", StringComparison.Ordinal);
        Assert.True(idx10 >= 0 && idx2 > idx10 && idx0 > idx2, result.Stdout);
        Assert.Contains("1.15.0-alpha.1", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("current", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("previous", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("External core", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Use_System_SetsPreferSystemCoreWithoutDeletingManagedCores()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.0", "b0", ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        CommandResult result = await InvokeAsync(["core", "use", "--system"]);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        SheathSettingsDto settings = await new SettingsStore(_paths).LoadAsync(ct);
        Assert.True(SettingsStore.GetPreferSystemCore(settings));
        Assert.True(File.Exists(_paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.0")));
    }

    [Fact]
    public async Task Use_Version_SwitchesChannelAndClearsPreferSystemCore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.0", "s0", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Unstable, "1.15.0-rc.1", "u0", ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);
        await new SettingsStore(_paths).SetPreferSystemCoreAsync(true, ct: ct);

        CommandResult result = await InvokeAsync(["core", "use", "v1.15.0-rc.1"]);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        CoreManifestDto manifest = await store.LoadManifestAsync(ct);
        SheathSettingsDto settings = await new SettingsStore(_paths).LoadAsync(ct);
        Assert.Equal(CoreChannel.Unstable, manifest.ActiveChannel);
        Assert.Equal("1.15.0-rc.1", manifest.Unstable.CurrentVersion);
        Assert.False(SettingsStore.GetPreferSystemCore(settings));
    }

    [Fact]
    public async Task Use_ChannelFlag_WhenChannelEmpty_ReturnsExitCode1()
    {
        CommandResult result = await InvokeAsync(["core", "use", "--unstable"]);

        Assert.Equal(ExitCodes.GeneralError, result.ExitCode);
        Assert.Contains("ERROR:", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cleanup_DryRun_Yes_AndNonTtyBehavior()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.0", "b0", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.1", "b1", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.2", "b2", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.3", "b3", ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.1", ct: ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.2", ct: ct); // previous = 1.14.1
        await store.StagePendingAsync(CoreChannel.Stable, "1.14.3", ct); // pending = 1.14.3

        // 1. --dry-run succeeds and keeps all versions
        CommandResult dryRunResult = await InvokeAsync(["core", "cleanup", "--dry-run"]);
        Assert.Equal(ExitCodes.Success, dryRunResult.ExitCode);
        Assert.Contains("1.14.0", dryRunResult.Stdout, StringComparison.Ordinal);
        Assert.Contains("1.14.1", dryRunResult.Stdout, StringComparison.Ordinal);
        Assert.Equal(4, (await store.LoadManifestAsync(ct)).Stable.Versions.Count);

        // 2. Non-TTY without -y returns exit code 2 and preserves files
        CommandResult nonTtyResult = await InvokeAsync(["core", "cleanup"]);
        Assert.Equal(ExitCodes.InvalidArguments, nonTtyResult.ExitCode);
        Assert.Equal(4, (await store.LoadManifestAsync(ct)).Stable.Versions.Count);

        // 3. Global -y removes 1.14.0 & 1.14.1 (previous) while keeping current (1.14.2) & pending (1.14.3)
        CommandResult yesResult = await InvokeAsync(["-y", "core", "cleanup"]);
        Assert.Equal(ExitCodes.Success, yesResult.ExitCode);

        CoreManifestDto afterCleanup = await store.LoadManifestAsync(ct);
        Assert.Equal(2, afterCleanup.Stable.Versions.Count);
        Assert.False(afterCleanup.Stable.Versions.ContainsKey("1.14.0"));
        Assert.False(afterCleanup.Stable.Versions.ContainsKey("1.14.1"));
        Assert.True(afterCleanup.Stable.Versions.ContainsKey("1.14.2"));
        Assert.True(afterCleanup.Stable.Versions.ContainsKey("1.14.3"));
        Assert.Null(afterCleanup.Stable.PreviousVersion);
    }

    [Fact]
    public async Task Install_DownloadsExtractsInspectsActivatesAndPrunesToFive()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        for (int i = 0; i < 6; i++)
        {
            await SeedInstalledVersionAsync(store, CoreChannel.Stable, $"1.14.{i}", $"old-{i}", ct);
            await Task.Delay(5, ct);
        }

        await store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        byte[] binaryBytes = "sing-box-1.14.9-binary"u8.ToArray();
        (string assetName, byte[] archiveBytes, string archiveSha) =
            await CreatePlatformArchiveAsync("1.14.9", binaryBytes, ct);
        string downloadUrl = $"https://github.com/SagerNet/sing-box/releases/download/v1.14.9/{assetName}";

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases/latest")
            {
                return JsonResponse(CreateReleaseJson("v1.14.9", prerelease: false, assetName, downloadUrl, archiveSha,
                    archiveBytes.Length));
            }

            if (url == downloadUrl)
            {
                return BinaryResponse(archiveBytes);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var runner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            "sing-box version 1.14.9\nTags: with_gvisor,with_clash_api\n",
            string.Empty));

        CommandResult result = await InvokeAsync(
            ["core", "install"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        CoreManifestDto manifest = await store.LoadManifestAsync(ct);
        Assert.Equal("1.14.9", manifest.Stable.CurrentVersion);
        Assert.Equal("1.14.0", manifest.Stable.PreviousVersion);
        Assert.Equal(5, manifest.Stable.Versions.Count);
        Assert.True(File.Exists(_paths.GetChannelCurrentBinaryPath(CoreChannel.Stable)));
        Assert.True(File.Exists(_paths.SettingsFilePath));

        using JsonDocument settingsDoc = JsonDocument.Parse(await File.ReadAllTextAsync(_paths.SettingsFilePath, ct));
        Assert.Equal(
            5,
            settingsDoc.RootElement
                .GetProperty("cores")
                .GetProperty("sing-box")
                .GetProperty("max_keep_versions")
                .GetInt32());
    }

    [Fact]
    public async Task Install_CustomMaxKeepVersions_PrunesToConfiguredLimit()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_paths.ConfigRoot);
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schema_version": 1,
              "cores": {
                "sing-box": { "max_keep_versions": 2 }
              }
            }
            """,
            ct);

        var store = new CoreStore(_paths);
        for (int i = 0; i < 4; i++)
        {
            await SeedInstalledVersionAsync(store, CoreChannel.Stable, $"1.14.{i}", $"old-{i}", ct);
            await Task.Delay(5, ct);
        }

        await store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        byte[] binaryBytes = "sing-box-1.14.9-binary"u8.ToArray();
        (string assetName, byte[] archiveBytes, string archiveSha) =
            await CreatePlatformArchiveAsync("1.14.9", binaryBytes, ct);
        string downloadUrl = $"https://github.com/SagerNet/sing-box/releases/download/v1.14.9/{assetName}";

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases/latest")
            {
                return JsonResponse(CreateReleaseJson("v1.14.9", prerelease: false, assetName, downloadUrl, archiveSha,
                    archiveBytes.Length));
            }

            if (url == downloadUrl)
            {
                return BinaryResponse(archiveBytes);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var runner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            "sing-box version 1.14.9\nTags: with_gvisor\n",
            string.Empty));

        CommandResult result = await InvokeAsync(
            ["core", "install"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        CoreManifestDto manifest = await store.LoadManifestAsync(ct);
        Assert.Equal("1.14.9", manifest.Stable.CurrentVersion);
        Assert.Equal("1.14.0", manifest.Stable.PreviousVersion);
        Assert.Equal(2, manifest.Stable.Versions.Count);
        Assert.True(manifest.Stable.Versions.ContainsKey("1.14.9"));
        Assert.True(manifest.Stable.Versions.ContainsKey("1.14.0"));
    }

    [Fact]
    public async Task Upgrade_ZeroMaxKeepVersions_PreservesOnlyCurrentPreviousAndPending()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_paths.ConfigRoot);
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schema_version": 1,
              "cores": {
                "sing-box": { "max_keep_versions": 0 }
              }
            }
            """,
            ct);

        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.0", "v0", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.1", "v1", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.2", "v2", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.3", "v3", ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.2", ct: ct);
        await store.StagePendingAsync(CoreChannel.Stable, "1.14.3", ct);

        byte[] v4Bytes = "sing-box-1.14.4"u8.ToArray();
        (string v4Asset, byte[] v4Archive, string v4Sha) =
            await CreatePlatformArchiveAsync("1.14.4", v4Bytes, ct);
        string v4Url = $"https://github.com/SagerNet/sing-box/releases/download/v1.14.4/{v4Asset}";

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases/latest")
            {
                return JsonResponse(CreateReleaseJson("v1.14.4", prerelease: false, v4Asset, v4Url, v4Sha,
                    v4Archive.Length));
            }

            if (url == v4Url)
            {
                return BinaryResponse(v4Archive);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var runner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            "sing-box version 1.14.4\nTags: with_gvisor\n",
            string.Empty));

        CommandResult result = await InvokeAsync(
            ["core", "upgrade", "--apply"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        CoreManifestDto manifest = await store.LoadManifestAsync(ct);
        Assert.Equal("1.14.4", manifest.Stable.CurrentVersion);
        Assert.Equal("1.14.2", manifest.Stable.PreviousVersion);
        Assert.Equal("1.14.3", manifest.Stable.PendingVersion);
        Assert.Equal(3, manifest.Stable.Versions.Count);
        Assert.True(manifest.Stable.Versions.ContainsKey("1.14.4"));
        Assert.True(manifest.Stable.Versions.ContainsKey("1.14.2"));
        Assert.True(manifest.Stable.Versions.ContainsKey("1.14.3"));
        Assert.False(manifest.Stable.Versions.ContainsKey("1.14.0"));
        Assert.False(manifest.Stable.Versions.ContainsKey("1.14.1"));
    }

    [Fact]
    public async Task InstallAndUpgrade_NegativeMaxKeepVersions_ReturnsExitCode1()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_paths.ConfigRoot);
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schema_version": 1,
              "cores": {
                "sing-box": { "max_keep_versions": -1 }
              }
            }
            """,
            ct);

        int httpCalls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            httpCalls++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        CommandResult installResult = await InvokeAsync(
            ["core", "install"],
            () => new HttpClient(handler, disposeHandler: false));
        Assert.Equal(ExitCodes.GeneralError, installResult.ExitCode);
        Assert.Contains("max_keep_versions", installResult.Stderr, StringComparison.Ordinal);

        CommandResult upgradeResult = await InvokeAsync(
            ["core", "upgrade"],
            () => new HttpClient(handler, disposeHandler: false));
        Assert.Equal(ExitCodes.GeneralError, upgradeResult.ExitCode);
        Assert.Contains("max_keep_versions", upgradeResult.Stderr, StringComparison.Ordinal);

        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task Install_FreshUnstableFirstSetsActiveChannel_SubsequentStableKeepsUnstable()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] unstableBytes = "unstable-bin"u8.ToArray();
        (string unstableAsset, byte[] unstableArchive, string unstableSha) =
            await CreatePlatformArchiveAsync("1.15.0-rc.1", unstableBytes, ct);
        string unstableUrl = $"https://github.com/SagerNet/sing-box/releases/download/v1.15.0-rc.1/{unstableAsset}";

        byte[] stableBytes = "stable-bin"u8.ToArray();
        (string stableAsset, byte[] stableArchive, string stableSha) =
            await CreatePlatformArchiveAsync("1.14.1", stableBytes, ct);
        string stableUrl = $"https://github.com/SagerNet/sing-box/releases/download/v1.14.1/{stableAsset}";

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases?per_page=20")
            {
                return JsonResponse(
                    $"[{CreateReleaseJson("v1.15.0-rc.1", prerelease: true, unstableAsset, unstableUrl, unstableSha, unstableArchive.Length)}]");
            }

            if (url == unstableUrl)
            {
                return BinaryResponse(unstableArchive);
            }

            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases/latest")
            {
                return JsonResponse(CreateReleaseJson("v1.14.1", prerelease: false, stableAsset, stableUrl, stableSha,
                    stableArchive.Length));
            }

            if (url == stableUrl)
            {
                return BinaryResponse(stableArchive);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var runner = new FakeProcessRunner((program, _) =>
        {
            string ver = program.Contains("1.15.0-rc.1", StringComparison.Ordinal) ? "1.15.0-rc.1" : "1.14.1";
            return new ProcessResult(0, $"sing-box version {ver}\nTags: with_gvisor\n", string.Empty);
        });

        CommandResult first = await InvokeAsync(
            ["core", "install", "--unstable"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);
        Assert.Equal(ExitCodes.Success, first.ExitCode);

        var store = new CoreStore(_paths);
        Assert.Equal(CoreChannel.Unstable, (await store.LoadManifestAsync(ct)).ActiveChannel);

        CommandResult second = await InvokeAsync(
            ["core", "install", "--stable"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);
        Assert.Equal(ExitCodes.Success, second.ExitCode);

        CoreManifestDto manifest = await store.LoadManifestAsync(ct);
        Assert.Equal(CoreChannel.Unstable, manifest.ActiveChannel);
        Assert.Equal("1.15.0-rc.1", manifest.Unstable.CurrentVersion);
        Assert.Equal("1.14.1", manifest.Stable.CurrentVersion);
    }

    [Fact]
    public async Task Install_VersionBelow114_RejectsDeletesDirAndReturnsExitCode1()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] binaryBytes = "old-1.13.9-binary"u8.ToArray();
        (string assetName, byte[] archiveBytes, string archiveSha) =
            await CreatePlatformArchiveAsync("1.13.9", binaryBytes, ct);
        string downloadUrl = $"https://github.com/SagerNet/sing-box/releases/download/v1.13.9/{assetName}";

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases/tags/v1.13.9")
            {
                return JsonResponse(CreateReleaseJson("v1.13.9", prerelease: false, assetName, downloadUrl, archiveSha,
                    archiveBytes.Length));
            }

            if (url == downloadUrl)
            {
                return BinaryResponse(archiveBytes);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var runner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            "sing-box version 1.13.9\nTags: with_gvisor\n",
            string.Empty));

        CommandResult result = await InvokeAsync(
            ["core", "install", "1.13.9"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);

        Assert.Equal(ExitCodes.GeneralError, result.ExitCode);
        Assert.Contains("1.14.0", result.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_paths.GetChannelVersionDir(CoreChannel.Stable, "1.13.9")));

        CoreManifestDto manifest = await new CoreStore(_paths).LoadManifestAsync(ct);
        Assert.Empty(manifest.Stable.Versions);
    }

    [Fact]
    public async Task Install_AlreadyCachedAndVerified_SkipsDownloadAndActivates()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.0", "v0", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.1", "v1", ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.1", ct: ct);

        int httpCalls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            httpCalls++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        CommandResult result = await InvokeAsync(
            ["core", "install", "v1.14.0"],
            () => new HttpClient(handler, disposeHandler: false));

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal(0, httpCalls);
        CoreManifestDto manifest = await store.LoadManifestAsync(ct);
        Assert.Equal("1.14.0", manifest.Stable.CurrentVersion);
        Assert.Equal("1.14.1", manifest.Stable.PreviousVersion);
    }

    [Fact]
    public async Task Upgrade_AlreadyLatest_SkipsDownload_AndNewVersionSupportsDeferAndApply()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.2", "v2", ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.2", ct: ct);

        byte[] v3Bytes = "sing-box-1.14.3"u8.ToArray();
        (string v3Asset, byte[] v3Archive, string v3Sha) =
            await CreatePlatformArchiveAsync("1.14.3", v3Bytes, ct);
        string v3Url = $"https://github.com/SagerNet/sing-box/releases/download/v1.14.3/{v3Asset}";

        string latestTag = "v1.14.2";
        int archiveDownloads = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases/latest")
            {
                return latestTag == "v1.14.2"
                    ? JsonResponse(CreateReleaseJson("v1.14.2", prerelease: false, v3Asset.Replace("1.14.3", "1.14.2"),
                        "https://github.com/x", v3Sha, 10))
                    : JsonResponse(CreateReleaseJson("v1.14.3", prerelease: false, v3Asset, v3Url, v3Sha,
                        v3Archive.Length));
            }

            if (url == v3Url)
            {
                archiveDownloads++;
                return BinaryResponse(v3Archive);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var runner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            "sing-box version 1.14.3\nTags: with_gvisor\n",
            string.Empty));

        // 1. Already up to date
        CommandResult upToDate = await InvokeAsync(
            ["core", "upgrade"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);
        Assert.Equal(ExitCodes.Success, upToDate.ExitCode);
        Assert.Equal(0, archiveDownloads);
        Assert.Contains("already up to date", upToDate.Stdout, StringComparison.Ordinal);

        // 2. New version with --defer stages pending without switching current
        latestTag = "v1.14.3";
        CommandResult deferred = await InvokeAsync(
            ["core", "upgrade", "--defer"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);
        Assert.Equal(ExitCodes.Success, deferred.ExitCode);
        Assert.Equal(1, archiveDownloads);

        CoreManifestDto afterDefer = await store.LoadManifestAsync(ct);
        Assert.Equal("1.14.2", afterDefer.Stable.CurrentVersion);
        Assert.Equal("1.14.3", afterDefer.Stable.PendingVersion);

        // 3. Running upgrade --apply reuses verified staged archive and activates it
        await new SettingsStore(_paths).SetPreferSystemCoreAsync(true, ct: ct);
        CommandResult applied = await InvokeAsync(
            ["core", "upgrade", "--apply"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);
        Assert.Equal(ExitCodes.Success, applied.ExitCode);
        Assert.Equal(1, archiveDownloads);
        Assert.Contains("prefer_system_core", applied.Stderr, StringComparison.Ordinal);

        CoreManifestDto afterApply = await store.LoadManifestAsync(ct);
        Assert.Equal("1.14.3", afterApply.Stable.CurrentVersion);
        Assert.Null(afterApply.Stable.PendingVersion);
    }

    [Fact]
    public async Task Verify_ReportsMetadataAndDetectsTamperingOrUnsupportedVersion()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        string binaryPath = await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.0", "valid-core", ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        string reportedVersion = "1.14.0";
        var runner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            $"sing-box version {reportedVersion}\nTags: with_gvisor,with_clash_api\n",
            string.Empty));

        // 1. Valid active core
        CommandResult okResult = await InvokeAsync(["core", "verify"], processRunner: runner);
        Assert.Equal(ExitCodes.Success, okResult.ExitCode);
        Assert.Contains("1.14.0", okResult.Stdout, StringComparison.Ordinal);
        Assert.Contains("with_gvisor, with_clash_api", okResult.Stdout, StringComparison.Ordinal);
        Assert.Contains(await CoreInspector.ComputeSha256Async(binaryPath, ct), okResult.Stdout,
            StringComparison.Ordinal);

        // 2. Binary reports < 1.14
        reportedVersion = "1.13.8";
        CommandResult unsupportedResult = await InvokeAsync(["core", "verify"], processRunner: runner);
        Assert.Equal(ExitCodes.GeneralError, unsupportedResult.ExitCode);
        Assert.Contains("1.14.0", unsupportedResult.Stderr, StringComparison.Ordinal);

        // 3. Tampered binary fails SHA-256 integrity check
        await File.WriteAllTextAsync(binaryPath, "tampered", ct);
        CommandResult tamperedResult = await InvokeAsync(["core", "verify"], processRunner: runner);
        Assert.Equal(ExitCodes.GeneralError, tamperedResult.ExitCode);
        Assert.Contains("SHA-256", tamperedResult.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Install_MultiFileArchive_ExtractsAllFilesAndVerifyEnforcesCompanionLibraries()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] binaryBytes = "sing-box-1.14.9-binary"u8.ToArray();
        byte[] libcronetBytes = "fake-libcronet-so-payload"u8.ToArray();
        byte[] licenseBytes = "GPLv3 License Text"u8.ToArray();
        string expectedLibSha = Convert.ToHexStringLower(SHA256.HashData(libcronetBytes));

        (string assetName, byte[] archiveBytes, string archiveSha) = await CreatePlatformArchiveAsync(
            "1.14.9",
            binaryBytes,
            ct,
            new Dictionary<string, byte[]>
            {
                ["libcronet.so"] = libcronetBytes,
                ["LICENSE"] = licenseBytes,
            });
        string downloadUrl = $"https://github.com/SagerNet/sing-box/releases/download/v1.14.9/{assetName}";

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases/latest")
            {
                return JsonResponse(CreateReleaseJson("v1.14.9", prerelease: false, assetName, downloadUrl, archiveSha,
                    archiveBytes.Length));
            }

            if (url == downloadUrl)
            {
                return BinaryResponse(archiveBytes);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var runner = new FakeProcessRunner((_, _) => new ProcessResult(
            0,
            "sing-box version 1.14.9\nTags: with_gvisor,with_clash_api\n",
            string.Empty));

        CommandResult installResult = await InvokeAsync(
            ["core", "install"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);
        Assert.Equal(ExitCodes.Success, installResult.ExitCode);

        string versionDir = _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.9");
        string binaryPath = Path.Combine(versionDir, SheathPaths.CoreExecutableName);
        string libPath = Path.Combine(versionDir, "libcronet.so");
        string licensePath = Path.Combine(versionDir, "LICENSE");

        Assert.Equal(binaryBytes, await File.ReadAllBytesAsync(binaryPath, ct));
        Assert.Equal(libcronetBytes, await File.ReadAllBytesAsync(libPath, ct));
        Assert.Equal(licenseBytes, await File.ReadAllBytesAsync(licensePath, ct));

        CoreManifestDto manifest = await new CoreStore(_paths).LoadManifestAsync(ct);
        InstalledCoreEntry entry = manifest.Stable.Versions["1.14.9"];
        Assert.NotNull(entry.CompanionSha256);
        Assert.Single(entry.CompanionSha256);
        Assert.Equal(expectedLibSha, entry.CompanionSha256["libcronet.so"]);

        // 1. Initial verify passes
        CommandResult verifyOk = await InvokeAsync(["core", "verify"], processRunner: runner);
        Assert.Equal(ExitCodes.Success, verifyOk.ExitCode);

        // 2. Deleting non-library LICENSE is ignored by verify
        File.Delete(licensePath);
        CommandResult verifyWithoutLicense = await InvokeAsync(["core", "verify"], processRunner: runner);
        Assert.Equal(ExitCodes.Success, verifyWithoutLicense.ExitCode);

        // 3. Tampering libcronet.so is caught by verify
        await File.WriteAllBytesAsync(libPath, "tampered-libcronet"u8.ToArray(), ct);
        CommandResult verifyTamperedLib = await InvokeAsync(["core", "verify"], processRunner: runner);
        Assert.Equal(ExitCodes.GeneralError, verifyTamperedLib.ExitCode);
        Assert.Contains("libcronet.so", verifyTamperedLib.Stderr, StringComparison.Ordinal);
        Assert.Contains("SHA-256", verifyTamperedLib.Stderr, StringComparison.OrdinalIgnoreCase);

        // 4. Deleting libcronet.so is caught by verify
        File.Delete(libPath);
        CommandResult verifyMissingLib = await InvokeAsync(["core", "verify"], processRunner: runner);
        Assert.Equal(ExitCodes.GeneralError, verifyMissingLib.ExitCode);
        Assert.Contains("libcronet.so", verifyMissingLib.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_ReinstallInspectFailure_LeavesExistingVersionIntact()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] originalBinary = "sing-box-1.14.9-good"u8.ToArray();
        byte[] originalLib = "good-libcronet"u8.ToArray();
        byte[] originalLicense = "good-license"u8.ToArray();
        (string assetName, byte[] goodArchive, string goodSha) = await CreatePlatformArchiveAsync(
            "1.14.9",
            originalBinary,
            ct,
            new Dictionary<string, byte[]>
            {
                ["libcronet.so"] = originalLib,
                ["LICENSE"] = originalLicense,
            });

        byte[] badArchive;
        string badSha;
        (_, badArchive, badSha) = await CreatePlatformArchiveAsync(
            "1.14.9",
            "sing-box-1.14.9-broken"u8.ToArray(),
            ct,
            new Dictionary<string, byte[]>
            {
                ["libcronet.so"] = "broken-libcronet"u8.ToArray(),
                ["LICENSE"] = "broken-license"u8.ToArray(),
            });

        string downloadUrl = $"https://github.com/SagerNet/sing-box/releases/download/v1.14.9/{assetName}";
        bool serveBroken = false;

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases/tags/v1.14.9")
            {
                byte[] activeArchive = serveBroken ? badArchive : goodArchive;
                string activeSha = serveBroken ? badSha : goodSha;
                return JsonResponse(CreateReleaseJson("v1.14.9", prerelease: false, assetName, downloadUrl, activeSha,
                    activeArchive.Length));
            }

            if (url == downloadUrl)
            {
                return BinaryResponse(serveBroken ? badArchive : goodArchive);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        bool failInspect = false;
        var runner = new FakeProcessRunner((_, _) => failInspect
            ? new ProcessResult(1, string.Empty, "broken binary")
            : new ProcessResult(0, "sing-box version 1.14.9\nTags: with_gvisor\n", string.Empty));

        CommandResult initialInstall = await InvokeAsync(
            ["core", "install", "1.14.9"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);
        Assert.Equal(ExitCodes.Success, initialInstall.ExitCode);

        var store = new CoreStore(_paths);
        InstalledCoreEntry beforeEntry = (await store.LoadManifestAsync(ct)).Stable.Versions["1.14.9"];

        serveBroken = true;
        failInspect = true;
        CommandResult reinstallResult = await InvokeAsync(
            ["core", "install", "1.14.9", "--reinstall"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);

        Assert.Equal(ExitCodes.GeneralError, reinstallResult.ExitCode);

        string versionsDir = _paths.GetChannelVersionsDir(CoreChannel.Stable);
        Assert.Equal(["1.14.9"], Directory.GetDirectories(versionsDir).Select(Path.GetFileName).ToArray());

        string versionDir = _paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.9");
        Assert.Equal(originalBinary,
            await File.ReadAllBytesAsync(Path.Combine(versionDir, SheathPaths.CoreExecutableName), ct));
        Assert.Equal(originalLib, await File.ReadAllBytesAsync(Path.Combine(versionDir, "libcronet.so"), ct));
        Assert.Equal(originalLicense, await File.ReadAllBytesAsync(Path.Combine(versionDir, "LICENSE"), ct));

        InstalledCoreEntry afterEntry = (await store.LoadManifestAsync(ct)).Stable.Versions["1.14.9"];
        Assert.Equal(beforeEntry.Sha256, afterEntry.Sha256);
        Assert.Equal(beforeEntry.CompanionSha256, afterEntry.CompanionSha256);

        failInspect = false;
        CommandResult verifyIntact = await InvokeAsync(["core", "verify"], processRunner: runner);
        Assert.Equal(ExitCodes.Success, verifyIntact.ExitCode);
    }

    [Fact]
    public async Task Downgrade_RestoresPreviousAndErrorsWhenMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.0", "v0", ct);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.1", "v1", ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        // No previous yet -> exit 1
        CommandResult noPrev = await InvokeAsync(["core", "downgrade"]);
        Assert.Equal(ExitCodes.GeneralError, noPrev.ExitCode);

        await store.ActivateAsync(CoreChannel.Stable, "1.14.1", ct: ct);
        CommandResult downgraded = await InvokeAsync(["core", "downgrade"]);
        Assert.Equal(ExitCodes.Success, downgraded.ExitCode);
        Assert.Equal("1.14.0", (await store.LoadManifestAsync(ct)).Stable.CurrentVersion);
    }

    [Fact]
    public async Task Verify_WhenVersionDirectoryDeletedExternally_ReturnsExitCode1()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, CoreChannel.Stable, "1.14.0", "v0", ct);
        await store.ActivateAsync(CoreChannel.Stable, "1.14.0", ct: ct);

        Directory.Delete(_paths.GetChannelVersionDir(CoreChannel.Stable, "1.14.0"), recursive: true);

        CommandResult result = await InvokeAsync(["core", "verify", "1.14.0"]);
        Assert.Equal(ExitCodes.GeneralError, result.ExitCode);
        Assert.Contains("ERROR:", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_WhenManifestHasUnsupportedSchemaVersion_ReturnsExitCode1()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string manifestPath = _paths.GetCoreManifestPath();
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await File.WriteAllTextAsync(manifestPath, """{"schema_version": 99}""", ct);

        CommandResult result = await InvokeAsync(["core", "list"]);
        Assert.Equal(ExitCodes.GeneralError, result.ExitCode);
        Assert.Contains("schema version", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<CommandResult> InvokeAsync(
        string[] args,
        Func<HttpClient>? httpClientFactory = null,
        IProcessRunner? processRunner = null)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var yesOption = new Option<bool>("--yes", "-y") { Recursive = true };
        var root = new RootCommand { yesOption };
        root.Add(CoreCommand.Build(
            _paths,
            output,
            yesOption,
            httpClientFactory,
            tokenResolver: () => null,
            processRunner: processRunner));

        ParseResult parseResult = root.Parse(args);
        int exitCode = await parseResult.InvokeAsync(
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken);

        if (parseResult.Errors.Count > 0)
        {
            exitCode = ExitCodes.InvalidArguments;
        }

        return new CommandResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    private async Task<string> SeedInstalledVersionAsync(
        CoreStore store,
        CoreChannel channel,
        string version,
        string content,
        CancellationToken ct)
    {
        string binaryPath = _paths.GetChannelVersionBinaryPath(channel, version);
        Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        await File.WriteAllBytesAsync(binaryPath, bytes, ct);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                binaryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await store.RegisterInstalledAsync(channel, version, sha256, ct: ct);
        return binaryPath;
    }

    private static async Task<(string AssetName, byte[] ArchiveBytes, string Sha256Hex)> CreatePlatformArchiveAsync(
        string version,
        byte[] binaryBytes,
        CancellationToken ct,
        IReadOnlyDictionary<string, byte[]>? extraFiles = null)
    {
        string arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            var other => throw new PlatformNotSupportedException($"Unsupported arch: {other}")
        };

        string os = OperatingSystem.IsWindows() ? "windows" : "linux";
        string ext = OperatingSystem.IsWindows() ? "zip" : "tar.gz";
        string baseName = $"sing-box-{version}-{os}-{arch}";
        string assetName = $"{baseName}.{ext}";

        await using var ms = new MemoryStream();
        if (OperatingSystem.IsWindows())
        {
            using var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true);
            await WriteZipEntryAsync(zip, $"{baseName}/{SheathPaths.CoreExecutableName}", binaryBytes, ct);
            if (extraFiles is not null)
            {
                foreach ((string relPath, byte[] bytes) in extraFiles)
                {
                    await WriteZipEntryAsync(zip, $"{baseName}/{relPath}", bytes, ct);
                }
            }
        }
        else
        {
            await using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            await using (var tar = new TarWriter(gzip, leaveOpen: true))
            {
                await WriteTarEntryAsync(tar, $"{baseName}/{SheathPaths.CoreExecutableName}", binaryBytes, ct);
                if (extraFiles is not null)
                {
                    foreach ((string relPath, byte[] bytes) in extraFiles)
                    {
                        await WriteTarEntryAsync(tar, $"{baseName}/{relPath}", bytes, ct);
                    }
                }
            }
        }

        byte[] archiveBytes = ms.ToArray();
        string sha = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        return (assetName, archiveBytes, sha);
    }

    private static async Task WriteZipEntryAsync(ZipArchive zip, string entryName, byte[] bytes, CancellationToken ct)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName);
        await using Stream entryStream = await entry.OpenAsync(ct);
        await entryStream.WriteAsync(bytes, ct);
    }

    private static async Task WriteTarEntryAsync(TarWriter tar, string entryName, byte[] bytes, CancellationToken ct)
    {
        await using var dataStream = new MemoryStream(bytes);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, entryName)
        {
            DataStream = dataStream
        };
        await tar.WriteEntryAsync(entry, ct);
    }

    private static string CreateReleaseJson(
        string tagName,
        bool prerelease,
        string assetName,
        string downloadUrl,
        string sha256,
        long size)
    {
        return JsonSerializer.Serialize(new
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
                    digest = $"sha256:{sha256}"
                }
            }
        });
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage BinaryResponse(byte[] bytes) =>
        new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
        };

    private sealed record CommandResult(int ExitCode, string Stdout, string Stderr);

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FakeProcessRunner(Func<string, IReadOnlyList<string>, ProcessResult> handler)
        : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string programName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken ct = default) =>
            Task.FromResult(handler(programName, arguments));
    }
}