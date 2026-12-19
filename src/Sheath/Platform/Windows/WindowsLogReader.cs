using System.Buffers;
using System.Text;

namespace Sheath.Platform.Windows;

internal static class WindowsLogReader
{
    private const int TailScanBufferSize = 8192;
    private const int ReadBufferSize = 8192;
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(150);

    private static readonly UTF8Encoding Utf8NoBom = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: false
    );

    public static async Task<string?> TryReadTailTextAsync(
        string logPath,
        int lines,
        CancellationToken ct = default
    )
    {
        if (lines <= 0)
        {
            return null;
        }

        using var writer = new StringWriter();
        await StreamLogsAsync(logPath, follow: false, lines, writer, ct);
        string text = writer.ToString().TrimEnd('\r', '\n');
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public static Task<int> StreamLogsAsync(
        string logPath,
        bool follow,
        int lines,
        TextWriter output,
        CancellationToken ct = default
    ) => StreamLogsAsync(logPath, follow, lines, output, DefaultPollInterval, ct);

    internal static async Task<int> StreamLogsAsync(
        string logPath,
        bool follow,
        int lines,
        TextWriter output,
        TimeSpan pollInterval,
        CancellationToken ct = default
    )
    {
        if (pollInterval <= TimeSpan.Zero)
        {
            pollInterval = DefaultPollInterval;
        }

        FileStream? stream = null;
        Decoder decoder = Utf8NoBom.GetDecoder();
        byte[] byteBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        char[] charBuffer = ArrayPool<char>.Shared.Rent(Utf8NoBom.GetMaxCharCount(ReadBufferSize));

        try
        {
            stream = TryOpenSharedRead(logPath);
            long offset = 0;

            if (stream is not null)
            {
                if (lines > 0 && stream.Length > 0)
                {
                    long startOffset = await FindTailStartOffsetAsync(stream, lines, ct);
                    stream.Seek(startOffset, SeekOrigin.Begin);
                    offset = await DrainToOutputAsync(
                        stream,
                        startOffset,
                        skipBomAtZero: startOffset == 0,
                        decoder,
                        byteBuffer,
                        charBuffer,
                        output,
                        ct
                    );
                }
                else
                {
                    offset = stream.Length;
                    stream.Seek(offset, SeekOrigin.Begin);
                }
            }

            if (!follow)
            {
                return 0;
            }

            while (!ct.IsCancellationRequested)
            {
                if (stream is null)
                {
                    stream = TryOpenSharedRead(logPath);
                    if (stream is not null)
                    {
                        decoder.Reset();
                        offset = await DrainToOutputAsync(
                            stream,
                            startOffset: 0,
                            skipBomAtZero: true,
                            decoder,
                            byteBuffer,
                            charBuffer,
                            output,
                            ct
                        );
                        continue;
                    }

                    await Task.Delay(pollInterval, ct);
                    continue;
                }

                long previousOffset = offset;
                offset = await DrainToOutputAsync(
                    stream,
                    offset,
                    skipBomAtZero: false,
                    decoder,
                    byteBuffer,
                    charBuffer,
                    output,
                    ct
                );

                if (offset != previousOffset)
                {
                    continue;
                }

                if (HasLogRotatedOrTruncated(logPath, stream, offset))
                {
                    // Drain any final bytes written to the old handle before rotation completed.
                    await DrainToOutputAsync(
                        stream,
                        offset,
                        skipBomAtZero: false,
                        decoder,
                        byteBuffer,
                        charBuffer,
                        output,
                        ct
                    );

                    await stream.DisposeAsync();
                    stream = null;
                    offset = 0;
                    decoder.Reset();
                    continue;
                }

                await Task.Delay(pollInterval, ct);
            }

            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync();
            }

            ArrayPool<byte>.Shared.Return(byteBuffer);
            ArrayPool<char>.Shared.Return(charBuffer);
        }
    }

    private static FileStream? TryOpenSharedRead(string logPath)
    {
        try
        {
            return new FileStream(
                logPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: ReadBufferSize,
                FileOptions.Asynchronous
            );
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<long> FindTailStartOffsetAsync(
        FileStream stream,
        int lines,
        CancellationToken ct
    )
    {
        long length = stream.Length;
        if (length <= 0)
        {
            return 0;
        }

        if (lines <= 0)
        {
            return length;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(TailScanBufferSize);
        try
        {
            long scanEnd = length;
            stream.Seek(length - 1, SeekOrigin.Begin);
            int readLast = await stream.ReadAsync(buffer.AsMemory(0, 1), ct);
            if (readLast == 1 && buffer[0] == (byte)'\n')
            {
                scanEnd = length - 1;
            }

            if (scanEnd <= 0)
            {
                return 0;
            }

            int newlineCount = 0;
            long cursor = scanEnd;

            while (cursor > 0)
            {
                int chunkSize = (int)Math.Min(cursor, buffer.Length);
                long chunkStart = cursor - chunkSize;
                stream.Seek(chunkStart, SeekOrigin.Begin);

                int totalRead = 0;
                while (totalRead < chunkSize)
                {
                    int read = await stream.ReadAsync(
                        buffer.AsMemory(totalRead, chunkSize - totalRead),
                        ct
                    );
                    if (read == 0)
                    {
                        break;
                    }

                    totalRead += read;
                }

                ReadOnlySpan<byte> slice = buffer.AsSpan(0, totalRead);
                while (!slice.IsEmpty)
                {
                    int nlIndex = slice.LastIndexOf((byte)'\n');
                    if (nlIndex < 0)
                    {
                        break;
                    }

                    newlineCount++;
                    if (newlineCount == lines)
                    {
                        return chunkStart + nlIndex + 1;
                    }

                    slice = slice[..nlIndex];
                }

                cursor = chunkStart;
            }

            return 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<long> DrainToOutputAsync(
        FileStream stream,
        long startOffset,
        bool skipBomAtZero,
        Decoder decoder,
        byte[] byteBuffer,
        char[] charBuffer,
        TextWriter output,
        CancellationToken ct
    )
    {
        long offset = startOffset;
        bool wroteAny = false;
        bool checkBom = skipBomAtZero && offset == 0;

        while (true)
        {
            int read = await stream.ReadAsync(byteBuffer.AsMemory(0, byteBuffer.Length), ct);
            if (read == 0)
            {
                break;
            }

            offset += read;

            int byteStart = 0;
            if (checkBom)
            {
                checkBom = false;
                if (
                    read >= 3
                    && byteBuffer[0] == 0xEF
                    && byteBuffer[1] == 0xBB
                    && byteBuffer[2] == 0xBF
                )
                {
                    byteStart = 3;
                }
            }

            int byteCount = read - byteStart;
            if (byteCount <= 0)
            {
                continue;
            }

            int charCount = decoder.GetChars(byteBuffer, byteStart, byteCount, charBuffer, 0, flush: false);
            if (charCount > 0)
            {
                await output.WriteAsync(charBuffer.AsMemory(0, charCount), ct);
                wroteAny = true;
            }
        }

        if (wroteAny)
        {
            await output.FlushAsync(ct);
        }

        return offset;
    }

    private static bool HasLogRotatedOrTruncated(string logPath, FileStream openStream, long offset)
    {
        FileInfo pathInfo = new(logPath);
        if (!pathInfo.Exists)
        {
            return true;
        }

        try
        {
            long pathLength = pathInfo.Length;
            long openLength = openStream.Length;
            if (openLength < offset || pathLength < offset)
            {
                return true;
            }

            if (pathInfo.CreationTimeUtc != File.GetCreationTimeUtc(openStream.SafeFileHandle))
            {
                return true;
            }

            // Detect move-rotation even under NTFS file system tunneling (where CreationTimeUtc
            // is preserved on the newly created file): for the same file, openLength (queried
            // after pathLength) is always >= pathLength, so pathLength > openLength means logPath
            // now points to a different file.
            return pathLength > openLength;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
