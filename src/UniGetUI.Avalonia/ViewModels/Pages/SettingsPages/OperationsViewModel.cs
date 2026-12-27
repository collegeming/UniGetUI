using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.Views.Pages.SettingsPages;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageOperations;
using CoreSettings = global::UniGetUI.Core.SettingsEngine.Settings;

namespace UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;

public partial class OperationsViewModel : ViewModelBase
{
    public event EventHandler? RestartRequired;
    public event EventHandler<Type>? NavigationRequested;

    /// <summary>Items for the parallel operation count ComboboxCard.</summary>
    public IReadOnlyList<string> ParallelOpCounts { get; } =
        [.. Enumerable.Range(1, 10).Select(i => i.ToString()), "15", "20", "30", "50", "75", "100"];

    [ObservableProperty] private string _downloadDirectoryLabel = "";
    [ObservableProperty] private bool _isCustomDownloadDirectorySet;

    public bool IsWindows { get; } = OperatingSystem.IsWindows();
    public bool HasInstallRoot => InstallDirectoryPolicy.Root.Length > 0;
    public string InstallRootLabel => HasInstallRoot ? InstallDirectoryPolicy.Root : CoreTools.Translate("Not set");
    public string InstallPreview
    {
        get
        {
            string root = HasInstallRoot ? InstallDirectoryPolicy.Root : @"E:\SoftWare";
            return string.Join(Environment.NewLine,
                Path.Join(root, @"WinGet\Git"),
                Path.Join(root, @"GitHub\UniGetUI"),
                Path.Join(root, @"Chocolatey\Git"),
                Path.Join(root, @"Scoop\apps\jq"));
        }
    }

    private string _installRootWarning = "";
    [ObservableProperty] private string _installLocationError = "";
    [ObservableProperty] private string _installRules = "";
    [ObservableProperty] private string _installRulesStatus = "";
    [ObservableProperty] private bool _installRulesFailed;

    private static readonly string[] InstallModeIds = ["Ask", "Compatible", "Strict"];
    public IReadOnlyList<string> InstallModeLabels { get; } =
    [
        CoreTools.Translate("Ask (default)"),
        CoreTools.Translate("Compatible: allow fallback"),
        CoreTools.Translate("Strict: block installation"),
    ];

    public int InstallModeIndex
    {
        get => IsWindows ? Array.IndexOf(InstallModeIds, InstallDirectoryPolicy.Mode) : 0;
        set
        {
            if (!IsWindows || value < 0 || value >= InstallModeIds.Length || value == InstallModeIndex) return;
            if (SaveLocationSetting(CoreSettings.K.PackageInstallLocationMode, InstallModeIds[value]))
                AccessibilityAnnouncementService.Announce(CoreTools.Translate("{0}: {1}",
                    CoreTools.Translate("When a custom folder is not supported"), InstallModeLabels[value]));
            OnPropertyChanged();
        }
    }

    public OperationsViewModel()
    {
        RefreshDownloadDirectory();
        if (IsWindows) _installRules = CoreSettings.GetValue(CoreSettings.K.PackageInstallRules);
    }

    private void RefreshDownloadDirectory()
    {
        DownloadDirectoryLabel = InstallerDownloadLocation.GetCustomDirectory()
            ?? CoreTools.Translate("Not set");
        IsCustomDownloadDirectorySet = InstallerDownloadLocation.IsCustomDirectorySet;
    }

