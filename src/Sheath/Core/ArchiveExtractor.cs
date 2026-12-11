using System.Formats.Tar;
using System.IO.Compression;

namespace Sheath.Core;

internal static class ArchiveExtractor
{
    private const UnixFileMode ExecutableUnixMode =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead
        | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead
        | UnixFileMode.OtherExecute;

    private const UnixFileMode RegularFileUnixMode =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead
        | UnixFileMode.OtherRead;

    public static async Task ExtractAllAsync(
        string archivePath,
        string destinationDirectory,
        CancellationToken ct = default
    )
    {
        var fullDestinationDir = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDestinationDir);

        var destinationPrefix = fullDestinationDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullDestinationDir
            : fullDestinationDir + Path.DirectorySeparatorChar;

        IReadOnlyCollection<string> extractedFiles;
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            extractedFiles = await ExtractFromZipAsync(
                archivePath,
                fullDestinationDir,
                destinationPrefix,
                ct
            );
        }
        else if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            extractedFiles = await ExtractFromTarGzAsync(
                archivePath,
                fullDestinationDir,
                destinationPrefix,
                ct
            );
        }
        else
        {
            throw new NotSupportedException($"Unsupported archive file format: {Path.GetFileName(archivePath)}");
        }

        var mainExecutablePath = Path.Combine(fullDestinationDir, SheathPaths.CoreExecutableName);
        if (!File.Exists(mainExecutablePath))
        {
            throw new FileNotFoundException(
                $"Unable to find {SheathPaths.CoreExecutableName} in archive entries",
                mainExecutablePath
            );
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (var filePath in extractedFiles)
            {
                var mode = string.Equals(filePath, mainExecutablePath, StringComparison.Ordinal)
                    ? ExecutableUnixMode
                    : RegularFileUnixMode;
                File.SetUnixFileMode(filePath, mode);
            }
        }
    }

    private static async Task<IReadOnlyCollection<string>> ExtractFromZipAsync(
        string archivePath,
        string fullDestinationDir,
        string destinationPrefix,
        CancellationToken ct
    )
    {
        await using var fs = File.OpenRead(archivePath);
        await using var archive = new ZipArchive(fs, ZipArchiveMode.Read);

        var tracker = new TopLevelFolderTracker();
        List<(ZipArchiveEntry Entry, string[] Segments)> regularEntries = [];

        foreach (var entry in archive.Entries)
        {
            if (IsNonRegularZipEntry(entry))
            {
                continue;
            }

            string[] segments = ValidateAndSplitRelativePath(entry.FullName);
            tracker.Record(segments);
            regularEntries.Add((entry, segments));
        }

        bool stripTopLevel = tracker.SingleRoot is not null;
        HashSet<string> extractedFiles = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );

        foreach ((var entry, string[] segments) in regularEntries)
        {
            ReadOnlySpan<string> targetSegments = stripTopLevel ? segments.AsSpan(1) : segments;
            var targetPath = ResolveDestinationPath(
                fullDestinationDir,
                destinationPrefix,
                targetSegments,
                entry.FullName
            );
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

            await using Stream entryStream = await entry.OpenAsync(ct);
            await using FileStream outStream = File.Create(targetPath);
            await entryStream.CopyToAsync(outStream, ct);

            extractedFiles.Add(targetPath);
        }

        return extractedFiles;
    }

    private static async Task<IReadOnlyCollection<string>> ExtractFromTarGzAsync(
        string archivePath,
        string fullDestinationDir,
        string destinationPrefix,
        CancellationToken ct
    )
    {
        await using var fs = File.OpenRead(archivePath);
        await using var gzip = new GZipStream(fs, CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);

        var tracker = new TopLevelFolderTracker();
        List<string[]> extractedSegmentLists = [];

        while (await tar.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                continue;
            }

            string[] segments = ValidateAndSplitRelativePath(entry.Name);
            tracker.Record(segments);

            var targetPath = ResolveDestinationPath(
                fullDestinationDir,
                destinationPrefix,
                segments,
                entry.Name
            );
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

            await using var outStream = File.Create(targetPath);
            await using (outStream)
            {
                if (entry.DataStream is not null)
                {
                    await entry.DataStream.CopyToAsync(outStream, ct);
                }
            }

            extractedSegmentLists.Add(segments);
        }

        var singleRoot = tracker.SingleRoot;
        if (singleRoot is not null)
        {
            FlattenSingleTopLevelDirectory(fullDestinationDir, singleRoot);
        }

        HashSet<string> extractedFiles = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (var segments in extractedSegmentLists)
        {
            ReadOnlySpan<string> finalSegments = singleRoot is not null
                ? segments.AsSpan(1)
                : segments;
            extractedFiles.Add(CombineSegments(fullDestinationDir, finalSegments));
        }

        return extractedFiles;
    }

    private static bool IsNonRegularZipEntry(ZipArchiveEntry entry)
    {
        if (string.IsNullOrEmpty(entry.Name)
            || entry.FullName.EndsWith('/')
            || entry.FullName.EndsWith('\\'))
        {
            return true;
        }

        uint unixMode = unchecked((uint)entry.ExternalAttributes) >> 16;
        uint unixFileType = unixMode & 0xF000;
        if (unixFileType != 0)
        {
            return unixFileType != 0x8000;
        }

        return (entry.ExternalAttributes & 0x10) != 0;
    }

    private static string[] ValidateAndSplitRelativePath(string entryName)
    {
        if (entryName.Contains('\0')
            || entryName.StartsWith('\\')
            || (entryName.Length >= 2 && char.IsAsciiLetter(entryName[0]) && entryName[1] == ':')
            || Path.IsPathRooted(entryName))
        {
            throw new InvalidDataException($"Unsafe archive entry path: {entryName}");
        }

        string[] segments = entryName.Split(['/', '\\']);
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new InvalidDataException($"Unsafe archive entry path: {entryName}");
            }
        }

        return segments;
    }

    private static string ResolveDestinationPath(
        string fullDestinationDir,
        string destinationPrefix,
        ReadOnlySpan<string> segments,
        string rawEntryName
    )
    {
        var fullTargetPath = Path.GetFullPath(CombineSegments(fullDestinationDir, segments));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullTargetPath.StartsWith(destinationPrefix, comparison)
            || fullTargetPath.Length <= destinationPrefix.Length)
        {
            throw new InvalidDataException($"Archive entry path escapes destination directory: {rawEntryName}");
        }

        return fullTargetPath;
    }

    private static string CombineSegments(string fullDestinationDir, ReadOnlySpan<string> segments)
    {
        var combined = fullDestinationDir;
        foreach (var segment in segments)
        {
            combined = Path.Combine(combined, segment);
        }

        return combined;
    }

    private static void FlattenSingleTopLevelDirectory(string fullDestinationDir, string topDirName)
    {
        var topDirPath = Path.Combine(fullDestinationDir, topDirName);
        var stagingDirPath = Path.Combine(fullDestinationDir, $".strip-{Guid.NewGuid():N}");
        Directory.Move(topDirPath, stagingDirPath);

        foreach (var entryPath in Directory.EnumerateFileSystemEntries(stagingDirPath))
        {
            var entryName = Path.GetFileName(entryPath);
            var destPath = Path.Combine(fullDestinationDir, entryName);
            if (Directory.Exists(entryPath))
            {
                Directory.Move(entryPath, destPath);
            }
            else
            {
                File.Move(entryPath, destPath, overwrite: true);
            }
        }

        Directory.Delete(stagingDirPath, recursive: false);
    }

    private struct TopLevelFolderTracker
    {
        private string? _root;
        private bool _hasFiles;
        private bool _isMultipleOrFlat;

        public void Record(string[] segments)
        {
            if (_isMultipleOrFlat)
            {
                return;
            }

            if (segments.Length < 2)
            {
                _isMultipleOrFlat = true;
                _root = null;
                return;
            }

            if (!_hasFiles)
            {
                _hasFiles = true;
                _root = segments[0];
                return;
            }

            if (!string.Equals(_root, segments[0], StringComparison.Ordinal))
            {
                _isMultipleOrFlat = true;
                _root = null;
            }
        }

        public readonly string? SingleRoot => _isMultipleOrFlat ? null : _root;
    }
}