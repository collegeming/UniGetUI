using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
#if WINDOWS
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Managers.ScoopManager;
using UniGetUI.PackageEngine.PackageClasses;
#endif
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageOperations;
using UniGetUI.Tui.FakeData;
using UniGetUI.Tui.Views.Dialogs;

namespace UniGetUI.Tui.Infrastructure;

internal enum ScoopMaintenanceTask
{
    Install,
    Uninstall,
    Cleanup,
}

/// <summary>
/// The TUI confirms Scoop maintenance in its own dialogs, streams output to the Operations page and
/// re-detects Scoop in place. Installation uses the same PowerShell script as the desktop app.
/// </summary>
internal static class TuiScoopMaintenance
{
    public static async Task RunAsync(ScoopMaintenanceTask task)
    {
        string root = "";
#if WINDOWS
        if (OperatingSystem.IsWindows() && task is ScoopMaintenanceTask.Install && !TuiEngine.IsFakeData)
            root = InstallDirectoryPolicy.Root;
#endif
        bool confirmed = task switch
        {
            ScoopMaintenanceTask.Install => await TuiPrompts.ConfirmAsync(CoreTools.Translate("Install Scoop"),
                CoreTools.Translate("This will install Scoop and its dependencies (git and scoop-search). It also sets the PowerShell execution policy to RemoteSigned for your user, which Scoop requires.")
                + (root.Length == 0 ? "" : "\n\n" + CoreTools.Translate("Download and install Scoop. Requires administrator rights."))
                + "\n\n" + CoreTools.Translate("Do you want to continue?"),
                CoreTools.Translate("Install"), CoreTools.Translate("Cancel")),
            ScoopMaintenanceTask.Uninstall =>
                await TuiPrompts.ConfirmAsync(CoreTools.Translate("Uninstall Scoop"),
                    CoreTools.Translate("Removing Scoop implies removing all Scoop installed packages, buckets and preferences, and might also erase valuable user data related to the affected packages."),
                    CoreTools.Translate("Continue"), CoreTools.Translate("Cancel"))
                && await TuiPrompts.ConfirmAsync(CoreTools.Translate("Uninstall Scoop"),
                    CoreTools.Translate("ALL YOUR SCOOP PACKAGES WILL BE PERMANENTLY DELETED."),
                    CoreTools.Translate("Uninstall Scoop"), CoreTools.Translate("Cancel")),
            _ => await TuiPrompts.ConfirmAsync(CoreTools.Translate("Run cleanup and clear cache"),
                CoreTools.Translate("This will clean the Scoop cache and remove older versions of Scoop apps."),
                CoreTools.Translate("Continue"), CoreTools.Translate("Cancel")),
        };
        if (!confirmed) return;

        var operation = new ScoopMaintenanceOperation(task, root);
        if (task is not ScoopMaintenanceTask.Cleanup)
            operation.OperationSucceeded += (_, _) => _ = Task.Run(RedetectScoop);
        TuiOperationRegistry.Start(operation);
        TuiShell.Navigate(TuiPageIds.Operations);
    }

    /// <summary>After Scoop is installed or removed, find it again and reload the package lists.</summary>
    private static void RedetectScoop()
    {
        try
        {
            TuiEngine.FindManager("Scoop")?.Initialize();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }

        _ = InstalledPackagesLoader.Instance.ReloadPackages();
        _ = UpgradablePackagesLoader.Instance.ReloadPackages();
        TuiShell.InvalidatePages(TuiPageIds.Managers);
    }
}

/// <summary>A Scoop maintenance command run as a regular operation, so its output streams into the Operations page.</summary>
internal sealed class ScoopMaintenanceOperation : AbstractProcessOperation
{
#if WINDOWS
    internal static string[] GetInstallArguments(string root) =>
    [
        "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
        Path.Join(CoreData.UniGetUIExecutableDirectory, "Assets", "Utilities", "install_scoop.ps1"),
        "-SetUserExecutionPolicy", .. Scoop.GetInstallerArguments(root),
    ];
#endif

