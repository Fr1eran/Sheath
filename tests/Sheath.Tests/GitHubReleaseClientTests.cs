using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class GitHubReleaseClientTests : IDisposable
{
    private readonly string _tempRoot;

    public GitHubReleaseClientTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-github-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    public void ResolveGitHubToken_PrefersGitHubTokenOverGhToken()
    {
        var env = new Dictionary<string, string?>
        {
            ["GITHUB_TOKEN"] = "  primary-token  ",
            ["GH_TOKEN"] = "secondary-token"
        };

        string? token = GitHubReleaseClient.ResolveGitHubToken(name => env.GetValueOrDefault(name));

        Assert.Equal("primary-token", token);
    }

    [Fact]
    public void ResolveGitHubToken_FallsBackToGhToken_WhenGitHubTokenUnsetOrWhitespace()
    {
        var env = new Dictionary<string, string?>
        {
            ["GITHUB_TOKEN"] = "   ",
            ["GH_TOKEN"] = "  fallback-token\t"
        };

        string? token = GitHubReleaseClient.ResolveGitHubToken(name => env.GetValueOrDefault(name));

        Assert.Equal("fallback-token", token);
    }

    [Fact]
    public void ResolveGitHubToken_ReturnsNull_WhenBothUnset()
    {
        string? token = GitHubReleaseClient.ResolveGitHubToken(_ => null);

        Assert.Null(token);
    }

    [Theory]
    [InlineData("GITHUB_TOKEN", "bad token")]
    [InlineData("GH_TOKEN", "bad\ntoken")]
    [InlineData("GITHUB_TOKEN", "bad\ttoken")]
    public void ResolveGitHubToken_ThrowsOnInternalWhitespace(string variableName, string value)
    {
        var env = new Dictionary<string, string?>
        {
            [variableName] = value
        };

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            GitHubReleaseClient.ResolveGitHubToken(name => env.GetValueOrDefault(name)));

        Assert.Contains(variableName, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateHttpClient_ConfiguresHeadersWithoutAuthorization()
    {
        using HttpClient client = GitHubReleaseClient.CreateHttpClient();

        Assert.Null(client.DefaultRequestHeaders.Authorization);
        Assert.NotEmpty(client.DefaultRequestHeaders.UserAgent);
        Assert.Contains(
            client.DefaultRequestHeaders.Accept,
            h => string.Equals(h.MediaType, "application/vnd.github+json", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetLatestReleaseAsync_Stable_RequestsLatestEndpoint()
    {
        const string json = """
                            {
                              "tag_name": "v1.14.0",
                              "body": "Stable release",
                              "prerelease": false,
                              "draft": false,
                              "published_at": "2026-12-01T00:00:00Z",
                              "assets": []
                            }
                            """;

        var handler = new FakeHttpMessageHandler(_ => JsonResponse(json));
        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);

        GitHubReleaseDto release = await client.GetLatestReleaseAsync(
            includePrerelease: false,
            TestContext.Current.CancellationToken);

        Assert.Equal("v1.14.0", release.TagName);
        Assert.False(release.Prerelease);
        Assert.False(release.Draft);
        Assert.Single(handler.Requests);
        Assert.Equal(
            "https://api.github.com/repos/SagerNet/sing-box/releases/latest",
            handler.Requests[0].RequestUri?.ToString());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GetLatestReleaseAsync_Stable_RejectsDraftOrPrerelease(bool draft, bool prerelease)
    {
        var dto = new GitHubReleaseDto("v1.14.1-rc.1", null, prerelease, draft, null, []);
        string json = JsonSerializer.Serialize(dto, SheathJsonContext.Default.GitHubReleaseDto);

        var handler = new FakeHttpMessageHandler(_ => JsonResponse(json));
        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.GetLatestReleaseAsync(includePrerelease: false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetLatestReleaseAsync_Unstable_SelectsFirstNonDraftPrerelease()
    {
        GitHubReleaseDto[] releases =
        [
            new("v1.15.0-alpha.9", null, Prerelease: true, Draft: true, null, []),
            new("v1.14.0", null, Prerelease: false, Draft: false, null, []),
            new("v1.15.0-alpha.8", null, Prerelease: true, Draft: false, null, []),
            new("v1.15.0-alpha.7", null, Prerelease: true, Draft: false, null, [])
        ];
        string json = JsonSerializer.Serialize(releases, SheathJsonContext.Default.GitHubReleaseDtoArray);

        var handler = new FakeHttpMessageHandler(_ => JsonResponse(json));
        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);

        GitHubReleaseDto selected = await client.GetLatestReleaseAsync(
            includePrerelease: true,
            TestContext.Current.CancellationToken);

        Assert.Equal("v1.15.0-alpha.8", selected.TagName);
        Assert.True(selected.Prerelease);
        Assert.False(selected.Draft);
        Assert.Single(handler.Requests);
        Assert.Equal(
            "https://api.github.com/repos/SagerNet/sing-box/releases?per_page=10",
            handler.Requests[0].RequestUri?.ToString());
    }

    [Fact]
    public async Task GetLatestReleaseAsync_Unstable_FollowsNextLinkUpToFivePages()
    {
        GitHubReleaseDto[] stablePage =
        [
            new("v1.14.0", null, Prerelease: false, Draft: false, null, [])
        ];
        GitHubReleaseDto[] page5 =
        [
            new("v1.15.0-alpha.1", null, Prerelease: true, Draft: false, null, [])
        ];

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            int page = url.Contains("page=5", StringComparison.Ordinal) ? 5
                : url.Contains("page=4", StringComparison.Ordinal) ? 4
                : url.Contains("page=3", StringComparison.Ordinal) ? 3
                : url.Contains("page=2", StringComparison.Ordinal) ? 2
                : 1;

            HttpResponseMessage resp = JsonResponse(JsonSerializer.Serialize(
                page == 5 ? page5 : stablePage,
                SheathJsonContext.Default.GitHubReleaseDtoArray));
            if (page < 6)
            {
                resp.Headers.TryAddWithoutValidation(
                    "Link",
                    $"<https://api.github.com/repos/SagerNet/sing-box/releases?per_page=10&page={page + 1}>; rel=\"next\"");
            }

            return resp;
        });

        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);

        GitHubReleaseDto selected = await client.GetLatestReleaseAsync(
            includePrerelease: true,
            TestContext.Current.CancellationToken);

        Assert.Equal("v1.15.0-alpha.1", selected.TagName);
        Assert.Equal(5, handler.Requests.Count);
    }

    [Fact]
    public async Task GetLatestReleaseAsync_Unstable_StopsAfterFivePagesWhenNoPrereleaseFound()
    {
        GitHubReleaseDto[] stablePage =
        [
            new("v1.14.0", null, Prerelease: false, Draft: false, null, [])
        ];

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            int page = url.Contains("page=", StringComparison.Ordinal)
                ? int.Parse(url[(url.LastIndexOf('=') + 1)..])
                : 1;

            HttpResponseMessage resp = JsonResponse(JsonSerializer.Serialize(
                stablePage,
                SheathJsonContext.Default.GitHubReleaseDtoArray));
            resp.Headers.TryAddWithoutValidation(
                "Link",
                $"<https://api.github.com/repos/SagerNet/sing-box/releases?per_page=10&page={page + 1}>; rel=\"next\"");
            return resp;
        });

        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetLatestReleaseAsync(includePrerelease: true, TestContext.Current.CancellationToken));

        Assert.Equal(5, handler.Requests.Count);
    }

    [Fact]
    public async Task GetLatestReleaseAsync_Unstable_ThrowsWhenNoPrereleaseAvailable()
    {
        GitHubReleaseDto[] releases =
        [
            new("v1.15.0-alpha.1", null, Prerelease: true, Draft: true, null, []),
            new("v1.14.0", null, Prerelease: false, Draft: false, null, [])
        ];
        string json = JsonSerializer.Serialize(releases, SheathJsonContext.Default.GitHubReleaseDtoArray);

        var handler = new FakeHttpMessageHandler(_ => JsonResponse(json));
        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetLatestReleaseAsync(includePrerelease: true, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetReleaseAsync_NormalizesTagAndQueriesTagsEndpoint()
    {
        var dto = new GitHubReleaseDto("v1.14.0", null, false, false, null, []);
        string json = JsonSerializer.Serialize(dto, SheathJsonContext.Default.GitHubReleaseDto);

        var handler = new FakeHttpMessageHandler(_ => JsonResponse(json));
        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);

        GitHubReleaseDto release = await client.GetReleaseAsync(
            "1.14.0",
            TestContext.Current.CancellationToken);

        Assert.Equal("v1.14.0", release.TagName);
        Assert.Single(handler.Requests);
        Assert.Equal(
            "https://api.github.com/repos/SagerNet/sing-box/releases/tags/v1.14.0",
            handler.Requests[0].RequestUri?.ToString());
    }

    [Fact]
    public async Task TokenSecurity_AttachesBearerOnlyToApiRequests_NeverToDownloadsOrDefaultHeaders()
    {
        byte[] payload = "sing-box-archive-payload"u8.ToArray();
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        var stableDto = new GitHubReleaseDto("v1.14.0", null, false, false, null, []);
        var unstableArray = new[] { new GitHubReleaseDto("v1.15.0-rc.1", null, true, false, null, []) };

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/latest", StringComparison.Ordinal) || url.Contains("/tags/", StringComparison.Ordinal))
            {
                return JsonResponse(JsonSerializer.Serialize(stableDto, SheathJsonContext.Default.GitHubReleaseDto));
            }

            if (url.Contains("?per_page=10", StringComparison.Ordinal))
            {
                return JsonResponse(JsonSerializer.Serialize(unstableArray,
                    SheathJsonContext.Default.GitHubReleaseDtoArray));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        });

        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient, "ghp_super_secret_token");

        Assert.Null(httpClient.DefaultRequestHeaders.Authorization);

        await client.GetLatestReleaseAsync(includePrerelease: false, TestContext.Current.CancellationToken);
        await client.GetLatestReleaseAsync(includePrerelease: true, TestContext.Current.CancellationToken);
        await client.GetReleaseAsync("1.14.0", TestContext.Current.CancellationToken);

        string directDest = Path.Combine(_tempRoot, "direct.bin");
        await client.DownloadAndVerifyAsync(
            "https://github.com/SagerNet/sing-box/releases/download/v1.14.0/sing-box.tar.gz",
            directDest,
            expectedSha,
            ct: TestContext.Current.CancellationToken);

        string mirrorDest = Path.Combine(_tempRoot, "mirror.bin");
        await client.DownloadAndVerifyAsync(
            "https://mirror.example.com/https://github.com/SagerNet/sing-box/releases/download/v1.14.0/sing-box.tar.gz",
            mirrorDest,
            expectedSha,
            ct: TestContext.Current.CancellationToken);

        Assert.Null(httpClient.DefaultRequestHeaders.Authorization);
        Assert.Equal(5, handler.Requests.Count);

        for (int i = 0; i < 3; i++)
        {
            AuthenticationHeaderValue? auth = handler.Requests[i].Authorization;
            Assert.NotNull(auth);
            Assert.Equal("Bearer", auth.Scheme);
            Assert.Equal("ghp_super_secret_token", auth.Parameter);
        }

        Assert.Null(handler.Requests[3].Authorization);
        Assert.Null(handler.Requests[4].Authorization);
    }

    [Fact]
    public async Task GetReleaseAsync_When404_ThrowsClearHttpRequestException()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetReleaseAsync("9.99.9", TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Contains("v9.99.9", ex.Message, StringComparison.Ordinal);
        Assert.Contains("404", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task GetLatestReleaseAsync_WhenRateLimited_ThrowsActionableMessageMentioningTokens(
        HttpStatusCode statusCode)
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(statusCode));
        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetLatestReleaseAsync(includePrerelease: false, TestContext.Current.CancellationToken));

        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Contains("GITHUB_TOKEN", ex.Message, StringComparison.Ordinal);
        Assert.Contains("GH_TOKEN", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvePlatformAsset_ExtractsDigestAndRewritesMirrorUrl()
    {
        const string sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        GitHubReleaseDto release = CreateMultiPlatformRelease("v1.14.0", sha, useDigest: true);

        ResolvedReleaseAsset direct = GitHubReleaseClient.ResolvePlatformAsset(release);
        ResolvedReleaseAsset mirrored = GitHubReleaseClient.ResolvePlatformAsset(
            release,
            "https://ghproxy.example/");

        Assert.Equal("1.14.0", direct.Version);
        Assert.Equal(sha, direct.ExpectedSha256);
        Assert.StartsWith("https://github.com/SagerNet/sing-box/releases/download/v1.14.0/", direct.DownloadUrl);
        Assert.Equal($"https://ghproxy.example/{direct.DownloadUrl}", mirrored.DownloadUrl);
    }

    [Fact]
    public void ResolvePlatformAsset_ExtractsSha256FromReleaseBody_WhenDigestMissing()
    {
        const string sha = "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789";
        GitHubReleaseDto release = CreateMultiPlatformRelease("v1.14.0", sha, useDigest: false);

        ResolvedReleaseAsset resolved = GitHubReleaseClient.ResolvePlatformAsset(release);

        Assert.Equal(sha.ToLowerInvariant(), resolved.ExpectedSha256);
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_ValidSha256_WritesFileAndReportsFinalProgress()
    {
        byte[] payload = Encoding.UTF8.GetBytes(new string('A', 200));
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        var handler = new FakeHttpMessageHandler(_ =>
        {
            var content = new StreamContent(new ChunkedMemoryStream(payload, chunkSize: 10));
            content.Headers.ContentLength = payload.Length;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            };
        });

        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);
        var progress = new RecordingProgress();
        string destPath = Path.Combine(_tempRoot, "sing-box.tar.gz");

        await client.DownloadAndVerifyAsync(
            "https://github.com/SagerNet/sing-box/releases/download/v1.14.0/sing-box.tar.gz",
            destPath,
            expectedSha,
            progress,
            TestContext.Current.CancellationToken);

        Assert.True(File.Exists(destPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(destPath, TestContext.Current.CancellationToken));
        Assert.NotEmpty(progress.Reports);
        Assert.True(progress.Reports.Count < 20);
        Assert.Equal(new DownloadProgress(payload.Length, payload.Length), progress.Reports[^1]);
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_Sha256Mismatch_ThrowsAndLeavesNoDestinationFile()
    {
        byte[] payload = "corrupted-payload"u8.ToArray();
        string wrongSha = new('0', 64);

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        });

        using var httpClient = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient);
        string destPath = Path.Combine(_tempRoot, "corrupted.tar.gz");

        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadAndVerifyAsync(
                "https://github.com/SagerNet/sing-box/releases/download/v1.14.0/sing-box.tar.gz",
                destPath,
                wrongSha,
                ct: TestContext.Current.CancellationToken));

        Assert.Contains("SHA-256", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destPath));
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static GitHubReleaseDto CreateMultiPlatformRelease(string tag, string sha, bool useDigest)
    {
        string version = tag.TrimStart('v', 'V');
        string[] assetNames =
        [
            $"sing-box-{version}-linux-amd64.tar.gz",
            $"sing-box-{version}-linux-arm64.tar.gz",
            $"sing-box-{version}-windows-amd64.zip",
            $"sing-box-{version}-windows-arm64.zip"
        ];

        string? digest = useDigest ? $"sha256:{sha}" : null;
        string? body = useDigest
            ? null
            : string.Join('\n', assetNames.Select(name => $"{sha}  {name}"));

        GitHubAssetDto[] assets = assetNames
            .Select(name => new GitHubAssetDto(
                name,
                $"https://github.com/SagerNet/sing-box/releases/download/{tag}/{name}",
                1024,
                digest))
            .ToArray();

        return new GitHubReleaseDto(tag, body, Prerelease: false, Draft: false, null, assets);
    }

    private sealed class RecordingProgress : IProgress<DownloadProgress>
    {
        public List<DownloadProgress> Reports { get; } = [];

        public void Report(DownloadProgress value) => Reports.Add(value);
    }

    private sealed class ChunkedMemoryStream(byte[] data, int chunkSize) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;

        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= data.Length)
            {
                return 0;
            }

            int toCopy = Math.Min(Math.Min(count, chunkSize), data.Length - _offset);
            Array.Copy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_offset >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            int toCopy = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _offset);
            data.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}