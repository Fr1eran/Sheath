using System.Globalization;
using System.Security.Cryptography;

namespace Sheath.Core;

internal readonly record struct CoreVersion(
    int Major,
    int Minor,
    int Patch,
    string? PreRelease,
    string Raw
) : IComparable<CoreVersion>
{
    public bool IsSupported => Major > 1 || (Major == 1 && Minor >= 14);

    public int CompareTo(CoreVersion other)
    {
        int cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
            return cmp;

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0)
            return cmp;

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0)
            return cmp;

        if (PreRelease is null)
            return other.PreRelease is null ? 0 : 1;

        if (other.PreRelease is null)
            return -1;

        return ComparePreRelease(PreRelease.AsSpan(), other.PreRelease.AsSpan());
    }

    internal static CoreVersion Parse(string rawVersion)
    {
        ArgumentNullException.ThrowIfNull(rawVersion);

        var span = rawVersion.AsSpan();
        if (span.Length > 0 && span[0] is 'v' or 'V')
        {
            span = span[1..];
        }

        int buildIdx = span.IndexOf('+');
        if (buildIdx >= 0)
        {
            ReadOnlySpan<char> buildSpan = span[(buildIdx + 1)..];
            if (HasEmptyDotIdentifier(buildSpan))
            {
                throw new FormatException(
                    $"Invalid build metadata in version: '{rawVersion}'"
                );
            }

            span = span[..buildIdx];
        }

        string? preRelease = null;
        int preIdx = span.IndexOf('-');
        if (preIdx >= 0)
        {
            ReadOnlySpan<char> preSpan = span[(preIdx + 1)..];
            if (HasEmptyDotIdentifier(preSpan))
            {
                throw new FormatException(
                    $"Invalid pre-release identifier in version: '{rawVersion}'"
                );
            }

            preRelease = preSpan.ToString();
            span = span[..preIdx];
        }

        Span<int> segments = stackalloc int[3];
        int segmentCount = 0;

        foreach (var segmentRange in span.Split('.'))
        {
            if (segmentCount >= 3)
            {
                throw new FormatException($"Malformed version core segments: '{rawVersion}'");
            }

            if (
                !int.TryParse(
                    span[segmentRange],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out segments[segmentCount]
                )
            )
            {
                throw new FormatException(
                    $"Cannot parse sing-box version segment in: '{rawVersion}'"
                );
            }

            segmentCount++;
        }

        if (segmentCount < 2)
        {
            throw new FormatException($"Malformed version core segments: '{rawVersion}'");
        }

        return new CoreVersion(segments[0], segments[1], segments[2], preRelease, rawVersion);
    }

    private static bool HasEmptyDotIdentifier(ReadOnlySpan<char> value) =>
        value.IsEmpty
        || value[0] == '.'
        || value[^1] == '.'
        || value.Contains("..", StringComparison.Ordinal);

    private static int ComparePreRelease(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        var enumA = a.Split('.');
        var enumB = b.Split('.');

        while (true)
        {
            bool hasA = enumA.MoveNext();
            bool hasB = enumB.MoveNext();

            if (!hasA || !hasB)
            {
                return hasA == hasB ? 0 : (hasA ? 1 : -1);
            }

            ReadOnlySpan<char> idA = a[enumA.Current];
            ReadOnlySpan<char> idB = b[enumB.Current];

            bool aIsNum = ulong.TryParse(
                idA,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out ulong aNum
            );
            bool bIsNum = ulong.TryParse(
                idB,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out ulong bNum
            );

            int cmp = (aIsNum, bIsNum) switch
            {
                (true, true) => aNum.CompareTo(bNum),
                (true, false) => -1,
                (false, true) => 1,
                (false, false) => idA.CompareTo(idB, StringComparison.Ordinal),
            };

            if (cmp != 0)
            {
                return cmp;
            }
        }
    }
}

internal sealed record CoreMetadata(
    string BinaryPath,
    CoreVersion Version,
    IReadOnlyList<string> Tags,
    string Sha256
);

internal sealed class CoreInspector(
    IProcessRunner processRunner,
    TimeSpan? inspectTimeout = null
)
{
    private const string VersionPrefix = "sing-box version";
    private const string TagsPrefix = "Tags:";
    private static readonly TimeSpan DefaultInspectTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _inspectTimeout = inspectTimeout ?? DefaultInspectTimeout;

    public async Task<CoreMetadata> InspectAsync(
        string binaryPath,
        CancellationToken ct = default
    )
    {
        if (!File.Exists(binaryPath))
        {
            throw new FileNotFoundException("sing-box file does not exist", binaryPath);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_inspectTimeout);

        ProcessResult result;
        try
        {
            result = await processRunner.RunAsync(
                binaryPath,
                ["version"],
                ct: timeoutCts.Token
            );
        }
        catch (OperationCanceledException) when (
            !ct.IsCancellationRequested && timeoutCts.IsCancellationRequested
        )
        {
            throw new TimeoutException(
                $"Inspecting '{binaryPath}' timed out after {_inspectTimeout.TotalSeconds:0.###}s."
            );
        }

        if (result.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            throw new InvalidOperationException(
                $"Execute 'sing-box version' failed (exit code: {result.ExitCode}): {detail}"
            );
        }

        var (version, tags) = ParseVersionOutput(result.StandardOutput);
        var sha256 = await ComputeSha256Async(binaryPath, ct);

        return new CoreMetadata(binaryPath, version, tags, sha256);
    }

    internal static (CoreVersion Version, IReadOnlyList<string> Tags) ParseVersionOutput(
        string output
    )
    {
        CoreVersion? version = null;
        string[] tags = [];

        foreach (
            var line in output.Split(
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
                var rest = line[VersionPrefix.Length..].Trim();
                var spaceIdx = rest.IndexOf(' ');
                var rawVersion = spaceIdx >= 0 ? rest[..spaceIdx] : rest;
                version = CoreVersion.Parse(rawVersion);
            }
            else if (line.StartsWith(TagsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var rawTags = line[TagsPrefix.Length..];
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
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }
}