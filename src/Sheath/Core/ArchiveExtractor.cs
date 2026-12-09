using System.Formats.Tar;
using System.IO.Compression;

namespace Sheath.Core;

internal static class ArchiveExtractor
{
    public static Task ExtractSingleBinaryAsync(
        string archivePath,
        string destinationBinaryPath,
        CancellationToken ct = default
    ) => StoreHelper.WriteAsync(
        destinationBinaryPath,
        async (tempOut, token) =>
        {
            if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                await ExtractFromZipAsync(archivePath, tempOut, token);
            }
            else if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            {
                await ExtractFromTarGzAsync(archivePath, tempOut, token);
            }
            else
            {
                throw new NotSupportedException($"Unsupported archive file format: {Path.GetFileName(archivePath)}");
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    tempOut,
                    UnixFileMode.UserRead
                    | UnixFileMode.UserWrite
                    | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead
                    | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead
                    | UnixFileMode.OtherExecute);
            }
        },
        ct);

    private static async Task ExtractFromZipAsync(string archivePath, string destPath, CancellationToken ct)
    {
        await using FileStream fs = File.OpenRead(archivePath);
        await using var archive = new ZipArchive(fs, ZipArchiveMode.Read);

        var entry = archive.Entries.FirstOrDefault(e => !string.IsNullOrEmpty(e.Name)
                                                        && e.Name.Equals(SheathPaths.CoreExecutableName,
                                                            StringComparison.OrdinalIgnoreCase)
        );

        if (entry is null)
        {
            throw new FileNotFoundException($"Unable to find {SheathPaths.CoreExecutableName} in archive entries");
        }

        await using var entryStream = await entry.OpenAsync(ct);
        await using var outStream = File.Create(destPath);
        await entryStream.CopyToAsync(outStream, ct);
    }

    private static async Task ExtractFromTarGzAsync(string archivePath, string destPath, CancellationToken ct)
    {
        await using var fs = File.OpenRead(archivePath);
        await using var gzip = new GZipStream(fs, CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);

        while (await tar.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                continue;
            }

            var fileName = Path.GetFileName(entry.Name);
            if (!fileName.Equals(SheathPaths.CoreExecutableName, StringComparison.Ordinal))
            {
                continue;
            }

            await entry.ExtractToFileAsync(destPath, overwrite: true, ct);
            return;
        }

        throw new FileNotFoundException($"Unable to find {SheathPaths.CoreExecutableName} in archive entries");
    }
}