    // The desktop app's uninstall_scoop.cmd.
    private const string UninstallScript = """
        Write-Output "Uninstalling scoop..."
        scoop uninstall -p scoop
        if ($?) { exit 0 } else { exit 1 }
        """;

    // The desktop app's scoop_cleanup.cmd, which reports success whatever the individual commands return.
    private const string CleanupScript = """
        Write-Output "Cleaning Scoop cache..."
        scoop cleanup --all
        scoop cleanup --all --global
        scoop cache rm --all
        Write-Output "Done!"
        exit 0
        """;

    private readonly ScoopMaintenanceTask _task;
    private readonly string _root;

    public ScoopMaintenanceOperation(ScoopMaintenanceTask task, string root)
        : base(queue_enabled: true)
    {
        _task = task;
        _root = root;
        string title = task switch
        {
            ScoopMaintenanceTask.Install => CoreTools.Translate("Install Scoop"),
            ScoopMaintenanceTask.Uninstall => CoreTools.Translate("Uninstall Scoop"),
            _ => CoreTools.Translate("Run cleanup and clear cache"),
        };
        Metadata.Title = title;
        Metadata.OperationInformation = "Scoop maintenance: " + task;
        Metadata.Status = title + "…";
        Metadata.SuccessTitle = title;
        Metadata.SuccessMessage = CoreTools.Translate("The operation completed successfully");
        Metadata.FailureTitle = title;
        Metadata.FailureMessage = CoreTools.Translate("The operation failed. See its output for details.");
    }

    public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("ms-appx:///Assets/Images/scoop.png"));

    protected override void ApplyRetryAction(string retryMode)
    {
        // A plain retry runs the same commands again.
    }

    protected override void PrepareProcessStartInfo()
    {
        if (FakeDataEnvironment.Current is { } env)
        {
            // Fake data: the sandboxed fake package manager only prints what it would do.
            process.StartInfo.FileName = env.FakeCliPath;
            SetArgumentVector([.. env.FakeCliPrefixArgs, FakePackageManagerProcess.PmFlag, "--state", env.StatePath, "Scoop", "scoop-maintenance",
                "--task", _task.ToString().ToLowerInvariant()]);
            return;
        }

        process.StartInfo.FileName = CoreData.PowerShell5;
        if (_task is ScoopMaintenanceTask.Install)
        {
#if WINDOWS
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException();

            var manager = TuiEngine.FindManager("Scoop");
            if (manager is not null && (manager.Status.Found || manager.HasExecutable()))
                throw new OperationPreconditionException(CoreTools.Translate("Scoop is already installed."));

            if (_root.Length != 0 && Settings.Get(Settings.K.ProhibitElevation))
                throw new OperationPreconditionException(CoreTools.Translate(
                    "{0} asks for administrator rights on its own to finish this operation, and elevation is prohibited in UniGetUI's settings.", "Scoop"));

            string[] arguments = GetInstallArguments(_root);
            // -RunAsAdmin only permits an elevated bootstrapper; it does not request elevation.
            if (_root.Length != 0 && !CoreTools.IsAdministrator())
            {
                process.StartInfo.FileName = CoreData.ElevatorPath;
                SetArgumentVector([.. ElevatorArgumentPrefix(), CoreData.PowerShell5, .. arguments]);
            }
            else
            {
                SetArgumentVector(arguments);
            }
            return;
#else
            throw new PlatformNotSupportedException();
#endif
        }

        // Uninstall and cleanup only use fixed text with no parameters.
        string script = _task is ScoopMaintenanceTask.Uninstall ? UninstallScript : CleanupScript;
        SetArgumentVector(["-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script))]);
    }

    protected override Task<OperationVeredict> GetProcessVeredict(int ReturnCode, List<string> Output)
        => Task.FromResult(ReturnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure);
}
