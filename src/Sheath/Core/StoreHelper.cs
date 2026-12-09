using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sheath.Core;

internal static class StoreHelper
{
    public static async Task WriteAsync(
        string destinationPath, Func<string, CancellationToken, Task> writeTempAsync, CancellationToken ct = default)
    {
        var tempPath = PrepareTempPath(destinationPath);
        try
        {
            await writeTempAsync(tempPath, ct);
            File.Move(tempPath, destinationPath, true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static void Write(string destinationPath, Action<string> writeTemp)
    {
        string tempPath = PrepareTempPath(destinationPath);
        try
        {
            writeTemp(tempPath);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static Task SaveJsonAsync<T>(
        string destinationPath,
        T value,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default
    ) => WriteAsync(destinationPath, async (tempPath, token) =>
    {
        await using var stream = new FileStream(
            tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 4096, true
        );
        await JsonSerializer.SerializeAsync(stream, value, typeInfo, token);
        stream.Flush(true);
    }, ct);

    public static void CopyReplace(string sourcePath, string destinationPath) =>
        Write(destinationPath, tempPath => File.Copy(sourcePath, tempPath, overwrite: true));

    public static bool TryCopyReplace(string sourcePath, string destinationPath)
    {
        try
        {
            CopyReplace(sourcePath, destinationPath);
            return true;
        }
        catch (Exception ex) when (ex is (IOException and not FileNotFoundException) or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string PrepareTempPath(string destinationPath)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        return $"{destinationPath}.{Guid.NewGuid():N}.tmp";
    }


    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}