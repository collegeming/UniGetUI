using System.Runtime.InteropServices;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.PackageEngine.Managers.GitHubManager;

/// <summary>
/// Lists and installs Windows installers published as assets on GitHub Releases.
/// </summary>
public sealed class GitHub : PackageManager
{
    public const string ManagerId = "github";

    internal const string LatestVersionLabel = "Latest";

    public GitHub()
    {
        Dependencies = [];

        Capabilities = new ManagerCapabilities
        {
            CanUninstall = true,
            CanDownloadInstaller = true,
            CanReinstallOnUpdate = false,
            SerializesOperations = true,
            InstalledPackagesKeepTheirSource = true,
            SupportsReleaseNotes = true,
            SupportsCustomVersions = true,
            SupportsCustomLocations = true,
            CanListVersions = true,
            SupportsCustomVersionsOnUpdate = true,
            SupportsPreRelease = true,
            SupportsEmptySearchQuery = true,
            SupportsCustomPackageIcons = true,
            KnowsPackageReleaseDate = PackageReleaseDateSupport.Yes,
            CanRunAsAdmin = false,
            ElevatesItself = true,
            CanSkipIntegrityChecks = false,
            SupportsProxy = ProxySupport.No,
            UpdateUpgradesOtherPackages = false,
            Sources = new SourceCapabilities
            {
                KnowsPackageCount = false,
                KnowsUpdateDate = false,
                CanBeEdited = false,
            },
        };

        var defaultSource = new ManagerSource(this, "GitHub Releases", new Uri("https://github.com"));
        Properties = new ManagerProperties
        {
            Id = ManagerId,
            Name = "GitHub",
            DisplayName = "GitHub Releases",
            Description = CoreTools.Translate(
                "Apps distributed as .exe or .msi assets on GitHub Releases."
            ),
            IconId = IconType.Package,
            ColorIconId = "pkg_color",
            ExecutableFriendlyName = "GitHub",
            InstallVerb = "Install",
            UpdateVerb = "Update",
            UninstallVerb = "Uninstall",
            SetupGuide = "PACKAGE_MANAGERS.md#github",
            DefaultSource = defaultSource,
            KnownSources = [defaultSource],
        };

        SourcesHelper = new GitHubSourceHelper(this);
        DetailsHelper = new GitHubDetailsHelper(this);
        OperationHelper = new GitHubOperationHelper(this);
    }

    public override IReadOnlyList<string> FindCandidateExecutableFiles() =>
        File.Exists(WinInstallerRunner.MsiExecPath) ? [WinInstallerRunner.MsiExecPath] : [];

    protected override void _loadManagerExecutableFile(
        out bool found,
        out string path,
        out string callArguments
    )
    {
        found = true;
        path = WinInstallerRunner.MsiExecPath;
        callArguments = "";
    }

    protected override void _loadManagerVersion(out string version) =>
        version = "GitHub REST API";

    public override int? CompareVersions(string versionA, string versionB) =>
        GitHubVersion.Compare(versionA, versionB) ?? base.CompareVersions(versionA, versionB);

    // There is no local index. The API client observes the configured TTL and revalidates via ETag.
    public override void RefreshPackageIndexes() { }

    protected override bool RetryListingTasksOnTimeout => false;

    protected override TimeSpan ListingTaskTimeout => TimeSpan.FromSeconds(90);

    internal static GitHubApiClient CreateApiClient() => new(GitHubAuthService.ResolveToken());

    internal static bool IncludePreReleases => Settings.Get(Settings.K.GitHubIncludePreReleases);

    // Off by default. Only an installer that carries no signature at all is covered by this opt-in;
    // an invalid, tampered or revoked signature is always rejected.
    internal static bool AllowUnsigned => Settings.Get(Settings.K.GitHubAllowUnsigned);

