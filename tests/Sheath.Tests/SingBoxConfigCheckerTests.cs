using Sheath.Core;

namespace Sheath.Tests;

public sealed class SingBoxConfigCheckerTests
{
    private const string FakeBinary = "sing-box";
    private const string FakeConfigFile = "/tmp/sheath-fake/config.json";
    private const string FakeConfigDir = "/tmp/sheath-fake/conf.d";

    [Fact]
    public async Task CheckFileAsync_PassesExpectedArgumentsAndCollectsWarnings()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingProcessRunner(
            new ProcessResult(
                0,
                string.Empty,
                "WARN[0000] legacy dns servers is deprecated\n"
            )
        );
        var checker = new SingBoxConfigChecker(runner);

        ConfigCheckResult result = await checker.CheckFileAsync(FakeBinary, FakeConfigFile, ct: ct);

        Assert.True(result.IsValid);
        Assert.Equal("WARN[0000] legacy dns servers is deprecated", result.Output);
        Assert.Equal(FakeBinary, runner.LastProgramName);
        Assert.Equal(["check", "-c", FakeConfigFile], runner.LastArguments);
    }

    [Fact]
    public async Task CheckDirectoryAsync_IncludesWorkingDirectoryWhenProvided()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string stateDir = "/tmp/sheath-fake/state";
        var runner = new RecordingProcessRunner(new ProcessResult(0, string.Empty, string.Empty));
        var checker = new SingBoxConfigChecker(runner);

        ConfigCheckResult result = await checker.CheckDirectoryAsync(
            FakeBinary,
            FakeConfigDir,
            stateDir,
            ct
        );

        Assert.True(result.IsValid);
        Assert.Equal(string.Empty, result.Output);
        Assert.Equal(
            ["check", "-C", FakeConfigDir, "-D", stateDir],
            runner.LastArguments
        );
    }

    [Fact]
    public async Task CheckFileAsync_NonZeroExitReturnsFailureWithCombinedOutput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingProcessRunner(
            new ProcessResult(
                1,
                "extra detail",
                "FATAL[0000] decode config: invalid json\n"
            )
        );
        var checker = new SingBoxConfigChecker(runner);

        ConfigCheckResult result = await checker.CheckFileAsync(FakeBinary, FakeConfigFile, ct: ct);

        Assert.False(result.IsValid);
        Assert.Equal(
            $"FATAL[0000] decode config: invalid json{Environment.NewLine}extra detail",
            result.Output
        );
    }

    [Theory]
    [InlineData(null, FakeConfigFile)]
    [InlineData("", FakeConfigFile)]
    [InlineData("   ", FakeConfigFile)]
    [InlineData(FakeBinary, null)]
    [InlineData(FakeBinary, "")]
    [InlineData(FakeBinary, "   ")]
    public async Task CheckMethods_RejectNullOrWhitespaceArguments(
        string? binaryPath,
        string? targetPath
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new RecordingProcessRunner(new ProcessResult(0, string.Empty, string.Empty));
        var checker = new SingBoxConfigChecker(runner);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            checker.CheckFileAsync(binaryPath!, targetPath!, ct: ct)
        );
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            checker.CheckDirectoryAsync(binaryPath!, targetPath!, ct: ct)
        );
    }

    [Fact]
    public async Task CheckFileAsync_ThrowsTimeoutExceptionWhenRunnerHangs()
    {
        var runner = new DelayedProcessRunner();
        var checker = new SingBoxConfigChecker(runner, TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            checker.CheckFileAsync(FakeBinary, FakeConfigFile, ct: TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task CheckFileAsync_PropagatesCallerCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelayedProcessRunner(started);
        var checker = new SingBoxConfigChecker(runner, TimeSpan.FromSeconds(10));

        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        Task<ConfigCheckResult> checkTask = checker.CheckFileAsync(
            FakeBinary,
            FakeConfigFile,
            ct: callerCts.Token
        );

        await started.Task;
        await callerCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checkTask);
    }

    private sealed class RecordingProcessRunner(ProcessResult result) : IProcessRunner
    {
        public string? LastProgramName { get; private set; }
        public IReadOnlyList<string>? LastArguments { get; private set; }

        public Task<ProcessResult> RunAsync(
            string programName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken ct = default
        )
        {
            LastProgramName = programName;
            LastArguments = arguments;
            return Task.FromResult(result);
        }
    }

    private sealed class DelayedProcessRunner(TaskCompletionSource? started = null) : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(
            string programName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken ct = default
        )
        {
            started?.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ProcessResult(0, string.Empty, string.Empty);
        }
    }
}