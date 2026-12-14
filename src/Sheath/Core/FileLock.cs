using System.Diagnostics;

namespace Sheath.Core;

internal sealed class FileLock : IAsyncDisposable, IDisposable
{
    private const UnixFileMode DirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode LockFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly FileStream _stream;

    private FileLock(FileStream stream) => _stream = stream;

    public static async Task<FileLock> AcquireAsync(
        string lockFilePath,
        TimeSpan? timeout = null,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockFilePath);

        TimeSpan effectiveTimeout = timeout ?? DefaultTimeout;
        string? dir = Path.GetDirectoryName(lockFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            StoreHelper.EnsureDirectory(dir, DirectoryMode);
        }

        FileStreamOptions options = new()
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = LockFileMode;
        }

        long startTicks = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                return new FileLock(new FileStream(lockFilePath, options));
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(startTicks) < effectiveTimeout)
            {
                await Task.Delay(RetryDelay, ct);
            }
            catch (IOException ex)
            {
                throw new TimeoutException(
                    $"Timed out after {effectiveTimeout.TotalSeconds:0.#}s waiting for lock '{lockFilePath}'.",
                    ex
                );
            }
        }
    }

    public void Dispose() => _stream.Dispose();

    public ValueTask DisposeAsync() => _stream.DisposeAsync();
}
