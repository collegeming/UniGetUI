using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;
using UniGetUI.Avalonia.Views.Controls;
using UniGetUI.Avalonia.Views.Controls.Settings;
using UniGetUI.Avalonia.Views.DialogPages;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.Managers.PipManager;
using UniGetUI.PackageEngine.Managers.VcpkgManager;
using CoreSettings = UniGetUI.Core.SettingsEngine.Settings;
using CornerRadius = global::Avalonia.CornerRadius;
using Thickness = global::Avalonia.Thickness;
#if WINDOWS
using UniGetUI.PackageEngine.Managers.GitHubManager;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.PackageLoader;
using GitHubReleasesAuth = UniGetUI.PackageEngine.Managers.GitHubManager.Internal.GitHubAuthService;
#endif

namespace UniGetUI.Avalonia.Views.Pages.SettingsPages;

public sealed partial class PackageManagerPage : UserControl, ISettingsPage, IAsyncLeaveGuard
{
    private PackageManagerViewModel ViewModel => (PackageManagerViewModel)DataContext!;
#if WINDOWS
    private Action? _stopGitHubSignIn;
#endif

    bool IAsyncLeaveGuard.HasUnsavedWork => false;

    Task<bool> IAsyncLeaveGuard.CanLeaveAsync(PageLeaveReason reason, CancellationToken cancellationToken)
    {
#if WINDOWS
        // Navigation transitions can keep the outgoing page attached while it slides away.
        _stopGitHubSignIn?.Invoke();
#endif
        return Task.FromResult(true);
    }

    public bool CanGoBack => true;
    public string ShortTitle => ViewModel.PageTitle;

    public event EventHandler? RestartRequired;
    public event EventHandler<Type>? NavigationRequested;

