using System.Globalization;
using System.Security.Cryptography;

namespace Sheath.Core
{
    internal readonly record struct CoreVersion(int Major, int Minor, int Patch, string Raw)
    {
        public bool IsSupported => Major > 1 || (Major == 1 && Minor >= 14);
    }

    internal sealed record CoreMetadata(
        string BinaryPath,
        CoreVersion Version,
        IReadOnlyList<string> Tags,
        string Sha256
    );

    internal sealed class CoreInspector(IProcessRunner processRunner)
    {
        private const string VersionPrefix = "sing-box version";
        private const string TagsPrefix = "Tags:";

        public async Task<CoreMetadata> InspectAsync(
            string binaryPath,
            CancellationToken ct = default
        )
        {
            if (!File.Exists(binaryPath))
            {
                throw new FileNotFoundException("sing-box file does not exist", binaryPath);
            }

            ProcessResult result = await processRunner.RunAsync(binaryPath, ["version"], ct: ct);

            if (result.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(result.StandardError)
                    ? result.StandardOutput.Trim()
                    : result.StandardError.Trim();
                throw new InvalidOperationException(
                    $"Execute 'sing-box version' failed (exit code: {result.ExitCode}): {detail}"
                );
            }

            (var version, var tags) = ParseVersionOutput(result.StandardOutput);
            string sha256 = await ComputeSha256Async(binaryPath, ct);

            return new CoreMetadata(binaryPath, version, tags, sha256);
        }

        internal static (CoreVersion Version, IReadOnlyList<string> Tags) ParseVersionOutput(
            string output
        )
        {
            CoreVersion? version = null;
            string[] tags = [];

            foreach (
                string line in output.Split(
                    ['\r', '\n'],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                )
            )
            {
                if (
                    version is null
                    && line.StartsWith(VersionPrefix, StringComparison.OrdinalIgnoreCase)
                )
                {
                    string rest = line[VersionPrefix.Length..].Trim();
                    int spaceIdx = rest.IndexOf(' ');
                    string rawVersion = spaceIdx >= 0 ? rest[..spaceIdx] : rest;
                    version = ParseSemVer(rawVersion);
                }
                else if (line.StartsWith(TagsPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string rawTags = line[TagsPrefix.Length..];
                    tags = rawTags.Split(
                        ',',
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                    );
                }
            }

            return version is null
                ? throw new FormatException("Cannot parse sing-box version from command output")
                : (version.Value, tags);
        }

        internal static async Task<string> ComputeSha256Async(
            string filePath,
            CancellationToken cancellationToken = default
        )
        {
            await using FileStream stream = File.OpenRead(filePath);
            byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken);
            return Convert.ToHexStringLower(hash);
        }

        private static CoreVersion ParseSemVer(string rawVersion)
        {
            int metaIdx = rawVersion.IndexOfAny(['-', '+']);
            string corePart = metaIdx >= 0 ? rawVersion[..metaIdx] : rawVersion;
            string[] parts = corePart.Split('.');

            if (
                parts.Length < 2
                || !int.TryParse(
                    parts[0],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int major
                )
                || !int.TryParse(
                    parts[1],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int minor
                )
            )
            {
                throw new FormatException(
                    $"Cannot parse sing-box major or minor version: '{rawVersion}'"
                );
            }

            int patch = 0;
            if (
                parts.Length >= 3
                && !int.TryParse(
                    parts[2],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out patch
                )
            )
            {
                throw new FormatException($"Cannot parse sing-box patch version: '{rawVersion}'");
            }

            return new CoreVersion(major, minor, patch, rawVersion);
        }
    }
}