    [RelayCommand]
    private async Task PickDownloadDirectory(Visual? visual)
    {
        if (visual is null || TopLevel.GetTopLevel(visual) is not { } topLevel) return;

        var folders = await NativePickerTracker.Track(topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false,
            SuggestedStartLocation =
                await AvaloniaPackageOperationHelper.GetDefaultDownloadFolderAsync(topLevel),
        }));

        if (folders is not [{ } folder]) return;
        var path = folder.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;

        InstallerDownloadLocation.SetCustomDirectory(path);
        RefreshDownloadDirectory();
    }

    [RelayCommand]
    private void ResetDownloadDirectory()
    {
        InstallerDownloadLocation.SetCustomDirectory(null);
        RefreshDownloadDirectory();
    }

    [RelayCommand]
    private void OpenDownloadDirectory()
    {
        if (InstallerDownloadLocation.GetCustomDirectory() is { } directory)
            CoreTools.Launch(directory);
    }

    private static string SaveError => CoreTools.Translate(
        "Could not save this setting. Check your settings folder permissions and try again.");

    private bool SaveLocationSetting(CoreSettings.K key, string value)
    {
        if (!IsWindows) return false;
        bool saved = CoreSettings.TrySetValue(key, value);
        if (saved && key == CoreSettings.K.DefaultPackageInstallRoot) _installRootWarning = "";
        InstallLocationError = saved ? _installRootWarning : SaveError;
        return saved;
    }

    partial void OnInstallLocationErrorChanged(string value) =>
        AccessibilityAnnouncementService.Announce(value, AutomationLiveSetting.Assertive);

    [RelayCommand]
    private async Task PickInstallRoot(Visual? visual)
    {
        if (!IsWindows || visual is null || TopLevel.GetTopLevel(visual) is not { } topLevel) return;
        string? path;
        try
        {
            var folders = await NativePickerTracker.Track(topLevel.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = CoreTools.Translate("Select a local installation root folder"),
                    AllowMultiple = false,
                }));
            if (folders is not [{ } folder]) return;
            using (folder) path = folder.TryGetLocalPath();
        }
        catch (Exception ex)
        {
            Logger.Warn(ex);
            InstallLocationError = CoreTools.Translate("Could not open the folder picker. Try again.");
            return;
        }
        await SetInstallRootAsync(path);
    }

    internal async Task SetInstallRootAsync(string? path)
    {
        if (!IsWindows) return;
        if (string.IsNullOrEmpty(path))
        {
            InstallLocationError = CoreTools.Translate("Choose a folder on a local drive.");
            return;
        }

        string root;
        try
        {
            root = InstallDirectoryPolicy.ValidateRoot(path);
        }
        catch (InvalidDataException ex)
        {
            InstallLocationError = ex.Message;
            return;
        }
        if (!SaveInstallRoot(root)) return;

        // The ACL check is advisory. A slow or unreadable ACL must not prevent saving or resetting.
        bool? shared = await Task.Run(() => CheckSharedFileAccess(root));
        if (InstallDirectoryPolicy.Root != root) return;
        _installRootWarning = shared switch
        {
            true => CoreTools.Translate("Other users may be able to modify installed files in this folder. Choose a private folder, especially for apps that run as administrator."),
            null => CoreTools.Translate("Could not check this folder's permissions. Make sure only you and administrators can modify installed files."),
            false => "",
        };
        if (InstallLocationError.Length == 0) InstallLocationError = _installRootWarning;
    }

    private static bool? CheckSharedFileAccess(string root)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return GrantsSharedFileWrite(new DirectoryInfo(root).GetAccessControl(AccessControlSections.Access));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                                   or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            Logger.Warn(ex);
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static bool GrantsSharedFileWrite(DirectorySecurity security)
    {
        // Inherit-only ACEs can be stored with GENERIC_WRITE or GENERIC_ALL instead of mapped file rights.
        const FileSystemRights genericWriteOrAll = (FileSystemRights)0x50000000;
        const FileSystemRights modify = genericWriteOrAll | FileSystemRights.WriteData | FileSystemRights.AppendData
            | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow
                || (rule.InheritanceFlags & InheritanceFlags.ObjectInherit) == 0
                || (rule.FileSystemRights & modify) == 0) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (sid.IsWellKnown(WellKnownSidType.WorldSid) || sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid)
                || sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid)) return true;
        }
        return false;
    }

    [RelayCommand]
    private void ResetInstallRoot() => SaveInstallRoot("");

    private bool SaveInstallRoot(string root)
    {
        if (!SaveLocationSetting(CoreSettings.K.DefaultPackageInstallRoot, root)) return false;
        OnPropertyChanged(nameof(HasInstallRoot));
        OnPropertyChanged(nameof(InstallRootLabel));
        OnPropertyChanged(nameof(InstallPreview));
        AccessibilityAnnouncementService.Announce(HasInstallRoot
            ? CoreTools.Translate("Installation root folder set to {0}.", root)
            : CoreTools.Translate("Installation root folder reset."));
        return true;
    }

    partial void OnInstallRulesChanged(string value) => InstallRulesStatus = "";

    [RelayCommand]
    private void SaveInstallRules()
    {
        if (!IsWindows) return;
        string rules = InstallRules ?? "";
        try
        {
            InstallDirectoryPolicy.ValidateRules(rules);
            InstallRulesFailed = !CoreSettings.TrySetValue(CoreSettings.K.PackageInstallRules, rules);
            InstallRulesStatus = InstallRulesFailed ? SaveError : CoreTools.Translate("Install rules saved.");
        }
        catch (InvalidDataException ex)
        {
            InstallRulesFailed = true;
            InstallRulesStatus = ex.Message;
        }
        AccessibilityAnnouncementService.Announce(InstallRulesStatus,
            InstallRulesFailed ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
    }

    [RelayCommand]
    private static void UpdateMaxOperations()
    {
        if (int.TryParse(CoreSettings.GetValue(CoreSettings.K.ParallelOperationCount), out int value))
            AbstractOperation.MAX_OPERATIONS = value;
    }

    [RelayCommand]
    private void ShowRestartRequired() => RestartRequired?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void NavigateToUpdates() => NavigationRequested?.Invoke(this, typeof(Updates));

    [RelayCommand]
    private void NavigateToAdministrator() => NavigationRequested?.Invoke(this, typeof(Administrator));
}