    internal static string Architecture =>
        RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            System.Runtime.InteropServices.Architecture.X86 => "x86",
            var other => other.ToString().ToLowerInvariant(),
        };

    internal static string? GetAssetPattern(string fullName)
    {
        foreach (
            string line in Settings
                .GetValue(Settings.K.GitHubAssetOverrides)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        )
        {
            int equals = line.IndexOf('=');
            if (equals <= 0)
                continue;
            string repository = line[..equals].Trim();
            string repositoryKey = TryParseRepositoryId(repository, out string parsed)
                ? parsed
                : repository;
            if (!string.Equals(repositoryKey, fullName, StringComparison.OrdinalIgnoreCase))
                continue;
            string pattern = line[(equals + 1)..].Trim();
            return pattern.Length > 0 ? pattern : null;
        }
        return null;
    }

    public static bool TryParseRepositoryId(string? input, out string fullName)
    {
        fullName = "";
        if (string.IsNullOrWhiteSpace(input))
            return false;

        string text = input.Trim();
        const string hostPrefix = "github.com/";
        if (
            text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        )
        {
            int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
            string rest = text[(schemeEnd + 3)..];
            if (rest.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                rest = rest[4..];
            if (!rest.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            text = rest[hostPrefix.Length..];
        }
        else if (text.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..];
            if (!text.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            text = text[hostPrefix.Length..];
        }
        else if (text.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[hostPrefix.Length..];
        }

        int suffix = text.IndexOfAny(['?', '#']);
        if (suffix >= 0)
            text = text[..suffix];
        text = text.Trim('/');
        if (text.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            text = text[..^4];

        string[] parts = text.Split('/');
        if (parts.Length != 2)
            return false;
        string owner = parts[0].Trim();
        string repository = parts[1].Trim();
        if (
            owner.Length == 0
            || repository.Length == 0
            || !IsRepositorySegment(owner)
            || !IsRepositorySegment(repository)
        )
            return false;

        fullName = $"{owner}/{repository}";
        return true;
    }

    private static bool IsRepositorySegment(string value) =>
        value.Length > 0
        && value is not "." and not ".."
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static string RepositoryNameFrom(string fullName)
    {
        int slash = fullName.IndexOf('/');
        return slash >= 0 && slash + 1 < fullName.Length ? fullName[(slash + 1)..] : fullName;
    }

    internal static string VersionOf(GitHubRelease release)
    {
        string? normalized = GitHubVersion.Normalize(release.TagName);
        return string.IsNullOrWhiteSpace(normalized) ? release.TagName : normalized;
    }

    // A version shown without its leading 'v' must resolve to the same release when selected.
    internal static IEnumerable<GitHubRelease> SelectableReleases(
        IEnumerable<GitHubRelease> releases,
        bool includePreReleases,
        string? requestedTag = null
    )
    {
        var groups = releases
            .Where(r => r is { Draft: false } && (includePreReleases || !r.Prerelease)
                && !string.IsNullOrWhiteSpace(r.TagName))
            .GroupBy(VersionOf, StringComparer.OrdinalIgnoreCase);
        string wanted = GitHubVersion.Normalize(requestedTag);
        foreach (var group in groups)
        {
            if (requestedTag is not null && !string.Equals(group.Key, wanted, StringComparison.OrdinalIgnoreCase))
                continue;
            if (group.Count() == 1)
            {
                yield return group.First();
                continue;
            }

            // Never use API ordering to break a tie between aliases or duplicate exact tags.
            var exact = group.Where(r => r.TagName == (requestedTag ?? VersionOf(r))).Take(2).ToArray();
            if (exact.Length == 1)
                yield return exact[0];
        }
    }

    internal static async Task<GitHubRelease?> GetReleaseAsync(
        GitHubApiClient api,
        string fullName,
        string? version,
        CancellationToken ct = default,
        bool includePreReleases = false,
        bool stableOnly = false
    )
    {
        try
        {
            bool allowPreReleases = !stableOnly && (includePreReleases || IncludePreReleases);
            if (
                string.IsNullOrWhiteSpace(version)
                || string.Equals(version, LatestVersionLabel, StringComparison.OrdinalIgnoreCase)
            )
                return await api.GetLatestReleaseAsync(fullName, allowPreReleases, ct)
                    .ConfigureAwait(false);

            // Pins from another device can be older than the first page. Bound the API cost and
            // keep aliases across page boundaries so a later exact tag wins over a normalized match.
            const int pageSize = 50;
            const int maxPages = 4;
            string wanted = GitHubVersion.Normalize(version);
            List<GitHubRelease> matches = [];
            for (int page = 1; page <= maxPages; page++)
            {
                ct.ThrowIfCancellationRequested();
                var releases = await api.GetReleasesAsync(fullName, pageSize, ct, page).ConfigureAwait(false);
                matches.AddRange(releases.Where(r => r is { Draft: false } && (allowPreReleases || !r.Prerelease)
                    && VersionOf(r).Equals(wanted, StringComparison.OrdinalIgnoreCase)));
                if (releases.Count < pageSize || matches.Any(r => r.TagName == version))
                    break;
            }
            return SelectableReleases(matches, allowPreReleases, version).SingleOrDefault();
        }
        catch (GitHubApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    internal readonly record struct InstalledEntryRecord(
        GitHubReceipt Receipt,
        ArpEntry Entry,
        string PackageId,
        string Name,
        string InstalledVersion
    );

    internal static IReadOnlyList<InstalledEntryRecord> ListInstalledEntries()
    {
        var receipts = GitHubReceipts.Load();
        if (receipts.Count == 0)
            return [];

        var arpEntries = ArpEntries.Read();
        var result = new List<InstalledEntryRecord>();
        // One registration must not grant update rights to two repositories.
        foreach (var binding in receipts.GroupBy(r => (r.ArpPerMachine, r.ArpKey?.ToUpperInvariant())))
        {
            GitHubReceipt receipt = binding.First();
            if (string.IsNullOrWhiteSpace(receipt.ArpKey))
                continue;
            if (binding.Count() != 1)
            {
                PackageListingScope.ReportIncomplete(new InvalidDataException(
                    $"Multiple GitHub receipts claim the same installed product as {receipt.PackageId}."
                ));
                continue;
            }
            ArpEntry? entry = GitHubInstaller.FindRegisteredEntry(arpEntries, receipt);
            if (entry is null)
            {
                Logger.Debug(
                    $"Ignoring the GitHub install receipt for {receipt.PackageId}: no unique matching registration in Apps and Features."
                );
                continue;
            }
            result.Add(
                new InstalledEntryRecord(
                    receipt,
                    entry,
                    receipt.PackageId,
                    PackageDisplayName(receipt),
                    PackageInstalledVersion(receipt, entry)
                )
            );
        }
        return result;
    }

    internal static ArpEntry? FindArpEntry(
        IReadOnlyList<ArpEntry> arpEntries,
        GitHubReceipt receipt
    )
    {
        if (string.IsNullOrWhiteSpace(receipt.ArpKey) || !IPackage.IsValidArpKey(receipt.ArpKey))
            return null;
        if (
            !string.IsNullOrWhiteSpace(receipt.Scope)
            && InstallerDetails.ParseScope(receipt.Scope)
                != (receipt.ArpPerMachine ? InstallerDetails.MachineScope : InstallerDetails.UserScope)
        )
            return null;

        ArpEntry? match = null;
        foreach (ArpEntry entry in arpEntries)
        {
            if (
                entry.PerMachine != receipt.ArpPerMachine
                || !string.Equals(entry.Key, receipt.ArpKey, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            // The two registry views can contain distinct products with the same key.
            if (match is not null)
                return null;
            match = entry;
        }

        if (match is null)
            return null;
        if (InstallerKinds.Parse(receipt.InstallerKind) is { } kind && (kind == InstallerKind.Msi) != match.WindowsInstaller)
            return null;
        if (
            !string.IsNullOrWhiteSpace(receipt.ProductCode)
            && (!match.WindowsInstaller
                || InstallerDetails.Guid(receipt.ProductCode) is not { } productCode
                || InstallerDetails.Guid(match.Key) != productCode)
        )
            return null;
        return match;
    }

    private static string PackageDisplayName(GitHubReceipt receipt)
    {
        if (!string.IsNullOrWhiteSpace(receipt.DisplayName))
            return receipt.DisplayName;
        string fullName = string.IsNullOrWhiteSpace(receipt.CanonicalFullName)
            ? receipt.PackageId
            : receipt.CanonicalFullName;
        return RepositoryNameFrom(fullName);
    }

    private static string PackageInstalledVersion(GitHubReceipt receipt, ArpEntry entry)
    {
        // A release tag can differ from the version the installer registered in Windows.
        if (!string.IsNullOrWhiteSpace(entry.DisplayVersion) && entry.DisplayVersion != receipt.DisplayVersion)
            return entry.DisplayVersion;

        string version = string.IsNullOrWhiteSpace(receipt.NormalizedVersion)
            ? GitHubVersion.Normalize(receipt.Tag)
            : receipt.NormalizedVersion;
        return version.Length > 0 ? version : entry.DisplayVersion ?? string.Empty;
    }

    protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe()
    {
        try
        {
            return ListInstalledEntries()
                .Select(item => new Package(
                    item.Name,
                    item.PackageId,
                    item.InstalledVersion,
                    DefaultSource,
                    this
                )
                {
                    InstalledEntry = item.Entry.Location,
                    InstallLocation = item.Entry.InstallLocation,
                })
                .ToArray();
        }
        catch (Exception ex)
        {
            Logger.Error("Could not list installed GitHub packages");
            Logger.Error(ex);
            PackageListingScope.ReportIncomplete(ex);
            return [];
        }
    }

    protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe() =>
        RunListing(GetAvailableUpdatesAsync);

    protected override IReadOnlyList<Package> FindPackages_UnSafe(string query) =>
        RunListing(ct => FindPackagesAsync(query.Trim(), ct));

    private IReadOnlyList<Package> RunListing(Func<CancellationToken, Task<IReadOnlyList<Package>>> list)
    {
        CancellationToken ct = ListingCancellationToken;
        try
        {
            return list(ct).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // StopRunningListings and the listing deadline are handled by PackageManager.
            return [];
        }
        catch (Exception ex) when (!PackageListingScope.IsListingOnly)
        {
            PackageListingScope.ReportIncomplete(ex);
            return [];
        }
    }

    private async Task<IReadOnlyList<Package>> GetAvailableUpdatesAsync(CancellationToken ct)
    {
        var installed = ListInstalledEntries();
        if (installed.Count == 0)
            return [];

        using GitHubApiClient api = CreateApiClient();
        using var gate = new SemaphoreSlim(4, 4);
        bool includePreReleases = IncludePreReleases;
        string architecture = Architecture;

        Task<Package?>[] tasks = installed
            .Select(async item =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!TryParseRepositoryId(item.PackageId, out string fullName))
                        throw new InvalidDataException(
                            $"The GitHub install receipt for {item.PackageId} does not name a repository."
                        );

                    var releases = await api.GetReleasesAsync(fullName, 20, ct).ConfigureAwait(false);
                    bool allowPreReleases = includePreReleases || GitHubVersion.IsPreRelease(item.InstalledVersion);
                    GitHubRelease? latest = GitHubAssetSelector.SelectRelease(
                        SelectableReleases(releases, allowPreReleases).ToArray(),
                        allowPreReleases
                    );
                    if (latest is null)
                        return null;

                    string normalized = VersionOf(latest);
                    if (
                        string.IsNullOrWhiteSpace(normalized)
                        || CompareVersions(normalized, item.InstalledVersion) is not > 0
                    )
                        return null;

                    string fullNameForSelection = string.IsNullOrWhiteSpace(
                        item.Receipt.CanonicalFullName
                    )
                        ? fullName
                        : item.Receipt.CanonicalFullName;
                    GitHubReleaseAsset? asset = GitHubAssetSelector.SelectAsset(
                        latest,
                        RepositoryNameFrom(fullNameForSelection),
                        architecture,
                        GetAssetPattern(fullNameForSelection),
                        item.Receipt.AssetName
                    );
                    if (asset is null)
                    {
                        Logger.Debug(
                            $"GitHub release {fullName} {latest.TagName} has no installer for {architecture}; no update is offered."
                        );
                        return null;
                    }

                    return new Package(
                        item.Name,
                        item.PackageId,
                        item.InstalledVersion,
                        normalized,
                        DefaultSource,
                        this
                    );
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Logger.Warn(
                        $"Could not check for updates of GitHub repository {item.PackageId}: {ex.Message}"
                    );
                    PackageListingScope.ReportIncomplete(ex);
                    return null;
                }
                finally
                {
                    gate.Release();
                }
            })
            .ToArray();

        Package?[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.OfType<Package>().ToArray();
    }

    // Keyword search returns repositories, not releases. Resolve a version only on demand.
    private sealed class RepositoryMatch(string name, string fullName, GitHub manager)
        : Package(name, fullName, LatestVersionLabel, manager.DefaultSource, manager)
    {
        public override bool HasConcreteVersion => false;
    }

    private async Task<IReadOnlyList<Package>> FindPackagesAsync(
        string query,
        CancellationToken ct
    )
    {
        using GitHubApiClient api = CreateApiClient();

        if (query.Length == 0)
            return await ListWatchedRepositoriesAsync(api, ct).ConfigureAwait(false);

        if (TryParseRepositoryId(query, out string fullName))
        {
            Package? package = await LoadRepositoryPackageAsync(api, fullName, ct)
                .ConfigureAwait(false);
            return package is null ? [] : [package];
        }

        var repositories = await api.SearchRepositoriesAsync(query, 20, ct)
            .ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packages = new List<Package>();
        foreach (GitHubRepository repository in repositories)
        {
            if (string.IsNullOrWhiteSpace(repository.FullName) || !seen.Add(repository.FullName))
                continue;
            string name = string.IsNullOrWhiteSpace(repository.Name)
                ? RepositoryNameFrom(repository.FullName)
                : repository.Name;
            packages.Add(new RepositoryMatch(name, repository.FullName, this));
        }
        return packages;
    }

    private async Task<IReadOnlyList<Package>> ListWatchedRepositoriesAsync(
        GitHubApiClient api,
        CancellationToken ct
    )
    {
        var candidates = new List<string>();
        foreach (
            string token in Settings
                .GetValue(Settings.K.GitHubWatchedRepositories)
                .Split(
                    [',', ';', '\r', '\n', '\t', ' '],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                )
        )
        {
            if (TryParseRepositoryId(token, out string parsed))
                candidates.Add(parsed);
        }
        foreach (GitHubReceipt receipt in GitHubReceipts.Load())
        {
            if (TryParseRepositoryId(receipt.PackageId, out string parsed))
                candidates.Add(parsed);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packages = new List<Package>();
        foreach (string fullName in candidates)
        {
            if (!seen.Add(fullName))
                continue;
            try
            {
                Package? package = await LoadReleasePackageAsync(api, fullName, RepositoryNameFrom(fullName), ct)
                    .ConfigureAwait(false);
                if (package is not null)
                    packages.Add(package);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Logger.Warn($"Could not list GitHub repository {fullName}: {ex.Message}");
                PackageListingScope.ReportIncomplete(ex);
                if (ex is GitHubApiException { IsRateLimited: true })
                    break;
            }
        }
        return packages;
    }

    private async Task<Package?> LoadReleasePackageAsync(
        GitHubApiClient api,
        string fullName,
        string name,
        CancellationToken ct
    )
    {
        GitHubRelease? latest = await api.GetLatestReleaseAsync(fullName, IncludePreReleases, ct)
            .ConfigureAwait(false);
        if (
            latest is null
            || string.IsNullOrWhiteSpace(latest.TagName)
            || GitHubAssetSelector.SelectAsset(latest, name, Architecture, GetAssetPattern(fullName)) is null
        )
        {
            Logger.Info($"GitHub repository {fullName} has no matching Windows installer for {Architecture} in its latest release.");
            return null;
        }
        return new Package(name, fullName, VersionOf(latest), DefaultSource, this);
    }

    private async Task<Package?> LoadRepositoryPackageAsync(
        GitHubApiClient api,
        string fullName,
        CancellationToken ct
    )
    {
        GitHubRepository repository;
        try
        {
            repository = await api.GetRepositoryAsync(fullName, ct).ConfigureAwait(false);
        }
        catch (GitHubApiException ex) when (ex.StatusCode == 404)
        {
            Logger.Warn($"GitHub repository {fullName} was not found: {ex.Message}");
            return null;
        }

        string name = string.IsNullOrWhiteSpace(repository.Name)
            ? RepositoryNameFrom(repository.FullName)
            : repository.Name;
        return await LoadReleasePackageAsync(api, repository.FullName, name, ct).ConfigureAwait(false);
    }
}
