using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.GitHubManager;

internal sealed class GitHubOperationHelper : BasePkgOperationHelper, IManagedPackageOperationHelper
{
    private readonly GitHub _manager;

    public GitHubOperationHelper(GitHub manager)
        : base(manager)
    {
        _manager = manager;
    }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation
    ) => operation == OperationType.Uninstall ? ["/x", package.Id] : ["/i", package.Id];

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        bool standalone
    ) =>
        standalone
            ? throw new InvalidOperationException(
                "GitHub packages are installed by UniGetUI itself and have no command line of their own."
            )
            : _getOperationParameters(package, options, operation);

    public override bool SupportsStandaloneCommand(OperationType operation) => false;

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode
    ) => returnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;

    // Manual reinstall from the installed page and IPC also runs an uninstall first.
    public override string? GetReinstallRefusal(IPackage package, InstallOptions options) =>
        CoreTools.Translate("GitHub packages cannot be reinstalled by uninstalling first. Use Update to keep the existing installation until verification succeeds.");

    internal static string? TargetVersion(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        // PackageOperation already removes saved update versions and applies any within-major pin.
        if (!string.IsNullOrWhiteSpace(options.Version)
            && !string.Equals(options.Version, GitHub.LatestVersionLabel, StringComparison.OrdinalIgnoreCase))
            return options.Version;

        return operation == OperationType.Update
            && !string.IsNullOrWhiteSpace(package.NewVersionString)
            && package.NewVersionString != package.VersionString
            && !string.Equals(package.NewVersionString, GitHub.LatestVersionLabel, StringComparison.OrdinalIgnoreCase)
            ? package.NewVersionString
            : null;
    }

    public async Task<OperationVeredict?> TryPerformAsync(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        Action<string> log,
        Action<OperationProgress> progress,
        CancellationToken cancellationToken
    ) =>
        await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            GitHubReceipt? receipt;
            try
            {
                receipt = GitHubReceipts.Find(package.Id, requireUniqueBinding: true);
            }
            catch (InvalidDataException ex)
            {
                log(CoreTools.Translate("Cannot read GitHub installation receipts. No changes were made. {0}", ex.Message));
                return OperationVeredict.Failure;
            }
            if (operation == OperationType.Uninstall)
                return await UninstallAsync(package, receipt, log, progress).ConfigureAwait(false);
            if (operation == OperationType.Update && string.IsNullOrWhiteSpace(receipt?.AssetName))
            {
                log(CoreTools.Translate("Cannot update {0} without a GitHub receipt identifying the installed asset.", package.Id));
                return OperationVeredict.Failure;
            }
            return await InstallAsync(package, options, operation, receipt, log, progress, cancellationToken).ConfigureAwait(false);
        }, CancellationToken.None);

    private async Task<OperationVeredict> InstallAsync(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        GitHubReceipt? receipt,
        Action<string> log,
        Action<OperationProgress> progress,
        CancellationToken cancellationToken
    )
    {
        if (!GitHub.TryParseRepositoryId(package.Id, out string fullName))
            throw new InvalidOperationException(
                $"GitHub package identifier {package.Id} is not a valid owner/repository name."
            );

        GitHubInstallDirectory? directory = null;
        if (!string.IsNullOrEmpty(options.CustomInstallLocation))
        {
            if (operation == OperationType.Install)
            {
                if (receipt is not null || package.InstalledEntry is not null || package.InstallLocation is not null)
                {
                    log(GitHubInstallDirectory.ReinstallRefusal);
                    return OperationVeredict.Failure;
                }
                directory = new GitHubInstallDirectory(package, options);
            }
            else
                log(CoreTools.Translate("GitHub updates ignore the requested installation folder and use the existing installation."));
        }

        bool latestStable = operation == OperationType.Install && options.BundleVersionMode == BundlePolicy.LatestStable;
        string? version = latestStable ? null : TargetVersion(package, options, operation);
        using GitHubApiClient api = GitHub.CreateApiClient();

        string repositoryName = GitHub.RepositoryNameFrom(fullName);
        string canonicalFullName = fullName;
        try
        {
            GitHubRepository repository = await api.GetRepositoryAsync(
                    fullName,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(repository.Name))
                repositoryName = repository.Name;
            if (!string.IsNullOrWhiteSpace(repository.FullName))
                canonicalFullName = repository.FullName;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warn($"Could not load GitHub repository {fullName}: {ex.Message}");
        }

        if (receipt is not null && !string.Equals(receipt.PackageId, canonicalFullName, StringComparison.OrdinalIgnoreCase))
        {
            log(CoreTools.Translate("The GitHub repository no longer matches the installation receipt for {0}.", package.Id));
            return OperationVeredict.Failure;
        }

        GitHubRelease? release = await GitHub.GetReleaseAsync(
                api,
                fullName,
                version,
                cancellationToken,
                options.PreRelease || (operation == OperationType.Update && GitHubVersion.IsPreRelease(package.VersionString)),
                stableOnly: latestStable
            )
            .ConfigureAwait(false);
        if (release is null)
            throw new InvalidOperationException(
                $"GitHub repository {fullName} has no matching release{(version is not null ? " " + version : "")}."
            );

        GitHubReleaseAsset? asset = GitHubAssetSelector.SelectAsset(
            release,
            repositoryName,
            GitHub.Architecture,
            GitHub.GetAssetPattern(canonicalFullName),
            receipt?.AssetName
        );
        if (asset is null)
        {
            string available =
                release.Assets.Length == 0
                    ? "none"
                    : string.Join(", ", release.Assets.Select(a => a.Name));
            throw new InvalidOperationException(
                $"GitHub release {canonicalFullName} {release.TagName} has no installer for {GitHub.Architecture}. Available assets: {available}."
            );
        }

        string? expectedSha256 = GitHubAssetSelector.NormalizeSha256(asset.Digest);
        if (
            expectedSha256 is null
            && GitHubChecksums.FindChecksumAsset(release, asset) is { } checksumAsset
            && !string.IsNullOrWhiteSpace(checksumAsset.BrowserDownloadUrl)
        )
        {
            try
            {
                string checksumText = await api.DownloadTextAsync(
                        new Uri(checksumAsset.BrowserDownloadUrl),
                        1_000_000,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                expectedSha256 = GitHubChecksums.ParseExpectedSha256(
                    checksumText,
                    asset.Name
                );
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn(
                    $"Could not read the checksum file {checksumAsset.Name} for {asset.Name}: {ex.Message}"
                );
            }
        }

        if (expectedSha256 is null)
            throw new InvalidDataException(CoreTools.Translate("GitHub provides no valid SHA-256 digest for {0}.", asset.Name));

        string staging = GitHubInstaller.CreateStagingDirectory();
        try
        {
            string destination = Path.Combine(staging, SafeInstallerFileName(asset.Name));
            log(
                $"Downloading {asset.Name} ({asset.Size} bytes) from {canonicalFullName} {release.TagName}..."
            );
            await GitHubDownloader.DownloadAsync(
                    new Uri(asset.BrowserDownloadUrl),
                    destination,
                    asset.Size,
                    expectedSha256,
                    log,
                    progress,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var (verdict, metadata, entry) = await GitHubInstaller.InstallAsync(
                    destination,
                    expectedSha256,
                    receipt,
                    log,
                    progress,
                    cancellationToken,
                    directory
                )
                .ConfigureAwait(false);
            if (verdict != OperationVeredict.Success)
                return verdict;

            _manager.InvalidateInstalledPackages();
            if (entry is null || metadata is null)
            {
                log(CoreTools.Translate(
                    "{0} was installed, but no unique matching entry was found in Apps and Features. No GitHub receipt was changed. Check the installed app before retrying.",
                    metadata?.Name ?? package.Name));
                return OperationVeredict.Failure;
            }

            var installed = new GitHubReceipt
            {
                PackageId = canonicalFullName,
                CanonicalFullName = canonicalFullName,
                ReleaseId = release.Id,
                Tag = release.TagName,
                NormalizedVersion = GitHub.VersionOf(release),
                AssetId = asset.Id,
                AssetName = asset.Name,
                AssetSize = asset.Size,
                Sha256 = expectedSha256,
                InstallerKind = InstallerKinds.Name(metadata.Details.Kind),
                ArpKey = entry.Key,
                ArpPerMachine = entry.PerMachine,
                ProductCode = metadata.Details.ProductCode,
                UpgradeCode = metadata.Details.UpgradeCode,
                Publisher = InstallerDetails.Clean(entry.Publisher),
                Scope = GitHubInstaller.ScopeOf(entry),
                RequestedInstallLocation = directory?.Requested ?? receipt?.RequestedInstallLocation,
                ActualInstallLocation = IPackage.NormalizeInstallLocation(entry.InstallLocation),
                PublishedAt = release.PublishedAt,
                InstalledAt = DateTimeOffset.UtcNow,
                DisplayName = entry.DisplayName ?? metadata.Name,
                DisplayVersion = entry.DisplayVersion ?? metadata.Version,
            };
            try
            {
                GitHubReceipts.Record(installed);
                return verdict;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                log(CoreTools.Translate(
                    "{0} was installed, but UniGetUI could not save its GitHub receipt. Check Apps and Features before retrying. {1}",
                    metadata.Name, ex.Message));
                return OperationVeredict.Failure;
            }
        }
        finally
        {
            try
            {
                Directory.Delete(staging, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<OperationVeredict> UninstallAsync(
        IPackage package,
        GitHubReceipt? receipt,
        Action<string> log,
        Action<OperationProgress> progress
    )
    {
        if (receipt is null || GitHubInstaller.FindRegisteredEntry(ArpEntries.Read(), receipt) is not { } entry)
        {
            log(CoreTools.Translate(
                "Cannot uniquely match the GitHub receipt for {0} to an installed product and scope. Check Apps and Features. Nothing was uninstalled.",
                package.Id));
            return OperationVeredict.Failure;
        }

        OperationVeredict verdict = await GitHubInstaller.UninstallAsync(
                package.Name,
                receipt,
                entry,
                log,
                progress
            )
            .ConfigureAwait(false);
        if (verdict != OperationVeredict.Success)
            return verdict;

        _manager.InvalidateInstalledPackages();
        try
        {
            GitHubReceipts.Remove(package.Id);
            return verdict;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log(CoreTools.Translate("{0} was uninstalled, but UniGetUI could not remove its GitHub receipt. {1}", package.Name, ex.Message));
            return OperationVeredict.Failure;
        }
    }

    private static string SafeInstallerFileName(string assetName)
    {
        string name = Path.GetFileName(assetName);
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if (name.Length == 0 || extension is not (".exe" or ".msi"))
            throw new InvalidOperationException(
                $"GitHub asset {assetName} is not a supported installer (.exe or .msi)."
            );

        bool safe =
            name.Length is > 4 and < 120
            && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            && name.All(c =>
                char.IsAsciiLetterOrDigit(c)
                || c is ' ' or '.' or '_' or '-' or '(' or ')' or '+'
            );
        return safe ? name : "setup" + extension;
    }
}
