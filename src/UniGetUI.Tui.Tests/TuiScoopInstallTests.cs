#if WINDOWS
using UniGetUI.Tui.Infrastructure;

namespace UniGetUI.Tui.Tests;

public sealed class TuiScoopInstallTests
{
    [Fact]
    public void DefaultInstallHasNoDirectoryOverrides()
    {
        string[] arguments = ScoopMaintenanceOperation.GetInstallArguments("");

        Assert.Equal(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File"], arguments[..5]);
        Assert.EndsWith(@"\Assets\Utilities\install_scoop.ps1", arguments[5]);
        Assert.Equal(["-SetUserExecutionPolicy"], arguments[6..]);
    }

    [Fact]
    public void CustomRootsAreSeparateLiteralFileArguments()
    {
        const string root = @"C:\Apps & O'Brien $(1) [dev]";
        string[] arguments = ScoopMaintenanceOperation.GetInstallArguments(root);

        Assert.Equal(["-ScoopDir", root + @"\Scoop", "-ScoopGlobalDir", root + @"\ScoopGlobal"], arguments[7..]);
    }
}
#endif
