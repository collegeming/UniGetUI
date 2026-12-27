#if WINDOWS
using System.Text.Json.Nodes;
using UniGetUI.Avalonia.Views.Pages;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Interface;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.Tests;

public sealed class InstallDirectoryBundleTests : IDisposable
{
    private readonly AgentSkillsSettingsTestFixture _sandbox = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"Bundle-{Guid.NewGuid():N}");
    private const string OldLocation = @"D:\Old device\Utilities\My Tool\";

    public InstallDirectoryBundleTests() => Settings.SetValue(Settings.K.DefaultPackageInstallRoot, _root);

    public void Dispose() => _sandbox.Dispose();

    private static ImportedPackage Row(IPackageManager manager, InstallOptions options, string id = "example/tool") =>
        new(new SerializablePackage
        {
            Name = "Tool",
            Id = id,
            Version = "2.0",
            InstallationOptions = options,
        }, manager, manager.DefaultSource);

    private static SerializablePackage ReadOne(string json) =>
        Assert.Single(new SerializableBundle(JsonNode.Parse(json)!).packages);

    [Theory]
    [InlineData("winget", true)]
    [InlineData("github", true)]
    [InlineData("chocolatey", true)]
    [InlineData("scoop", false)]
    [InlineData("pip", false)]
    public async Task GuiAndIpcExportDetachedOptionsAndKeepExplicitVersions(string managerId, bool portable)
    {
        var manager = PEInterface.Managers.Single(m => m.Id == managerId);
        var row = Row(manager, new InstallOptions
        {
            OverridesNextLevelOpts = true,
            Version = "1.5",
            CustomInstallLocation = OldLocation,
            Architecture = "arm64",
        });
        string gui = await PackageBundlesPage.CreateBundle([row]);
        Assert.Equal(gui, await IpcBundleApi.CreateBundleAsync([row]));
        var raw = ReadOne(gui);
        Assert.Equal("2.0", raw.Version);
        Assert.Equal("1.5", raw.InstallationOptions.Version);
        Assert.Equal("arm64", raw.InstallationOptions.Architecture);
        Assert.Equal(portable ? "My Tool" : "", raw.InstallationOptions.InstallFolderAlias);
        Assert.Equal(portable ? "" : OldLocation, raw.InstallationOptions.CustomInstallLocation);
        Assert.Equal(OldLocation, row.installation_options.CustomInstallLocation);
        Assert.Empty(row.installation_options.InstallFolderAlias);
        var exact = ReadOne(await IpcBundleApi.CreateBundleAsync([row], keepAbsoluteDirectories: true));
        Assert.Equal(OldLocation, exact.InstallationOptions.CustomInstallLocation);
    }

    [Fact]
    public async Task LegacyPathsFollowThisDeviceWithoutChangingTheInputOrTheSecurityReport()
    {
        var manager = PEInterface.GitHub!;
        var row = Row(manager, new InstallOptions
        {
            OverridesNextLevelOpts = true,
            Version = "1.5",
            CustomInstallLocation = OldLocation,
        });
        var bundle = new SerializableBundle { packages = [await row.AsSerializableAsync()] };
        ImportedPackage Import(bool? keep = null)
        {
            var (packages, report) = BundlePolicy.Import(bundle, [manager], keep);
            Assert.Contains(report.Contents.Values.SelectMany(p => p.Entries), e => e.Value == OldLocation);
            return Assert.IsType<ImportedPackage>(Assert.Single(packages));
        }

        var relocated = Import();
        Assert.Equal("My Tool", relocated.installation_options.InstallFolderAlias);
        var entry = Assert.Single(await BundlePolicy.PreflightAsync([relocated]));
        Assert.True(entry.CanInstall, entry.Error);
        Assert.Equal(Path.Combine(_root, "GitHub", "My Tool"), entry.TargetDirectory);
        Assert.Empty(entry.Options!.CustomInstallLocation);
        Assert.Equal("1.5", entry.Options.Version);
        Assert.True(entry.Options.VersionIsExplicit);
        Assert.Equal(OldLocation, Import(true).installation_options.CustomInstallLocation);
        Settings.Set(Settings.K.DefaultPackageInstallRoot, false);
        Assert.Equal(OldLocation, Import().installation_options.CustomInstallLocation);
        Assert.False(Assert.Single(await BundlePolicy.PreflightAsync([relocated])).CanInstall);
        Assert.Equal(OldLocation, bundle.packages[0].InstallationOptions.CustomInstallLocation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAnActiveExplicitLocationCanOverrideAnAlias(bool enabled)
    {
        if (!enabled) Settings.Set(Settings.K.DefaultPackageInstallRoot, false);
        var row = Row(PEInterface.GitHub!, new InstallOptions
        {
            InstallFolderAlias = @"..\outside",
            CustomInstallLocation = Path.Combine(_root, "Explicit"),
        });
        Assert.False(Assert.Single(await BundlePolicy.PreflightAsync([row])).CanInstall);
        if (!enabled)
        {
            int generation = InstallOptionsFactory.SavedGeneration;
            await Assert.ThrowsAsync<InvalidDataException>(() => row.LoadOptionsForInstallationAsync(row));
            await Assert.ThrowsAsync<InvalidDataException>(() => row.RegisterAndGetPackageAsync());
            Assert.Equal(generation, InstallOptionsFactory.SavedGeneration);
        }

        row.installation_options.OverridesNextLevelOpts = true;
        var entry = Assert.Single(await BundlePolicy.PreflightAsync([row]));
        Assert.True(entry.CanInstall, entry.Error);
        Assert.Equal(row.installation_options.CustomInstallLocation, entry.TargetDirectory);
    }

    [Fact]
    public async Task WithoutRootExplicitAdapterPathsStillConflictAndInactiveVersionsStayInactive()
    {
        Settings.Set(Settings.K.DefaultPackageInstallRoot, false);
        var manager = PEInterface.GitHub!;
        var rows = new[] { "a", "b", "c" }.Select(id => Row(manager, new InstallOptions
        {
            OverridesNextLevelOpts = id != "c",
            CustomInstallLocation = _root,
            Version = "1.5",
        }, $"example/{id}")).ToArray();
        var bundle = new SerializableBundle(JsonNode.Parse(await BundlePolicy.ExportAsync(rows))!);
        var (packages, _) = BundlePolicy.Import(bundle, [manager]);
        var plan = await BundlePolicy.PreflightAsync(packages);
        Assert.All(plan.Take(2), entry =>
        {
            Assert.False(entry.CanInstall);
            Assert.Equal(_root, entry.TargetDirectory);
        });
        Assert.True(plan[2].CanInstall, plan[2].Error);
        Assert.Equal(InstallOptionsFactory.LoadForManager(manager).Version, plan[2].Options!.Version);
        Assert.False(plan[2].Options!.VersionIsExplicit);
    }

    [Fact]
    public async Task PreflightFlagsEveryOverlappingTargetButNotASiblingWithTheSamePrefix()
    {
        var rows = new[] { "Tools/Child", "TOOLS/", "tools", "ToolsPlus" }.Select((path, i) =>
            Row(PEInterface.GitHub!, new InstallOptions
            {
                OverridesNextLevelOpts = true,
                CustomInstallLocation = Path.Combine(_root, path),
            }, $"example/tool{i}")).ToArray();
        var plan = await BundlePolicy.PreflightAsync(rows);
        Assert.All(plan.Take(3), entry => Assert.False(entry.CanInstall));
        Assert.True(plan[3].CanInstall, plan[3].Error);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task PreflightRejectsPopulatedNewFoldersButLeavesReinstallsUpdatesAndScoopAlone()
    {
        var fresh = Row(PEInterface.GitHub!, new InstallOptions());
        var installed = Row(PEInterface.GitHub!, new InstallOptions(), "example/installed");
        var update = Row(PEInterface.GitHub!, new InstallOptions(), "example/update");
        var scoop = Row(PEInterface.Scoop!, new InstallOptions(), "tool");
        installed.Tag = PackageTag.AlreadyInstalled;
        update.Tag = PackageTag.IsUpgradable;
        string target = Path.Combine(_root, "GitHub", "Tool");
        try
        {
            Directory.CreateDirectory(Path.Combine(target, "data"));
            Directory.CreateDirectory(Path.Combine(_root, "Scoop", "apps", "tool", "current"));
            var plan = await BundlePolicy.PreflightAsync([fresh, installed, update, scoop]);
            Assert.False(plan[0].CanInstall);
            Assert.Contains(target, plan[0].Error);
            Assert.All(plan.Skip(1), entry => Assert.True(entry.CanInstall, entry.Error));
            Assert.Empty(plan[1].TargetDirectory);
            Assert.Empty(plan[2].TargetDirectory);
            Assert.True(Assert.Single(await BundlePolicy.PreflightAsync([installed], includeInstalled: false)).SkipInstalled);
        }
        finally
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingTheRootNeverActivatesAnInactiveVersion(bool useRoot)
    {
        if (!useRoot) Settings.Set(Settings.K.DefaultPackageInstallRoot, false);
        var manager = PEInterface.GitHub!;
        var row = Row(manager, new InstallOptions { Version = "1.5", OverridesNextLevelOpts = false });
        var options = await row.LoadOptionsForInstallationAsync(row);
        Assert.Equal(InstallOptionsFactory.LoadForManager(manager).Version, options.Version);
        Assert.False(options.VersionIsExplicit);
        var pinned = ReadOne(await BundlePolicy.ExportAsync([row], versionMode: BundlePolicy.PinCurrent));
        Assert.Equal("2.0", pinned.InstallationOptions.Version);
        Assert.Equal("1.5", row.installation_options.Version);
        pinned.InstallationOptions.Version = " Latest ";
        var invalid = new ImportedPackage(pinned, manager, manager.DefaultSource);
        Assert.False(Assert.Single(await BundlePolicy.PreflightAsync([invalid])).CanInstall);
    }

    [Theory]
    [InlineData(BundlePolicy.LatestStable, "", false)]
    [InlineData(BundlePolicy.PinCurrent, "2.0", true)]
    public async Task VersionChoiceDoesNotFreezeOtherManagerDefaults(string mode, string selected, bool preRelease)
    {
        var manager = PEInterface.GitHub!;
        var defaults = InstallOptionsFactory.LoadForManager(manager);
        try
        {
            var row = Row(manager, new InstallOptions
            {
                OverridesNextLevelOpts = false,
                InstallFolderAlias = "Alias",
                CustomInstallLocation = OldLocation,
                BundleScopeIsExplicit = true,
                InstallationScope = "User",
            }, $"example/tool-{Guid.NewGuid():N}");
            string content = await PackageBundlesPage.CreateBundle([row], versionMode: mode);
            Assert.DoesNotContain("Old device", content);
            var raw = ReadOne(content);
            Assert.False(raw.InstallationOptions.OverridesNextLevelOpts);
            Assert.Equal("Alias", raw.InstallationOptions.InstallFolderAlias);
            Assert.Equal(selected, raw.InstallationOptions.Version);
            Assert.Empty(row.installation_options.BundleVersionMode);
            Assert.Empty(row.installation_options.Version);

            InstallOptionsFactory.SaveForManager(new InstallOptions
            {
                Architecture = "arm64",
                PreRelease = true,
                Version = "3.0",
                InstallationScope = "Machine",
            }, manager);
            var imported = new ImportedPackage(raw, manager, manager.DefaultSource);
            var options = await imported.LoadOptionsForInstallationAsync(imported);
            Assert.Equal(mode, options.BundleVersionMode);
            Assert.Equal(selected, options.Version);
            Assert.Equal(preRelease, options.PreRelease);
            Assert.Equal("arm64", options.Architecture);
            Assert.Equal("User", options.InstallationScope);
            Assert.Equal("Alias", options.InstallFolderAlias);
            Assert.Empty(options.CustomInstallLocation);

            var registered = await imported.RegisterAndGetPackageAsync();
            var saved = InstallOptionsFactory.LoadForPackage(registered);
            Assert.False(saved.OverridesNextLevelOpts);
            Assert.False(saved.BundleScopeIsExplicit);
            Assert.Empty(saved.BundleVersionMode);
            Assert.Empty(saved.CustomInstallLocation);
            Assert.Equal("Alias", saved.InstallFolderAlias);
        }
        finally
        {
            InstallOptionsFactory.SaveForManager(defaults, manager);
        }
    }

    [Fact]
    public async Task PreflightReportsBadSourcesManagersAndAliasesAndPreviewsScoopSeparately()
    {
        var missing = new SerializablePackage { Id = "bad", ManagerName = "missing-manager", Source = "bad-source" };
        var badSource = new SerializablePackage { Id = "bad", ManagerName = "winget", Source = "missing-source" };
        var (invalid, _) = BundlePolicy.Import(new SerializableBundle { packages = [missing, badSource] }, PEInterface.Managers);
        var alias = Row(PEInterface.GitHub!, new InstallOptions { InstallFolderAlias = @"..\outside" });
        var scoop = Row(PEInterface.Scoop!, new InstallOptions { OverridesNextLevelOpts = true }, "tool");
        var plan = await BundlePolicy.PreflightAsync([.. invalid, alias, scoop]);
        Assert.Contains("missing-manager", plan[0].Error);
        Assert.All(plan.Take(3), entry => Assert.False(entry.CanInstall));
        Assert.True(plan[3].CanInstall, plan[3].Error);
        Assert.Equal(Path.Combine(_root, "Scoop", "apps", "tool"), plan[3].TargetDirectory);
        Settings.SetDictionaryItem(Settings.K.DisabledManagers, scoop.Manager.Name, true);
        var disabled = Assert.Single(await BundlePolicy.PreflightAsync([scoop]));
        Assert.False(disabled.CanInstall);
        Assert.Contains(scoop.Manager.DisplayName, disabled.Error);
    }

    [Fact]
    public async Task IpcPreviewDetectsBothSidesOfConflictsAndNeverRegistersPackages()
    {
        var bundles = PackageBundlesLoader.Instance;
        var installed = InstalledPackagesLoader.Instance;
        var updates = UpgradablePackagesLoader.Instance;
        try
        {
            _ = new InstalledPackagesLoader([]);
            _ = new UpgradablePackagesLoader([]);
            _ = new PackageBundlesLoader_I(PEInterface.Managers);
            var rows = new[] { "Same", "same", "Unique" }.Select((alias, index) => Row(PEInterface.GitHub!,
                new InstallOptions { OverridesNextLevelOpts = true, CustomInstallLocation = $@"D:\Old\{alias}" },
                $"example/tool{index}")).ToArray();
            string input = await PackageBundlesPage.CreateBundle(rows, keepAbsoluteDirectories: true);
            int generation = InstallOptionsFactory.SavedGeneration;
            await IpcBundleApi.ImportBundleAsync(new IpcBundleImportRequest { Content = input });
            var result = await IpcBundleApi.InstallBundleAsync(new IpcBundleInstallRequest { PreviewOnly = true });
            Assert.Equal(3, result.RequestedCount);
            Assert.Equal(2, result.FailedCount);
            Assert.Equal(0, result.SucceededCount);
            Assert.Single(result.Results, r => r.OperationStatus == "preview");
            Assert.All(result.Bundle.Packages.Take(2), p => Assert.NotEmpty(p.PreflightError!));
            var available = result.Bundle.Packages[2];
            Assert.Equal(Path.Combine(_root, "GitHub", "Unique"), available.TargetDirectory);
            var exported = await IpcBundleApi.ExportBundleAsync();
            Assert.DoesNotContain("CustomInstallLocation", exported.Content);
            Assert.Equal(generation, InstallOptionsFactory.SavedGeneration);
            Assert.False(Directory.Exists(_root));
        }
        finally
        {
            PackageBundlesLoader.Instance = bundles;
            InstalledPackagesLoader.Instance = installed;
            UpgradablePackagesLoader.Instance = updates;
        }
    }
}
#endif
