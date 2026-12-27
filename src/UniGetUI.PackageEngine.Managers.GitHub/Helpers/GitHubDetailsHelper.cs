using UniGetUI.Core.IconEngine;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.PackageEngine.Managers.GitHubManager;

internal sealed class GitHubDetailsHelper : BasePkgDetailsHelper
{
    public GitHubDetailsHelper(GitHub manager)
        : base(manager)
    {
    }

    protected override void GetDetails_UnSafe(IPackageDetails details)
    {
        // A bundle can change its pin and reload the same details object before a download.
        details.Version = null;
        details.UpdateDate = null;
        details.ReleaseNotes = null;
        details.ReleaseNotesUrl = null;
        details.ManifestUrl = null;
        details.InstallerUrl = null;
        details.InstallerHash = null;
        details.InstallerSize = 0;
        details.InstallerType = null;

        IPackage package = details.Package;
        if (!GitHub.TryParseRepositoryId(package.Id, out string fullName))
        {
            Logger.Warn(
                $"The GitHub package identifier {package.Id} does not name an owner/repository."
            );
            return;
        }

        try
        {
            using GitHubApiClient api = GitHub.CreateApiClient();
            GitHubRepository repository = api.GetRepositoryAsync(fullName)
                .GetAwaiter()
                .GetResult();

            bool stableOnly = IsStableBundle(package);
            string? version = stableOnly ? null : package.IsUpgradable ? package.NewVersionString
                : package.HasConcreteVersion ? package.VersionString
                : null;
            GitHubRelease? release = GitHub.GetReleaseAsync(
                    api,
                    repository.FullName,
                    version,
                    includePreReleases: IncludePreReleases(package),
                    stableOnly: stableOnly
                )
                .GetAwaiter()
                .GetResult();

            details.Description = repository.Description;
            details.Publisher = repository.Owner?.Login;
            details.Author = repository.Owner?.Login;
            details.HomepageUrl = TryCreateUri(repository.HtmlUrl);
            if (repository.Owner?.Login is { Length: > 0 } owner)
                details.Tags = [owner];
            if (release is null)
            {
                details.Description = CoreTools.Translate("No matching GitHub release was found.");
                return;
            }

            details.ReleaseNotes = release.Body;
            details.ReleaseNotesUrl = TryCreateUri(release.HtmlUrl);
            details.UpdateDate = release.PublishedAt?.ToString("O");
            details.ManifestUrl = TryCreateUri(release.HtmlUrl);

            string repositoryName = string.IsNullOrWhiteSpace(repository.Name)
                ? GitHub.RepositoryNameFrom(repository.FullName)
                : repository.Name;
            GitHubReleaseAsset? asset = GitHubAssetSelector.SelectAsset(
                release,
                repositoryName,
                GitHub.Architecture,
                GitHub.GetAssetPattern(repository.FullName),
                package.IsUpgradable ? GitHubReceipts.Find(package.Id, requireUniqueBinding: true)?.AssetName : null
            );
            if (asset is null || TryCreateUri(asset.BrowserDownloadUrl) is not { } installerUrl)
            {
                details.Description = CoreTools.Translate(
                    "This GitHub release has no matching Windows installer for {0}.",
                    GitHub.Architecture
                );
                return;
            }

            details.Version = GitHub.VersionOf(release);
            details.InstallerUrl = installerUrl;
            details.InstallerHash = GitHubAssetSelector.NormalizeSha256(asset.Digest);
            details.InstallerSize = asset.Size;
            details.InstallerType = InstallerTypeOf(asset.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warn($"Could not load GitHub details for {package.Id}: {ex.Message}");
            Logger.Warn(ex);
        }
    }

    private static bool IsStableBundle(IPackage package) =>
        package is ImportedPackage row && row.installation_options.BundleVersionMode == BundlePolicy.LatestStable;

    private static bool IncludePreReleases(IPackage package) =>
        !IsStableBundle(package) && (GitHub.IncludePreReleases
            || (package.IsUpgradable && GitHubVersion.IsPreRelease(package.VersionString))
            || package.GetInstallOptions().GetAwaiter().GetResult().PreRelease);

    protected override IReadOnlyList<string> GetInstallableVersions_UnSafe(IPackage package)
    {
        if (!GitHub.TryParseRepositoryId(package.Id, out string fullName))
            return [];

        try
        {
            using GitHubApiClient api = GitHub.CreateApiClient();
            var releases = api.GetReleasesAsync(fullName, 50).GetAwaiter().GetResult();
            GitHubReceipt? receipt = package.IsUpgradable ? GitHubReceipts.Find(package.Id, requireUniqueBinding: true) : null;
            string repository = string.IsNullOrWhiteSpace(receipt?.CanonicalFullName)
                ? fullName
                : receipt.CanonicalFullName;
            string name = GitHub.RepositoryNameFrom(repository);
            string? pattern = GitHub.GetAssetPattern(repository);
            IComparer<string> order = Comparer<string>.Create(
                (a, b) => GitHubVersion.Compare(a, b) ?? string.CompareOrdinal(a, b)
            );
            return GitHub.SelectableReleases(releases, IncludePreReleases(package))
                .Where(release =>
                    GitHubAssetSelector.SelectAsset(
                        release, name, GitHub.Architecture, pattern, receipt?.AssetName
                    ) is { } asset
                    && TryCreateUri(asset.BrowserDownloadUrl) is not null
                )
                .Select(GitHub.VersionOf)
                .OrderByDescending(version => version, order)
                .ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warn($"Could not list GitHub versions for {package.Id}: {ex.Message}");
            return [];
        }
    }

    protected override CacheableIcon? GetIcon_UnSafe(IPackage package) => null;

    protected override IReadOnlyList<Uri> GetScreenshots_UnSafe(IPackage package) => [];

    protected override string? GetInstallLocation_UnSafe(IPackage package) => null;

    private static Uri? TryCreateUri(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            ? uri
            : null;

    private static string? InstallerTypeOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        string extension = (Path.GetExtension(name) ?? string.Empty).TrimStart('.');
        return extension.Length > 0 ? extension.ToLowerInvariant() : null;
    }
}
