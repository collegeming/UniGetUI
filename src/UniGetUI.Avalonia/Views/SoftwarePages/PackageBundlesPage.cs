using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.Avalonia.Views.DialogPages;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.Interface.Telemetry;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Classes.Manager.Classes;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Avalonia.Views.Pages;

public class PackageBundlesPage : AbstractPackagesPage
{
    // Context-menu items whose enabled state depends on the focused package
    private MenuItem? _menuInstall;
    private MenuItem? _menuInstallOptions;
    private MenuItem? _menuAsAdmin;
    private MenuItem? _menuInteractive;
    private MenuItem? _menuSkipHash;
    private MenuItem? _menuDownloadInstaller;
    private MenuItem? _menuDetails;

    private readonly PackageBundlesLoader _loader;

    private bool _hasUnsavedChanges;
    public bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        private set
        {
            _hasUnsavedChanges = value;
            UnsavedChangesStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public event EventHandler? UnsavedChangesStateChanged;

    public bool HasChangesToLose => _loader.Any() && HasUnsavedChanges;

    public PackageBundlesPage() : base(new PackagesPageData
    {
        PageName = "SoftwarePages.PackageBundlesPage",
        PageTitle = CoreTools.Translate("Package Bundles"),
        IconName = "PackagesBundle",
        PageRole = OperationType.Install,
        Loader = PackageBundlesLoader.Instance!,
        MegaQueryBlockEnabled = false,
        DisableSuggestedResultsRadio = true,
        PackagesAreCheckedByDefault = false,
        ShowLastLoadTime = false,
        DisableAutomaticPackageLoadOnStart = true,
        DisableFilterOnQueryChange = false,
        DisableReload = true,
        NoPackages_BackgroundText = CoreTools.Translate("Add packages or open an existing package bundle"),
        NoPackages_ImagePath = "avares://UniGetUI/Assets/Images/Empty_inbox.png",
        NoPackages_SourcesText = CoreTools.Translate("Add packages to start"),
        NoPackages_SubtitleText_Base = CoreTools.Translate("The current bundle has no packages. Add some packages to get started"),
        MainSubtitle_StillLoading = CoreTools.Translate("Loading packages"),
        NoMatches_BackgroundText = CoreTools.Translate("No results were found matching the input criteria"),
    })
    {
        _loader = PackageBundlesLoader.Instance!;
        _loader.PackagesChanged += (_, _) => HasUnsavedChanges = true;
    }

    // ─── Toolbar ──────────────────────────────────────────────────────────────
    protected override void GenerateToolBar(PackagesPageViewModel vm)
    {
        var installAsAdmin = new MenuItem { Header = CoreTools.Translate("Install as administrator"), IsVisible = OperatingSystem.IsWindows() };
        var installInteractive = new MenuItem { Header = CoreTools.Translate("Interactive installation") };
        var installSkipHash = new MenuItem { Header = CoreTools.Translate("Skip integrity checks") };
        var downloadInstallers = new MenuItem { Header = CoreTools.Translate("Download selected installers") };

        SetMainButton("download", CoreTools.Translate("Install selection"), () =>
            _ = ImportAndInstallPackage(GetCheckedNonInstalledPackages(vm)));

        EnableMainButtonWhenPackagesChecked();
        SetMainButtonDropdown(new MenuFlyout
        {
            Items = { installAsAdmin, installInteractive, installSkipHash, new Separator(), downloadInstallers },
        });

        installAsAdmin.Click += (_, _) => _ = ImportAndInstallPackage(GetCheckedNonInstalledPackages(vm), elevated: true);
        installInteractive.Click += (_, _) => _ = ImportAndInstallPackage(GetCheckedNonInstalledPackages(vm), interactive: true);
        installSkipHash.Click += (_, _) => _ = ImportAndInstallPackage(GetCheckedNonInstalledPackages(vm), skiphash: true);
        downloadInstallers.Click += (_, _) => _ = AvaloniaPackageOperationHelper.DownloadSelectedAsync(
            GetCheckedNonInstalledPackages(vm), TEL_InstallReferral.FROM_BUNDLE);

        ViewModel.AddToolbarSeparator();
        ViewModel.AddToolbarButton("add_to", CoreTools.Translate("New"),
            () => _ = AskForNewBundle());
        ViewModel.AddToolbarButton("open_folder", CoreTools.Translate("Open"),
            () => _ = AskOpenFromFile());
        ViewModel.AddToolbarButton("save_as", CoreTools.Translate("Save as"),
            () => _ = SaveFile());
        ViewModel.AddToolbarButton("console", CoreTools.Translate("Create .ps1 script"),
            () => _ = CreateBatchScriptAsync());
        ViewModel.AddToolbarSeparator();
        EnableWhen(ViewModel.AddToolbarButton("delete", CoreTools.Translate("Remove selection from bundle"), () =>
        {
            HasUnsavedChanges = true;
            _loader.RemoveRange(vm.FilteredPackages.GetCheckedPackages());
        }), () => HasCheckedPackages);
        ViewModel.AddToolbarSeparator();
        EnableWhen(ViewModel.AddToolbarButton("info_round", CoreTools.Translate("Package details"),
            () => _ = ShowDetailsForPackage(SelectedItem), showLabel: false), () => HasSelectedItem);
    }

    private static IReadOnlyList<IPackage> GetCheckedNonInstalledPackages(PackagesPageViewModel vm)
    {
        if (Settings.Get(Settings.K.InstallInstalledPackagesBundlesPage))
            return vm.FilteredPackages.GetCheckedPackages();

        return vm.FilteredPackages.GetCheckedPackages()
            .Where(p => p.Tag is not PackageTag.AlreadyInstalled)
            .ToList();
    }

    // ─── Context menu ─────────────────────────────────────────────────────────
    protected override ContextMenu? GenerateContextMenu()
    {
        _menuInstall = new MenuItem { Header = ShortcutHeader(CoreTools.Translate("Install"), MainActionShortcut), Icon = LoadMenuIcon("download") };
        _menuInstall.Click += (_, _) => _ = ImportAndInstallPackage(SelectedItem is { } p ? [p] : []);

        _menuInstallOptions = new MenuItem { Header = ShortcutHeader(CoreTools.Translate("Install options"), OptionsShortcut), Icon = LoadMenuIcon("options") };
        _menuInstallOptions.Click += (_, _) =>
        {
            if (SelectedItem is ImportedPackage imported)
            {
                HasUnsavedChanges = true;
                _ = ShowInstallationOptionsForPackage(imported);
            }
        };

        _menuAsAdmin = new MenuItem { Header = CoreTools.Translate("Install as administrator"), Icon = LoadMenuIcon("uac"), IsVisible = OperatingSystem.IsWindows() };
        _menuAsAdmin.Click += (_, _) => _ = ImportAndInstallPackage(SelectedItem is { } p ? [p] : [], elevated: true);

        _menuInteractive = new MenuItem { Header = CoreTools.Translate("Interactive installation"), Icon = LoadMenuIcon("interactive") };
        _menuInteractive.Click += (_, _) => _ = ImportAndInstallPackage(SelectedItem is { } p ? [p] : [], interactive: true);

        _menuSkipHash = new MenuItem { Header = CoreTools.Translate("Skip hash checks"), Icon = LoadMenuIcon("checksum") };
        _menuSkipHash.Click += (_, _) => _ = ImportAndInstallPackage(SelectedItem is { } p ? [p] : [], skiphash: true);

        _menuDownloadInstaller = new MenuItem { Header = CoreTools.Translate("Download installer"), Icon = LoadMenuIcon("download") };
        _menuDownloadInstaller.Click += (_, _) => _ = AvaloniaPackageOperationHelper.AskLocationAndDownloadAsync(
            SelectedItem, TEL_InstallReferral.FROM_BUNDLE);

        var menuRemoveFromList = new MenuItem { Header = CoreTools.Translate("Remove from list"), Icon = LoadMenuIcon("delete") };
        menuRemoveFromList.Click += (_, _) =>
        {
            if (SelectedItem is { } pkg)
            {
                HasUnsavedChanges = true;
                _loader.Remove(pkg);
            }
        };

        _menuDetails = new MenuItem { Header = ShortcutHeader(CoreTools.Translate("Package details"), DetailsShortcut), Icon = LoadMenuIcon("info_round") };
        _menuDetails.Click += (_, _) => _ = ShowDetailsForPackage(SelectedItem);

        var menu = new ContextMenu();
        menu.Items.Add(_menuInstall);
        menu.Items.Add(new Separator());
        menu.Items.Add(_menuInstallOptions);
        menu.Items.Add(new Separator());
        menu.Items.Add(_menuAsAdmin);
        menu.Items.Add(_menuInteractive);
        menu.Items.Add(_menuSkipHash);
        menu.Items.Add(_menuDownloadInstaller);
        menu.Items.Add(new Separator());
        menu.Items.Add(menuRemoveFromList);
        menu.Items.Add(new Separator());
        menu.Items.Add(_menuDetails);
        return menu;
    }

    protected override void WhenShowingContextMenu(IPackage package)
    {
        if (_menuInstall is null || _menuInstallOptions is null || _menuAsAdmin is null
            || _menuInteractive is null || _menuSkipHash is null || _menuDownloadInstaller is null
            || _menuDetails is null)
        {
            Logger.Warn("Context menu items are null on PackageBundlesPage");
            return;
        }

        bool isValid = package is not InvalidImportedPackage;
        var caps = package.Manager.Capabilities;

        _menuInstall.IsEnabled = isValid;
        _menuInstallOptions.IsEnabled = isValid;
        // Options the manager cannot honor are hidden rather than left greyed out.
        _menuAsAdmin.IsVisible = _menuAsAdmin.IsEnabled = isValid && caps.CanRunAsAdmin;
        _menuInteractive.IsVisible = _menuInteractive.IsEnabled = isValid && caps.CanRunInteractively;
        _menuSkipHash.IsVisible = _menuSkipHash.IsEnabled = isValid && caps.CanSkipIntegrityChecks;
        _menuDownloadInstaller.IsEnabled = isValid && caps.CanDownloadInstaller;
        _menuDetails.IsEnabled = isValid;
    }

    // ─── Abstract action overrides ────────────────────────────────────────────
    protected override void PerformMainPackageAction(IPackage? package)
    {
        if (package is null) return;
        _ = ImportAndInstallPackage([package]);
    }

    protected override async Task ShowDetailsForPackage(IPackage? package)
    {
        if (package is null || package is InvalidImportedPackage) return;
        if (GetMainWindow() is not { } win) return;

        var dialog = new PackageDetailsWindow(
            package, OperationType.None, TEL_InstallReferral.FROM_BUNDLE);
        await dialog.ShowDialog(win);

        if (dialog.ShouldProceedWithOperation)
            _ = ImportAndInstallPackage([package]);
    }

    protected override async Task ShowInstallationOptionsForPackage(IPackage? package)
    {
        if (package is not ImportedPackage imported) return;
        if (GetMainWindow() is not { } win) return;

        var opts = imported.installation_options;
        var dialog = new InstallOptionsWindow(imported, OperationType.Install, opts);
        await dialog.ShowDialog(win);

        if (dialog.ShouldProceedWithOperation)
            _ = ImportAndInstallPackage([imported]);
    }

    // ─── Bundle operations ────────────────────────────────────────────────────
    public async Task<bool> AskForNewBundle()
    {
        if (!await ConfirmDiscardingCurrentBundle())
            return false;

        ClearCurrentBundle();
        return true;
    }

    private async Task<bool> ConfirmDiscardingCurrentBundle()
        => !HasChangesToLose || await AskLoseChanges();

    private void ClearCurrentBundle()
    {
        _loader.ClearPackages();
        HasUnsavedChanges = false;
    }

    public async Task ImportAndInstallPackage(
        IReadOnlyList<IPackage> packages,
        bool? elevated = null,
        bool? interactive = null,
        bool? skiphash = null)
    {
        var plan = await BundlePolicy.PreflightAsync(
            packages, elevated: elevated, interactive: interactive, noIntegrity: skiphash);
        if (plan.Count == 0) return;
        if ((plan.Count > 1 || !plan[0].CanInstall || plan[0].TargetDirectory.Length > 0)
            && !await ConfirmInstallation(plan)) return;

        foreach (var entry in plan)
        {
            if (!entry.CanInstall || entry.Package is not ImportedPackage imported) continue;
            if (PackageOperation.HasPendingOperation(imported, OperationType.Install)) continue;
            Logger.ImportantInfo($"Registering package {imported.Id} from manager {imported.Source.AsString}");
            var pkg = await imported.RegisterAndGetPackageAsync();
            var op = new InstallPackageOperation(pkg, entry.Options!);
            op.OperationSucceeded += (_, _) => TelemetryHandler.InstallPackage(pkg, TEL_OP_RESULT.SUCCESS, TEL_InstallReferral.FROM_BUNDLE);
            op.OperationFailed += (_, _) => TelemetryHandler.InstallPackage(pkg, TEL_OP_RESULT.FAILED, TEL_InstallReferral.FROM_BUNDLE);
            AvaloniaOperationRegistry.Add(op);
            _ = op.MainThread();
        }
    }

    private static async Task<bool> ConfirmInstallation(IReadOnlyList<BundleInstallEntry> plan)
    {
        if (GetMainWindow() is not { } owner) return false;
        bool canInstall = plan.Any(entry => entry.CanInstall);
        string text = string.Join("\n\n", plan.OrderBy(entry => entry.CanInstall).Select(entry =>
        {
            var package = entry.Package;
            string id = $"{package.Id} ({package.Source.AsString_DisplayName})";
            if (entry.Options?.Version is { Length: > 0 } version) id += $"   {version}";
            if (entry.TargetDirectory.Length > 0) id += $"\n{entry.TargetDirectory}";
            return entry.CanInstall ? id : $"{id}\n{entry.Error}";
        }));
        if (canInstall && plan.Any(entry => !entry.CanInstall))
            text = CoreTools.Translate("Packages with errors will be skipped.") + "\n\n" + text;
        var body = new ScrollViewer
        {
            MaxHeight = 360,
            Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
        };
        var dialog = new ImmersiveConfirmationDialog(
            canInstall ? CoreTools.Translate("Bundle installation preview") : CoreTools.Translate("No packages can be installed."),
            body, canInstall ? CoreTools.Translate("Install") : CoreTools.Translate("OK"), CoreTools.Translate("Cancel"))
        { FocusPrimaryButton = false, MaxWidth = 640 };
        await dialog.ShowDialog(owner);
        return canInstall && dialog.Result is true;
    }

    public async Task OpenFromFile(string file)
    {
        try
        {
            var formatType = file.Split('.')[^1].ToLower() switch
            {
                "yaml" => BundleFormatType.YAML,
                "xml" => BundleFormatType.XML,
                "json" => BundleFormatType.JSON,
                _ => BundleFormatType.UBUNDLE,
            };

            string fileContent = await File.ReadAllTextAsync(file);
            await OpenFromString(fileContent, formatType, file, null);
        }
        catch (Exception ex)
        {
            Logger.Error("An error occurred while attempting to open a bundle");
            Logger.Error(ex);
            if (GetMainWindow() is { } win)
                await ShowErrorDialog(win,
                    CoreTools.Translate("The package bundle is not valid"),
                    CoreTools.Translate("The bundle you are trying to load appears to be invalid. Please check the file and try again.")
                    + "\n\n" + ex.Message);
        }
    }

    public async Task OpenFromString(string payload, BundleFormatType format, string source, int? _loadingId = null)
    {
        if (!await ConfirmDiscardingCurrentBundle()) return;

        var (openVersion, report, imported) = await AddFromBundle(
            payload, format, ShowBundleSecurityReport, replaceExisting: true, source: source);
        if (!imported) return;

        TelemetryHandler.ImportBundle(format);
        HasUnsavedChanges = false;

        if ((int)(openVersion * 10) != (int)(SerializableBundle.ExpectedVersion * 10))
            Logger.Warn($"Bundle \"{source}\" uses schema version {openVersion}, expected {SerializableBundle.ExpectedVersion}.");
    }

    /// <summary>Compatibility overload matching the legacy stub signature.</summary>
    public Task OpenFromString(string payload, object format, string source, int loadingId)
        => OpenFromString(payload,
            format is BundleFormatType f ? f : BundleFormatType.UBUNDLE,
            source, (int?)loadingId);

    public async Task AskOpenFromFile()
    {
        if (GetMainWindow() is not { } win) return;

        var files = await NativePickerTracker.Track(win.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Package bundles") { Patterns = ["*.ubundle", "*.json", "*.yaml", "*.xml"] },
                new FilePickerFileType("All files")       { Patterns = ["*"] },
            ],
        }));

        if (files is not [{ } file]) return;
        var path = file.TryGetLocalPath();
        if (path is null) return;

        await OpenFromFile(path);
    }

    public async Task SaveFile()
    {
        if (GetMainWindow() is not { } win) return;

        var versions = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                CoreTools.Translate("Keep package version settings"),
                CoreTools.Translate("Latest stable version"),
                CoreTools.Translate("Pin current version"),
            },
            SelectedIndex = 0,
        };
        AutomationProperties.SetName(versions, CoreTools.Translate("Version to install:"));
        var keepPaths = new CheckBox
        {
            Content = CoreTools.Translate("Keep absolute installation paths"),
            IsChecked = InstallDirectoryPolicy.Root.Length == 0,
        };
        var body = new StackPanel { Spacing = 8, Children = { versions } };
        if (_loader.Packages.Any(p => p is ImportedPackage && InstallDirectoryPolicy.Supports(p.Manager.Id)))
        {
            body.Children.Add(keepPaths);
            body.Children.Add(new TextBlock
            {
                Text = CoreTools.Translate("For WinGet, GitHub and Chocolatey, save only the folder name to use the destination device’s installation root."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.85,
            });
        }
        var dialog = new ImmersiveConfirmationDialog(CoreTools.Translate("Package bundle"), body,
            CoreTools.Translate("Save as"), CoreTools.Translate("Cancel"));
        await dialog.ShowDialog(win);
        if (dialog.Result is not true) return;

        var file = await NativePickerTracker.Track(win.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = CoreTools.Translate("Package bundle") + ".ubundle",
            FileTypeChoices =
            [
                new FilePickerFileType("UniGetUI Bundle") { Patterns = ["*.ubundle"] },
                new FilePickerFileType("JSON")            { Patterns = ["*.json"] },
            ],
        }));

        if (file is null) return;
        var path = file.TryGetLocalPath();
        if (path is null) return;

        try
        {
            var content = await CreateBundle(_loader.Packages, keepPaths.IsChecked, versions.SelectedIndex switch
            {
                1 => BundlePolicy.LatestStable,
                2 => BundlePolicy.PinCurrent,
                _ => null,
            });
            await File.WriteAllTextAsync(path, content);

            var formatType = path.Split('.')[^1].ToLower() == "json"
                ? BundleFormatType.JSON : BundleFormatType.UBUNDLE;
            TelemetryHandler.ExportBundle(formatType);

            HasUnsavedChanges = false;
            await CoreTools.ShowFileOnExplorer(path);
        }
        catch (Exception ex)
        {
            Logger.Error("An error occurred when saving packages to a file");
            Logger.Error(ex);
            await ShowErrorDialog(win,
                CoreTools.Translate("Could not create bundle"),
                CoreTools.Translate("The package bundle could not be created due to an error.")
                + "\n\n" + ex.Message);
        }
    }

    public static Task<string> CreateBundle(
        IReadOnlyList<IPackage> unsortedPackages,
        bool? keepAbsoluteDirectories = null,
        string? versionMode = null)
        => BundlePolicy.ExportAsync(unsortedPackages, keepAbsoluteDirectories, versionMode);

    public async Task<(double Version, BundleReport Report, bool Imported)> AddFromBundle(
        string content,
        BundleFormatType format,
        Func<BundleReport, Task<bool>>? acknowledge = null,
        bool replaceExisting = false,
        string source = "",
        bool? keepAbsoluteDirectories = null)
    {
        var deserializedData = await BundlePolicy.ParseAsync(content, format);
        string root = InstallDirectoryPolicy.Root;
        if (keepAbsoluteDirectories is null && root.Length > 0 && GetMainWindow() is { } owner
            && deserializedData.packages.Any(p => BundlePolicy.HasAbsoluteDirectory(p, PEInterface.Managers)))
        {
            var keep = new CheckBox { Content = CoreTools.Translate("Keep absolute installation paths") };
            var body = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = CoreTools.Translate("Use the installation root on this device ({0}) instead of the absolute paths in the bundle.", root),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    keep,
                },
            };
            var dialog = new ImmersiveConfirmationDialog(CoreTools.Translate("Package bundle"), body,
                CoreTools.Translate("Continue"), CoreTools.Translate("Cancel"));
            await dialog.ShowDialog(owner);
            if (dialog.Result is not true)
                return (deserializedData.export_version, new BundleReport { IsEmpty = true }, false);
            keepAbsoluteDirectories = keep.IsChecked is true;
        }

        var (packages, report) = BundlePolicy.Import(deserializedData, PEInterface.Managers, keepAbsoluteDirectories);
        BundleImportFilter.LogReport(report, source);

        if (!report.IsEmpty && acknowledge is not null && !await acknowledge(report))
        {
            Logger.Warn("The bundle import was discarded by the user after the security report");
            return (deserializedData.export_version, report, false);
        }

        if (report.HasHighSeverityFindings)
            Logger.Warn("The user accepted a bundle carrying high-severity security findings");

        if (replaceExisting)
            ClearCurrentBundle();

        await PackageBundlesLoader.Instance.AddPackagesAsync(packages);

        return (deserializedData.export_version, report, true);
    }

    // ─── Deserialization helpers ──────────────────────────────────────────────
    public static IPackage DeserializePackage(SerializablePackage raw)
        => BundlePolicy.DeserializePackage(raw, PEInterface.Managers);

    public static IPackage DeserializeIncompatiblePackage(SerializableIncompatiblePackage raw)
        => new InvalidImportedPackage(raw, InvalidImportedPackage.ResolveSource(raw, PEInterface.Managers));

    // ─── Batch script export ──────────────────────────────────────────────────
    private async Task CreateBatchScriptAsync()
    {
        try
        {
            if (GetMainWindow() is not { } win) return;

            string defaultName = CoreTools.Translate("Install script") + ".ps1";
            var file = await NativePickerTracker.Track(win.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = defaultName,
                FileTypeChoices =
                [
                    new FilePickerFileType(CoreTools.Translate("PowerShell script")) { Patterns = ["*.ps1"] },
                ],
            }));

            var path = file?.TryGetLocalPath();
            if (path is null) return;

            var plan = BundleInstallScript.Plan(
                _loader.Packages, Settings.Get(Settings.K.KillProcessesThatRefuseToDie));

            await File.WriteAllTextAsync(path, GenerateCommandString(plan));

            MainWindow.Instance?.ShowBanner(
                CoreTools.Translate("Success!"),
                CoreTools.Translate("The installation script saved to {0}", path),
                MainWindow.RuntimeNotificationLevel.Success);

            TelemetryHandler.ExportBatch();
            await CoreTools.ShowFileOnExplorer(path);
        }
        catch (Exception ex)
        {
            Logger.Error("An error occurred while attempting to export an installation script");
            Logger.Error(ex);
            MainWindow.Instance?.ShowBanner(
                CoreTools.Translate("An error occurred"),
                CoreTools.Translate("An error occurred while attempting to create an installation script:") + " " + ex.Message,
                MainWindow.RuntimeNotificationLevel.Error);
        }
    }

    private static string GenerateCommandString(BundleInstallScriptPlan plan)
    {
        IReadOnlyList<string> names = plan.Names;
        IReadOnlyList<string> commands = plan.Commands;
        string unsupportedHead = BundleInstallScript.ManualInstallBlock(plan, afterRunning: false);
        string unsupportedTail = BundleInstallScript.ManualInstallBlock(plan, afterRunning: true);
        return $$"""
            Clear-Host
            Write-Host ""
            Write-Host "========================================================"
            Write-Host ""
            Write-Host "        __  __      _ ______     __  __  ______" -ForegroundColor Cyan
            Write-Host "       / / / /___  (_) ____/__  / _// / / /  _/" -ForegroundColor Cyan
            Write-Host "      / / / / __ \/ / / __/ _ \/ __/ / / // /" -ForegroundColor Cyan
            Write-Host "     / /_/ / / / / / /_/ /  __/ /_/ /_/ // /" -ForegroundColor Cyan
            Write-Host "     \____/_/ /_/_/\____/\___/\__/\____/___/" -ForegroundColor Cyan
            Write-Host "          UniGetUI Package Installer Script"
            Write-Host "        Created with UniGetUI Version {{CoreData.VersionName}}"
            Write-Host ""
            Write-Host "========================================================"
            Write-Host ""
            Write-Host "NOTES:" -ForegroundColor Yellow
            Write-Host "  - The install process will not be as reliable as importing a bundle with UniGetUI. Expect issues and errors." -ForegroundColor Yellow
            Write-Host "  - Packages will be installed with the install options specified at the time of creation of this script." -ForegroundColor Yellow
            Write-Host "  - Error/Success detection may not be 100% accurate." -ForegroundColor Yellow
            Write-Host "  - Some of the packages may require elevation. Some of them may ask for permission, but others may fail. Consider running this script elevated." -ForegroundColor Yellow
            Write-Host "  - You can skip confirmation prompts by running this script with the parameter `/DisablePausePrompts` " -ForegroundColor Yellow
            Write-Host ""
            Write-Host ""
            if ($args[0] -ne "/DisablePausePrompts") { pause }
            Write-Host ""
            Write-Host "This script will attempt to install the following packages:"
            {{string.Join('\n', names.Select(x => $"Write-Host {CoreTools.EscapePowerShellSingleQuoted($"  - {x}")}"))}}
            Write-Host ""
            {{unsupportedHead}}
            if ($args[0] -ne "/DisablePausePrompts") { pause }
            Clear-Host

            $success_count=0
            $failure_count=0
            $commands_run=0
            $results=""

            $commands= @(
                {{string.Join(
                    ",\n    ",
                    commands.Select(x => $"'{CoreTools.EscapePowerShellSingleQuotedContent(x)}'")
                )}}
            )

            foreach ($command in $commands) {
                {{BundleInstallScript.RefreshPathCommand}}
                Write-Host "Running: $command" -ForegroundColor Yellow
                cmd.exe /C $command
                if ($LASTEXITCODE -eq 0) {
                    Write-Host "[  OK  ] $command" -ForegroundColor Green
                    $success_count++
                    $results += "$([char]0x1b)[32m[  OK  ] $command`n"
                }
                else {
                    Write-Host "[ FAIL ] $command" -ForegroundColor Red
                    $failure_count++
                    $results += "$([char]0x1b)[31m[ FAIL ] $command`n"
                }
                $commands_run++
                Write-Host ""
            }

            Write-Host "========================================================"
            Write-Host "                  OPERATION SUMMARY"
            Write-Host "========================================================"
            Write-Host "Total commands run: $commands_run"
            Write-Host "Successful: $success_count"
            Write-Host "Failed: $failure_count"
            Write-Host ""
            Write-Host "Details:"
            Write-Host "$results$([char]0x1b)[37m"
            Write-Host "========================================================"

            {{unsupportedTail}}
            if ($failure_count -gt 0) {
                Write-Host "Some commands failed. Please check the log above." -ForegroundColor Yellow
            }
            else {
                Write-Host "All commands executed successfully!" -ForegroundColor Green
            }
            Write-Host ""
            if ($args[0] -ne "/DisablePausePrompts") { pause }
            exit $failure_count
            """;
    }

    // ─── Dialog helpers ───────────────────────────────────────────────────────
    private static async Task<bool> AskLoseChanges()
    {
        if (GetMainWindow() is not { } owner) return false;
        var dialog = new DiscardBundleChangesDialog();
        await dialog.ShowDialog(owner);
        return dialog.Confirmed;
    }

    private static async Task<bool> ShowBundleSecurityReport(BundleReport report)
    {
        if (GetMainWindow() is not { } owner) return !report.HasHighSeverityFindings;

        var dialog = new BundleSecurityReportDialog(report);
        await dialog.ShowDialog(owner);
        return dialog.Accepted;
    }

    private static async Task ShowErrorDialog(Window owner, string title, string message)
        => await new SimpleErrorDialog(title, message).ShowDialog(owner);
}
