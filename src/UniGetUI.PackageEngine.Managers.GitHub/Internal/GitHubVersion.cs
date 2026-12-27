namespace UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

internal static class GitHubVersion
{
    public static string Normalize(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return string.Empty;
        }

        string trimmed = tag.Trim();
        if (
            trimmed.Length >= 2
            && (trimmed[0] == 'v' || trimmed[0] == 'V')
            && char.IsAsciiDigit(trimmed[1])
        )
        {
            return trimmed[1..];
        }

        return trimmed;
    }

    public static int? Compare(string? a, string? b)
    {
        ParsedVersion? left = Parse(a);
        ParsedVersion? right = Parse(b);
        if (left is null || right is null)
        {
            return null;
        }

        int core = CompareCore(left.Core, right.Core);
        if (core != 0)
        {
            return core;
        }

        return ComparePrerelease(left.Prerelease, right.Prerelease);
    }

    public static bool IsPreRelease(string? tag)
    {
        ParsedVersion? parsed = Parse(tag);
        return parsed is { Prerelease: not null };
    }

    private static ParsedVersion? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string text = Normalize(value);
        int plus = text.IndexOf('+');
        if (plus >= 0)
        {
            text = text[..plus];
        }

        string[]? prerelease = null;
        int dash = text.IndexOf('-');
        if (dash >= 0)
        {
            string pre = text[(dash + 1)..];
            if (pre.Length == 0)
            {
                return null;
            }

            string[] identifiers = pre.Split('.');
            foreach (string identifier in identifiers)
            {
                if (identifier.Length == 0)
                {
                    return null;
                }
            }

            prerelease = identifiers;
            text = text[..dash];
        }

        string[] parts = text.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        string[] core = new string[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!IsAsciiDigits(parts[i]))
            {
                return null;
            }

            core[i] = TrimLeadingZeros(parts[i]);
        }

        return new ParsedVersion(core, prerelease);
    }

    private static bool IsAsciiDigits(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string TrimLeadingZeros(string value)
    {
        int index = 0;
        while (index < value.Length - 1 && value[index] == '0')
        {
            index++;
        }

        return value[index..];
    }

    private static int CompareCore(string[] left, string[] right)
    {
        int length = Math.Max(left.Length, right.Length);
        for (int i = 0; i < length; i++)
        {
            string a = i < left.Length ? left[i] : "0";
            string b = i < right.Length ? right[i] : "0";
            int comparison = CompareNumeric(a, b);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return 0;
    }

    private static int ComparePrerelease(string[]? left, string[]? right)
    {
        if (left is null && right is null)
        {
            return 0;
        }

        if (left is null)
        {
            return 1;
        }

        if (right is null)
        {
            return -1;
        }

        int length = Math.Min(left.Length, right.Length);
        for (int i = 0; i < length; i++)
        {
            int comparison = CompareIdentifier(left[i], right[i]);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        if (left.Length == right.Length)
        {
            return 0;
        }

        return left.Length < right.Length ? -1 : 1;
    }

    private static int CompareIdentifier(string left, string right)
    {
        bool leftNumeric = IsAsciiDigits(left);
        bool rightNumeric = IsAsciiDigits(right);

        if (leftNumeric && rightNumeric)
        {
            return CompareNumeric(TrimLeadingZeros(left), TrimLeadingZeros(right));
        }

        if (leftNumeric)
        {
            return -1;
        }

        if (rightNumeric)
        {
            return 1;
        }

        return string.CompareOrdinal(left, right);
    }

    private static int CompareNumeric(string left, string right)
    {
        if (left.Length != right.Length)
        {
            return left.Length < right.Length ? -1 : 1;
        }

        return string.CompareOrdinal(left, right);
    }

    private sealed class ParsedVersion
    {
        public ParsedVersion(string[] core, string[]? prerelease)
        {
            Core = core;
            Prerelease = prerelease;
        }

        public string[] Core { get; }

        public string[]? Prerelease { get; }
    }
}
