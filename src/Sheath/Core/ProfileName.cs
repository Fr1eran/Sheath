using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Sheath.Core;

internal static class ProfileName
{
    internal const int MaxLength = 64;
    internal const string DefaultExtension = ".json";
    internal const string JsoncExtension = ".jsonc";

    private static readonly SearchValues<char> AllowedCharacters = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-"
    );

    private static readonly SearchValues<string> ReservedNames = SearchValues.Create(
        [
            "profiles",
            "con",
            "prn",
            "aux",
            "nul",
            "com1",
            "com2",
            "com3",
            "com4",
            "com5",
            "com6",
            "com7",
            "com8",
            "com9",
            "lpt1",
            "lpt2",
            "lpt3",
            "lpt4",
            "lpt5",
            "lpt6",
            "lpt7",
            "lpt8",
            "lpt9",
        ],
        StringComparison.OrdinalIgnoreCase
    );

    public static bool TryValidate(
        [NotNullWhen(true)] string? name,
        [NotNullWhen(false)] out string? error
    )
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Profile name cannot be empty.";
            return false;
        }

        if (name.Length > MaxLength)
        {
            error = $"Profile name cannot exceed {MaxLength} characters.";
            return false;
        }

        if (name[0] is '.' or '-')
        {
            error = "Profile name cannot start with '.' or '-'.";
            return false;
        }

        if (name[^1] == '.')
        {
            error = "Profile name cannot end with '.'.";
            return false;
        }

        if (name.AsSpan().ContainsAnyExcept(AllowedCharacters))
        {
            error = "Profile name can only contain letters, digits, '.', '_', and '-'.";
            return false;
        }

        if (ReservedNames.Contains(name))
        {
            error = $"Profile name '{name}' is reserved.";
            return false;
        }

        error = null;
        return true;
    }

    public static string Validate(string name) =>
        TryValidate(name, out string? error)
            ? name
            : throw new ArgumentException(error, nameof(name));

    public static string NormalizeExtension(string? pathOrExtension)
    {
        var ext = string.IsNullOrEmpty(pathOrExtension)
            ? string.Empty
            : Path.GetExtension(pathOrExtension);

        if (string.IsNullOrEmpty(ext))
        {
            return DefaultExtension;
        }

        if (ext.Equals(DefaultExtension, StringComparison.OrdinalIgnoreCase))
        {
            return DefaultExtension;
        }

        if (ext.Equals(JsoncExtension, StringComparison.OrdinalIgnoreCase))
        {
            return JsoncExtension;
        }

        throw new ArgumentException(
            $"Unsupported config file extension '{ext}'. Expected '{DefaultExtension}' or '{JsoncExtension}'.",
            nameof(pathOrExtension)
        );
    }

    public static string? DeriveFromLocalPath(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return SanitizeCandidate(Path.GetFileNameWithoutExtension(filePath));
    }

    public static string? DeriveFromUrl(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        string trimmedPath = uri.AbsolutePath.TrimEnd('/');
        int slashIdx = trimmedPath.LastIndexOf('/');
        string lastSegment = slashIdx >= 0 ? trimmedPath[(slashIdx + 1)..] : trimmedPath;

        if (!string.IsNullOrEmpty(lastSegment))
        {
            string decoded = Uri.UnescapeDataString(lastSegment);
            string stem = Path.GetFileNameWithoutExtension(decoded);
            if (SanitizeCandidate(stem) is { } derivedFromPath)
            {
                return derivedFromPath;
            }
        }

        return SanitizeCandidate(uri.Host);
    }

    internal static string? SanitizeCandidate(string? rawCandidate)
    {
        if (string.IsNullOrWhiteSpace(rawCandidate))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(rawCandidate.Length, MaxLength));
        bool lastWasDash = false;

        foreach (char ch in rawCandidate)
        {
            if (AllowedCharacters.Contains(ch))
            {
                if (builder.Length == 0 && ch is '.' or '-')
                {
                    continue;
                }

                builder.Append(ch);
                lastWasDash = ch == '-';
            }
            else if (builder.Length > 0 && !lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        var candidate = builder.ToString().TrimEnd('-', '.');
        if (candidate.Length > MaxLength)
        {
            candidate = candidate[..MaxLength].TrimEnd('-', '.');
        }

        return TryValidate(candidate, out _) ? candidate : null;
    }
}