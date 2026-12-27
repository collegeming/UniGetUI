#if WINDOWS
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.ChocolateyManager;
using UniGetUI.PackageEngine.Managers.ScoopManager;
using UniGetUI.PackageEngine.Managers.WingetManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

[Collection(ChocolateyManagerTestCollection.Name)]
public sealed class SourceDirectoryAdapterTests : IDisposable
{
    private const string Target = @"C:\UniGetUI Apps\工具 (x64)";
    private readonly DirectoryInfo _settings = Directory.CreateTempSubdirectory();

    public SourceDirectoryAdapterTests()
    {
        CoreData.TEST_DataDirectoryOverride = _settings.FullName;
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
    }

    public void Dispose()
    {
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        _settings.Delete(recursive: true);
    }

    private static Package ChocolateyPackage(string rule = "inno")
    {
        Settings.SetValue(Settings.K.PackageInstallRules, $"chocolatey/example.install={rule}");
        return new PackageBuilder().WithManager(new Chocolatey()).WithId("example.install")
            .WithOptions(new OverridenInstallationOptions(runAsAdministrator: false)).Build();
    }

    [Theory]
    [InlineData("inno", "/DIR=\"{0}\"")]
    [InlineData("nsis", "/D={0}")]
    [InlineData("msi:INSTALLDIR", "INSTALLDIR=\"{0}\"")]
    [InlineData("msi:APPDIR", "APPDIR=\"{0}\"")]
    [InlineData("msi:APPLICATIONFOLDER", "APPLICATIONFOLDER=\"{0}\"")]
    [InlineData("msi:INSTALLFOLDER", "INSTALLFOLDER=\"{0}\"")]
    [InlineData("msi:TARGETDIR", "TARGETDIR=\"{0}\"")]
    public void ChocolateyPassesOneNativeArgumentAndKeepsUnrelatedSettings(string rule, string format)
    {
        var package = ChocolateyPackage(rule);
        var options = new InstallOptions
        {
            CustomInstallLocation = Target + @"\",
            CustomParameters_Install = ["--params", "\"/NoIcons /NoDesktop\""],
        };
        var parameters = package.Manager.OperationHelper.GetParameters(package, options, OperationType.Install);
        var argv = WinGetPkgOperationHelper.SplitWindowsArguments(string.Join(' ', parameters));
        Assert.Equal(["install", "example.install", "-y", "--no-progress", "--install-arguments",
            string.Format(format, Target), "--params", "/NoIcons /NoDesktop"], argv);
        Assert.Equal(["--params", "\"/NoIcons /NoDesktop\""], options.CustomParameters_Install);
    }

    [Theory]
    [InlineData("inno", "'/DIR=\"\"C:\\Apps\\O''Neil $App\"\"'")]
    [InlineData("msi:INSTALLDIR", "'INSTALLDIR=\"\"C:\\Apps\\O''Neil $App\"\"'")]
    [InlineData("nsis", "'/D=C:\\Apps\\O''Neil $App'")]
    public void ChocolateyExportsPowerShellLiteralsNotExpressions(string rule, string literal)
    {
        var package = ChocolateyPackage(rule);
        var options = new InstallOptions { CustomInstallLocation = @"C:\Apps\O'Neil $App" };
        string command = StandaloneCommand.Build(package, options, OperationType.Install);
        Assert.EndsWith(" --install-arguments " + literal, command);

        var imported = new ImportedPackage(
            new() { Id = package.Id, Name = package.Name, Version = package.VersionString, InstallationOptions = options },
            package.Manager, package.Source);
        Assert.Equal(command, Assert.Single(BundleInstallScript.Plan([imported], forceKill: false).Commands));
    }

    [Theory]
    [InlineData(OperationType.Update, false)]
    [InlineData(OperationType.Uninstall, false)]
    [InlineData(OperationType.Install, false)]
    [InlineData(OperationType.Install, true)]
    public void ChocolateyDoesNotRetargetExistingPackagesOrGuessAnUnknownRule(OperationType operation, bool reinstall)
    {
        var package = ChocolateyPackage();
        if (reinstall)
            package = new PackageBuilder().WithManager(package.Manager).WithId(package.Id).WithNewVersion("2.0.0")
                .WithOptions(new OverridenInstallationOptions(runAsAdministrator: false)).Build();
        else if (operation == OperationType.Install)
            Settings.SetValue(Settings.K.PackageInstallRules, "chocolatey/other=nsis");
        var options = new InstallOptions { CustomInstallLocation = Target };
        var parameters = package.Manager.OperationHelper.GetParameters(package, options, operation);
        Assert.DoesNotContain("--install-arguments", parameters);
        Assert.DoesNotContain(Target, string.Join(' ', parameters));
    }

