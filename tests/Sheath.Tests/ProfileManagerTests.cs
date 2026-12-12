using System.Net;
using System.Security.Cryptography;
using System.Text;
using Sheath.Core;
using Sheath.Orchestration;

namespace Sheath.Tests;

public sealed class ProfileManagerTests : IDisposable
{
    private readonly SheathPaths _paths;
    private readonly ProfileStore _profileStore;
    private readonly string _tempRoot;

    public ProfileManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-pm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
        _profileStore = new ProfileStore(_paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task AddLocalAsync_ValidConfigChecksAndImportsWithOptionalStateDir()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SetupManagedCoreAsync("1.14.9", ct);
        string sourceFile = await WriteLocalSourceAsync("home.json", "{\"log\":{}}", ct);

        var runner = new RecordingProcessRunner((_, _, _) =>
            Task.FromResult(new ProcessResult(0, string.Empty, "WARN[0000] sample warning\n"))
        );
        ProfileManager manager = CreateManager(runner, (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
        );

        // State directory does not exist yet: -D should not be passed
        ProfileOperationResult first = await manager.AddLocalAsync("home", sourceFile, ct: ct);

        Assert.True(first.IsSuccess);
        Assert.Equal("WARN[0000] sample warning", first.CheckResult.Output);
        Assert.NotNull(first.Entry);
        Assert.Equal("home.json", first.Entry.FileName);
        Assert.Null(first.Entry.Remote);
        Assert.Equal(["check", "-c", sourceFile], runner.LastArguments);

        // Once state dir exists, -D is passed
        string stateDir = _paths.GetCoreStateDir();
        Directory.CreateDirectory(stateDir);
        string sourceFile2 = await WriteLocalSourceAsync("work.json", "{\"log\":{}}", ct);

        ProfileOperationResult second = await manager.AddLocalAsync("work", sourceFile2, ct: ct);

        Assert.True(second.IsSuccess);
        Assert.Equal(["check", "-c", sourceFile2, "-D", stateDir], runner.LastArguments);
    }

    [Fact]
    public async Task AddLocalAsync_CheckFailureDoesNotPersistAndFailsFastOnDuplicate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SetupManagedCoreAsync("1.14.9", ct);
        string badFile = await WriteLocalSourceAsync("bad.json", "{invalid", ct);

        var runner = new RecordingProcessRunner((_, _, _) =>
            Task.FromResult(new ProcessResult(1, string.Empty, "FATAL[0000] invalid config"))
        );
        ProfileManager manager = CreateManager(runner, (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
        );

        ProfileOperationResult failed = await manager.AddLocalAsync("bad", badFile, ct: ct);

        Assert.False(failed.IsSuccess);
        Assert.Null(failed.Entry);
        Assert.Equal("FATAL[0000] invalid config", failed.CheckResult.Output);
        Assert.Empty(await _profileStore.ListAsync(ct));

        // Now add a valid profile and verify duplicate fails fast before running checker
        string goodFile = await WriteLocalSourceAsync("good.json", "{}", ct);
        runner.SetResult(new ProcessResult(0, string.Empty, string.Empty));
        await manager.AddLocalAsync("good", goodFile, ct: ct);

        int callsBeforeConflict = runner.CallCount;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.AddLocalAsync("good", goodFile, overwrite: false, ct: ct)
        );
        Assert.Equal(callsBeforeConflict, runner.CallCount);
    }

    [Fact]
    public async Task AddRemoteAsync_FetchesWithCoreVersionUserAgentChecksAndPersists()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SetupManagedCoreAsync("1.14.9", ct);
        string? capturedUserAgent = null;
        string? checkedContent = null;

        var runner = new RecordingProcessRunner(async (_, args, _) =>
        {
            checkedContent = await File.ReadAllTextAsync(args[2], ct);
            return new ProcessResult(0, string.Empty, string.Empty);
        });