    public PackageManagerPage(IPackageManager manager)
    {
        DataContext = new PackageManagerViewModel(manager);
        InitializeComponent();

        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PackageManagerViewModel.Severity)
                                or nameof(PackageManagerViewModel.StatusTitle)
                                or nameof(PackageManagerViewModel.StatusMessage))
                ApplyStatusBrushes();
        };

        ViewModel.RestartRequired += (s, e) => RestartRequired?.Invoke(s, e);
        ViewModel.NavigateToAdministratorRequested += (_, _) => NavigationRequested?.Invoke(this, typeof(Administrator));

        BuildPage();
        ApplyStatusBrushes();
    }

    // ── Dynamic UI construction ───────────────────────────────────────────────

    private void BuildPage()
    {
        var manager = ViewModel.Manager;

        // ── Enable/Disable toggle
        EnableManager.DictionaryName = CoreSettings.K.DisabledManagers;
        EnableManager.KeyName = manager.Name;
        EnableManager.Text = CoreTools.Translate("Enable {pm}").Replace("{pm}", manager.DisplayName);
        ExtraControls.IsEnabled = manager.IsEnabled();
        EnableManager.StateChanged += (_, _) =>
        {
            ExtraControls.IsEnabled = manager.IsEnabled();
            PackagesPageViewModel.NotifyManagersChanged();
            _ = ViewModel.ReloadManagerCommand.ExecuteAsync(null);
        };

        BuildExecutableCards(manager);

        {
            // ── Install options panel
            var installOptions = new InstallOptionsPanel(manager);
            installOptions.NavigateToAdministratorRequested += (_, _) =>
                NavigationRequested?.Invoke(this, typeof(Administrator));
            InstallOptionsHolder.Content = installOptions;

            // ── Disable notifications card
            var disableNotifsCard = new CheckboxCard_Dict
            {
                Text = CoreTools.Translate("Ignore packages from {pm} when showing a notification about updates")
                               .Replace("{pm}", manager.DisplayName),
                DictionaryName = CoreSettings.K.DisabledPackageManagerNotifications,
                ForceInversion = true,
                KeyName = manager.Name,
            };

            BuildExtraControls(disableNotifsCard);

            // ── Per-manager minimum update age
            ExtraControls.Children.Add(new TextBlock
            {
                Margin = new Thickness(44, 24, 4, 8),
                FontWeight = FontWeight.SemiBold,
                Text = CoreTools.Translate("Update security"),
            });

            (string Label, string Value)[] ageItems =
            [
                (CoreTools.Translate("Use global setting"), ""),
            (CoreTools.Translate("No minimum age"), "0"),
            (CoreTools.Translate("1 day"), "1"),
            (CoreTools.Translate("{0} days", 3), "3"),
            (CoreTools.Translate("{0} days", 7), "7"),
            (CoreTools.Translate("{0} days", 14), "14"),
            (CoreTools.Translate("{0} days", 30), "30"),
            (CoreTools.Translate("Custom..."), "custom"),
        ];

            var ageCombo = new ComboBox
            {
                MinWidth = 200,
                MinHeight = 32,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 4, 8, 5),
            };
            AutomationProperties.SetName(ageCombo, CoreTools.Translate("Minimum age for updates"));
            foreach (var (label, _) in ageItems)
                ageCombo.Items.Add(label);

            string? savedAge = CoreSettings.GetDictionaryItem<string, string>(
                CoreSettings.K.PerManagerMinimumUpdateAge, manager.Name);
            int savedAgeIdx = Array.FindIndex(ageItems, i => i.Value == (savedAge ?? ""));
            ageCombo.SelectedIndex = savedAgeIdx >= 0 ? savedAgeIdx : 0;

            var customAgeInput = new TextBox
            {
                MinWidth = 200,
                Classes = { "search-field-standalone" },
                PlaceholderText = CoreTools.Translate("e.g. 10"),
                [AutomationProperties.NameProperty] = CoreTools.Translate("Custom minimum age (days)"),
                Text = CoreSettings.GetDictionaryItem<string, string>(
                    CoreSettings.K.PerManagerMinimumUpdateAgeCustom, manager.Name) ?? "",
            };
            customAgeInput.TextChanged += (_, _) =>
            {
                string current = customAgeInput.Text ?? "";
                string filtered = string.Concat(current.Where(char.IsDigit));
                if (filtered != current)
                {
                    customAgeInput.Text = filtered;
                    return;
                }
                if (filtered.Length > 0)
                    CoreSettings.SetDictionaryItem(
                        CoreSettings.K.PerManagerMinimumUpdateAgeCustom, manager.Name, filtered);
                else
                    CoreSettings.RemoveDictionaryKey<string, string>(
                        CoreSettings.K.PerManagerMinimumUpdateAgeCustom, manager.Name);
            };

            bool initiallyCustom = savedAge == "custom";
            var releaseDateSupport = manager.Capabilities.KnowsPackageReleaseDate;
            bool ageSupported = releaseDateSupport != PackageReleaseDateSupport.No;
            object ageDescription = releaseDateSupport switch
            {
                PackageReleaseDateSupport.No => new TextBlock
                {
                    Text = CoreTools.Translate("{pm} does not provide release dates for its packages, so this setting will have no effect")
                                   .Replace("{pm}", manager.DisplayName),
                    Foreground = new SolidColorBrush(Color.Parse("#e05252")),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                },
                PackageReleaseDateSupport.Partial => new TextBlock
                {
                    Text = CoreTools.Translate("{pm} only provides release dates for some of its packages, so this setting will only apply to those packages")
                                   .Replace("{pm}", manager.DisplayName),
                    Foreground = new SolidColorBrush(Color.FromRgb(224, 168, 0)),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                },
                _ => CoreTools.Translate("Override the global minimum update age for this package manager"),
            };

            ageCombo.IsEnabled = ageSupported;
            customAgeInput.IsEnabled = ageSupported;

            var minimumAgeCard = new SettingsCard
            {
                Header = CoreTools.Translate("Minimum age for updates"),
                Description = ageDescription,
                Content = ageCombo,
                CornerRadius = initiallyCustom ? new CornerRadius(8, 8, 0, 0) : new CornerRadius(8),
                BorderThickness = new Thickness(1),
            };
            var customAgeCard = new SettingsCard
            {
                Header = CoreTools.Translate("Custom minimum age (days)"),
                Content = customAgeInput,
                IsVisible = initiallyCustom,
                CornerRadius = new CornerRadius(0, 0, 8, 8),
                BorderThickness = new Thickness(1, 0, 1, 1),
            };

            ageCombo.SelectionChanged += (_, _) =>
            {
                int idx = ageCombo.SelectedIndex;
                if (idx < 0) return;
                string val = ageItems[idx].Value;

                bool isCustom = val == "custom";
                customAgeCard.IsVisible = isCustom;
                minimumAgeCard.CornerRadius = isCustom ? new CornerRadius(8, 8, 0, 0) : new CornerRadius(8);

                if (string.IsNullOrEmpty(val))
                    CoreSettings.RemoveDictionaryKey<string, string>(
                        CoreSettings.K.PerManagerMinimumUpdateAge, manager.Name);
                else
                    CoreSettings.SetDictionaryItem(
                        CoreSettings.K.PerManagerMinimumUpdateAge, manager.Name, val);
            };

            ExtraControls.Children.Add(minimumAgeCard);
            ExtraControls.Children.Add(customAgeCard);
        }

        // ── Logs card
        ManagerLogs.Text = CoreTools.Translate("View {0} logs", manager.DisplayName);
        ManagerLogs.Icon = UniGetUI.Interface.Enums.IconType.Console;
        ManagerLogs.Click += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window { DataContext: MainWindowViewModel vm })
                vm.OpenManagerLogs(manager);
        };

        // ── pip AppExecution Alias warning
        if (manager.Name == "Pip")
        {
            ManagerLogs.CornerRadius = new CornerRadius(8, 8, 0, 0);
            AppExecutionAliasWarning.IsVisible = true;
            AppExecutionAliasLabel.Text = CoreTools.Translate(
                "If Python cannot be found or is not listing packages but is installed on the system, " +
                "you may need to disable the \"python.exe\" App Execution Alias in the settings.");
        }
    }

    private void BuildExecutableCards(IPackageManager manager)
    {
#if WINDOWS
        if (manager.Name == "GitHub")
        {
            // The REST manager has no user-selectable executable.
            ExecutableHolder.IsVisible = PathHolder.IsVisible = false;
            StatusBar.CornerRadius = new CornerRadius(8);
            return;
        }
#endif
        // ── Executable picker card
        bool customPathsAllowed = SecureSettings.Get(SecureSettings.K.AllowCustomManagerPaths);
        var execGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var execHint = new TextBlock
        {
            Text = CoreTools.Translate("Not finding the file you are looking for? Browse to it or make sure it has been added to PATH."),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumnSpan(execHint, 2);
        execGrid.Children.Add(execHint);

        var execCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 32,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 4, 8, 5),
        };
        AutomationProperties.SetName(execCombo, CoreTools.Translate("Select the executable to be used. The following list shows the executables found by UniGetUI"));
        foreach (var path in ViewModel.CandidateExecutables)
            AddExecutablePathItem(execCombo, path);

        string savedPath = CoreSettings.GetDictionaryItem<string, string>(CoreSettings.K.ManagerPaths, manager.Name) ?? "";
        if (!string.IsNullOrEmpty(savedPath) && File.Exists(savedPath))
            AddExecutablePathItem(execCombo, savedPath);
        var (executableFound, executablePath) = manager.GetExecutableFile();
        execCombo.SelectedItem = executableFound ? executablePath : "";
        execCombo.IsEnabled = customPathsAllowed;
        execCombo.SelectionChanged += (s, _) =>
        {
            if (s is ComboBox combo && combo.SelectedItem?.ToString() is { Length: > 0 } selected)
                ViewModel.OnExecutableSelected(selected);
        };
        Grid.SetRow(execCombo, 1);
        Grid.SetColumn(execCombo, 0);
        execGrid.Children.Add(execCombo);

        var browseExecutableButton = new Button
        {
            Content = CoreTools.Translate("Browse..."),
            IsEnabled = customPathsAllowed,
            Margin = new Thickness(8, 0, 0, 0),
            MinWidth = 96,
            Classes = { "secondary-action" },
        };
        browseExecutableButton.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } topLevel) return;
            var files = await NativePickerTracker.Track(topLevel.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    AllowMultiple = false,
                    Title = CoreTools.Translate("Select executable"),
                    FileTypeFilter = GetExecutableFileTypeFilter(),
                }));
            if (files is not [{ } file]) return;

            string? path = file.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;

            AddExecutablePathItem(execCombo, path);
            execCombo.SelectedItem = path;
        };
        Grid.SetRow(browseExecutableButton, 1);
        Grid.SetColumn(browseExecutableButton, 1);
        execGrid.Children.Add(browseExecutableButton);

        if (!customPathsAllowed)
        {
            var (securityWarning, goToSecureBtn) = BuildCustomPathsWarning();
            Grid.SetRow(securityWarning, 2);
            execGrid.Children.Add(securityWarning);
            Grid.SetRow(goToSecureBtn, 2);
            Grid.SetColumn(goToSecureBtn, 1);
            execGrid.Children.Add(goToSecureBtn);
        }

        ExecutableHolder.Content = new SettingsCard
        {
            BorderThickness = new Thickness(1, 0, 1, 0),
            CornerRadius = new CornerRadius(0),
            Header = CoreTools.Translate("Select the executable to be used. The following list shows the executables found by UniGetUI"),
            Description = execGrid,
            Margin = new Thickness(0, 2, 0, 2),
        };

        // ── Current path card
        var copyIcon = new SvgIcon
        {
            Path = "avares://UniGetUI/Assets/Symbols/copy.svg",
            Width = 24,
            Height = 24,
        };
        var copyBtn = new Button
        {
            Content = copyIcon,
            Padding = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(copyBtn, CoreTools.Translate("Copy path"));
        var pathCard = new SettingsCard
        {
            BorderThickness = new Thickness(1, 0, 1, 1),
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            Header = CoreTools.Translate("Current executable file:"),
            Content = copyBtn,
        };
        var pathLabel = new TextBlock
        {
            FontFamily = new FontFamily("Consolas,Cascadia Mono,Menlo,monospace"),
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
        };
        pathLabel.Text = ViewModel.PathLabelText;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PackageManagerViewModel.PathLabelText))
                pathLabel.Text = ViewModel.PathLabelText;
        };
        pathCard.Description = pathLabel;
        copyBtn.Click += (_, _) => _ = CopyPathAndFlashIcon(pathLabel.Text, copyBtn, copyIcon);
        PathHolder.Content = pathCard;
    }

    private static IReadOnlyList<FilePickerFileType> GetExecutableFileTypeFilter()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [new FilePickerFileType(CoreTools.Translate("All files")) { Patterns = ["*"] }];
        }

        return
        [
            new FilePickerFileType(CoreTools.Translate("Executable")) { Patterns = ["*.exe"] },
            new FilePickerFileType(CoreTools.Translate("All files")) { Patterns = ["*"] },
        ];
    }

    private static void AddExecutablePathItem(ComboBox comboBox, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        foreach (object? item in comboBox.Items)
        {
            if (string.Equals(item?.ToString(), path, StringComparison.OrdinalIgnoreCase))
                return;
        }

        comboBox.Items.Add(path);
    }

    private void BuildExtraControls(CheckboxCard_Dict disableNotifsCard)
    {
        ExtraControls.Children.Clear();
        var manager = ViewModel.Manager;
        bool managerHasSources = manager.Capabilities.SupportsCustomSources && manager.Name != "vcpkg"
            && manager.Capabilities.Sources.CanBeEdited;

        if (managerHasSources)
        {
            ExtraControls.Children.Add(new SourceManagerCard(manager)
            {
                Margin = new Thickness(0, 0, 0, 16),
            });
            ExtraControls.Children.Add(new TextBlock
            {
                Margin = new Thickness(44, 24, 4, 8),
                FontWeight = FontWeight.SemiBold,
                Text = CoreTools.Translate("Advanced options"),
            });
        }

        switch (manager.Name)
        {
            case "Winget":
                disableNotifsCard.CornerRadius = new CornerRadius(8, 8, 0, 0);
                disableNotifsCard.BorderThickness = new Thickness(1, 1, 1, 0);
                ExtraControls.Children.Add(disableNotifsCard);

                var wingetCliToolPreference = new ComboboxCard
                {
                    Text = CoreTools.Translate("WinGet command-line tool"),
                    Description = CoreTools.Translate(
                        "Choose which command-line tool UniGetUI uses for WinGet operations when the COM API is not used"
                    ),
                    SettingName = CoreSettings.K.WinGetCliToolPreference,
                    CornerRadius = new CornerRadius(0),
                    BorderThickness = new Thickness(1, 0, 1, 1),
                };
                wingetCliToolPreference.AddItem("Default", "default");
                wingetCliToolPreference.AddItem("WinGet", "winget", false);
                wingetCliToolPreference.AddItem("Pinget", "pinget", false);
                wingetCliToolPreference.ShowAddedItems();
                wingetCliToolPreference.ValueChanged += (_, _) =>
                    _ = ViewModel.ReloadManagerCommand.ExecuteAsync(null);
                ExtraControls.Children.Add(wingetCliToolPreference);

                var wingetComApiPolicy = new ComboboxCard
                {
                    Text = CoreTools.Translate("WinGet COM API"),
                    Description = CoreTools.Translate(
                        "Choose whether UniGetUI can use the WinGet COM API before falling back to the command-line tool"
                    ),
                    SettingName = CoreSettings.K.WinGetComApiPolicy,
                    CornerRadius = new CornerRadius(0),
                    BorderThickness = new Thickness(1, 0, 1, 1),
                };
                wingetComApiPolicy.AddItem("Default", "default");
                wingetComApiPolicy.AddItem("Enabled", "enabled");
                wingetComApiPolicy.AddItem("Disabled", "disabled");
                wingetComApiPolicy.ShowAddedItems();
                wingetComApiPolicy.ValueChanged += (_, _) =>
                    _ = ViewModel.ReloadManagerCommand.ExecuteAsync(null);
                ExtraControls.Children.Add(wingetComApiPolicy);

                var wingetResetBtn = new ButtonCard
                {
                    Text = CoreTools.Translate("Reset WinGet")
                        + $" ({CoreTools.Translate("This may help if no packages are listed")})",
                    ButtonText = CoreTools.AutoTranslated("Reset"),
                    CornerRadius = new CornerRadius(0),
                    BorderThickness = new Thickness(1, 0, 1, 1),
                };
                wingetResetBtn.Click += (_, _) => _ = AvaloniaPackageOperationHelper.HandleBrokenWinGetAsync();
                ExtraControls.Children.Add(wingetResetBtn);

                ExtraControls.Children.Add(new CheckboxCard
                {
                    Text = CoreTools.Translate("Force install location parameter when updating packages with custom locations"),
                    SettingName = CoreSettings.K.WinGetForceLocationOnUpdate,
                    CornerRadius = new CornerRadius(0),
                    BorderThickness = new Thickness(1, 0, 1, 1),
                });

                ExtraControls.Children.Add(new CheckboxCard
                {
                    Text = CoreTools.Translate("Download full package manifest alongside the installer"),
                    SettingName = CoreSettings.K.WinGetDownloadFullManifest,
                    CornerRadius = new CornerRadius(0),
                    BorderThickness = new Thickness(1, 0, 1, 1),
                });

                ExtraControls.Children.Add(new TextboxCard
                {
                    Text = CoreTools.Translate("Stop offering an update that never applies after this many attempts"),
                    Description = CoreTools.Translate("When WinGet keeps offering an update that reports success without ever changing the installed version, stop offering it after this many attempts, until a newer version is available (default: 3)"),
                    SettingName = CoreSettings.K.WinGetStuckUpgradeThreshold,
                    IsNumericOnly = true,
                    Placeholder = "3",
                    CornerRadius = new CornerRadius(0, 0, 8, 8),
                    BorderThickness = new Thickness(1, 0, 1, 1),
                });

                break;

            case "Scoop":
                disableNotifsCard.CornerRadius = new CornerRadius(8, 8, 0, 0);
                disableNotifsCard.BorderThickness = new Thickness(1, 1, 1, 0);
                ExtraControls.Children.Add(disableNotifsCard);

                var scoopInstall = new ButtonCard
                {
                    Text = CoreTools.AutoTranslated("Install Scoop"),
                    ButtonText = CoreTools.AutoTranslated("Install"),
                    CornerRadius = new CornerRadius(0),
                };
                scoopInstall.Click += (_, _) => ViewModel.ScoopInstallCommand.Execute(null);
                ExtraControls.Children.Add(scoopInstall);

                var scoopUninstall = new ButtonCard
                {
                    Text = CoreTools.AutoTranslated("Uninstall Scoop (and its packages)"),
                    ButtonText = CoreTools.AutoTranslated("Uninstall"),
                    CornerRadius = new CornerRadius(0),
                    BorderThickness = new Thickness(1, 0, 1, 0),
                };
                scoopUninstall.Click += (_, _) => ViewModel.ScoopUninstallCommand.Execute(null);
                ExtraControls.Children.Add(scoopUninstall);

                var scoopCleanup = new ButtonCard
                {
                    Text = CoreTools.AutoTranslated("Run cleanup and clear cache"),
                    ButtonText = CoreTools.AutoTranslated("Run"),
                    CornerRadius = new CornerRadius(0),
                };
                scoopCleanup.Click += (_, _) => ViewModel.ScoopCleanupCommand.Execute(null);
                ExtraControls.Children.Add(scoopCleanup);

                // Clear download cache on launch
                ExtraControls.Children.Add(new CheckboxCard
                {
                    CornerRadius = new CornerRadius(0),
                    BorderThickness = new Thickness(1, 0, 1, 0),
                    SettingName = CoreSettings.K.EnableScoopCleanupCache,
                    Text = CoreTools.AutoTranslated("Clear Scoop download cache on launch"),
                });

                // Clean up older app versions on launch
                ExtraControls.Children.Add(new CheckboxCard
                {
                    CornerRadius = new CornerRadius(0, 0, 8, 8),
                    BorderThickness = new Thickness(1, 0, 1, 1),
                    SettingName = CoreSettings.K.EnableScoopCleanupApps,
                    Text = CoreTools.AutoTranslated("Clean up older Scoop app versions on launch"),
                });
                break;

            case "Bun":
                disableNotifsCard.CornerRadius = new CornerRadius(8, 8, 0, 0);
                disableNotifsCard.BorderThickness = new Thickness(1, 1, 1, 0);
                ExtraControls.Children.Add(disableNotifsCard);

                ExtraControls.Children.Add(new CheckboxCard
                {
                    CornerRadius = new CornerRadius(0, 0, 8, 8),
                    BorderThickness = new Thickness(1, 0, 1, 1),
                    SettingName = CoreSettings.K.BunPreferLatestVersions,
                    Text = CoreTools.Translate("Prefer latest versions (may include breaking changes) instead of recommended safe updates"),
                });
                break;

            case "Pip":
                disableNotifsCard.CornerRadius = new CornerRadius(8, 8, 0, 0);
                disableNotifsCard.BorderThickness = new Thickness(1, 1, 1, 0);
                ExtraControls.Children.Add(disableNotifsCard);
                ExtraControls.Children.Add(BuildPythonEnvironmentsCard());
                break;

#if WINDOWS
            case "GitHub":
                Action? refreshMappings = null;
                Action? rescanCandidates = null;
                SettingsCard authCard = BuildGitHubAuthCard();
                authCard.CornerRadius = new CornerRadius(8, 8, 0, 0);
                authCard.BorderThickness = new Thickness(1, 1, 1, 0);
                disableNotifsCard.CornerRadius = new CornerRadius(0);
                disableNotifsCard.BorderThickness = new Thickness(1, 0, 1, 0);
                ExtraControls.Children.Add(authCard);
                ExtraControls.Children.Add(disableNotifsCard);
                ExtraControls.Children.Add(new CheckboxCard
                {
                    CornerRadius = new CornerRadius(0),
                    BorderThickness = new Thickness(1, 0, 1, 0),
                    SettingName = CoreSettings.K.GitHubAllowUnsigned,
                    Text = CoreTools.Translate("Allow unsigned installers from GitHub Releases"),
                    WarningText = CoreTools.Translate(
                        "Off by default. Unsigned installers can be modified by anyone: turn this on only for publishers you trust. Installers whose signature is invalid, tampered or revoked stay blocked."),
                });
                SettingsCard mappingCard = BuildGitHubMappingCard(
                    () => rescanCandidates?.Invoke(),
                    out refreshMappings);
                ExtraControls.Children.Add(BuildGitHubAdoptionCard(
                    () => refreshMappings?.Invoke(),
                    out rescanCandidates));
                ExtraControls.Children.Add(mappingCard);
                break;
#endif

            case "vcpkg":
                disableNotifsCard.CornerRadius = new CornerRadius(8, 8, 0, 0);
                disableNotifsCard.BorderThickness = new Thickness(1, 1, 1, 0);
                ExtraControls.Children.Add(disableNotifsCard);

                CoreSettings.SetValue(CoreSettings.K.DefaultVcpkgTriplet, Vcpkg.GetDefaultTriplet());
                var vcpkgTriplet = new ComboboxCard
                {
                    Text = CoreTools.Translate("Default vcpkg triplet"),
                    SettingName = CoreSettings.K.DefaultVcpkgTriplet,
                    CornerRadius = new CornerRadius(0),
                };
                foreach (string triplet in Vcpkg.GetSystemTriplets())
                    vcpkgTriplet.AddItem(triplet, triplet, false);
                vcpkgTriplet.ShowAddedItems();
                ExtraControls.Children.Add(vcpkgTriplet);
                ExtraControls.Children.Add(BuildVcpkgRootCard());
                break;

            default:
                disableNotifsCard.CornerRadius = new CornerRadius(8);
                disableNotifsCard.BorderThickness = new Thickness(1);
                ExtraControls.Children.Add(disableNotifsCard);
                break;
        }
    }