    [Theory]
    [InlineData("--ia=\"/DIR=\\\"C:\\UniGetUI Apps\\工具 (x64)\\\"\"")]
    [InlineData("--INSTALL-ARGS \"/DIR=\"\"C:\\UniGetUI Apps\\工具 (x64)\"\"\"")]
    public void ChocolateyKeepsAnEquivalentSavedArgumentExactlyOnce(string saved)
    {
        var package = ChocolateyPackage();
        var options = new InstallOptions { CustomInstallLocation = Target, CustomParameters_Install = [.. saved.Split(' ')] };
        var parameters = package.Manager.OperationHelper.GetParameters(package, options, OperationType.Install);
        Assert.DoesNotContain("--install-arguments", parameters);
        Assert.EndsWith(saved, string.Join(' ', parameters));
        Assert.Equal(saved, string.Join(' ', options.CustomParameters_Install));
    }

    [Theory]
    [InlineData(@"--install-arguments=/DIR=C:\Other")]
    [InlineData(@"-ia /D=C:\Other")]
    [InlineData(@"--INSTALLARGS:APPDIR=C:\Other")]
    [InlineData(@"--install-directory C:\Other")]
    [InlineData(@"--params /Dir=C:\Other")]
    [InlineData(@"--ia /DIR=C:\Apps --install-args /DIR=C:\Apps")]
    [InlineData("--installarguments")]
    [InlineData("--ia \"\" /DIR=C:\\Apps")]
    [InlineData("--override-arguments")]
    [InlineData("--apply-install-arguments-to-dependencies")]
    [InlineData("--ia \"/DIR=C:\\Apps")]
    public void ChocolateyRefusesConflictingOrAmbiguousArguments(string saved)
    {
        var package = ChocolateyPackage();
        var options = new InstallOptions { CustomInstallLocation = @"C:\Apps", CustomParameters_Install = [.. saved.Split(' ')] };
        Assert.Throws<InvalidOperationException>(() =>
            package.Manager.OperationHelper.GetParameters(package, options, OperationType.Install));
    }

    [Theory]
    [InlineData(@"C:\Tools\..\Windows")]
    [InlineData("C:\\Apps\" --force")]
    [InlineData(@"\\server\share")]
    public void NeitherAdapterAcceptsAnUnsafeDirectory(string path)
    {
        var package = ChocolateyPackage();
        var options = new InstallOptions { CustomInstallLocation = path };
        Assert.Throws<InvalidDataException>(() => package.Manager.OperationHelper.GetParameters(package, options, OperationType.Install));
        Assert.Throws<InvalidDataException>(() => Scoop.GetInstallerArguments(path));
    }

    [Fact]
    public void ScoopBootstrapKeepsUserAndGlobalRootsSeparateAndIsNotOfferedOnceFound()
    {
        Assert.Empty(Scoop.GetInstallerArguments(""));
        Assert.Equal(["-ScoopDir", Target + @"\Scoop", "-ScoopGlobalDir", Target + @"\ScoopGlobal"],
            Scoop.GetInstallerArguments(Target + @"\"));
        var manager = new Scoop();
        Assert.IsAssignableFrom<IScoopInstallRoot>(manager);
        manager.Status.Found = true;
        Assert.DoesNotContain(manager.GetMaintenanceActions(), action => action.Id == "install-scoop");
    }

    [Fact]
    public async Task ScoopRechecksElevationPolicyAndInstallationWhenAnOldActionIsInvoked()
    {
        var manager = new Scoop();
        var action = Assert.Single(manager.GetMaintenanceActions(), candidate => candidate.Id == "install-scoop");
        manager.Status.Found = true;
        Settings.Set(Settings.K.ProhibitElevation, true);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(action.RunAsync);
        Settings.Set(Settings.K.ProhibitElevation, false);
        await Assert.ThrowsAsync<InvalidOperationException>(action.RunAsync);
    }

    [Theory]
    [InlineData(PackageScope.User, null, null, false)]
    [InlineData(PackageScope.Global, null, null, true)]
    [InlineData(PackageScope.Global, PackageScope.User, null, false)]
    [InlineData(PackageScope.User, PackageScope.Global, null, true)]
    [InlineData(PackageScope.User, null, "-g", true)]
    [InlineData(PackageScope.Global, null, "--global", true)]
    public void ScoopChecksTheActualScopeWithoutPassingAnInstallLocation(
        string scope, string? scopeOverride, string? customFlag, bool global)
    {
        var manager = new Scoop();
        var package = new PackageBuilder().WithManager(manager).WithId("testapp")
            .WithOptions(new OverridenInstallationOptions(scopeOverride)).Build();
        var options = new InstallOptions
        {
            CustomInstallLocation = Target,
            InstallationScope = scope,
            CustomParameters_Install = customFlag is null ? [] : [customFlag],
        };
        var roots = Scoop.ResolveRoots(@"D:\Old\shims\scoop.ps1", _ => null,
            _ => """{"global_path":"F:\\Machine"}""", _ => null);
        Assert.Equal(global ? @"F:\Machine\apps" : @"D:\Old\apps", Scoop.GetAppsDirectory(package, options, roots));
        Assert.Empty(Scoop.GetAppsDirectory(package, options, new Scoop.ScoopRoots(null, null)));
        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Install);
        string[] expected = global ? ["install", "main/testapp", customFlag ?? "--global"] : ["install", "main/testapp"];
        Assert.Equal(expected, parameters);
    }
}
#endif
