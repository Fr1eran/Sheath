using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sheath.Core;

internal static class StoreHelper
{
    public static async Task WriteAsync(
        string destinationPath,
        Func<string, CancellationToken, Task> writeTempAsync,
        UnixFileMode? fileUnixMode = null,
        UnixFileMode? directoryUnixMode = null,
        CancellationToken ct = default
    )
    {
        var tempPath = PrepareTempPath(destinationPath, directoryUnixMode);
        try
        {
            await writeTempAsync(tempPath, ct);
            ApplyUnixFileMode(tempPath, fileUnixMode);
            File.Move(tempPath, destinationPath, true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public static void Write(
        string destinationPath,
        Action<string> writeTemp,
        UnixFileMode? fileUnixMode = null,
        UnixFileMode? directoryUnixMode = null
    )
    {
        string tempPath = PrepareTempPath(destinationPath, directoryUnixMode);
        try
        {
            writeTemp(tempPath);
            ApplyUnixFileMode(tempPath, fileUnixMode);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public static Task SaveJsonAsync<T>(
        string destinationPath,
        T value,
        JsonTypeInfo<T> typeInfo,
        UnixFileMode? fileUnixMode = null,
        UnixFileMode? directoryUnixMode = null,
        CancellationToken ct = default
    ) => WriteAsync(
        destinationPath,
        async (tempPath, token) =>
        {
            FileStreamOptions streamOptions = new()
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows() && fileUnixMode is { } mode)
            {
                streamOptions.UnixCreateMode = mode;
            }

            await using var stream = new FileStream(tempPath, streamOptions);
            await JsonSerializer.SerializeAsync(stream, value, typeInfo, token);
            stream.Flush(true);
        },
        fileUnixMode,
        directoryUnixMode,
        ct
    );

    public static void CopyReplace(
        string sourcePath,
        string destinationPath,
        UnixFileMode? fileUnixMode = null,
        UnixFileMode? directoryUnixMode = null
    ) =>
        Write(
            destinationPath,
            tempPath => File.Copy(sourcePath, tempPath, overwrite: true),
            fileUnixMode,
            directoryUnixMode
        );

    internal static void EnsureDirectory(string directoryPath, UnixFileMode? directoryUnixMode = null)
    {
        if (!OperatingSystem.IsWindows() && directoryUnixMode is { } dirMode)
        {
            Directory.CreateDirectory(directoryPath, dirMode);
            File.SetUnixFileMode(directoryPath, dirMode);
            return;
        }

        Directory.CreateDirectory(directoryPath);
    }

    private static string PrepareTempPath(
        string destinationPath,
        UnixFileMode? directoryUnixMode = null
    )
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
        {
            EnsureDirectory(dir, directoryUnixMode);
        }

        return $"{destinationPath}.{Guid.NewGuid():N}.tmp";
    }

    private static void ApplyUnixFileMode(string path, UnixFileMode? fileUnixMode)
    {
        if (!OperatingSystem.IsWindows() && fileUnixMode is { } mode)
        {
            File.SetUnixFileMode(path, mode);
        }
    }


    internal static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static bool TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}