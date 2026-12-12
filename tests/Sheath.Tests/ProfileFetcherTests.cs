using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class ProfileFetcherTests : IDisposable
{
    private readonly string _tempRoot;

    public ProfileFetcherTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-fetcher-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CreateHttpClient_DisablesClientLevelTimeoutToAvoidRaceWithLinkedToken()
    {
        using HttpClient client = ProfileFetcher.CreateHttpClient();
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }

    [Theory]
    [InlineData("https://sub.example.com/config.json")]
    [InlineData("http://127.0.0.1:8080/sub")]
    public void ValidateAndParseUrl_AcceptsHttpAndHttps(string url)
    {
        Uri parsed = ProfileFetcher.ValidateAndParseUrl(url);
        Assert.True(parsed.IsAbsoluteUri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/a.json")]
    [InlineData("/relative/path.json")]
    public void ValidateAndParseUrl_RejectsInvalidOrNonHttpUrls(string? url)
    {
        Assert.ThrowsAny<ArgumentException>(() => ProfileFetcher.ValidateAndParseUrl(url!));
    }

    [Fact]
    public async Task FetchToFileAsync_SetsSingBoxUserAgentAndWritesFileWithSecureMode()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string? capturedUserAgent = null;

        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedUserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json"),
                }
            );
        });

        using var httpClient = new HttpClient(handler);
        var fetcher = new ProfileFetcher(httpClient);
        string destPath = Path.Combine(_tempRoot, "sub.json");

        await fetcher.FetchToFileAsync(
            new Uri("https://sub.example.com/s.json"),
            destPath,
            "1.14.9",
            ct
        );

        Assert.Equal("sing-box/1.14.9", capturedUserAgent);
        Assert.Equal("{\"ok\":true}", await File.ReadAllTextAsync(destPath, ct));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ProfileStore.ProfileFileMode, File.GetUnixFileMode(destPath));
        }
    }

    [Fact]
    public async Task FetchToFileAsync_FallsBackToDefaultSingBoxUserAgentWhenVersionMissing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string? capturedUserAgent = null;

        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedUserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                }
            );
        });

        using var httpClient = new HttpClient(handler);
        var fetcher = new ProfileFetcher(httpClient);
        string destPath = Path.Combine(_tempRoot, "sub.json");

        await fetcher.FetchToFileAsync(
            new Uri("https://sub.example.com/s.json"),
            destPath,
            singBoxVersion: null,
            ct
        );

        Assert.Equal($"sing-box/{ProfileFetcher.DefaultSingBoxVersion}", capturedUserAgent);
    }

    [Fact]
    public async Task FetchToFileAsync_ThrowsOnHttpError()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))
        );

        using var httpClient = new HttpClient(handler);
        var fetcher = new ProfileFetcher(httpClient);
        string destPath = Path.Combine(_tempRoot, "fail.json");

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            fetcher.FetchToFileAsync(new Uri("https://sub.example.com/s.json"), destPath, ct: ct)
        );
        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.False(File.Exists(destPath));
    }

    [Fact]
    public async Task FetchToFileAsync_EnforcesMaxBytesViaContentLengthAndStreaming()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // 1) Content-Length header exceeds limit
        var headerTooLargeHandler = new StubHttpMessageHandler((_, _) =>
        {
            var content = new ByteArrayContent(new byte[32]);
            content.Headers.ContentLength = 32;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var headerClient = new HttpClient(headerTooLargeHandler);
        var smallFetcher = new ProfileFetcher(headerClient, maxBytes: 16);
        string dest1 = Path.Combine(_tempRoot, "header-limit.json");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            smallFetcher.FetchToFileAsync(new Uri("https://sub.example.com/1"), dest1, ct: ct)
        );
        Assert.False(File.Exists(dest1));

        // 2) Streaming without Content-Length exceeds limit
        var streamTooLargeHandler = new StubHttpMessageHandler((_, _) =>
        {
            var stream = new MemoryStream(new byte[40]);
            var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var streamClient = new HttpClient(streamTooLargeHandler);
        var smallStreamFetcher = new ProfileFetcher(streamClient, maxBytes: 16);
        string dest2 = Path.Combine(_tempRoot, "stream-limit.json");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            smallStreamFetcher.FetchToFileAsync(new Uri("https://sub.example.com/2"), dest2, ct: ct)
        );
        Assert.False(File.Exists(dest2));
    }

    [Fact]
    public async Task FetchToFileAsync_ThrowsTimeoutExceptionAndPropagatesCallerCancellation()
    {
        var stallingHandler = new StubHttpMessageHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var httpClient = new HttpClient(stallingHandler);
        var fastTimeoutFetcher = new ProfileFetcher(httpClient, TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            fastTimeoutFetcher.FetchToFileAsync(
                new Uri("https://sub.example.com/slow"),
                Path.Combine(_tempRoot, "slow.json"),
                ct: TestContext.Current.CancellationToken
            )
        );

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelableHandler = new StubHttpMessageHandler(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cancelClient = new HttpClient(cancelableHandler);
        var longTimeoutFetcher = new ProfileFetcher(cancelClient, TimeSpan.FromSeconds(10));

        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        Task fetchTask = longTimeoutFetcher.FetchToFileAsync(
            new Uri("https://sub.example.com/cancel"),
            Path.Combine(_tempRoot, "cancel.json"),
            ct: callerCts.Token
        );

        await started.Task;
        await callerCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetchTask);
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