#if WINDOWS
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.ChocolateyManager;
using UniGetUI.PackageEngine.Managers.GitHubManager;
using UniGetUI.PackageEngine.Managers.ScoopManager;
using UniGetUI.PackageEngine.Managers.WingetManager;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using Policy = UniGetUI.PackageEngine.PackageClasses.InstallDirectoryPolicy;

namespace UniGetUI.PackageEngine.Tests;

[Collection(WinGetManagerTestCollection.Name)]
public sealed class InstallDirectoryPolicyTests : IDisposable
{
    private readonly IsolatedUserConfigurationFixture _configuration = new();
    private readonly Func<string, CancellationToken, Task<bool>>? _confirm = Policy.ConfirmFallback;
    private string Root => Path.Join(_configuration.DataDirectory, "安装 目录");

    public InstallDirectoryPolicyTests()
    {
        Policy.ConfirmFallback = null;
        Settings.SetValue(Settings.K.DefaultPackageInstallRoot, Root);
    }

    public void Dispose()
    {
        Policy.ConfirmFallback = _confirm;
        _configuration.Dispose();
    }

    private static Package App(IPackageManager manager, string id = "Contoso.DirectoryTest") =>
        new("测试 App", id, "1.0", manager.DefaultSource, manager);

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData(@"..\escape")]
    [InlineData("one/two")]
    [InlineData(@"C:\Apps")]
    [InlineData(@"\\server\share")]
    [InlineData("nUl.txt")]
    [InlineData("COM1 .exe")]
    [InlineData("LPT².log")]
    [InlineData("CONOUT$")]
    [InlineData("app.")]
    [InlineData("app ")]
    [InlineData("app:stream")]
    [InlineData("%TEMP%")]
    [InlineData("PROGRA~1")]
    [InlineData("a\"b")]
    [InlineData("a|b")]
    [InlineData("a\nb")]
    public void AliasMustBeOneSafeWindowsFolder(string alias) =>
        Assert.Throws<InvalidDataException>(() => Policy.ValidateAlias(alias));

    [Theory]
    [InlineData(@"relative\apps")]
    [InlineData(@"C:apps")]
    [InlineData(@"C:\")]
    [InlineData(@"\apps")]
    [InlineData(@"\\server\share\apps")]
    [InlineData(@"\\?\C:\apps")]
    [InlineData(@"C:\apps\..\elsewhere")]
    [InlineData("C:/apps/./child")]
    [InlineData(@"C:\apps\aux\child")]
    public void RootRejectsUnsafePaths(string path) =>
        Assert.Throws<InvalidDataException>(() => Policy.ValidateRoot(path));

    [Fact]
    public void WindowsAndItsDescendantsAreNotInstallTargets()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.Throws<InvalidDataException>(() => Policy.ValidateRoot(windows));
        Assert.Throws<InvalidDataException>(() => Policy.ValidateTarget(Path.Join(windows, "System32")));
    }

    [Fact]
    public void MissingFoldersAreAllowedButFilesCannotBeTargetsOrAncestors()
    {
        Assert.Equal(Root, Policy.ValidateRoot(Root.Replace('\\', '/') + "/"));
        Assert.False(Directory.Exists(Root));
        File.WriteAllText(Root, "occupied");
        Assert.Throws<InvalidDataException>(() => Policy.ValidateTarget(Root));
        Assert.Throws<InvalidDataException>(() => Policy.ValidateTarget(Path.Join(Root, "child")));
    }

    [Theory]
    [InlineData("github/owner=inno")]
    [InlineData("github/../app=nsis")]
    [InlineData("chocolatey/tool/extra=inno")]
    [InlineData("winget/Contoso.App=nsis")]
    [InlineData("chocolatey/tool=msi:OTHER")]
    [InlineData("github/org/app=inno /silent")]
    [InlineData("github/org/app=inno\nGitHub/ORG/App=nsis")]
    public void InvalidOrDuplicateRulesAreRejected(string rules) =>
        Assert.Throws<InvalidDataException>(() => Policy.ValidateRules(rules));

    [Fact]
    public void UnavailableDriveIsNotTreatedAsAnEmptyFolder()
    {
        var drives = Directory.GetLogicalDrives();
        for (char letter = 'Z'; letter >= 'A'; letter--)
        {
            string root = $@"{letter}:\";
            if (drives.Contains(root, StringComparer.OrdinalIgnoreCase))
                continue;
            Assert.Throws<InvalidDataException>(() => Policy.ValidateRoot(root + "Apps"));
            return;
        }
    }

    [Fact]
    public void RulesMatchRealManagerIdsAndOnlyTheNamedPackage()
    {
        var github = App(new GitHub(), "owner/My-App");
        var chocolatey = App(new Chocolatey(), "tool.install");
        Assert.Equal("github", github.Manager.Id);
        Assert.Equal("chocolatey", chocolatey.Manager.Id);

        const string rules = "# installers\r\n\r\nGitHub/owner/my-app = msi:INSTALLDIR\r\nchocolatey/TOOL.INSTALL=nsis";
        Policy.ValidateRules(rules);
        Settings.SetValue(Settings.K.PackageInstallRules, rules);
        Assert.Equal("msi:INSTALLDIR", Policy.GetRule(github));
        Assert.Equal("nsis", Policy.GetRule(chocolatey));
        Assert.Empty(Policy.GetRule(App(chocolatey.Manager, "tool")));
        Assert.Equal(Path.Join(Root, "GitHub", github.Name), Policy.Preview(github, new()));
        Assert.Equal(Path.Join(Root, "Chocolatey", chocolatey.Name), Policy.Preview(chocolatey, new()));
    }

    [Fact]
    public void ExplicitLocationBeatsAliasWhichBeatsInheritedLocation()
    {
        var package = App(new WinGet());
        string location = Path.Join(_configuration.DataDirectory, "Custom");
        var options = new InstallOptions { CustomInstallLocation = location };
        Assert.Equal(location, Policy.Preview(package, options));
        options.InstallFolderAlias = @"..\escape";
        Assert.Throws<InvalidDataException>(() => Policy.Preview(package, options));
        options.InstallFolderAlias = "我的 工具";
        Assert.Equal(Path.Join(Root, "WinGet", options.InstallFolderAlias), Policy.Preview(package, options));
        options.CustomInstallLocationIsExplicit = true;
        Assert.Equal(location, Policy.Preview(package, options));
    }

    [Fact]
    public void UnsetRootPreservesLegacyLocationAndIgnoresAlias()
    {
        Settings.SetValue(Settings.K.DefaultPackageInstallRoot, "");
        var package = App(new WinGet());
        var options = new InstallOptions { InstallFolderAlias = "Alias" };
        Assert.Empty(Policy.Preview(package, options));
        options.CustomInstallLocation = @"%LOCALAPPDATA%\Legacy";
        Assert.Equal(options.CustomInstallLocation, Policy.Preview(package, options));
    }

    [Theory]
    [InlineData("github")]
    [InlineData("chocolatey")]
    public async Task ExplicitAdapterPathStillGetsCheckedAfterRootReset(string managerId)
    {
        Settings.SetValue(Settings.K.DefaultPackageInstallRoot, "");
        Settings.SetValue(Settings.K.PackageInstallRules, "chocolatey/tool.install=nsis");
        var package = managerId == "github" ? App(new GitHub(), "owner/tool") : App(new Chocolatey(), "tool.install");
        string target = Path.Join(Root, "custom");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Join(target, "keep.txt"), "original");
        var options = new InstallOptions { CustomInstallLocation = target, CustomInstallLocationIsExplicit = true };
        using var operation = new InstallPackageOperation(package, options, IgnoreParallelInstalls: true);
        try
        {
            Assert.Equal(Policy.CheckEmptyFolder(target), await operation.CheckInstallDirectoryAsync());
            Assert.NotNull(Policy.CheckEmptyFolder(target));
            Assert.Equal(target, options.CustomInstallLocation);
        }
        finally
        {
            operation.ReleaseInstallDirectory();
        }
    }

    [Fact]
    public void ResultDistinguishesVerifiedDifferentAndUnknownLocations()
    {
        string same = Root.ToUpperInvariant().Replace('\\', '/') + "/";
        string other = Root + "-other";
        Assert.Equal(CoreTools.Translate("Installation folder verified: {0}", same), Policy.DescribeResult(Root, same));
        Assert.Equal(CoreTools.Translate("Requested folder: {0}. Actual installation folder: {1}.", Root, other),
            Policy.DescribeResult(Root, other));
        Assert.Equal(CoreTools.Translate("Requested folder: {0}. The actual installation folder could not be verified.", Root),
            Policy.DescribeResult(Root, null));
    }

    [Theory]
    [InlineData("Strict", true, false)]
    [InlineData("Compatible", false, true)]
    [InlineData("Ask", null, false)]
    [InlineData("Ask", false, false)]
    [InlineData("Ask", true, true)]
    [InlineData("", true, true)]
    public async Task FallbackPromptsOnlyInAskMode(string mode, bool? answer, bool allowed)
    {
        Settings.SetValue(Settings.K.PackageInstallLocationMode, mode);
        var package = App(new WinGet());
        var options = new InstallOptions { CustomInstallLocation = Root };
        int prompts = 0;
        if (answer is bool choice)
            Policy.ConfirmFallback = (message, _) =>
            {
                prompts++;
                Assert.Contains(package.Name, message);
                Assert.Contains(Root, message);
                Assert.Contains("test reason", message);
                return Task.FromResult(choice);
            };

        Assert.Equal(allowed, await Policy.AllowFallbackAsync(package, options, "test reason", default));
        Assert.Equal(answer.HasValue && mode is "Ask" or "" ? 1 : 0, prompts);
    }

    [Fact]
    public async Task WinGetUsesPreviewAsOneInstallArgumentWithoutRetargetingUpdates()
    {
        var manager = new WinGet();
        Assert.Equal("winget", manager.Id);
        var package = App(manager);
        var options = new InstallOptions { InstallFolderAlias = "工具 Suite" };
        string preview = Policy.Preview(package, options);
        Assert.Equal(Path.Join(Root, "WinGet", options.InstallFolderAlias), preview);

        using var install = new InstallPackageOperation(package, options, IgnoreParallelInstalls: true);
        var upgrade = new Package(package.Name, package.Id, "1.0", "2.0", package.Source, manager);
        using var update = new UpdateProbe(upgrade, options);
        var readArp = WinGetPkgOperationHelper.ReadPortableArpEntry;
        var factory = NativeWinGetHelper.ExternalFactory;
        try
        {
            WinGetPkgOperationHelper.ReadPortableArpEntry = _ => null;
            NativeWinGetHelper.ExternalFactory = null;
            Assert.Null(await install.CheckInstallDirectoryAsync());
            Assert.NotSame(options, install.Options);
            Assert.Equal(preview, install.Options.CustomInstallLocation);
            Assert.Empty(options.CustomInstallLocation);

            var args = Arguments(package, install.Options, OperationType.Install);
            Assert.Single(args, arg => arg == "--location");
            Assert.Equal(preview, args[args.IndexOf("--location") + 1]);

            Assert.Null(await update.CheckAsync());
            Assert.Empty(update.Options.CustomInstallLocation);
            Assert.DoesNotContain("--location", Arguments(upgrade, update.Options, OperationType.Update));
        }
        finally
        {
            NativeWinGetHelper.ExternalFactory = factory;
            WinGetPkgOperationHelper.ReadPortableArpEntry = readArp;
            install.ReleaseInstallDirectory();
            update.ReleaseInstallDirectory();
        }

        List<string> Arguments(Package item, InstallOptions effective, OperationType role) =>
            WinGetPkgOperationHelper.SplitWindowsArguments(string.Join(' ',
                manager.OperationHelper.GetParameters(item, effective, role))).ToList();
    }

    private sealed class UpdateProbe(Package package, InstallOptions options)
        : UpdatePackageOperation(package, options, IgnoreParallelInstalls: true)
    {
        public Task<string?> CheckAsync() => RefusalBeforeStartAsync();
    }

    [Fact]
    public async Task RetryUsesTheNewRootOrRestoresTheOriginalLocationWhenDisabled()
    {
        var package = App(new WinGet());
        using var install = new InstallPackageOperation(package, new(), IgnoreParallelInstalls: true);
        try
        {
            string first = Policy.Preview(package, new());
            Directory.CreateDirectory(first);
            File.WriteAllText(Path.Join(first, "existing.txt"), "keep");
            Assert.NotNull(await install.CheckInstallDirectoryAsync());

            Settings.SetValue(Settings.K.DefaultPackageInstallRoot, Root + "-new");
            Assert.Null(await install.CheckInstallDirectoryAsync());
            Assert.Equal(Policy.Preview(package, new()), install.Options.CustomInstallLocation);

            Settings.SetValue(Settings.K.DefaultPackageInstallRoot, "");
            Assert.Null(await install.CheckInstallDirectoryAsync());
            Assert.Empty(install.Options.CustomInstallLocation);
        }
        finally
        {
            install.ReleaseInstallDirectory();
        }
    }

    private sealed class LocalScoop(string root) : Scoop, IScoopInstallRoot
    {
        string IScoopInstallRoot.GetAppsDirectory(IPackage package, InstallOptions options) =>
            Path.Join(root, "Scoop", "apps");
    }

    [Fact]
    public async Task ScoopAutoRetryChecksTheNewScopeWithoutRepeatingAnApprovedPrompt()
    {
        var package = App(new LocalScoop(Root));
        int prompts = 0;
        Policy.ConfirmFallback = (_, _) => Task.FromResult(++prompts == 1);
        using var install = new InstallPackageOperation(package, new(), IgnoreParallelInstalls: true);
        try
        {
            Assert.Null(await install.CheckInstallDirectoryAsync());
            Assert.Equal(0, prompts);
            package.OverridenOptions.Scope = PackageScope.Global;
            Assert.Null(await install.CheckInstallDirectoryAsync(beforeExecution: true));
            Assert.Null(await install.CheckInstallDirectoryAsync(beforeExecution: true));
            Assert.Equal(1, prompts);
            Assert.Empty(install.Options.CustomInstallLocation);
            Settings.SetValue(Settings.K.PackageInstallLocationMode, "Strict");
            Assert.NotNull(await install.CheckInstallDirectoryAsync(beforeExecution: true));
            Assert.Equal(1, prompts);
        }
        finally
        {
            install.ReleaseInstallDirectory();
        }
    }

    private sealed class GatedInventory(IPackageManager manager, Task gate) : InstalledPackagesLoader([manager])
    {
        protected override bool WillQueryAnyManager() => false;
        protected override Task WaitBeforeLoadingFromManagerAsync(IPackageManager manager) => gate;
        protected override Task WhenAddingPackage(IPackage package) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitsForAnActiveInventoryButNeverRetargetsAnExistingOrUnverifiedPackage(bool failed)
    {
        var manager = new PackageManagerBuilder().WithName("winget").WithInstalledPackages(m =>
        {
            if (!failed)
                return [App(m)];
            PackageListingScope.ReportIncomplete(new IOException("incomplete inventory"));
            return [];
        }).Build();
        using var install = new InstallPackageOperation(App(manager), new(), IgnoreParallelInstalls: true);
        var previous = InstalledPackagesLoader.Instance;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new GatedInventory(manager, gate.Task);
        var load = loader.ReloadPackages();
        try
        {
            var check = install.CheckInstallDirectoryAsync();
            Assert.False(check.IsCompleted);
            gate.SetResult();
            Assert.Equal(failed, await check.WaitAsync(TimeSpan.FromSeconds(10)) is not null);
            Assert.Empty(install.Options.CustomInstallLocation);
        }
        finally
        {
            gate.TrySetResult();
            InstalledPackagesLoader.Instance = previous;
            await load;
            install.ReleaseInstallDirectory();
        }
    }

    [Theory]
    [InlineData(@"C:\Apps\Tool", @"c:/APPS/tool/", true)]
    [InlineData(@"C:\Apps\Tool", @"c:\Apps\tool\Other", true)]
    [InlineData(@"C:\Apps\Tool", @"C:\Apps\Toolbox", false)]
    [InlineData(@"C:\Apps\Tool", @"D:\Apps\Tool", false)]
    [InlineData(@"C:\Apps\Tool", "", false)]
    public void FolderConflictsRespectDirectoryBoundaries(string first, string second, bool conflict)
    {
        Assert.Equal(conflict, Policy.Overlap(first, second));
        Assert.Equal(conflict, Policy.Overlap(second, first));
    }

    [Fact]
    public async Task ConcurrentInstallsCannotReserveNestedFolders()
    {
        var package = App(new WinGet());
        string target = Policy.Preview(package, new());
        using var first = new InstallPackageOperation(package, new(), IgnoreParallelInstalls: true);
        using var nested = new InstallPackageOperation(App(package.Manager, "Contoso.Other"), new()
        {
            CustomInstallLocation = Path.Join(target, "subfolder"),
            CustomInstallLocationIsExplicit = true,
        }, IgnoreParallelInstalls: true);
        try
        {
            Assert.Null(await first.CheckInstallDirectoryAsync());
            Assert.NotNull(await nested.CheckInstallDirectoryAsync());
            first.ReleaseInstallDirectory();
            Assert.Null(await nested.CheckInstallDirectoryAsync());
        }
        finally
        {
            nested.ReleaseInstallDirectory();
            first.ReleaseInstallDirectory();
        }
    }

    [Fact]
    public async Task PopulatedOrReservedFoldersAreBlockedUntilAvailable()
    {
        var manager = new WinGet();
        var package = App(manager);
        string target = Policy.Preview(package, new());
        Assert.Equal(Path.Join(Root, "WinGet", package.Name), target);
        Directory.CreateDirectory(target);
        string file = Path.Join(target, "existing.txt");
        File.WriteAllText(file, "keep");
        using var first = new InstallPackageOperation(package, new(), IgnoreParallelInstalls: true);
        using var second = new InstallPackageOperation(App(manager, "Contoso.Other"), new(), IgnoreParallelInstalls: true);
        try
        {
            Assert.NotNull(await first.CheckInstallDirectoryAsync());
            Assert.Equal("keep", File.ReadAllText(file));
            File.Delete(file);
            Assert.Null(await first.CheckInstallDirectoryAsync());
            Assert.Null(await first.CheckInstallDirectoryAsync(beforeExecution: true));
            Assert.NotNull(await second.CheckInstallDirectoryAsync());
            File.WriteAllText(file, "created by pre-command");
            Assert.NotNull(await first.CheckInstallDirectoryAsync(beforeExecution: true));
            File.Delete(file);
            first.ReleaseInstallDirectory();
            Assert.Null(await second.CheckInstallDirectoryAsync());
        }
        finally
        {
            first.ReleaseInstallDirectory();
            second.ReleaseInstallDirectory();
        }
    }
}
#endif
