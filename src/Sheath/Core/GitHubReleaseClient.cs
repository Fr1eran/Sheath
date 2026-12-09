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

internal sealed class GitHubReleaseClient(HttpClient httpClient)
{
    private const string ReleaseApiBase = "https://api.github.com/repos/SagerNet/sing-box/releases";

    public static HttpClient CreateHttpClient(string? proxyUrl = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            handler.Proxy = new WebProxy(proxyUrl);
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler)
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

    public async Task<GitHubReleaseDto> GetReleaseAsync(
        string? version = null,
        CancellationToken ct = default
    )
    {
        string url = string.IsNullOrWhiteSpace(version)
            ? $"{ReleaseApiBase}/latest"
            : $"{ReleaseApiBase}/tags/{Uri.EscapeDataString(NormalizeTag(version))}";

        using HttpResponseMessage response = await httpClient.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync(
                   SheathJsonContext.Default.GitHubReleaseDto, ct)
               ?? throw new InvalidDataException("The GitHub Releases API returned an empty JSON payload");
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
                    using var response = await httpClient.GetAsync(
                        downloadUrl, HttpCompletionOption.ResponseHeadersRead, token);
                    response.EnsureSuccessStatusCode();

                    var totalBytes = response.Content.Headers.ContentLength;
                    long bytesRead = 0;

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
                            progress?.Report(new DownloadProgress(bytesRead, totalBytes));
                        }
                    }

                    var actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
                    if (!actualSha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"SHA-256 check failed! expected: {expectedSha256}, actual: {actualSha256}");
                    }
                },
                ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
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
                throw new PlatformNotSupportedException($" Unsupported CPU architecture: {unsupported}")
        };

    private static string NormalizeTag(string version) =>
        version.StartsWith('v') || version.StartsWith('V') ? $"v{version[1..]}" : $"v{version}";
}