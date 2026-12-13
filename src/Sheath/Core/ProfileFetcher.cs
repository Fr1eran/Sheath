using System.Buffers;

namespace Sheath.Core;

internal sealed class ProfileFetcher(
    HttpClient httpClient,
    TimeSpan? fetchTimeout = null,
    long maxBytes = ProfileFetcher.DefaultMaxBytes
)
{
    internal const long DefaultMaxBytes = 10L * 1024 * 1024;
    internal const string DefaultSingBoxVersion = "1.14";
    private const int CopyBufferSize = 81920;
    private static readonly TimeSpan DefaultFetchTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _fetchTimeout = fetchTimeout ?? DefaultFetchTimeout;

    private readonly long _maxBytes = maxBytes > 0
        ? maxBytes
        : throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "Max bytes must be positive.");

    public static HttpClient CreateHttpClient() =>
        new() { Timeout = Timeout.InfiniteTimeSpan };

    public static Uri ValidateAndParseUrl(string rawUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawUrl);

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            throw new ArgumentException(
                $"Unsupported subscription URL '{rawUrl}'. Only HTTP and HTTPS URLs are allowed.",
                nameof(rawUrl)
            );
        }

        EnsureHttpUri(uri);
        return uri;
    }

    public async Task FetchToFileAsync(
        Uri sourceUri,
        string destinationFilePath,
        string? singBoxVersion = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(sourceUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);
        EnsureHttpUri(sourceUri);

        using var request = CreateGetRequest(sourceUri, singBoxVersion);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_fetchTimeout);

        try
        {
            using HttpResponseMessage response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token
            );

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Failed to fetch profile from '{sourceUri}' (HTTP {(int)response.StatusCode} {response.ReasonPhrase}).",
                    inner: null,
                    statusCode: response.StatusCode
                );
            }

            if (response.Content.Headers.ContentLength is { } contentLength && contentLength > _maxBytes)
            {
                throw new InvalidDataException(
                    $"Remote profile exceeds maximum allowed size of {_maxBytes} bytes (Content-Length: {contentLength})."
                );
            }

            await using Stream remoteStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            try
            {
                await WriteBoundedStreamAsync(remoteStream, destinationFilePath, timeoutCts.Token);
            }
            catch
            {
                StoreHelper.TryDeleteFile(destinationFilePath);
                throw;
            }
        }
        catch (OperationCanceledException) when (
            !ct.IsCancellationRequested && timeoutCts.IsCancellationRequested
        )
        {
            throw new TimeoutException(
                $"Fetching profile from '{sourceUri}' timed out after {_fetchTimeout.TotalSeconds:0.###}s."
            );
        }
    }

    private static void EnsureHttpUri(Uri uri)
    {
        if (
            !uri.IsAbsoluteUri
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        )
        {
            throw new ArgumentException(
                $"Unsupported subscription URL '{uri}'. Only HTTP and HTTPS URLs are allowed.",
                nameof(uri)
            );
        }
    }

    private async Task WriteBoundedStreamAsync(
        Stream remoteStream,
        string destinationFilePath,
        CancellationToken ct
    )
    {
        FileStreamOptions streamOptions = new()
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = CopyBufferSize,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            streamOptions.UnixCreateMode = ProfileStore.ProfileFileMode;
        }

        await using var fileStream = new FileStream(destinationFilePath, streamOptions);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        long totalBytes = 0;

        try
        {
            int read;
            while ((read = await remoteStream.ReadAsync(buffer.AsMemory(), ct)) > 0)
            {
                totalBytes += read;
                if (totalBytes > _maxBytes)
                {
                    throw new InvalidDataException(
                        $"Remote profile exceeds maximum allowed size of {_maxBytes} bytes."
                    );
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static HttpRequestMessage CreateGetRequest(Uri sourceUri, string? singBoxVersion)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, sourceUri);
        string version = string.IsNullOrWhiteSpace(singBoxVersion)
            ? DefaultSingBoxVersion
            : singBoxVersion.Trim();

        request.Headers.UserAgent.TryParseAdd($"sing-box/{version}");
        return request;
    }
}