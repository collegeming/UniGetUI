using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
#if WINDOWS
using UniGetUI.PackageEngine.Managers.WingetManager;
#endif

namespace UniGetUI.PackageEngine.Operations;

public abstract partial class PackageOperation
{
    private static readonly HashSet<string> ActiveFolders = new(StringComparer.OrdinalIgnoreCase);
    private string? _reservedFolder;
    private string? _requestedFolder;
    private string? _originalInstallLocation;
    private (string Reason, string Mode)? _approvedFallback;

    internal void ReleaseInstallDirectory()
    {
        lock (ActiveFolders)
        {
            if (_reservedFolder is { } folder)
                ActiveFolders.Remove(folder);
            _reservedFolder = null;
        }
    }

    private async Task<bool> RecheckInstallDirectoryAsync(bool local)
    {
        if (!HasRequestedFolder)
            return true;

        // A pre-command or a queued operation may have populated the folder. A retry may also change scope.
        string preparedLocation = Options.CustomInstallLocation;
        if (await CheckInstallDirectoryAsync(beforeExecution: true) is { } problem)
        {
            Metadata.FailureMessage = problem;
            return false;
        }
        if (local && Options.CustomInstallLocation != preparedLocation)
            PrepareProcessStartInfo();
        return true;
    }

    internal async Task<string?> CheckInstallDirectoryAsync(bool beforeExecution = false)
    {
        // Never feed a resolved path (or a fallback) back into Preview on retry.
        if (_originalInstallLocation is not null)
            Options.CustomInstallLocation = _originalInstallLocation;
        try
        {
            var installed = InstalledPackagesLoader.Instance;
            if (installed is { IsLoading: true } && InstallDirectoryPolicy.AppliesTo(Package, Options))
                await installed.WaitForManagerAsync(Package.Manager).WaitAsync(CancellationToken);
            bool enabled = InstallDirectoryPolicy.AppliesTo(Package, Options);
            if (!beforeExecution || !enabled)
            {
                ReleaseInstallDirectory();
                _requestedFolder = null;
            }
            if (!enabled)
                return null;
            _originalInstallLocation ??= Options.CustomInstallLocation;
            if (installed?.GetEquivalentPackages(Package).Count > 0)
            {
                // An Install from Discover can actually be a reinstall. Do not retarget it.
                ReleaseInstallDirectory();
                _requestedFolder = null;
                Options.CustomInstallLocation = "";
                Line(CoreTools.Translate("This package is already installed. Its folder will not be changed."), LineType.Information);
                return null;
            }
            if (Package.Manager.LastInstalledListingFailed
                || (installed is { IsLoading: false } && installed.LastCompletedScan?.FailedManagers?.ContainsKey(Package.Manager) == true))
                return CoreTools.Translate("Waiting for installed package information. Refresh Installed Packages if this persists.");

            string target = InstallDirectoryPolicy.Preview(Package, Options);
            if (!string.Equals(_requestedFolder, target, StringComparison.OrdinalIgnoreCase))
            {
                ReleaseInstallDirectory();
                _approvedFallback = null;
                _requestedFolder = target;
                Line(CoreTools.Translate("Requested installation folder: {0}", target), LineType.Information);
            }
            Options.CustomInstallLocation = target;

            string? unsupported = null;
            if (Package.Manager is IScoopInstallRoot scoop)
            {
                string apps = scoop.GetAppsDirectory(Package, Options);
                if (string.IsNullOrEmpty(apps) || !InstallDirectoryPolicy.SameLocation(Path.Join(apps, Package.Id), target))
                    unsupported = CoreTools.Translate("Scoop uses its existing apps directory: {0}.", string.IsNullOrEmpty(apps) ? CoreTools.Translate("Unknown") : apps);
            }
            else if (Package.Manager.Id == "chocolatey")
            {
                if (IsBrokerEligible(Package) || InstallDirectoryPolicy.GetRule(Package).Length == 0)
                    unsupported = CoreTools.Translate("There is no applicable local Chocolatey rule for this installation.");
            }
#if WINDOWS
            else if (Package.Manager.Id == "winget")
            {
                var custom = WinGetPkgOperationHelper.SplitWindowsArguments(string.Join(' ', Options.CustomParameters_Install));
                if (custom.Any(a => a.Split('=')[0].ToLowerInvariant() is "--location" or "-l" or "--override"))
                    return CoreTools.Translate("Remove conflicting WinGet location or override arguments before installing.");
                if (Package.Source.Name.Equals("msstore", StringComparison.OrdinalIgnoreCase))
                    unsupported = CoreTools.Translate("Microsoft Store manages the installation folder.");
            }
#endif
            if (unsupported is not null)
            {
                var fallback = (unsupported, InstallDirectoryPolicy.Mode);
                if (_approvedFallback != fallback)
                {
                    if (!await InstallDirectoryPolicy.AllowFallbackAsync(Package, Options, unsupported, CancellationToken))
                        return CoreTools.Translate("{0} Installation stopped because using the default folder was not allowed.", unsupported);
                    _approvedFallback = fallback;
                    ReleaseInstallDirectory();
                    Line(CoreTools.Translate("{0} The installer will choose the installation folder.", unsupported), LineType.Information);
                }
                Options.CustomInstallLocation = "";
                return null;
            }

            // Never put a new package into a populated folder. Also cover concurrent operations
            // before either installer creates the directory. Scoop owns its own app folders.
            if (Package.Manager is IScoopInstallRoot)
                Options.CustomInstallLocation = "";
            else if (InstallDirectoryPolicy.CheckEmptyFolder(target) is { } problem)
                return problem;

            // Reserve the entire subtree in one critical section, including explicit nested paths.
            lock (ActiveFolders)
            {
                if (_reservedFolder is not null)
                    return null;
                if (ActiveFolders.Any(folder => InstallDirectoryPolicy.Overlap(folder, target)))
                    return CoreTools.Translate("Another installation is using this folder: {0}.", target);
                ActiveFolders.Add(target);
                _reservedFolder = target;
            }
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ex.Message;
        }
    }

    protected bool HasRequestedFolder => _requestedFolder is not null;

    protected void ReportInstallDirectory(IPackage? installed)
    {
        if (_requestedFolder is not { } requested)
            return;
        // Chocolatey's lib\<id> describes its package cache, not the vendor's installation.
        string? actual = Package.Manager.Id == "chocolatey" ? null : installed?.InstallLocation;
        if (actual is not null && Package.Manager is IScoopInstallRoot
            && Path.GetFileName(Path.TrimEndingDirectorySeparator(actual)).Equals("current", StringComparison.OrdinalIgnoreCase))
            actual = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(actual));
        string result = InstallDirectoryPolicy.DescribeResult(requested, actual);
        Metadata.SuccessMessage += Environment.NewLine + result;
    }
}
