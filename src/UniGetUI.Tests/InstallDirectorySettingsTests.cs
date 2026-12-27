using System.Security.AccessControl;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;
using UniGetUI.Avalonia.Views.Pages.SettingsPages;
using UniGetUI.Core.Data;
using UniGetUI.PackageEngine.PackageClasses;
using Settings = UniGetUI.Core.SettingsEngine.Settings;

namespace UniGetUI.Tests;

public sealed class InstallDirectorySettingsTests
{
    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(InstallDirectorySettingsTests).Assembly);

    [Fact]
    public Task OpeningThePageDoesNotEnableOrPersistDefaults() => _session.Dispatch(() =>
    {
        using var fixture = new AgentSkillsSettingsTestFixture();
        var page = new Operations();
        using var host = new AgentSkillsSettingsTestWindow(page);

        Assert.Equal(OperatingSystem.IsWindows(), page.FindControl<StackPanel>("InstallDirectorySection")!.IsVisible);
        const string query = "install directory";
        var result = Assert.Single(SettingsSearchIndex.Search(query, 100, isWindows: true),
            hit => hit.PageType == typeof(Operations) && hit.Anchor == "InstallRootCard");
        Assert.NotNull(page.FindControl<Control>(result.Anchor!));
        Assert.DoesNotContain(SettingsSearchIndex.Search(query, 100, isWindows: false), hit => hit.Anchor == result.Anchor);
        Assert.Empty(Settings.GetValue(Settings.K.DefaultPackageInstallRoot));
        Assert.Empty(Settings.GetValue(Settings.K.PackageInstallLocationMode));
        Assert.Empty(Settings.GetValue(Settings.K.PackageInstallRules));
        if (!OperatingSystem.IsWindows()) return;

        Assert.False(page.FindControl<Button>("ResetInstallRoot")!.IsEnabled);
        Assert.Equal(0, page.FindControl<ComboBox>("InstallModeSelector")!.SelectedIndex);
        string? preview = page.FindControl<SelectableTextBlock>("InstallPreview")!.Text;
        Assert.Contains(@"E:\SoftWare\WinGet\Git", preview);
        Assert.Contains(@"E:\SoftWare\GitHub\", preview);
        Assert.Contains(@"E:\SoftWare\Chocolatey\", preview);
        Assert.Contains(@"E:\SoftWare\Scoop\apps\jq", preview);
    }, CancellationToken.None);

#if WINDOWS
    [Fact]
    public Task SelectingAndResettingTheRootKeepsDownloadsAndModeIndependent() => _session.Dispatch<bool>(async () =>
    {
        using var fixture = new AgentSkillsSettingsTestFixture();
        string downloads = Path.Join(fixture.Root, "downloads");
        Settings.SetValue(Settings.K.DefaultInstallerDownloadDirectory, downloads);
        var page = new Operations();
        using var host = new AgentSkillsSettingsTestWindow(page);
        var vm = Assert.IsType<OperationsViewModel>(page.DataContext);
        var selector = page.FindControl<ComboBox>("InstallModeSelector")!;
        var reset = page.FindControl<Button>("ResetInstallRoot")!;
        string root = Path.Join(fixture.Root, "apps");
        Directory.CreateDirectory(root);
        await vm.SetInstallRootAsync(root + "\\");
        host.Pump();
        Assert.Equal(root, InstallDirectoryPolicy.Root);
        Assert.Contains(Path.Join(root, @"WinGet\Git"), page.FindControl<SelectableTextBlock>("InstallPreview")!.Text);
        Assert.True(reset.IsEnabled);

        await vm.SetInstallRootAsync(@"..\relative");
        Assert.NotEmpty(vm.InstallLocationError);
        Assert.Equal(root, InstallDirectoryPolicy.Root);
        selector.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
        Assert.Equal("Compatible", InstallDirectoryPolicy.Mode);
        selector.SetCurrentValue(ComboBox.SelectedIndexProperty, 2);
        Assert.Equal("Strict", InstallDirectoryPolicy.Mode);
        host.Space(reset);
        Assert.Empty(InstallDirectoryPolicy.Root);
        Assert.False(reset.IsEnabled);
        Assert.Equal("Strict", InstallDirectoryPolicy.Mode);
        Assert.Equal(downloads, Settings.GetValue(Settings.K.DefaultInstallerDownloadDirectory));
        return true;
    }, CancellationToken.None);

    [Theory]
    [InlineData("D:(A;OICIID;FW;;;WD)", true)]  // Everyone: inherited file write
    [InlineData("D:(A;OICIID;FA;;;BU)", true)]  // Builtin Users: inherited full access
    [InlineData("D:(A;OIIOID;GW;;;AU)", true)]  // Authenticated Users: inherit-only generic write
    [InlineData("D:(A;OICIID;FR;;;WD)", false)] // Read only
    [InlineData("D:(D;OICIID;FW;;;WD)", false)] // Deny only
    [InlineData("D:(A;CIID;FW;;;BU)", false)]   // Does not propagate to files
    [InlineData("D:(A;OICIID;FA;;;BA)", false)] // Administrators only
    public void ChecksInheritedFileAccessWithoutChangingDiskPermissions(string sddl, bool expected)
    {
        var acl = new DirectorySecurity();
        acl.SetSecurityDescriptorSddlForm(sddl);
        Assert.Equal(expected, OperationsViewModel.GrantsSharedFileWrite(acl));
    }

    [Fact]
    public Task UnavailablePermissionsWarnWithoutBlockingOrOverridingReset() => _session.Dispatch<bool>(async () =>
    {
        using var fixture = new AgentSkillsSettingsTestFixture();
        var vm = new OperationsViewModel();
        string missing = Path.Join(fixture.Root, "gone");
        await vm.SetInstallRootAsync(missing);
        Assert.Equal(missing, InstallDirectoryPolicy.Root);
        Assert.NotEmpty(vm.InstallLocationError);
        vm.InstallModeIndex = 1;
        Assert.NotEmpty(vm.InstallLocationError);
        vm.ResetInstallRootCommand.Execute(null);
        Assert.Empty(vm.InstallLocationError);
        Assert.Empty(InstallDirectoryPolicy.Root);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task RulesAreOnlySavedOnRequestAndBadEditsPreserveTheLastValidRules() => _session.Dispatch(() =>
    {
        using var fixture = new AgentSkillsSettingsTestFixture();
        var page = new Operations();
        using var host = new AgentSkillsSettingsTestWindow(page);
        page.FindControl<Expander>("InstallRulesExpander")!.IsExpanded = true;
        host.Pump();
        var editor = page.FindControl<TextBox>("InstallRulesEditor")!;
        var save = page.FindControl<Button>("SaveInstallRules")!;
        var status = page.FindControl<TextBlock>("InstallRulesStatusText")!;
        Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(editor)));
        string rules = "chocolatey/git.install=inno\ngithub/owner/repo=msi:INSTALLDIR\nchocolatey/tool=nsis";
        editor.SetCurrentValue(TextBox.TextProperty, rules);
        Assert.Empty(Settings.GetValue(Settings.K.PackageInstallRules));
        host.Space(save);
        Assert.Equal(rules, Settings.GetValue(Settings.K.PackageInstallRules).ReplaceLineEndings("\n"));
        Assert.False(string.IsNullOrEmpty(status.Text));
        Assert.DoesNotContain("install-error", status.Classes);

        editor.SetCurrentValue(TextBox.TextProperty, "github/owner/repo=unknown");
        host.Space(save);
        Assert.Contains("install-error", status.Classes);
        Assert.False(string.IsNullOrEmpty(status.Text));
        Assert.Equal(rules, new OperationsViewModel().InstallRules.ReplaceLineEndings("\n"));
        editor.SetCurrentValue(TextBox.TextProperty, "");
        host.Space(save);
        Assert.Empty(Settings.GetValue(Settings.K.PackageInstallRules));
    }, CancellationToken.None);

    [Fact]
    public Task FailedWriteKeepsTheSavedModeAndReportsAnError() => _session.Dispatch(() =>
    {
        using var fixture = new AgentSkillsSettingsTestFixture();
        var vm = new OperationsViewModel();
        // A directory occupying the setting file path makes the write fail without changing permissions.
        Directory.CreateDirectory(Path.Join(CoreData.UniGetUIUserConfigurationDirectory,
            Settings.ResolveKey(Settings.K.PackageInstallLocationMode)));
        vm.InstallModeIndex = 2;
        Assert.NotEmpty(vm.InstallLocationError);
        Assert.Equal(0, vm.InstallModeIndex);
        Assert.Empty(Settings.GetValue(Settings.K.PackageInstallLocationMode));
    }, CancellationToken.None);
#endif
}
