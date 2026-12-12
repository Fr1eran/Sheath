using System.CommandLine;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Sheath.Cli;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class ProfileCommandsTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SheathPaths _paths;

    public ProfileCommandsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-profile-cmd-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("--path", "--raw")]
    [InlineData("--path", "--show-url")]
    [InlineData("--raw", "--show-url")]
    [InlineData("--path", "--raw", "--show-url")]
    public async Task Show_MutuallyExclusiveFlags_ReturnExitCode2(params string[] flags)
    {
        CommandResult result = await InvokeAsync(["profile", "show", "a", .. flags]);

        Assert.Equal(ExitCodes.InvalidArguments, result.ExitCode);
        Assert.Contains("mutually exclusive", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Program_RunAsync_ProfileListWhenEmpty_IsReadOnlyAndReturns0()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);

        int exitCode = await Program.RunAsync(
            ["profile", "list"],
            output,
            _paths,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("No profiles found", stdout.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(_paths.GetProfilesDir()));
        Assert.False(File.Exists(_paths.GetProfilesManifestPath()));
    }

    [Fact]
    public async Task NonInteractiveMissingArgsOrConfirmation_ReturnExitCode2()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string s1 = await WriteSourceFileAsync("home.json", "{}", ct);
        string reservedSrc = await WriteSourceFileAsync("profiles.json", "{}", ct);

        // Cannot derive valid profile name from reserved filename without --name
        CommandResult badDerived = await InvokeAsync(["profile", "add", reservedSrc]);
        Assert.Equal(ExitCodes.InvalidArguments, badDerived.ExitCode);

        // No active profile set for show / update
        CommandResult showNoActive = await InvokeAsync(["profile", "show"]);
        Assert.Equal(ExitCodes.InvalidArguments, showNoActive.ExitCode);

        CommandResult updateNoActive = await InvokeAsync(["profile", "update"]);
        Assert.Equal(ExitCodes.InvalidArguments, updateNoActive.ExitCode);

        // Seed 2 profiles, then clear active_profile
        var store = new ProfileStore(_paths);
        await store.ImportLocalAsync("home", s1, ct: ct);
        await store.ImportLocalAsync("work", s1, ct: ct);
        await store.RemoveAsync("home", ct);

        CommandResult useNoName = await InvokeAsync(["profile", "use"]);
        Assert.Equal(ExitCodes.InvalidArguments, useNoName.ExitCode);

        CommandResult removeNoName = await InvokeAsync(["profile", "remove"]);
        Assert.Equal(ExitCodes.InvalidArguments, removeNoName.ExitCode);

        CommandResult removeNoYes = await InvokeAsync(["profile", "remove", "work"]);
        Assert.Equal(ExitCodes.InvalidArguments, removeNoYes.ExitCode);
        Assert.Single(await store.ListAsync(ct));
    }

    [Fact]
    public async Task AddLocalAndRemote_ValidationFailureReturnsExitCode3WithOutput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SetupManagedCoreAsync("1.14.9", ct);
        string localFile = await WriteSourceFileAsync("bad.json", "{broken", ct);

        var failRunner = new RecordingProcessRunner(
            new ProcessResult(1, string.Empty, "FATAL[0000] decode config: invalid json\n"));

        CommandResult localFail = await InvokeAsync(
            ["profile", "add", localFile, "--name", "bad-local"],
            processRunner: failRunner);

        Assert.Equal(ExitCodes.ConfigCheckFailed, localFail.ExitCode);
        Assert.Contains("FATAL[0000] decode config: invalid json", localFail.Stderr, StringComparison.Ordinal);
        Assert.Empty(await new ProfileStore(_paths).ListAsync(ct));

        CommandResult remoteFail = await InvokeAsync(
            ["profile", "add", "https://sub.example.com/s.json", "--name", "bad-remote"],
            httpClientFactory: () => CreateMockHttpClient("<html>error</html>", HttpStatusCode.OK),
            processRunner: failRunner);

        Assert.Equal(ExitCodes.ConfigCheckFailed, remoteFail.ExitCode);
        Assert.Contains("FATAL[0000] decode config: invalid json", remoteFail.Stderr, StringComparison.Ordinal);
        Assert.Empty(await new ProfileStore(_paths).ListAsync(ct));
    }

    [Fact]
    public async Task AddUseListUpdateRemove_LifecycleAndExitCode1Cases()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SetupManagedCoreAsync("1.14.9", ct);

        string localFile = await WriteSourceFileAsync("home.json", "{\"a\":1}", ct);
        var okRunner = new RecordingProcessRunner(new ProcessResult(0, string.Empty, string.Empty));

        // 1) Add local (auto-derives "home", auto-activates)
        CommandResult addLocal = await InvokeAsync(
            ["profile", "add", localFile],
            processRunner: okRunner);
        Assert.Equal(ExitCodes.Success, addLocal.ExitCode);
        Assert.Contains("activated", addLocal.Stdout, StringComparison.OrdinalIgnoreCase);

        // Duplicate without --force returns exit code 1
        CommandResult dupLocal = await InvokeAsync(
            ["profile", "add", localFile],
            processRunner: okRunner);
        Assert.Equal(ExitCodes.GeneralError, dupLocal.ExitCode);

        // Overwrite active profile with --force succeeds and hints show (not use)
        CommandResult forceLocal = await InvokeAsync(
            ["profile", "add", localFile, "--force"],
            processRunner: okRunner);
        Assert.Equal(ExitCodes.Success, forceLocal.ExitCode);
        Assert.Contains("sheath profile show home", forceLocal.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("sheath profile use home", forceLocal.Stdout, StringComparison.Ordinal);

        // 2) Add remote (HTTP failure -> 1; success -> 0)
        CommandResult remoteHttpFail = await InvokeAsync(
            ["profile", "add", "https://sub.example.com/alice.json?token=sec", "--name", "sub"],
            httpClientFactory: () => CreateMockHttpClient("err", HttpStatusCode.BadGateway),
            processRunner: okRunner);
        Assert.Equal(ExitCodes.GeneralError, remoteHttpFail.ExitCode);

        CommandResult addRemote = await InvokeAsync(
            ["profile", "add", "https://sub.example.com/alice.json?token=sec", "--name", "sub"],
            httpClientFactory: () => CreateMockHttpClient("{\"r\":1}", HttpStatusCode.OK),
            processRunner: okRunner);
        Assert.Equal(ExitCodes.Success, addRemote.ExitCode);

        // 3) Use + List
        CommandResult useResult = await InvokeAsync(["profile", "use", "sub"]);
        Assert.Equal(ExitCodes.Success, useResult.ExitCode);

        CommandResult listResult = await InvokeAsync(["profile", "list"]);
        Assert.Equal(ExitCodes.Success, listResult.ExitCode);
        Assert.Contains("* sub", listResult.Stdout, StringComparison.Ordinal);
        Assert.Contains("remote", listResult.Stdout, StringComparison.Ordinal);
        Assert.Contains("home", listResult.Stdout, StringComparison.Ordinal);
        Assert.Contains("local", listResult.Stdout, StringComparison.Ordinal);

        // 4) Update local profile -> 1; update active remote failure -> 3 & keeps old file; success -> 0
        CommandResult updateLocal = await InvokeAsync(
            ["profile", "update", "home"],
            processRunner: okRunner);
        Assert.Equal(ExitCodes.GeneralError, updateLocal.ExitCode);

        var badRunner = new RecordingProcessRunner(
            new ProcessResult(1, string.Empty, "FATAL[0000] bad update"));
        CommandResult updateFail = await InvokeAsync(
            ["profile", "update"],
            httpClientFactory: () => CreateMockHttpClient("{\"r\":bad}", HttpStatusCode.OK),
            processRunner: badRunner);
        Assert.Equal(ExitCodes.ConfigCheckFailed, updateFail.ExitCode);
        Assert.Equal("{\"r\":1}", await File.ReadAllTextAsync(_paths.GetProfileFilePath("sub.json"), ct));

        CommandResult updateOk = await InvokeAsync(
            ["profile", "update"],
            httpClientFactory: () => CreateMockHttpClient("{\"r\":2}", HttpStatusCode.OK),
            processRunner: okRunner);
        Assert.Equal(ExitCodes.Success, updateOk.ExitCode);
        Assert.Equal("{\"r\":2}", await File.ReadAllTextAsync(_paths.GetProfileFilePath("sub.json"), ct));

        // 5) Remove active profile with -y warns active cleared; missing profile -> 1
        CommandResult removeActive = await InvokeAsync(["profile", "remove", "sub", "-y"]);
        Assert.Equal(ExitCodes.Success, removeActive.ExitCode);
        Assert.Contains("no profile is currently active", removeActive.Stderr, StringComparison.OrdinalIgnoreCase);

        CommandResult removeMissing = await InvokeAsync(["profile", "remove", "ghost", "-y"]);
        Assert.Equal(ExitCodes.GeneralError, removeMissing.ExitCode);
    }

    [Fact]
    public async Task Show_SupportsRedactedAndFullUrlPathAndPureRawStream()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new ProfileStore(_paths);

        string localContent = "// JSONC comment\n{\n  \"log\": { \"level\": \"info\" }\n}\n";
        string localFile = await WriteSourceFileAsync("local.jsonc", localContent, ct);
        await store.ImportLocalAsync("local-prof", localFile, ct: ct);

        string remoteFile = await WriteSourceFileAsync("remote.json", "{\"remote\":true}", ct);
        const string secretUrl = "https://alice:s3cr3t@sub.example.com:8443/sub.php?token=topsecret#frag";
        await store.SaveRemoteAsync("remote-prof", remoteFile, secretUrl, ct: ct);

        // Default show redacts userinfo, query, and fragment
        CommandResult showRedacted = await InvokeAsync(["profile", "show", "remote-prof"]);
        Assert.Equal(ExitCodes.Success, showRedacted.ExitCode);
        Assert.Contains("https://sub.example.com:8443/sub.php", showRedacted.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t", showRedacted.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("topsecret", showRedacted.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("frag", showRedacted.Stdout, StringComparison.Ordinal);

        // --show-url reveals full URL for remote profile
        CommandResult showFullUrl = await InvokeAsync(["profile", "show", "remote-prof", "--show-url"]);
        Assert.Equal(ExitCodes.Success, showFullUrl.ExitCode);
        Assert.Contains(secretUrl, showFullUrl.Stdout, StringComparison.Ordinal);

        // --show-url on local profile returns exit code 2
        CommandResult showLocalUrl = await InvokeAsync(["profile", "show", "--show-url"]);
        Assert.Equal(ExitCodes.InvalidArguments, showLocalUrl.ExitCode);

        // --path prints only the exact file path on a single line
        CommandResult showPath = await InvokeAsync(["profile", "show", "--path"]);
        Assert.Equal(ExitCodes.Success, showPath.ExitCode);
        Assert.Equal(_paths.GetProfileFilePath("local-prof.jsonc"), showPath.Stdout.Trim());
        Assert.Empty(showPath.Stderr);

        // --raw copies exact bytes without Spectre or extra text
        using var rawStream = new MemoryStream();
        CommandResult showRaw = await InvokeAsync(
            ["profile", "show", "--raw"],
            rawOutputStreamFactory: () => rawStream);
        Assert.Equal(ExitCodes.Success, showRaw.ExitCode);
        Assert.Empty(showRaw.Stdout);
        Assert.Empty(showRaw.Stderr);
        Assert.Equal(Encoding.UTF8.GetBytes(localContent), rawStream.ToArray());
    }

    private async Task<CommandResult> InvokeAsync(
        string[] args,
        Func<HttpClient>? httpClientFactory = null,
        IProcessRunner? processRunner = null,
        Func<Stream>? rawOutputStreamFactory = null)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var yesOption = new Option<bool>("--yes", "-y") { Recursive = true };
        var root = new RootCommand { yesOption };
        var isolatedLocator = new CoreLocator(_paths, pathOverride: string.Empty, defaultCandidatesOverride: []);

        root.Add(ProfileCommands.Build(
            _paths,
            output,
            yesOption,
            httpClientFactory,
            processRunner,
            isolatedLocator,
            rawOutputStreamFactory));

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
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(dummyBytes));
        var coreStore = new CoreStore(_paths);
        await coreStore.RegisterInstalledAsync(CoreChannel.Stable, version, sha256, ct: ct);
        await coreStore.ActivateAsync(CoreChannel.Stable, version, switchActiveChannel: true, ct: ct);
    }

    private async Task<string> WriteSourceFileAsync(
        string fileName,
        string content,
        CancellationToken ct)
    {
        string path = Path.Combine(_tempRoot, "sources", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, ct);
        return path;
    }

    private static HttpClient CreateMockHttpClient(string body, HttpStatusCode statusCode) =>
        new(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            })));

    private sealed record CommandResult(int ExitCode, string Stdout, string Stderr);

    private sealed class RecordingProcessRunner(ProcessResult result) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string programName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken ct = default) => Task.FromResult(result);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
