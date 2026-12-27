using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager.Classes;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.Tui.Views.Dialogs;

namespace UniGetUI.Tui.Infrastructure;

/// <summary>
/// Bundle create / open / save / install / script logic, ported from the desktop
/// <c>PackageBundlesPage</c>. The in-memory bundle is owned by <see cref="PackageBundlesLoader.Instance"/>;
/// this type serializes around it and tracks whether the bundle has unsaved changes.
/// </summary>
internal static class TuiBundleService
{
    private static bool _hasUnsavedChanges;

    public static event Action? UnsavedChangesStateChanged;

    public static bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        set
        {
            if (_hasUnsavedChanges == value) return;
            _hasUnsavedChanges = value;
            UnsavedChangesStateChanged?.Invoke();
        }
    }

    public static BundleFormatType DetectFormat(string path) => path.Split('.')[^1].ToLowerInvariant() switch
    {
        "yaml" or "yml" => BundleFormatType.YAML,
        "xml" => BundleFormatType.XML,
        "json" => BundleFormatType.JSON,
        _ => BundleFormatType.UBUNDLE,
    };

    public static Task<string> CreateBundleJsonAsync(IReadOnlyList<IPackage> unsortedPackages)
        => BundlePolicy.ExportAsync(unsortedPackages);

    /// <summary>Saves the current bundle (all its packages) to <paramref name="path"/>.</summary>
    public static async Task SaveAsync(string path)
    {
        string json = await CreateBundleJsonAsync(PackageBundlesLoader.Instance.Packages);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllTextAsync(path, json);
        HasUnsavedChanges = false;
    }

    public static void Clear()
    {
        PackageBundlesLoader.Instance.ClearPackages();
        HasUnsavedChanges = false;
    }

    /// <summary>
    /// Replaces the bundle with the file's contents only after the security report is acknowledged.
    /// </summary>
    public static async Task<(int Count, bool Imported)> OpenFileAsync(
        string path, Func<BundleReport, Task<bool>> acknowledge)
    {
        string content = await File.ReadAllTextAsync(path);
        var result = await AddFromStringAsync(content, DetectFormat(path), acknowledge, replaceExisting: true);
        return result;
    }

    public static async Task<(int Count, bool Imported)> AddFromStringAsync(
        string content, BundleFormatType format, Func<BundleReport, Task<bool>> acknowledge, bool replaceExisting = false)
    {
        var bundle = await BundlePolicy.ParseAsync(content, format);

        if ((int)(bundle.export_version * 10) != (int)(SerializableBundle.ExpectedVersion * 10))
            Logger.Warn($"Bundle uses schema version {bundle.export_version}, expected {SerializableBundle.ExpectedVersion}.");

        var (packages, report) = BundlePolicy.Import(bundle, TuiEngine.Managers);

        BundleImportFilter.LogReport(report, "TUI bundle import");
        if (!report.IsEmpty && !await acknowledge(report))
        {
            Logger.Warn("The bundle import was discarded by the user after the security report");
            return (0, false);
        }

        if (report.HasHighSeverityFindings)
            Logger.Warn("The user accepted a bundle carrying high-severity security findings");

        if (replaceExisting)
        {
            PackageBundlesLoader.Instance.ClearPackages();
            HasUnsavedChanges = false;
        }
        await PackageBundlesLoader.Instance.AddPackagesAsync(packages);
        return (packages.Count, true);
    }

    public static string DescribeReport(BundleReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(report.HasHighSeverityFindings
            ? CoreTools.Translate("This bundle changes how packages are installed")
            : CoreTools.Translate("Some packages use non-default install settings"));
        sb.AppendLine();
        foreach (var package in report.Contents.Values.OrderByDescending(p => p.HasHighSeverityFindings)
                     .ThenBy(p => p.Subject.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var subject = package.Subject;
            sb.AppendLine($"{subject.DisplayName} ({subject.Id}, {subject.ManagerName}, {subject.Source})");
            foreach (BundleReportEntry entry in package.Entries.OrderByDescending(e => e.Severity))
                sb.AppendLine($"  {(entry.Severity is BundleReportSeverity.High ? "[HIGH]" : "[info]")} "
                    + $"{(entry.Allowed ? "[kept]" : "[removed]")} {CoreTools.Translate(entry.Label)}: {entry.Value}");
        }

        return sb.ToString();
    }

    public static async Task<bool> ReviewReportAsync(BundleReport report)
    {
        await TuiPrompts.ShowTextAsync(CoreTools.Translate("Bundle security report"), DescribeReport(report));
        return !report.HasHighSeverityFindings
            || await TuiModal.ShowAsync(new MessageDialog(
                CoreTools.Translate("Bundle security report"),
                CoreTools.Translate("This bundle changes how packages are installed"),
                [CoreTools.Translate("Import anyway"), CoreTools.Translate("Cancel")],
                defaultButton: 1)) is 0;
    }

    public static async Task AddPackagesAsync(IReadOnlyList<IPackage> packages)
    {
        await PackageBundlesLoader.Instance.AddPackagesAsync(packages);
        HasUnsavedChanges = true;
    }

    public static void Remove(IEnumerable<IPackage> packages)
    {
        PackageBundlesLoader.Instance.RemoveRange(packages.ToList());
        HasUnsavedChanges = true;
    }

    /// <summary>Packages that the bundle's install action should act on.</summary>
    public static IReadOnlyList<IPackage> InstallTargets(IEnumerable<IPackage> packages)
        => Settings.Get(Settings.K.InstallInstalledPackagesBundlesPage)
            ? packages.ToList()
            : packages.Where(p => p.Tag is not PackageTag.AlreadyInstalled).ToList();

    /// <summary>Registers each compatible bundle entry and installs it. Returns the number started.</summary>
    public static async Task<int> InstallAsync(IReadOnlyList<IPackage> packages, bool? elevated = null,
        bool? interactive = null, bool? skipHash = null)
    {
        var plan = await BundlePolicy.PreflightAsync(
            packages, elevated: elevated, interactive: interactive, noIntegrity: skipHash);
        if (plan.Count == 0) return 0;
        bool previewPaths = InstallDirectoryPolicy.Root.Length > 0
            && (plan.Count > 1 || plan[0].TargetDirectory.Length > 0);
        if ((previewPaths || plan.Any(entry => !entry.CanInstall)) && !await ConfirmInstallationAsync(plan))
            return 0;

        int started = 0;
        foreach (var entry in plan)
        {
            if (!entry.CanInstall || entry.Package is not ImportedPackage imported) continue;
            if (PackageOperation.HasPendingOperation(imported, OperationType.Install)) continue;
            var registered = await imported.RegisterAndGetPackageAsync();
            if (TuiPackageActions.StartInstall(registered, entry.Options!)) started++;
        }

        return started;
    }

    private static async Task<bool> ConfirmInstallationAsync(IReadOnlyList<BundleInstallEntry> plan)
    {
        bool canInstall = plan.Any(entry => entry.CanInstall);
        var text = new StringBuilder();
        if (canInstall && plan.Any(entry => !entry.CanInstall))
            text.AppendLine(CoreTools.Translate("Packages with errors will be skipped.")).AppendLine();
        foreach (var entry in plan.OrderBy(entry => entry.CanInstall))
        {
            text.AppendLine($"{entry.Package.Id} ({entry.Package.Source.AsString_DisplayName})");
            if (entry.Options?.Version is { Length: > 0 } version) text.AppendLine(version);
            if (entry.TargetDirectory.Length > 0) text.AppendLine(entry.TargetDirectory);
            if (!entry.CanInstall) text.AppendLine(entry.Error);
            text.AppendLine();
        }

        if (!canInstall)
        {
            await TuiPrompts.ShowTextAsync(CoreTools.Translate("No packages can be installed."), text.ToString());
            return false;
        }

        TextViewerDialog? preview = null;
        preview = new TextViewerDialog(CoreTools.Translate("Bundle installation preview"), text.ToString(),
            [(CoreTools.Translate("Install"), () => preview!.Close(true))]);
        return await TuiModal.ShowAsync(preview) is true;
    }

    public static IPackage DeserializePackage(SerializablePackage raw)
        => BundlePolicy.DeserializePackage(raw, TuiEngine.Managers);

    /// <summary>Writes a PowerShell script that installs the bundle's packages outside UniGetUI.</summary>
    public static async Task<int> CreateInstallScriptAsync(string path)
    {
        var plan = BundleInstallScript.Plan(
            PackageBundlesLoader.Instance.Packages, Settings.Get(Settings.K.KillProcessesThatRefuseToDie));

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllTextAsync(path, GenerateScript(plan));
        return plan.Names.Count;
    }

    private static string GenerateScript(BundleInstallScriptPlan plan)
    {
        string unsupportedHead = BundleInstallScript.ManualInstallBlock(plan, afterRunning: false);
        string unsupportedTail = BundleInstallScript.ManualInstallBlock(plan, afterRunning: true);
        string list = string.Join('\n', plan.Names.Select(x => $"Write-Host {CoreTools.EscapePowerShellSingleQuoted($"  - {x}")}"));
        string commandArray = string.Join(",\n    ", plan.Commands.Select(x => $"'{CoreTools.EscapePowerShellSingleQuotedContent(x)}'"));
        return $$"""
            Clear-Host
            Write-Host ""
            Write-Host "========================================================"
            Write-Host "          UniGetUI Package Installer Script"
            Write-Host "        Created with UniGetUI Version {{CoreData.VersionName}}"
            Write-Host "========================================================"
            Write-Host ""
            Write-Host "NOTES:" -ForegroundColor Yellow
            Write-Host "  - The install process will not be as reliable as importing a bundle with UniGetUI. Expect issues and errors." -ForegroundColor Yellow
            Write-Host "  - Packages will be installed with the install options specified at the time of creation of this script." -ForegroundColor Yellow
            Write-Host "  - You can skip confirmation prompts by running this script with the parameter `/DisablePausePrompts` " -ForegroundColor Yellow
            Write-Host ""
            if ($args[0] -ne "/DisablePausePrompts") { pause }
            Write-Host "This script will attempt to install the following packages:"
            {{list}}
            Write-Host ""
            {{unsupportedHead}}
            if ($args[0] -ne "/DisablePausePrompts") { pause }
            Clear-Host

            $success_count=0
            $failure_count=0
            $commands_run=0

            $commands= @(
                {{commandArray}}
            )

            foreach ($command in $commands) {
                {{BundleInstallScript.RefreshPathCommand}}
                Write-Host "Running: $command" -ForegroundColor Yellow
                cmd.exe /C $command
                if ($LASTEXITCODE -eq 0) {
                    Write-Host "[  OK  ] $command" -ForegroundColor Green
                    $success_count++
                }
                else {
                    Write-Host "[ FAIL ] $command" -ForegroundColor Red
                    $failure_count++
                }
                $commands_run++
            }

            Write-Host "Total commands run: $commands_run  Successful: $success_count  Failed: $failure_count"
            {{unsupportedTail}}
            if ($args[0] -ne "/DisablePausePrompts") { pause }
            exit $failure_count
            """;
    }
}
