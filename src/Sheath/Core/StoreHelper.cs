using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Sheath.Cli;

namespace Sheath.Core;

internal static class StoreHelper
{
    internal static FileStream OpenReadAsync(string path) =>
        new(
            path,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            }
        );

    internal static FileStream OpenCreateAsync(string path) =>
        new(
            path,
            new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            }
        );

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

    private static void Write(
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
            await stream.FlushAsync(token);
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

    internal static string MirrorConfig(
        string sourcePath,
        string targetDir,
        bool isConfigDirectory,
        UnixFileMode? fileMode = null,
        UnixFileMode? dirMode = null
    )
    {
        string fullSource = Path.GetFullPath(sourcePath);
        string fullTargetDir = Path.GetFullPath(targetDir);

        if (!isConfigDirectory && !File.Exists(fullSource))
        {
            throw new CliCommandException(
                ExitCodes.GeneralError,
                $"Configuration file not found: {sourcePath}"
            );
        }

        if (isConfigDirectory && !Directory.Exists(fullSource))
        {
            throw new CliCommandException(
                ExitCodes.GeneralError,
                $"Configuration directory not found: {sourcePath}"
            );
        }

        // Stage into a sibling temp directory first so re-installing from an existing
        // mirrored path under targetDir never deletes the source before copying.
        string stagingDir = $"{fullTargetDir}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (Path.GetDirectoryName(fullTargetDir) is { } parentDir && !Directory.Exists(parentDir))
            {
                EnsureDirectory(parentDir, dirMode);
            }

            EnsureDirectory(stagingDir, dirMode);

            string? targetFileName = null;
            if (!isConfigDirectory)
            {
                targetFileName = Path.GetFileName(fullSource);
                string stagedFile = Path.Combine(stagingDir, targetFileName);
                File.Copy(fullSource, stagedFile, overwrite: true);
                ApplyUnixFileMode(stagedFile, fileMode);
            }
            else
            {
                CopyDirectoryMirror(fullSource, stagingDir, fileMode, dirMode);
            }

            if (Directory.Exists(fullTargetDir))
            {
                Directory.Delete(fullTargetDir, recursive: true);
            }

            Directory.Move(stagingDir, fullTargetDir);
            ApplyUnixFileMode(fullTargetDir, dirMode);

            return targetFileName is not null
                ? Path.Combine(fullTargetDir, targetFileName)
                : fullTargetDir;
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            throw;
        }
    }

    private static void CopyDirectoryMirror(
        string sourceDir,
        string destDir,
        UnixFileMode? fileMode,
        UnixFileMode? dirMode
    )
    {
        EnsureDirectory(destDir, dirMode);

        foreach (string sourceFile in Directory.GetFiles(sourceDir))
        {
            string destFile = Path.Combine(destDir, Path.GetFileName(sourceFile));
            File.Copy(sourceFile, destFile, overwrite: true);
            ApplyUnixFileMode(destFile, fileMode);
        }

        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            string destSubDir = Path.Combine(destDir, Path.GetFileName(subDir));
            CopyDirectoryMirror(subDir, destSubDir, fileMode, dirMode);
        }
    }

    internal static string FormatSeconds(TimeSpan duration) =>
        duration.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture);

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