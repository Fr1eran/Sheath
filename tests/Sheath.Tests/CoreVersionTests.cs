using Sheath.Core;

namespace Sheath.Tests;

public sealed class CoreVersionTests : IDisposable
{
    private readonly string _tempRoot;

    public CoreVersionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-ver-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Theory]
    [InlineData("1.14.0", 1, 14, 0, null, true)]
    [InlineData("1.14", 1, 14, 0, null, true)]
    [InlineData("v1.14.0", 1, 14, 0, null, true)]
    [InlineData("V1.14.2", 1, 14, 2, null, true)]
    [InlineData("1.13.9", 1, 13, 9, null, false)]
    [InlineData("1.14.1-rc.2", 1, 14, 1, "rc.2", true)]
    [InlineData("1.14.0-alpha-1.2", 1, 14, 0, "alpha-1.2", true)]
    public void Parse_ValidVersions_ExtractsComponents(
        string raw,
        int major,
        int minor,
        int patch,
        string? preRelease,
        bool isSupported
    )
    {
        CoreVersion version = CoreVersion.Parse(raw);

        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(patch, version.Patch);
        Assert.Equal(preRelease, version.PreRelease);
        Assert.Equal(raw, version.Raw);
        Assert.Equal(isSupported, version.IsSupported);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v")]
    [InlineData("V")]
    [InlineData("1")]
    [InlineData("v1")]
    [InlineData("1.2.3.4")]
    [InlineData("1..0")]
    [InlineData("1.14.")]
    [InlineData(".1.14")]
    [InlineData("a.14.0")]
    [InlineData("1.14.x")]
    [InlineData("-1.14.0")]
    [InlineData("1.14.-1")]
    [InlineData("1.14.0-")]
    [InlineData("1.14.0-.alpha")]
    [InlineData("1.14.0-alpha.")]
    [InlineData("1.14.0-alpha..1")]
    public void Parse_InvalidVersions_ThrowsFormatException(string raw)
    {
        Assert.Throws<FormatException>(() => CoreVersion.Parse(raw));
    }

    [Fact]
    public void Parse_Null_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => CoreVersion.Parse(null!));
    }

    [Fact]
    public void CompareTo_FollowsSemVer2PrecedenceChain()
    {
        string[] ordered =
        [
            "1.13.9",
            "1.14.0-1",
            "1.14.0-alpha",
            "1.14.0-alpha.1",
            "1.14.0-alpha.2",
            "1.14.0-alpha.10",
            "1.14.0-alpha.beta",
            "1.14.0-beta.1",
            "1.14.0-rc.1",
            "1.14.0",
            "1.14.1",
            "1.15.0",
            "2.0.0",
        ];

        CoreVersion[] parsed = Array.ConvertAll(ordered, CoreVersion.Parse);

        for (int i = 0; i < parsed.Length; i++)
        {
            Assert.Equal(0, parsed[i].CompareTo(parsed[i]));

            for (int j = i + 1; j < parsed.Length; j++)
            {
                Assert.True(
                    parsed[i].CompareTo(parsed[j]) < 0,
                    $"Expected {ordered[i]} < {ordered[j]}"
                );
                Assert.True(
                    parsed[j].CompareTo(parsed[i]) > 0,
                    $"Expected {ordered[j]} > {ordered[i]}"
                );
            }
        }
    }

    [Theory]
    [InlineData("1.14.0-1", "1.14.0-alpha")]
    [InlineData("1.14.0-alpha.1", "1.14.0-alpha.beta")]
    [InlineData("1.14.0-Alpha", "1.14.0-alpha")]
    [InlineData("1.14.0-alpha", "1.14.0-alpha.1")]
    [InlineData("1.14.0-alpha.2", "1.14.0-alpha.10")]
    [InlineData("1.14.0-rc.1", "1.14.0")]
    public void CompareTo_PreReleaseRules_OrderCorrectly(string lower, string higher)
    {
        CoreVersion a = CoreVersion.Parse(lower);
        CoreVersion b = CoreVersion.Parse(higher);

        Assert.True(a.CompareTo(b) < 0, $"Expected {lower} < {higher}");
        Assert.True(b.CompareTo(a) > 0, $"Expected {higher} > {lower}");
    }

    [Theory]
    [InlineData("v1.14.0", "V1.14.0")]
    [InlineData("v1.14.0", "1.14.0")]
    public void CompareTo_VPrefix_HasZeroPrecedenceDifference(
        string left,
        string right
    )
    {
        CoreVersion a = CoreVersion.Parse(left);
        CoreVersion b = CoreVersion.Parse(right);

        Assert.Equal(0, a.CompareTo(b));
        Assert.Equal(0, b.CompareTo(a));
    }

    [Fact]
    public async Task InspectAsync_InternalTimeout_ThrowsTimeoutException()
    {
        string fakeBinary = CreateDummyBinary();
        var runner = new DelayedProcessRunner();
        var inspector = new CoreInspector(runner, inspectTimeout: TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            inspector.InspectAsync(fakeBinary, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task InspectAsync_CallerCancellation_ThrowsOperationCanceledException()
    {
        string fakeBinary = CreateDummyBinary();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelayedProcessRunner(started);
        var inspector = new CoreInspector(runner, inspectTimeout: TimeSpan.FromSeconds(10));

        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        Task<CoreMetadata> inspectTask = inspector.InspectAsync(fakeBinary, callerCts.Token);
        await started.Task;
        await callerCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspectTask);
    }

    [Fact]
    public async Task InspectAsync_AlreadyCanceledCallerToken_ThrowsOperationCanceledException()
    {
        string fakeBinary = CreateDummyBinary();
        var runner = new DelayedProcessRunner();
        var inspector = new CoreInspector(runner, inspectTimeout: TimeSpan.Zero);

        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        await callerCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            inspector.InspectAsync(fakeBinary, callerCts.Token)
        );
    }

    private string CreateDummyBinary()
    {
        string path = Path.Combine(_tempRoot, SheathPaths.CoreExecutableName);
        File.WriteAllBytes(path, "dummy-binary"u8.ToArray());
        return path;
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