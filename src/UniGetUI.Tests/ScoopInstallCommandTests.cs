using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.Tests;

public class ScoopInstallCommandTests
{
    [Theory]
    [InlineData("", true, true, 0)]
    [InlineData(@"D:\Packages & O'Brien $(1)", true, false, 1)]
    [InlineData(@"D:\Packages & O'Brien $(1)", false, false, 0)]
    public async Task OnlyTheDefaultInstallUsesTheBatchWizard(string root, bool accept, bool wizard, int runs)
    {
        var manager = new InstallManager();
        bool launched = false, confirmed = false;

        bool started = await PackageManagerViewModel.RunScoopInstallAsync(manager, root,
            () => { launched = true; return Task.CompletedTask; },
            action =>
            {
                Assert.Equal("install-scoop", action.Id);
                confirmed = true;
                return Task.FromResult(accept);
            });

        Assert.Equal(wizard, launched);
        Assert.Equal(!wizard, confirmed);
        Assert.Equal(runs, manager.Runs);
        Assert.Equal(wizard || runs > 0, started);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"D:\Packages")]
    public async Task ExistingExecutableBlocksBothInstallers(string root)
    {
        var manager = new InstallManager { Installed = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => PackageManagerViewModel.RunScoopInstallAsync(
            manager, root, () => throw new NotSupportedException(), _ => throw new NotSupportedException()));
        Assert.Equal(0, manager.Runs);
    }

    private sealed class InstallManager : NullPackageManager, IPackageManager
    {
        public bool Installed { get; init; }
        public int Runs { get; private set; }
        public bool HasExecutable() => Installed;
        public new IReadOnlyList<ManagerMaintenanceAction> GetMaintenanceActions() =>
        [
            new ManagerMaintenanceAction
            {
                Id = "install-scoop",
                Title = "Install Scoop",
                Description = "Install",
                ReloadsManager = false,
                RunAsync = () => { Runs++; return Task.CompletedTask; },
            },
        ];
    }
}
