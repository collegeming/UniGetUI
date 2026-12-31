using System.Text.RegularExpressions;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.GitHubManager;

/// <summary>A local, ARP-only program that can be mapped to a GitHub Releases repository.</summary>
public sealed record GitHubAdoptionCandidate(
    ArpInstalledEntry Entry,
    string DisplayName,
    string DisplayVersion,
    string? Publisher,
    bool PerMachine,
    string? InstallLocation,
    bool IsMsi);

/// <summary>A repository suggestion returned by the automatic matcher, before the user confirms it.</summary>
public sealed record GitHubAdoptionSuggestion(
    string? FullName,
    string TagName,
    string AssetName,
    bool RateLimited,
    string? Error);

/// <summary>The outcome of taking over one local program.</summary>
public sealed record GitHubAdoptionResult(bool Success, string Message);

/// <summary>An existing GitHub Releases mapping that can be viewed, changed or removed in settings.</summary>
public sealed record GitHubManagedMapping(
    string PackageId,
    string? DisplayName,
    string? DisplayVersion,
    string? Tag,
    string? AssetName,
    DateTimeOffset InstalledAt);

/// <summary>
/// Lets a user map programs that were installed by hand from GitHub Releases to a GitHub repository.
/// The user confirms every mapping; no receipt is written until AdoptAsync is called.
/// </summary>
public static class GitHubAdoption
{
    private static readonly Regex TrailingParenthetical = new(@"\s*[（(][^）)]*[）)]\s*$", RegexOptions.Compiled);
    private static readonly Regex TrailingVersion = new(@"\s+v?\d+(?:\.\d+)+\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    internal static Func<ArpInstalledEntry, IReadOnlyList<string>> UrlHintSource { get; set; } = ReadRegistryUrlHints;

    public static IReadOnlyList<GitHubAdoptionCandidate> Scan(IEnumerable<IPackage> installedPackages) =>
        Scan(installedPackages, ArpEntries.Read(), GitHubReceipts.Load());

    public static IReadOnlyList<GitHubManagedMapping> ListMappings()
    {
        try
        {
            return GitHubReceipts.Load()
                .Select(receipt => new GitHubManagedMapping(
                    receipt.PackageId,
                    receipt.DisplayName,
                    receipt.DisplayVersion,
                    receipt.Tag,
                    receipt.AssetName,
                    receipt.InstalledAt))
                .OrderBy(mapping => mapping.DisplayName ?? mapping.PackageId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(mapping => mapping.PackageId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not list GitHub Releases mappings: {ex.Message}");
            return [];
        }
    }

    /// <summary>Removes only the GitHub mapping; the installed program itself is left untouched.</summary>
    public static GitHubAdoptionResult RemoveMapping(string packageId)
    {
        try
        {
            var receipts = GitHubReceipts.Load();
            GitHubReceipt receipt = receipts.FirstOrDefault(item =>
                string.Equals(item.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Mapping not found.");
            GitHubReceipts.Remove(packageId);
            return new(true, CoreTools.Translate(
                "Removed the GitHub mapping for {0}. The program stays installed and will appear as a Local PC candidate again.",
                receipt.DisplayName ?? packageId));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not remove GitHub mapping {packageId}: {ex.Message}");
            return new(false, ex.Message);
        }
    }

    /// <summary>
    /// Replaces an existing mapping with a newly validated repository/asset choice. The old receipt
    /// is restored when the new choice cannot be validated, so a typo does not drop the mapping.
    /// </summary>
    public static async Task<GitHubAdoptionResult> ChangeMappingAsync(
        string oldPackageId,
        string repository,
        string? assetPattern = null,
        CancellationToken cancellationToken = default)
    {
        GitHubReceipt? old;
        try
        {
            old = GitHubReceipts.Load().FirstOrDefault(receipt =>
                string.Equals(receipt.PackageId, oldPackageId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
        if (old is null)
            return new(false, CoreTools.Translate("The GitHub mapping no longer exists. Refresh the list."));

        ArpEntry? arpEntry = ArpEntries.Read().FirstOrDefault(entry =>
            entry.Location is { } location
            && !string.IsNullOrWhiteSpace(old.ArpKey)
            && string.Equals(location.Key, old.ArpKey, StringComparison.OrdinalIgnoreCase)
            && entry.PerMachine == old.ArpPerMachine);
        if (arpEntry?.Location is null)
            return new(false, CoreTools.Translate("This program is no longer listed in Apps and Features. Rescan and try again."));

        var candidate = new GitHubAdoptionCandidate(
            arpEntry.Location,
            arpEntry.DisplayName ?? old.DisplayName ?? old.PackageId,
            (arpEntry.DisplayVersion ?? old.DisplayVersion ?? string.Empty).Trim(),
            arpEntry.Publisher ?? old.Publisher,
            arpEntry.PerMachine,
            arpEntry.InstallLocation ?? old.ActualInstallLocation,
            arpEntry.WindowsInstaller);

        GitHubReceipts.Remove(oldPackageId);
        GitHubAdoptionResult result = await AdoptAsync(candidate, repository, assetPattern, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            try
            {
                GitHubReceipts.Record(old);
            }
            catch (Exception restoreError)
            {
                Logger.Warn($"Could not restore GitHub mapping {oldPackageId} after a failed change: {restoreError.Message}");
            }
        }
        return result;
    }

    internal static IReadOnlyList<GitHubAdoptionCandidate> Scan(
        IEnumerable<IPackage> installedPackages,
        IReadOnlyList<ArpEntry> arpEntries,
        IReadOnlyList<GitHubReceipt> receipts)
    {
        var packages = installedPackages as IReadOnlyList<IPackage> ?? installedPackages.ToArray();
        var localLocations = packages
            .Where(package => package.Source.IsLocalPcSource && package.InstalledEntry is ArpInstalledEntry)
            .Select(package => (ArpInstalledEntry)package.InstalledEntry!)
            .ToArray();
        if (localLocations.Length == 0)
            return [];

        var localKeys = localLocations.Select(Key).ToHashSet();
        // A program already managed by WinGet, Chocolatey, Scoop, Pip, ... is not a Local PC-only program.
        var otherPackages = packages
            .Where(package => package.Manager.Id != GitHub.ManagerId && !package.Source.IsLocalPcSource)
            .ToArray();
        var otherArpKeys = otherPackages
            .Where(package => package.InstalledEntry is ArpInstalledEntry)
            .Select(package => Key((ArpInstalledEntry)package.InstalledEntry!))
            .ToHashSet();
        var otherNames = otherPackages
            .Select(package => NormalizeName(package.Name))
            .Where(name => name.Length > 0)
            .ToHashSet();
        var claimedKeys = receipts
            .Where(receipt => !string.IsNullOrWhiteSpace(receipt.ArpKey))
            .Select(receipt => (receipt.ArpKey!.ToUpperInvariant(), receipt.ArpPerMachine))
            .ToHashSet();

        var seen = new HashSet<(ArpHive, ArpView, string)>();
        var result = new List<GitHubAdoptionCandidate>();
        foreach (var arpEntry in arpEntries)
        {
            if (arpEntry.Location is not { } location || arpEntry.Hidden)
                continue;
            var key = Key(location);
            if (!localKeys.Contains(key) || !seen.Add(key) || otherArpKeys.Contains(key))
                continue;
            if (string.IsNullOrWhiteSpace(arpEntry.DisplayName))
                continue;
            if (claimedKeys.Contains((arpEntry.Key.ToUpperInvariant(), arpEntry.PerMachine)))
                continue;
            if (otherNames.Contains(NormalizeName(arpEntry.DisplayName)))
                continue;

            result.Add(new GitHubAdoptionCandidate(
                location,
                arpEntry.DisplayName.Trim(),
                (arpEntry.DisplayVersion ?? string.Empty).Trim(),
                arpEntry.Publisher?.Trim(),
                arpEntry.PerMachine,
                arpEntry.InstallLocation,
                arpEntry.WindowsInstaller));
        }

        return result
            .OrderBy(candidate => candidate.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Entry.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Searches GitHub repositories and returns the best candidate with a Windows installer in its latest release.</summary>
    public static async Task<GitHubAdoptionSuggestion> SuggestAsync(
        GitHubAdoptionCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        string searchName = SearchName(candidate.DisplayName);
        if (searchName.Length < 2)
            return new(null, "", "", false, null);

        try
        {
            using GitHubApiClient api = GitHub.CreateApiClient();
            var (ownerHints, repositoryHints) = ExtractUrlHints(UrlHintSource(candidate.Entry));
            var queries = new List<string>();
            string phrase = searchName.Replace("\"", "").Trim();
            foreach (string owner in ownerHints.Take(2))
                queries.Add($"{phrase} in:name user:{owner}");
            queries.Add($"{phrase} in:name");
            string compact = NormalizeName(searchName);
            if (compact.Length >= 2 && !compact.Equals(phrase.Replace(" ", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
                queries.Add($"{compact} in:name");
            foreach (string owner in ownerHints.Take(2))
                queries.Add($"user:{owner}");

            var repositories = new Dictionary<string, GitHubRepository>(StringComparer.OrdinalIgnoreCase);
            foreach (string query in queries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<GitHubRepository> found;
                try
                {
                    found = await api.SearchRepositoriesAsync(query, 50, cancellationToken).ConfigureAwait(false);
                }
                catch (GitHubApiException ex) when (ex.StatusCode == 422)
                {
                    continue;
                }
                foreach (GitHubRepository repository in found)
                {
                    if (!string.IsNullOrWhiteSpace(repository.FullName))
                        repositories.TryAdd(repository.FullName, repository);
                }
                if (repositories.Values.Any(repository => Score(candidate, repository, ownerHints) >= 100))
                    break;
            }
            foreach (string repositoryHint in repositoryHints)
            {
                if (repositories.ContainsKey(repositoryHint)
                    || !GitHub.TryParseRepositoryId(repositoryHint, out string fullName))
                    continue;
                repositories.TryAdd(fullName, new GitHubRepository
                {
                    FullName = fullName,
                    Name = GitHub.RepositoryNameFrom(fullName),
                    Owner = new GitHubOwner { Login = fullName[..fullName.IndexOf('/')] },
                });
            }

            var ranked = repositories.Values
                .Select(repository => (Repository: repository, Score: PreliminaryScore(candidate, repository, ownerHints)))
                .Where(match => match.Score > 0 && !string.IsNullOrWhiteSpace(match.Repository.FullName))
                .OrderByDescending(match => match.Score)
                .ThenBy(match => match.Repository.FullName.Length)
                .Take(8)
                .ToArray();

            GitHubAdoptionSuggestion? best = null;
            int bestRank = int.MinValue;
            string installedVersion = GitHubVersion.Normalize(candidate.DisplayVersion);
            foreach (var (repository, baseScore) in ranked)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fullName = repository.FullName;
                if (!GitHub.TryParseRepositoryId(fullName, out _))
                    continue;
                IReadOnlyList<GitHubRelease> releases;
                try
                {
                    releases = await api.GetReleasesAsync(fullName, 20, cancellationToken).ConfigureAwait(false);
                }
                catch (GitHubApiException ex) when (ex.StatusCode == 404)
                {
                    continue;
                }
                if (releases.Count == 0)
                    continue;

                // A repository with a release matching the installed version is much stronger evidence
                // than a repository with the same name only.
                GitHubRelease? exactRelease = installedVersion.Length > 0
                    ? GitHub.SelectableReleases(releases, includePreReleases: true, installedVersion)
                        .FirstOrDefault()
                    : null;
                GitHubRelease? release = GitHubAssetSelector.SelectRelease(
                    GitHub.SelectableReleases(releases, includePreReleases: GitHub.IncludePreReleases).ToArray(),
                    GitHub.IncludePreReleases,
                    installedVersion);
                release = exactRelease ?? release;
                if (release is null)
                    continue;
                string repositoryName = string.IsNullOrWhiteSpace(repository.Name)
                    ? GitHub.RepositoryNameFrom(fullName)
                    : repository.Name;
                GitHubReleaseAsset? asset = SelectAssetForAdoption(
                    release,
                    repositoryName,
                    candidate,
                    DefaultPattern(candidate));
                if (asset is null)
                    continue;
                int rank = baseScore + (exactRelease is not null ? 40 : 0);
                if (best is null || rank > bestRank)
                {
                    best = new(fullName, release.TagName, asset.Name, false, null);
                    bestRank = rank;
                }
                if (exactRelease is not null && rank >= 140)
                    break;
            }
            return best ?? new(null, "", "", false, null);
        }
        catch (GitHubApiException ex) when (ex.IsRateLimited)
        {
            return new(null, "", "", true, CoreTools.Translate("GitHub API rate limit reached. Sign in to GitHub or try again later."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warn($"Could not match local program {candidate.DisplayName} to GitHub Releases: {ex.Message}");
            return new(null, "", "", false, ex.Message);
        }
    }

    /// <summary>
    /// Creates the GitHub receipt for a confirmed mapping. The repository and the Windows installer
    /// asset are re-read from GitHub, so the user may replace the automatic suggestion before confirming.
    /// </summary>
    public static async Task<GitHubAdoptionResult> AdoptAsync(
        GitHubAdoptionCandidate candidate,
        string repository,
        string? assetPattern = null,
        CancellationToken cancellationToken = default)
    {
        if (!GitHub.TryParseRepositoryId(repository, out string parsedFullName))
            return new(false, CoreTools.Translate("Enter a GitHub repository as owner/repo."));

        ArpEntry? arpEntry = ArpEntries.Read().FirstOrDefault(entry =>
            entry.Location is { } location && SameLocation(location, candidate.Entry));
        if (arpEntry is null)
            return new(false, CoreTools.Translate("This program is no longer listed in Apps and Features. Rescan and try again."));
        string installedVersion = GitHubVersion.Normalize(arpEntry.DisplayVersion);
        if (installedVersion.Length == 0)
            return new(false, CoreTools.Translate(
                "This program has no installed version in Apps and Features, so updates cannot be compared. Reinstall it with a version recorded there, or update it manually."));

        try
        {
            var receipts = GitHubReceipts.Load();
            if (receipts.FirstOrDefault(receipt =>
                    !string.IsNullOrWhiteSpace(receipt.ArpKey)
                    && receipt.ArpPerMachine == arpEntry.PerMachine
                    && string.Equals(receipt.ArpKey, arpEntry.Key, StringComparison.OrdinalIgnoreCase)) is { } claimed)
                return new(false, CoreTools.Translate("This program is already mapped to GitHub repository {0}.", claimed.PackageId));

            using GitHubApiClient api = GitHub.CreateApiClient();
            GitHubRepository repo = await api.GetRepositoryAsync(parsedFullName, cancellationToken).ConfigureAwait(false);
            string fullName = string.IsNullOrWhiteSpace(repo.FullName) ? parsedFullName : repo.FullName;
            if (receipts.FirstOrDefault(receipt =>
                    string.Equals(receipt.PackageId, fullName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(receipt.CanonicalFullName, fullName, StringComparison.OrdinalIgnoreCase)) is { } existingRepo)
                return new(false, CoreTools.Translate(
                    "GitHub repository {0} is already mapped to {1}. Remove that mapping first.",
                    fullName,
                    existingRepo.DisplayName ?? existingRepo.PackageId));

            IReadOnlyList<GitHubRelease> releases = await api.GetReleasesAsync(fullName, 50, cancellationToken)
                .ConfigureAwait(false);
            GitHubRelease? release = null;
            if (installedVersion.Length > 0)
            {
                release = GitHub.SelectableReleases(releases, includePreReleases: true, installedVersion)
                    .FirstOrDefault();
            }
            release ??= GitHubAssetSelector.SelectRelease(
                GitHub.SelectableReleases(releases, includePreReleases: GitHub.IncludePreReleases).ToArray(),
                GitHub.IncludePreReleases,
                installedVersion);
            if (release is null)
                return new(false, CoreTools.Translate("GitHub repository {0} has no matching release.", fullName));

            string pattern = string.IsNullOrWhiteSpace(assetPattern) ? DefaultPattern(candidate) : assetPattern.Trim();
            string repositoryName = string.IsNullOrWhiteSpace(repo.Name)
                ? GitHub.RepositoryNameFrom(fullName)
                : repo.Name;
            GitHubReleaseAsset? asset = SelectAssetForAdoption(release, repositoryName, candidate, pattern);
            if (asset is null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
                return new(false, CoreTools.Translate(
                    "Release {0} of {1} has no matching Windows installer for {2}.",
                    release.TagName,
                    fullName,
                    pattern));
            if (!Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out Uri? assetUri)
                || !GitHubDownloader.IsAllowedDownloadHost(assetUri))
                return new(false, CoreTools.Translate("The installer URL of {0} is not a trusted GitHub download address.", asset.Name));

            var receipt = new GitHubReceipt
            {
                PackageId = fullName,
                CanonicalFullName = fullName,
                ReleaseId = release.Id,
                Tag = release.TagName,
                NormalizedVersion = installedVersion,
                AssetId = asset.Id,
                AssetName = asset.Name,
                AssetSize = asset.Size,
                Sha256 = GitHubAssetSelector.NormalizeSha256(asset.Digest),
                InstallerKind = arpEntry.WindowsInstaller ? "msi" : null,
                ArpKey = arpEntry.Key,
                ArpPerMachine = arpEntry.PerMachine,
                ProductCode = arpEntry.WindowsInstaller ? InstallerDetails.Guid(arpEntry.Key) : null,
                UpgradeCode = null,
                Publisher = InstallerDetails.Clean(arpEntry.Publisher),
                Scope = GitHubInstaller.ScopeOf(arpEntry),
                RequestedInstallLocation = null,
                ActualInstallLocation = IPackage.NormalizeInstallLocation(arpEntry.InstallLocation),
                PublishedAt = release.PublishedAt,
                InstalledAt = DateTimeOffset.UtcNow,
                DisplayName = arpEntry.DisplayName ?? candidate.DisplayName,
                DisplayVersion = arpEntry.DisplayVersion,
            };
            GitHubReceipts.Record(receipt);
            return new(true, CoreTools.Translate(
                "Mapped {0} to {1} ({2}). Future updates are checked by the GitHub Releases manager.",
                candidate.DisplayName,
                fullName,
                release.TagName));
        }
        catch (GitHubApiException ex) when (ex.IsRateLimited)
        {
            return new(false, CoreTools.Translate("GitHub API rate limit reached. Sign in to GitHub or try again later."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warn($"Could not adopt local program {candidate.DisplayName}: {ex.Message}");
            return new(false, ex.Message);
        }
    }

    private static string DefaultPattern(GitHubAdoptionCandidate candidate) =>
        candidate.IsMsi ? "*.msi" : "*.exe";

    private static GitHubReleaseAsset? SelectAssetForAdoption(
        GitHubRelease release,
        string repositoryName,
        GitHubAdoptionCandidate candidate,
        string pattern)
    {
        GitHubReleaseAsset? selected = GitHubAssetSelector.SelectAsset(
            release,
            repositoryName,
            GitHub.Architecture,
            pattern,
            null);
        if (selected is not null)
            return selected;

        // Several installers can tie (for example a current setup and a legacy win81 setup).
        // Retry each matching asset with a unique pattern and prefer current setup installers.
        var candidates = release.Assets
            .Where(asset => !string.IsNullOrWhiteSpace(asset.Name)
                && GitHubAssetSelector.IsSupportedInstallerName(asset.Name)
                && GitHubAssetSelector.MatchesPattern(asset.Name, pattern))
            .OrderBy(asset => LegacyRank(asset.Name))
            .ThenBy(asset => asset.Name.Length)
            .ThenBy(asset => asset.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (GitHubReleaseAsset candidateAsset in candidates)
        {
            GitHubReleaseAsset? match = GitHubAssetSelector.SelectAsset(
                release,
                repositoryName,
                GitHub.Architecture,
                candidateAsset.Name,
                null);
            if (match is not null)
                return match;
        }
        return null;
    }

    private static int LegacyRank(string name)
    {
        string lower = name.ToLowerInvariant();
        bool legacy = lower.Contains("win81", StringComparison.Ordinal)
            || lower.Contains("win8", StringComparison.Ordinal)
            || lower.Contains("win7", StringComparison.Ordinal)
            || lower.Contains("winxp", StringComparison.Ordinal)
            || lower.Contains("vista", StringComparison.Ordinal)
            || lower.Contains("legacy", StringComparison.Ordinal);
        if (legacy)
            return 2;
        return lower.Contains("setup", StringComparison.Ordinal) || lower.Contains("installer", StringComparison.Ordinal)
            ? 0
            : 1;
    }

    private static int PreliminaryScore(
        GitHubAdoptionCandidate candidate,
        GitHubRepository repository,
        IReadOnlyCollection<string>? ownerHints = null)
    {
        int score = Score(candidate, repository, ownerHints);
        if (score == 0)
            return 0;
        string description = (repository.Description ?? string.Empty).ToLowerInvariant();
        if (description.Contains("windows", StringComparison.Ordinal)
            || description.Contains("win32", StringComparison.Ordinal)
            || description.Contains("desktop", StringComparison.Ordinal))
            score += 10;
        return score;
    }

    internal static string SearchName(string displayName)
    {
        string text = TrailingParenthetical.Replace(displayName.Trim(), "");
        return TrailingVersion.Replace(text, "").Trim();
    }

    internal static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char ch in name)
        {
            if (char.IsLetterOrDigit(ch))
                builder.Append(char.ToLowerInvariant(ch));
        }
        return builder.ToString();
    }

    private static int Score(
        GitHubAdoptionCandidate candidate,
        GitHubRepository repository,
        IReadOnlyCollection<string>? ownerHints = null)
    {
        string app = NormalizeName(SearchName(candidate.DisplayName));
        string repo = NormalizeName(repository.Name);
        if (app.Length < 2 || repo.Length < 2)
            return 0;
        int score;
        if (app == repo)
            score = 100;
        else if (app.Length >= 4 && repo.Length >= 4
                 && (app.StartsWith(repo, StringComparison.Ordinal) || repo.StartsWith(app, StringComparison.Ordinal)))
            score = 75;
        else if (app.Length >= 5 && repo.Length >= 5
                 && (app.Contains(repo, StringComparison.Ordinal) || repo.Contains(app, StringComparison.Ordinal)))
            score = 60;
        else
            return 0;

        string owner = NormalizeName(repository.Owner?.Login);
        string publisher = NormalizeName(candidate.Publisher);
        if (owner.Length >= 2 && publisher.Length >= 2
            && (publisher == owner || publisher.Contains(owner, StringComparison.Ordinal)))
            score += 15;
        else if (owner.Length >= 2 && ownerHints is not null
                 && ownerHints.Any(hint => NormalizeName(hint) == owner))
            score += 25;
        return score;
    }

    private static (List<string> OwnerHints, List<string> RepositoryHints) ExtractUrlHints(
        IReadOnlyList<string> urls)
    {
        var owners = new List<string>();
        var repositories = new List<string>();
        foreach (string raw in urls)
        {
            if (string.IsNullOrWhiteSpace(raw)
                || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri)
                || uri.Scheme is not ("http" or "https"))
                continue;
            string host = uri.Host.TrimEnd('.').ToLowerInvariant();
            if (host.StartsWith("www.", StringComparison.Ordinal))
                host = host[4..];
            if (host == "github.com")
            {
                string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0 || !IsOwnerHint(segments[0]))
                    continue;
                owners.Add(segments[0].ToLowerInvariant());
                if (segments.Length >= 2)
                {
                    string repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                        ? segments[1][..^4]
                        : segments[1];
                    if (GitHub.TryParseRepositoryId($"{segments[0]}/{repo}", out string fullName))
                        repositories.Add(fullName);
                }
                continue;
            }
            int dot = host.IndexOf('.');
            if (dot <= 1)
                continue;
            string label = host[..dot];
            if (IsOwnerHint(label))
                owners.Add(label);
        }
        return (
            owners.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            repositories.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static bool IsOwnerHint(string value) =>
        value.Length is >= 2 and <= 39
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');

    private static IReadOnlyList<string> ReadRegistryUrlHints(ArpInstalledEntry entry)
    {
        var values = new List<string>();
        try
        {
            using Microsoft.Win32.RegistryKey? baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(
                entry.Hive == ArpHive.Machine ? Microsoft.Win32.RegistryHive.LocalMachine : Microsoft.Win32.RegistryHive.CurrentUser,
                entry.View == ArpView.Registry64 ? Microsoft.Win32.RegistryView.Registry64 : Microsoft.Win32.RegistryView.Registry32);
            using Microsoft.Win32.RegistryKey? key = baseKey.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + entry.Key);
            if (key is null)
                return values;
            foreach (string name in new[] { "URLInfoAbout", "URLUpdateInfo", "HelpLink" })
            {
                if (key.GetValue(name) is string value && !string.IsNullOrWhiteSpace(value))
                    values.Add(value.Trim());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Logger.Debug($"Could not read URL hints for ARP entry {entry.Key}: {ex.Message}");
        }
        return values;
    }

    private static (ArpHive, ArpView, string) Key(ArpInstalledEntry entry) =>
        (entry.Hive, entry.View, entry.Key.ToUpperInvariant());

    private static bool SameLocation(ArpInstalledEntry left, ArpInstalledEntry right) =>
        Key(left) == Key(right);
}
