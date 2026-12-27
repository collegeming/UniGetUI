using System.Text.RegularExpressions;

namespace UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

internal static partial class GitHubChecksums
{
    public static GitHubReleaseAsset? FindChecksumAsset(GitHubRelease release, GitHubReleaseAsset target)
    {
        if (release?.Assets is null || target is null)
            return null;
        string targetName = target.Name ?? "";
        string targetLower = targetName.ToLowerInvariant();
        string targetStem = Stem(targetName);
        GitHubReleaseAsset? best = null;
        int bestScore = 0;
        foreach (var asset in release.Assets)
        {
            if (asset is null || string.IsNullOrWhiteSpace(asset.Name))
                continue;
            if (ReferenceEquals(asset, target))
                continue;
            if (target.Id != 0 && asset.Id == target.Id)
                continue;
            if (string.Equals(asset.Name, targetName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (GitHubAssetSelector.IsSupportedInstallerName(asset.Name))
                continue;
            string lower = asset.Name.ToLowerInvariant();
            bool mentionsSha256 = lower.Contains("sha256", StringComparison.Ordinal);
            if (!mentionsSha256 && !lower.Contains("checksum", StringComparison.Ordinal))
                continue;

            int score = mentionsSha256 ? 10 : 0;
            if (targetLower.Length > 0 && lower.Contains(targetLower, StringComparison.Ordinal))
                score += 6;
            else if (targetStem.Length >= 2 && lower.Contains(targetStem, StringComparison.Ordinal))
                score += 4;

            if (best is null || score > bestScore || (score == bestScore && string.CompareOrdinal(asset.Name, best.Name) < 0))
            {
                best = asset;
                bestScore = score;
            }
        }
        return best;
    }

    public static string? ParseExpectedSha256(string checksumText, string assetName)
    {
        if (string.IsNullOrWhiteSpace(checksumText) || string.IsNullOrWhiteSpace(assetName))
            return null;
        string[] lines = checksumText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim().TrimStart('\uFEFF').Trim();
            if (line.Length == 0
                || line.StartsWith('#')
                || line.StartsWith(';')
                || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (TryParseChecksumLine(line, out string? fileName, out string? hash)
                && FileNameMatches(fileName, assetName))
                return hash;
        }
        return null;
    }

    public static string? FindSha256Line(string checksumText, string assetName) =>
        ParseExpectedSha256(checksumText, assetName);

    private static bool TryParseChecksumLine(string line, out string? fileName, out string? hash)
    {
        fileName = null;
        hash = null;
        Match bsd = BsdFormat().Match(line);
        if (bsd.Success)
        {
            fileName = bsd.Groups["file"].Value;
            hash = bsd.Groups["hash"].Value.ToLowerInvariant();
            return true;
        }
        Match sum = SumFormat().Match(line);
        if (sum.Success)
        {
            fileName = sum.Groups["file"].Value;
            hash = sum.Groups["hash"].Value.ToLowerInvariant();
            return true;
        }
        int colon = line.LastIndexOf(':');
        if (colon > 0)
        {
            string left = line[..colon].Trim();
            string right = line[(colon + 1)..].Trim();
            if (left.Length > 0 && IsSha256Hex(right))
            {
                fileName = left;
                hash = right.ToLowerInvariant();
                return true;
            }
        }
        return false;
    }

    private static bool FileNameMatches(string? fileName, string assetName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        string candidate = BaseName(fileName);
        if (candidate.Length == 0)
            return false;
        return string.Equals(candidate, BaseName(assetName), StringComparison.OrdinalIgnoreCase);
    }

    private static string Stem(string fileName)
    {
        string baseName = BaseName(fileName);
        int dot = baseName.LastIndexOf('.');
        return dot > 0 ? baseName[..dot].ToLowerInvariant() : "";
    }

    private static string BaseName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        string cleaned = CleanFileName(value);
        int separator = cleaned.LastIndexOfAny(['/', '\\']);
        string name = separator >= 0 ? cleaned[(separator + 1)..] : cleaned;
        return CleanFileName(name);
    }

    private static string CleanFileName(string value)
    {
        string cleaned = value.Trim();
        while (cleaned.Length >= 2 && cleaned[0] == '"' && cleaned[^1] == '"')
            cleaned = cleaned[1..^1].Trim();
        if (cleaned.StartsWith('*'))
            cleaned = cleaned[1..];
        return cleaned.Trim();
    }

    private static bool IsSha256Hex(string value)
    {
        if (value.Length != 64)
            return false;
        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c))
                return false;
        }
        return true;
    }

    [GeneratedRegex(@"^SHA256\s*\(\s*(?<file>.+?)\s*\)\s*=\s*(?<hash>[0-9a-fA-F]{64})$", RegexOptions.IgnoreCase)]
    private static partial Regex BsdFormat();

    [GeneratedRegex(@"^(?<hash>[0-9a-fA-F]{64})\s+\*?(?<file>.+)$")]
    private static partial Regex SumFormat();
}
