using System.Text.RegularExpressions;

namespace UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

internal sealed record GitHubAssetSelection(GitHubRelease Release, GitHubReleaseAsset Asset, string Version);

internal static partial class GitHubAssetSelector
{
    private static readonly string[] ExcludedParts =
    [
        "checksum",
        "sha256",
        "sha512",
        "sbom",
        "signature",
        ".sig",
        ".asc",
        ".pdb",
        ".symbols",
        "debug",
        "linux",
        "macos",
        "darwin",
        "osx",
        "android",
        "freebsd",
        "armhf",
        "armv7",
    ];

    private static readonly string[] SeparatedExcludedWords = ["mac", "ios", "source"];

    public static GitHubRelease? SelectRelease(IReadOnlyList<GitHubRelease> releases, bool includePrereleases, string? installedVersion = null)
    {
        if (releases is null)
            return null;
        bool allowPrereleases = includePrereleases || GitHubVersion.IsPreRelease(installedVersion);
        GitHubRelease? best = null;
        foreach (var release in releases)
        {
            if (release is null || release.Draft)
                continue;
            if (release.Prerelease && !allowPrereleases)
                continue;
            if (best is null)
            {
                best = release;
                continue;
            }
            int? comparison = GitHubVersion.Compare(release.TagName, best.TagName);
            if (comparison is > 0)
                best = release;
            else if ((comparison is null or 0) && PublishedLater(release, best))
                best = release;
        }
        return best;
    }

    public static GitHubReleaseAsset? SelectAsset(
        GitHubRelease release,
        string repositoryName,
        string architecture,
        string? assetPattern = null,
        string? installedAssetName = null
    )
    {
        if (release?.Assets is null)
            return null;
        string targetArchitecture = NormalizeArchitecture(architecture ?? "");
        string repository = RepositoryShortName(repositoryName);
        string? pattern = string.IsNullOrWhiteSpace(assetPattern) ? null : assetPattern.Trim();
        string? installedVariant = string.IsNullOrWhiteSpace(installedAssetName) ? null : AssetVariant(installedAssetName);
        GitHubReleaseAsset? best = null;
        int bestScore = int.MinValue;
        foreach (var asset in release.Assets)
        {
            if (asset is null || string.IsNullOrWhiteSpace(asset.Name))
                continue;
            if (!IsSupportedInstallerName(asset.Name))
                continue;
            if (IsExcludedName(asset.Name))
                continue;
            var architectures = ArchitecturesIn(asset.Name);
            bool exactArchitecture = targetArchitecture.Length > 0 && architectures.Contains(targetArchitecture);
            bool genericArchitecture = architectures.Count == 0;
            if (!exactArchitecture && !genericArchitecture)
                continue;
            if (pattern is not null && !MatchesPattern(asset.Name, pattern))
                continue;
            if (installedVariant is not null && !installedVariant.Equals(AssetVariant(asset.Name), StringComparison.OrdinalIgnoreCase))
                continue;

            string lower = asset.Name.ToLowerInvariant();
            int score = 0;
            if (string.Equals(Path.GetExtension(lower), ".msi", StringComparison.Ordinal))
                score += 5;
            if (lower.Contains("setup", StringComparison.Ordinal) || lower.Contains("installer", StringComparison.Ordinal))
                score += 5;
            score += exactArchitecture ? 20 : 5;
            if (repository.Length > 0 && asset.Name.StartsWith(repository, StringComparison.OrdinalIgnoreCase))
                score += 3;

            if (score > bestScore)
            {
                best = asset;
                bestScore = score;
            }
            else if (score == bestScore)
            {
                // Keep the score: only a strictly better candidate can resolve the tie.
                best = null;
            }
        }
        return best;
    }