#if WINDOWS
    private sealed class GitHubAdoptionRow
    {
        public required GitHubAdoptionCandidate Candidate { get; init; }
        public required CheckBox Select { get; init; }
        public required TextBox Repository { get; init; }
        public required TextBox AssetPattern { get; init; }
        public required TextBlock Status { get; init; }
        public required Control View { get; init; }
    }

    private static async Task<(IReadOnlyList<IPackage> Packages, bool Incomplete)> ReadInstalledPackagesAsync(
        InstalledPackagesLoader loader,
        bool refresh)
    {
        if (loader.IsLoading)
            await loader.WaitForCurrentLoadAsync();
        // The installed page already loads and periodically refreshes this inventory. Read that
        // cached data unless the user explicitly asks for a fresh listing.
        if (refresh || !loader.IsLoaded)
            await loader.ReloadPackages();
        while (loader.IsLoading)
            await loader.WaitForCurrentLoadAsync();
        return (loader.Packages, loader.LastLoadReportedFailures);
    }

    private SettingsCard BuildGitHubAdoptionCard(Action? onMappingsChanged, out Action rescanCandidates)
    {
        var status = new TextBlock
        {
            Name = "GitHubAdoptStatus",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
        };
        var rowsPanel = new StackPanel { Name = "GitHubAdoptRows", Spacing = 8 };
        var rows = new List<GitHubAdoptionRow>();
        bool busy = false;
        var searchBox = new TextBox
        {
            Name = "GitHubAdoptSearch",
            PlaceholderText = CoreTools.Translate("Search local programs by name, publisher or version..."),
            IsVisible = false,
        };
        AutomationProperties.SetName(searchBox, searchBox.PlaceholderText);
        var searchInfo = new TextBlock
        {
            Name = "GitHubAdoptSearchInfo",
            FontSize = 12,
            Opacity = 0.75,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        var searchRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { searchBox },
        };
        Grid.SetColumn(searchInfo, 1);
        searchRow.Children.Add(searchInfo);
        var scroll = new ScrollViewer
        {
            Name = "GitHubAdoptScroll",
            Height = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 8, 0),
            IsVisible = false,
            Content = rowsPanel,
        };

        static Button ActionButton(string name, string label) => new()
        {
            Name = name,
            Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
            [AutomationProperties.NameProperty] = label,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var scanButton = ActionButton("GitHubAdoptScan", CoreTools.Translate("Scan local programs"));
        var matchButton = ActionButton("GitHubAdoptMatch", CoreTools.Translate("Match selected"));
        var confirmButton = ActionButton("GitHubAdoptConfirm", CoreTools.Translate("Take over selected"));
        var refreshBox = new CheckBox
        {
            Name = "GitHubAdoptRefresh",
            Content = CoreTools.Translate("Reload installed list before scanning"),
            IsChecked = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        matchButton.IsEnabled = false;
        confirmButton.IsEnabled = false;
        var buttonRow = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 6,
            Children = { scanButton, matchButton, confirmButton, refreshBox },
        };
        var explanation = new TextBlock
        {
            Text = CoreTools.Translate(
                "Takes over programs whose source is Local PC (no WinGet, Chocolatey, Scoop or other package manager source). Select programs to match, review or adjust the suggested GitHub repository (owner/repo) and installer asset pattern, then confirm. Taking over creates a GitHub Releases mapping; later updates are checked and installed by the GitHub Releases manager."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8,
        };
        var content = new StackPanel
        {
            Margin = new Thickness(0, 6, 0, 4),
            Spacing = 8,
            Children = { explanation, buttonRow, status, searchRow, scroll },
        };

        void UpdateButtons()
        {
            scanButton.IsEnabled = !busy;
            matchButton.IsEnabled = !busy && rows.Count > 0;
            confirmButton.IsEnabled = !busy && rows.Count > 0;
        }

        static string DefaultPattern(GitHubAdoptionCandidate candidate) =>
            candidate.IsMsi ? "*.msi" : "*.exe";

        void FilterRows()
        {
            string query = searchBox.Text?.Trim() ?? string.Empty;
            int visible = 0;
            foreach (var row in rows)
            {
                bool show = query.Length == 0
                    || row.Candidate.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (row.Candidate.Publisher?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                    || row.Candidate.DisplayVersion.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (row.Candidate.InstallLocation?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
                row.View.IsVisible = show;
                if (show)
                    visible++;
            }
            searchInfo.Text = CoreTools.Translate("Showing {0} of {1} program(s).", visible, rows.Count);
            scroll.Offset = new Vector(0, 0);
        }
        searchBox.TextChanged += (_, _) => FilterRows();

        void AddRow(GitHubAdoptionCandidate candidate)
        {
            int index = rows.Count;
            var select = new CheckBox { IsChecked = false };
            AutomationProperties.SetName(select, CoreTools.Translate("Select {0}", candidate.DisplayName));
            var name = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(candidate.DisplayVersion)
                    ? candidate.DisplayName
                    : $"{candidate.DisplayName}  {candidate.DisplayVersion}",
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            };
            var metadata = string.Join(" · ", new[]
            {
                candidate.Publisher,
                candidate.PerMachine ? CoreTools.Translate("Machine") : CoreTools.Translate("User"),
                candidate.InstallLocation,
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
            var meta = new TextBlock
            {
                Text = metadata,
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
            };
            var repo = new TextBox
            {
                Name = $"GitHubAdoptRepo{index}",
                PlaceholderText = CoreTools.Translate("owner/repo"),
                Text = string.Empty,
            };
            AutomationProperties.SetName(repo, CoreTools.Translate("GitHub repository (owner/repo)"));
            var pattern = new TextBox
            {
                Name = $"GitHubAdoptPattern{index}",
                Text = DefaultPattern(candidate),
            };
            AutomationProperties.SetName(pattern, CoreTools.Translate("Installer asset pattern"));
            var rowStatus = new TextBlock
            {
                Name = $"GitHubAdoptRowStatus{index}",
                Text = CoreTools.Translate("Not matched yet."),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
            header.Children.Add(select);
            var titleStack = new StackPanel { Spacing = 2, Children = { name, meta } };
            Grid.SetColumn(titleStack, 1);
            header.Children.Add(titleStack);
            var editors = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110"), ColumnSpacing = 8 };
            editors.Children.Add(repo);
            Grid.SetColumn(pattern, 1);
            editors.Children.Add(pattern);
            var row = new StackPanel
            {
                Spacing = 4,
                Margin = new Thickness(0, 2, 0, 6),
                Children = { header, editors, rowStatus },
            };
            rowsPanel.Children.Add(row);
            rows.Add(new GitHubAdoptionRow
            {
                Candidate = candidate,
                Select = select,
                Repository = repo,
                AssetPattern = pattern,
                Status = rowStatus,
                View = row,
            });
        }

        async Task ScanAsync(bool refresh)
        {
            if (busy) return;
            busy = true;
            UpdateButtons();
            status.Text = CoreTools.Translate("Scanning installed programs...");
            rows.Clear();
            rowsPanel.Children.Clear();
            searchBox.Text = string.Empty;
            searchBox.IsVisible = false;
            searchInfo.IsVisible = false;
            searchInfo.Text = string.Empty;
            scroll.IsVisible = false;
            try
            {
                if (InstalledPackagesLoader.Instance is not { } loader)
                {
                    status.Text = CoreTools.Translate("The installed programs list is not available yet.");
                    return;
                }
                if (refresh)
                    status.Text = CoreTools.Translate("Reloading installed programs before scanning...");
                var (installedPackages, incomplete) = await ReadInstalledPackagesAsync(loader, refresh);
                var candidates = await Task.Run(() => GitHubAdoption.Scan(installedPackages));
                if (candidates.Count == 0)
                {
                    status.Text = incomplete
                        ? CoreTools.Translate(
                            "No Local PC programs were found, but some package manager listings failed, so the result may be incomplete.")
                        : CoreTools.Translate(
                            "No Local PC programs were found. Programs managed by WinGet, Chocolatey, Scoop or GitHub Releases are not listed here.");
                    return;
                }
                foreach (var candidate in candidates)
                    AddRow(candidate);
                searchBox.IsVisible = true;
                searchInfo.IsVisible = true;
                scroll.IsVisible = true;
                FilterRows();
                status.Text = CoreTools.Translate(
                    "Found {0} Local PC program(s). Select the ones to match, then review and confirm.",
                    candidates.Count);
                if (incomplete)
                    status.Text += Environment.NewLine + CoreTools.Translate(
                        "Some package manager listings failed; a program managed by another source may still appear here. Review the candidates carefully.");
            }
            catch (Exception ex)
            {
                status.Text = CoreTools.Translate("Scanning failed: {0}", ex.Message);
            }
            finally
            {
                busy = false;
                UpdateButtons();
            }
        }
        scanButton.Click += async (_, _) => await ScanAsync(refreshBox.IsChecked == true);

        matchButton.Click += async (_, _) =>
        {
            if (busy) return;
            var selected = rows.Where(row => row.Select.IsChecked == true).ToList();
            if (selected.Count == 0)
            {
                status.Text = CoreTools.Translate("Select at least one program to match.");
                return;
            }
            busy = true;
            UpdateButtons();
            int matched = 0;
            bool rateLimited = false;
            foreach (var row in selected)
            {
                row.Status.Text = CoreTools.Translate("Searching GitHub Releases...");
                var suggestion = await GitHubAdoption.SuggestAsync(row.Candidate);
                if (suggestion.RateLimited)
                {
                    row.Status.Text = suggestion.Error ?? CoreTools.Translate("GitHub API rate limit reached. Sign in to GitHub or try again later.");
                    rateLimited = true;
                    break;
                }
                if (!string.IsNullOrWhiteSpace(suggestion.FullName))
                {
                    row.Repository.Text = suggestion.FullName;
                    if (string.IsNullOrWhiteSpace(row.AssetPattern.Text))
                        row.AssetPattern.Text = DefaultPattern(row.Candidate);
                    row.Status.Text = CoreTools.Translate(
                        "Suggestion: {0} ({1}, installer {2}). Review and adjust before taking over.",
                        suggestion.FullName,
                        suggestion.TagName,
                        suggestion.AssetName);
                    matched++;
                }
                else
                {
                    row.Status.Text = suggestion.Error is { Length: > 0 } error
                        ? CoreTools.Translate("Match failed: {0}", error)
                        : CoreTools.Translate("No automatic match found. Enter owner/repo manually.");
                }
            }
            status.Text = rateLimited
                ? CoreTools.Translate("Matched {0} of {1} selected program(s) before the GitHub API rate limit was reached.", matched, selected.Count)
                : CoreTools.Translate("Matched {0} of {1} selected program(s). Review the repositories and click Take over selected.", matched, selected.Count);
            busy = false;
            UpdateButtons();
        };

        confirmButton.Click += async (_, _) =>
        {
            if (busy) return;
            var selected = rows.Where(row => row.Select.IsChecked == true).ToList();
            if (selected.Count == 0)
            {
                status.Text = CoreTools.Translate("Select at least one program to take over.");
                return;
            }
            busy = true;
            UpdateButtons();
            int succeeded = 0;
            int failed = 0;
            foreach (var row in selected)
            {
                string repository = row.Repository.Text?.Trim() ?? string.Empty;
                if (repository.Length == 0)
                {
                    row.Status.Text = CoreTools.Translate("Enter a GitHub repository as owner/repo.");
                    failed++;
                    continue;
                }
                row.Status.Text = CoreTools.Translate("Verifying repository and installer...");
                var result = await GitHubAdoption.AdoptAsync(row.Candidate, repository, row.AssetPattern.Text);
                row.Status.Text = result.Message;
                if (!result.Success)
                {
                    failed++;
                    continue;
                }
                succeeded++;
                row.Select.IsChecked = false;
                row.Select.IsEnabled = false;
                row.Repository.IsEnabled = false;
                row.AssetPattern.IsEnabled = false;
            }
            if (succeeded > 0)
            {
                status.Text = failed == 0
                    ? CoreTools.Translate("Took over {0} program(s). Reloading installed packages...", succeeded)
                    : CoreTools.Translate("Took over {0} program(s); {1} failed. See the messages in each row.", succeeded, failed);
                try
                {
                    if (InstalledPackagesLoader.Instance is { } loader)
                        await loader.ReloadPackages();
                }
                catch (Exception ex)
                {
                    status.Text = CoreTools.Translate("Took over {0} program(s), but reloading installed packages failed: {1}", succeeded, ex.Message);
                }
                onMappingsChanged?.Invoke();
            }
            else
            {
                status.Text = CoreTools.Translate("No program was taken over. Check the messages in each row.");
            }
            busy = false;
            UpdateButtons();
        };

        var card = new SettingsCard
        {
            Header = CoreTools.Translate("Take over installed programs for GitHub Releases updates"),
            Description = content,
            CornerRadius = new CornerRadius(0),
            BorderThickness = new Thickness(1, 0, 1, 0),
        };
        bool autoScanStarted = false;
        async Task AutoScanAsync()
        {
            // The settings page may be built before the installed-packages loader exists.
            for (int attempt = 0; attempt < 20 && InstalledPackagesLoader.Instance is null; attempt++)
                await Task.Delay(100);
            if (InstalledPackagesLoader.Instance is null)
            {
                status.Text = CoreTools.Translate("The installed programs list is not available yet.");
                return;
            }
            await ScanAsync(refresh: false);
        }
        card.AttachedToVisualTree += (_, _) =>
        {
            if (autoScanStarted)
                return;
            autoScanStarted = true;
            _ = AutoScanAsync();
        };
        rescanCandidates = () =>
        {
            if (!busy)
                _ = ScanAsync(false);
        };
        return card;
    }

    private SettingsCard BuildGitHubMappingCard(Action? onCandidatesChanged, out Action refreshMappings)
    {
        var rowsPanel = new StackPanel { Name = "GitHubMappingRows", Spacing = 6 };
        var emptyText = new TextBlock
        {
            Name = "GitHubMappingEmpty",
            Text = CoreTools.Translate("No programs have been taken over yet. Confirm a match in the section above to create a mapping."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8,
        };
        var scroll = new ScrollViewer
        {
            Name = "GitHubMappingScroll",
            MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 8, 0),
            Content = rowsPanel,
        };
        var status = new TextBlock { Name = "GitHubMappingStatus", TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var content = new StackPanel
        {
            Margin = new Thickness(0, 6, 0, 4),
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = CoreTools.Translate(
                        "Mappings created by taking over Local PC programs are listed here and in Installed packages under GitHub Releases. Saving a mapping re-checks the repository and installer; removing a mapping does not uninstall the program—it becomes a Local PC candidate again."),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.8,
                },
                emptyText,
                scroll,
                status,
            },
        };
        var rows = new List<(GitHubManagedMapping Mapping, TextBox Repo, TextBox Pattern, TextBlock RowStatus, StackPanel View)>();
        bool busy = false;

        static Button MappingButton(string name, string label) => new()
        {
            Name = name,
            Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
            [AutomationProperties.NameProperty] = label,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        static string PatternFor(GitHubManagedMapping mapping) =>
            mapping.AssetName?.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) == true ? "*.msi" : "*.exe";

        async Task ReloadInstalledAsync()
        {
            try
            {
                if (InstalledPackagesLoader.Instance is { } loader)
                    await loader.ReloadPackages();
            }
            catch (Exception ex)
            {
                status.Text = CoreTools.Translate("Failed to reload installed packages: {0}", ex.Message);
            }
        }

        void Refresh()
        {
            rows.Clear();
            rowsPanel.Children.Clear();
            var mappings = GitHubAdoption.ListMappings();
            emptyText.IsVisible = mappings.Count == 0;
            scroll.IsVisible = mappings.Count > 0;
            foreach (GitHubManagedMapping mapping in mappings)
            {
                int index = rows.Count;
                var name = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(mapping.DisplayVersion)
                        ? mapping.DisplayName ?? mapping.PackageId
                        : $"{mapping.DisplayName ?? mapping.PackageId}  {mapping.DisplayVersion}",
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                };
                var meta = new TextBlock
                {
                    Text = string.Join(" · ", new[]
                    {
                        CoreTools.Translate("Repository: {0}", mapping.PackageId),
                        string.IsNullOrWhiteSpace(mapping.Tag) ? null : CoreTools.Translate("Release: {0}", mapping.Tag),
                        string.IsNullOrWhiteSpace(mapping.AssetName) ? null : CoreTools.Translate("Installer: {0}", mapping.AssetName),
                    }.Where(value => !string.IsNullOrWhiteSpace(value))),
                    FontSize = 12,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                };
                var repo = new TextBox
                {
                    Name = $"GitHubMappingRepo{index}",
                    Text = mapping.PackageId,
                    PlaceholderText = CoreTools.Translate("owner/repo"),
                };
                AutomationProperties.SetName(repo, CoreTools.Translate("GitHub repository (owner/repo)"));
                var pattern = new TextBox
                {
                    Name = $"GitHubMappingPattern{index}",
                    Text = PatternFor(mapping),
                };
                AutomationProperties.SetName(pattern, CoreTools.Translate("Installer asset pattern"));
                var save = MappingButton($"GitHubMappingSave{index}", CoreTools.Translate("Save mapping"));
                var remove = MappingButton($"GitHubMappingRemove{index}", CoreTools.Translate("Remove takeover"));
                var rowStatus = new TextBlock
                {
                    Name = $"GitHubMappingRowStatus{index}",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                };
                var editors = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110"), ColumnSpacing = 8 };
                editors.Children.Add(repo);
                Grid.SetColumn(pattern, 1);
                editors.Children.Add(pattern);
                var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { save, remove } };
                var row = new StackPanel
                {
                    Spacing = 4,
                    Margin = new Thickness(0, 2, 0, 6),
                    Children = { name, meta, editors, actions, rowStatus },
                };
                rowsPanel.Children.Add(row);
                rows.Add((mapping, repo, pattern, rowStatus, row));

                save.Click += async (_, _) =>
                {
                    if (busy) return;
                    busy = true;
                    rowsPanel.IsEnabled = false;
                    rowStatus.Text = CoreTools.Translate("Updating mapping...");
                    var result = await GitHubAdoption.ChangeMappingAsync(
                        mapping.PackageId,
                        repo.Text?.Trim() ?? string.Empty,
                        pattern.Text);
                    rowStatus.Text = result.Message;
                    if (result.Success)
                    {
                        await ReloadInstalledAsync();
                        onCandidatesChanged?.Invoke();
                        Refresh();
                    }
                    rowsPanel.IsEnabled = true;
                    busy = false;
                };
                remove.Click += async (_, _) =>
                {
                    if (busy) return;
                    busy = true;
                    rowsPanel.IsEnabled = false;
                    var result = GitHubAdoption.RemoveMapping(mapping.PackageId);
                    if (result.Success)
                    {
                        status.Text = result.Message;
                        await ReloadInstalledAsync();
                        onCandidatesChanged?.Invoke();
                        Refresh();
                    }
                    else
                    {
                        rowStatus.Text = result.Message;
                    }
                    rowsPanel.IsEnabled = true;
                    busy = false;
                };
            }
        }

        refreshMappings = Refresh;
        Refresh();
        return new SettingsCard
        {
            Header = CoreTools.Translate("Taken-over GitHub Releases programs"),
            Description = content,
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            BorderThickness = new Thickness(1, 0, 1, 1),
        };
    }

    private SettingsCard BuildGitHubAuthCard()
    {
        CancellationTokenSource? active = null;
        int statusVersion = 0;
        bool deviceConfigured = GitHubReleasesAuth.GetOAuthClientIdOrNull() is not null;
        var status = new TextBlock { Name = "GitHubAuthStatus", TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        var error = new TextBlock
        {
            Name = "GitHubAuthError",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeight.SemiBold,
            Classes = { "setting-warning-text" },
            IsVisible = false,
        };
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        var detail = new TextBlock
        {
            Text = deviceConfigured
                ? CoreTools.Translate("Signing in is optional. Tokens are only sent to api.github.com.")
                : CoreTools.Translate("Device sign-in requires a GitHub OAuth app with device flow enabled. Set GitHubOAuthClientId or the UNIGETUI_GITHUB_OAUTH_CLIENT_ID environment variable, or use GitHub CLI or a personal access token."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8,
        };
        var codeText = new TextBlock
        {
            Name = "GitHubDeviceCode",
            IsVisible = false,
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var deviceHint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var deviceLink = new HyperlinkButton { Content = deviceHint, Padding = new Thickness(0) };
        var devicePanel = new StackPanel { Spacing = 4, IsVisible = false, Children = { codeText, deviceLink } };

        static Button ActionButton(string name, string label) => new()
        {
            Name = name,
            Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
            [AutomationProperties.NameProperty] = label,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var signInDevice = ActionButton("GitHubDeviceSignIn", CoreTools.Translate("Sign in with GitHub"));
        var signInGh = ActionButton("GitHubCliSignIn", CoreTools.Translate("Use GitHub CLI login"));
        var patToggle = ActionButton("GitHubPatToggle", CoreTools.Translate("Use personal access token"));
        var signOut = ActionButton("GitHubSignOut", CoreTools.Translate("Sign out"));
        var cancel = ActionButton("GitHubCancelSignIn", CoreTools.Translate("Cancel"));
        var buttonRow = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 6,
            Children = { signInDevice, signInGh, patToggle, signOut, cancel },
        };
        var patLabel = new TextBlock
        {
            Text = CoreTools.Translate("Personal access token (optional; public data needs no scopes)"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8,
        };
        var patBox = new TextBox
        {
            Name = "GitHubPatInput",
            PasswordChar = '•',
            IsUndoEnabled = false,
            PlaceholderText = CoreTools.Translate("Paste a personal access token"),
        };
        AutomationProperties.SetName(patBox, patBox.PlaceholderText!);
        var signInPat = ActionButton("GitHubPatSignIn", CoreTools.Translate("Sign in with token"));
        var patPanel = new StackPanel
        {
            Name = "GitHubPatPanel",
            Spacing = 6,
            IsVisible = false,
            Children = { patLabel, patBox, signInPat },
        };
        var content = new StackPanel
        {
            Margin = new Thickness(0, 6, 0, 4),
            Spacing = 8,
            Children = { status, error, detail, buttonRow, devicePanel, patPanel },
        };

        void UpdatePatToggleText()
        {
            string label = patPanel.IsVisible
                ? CoreTools.Translate("Hide personal access token")
                : CoreTools.Translate("Use personal access token");
            if (patToggle.Content is TextBlock text)
                text.Text = label;
            AutomationProperties.SetName(patToggle, label);
        }

        void ShowError(string? message)
        {
            error.Text = message;
            error.IsVisible = !string.IsNullOrEmpty(message);
        }

        void UpdateButtons()
        {
            bool busy = active is not null;
            signInDevice.IsEnabled = !busy && deviceConfigured;
            signInGh.IsEnabled = patToggle.IsEnabled = signInPat.IsEnabled = patBox.IsEnabled = !busy;
            signOut.IsEnabled = GitHubReleasesAuth.GetConfiguredMode() != GitHubAuthMode.Anonymous;
            cancel.IsVisible = busy;
        }

        async Task RefreshStatusAsync()
        {
            int version = ++statusVersion;
            GitHubAuthMode mode = GitHubReleasesAuth.GetConfiguredMode();
            UpdateButtons();
            if (mode == GitHubAuthMode.Anonymous)
            {
                status.Text = CoreTools.Translate("Not signed in. GitHub allows 60 anonymous API requests per hour.");
                return;
            }

            status.Text = CoreTools.Translate("Please wait...");
            bool available = await Task.Run(() => GitHubReleasesAuth.ResolveToken() is not null);
            if (version != statusVersion) return;
            if (!available)
            {
                status.Text = CoreTools.Translate("GitHub credentials are unavailable. Sign in again or sign out to use anonymous access.");
                return;
            }
            var user = await GitHubReleasesAuth.GetSignedInUserAsync();
            if (version != statusVersion) return;
            string? login = user?.Login ?? GitHubReleasesAuth.GetStoredLogin();
            if (!string.IsNullOrWhiteSpace(login) && !string.IsNullOrWhiteSpace(user?.Name))
                status.Text = CoreTools.Translate("Signed in as @{0} ({1}) · {2}", login, user!.Value.Name, mode);
            else if (!string.IsNullOrWhiteSpace(login))
                status.Text = CoreTools.Translate("Signed in as @{0} · {1}", login, mode);
            else if (mode == GitHubAuthMode.GhCli)
                status.Text = CoreTools.Translate("Signed in with the current GitHub CLI account.");
            else
                status.Text = CoreTools.Translate("Signed in.");
        }

        void ClearDeviceCode()
        {
            devicePanel.IsVisible = codeText.IsVisible = false;
            codeText.Text = deviceHint.Text = null;
            deviceLink.NavigateUri = null;
        }

        void StopSignIn()
        {
            ++statusVersion;
            var pending = active;
            active = null;
            pending?.Cancel();
            ClearDeviceCode();
            patBox.Text = string.Empty;
            patPanel.IsVisible = false;
            UpdatePatToggleText();
            ShowError(null);
            UpdateButtons();
        }

        async Task SignInAsync(Func<CancellationToken, Task<string?>> signIn)
        {
            if (active is not null || !ExtraControls.IsEnabled) return;
            using var request = new CancellationTokenSource();
            active = request;
            ShowError(null);
            UpdateButtons();
            string? failure;
            try
            {
                failure = await signIn(request.Token);
            }
            catch (Exception ex)
            {
                failure = GitHubReleasesAuth.DescribeSignInFailure(ex);
            }

            // Only the owner may end this attempt or update a page that has been reattached.
            if (active != request) return;
            active = null;
            ClearDeviceCode();
            ShowError(failure);
            if (failure is null)
            {
                patPanel.IsVisible = false;
                patBox.Text = string.Empty;
                UpdatePatToggleText();
                _ = ViewModel.ReloadManagerCommand.ExecuteAsync(null);
            }
            await RefreshStatusAsync();
        }

        async Task<string?> SignInWithDeviceAsync(CancellationToken ct)
        {
            GitHubDeviceCode code = await GitHubReleasesAuth.Default.StartDeviceFlowAsync(ct);
            ct.ThrowIfCancellationRequested();
            string expired = CoreTools.Translate("The device code expired. Start sign-in again.");
            if (code.ExpiresIn <= 0) return expired;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(code.ExpiresIn));
            codeText.Text = code.UserCode;
            deviceHint.Text = CoreTools.Translate("Open {0} and enter the code above to authorize UniGetUI.", code.VerificationUri);
            deviceLink.NavigateUri = code.VerificationUri;
            devicePanel.IsVisible = codeText.IsVisible = true;
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, code.Interval)), deadline.Token);
                    var result = await GitHubReleasesAuth.Default.PollDeviceFlowAsync(code, deadline.Token);
                    switch (result.Status)
                    {
                        case GitHubDevicePollStatus.Success:
                            return null;
                        case GitHubDevicePollStatus.Pending:
                            continue;
                        case GitHubDevicePollStatus.SlowDown:
                            code = code with { Interval = result.NewInterval ?? code.Interval + 5 };
                            continue;
                        case GitHubDevicePollStatus.Denied:
                            return CoreTools.Translate("GitHub authorization was denied.");
                        case GitHubDevicePollStatus.Expired:
                            return expired;
                        default:
                            return result.Error == GitHubReleasesAuth.StorageError
                                ? CoreTools.Translate(GitHubReleasesAuth.StorageError)
                                : CoreTools.Translate("GitHub sign-in failed.");
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                return expired;
            }
        }

        signInDevice.Click += async (_, _) =>
        {
            if (deviceConfigured) await SignInAsync(SignInWithDeviceAsync);
        };
        signInGh.Click += async (_, _) => await SignInAsync(async ct =>
            await GitHubReleasesAuth.Default.LoginWithGhCliAsync(ct) is null
                ? CoreTools.Translate("GitHub CLI is not installed, not signed in, or its token could not be validated.")
                : null);
        signInPat.Click += async (_, _) => await SignInAsync(async ct =>
        {
            string token = patBox.Text?.Trim() ?? string.Empty;
            patBox.Text = string.Empty;
            if (token.Length == 0)
                return CoreTools.Translate("Paste a GitHub personal access token first.");
            await GitHubReleasesAuth.Default.LoginWithPatAsync(token, ct);
            return null;
        });
        patToggle.Click += (_, _) =>
        {
            patPanel.IsVisible = !patPanel.IsVisible;
            if (!patPanel.IsVisible)
                patBox.Text = string.Empty;
            UpdatePatToggleText();
            UpdateButtons();
        };
        cancel.Click += async (_, _) =>
        {
            StopSignIn();
            ShowError(CoreTools.Translate("GitHub sign-in was canceled."));
            await RefreshStatusAsync();
        };
        signOut.Click += async (_, _) =>
        {
            StopSignIn();
            if (GitHubReleasesAuth.Logout())
                _ = ViewModel.ReloadManagerCommand.ExecuteAsync(null);
            else
                ShowError(CoreTools.Translate("GitHub sign-out failed. Check your credential store and try again."));
            await RefreshStatusAsync();
        };

        _stopGitHubSignIn = StopSignIn;
        DetachedFromVisualTree += (_, _) => StopSignIn();
        AttachedToVisualTree += async (_, _) => await RefreshStatusAsync();
        EnableManager.StateChanged += async (_, _) =>
        {
            if (ExtraControls.IsEnabled) await RefreshStatusAsync();
            else StopSignIn();
        };
        UpdatePatToggleText();
        UpdateButtons();

        return new SettingsCard
        {
            Header = CoreTools.Translate("GitHub sign-in"),
            Description = content,
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            BorderThickness = new Thickness(1, 0, 1, 1),
        };
    }
#endif

    private SettingsCard BuildPythonEnvironmentsCard()
    {
        var rows = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var description = new StackPanel { Spacing = 4 };
        description.Children.Add(new TextBlock
        {
            Text = CoreTools.Translate("UniGetUI only manages the Python environments checked below. Virtual environments, conda environments and embedded Pythons usually belong to other apps, so they are not managed unless you check them."),
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });
        description.Children.Add(rows);

        if (!Pip.CanOptInEnvironments())
        {
            var gate = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var (warning, change) = BuildCustomPathsWarning();
            gate.Children.Add(warning);
            Grid.SetColumn(change, 1);
            gate.Children.Add(change);
            description.Children.Add(gate);
        }

        void Fill()
        {
            rows.Children.Clear();
            List<string> interpreters = [];
            string savedPath = CoreSettings.GetDictionaryItem<string, string>(CoreSettings.K.ManagerPaths, ViewModel.Manager.Name) ?? "";
            foreach (string path in ViewModel.CandidateExecutables.Append(savedPath).Append(ViewModel.Manager.Status.ExecutablePath))
            {
                if (path.Length > 0 && File.Exists(path) && !interpreters.Any(known => Pip.IsSameEnvironment(known, path)))
                    interpreters.Add(path);
            }

            if (interpreters.Count == 0)
            {
                rows.Children.Add(new TextBlock
                {
                    Text = CoreTools.Translate("No Python interpreters were found"),
                    FontSize = 12,
                });
                return;
            }

            foreach (string path in interpreters)
                rows.Children.Add(BuildPythonEnvironmentRow(path));
        }

        Fill();
        rows.IsEnabled = !ViewModel.IsLoading;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(PackageManagerViewModel.IsLoading))
                return;

            rows.IsEnabled = !ViewModel.IsLoading;
            if (!ViewModel.IsLoading)
                Fill();
        };

        return new SettingsCard
        {
            Header = CoreTools.Translate("Python environments"),
            Description = description,
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            BorderThickness = new Thickness(1, 0, 1, 1),
        };
    }

    private Grid BuildPythonEnvironmentRow(string path)
    {
        PythonEnvironmentKind kind = Pip.ClassifyEnvironment(path);
        string kindText = kind switch
        {
            PythonEnvironmentKind.VirtualEnvironment => CoreTools.Translate("Virtual environment"),
            PythonEnvironmentKind.CondaEnvironment => CoreTools.Translate("Conda environment"),
            PythonEnvironmentKind.Embedded => CoreTools.Translate("Embedded Python"),
            PythonEnvironmentKind.StoreAlias => CoreTools.Translate("Microsoft Store alias"),
            PythonEnvironmentKind.Unknown => CoreTools.Translate("Unrecognized Python"),
            _ => CoreTools.Translate("System Python"),
        };
        if (Pip.IsSameEnvironment(ViewModel.Manager.Status.ExecutablePath, path))
            kindText += " · " + CoreTools.Translate("In use");

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var labels = new StackPanel { Spacing = 2 };
        labels.Children.Add(new TextBlock
        {
            Text = path,
            FontFamily = new FontFamily("Consolas,Cascadia Mono,Menlo,monospace"),
            TextWrapping = TextWrapping.Wrap,
        });
        labels.Children.Add(new TextBlock
        {
            Text = kindText,
            FontSize = 12,
            Opacity = 0.7,
        });
        row.Children.Add(labels);

        var manage = new CheckBox
        {
            Content = CoreTools.Translate("Manage"),
            IsChecked = Pip.IsEnvironmentManaged(path, kind)
                || (ViewModel.Manager is Pip pip && pip.IsChosenExecutable(path)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        manage.IsEnabled = Pip.CanOptInEnvironments() || Pip.IsManagedByDefault(kind) || manage.IsChecked == true;
        AutomationProperties.SetName(manage, CoreTools.Translate("Manage the Python environment at {0}", path));
        manage.IsCheckedChanged += (_, _) =>
        {
            Pip.SetEnvironmentManaged(path, manage.IsChecked == true);
            _ = ViewModel.ReloadManagerCommand.ExecuteAsync(null);
        };
        Grid.SetColumn(manage, 1);
        row.Children.Add(manage);
        return row;
    }

    private (TextBlock Warning, Button Change) BuildCustomPathsWarning()
    {
        var warning = new TextBlock
        {
            Text = CoreTools.Translate("For security reasons, changing the executable file is disabled by default"),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            Classes = { "setting-warning-text" },
        };
        var change = new Button
        {
            Content = new TextBlock { Text = CoreTools.Translate("Change this"), FontSize = 12, Classes = { "hyperlink" } },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
        };
        change.Click += (_, _) => ViewModel.NavigateToAdministratorCommand.Execute(null);
        return (warning, change);
    }

    private ButtonCard BuildVcpkgRootCard()
    {
        var vcpkgRootCard = new ButtonCard
        {
            Text = CoreTools.AutoTranslated("Change vcpkg root location"),
            ButtonText = CoreTools.AutoTranslated("Select"),
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            BorderThickness = new Thickness(1, 0, 1, 1),
        };

        var rootLabel = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Text = ViewModel.VcpkgRootPath,
        };
        var resetBtn = new Button
        {
            Content = CoreTools.Translate("Reset"),
            IsEnabled = ViewModel.IsCustomVcpkgRootSet,
            Margin = new Thickness(4, 0),
            Classes = { "secondary-action" },
        };
        AutomationProperties.SetName(resetBtn, CoreTools.Translate("Reset vcpkg root location"));
        var openBtn = new Button
        {
            Content = CoreTools.Translate("Open"),
            IsEnabled = ViewModel.IsCustomVcpkgRootSet,
            Margin = new Thickness(4, 0),
            Classes = { "secondary-action" },
        };
        AutomationProperties.SetName(openBtn, CoreTools.Translate("Open vcpkg root location"));

        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PackageManagerViewModel.VcpkgRootPath))
                rootLabel.Text = ViewModel.VcpkgRootPath;
            if (e.PropertyName == nameof(PackageManagerViewModel.IsCustomVcpkgRootSet))
            {
                resetBtn.IsEnabled = ViewModel.IsCustomVcpkgRootSet;
                openBtn.IsEnabled = ViewModel.IsCustomVcpkgRootSet;
            }
        };

        resetBtn.Click += (_, _) => ViewModel.ResetVcpkgRootCommand.Execute(null);
        openBtn.Click += (_, _) => ViewModel.OpenVcpkgRootCommand.Execute(null);

        var descPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        descPanel.Children.Add(rootLabel);
        descPanel.Children.Add(resetBtn);
        descPanel.Children.Add(openBtn);
        vcpkgRootCard.Description = descPanel;

        vcpkgRootCard.Command = ViewModel.PickVcpkgRootCommand;
        vcpkgRootCard.CommandParameter = vcpkgRootCard;
        return vcpkgRootCard;
    }

    // ── View-only: brush lookup (needs ActualThemeVariant) ───────────────────

    private void ApplyStatusBrushes()
    {
        StatusBar.Classes.Remove("status-success");
        StatusBar.Classes.Remove("status-warning");
        StatusBar.Classes.Remove("status-error");
        StatusBar.Classes.Remove("status-info");

        string cls = ViewModel.Severity switch
        {
            ManagerStatusSeverity.Success => "status-success",
            ManagerStatusSeverity.Warning => "status-warning",
            ManagerStatusSeverity.Error => "status-error",
            _ => "status-info",
        };
        StatusBar.Classes.Add(cls);
    }

    private async Task CopyPathAndFlashIcon(string? text, Button btn, SvgIcon icon)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
        btn.Content = new TextBlock { Text = "✓", FontSize = 20, VerticalAlignment = VerticalAlignment.Center };
        await Task.Delay(1000);
        btn.Content = icon;
    }
}