        ProfileManager manager = CreateManager(runner, (req, _) =>
        {
            capturedUserAgent = req.Headers.UserAgent.ToString();
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"remote\":1}", Encoding.UTF8, "application/json"),
                }
            );
        });

        // Non-.json URL suffix like sub.php should still store as .json
        ProfileOperationResult result = await manager.AddRemoteAsync(
            "airport",
            "https://sub.example.com/sub.php?token=xyz",
            ct: ct
        );

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Entry);
        Assert.Equal("airport.json", result.Entry.FileName);
        Assert.NotNull(result.Entry.Remote);
        Assert.Equal("https://sub.example.com/sub.php?token=xyz", result.Entry.Remote.Url);
        Assert.Equal("sing-box/1.14.9", capturedUserAgent);
        Assert.Equal("{\"remote\":1}", checkedContent);
        Assert.Equal(
            "{\"remote\":1}",
            await File.ReadAllTextAsync(_paths.GetProfileFilePath("airport.json"), ct)
        );
    }

    [Fact]
    public async Task AddRemoteAsync_CheckFailureDoesNotPersistOrLeaveStagingBehind()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SetupManagedCoreAsync("1.14.9", ct);

        var runner = new RecordingProcessRunner((_, _, _) =>
            Task.FromResult(new ProcessResult(1, string.Empty, "FATAL[0000] bad remote json"))
        );
        ProfileManager manager = CreateManager(runner, (_, _) =>
            Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>blocked</html>", Encoding.UTF8, "text/html"),
                }
            )
        );

        ProfileOperationResult result = await manager.AddRemoteAsync(
            "airport",
            "https://sub.example.com/sub.jsonc",
            ct: ct
        );

        Assert.False(result.IsSuccess);
        Assert.Null(result.Entry);
        Assert.Equal("FATAL[0000] bad remote json", result.CheckResult.Output);
        Assert.Empty(await _profileStore.ListAsync(ct));
    }

    [Fact]
    public async Task UpdateAsync_HandlesSuccessFailureDryRunLocalRejectionAndMissingCacheHealing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SetupManagedCoreAsync("1.14.9", ct);

        string localFile = await WriteLocalSourceAsync("local.json", "{\"local\":true}", ct);
        string remotePayload = "{\"v\":1}";
        int httpCalls = 0;

        var runner = new RecordingProcessRunner((_, _, _) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty))
        );
        ProfileManager manager = CreateManager(runner, (_, _) =>
        {
            httpCalls++;
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(remotePayload, Encoding.UTF8, "application/json"),
                }
            );
        });

        await manager.AddLocalAsync("local-one", localFile, ct: ct);
        await manager.AddRemoteAsync(
            "sub-one",
            "https://sub.example.com/config.json",
            ct: ct
        );
        await _profileStore.SetActiveAsync("sub-one", ct);

        // Missing profile throws KeyNotFoundException
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            manager.UpdateAsync("non-existent", ct: ct)
        );

        // Updating a local profile fails fast before any HTTP call
        int callsBeforeLocal = httpCalls;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.UpdateAsync("local-one", ct: ct)
        );
        Assert.Equal(callsBeforeLocal, httpCalls);

        // Failed check on update preserves existing usable config
        remotePayload = "{\"v\":2}";
        runner.SetResult(new ProcessResult(1, string.Empty, "FATAL[0000] broken upstream"));
        ProfileOperationResult failedUpdate = await manager.UpdateAsync("sub-one", ct: ct);
        Assert.False(failedUpdate.IsSuccess);
        Assert.Null(failedUpdate.Entry);
        Assert.Equal(
            "{\"v\":1}",
            await File.ReadAllTextAsync(_paths.GetProfileFilePath("sub-one.json"), ct)
        );

        // Delete cached file on disk, then update heals it cleanly
        File.Delete(_paths.GetProfileFilePath("sub-one.json"));
        runner.SetResult(new ProcessResult(0, string.Empty, string.Empty));
        ProfileOperationResult healed = await manager.UpdateAsync("sub-one", ct: ct);
        Assert.True(healed.IsSuccess);
        Assert.NotNull(healed.Entry);
        Assert.Equal(
            "{\"v\":2}",
            await File.ReadAllTextAsync(_paths.GetProfileFilePath("sub-one.json"), ct)
        );
    }

    [Fact]
    public async Task AddLocalAsync_ThrowsWhenNoCoreInstalled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceFile = await WriteLocalSourceAsync("home.json", "{}", ct);

        var runner = new RecordingProcessRunner((_, _, _) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty))
        );
        ProfileManager manager = CreateManager(runner, (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
        );

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            manager.AddLocalAsync("home", sourceFile, ct: ct)
        );
    }

    [Fact]
    public async Task CoreBinaryResolver_SkipsHashVerificationUnlessRequested()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await SetupManagedCoreAsync("1.14.9", ct);
        string binaryPath = _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, "1.14.9");
        await File.WriteAllBytesAsync(binaryPath, "tampered-bytes"u8.ToArray(), ct);

        var resolver = new CoreBinaryResolver(
            _paths,
            new CoreLocator(_paths, pathOverride: string.Empty, defaultCandidatesOverride: [])
        );

        ResolvedCoreBinary fast = await resolver.ResolveAsync(verifyIntegrity: false, ct: ct);
        Assert.Equal("1.14.9", fast.Version);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            resolver.ResolveAsync(verifyIntegrity: true, ct: ct)
        );
    }

    private ProfileManager CreateManager(
        IProcessRunner runner,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> httpHandler
    )
    {
        var fetcher = new ProfileFetcher(new HttpClient(new StubHttpMessageHandler(httpHandler)));
        var checker = new SingBoxConfigChecker(runner);
        var coreResolver = new CoreBinaryResolver(
            _paths,
            new CoreLocator(
                _paths,
                pathOverride: string.Empty,
                defaultCandidatesOverride: []
            )
        );
        return new ProfileManager(_paths, _profileStore, fetcher, checker, coreResolver);
    }

    private async Task SetupManagedCoreAsync(string version, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string versionDir = _paths.GetChannelVersionDir(CoreChannel.Stable, version);
        Directory.CreateDirectory(versionDir);

        string binaryPath = _paths.GetChannelVersionBinaryPath(CoreChannel.Stable, version);
        byte[] dummyBytes = Encoding.UTF8.GetBytes($"dummy-{version}");
        await File.WriteAllBytesAsync(binaryPath, dummyBytes, ct);
        File.SetUnixFileMode(
            binaryPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(dummyBytes));
        var coreStore = new CoreStore(_paths);
        await coreStore.RegisterInstalledAsync(CoreChannel.Stable, version, sha256, ct: ct);
        await coreStore.ActivateAsync(CoreChannel.Stable, version, switchActiveChannel: true, ct: ct);
    }

    private async Task<string> WriteLocalSourceAsync(
        string fileName,
        string content,
        CancellationToken ct
    )
    {
        string path = Path.Combine(_tempRoot, "sources", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, ct);
        return path;
    }

    private sealed class RecordingProcessRunner(
        Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> callback
    ) : IProcessRunner
    {
        private ProcessResult? _overrideResult;
        public int CallCount { get; private set; }
        public IReadOnlyList<string>? LastArguments { get; private set; }

        public Task<ProcessResult> RunAsync(
            string programName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken ct = default
        )
        {
            CallCount++;
            LastArguments = arguments;
            return _overrideResult is { } overridden
                ? Task.FromResult(overridden)
                : callback(programName, arguments, ct);
        }

        public void SetResult(ProcessResult result) => _overrideResult = result;
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => handler(request, cancellationToken);
    }
}