    public static string? NormalizeSha256(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
            return null;
        string value = digest.Trim();
        const string prefix = "sha256:";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            value = value[prefix.Length..].Trim();
        if (value.Length != 64)
            return null;
        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c))
                return null;
        }
        return value.ToLowerInvariant();
    }

    public static bool IsSupportedInstallerName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        string extension = Path.GetExtension(name);
        return string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".msi", StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesPattern(string name, string pattern)
    {
        if (name is null || pattern is null)
            return false;
        int nameIndex = 0;
        int patternIndex = 0;
        int starIndex = -1;
        int nameMark = 0;
        while (nameIndex < name.Length)
        {
            if (patternIndex < pattern.Length
                && (pattern[patternIndex] == '?'
                    || char.ToUpperInvariant(pattern[patternIndex]) == char.ToUpperInvariant(name[nameIndex])))
            {
                nameIndex++;
                patternIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex;
                nameMark = nameIndex;
                patternIndex++;
            }
            else if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                nameMark++;
                nameIndex = nameMark;
            }
            else
            {
                return false;
            }
        }
        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            patternIndex++;
        return patternIndex == pattern.Length;
    }

    private static bool PublishedLater(GitHubRelease candidate, GitHubRelease current) =>
        (candidate.PublishedAt ?? DateTimeOffset.MinValue) > (current.PublishedAt ?? DateTimeOffset.MinValue);

    // Mask one standalone version, keeping product digits, architecture and installer type intact.
    private static string AssetVariant(string name) => VersionToken().Replace(name, "<version>", 1);

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:[vV][0-9]+|[0-9]+\.[0-9]+)(?:\.[0-9]+)*(?![\p{L}\p{N}])")]
    private static partial Regex VersionToken();

    private static string RepositoryShortName(string? repositoryName)
    {
        if (string.IsNullOrWhiteSpace(repositoryName))
            return "";
        string value = repositoryName.Trim();
        int slash = value.LastIndexOf('/');
        return slash >= 0 ? value[(slash + 1)..] : value;
    }

    private static string NormalizeArchitecture(string architecture) => architecture.Trim().ToLowerInvariant() switch
    {
        "amd64" or "x86_64" or "x86-64" => "x64",
        "aarch64" => "arm64",
        "win32" or "ia32" or "i386" => "x86",
        var other => other,
    };

    private static HashSet<string> ArchitecturesIn(string name)
    {
        string lower = name.ToLowerInvariant();
        string x64Text = lower.Replace("x86_64", "x64", StringComparison.Ordinal).Replace("x86-64", "x64", StringComparison.Ordinal);
        var architectures = new HashSet<string>(StringComparer.Ordinal);
        if (ContainsSeparatedToken(x64Text, "x64") || ContainsSeparatedToken(x64Text, "amd64")
            || ContainsSeparatedToken(x64Text, "win64") || ContainsSeparatedToken(x64Text, "64-bit")
            || ContainsSeparatedToken(x64Text, "64bit"))
            architectures.Add("x64");
        if (ContainsSeparatedToken(lower, "arm64") || ContainsSeparatedToken(lower, "aarch64"))
            architectures.Add("arm64");
        if (ContainsSeparatedToken(x64Text, "x86") || ContainsSeparatedToken(x64Text, "win32")
            || ContainsSeparatedToken(x64Text, "ia32") || ContainsSeparatedToken(x64Text, "i386")
            || ContainsSeparatedToken(x64Text, "32-bit") || ContainsSeparatedToken(x64Text, "32bit"))
            architectures.Add("x86");
        return architectures;
    }

    private static bool IsExcludedName(string name)
    {
        string lower = name.ToLowerInvariant();
        foreach (string part in ExcludedParts)
        {
            if (lower.Contains(part, StringComparison.Ordinal))
                return true;
        }
        foreach (string word in SeparatedExcludedWords)
        {
            if (ContainsSeparatedToken(lower, word))
                return true;
        }
        return false;
    }

    private static bool ContainsSeparatedToken(string text, string token)
    {
        int index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            int end = index + token.Length;
            bool leftBoundary = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            bool rightBoundary = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftBoundary && rightBoundary)
                return true;
            index = end;
        }
        return false;
    }
}
