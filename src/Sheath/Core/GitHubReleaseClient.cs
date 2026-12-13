using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sheath.Core;

internal readonly record struct DownloadProgress(long BytesRead, long? TotalBytes);

internal sealed record ResolvedReleaseAsset(
    string Version,
    string AssetName,
    string DownloadUrl,
    string ExpectedSha256,
    long Size
);

internal sealed class GitHubReleaseClient(HttpClient httpClient, string? githubToken = null)
{
    private const string SingBoxReleaseApiBase = "https://api.github.com/repos/SagerNet/sing-box/releases";
    private const long ProgressReportIntervalMs = 80;
    private readonly string? _githubToken = string.IsNullOrWhiteSpace(githubToken) ? null : githubToken.Trim();

    public static string? ResolveGitHubToken(Func<string, string?>? getEnvironmentVariable = null)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;

        return ReadAndValidateToken(getEnvironmentVariable, "GITHUB_TOKEN")
               ?? ReadAndValidateToken(getEnvironmentVariable, "GH_TOKEN");
    }

    private static string? ReadAndValidateToken(Func<string, string?> getEnvironmentVariable, string name)
    {
        var raw = getEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();

        if (trimmed.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException(
                $"Environment variable '{name}' contains whitespace or newline characters."
            );
        }

        return trimmed;
    }

    public static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("sheath", "0.1")
        );
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json")
        );
        return client;
    }

    public async Task<GitHubReleaseDto> GetLatestReleaseAsync(
        CoreChannel channel,
        CancellationToken ct = default)
    {
        switch (channel)
        {
            case CoreChannel.Stable:
            {
                string url = $"{SingBoxReleaseApiBase}/latest";
                using var request = CreateApiGetRequest(url);
                using var response = await SendAsync(
                    request,
                    HttpCompletionOption.ResponseContentRead,
                    "Latest stable release",
                    ct);

                var release = await response.Content.ReadFromJsonAsync(
                                  SheathJsonContext.Default.GitHubReleaseDto,
                                  ct)
                              ?? throw new InvalidDataException(
                                  "The GitHub Releases API returned an empty JSON payload.");

                if (release.Draft || release.Prerelease)
                {
                    throw new InvalidDataException(
                        $"Latest release '{release.TagName}' is marked as draft or prerelease and cannot be used for the stable channel.");
                }

                return release;
            }
            case CoreChannel.Unstable:
            {
                const int perPage = 10;
                const int maxPages = 5;
                string? nextUrl = $"{SingBoxReleaseApiBase}?per_page={perPage}";

                for (int page = 1; page <= maxPages && nextUrl is not null; page++)
                {
                    using var request = CreateApiGetRequest(nextUrl);
                    using var response = await SendAsync(
                        request,
                        HttpCompletionOption.ResponseContentRead,
                        "GitHub releases list",
                        ct);

                    var releases = await response.Content.ReadFromJsonAsync(
                                       SheathJsonContext.Default.GitHubReleaseDtoArray,
                                       ct)
                                   ?? throw new InvalidDataException(
                                       "The GitHub Releases API returned an empty JSON payload.");

                    GitHubReleaseDto? found = releases.FirstOrDefault(static r => !r.Draft && r.Prerelease);
                    if (found is not null)
                    {
                        return found;
                    }

                    nextUrl = TryGetNextPageUrl(response.Headers);
                }

                throw new InvalidOperationException(
                    $"No non-draft prerelease was found within {maxPages} pages of GitHub releases for the unstable channel.");
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(channel), channel, null);
        }
    }

    public async Task<GitHubReleaseDto> GetReleaseAsync(
        string version,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);

        string tag = NormalizeTag(version.Trim());
        string url = $"{SingBoxReleaseApiBase}/tags/{Uri.EscapeDataString(tag)}";

        using var request = CreateApiGetRequest(url);
        using var response = await SendAsync(
            request,
            HttpCompletionOption.ResponseContentRead,
            $"Release tag '{tag}'",
            ct);

        return await response.Content.ReadFromJsonAsync(
                   SheathJsonContext.Default.GitHubReleaseDto,
                   ct)
               ?? throw new InvalidDataException("The GitHub Releases API returned an empty JSON payload.");
    }

    public static ResolvedReleaseAsset ResolvePlatformAsset(
        GitHubReleaseDto release,
        string? mirrorBaseUrl = null
    )
    {
        var cleanVersion = release.TagName.TrimStart('v', 'V');
        var (os, ext) = GetPlatformPackageSpec();
        var arch = GetPlatformArch();
        var expectedAssetName = $"sing-box-{cleanVersion}-{os}-{arch}.{ext}";

        var asset = release.Assets.FirstOrDefault(a =>
            a.Name.Equals(expectedAssetName, StringComparison.OrdinalIgnoreCase)
        ) ?? throw new FileNotFoundException(
            $"Cannot find matched package: {expectedAssetName} in Release {release.TagName}");

        var sha256 = ExtractSha256(asset, release.Body);
        var effectiveUrl = SettingsStore.RewriteGitHubDownloadUrl(asset.BrowserDownloadUrl, mirrorBaseUrl);

        return new ResolvedReleaseAsset(cleanVersion, asset.Name, effectiveUrl, sha256, asset.Size);
    }

    public async Task DownloadAndVerifyAsync(
        string downloadUrl,
        string destinationFilePath,
        string expectedSha256,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            await StoreHelper.WriteAsync(
                destinationFilePath,
                async (tempPath, token) =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
                    using var response = await SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        $"Download asset at '{downloadUrl}'",
                        token);

                    var totalBytes = response.Content.Headers.ContentLength;
                    long bytesRead = 0;
                    long lastReportTick = Environment.TickCount64;
                    long lastReportedBytes = -1;

                    await using Stream remoteStream = await response.Content.ReadAsStreamAsync(token);
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                    // Compute hash code while downloading
                    await using (var fileStream = File.Create(tempPath))
                    {
                        int read;
                        while ((read = await remoteStream.ReadAsync(buffer, token)) > 0)
                        {
                            await fileStream.WriteAsync(buffer.AsMemory(0, read), token);
                            hasher.AppendData(buffer.AsSpan(0, read));
                            bytesRead += read;

                            if (progress is not null)
                            {
                                long now = Environment.TickCount64;
                                if (now - lastReportTick >= ProgressReportIntervalMs)
                                {
                                    progress.Report(new DownloadProgress(bytesRead, totalBytes));
                                    lastReportTick = now;
                                    lastReportedBytes = bytesRead;
                                }
                            }
                        }
                    }

                    if (progress is not null && lastReportedBytes != bytesRead)
                    {
                        progress.Report(new DownloadProgress(bytesRead, totalBytes));
                    }

                    var actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
                    if (!actualSha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"SHA-256 check failed! expected: {expectedSha256}, actual: {actualSha256}");
                    }
                },
                ct: ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private HttpRequestMessage CreateApiGetRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (_githubToken is not null
            && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _githubToken);
        }

        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        HttpCompletionOption completionOption,
        string notFoundDetail,
        CancellationToken ct)
    {
        var response = await httpClient.SendAsync(request, completionOption, ct);
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                throw CreateHttpStatusException(response, notFoundDetail);
            }
        }

        return response;
    }

    private static HttpRequestException CreateHttpStatusException(
        HttpResponseMessage response,
        string notFoundDetail)
    {
        int status = (int)response.StatusCode;
        string message = response.StatusCode switch
        {
            HttpStatusCode.NotFound => $"{notFoundDetail} was not found (HTTP 404).",
            HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests =>
                $"GitHub request rate-limited or forbidden (HTTP {status}). Set the GITHUB_TOKEN or GH_TOKEN environment variable to authenticate API requests and increase rate limits.",
            _ => $"HTTP request failed with status {status} ({response.ReasonPhrase})."
        };

        return new HttpRequestException(message, inner: null, statusCode: response.StatusCode);
    }

    internal static string ExtractSha256(GitHubAssetDto asset, string? releaseBody)
    {
        if (TryParseSha256Digest(asset.Digest, out var digestHex))
        {
            return digestHex;
        }

        if (!string.IsNullOrWhiteSpace(releaseBody))
        {
            foreach (var line in releaseBody.Split(['\r', '\n'],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.Contains(asset.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryExtract64HexFromLine(line, out var lineHex))
                {
                    return lineHex;
                }
            }
        }

        throw new InvalidDataException(
            $"Unable to extract a trusted SHA-256 checksum for the installation package '{asset.Name}'");
    }

    private static bool TryParseSha256Digest(string? digest, out string hex)
    {
        hex = string.Empty;
        if (string.IsNullOrWhiteSpace(digest))
        {
            return false;
        }

        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string candidate = digest[prefix.Length..].Trim();
        if (!IsValidSha256Hex(candidate))
        {
            return false;
        }

        hex = candidate.ToLowerInvariant();
        return true;
    }

    private static bool TryExtract64HexFromLine(string line, out string hex)
    {
        hex = string.Empty;
        foreach (var token in line.Split([' ', '\t', '`', '|', '(', ')'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = token.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? token[7..]
                : token;
            if (IsValidSha256Hex(candidate))
            {
                hex = candidate.ToLowerInvariant();
                return true;
            }
        }

        return false;
    }

    private static bool IsValidSha256Hex(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string? TryGetNextPageUrl(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Link", out IEnumerable<string>? values))
        {
            return null;
        }

        foreach (string headerValue in values)
        {
            foreach (string part in headerValue.Split(','))
            {
                if (!part.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase)
                    && !part.Contains("rel='next'", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int start = part.IndexOf('<');
                int end = part.IndexOf('>', start + 1);
                if (start >= 0 && end > start + 1)
                {
                    return part[(start + 1)..end].Trim();
                }
            }
        }

        return null;
    }

    private static (string Os, string Ext) GetPlatformPackageSpec()
    {
        if (OperatingSystem.IsWindows())
        {
            return ("windows", "zip");
        }

        if (OperatingSystem.IsLinux())
        {
            return ("linux", "tar.gz");
        }

        throw new PlatformNotSupportedException("Currently, only Windows and Linux platforms are supported");
    }

    private static string GetPlatformArch() =>
        RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            var unsupported =>
                throw new PlatformNotSupportedException($"Unsupported CPU architecture: {unsupported}")
        };

    private static string NormalizeTag(string version) =>
        version.StartsWith('v') || version.StartsWith('V') ? $"v{version[1..]}" : $"v{version}";
}