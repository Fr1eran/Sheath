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
using Sheath.Platform;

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
        new[] { "core", "install", "--mirror", "https://mirror.example/", "--no-mirror" },
        new[] { "core", "use" },
        new[] { "core", "use", "1.14.0", "--previous" },
        new[] { "core", "use", "1.14.0", "--system" },
        new[] { "core", "use", "--previous", "--system" },
        new[] { "core", "install", "--mirror", "" },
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
    public async Task CoreUse_WithoutTarget_ReturnsExitCode2WithUsageHint()
    {
        CommandResult emptyResult = await InvokeAsync(["core", "use"]);
        Assert.Equal(ExitCodes.InvalidArguments, emptyResult.ExitCode);
        string normalizedStderr = string.Join(
            ' ',
            emptyResult.Stderr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Specify '<version>', '--previous', or '--system'", normalizedStderr, StringComparison.Ordinal);

        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, "1.14.0", "bin",
            TestContext.Current.CancellationToken);

        CommandResult populatedResult = await InvokeAsync(["core", "use"]);
        Assert.Equal(ExitCodes.InvalidArguments, populatedResult.ExitCode);
        Assert.Contains("ERROR:", populatedResult.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void CoreCommand_ExposesOnlyFourSubcommands()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var yesOption = new Option<bool>("--yes", "-y") { Recursive = true };
        var runtime = new SheathRuntime(paths: _paths, output: new CliOutput(TextWriter.Null, TextWriter.Null, isInputRedirected: true));
        Command core = CoreCommand.Build(runtime, yesOption);

        string[] names = [.. core.Subcommands.Select(static c => c.Name)];
        Assert.Equal(["install", "list", "use", "cleanup"], names);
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
        Assert.Contains("Core mode", stdout.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(_paths.SettingsFilePath));
    }

    [Fact]
    public async Task List_SortsVersionsDescendingViaSemVerAndShowsExternalInfo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, "1.14.0", "b0", ct);
        await SeedInstalledVersionAsync(store, "1.14.2", "b2", ct);
        await SeedInstalledVersionAsync(store, "1.14.10", "b10", ct);
        await SeedInstalledVersionAsync(store, "1.15.0-alpha.1", "u1", ct);

        await store.ActivateAsync("1.14.2", ct);
        await store.ActivateAsync("1.14.10", ct);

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
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, "1.14.0", "b0", ct);
        await store.ActivateAsync("1.14.0", ct);

        CommandResult result = await InvokeAsync(["core", "use", "--system"]);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        SheathSettingsDto settings = await new SettingsStore(_paths).LoadAsync(ct);
        Assert.True(settings.PreferSystemCore);
        Assert.True(File.Exists(_paths.GetCoreVersionBinaryPath("1.14.0")));
    }

    [Fact]
    public async Task Use_Version_ActivatesVersionAndClearsPreferSystemCore()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, "1.14.0", "s0", ct);
        await SeedInstalledVersionAsync(store, "1.15.0-rc.1", "u0", ct);
        await store.ActivateAsync("1.14.0", ct);
        await new SettingsStore(_paths).SetPreferSystemCoreAsync(true, ct);

        CommandResult result = await InvokeAsync(["core", "use", "v1.15.0-rc.1"]);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        CoreManifestDto manifest = await store.LoadManifestAsync(ct);
        SheathSettingsDto settings = await new SettingsStore(_paths).LoadAsync(ct);
        Assert.Equal("1.15.0-rc.1", manifest.CurrentVersion);
        Assert.False(settings.PreferSystemCore);
    }

    [Fact]
    public async Task Cleanup_DryRun_Yes_AndNonTtyBehavior()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new CoreStore(_paths);
        await SeedInstalledVersionAsync(store, "1.14.0", "b0", ct);
        await SeedInstalledVersionAsync(store, "1.14.1", "b1", ct);
        await SeedInstalledVersionAsync(store, "1.14.2", "b2", ct);
        await store.ActivateAsync("1.14.1", ct);
        await store.ActivateAsync("1.14.2", ct); // previous = 1.14.1

        // 1. --dry-run succeeds and keeps all versions
        CommandResult dryRunResult = await InvokeAsync(["core", "cleanup", "--dry-run"]);
        Assert.Equal(ExitCodes.Success, dryRunResult.ExitCode);
        Assert.Contains("1.14.0", dryRunResult.Stdout, StringComparison.Ordinal);
        Assert.Contains("1.14.1", dryRunResult.Stdout, StringComparison.Ordinal);
        Assert.Equal(3, (await store.LoadManifestAsync(ct)).Versions.Count);

        // 2. Non-TTY without -y returns exit code 2 and preserves files
        CommandResult nonTtyResult = await InvokeAsync(["core", "cleanup"]);
        Assert.Equal(ExitCodes.InvalidArguments, nonTtyResult.ExitCode);
        Assert.Equal(3, (await store.LoadManifestAsync(ct)).Versions.Count);

        // 3. Global -y removes 1.14.0 & 1.14.1 (previous) while keeping current (1.14.2)
        CommandResult yesResult = await InvokeAsync(["-y", "core", "cleanup"]);
        Assert.Equal(ExitCodes.Success, yesResult.ExitCode);

        CoreManifestDto afterCleanup = await store.LoadManifestAsync(ct);
        Assert.Single(afterCleanup.Versions);
        Assert.False(afterCleanup.Versions.ContainsKey("1.14.0"));
        Assert.False(afterCleanup.Versions.ContainsKey("1.14.1"));
        Assert.True(afterCleanup.Versions.ContainsKey("1.14.2"));
        Assert.Null(afterCleanup.PreviousVersion);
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
            await SeedInstalledVersionAsync(store, $"1.14.{i}", $"old-{i}", ct);
            await Task.Delay(5, ct);
        }

        await store.ActivateAsync("1.14.0", ct);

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
        Assert.Equal("1.14.9", manifest.CurrentVersion);
        Assert.Equal("1.14.0", manifest.PreviousVersion);
        Assert.Equal(5, manifest.Versions.Count);
        Assert.True(File.Exists(_paths.GetCoreVersionBinaryPath("1.14.9")));
        Assert.False(File.Exists(_paths.SettingsFilePath));
    }

    [Fact]
    public async Task Install_NegativeMaxKeepVersions_ReturnsExitCode1()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_paths.ConfigRoot);
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schema_version": 1,
              "max_keep_versions": -1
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

        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task Install_PrereleaseAndStable_ActivatesLatestInstalled()
    {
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
            if (url == "https://api.github.com/repos/SagerNet/sing-box/releases?per_page=10")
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
            ["core", "install", "--pre"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);
        Assert.Equal(ExitCodes.Success, first.ExitCode);

        var store = new CoreStore(_paths);
        Assert.Equal("1.15.0-rc.1", (await store.LoadManifestAsync(ct)).CurrentVersion);

        CommandResult second = await InvokeAsync(
            ["core", "install"],
            () => new HttpClient(handler, disposeHandler: false),
            runner);
        Assert.Equal(ExitCodes.Success, second.ExitCode);
        Assert.Contains("Installed and activated sing-box 1.14.1", second.Stdout, StringComparison.Ordinal);

        CoreManifestDto manifest = await store.LoadManifestAsync(ct);
        Assert.Equal("1.14.1", manifest.CurrentVersion);
        Assert.Equal("1.15.0-rc.1", manifest.PreviousVersion);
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
        Assert.False(Directory.Exists(_paths.GetCoreVersionDir("1.13.9")));

        CoreManifestDto manifest = await new CoreStore(_paths).LoadManifestAsync(ct);
        Assert.Empty(manifest.Versions);
    }

    [Fact]
    public async Task Install_MultiFileArchive_ExtractsAllFiles()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] binaryBytes = "sing-box-1.14.9-binary"u8.ToArray();
        byte[] libcronetBytes = "fake-libcronet-so-payload"u8.ToArray();
        byte[] licenseBytes = "GPLv3 License Text"u8.ToArray();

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

        string versionDir = _paths.GetCoreVersionDir("1.14.9");
        string binaryPath = Path.Combine(versionDir, SheathPaths.CoreExecutableName);
        string libPath = Path.Combine(versionDir, "libcronet.so");
        string licensePath = Path.Combine(versionDir, "LICENSE");

        Assert.Equal(binaryBytes, await File.ReadAllBytesAsync(binaryPath, ct));
        Assert.Equal(libcronetBytes, await File.ReadAllBytesAsync(libPath, ct));
        Assert.Equal(licenseBytes, await File.ReadAllBytesAsync(licensePath, ct));

        CoreManifestDto manifest = await new CoreStore(_paths).LoadManifestAsync(ct);
        Assert.True(manifest.Versions.ContainsKey("1.14.9"));
    }

    [Fact]
    public async Task List_WhenManifestHasUnsupportedSchemaVersion_ReturnsExitCode1()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string manifestPath = _paths.CoreManifestPath;
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await File.WriteAllTextAsync(manifestPath, """{"schema_version": 99}""", ct);

        CommandResult result = await InvokeAsync(["core", "list"]);
        Assert.Equal(ExitCodes.GeneralError, result.ExitCode);
        Assert.Contains("schema version", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("install")]
    [InlineData("use", "1.14.0")]
    [InlineData("cleanup", "--dry-run")]
    public async Task CoreCommands_WhenSudoOrDoasInvocation_ReturnExitCode4(params string[] subArgs)
    {
        CommandResult result = await InvokeAsync(
            ["core", .. subArgs],
            processPlatform: new SudoGuardTestPlatform(isSudo: true));

        Assert.Equal(ExitCodes.PermissionDenied, result.ExitCode);
        Assert.Contains("ERROR:", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoreList_WhenPureRootWithoutSudoOrDoasEnv_ReturnsSuccess()
    {
        CommandResult result = await InvokeAsync(
            ["core", "list"],
            processPlatform: new SudoGuardTestPlatform(isSudo: false));

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("Core mode", result.Stdout, StringComparison.Ordinal);
    }

    private async Task<CommandResult> InvokeAsync(
        string[] args,
        Func<HttpClient>? httpClientFactory = null,
        IProcessRunner? processRunner = null,
        IProcessPlatform? processPlatform = null)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var yesOption = new Option<bool>("--yes", "-y") { Recursive = true };
        var root = new RootCommand { yesOption };
        var runtime = new SheathRuntime(
            paths: _paths,
            output: output,
            processRunner: processRunner,
            gitHubHttpClientFactory: httpClientFactory,
            tokenResolver: () => null,
            processPlatform: processPlatform);
        root.Add(CoreCommand.Build(runtime, yesOption));

        int exitCode = await Program.InvokeAsync(
            root,
            args,
            output,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken);

        return new CommandResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    private async Task<string> SeedInstalledVersionAsync(
        CoreStore store,
        string version,
        string content,
        CancellationToken ct)
    {
        string binaryPath = _paths.GetCoreVersionBinaryPath(version);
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
        await store.CommitInstallAsync(version, sha256, maxKeep: int.MaxValue, ct: ct);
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

    private sealed class SudoGuardTestPlatform(bool isSudo) : IProcessPlatform
    {
        public bool IsSudoInvocation() => isSudo;

        public void EnsureNotSudoInvocation()
        {
            if (isSudo)
            {
                throw new UnauthorizedAccessException(
                    "Running this command under sudo or doas is not supported. Run it as your normal user.");
            }
        }

        public SheathPaths ResolveCallerPaths(SheathPaths defaultPaths) => defaultPaths;

        public void EnsureStateDirectoryWritable(string stateDir)
        {
        }

        public Task<int> RunForegroundAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken ct = default) => Task.FromResult(0);
    }
}