using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubManager;
using UniGetUI.PackageEngine.Managers.WingetManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Tests;

public sealed class InstalledArpDedupTests
{
    private const string Key = "{7A9E4C1B-5F82-4D9E-A3E1-8C4B6D2E9F10}_is1";
    private static readonly ArpInstalledEntry Arp = new(ArpHive.Machine, ArpView.Registry64, Key);

    private static Package Make(
        IPackageManager manager,
        IManagerSource source,
        string id,
        InstalledEntry? entry,
        string name = "FluidCursor")
        => new(name, id, "2.7.0", source, manager) { InstalledEntry = entry };

    private static (Package GitHubRow, Package LocalRow, ManagerSource LocalSource, WinGet WinGet) CreatePair(
        InstalledEntry? githubEntry = null,
        InstalledEntry? localEntry = null,
        string githubKey = Key,
        string localKey = Key,
        bool localVirtual = true)
    {
        var github = new GitHub();
        var winget = new WinGet();
        var localSource = new ManagerSource(
            winget,
            "Local PC",
            new Uri("https://microsoft.com/local-pc-source"),
            isVirtualManager: localVirtual);
        var githubRow = Make(
            github,
            github.DefaultSource,
            "lyfiiu/FluidCursor",
            githubEntry ?? new ArpInstalledEntry(ArpHive.Machine, ArpView.Registry64, githubKey));
        var localRow = Make(
            winget,
            localSource,
            @"ARP\Machine\X64\" + localKey,
            localEntry ?? new ArpInstalledEntry(ArpHive.Machine, ArpView.Registry64, localKey));
        return (githubRow, localRow, localSource, winget);
    }

    [Fact]
    public void HidesTheWinGetLocalPcRowThatSharesTheGitHubReceiptArpEntry()
    {
        var (githubRow, localRow, _, _) = CreatePair();

        var superseded = InstalledPackagesLoader.FindSupersededLocalArpPackages([githubRow, localRow]);

        Assert.Same(localRow, Assert.Single(superseded));
        Assert.DoesNotContain(githubRow, superseded);
    }

    [Fact]
    public void ArpKeyComparisonIsCaseInsensitive()
    {
        var (githubRow, localRow, _, _) = CreatePair(
            githubKey: Key.ToLowerInvariant(),
            localKey: Key.ToUpperInvariant());

        Assert.Same(localRow, Assert.Single(InstalledPackagesLoader.FindSupersededLocalArpPackages([localRow, githubRow])));
    }

    [Theory]
    [InlineData(ArpHive.User, ArpView.Registry64)]
    [InlineData(ArpHive.Machine, ArpView.Registry32)]
    public void A_DifferentHiveOrViewIsNotTheSameArpEntry(ArpHive hive, ArpView view)
    {
        var (githubRow, localRow, _, _) = CreatePair(
            githubEntry: new ArpInstalledEntry(hive, view, Key));

        Assert.Empty(InstalledPackagesLoader.FindSupersededLocalArpPackages([githubRow, localRow]));
    }

    [Fact]
    public void A_DifferentKeyIsNotTheSameArpEntry()
    {
        var (githubRow, localRow, _, _) = CreatePair(
            githubKey: "{11111111-1111-4111-8111-111111111111}_is1",
            localKey: Key);

        Assert.Empty(InstalledPackagesLoader.FindSupersededLocalArpPackages([githubRow, localRow]));
    }

    [Fact]
    public void LocalPcRowStaysWhenNoGitHubRowClaimsIt()
    {
        var (_, localRow, _, _) = CreatePair();

        Assert.Empty(InstalledPackagesLoader.FindSupersededLocalArpPackages([localRow]));
    }

    [Fact]
    public void OnlyTheVirtualLocalPcSourceIsHidden()
    {
        var (githubRow, localRow, _, _) = CreatePair(localVirtual: false);

        Assert.Empty(InstalledPackagesLoader.FindSupersededLocalArpPackages([githubRow, localRow]));
    }

    [Fact]
    public void NonArpPackagesAreNeverTouched()
    {
        var (githubRow, localRow, _, winget) = CreatePair();
        var catalogRow = Make(
            winget,
            winget.DefaultSource,
            "Some.Catalog.Package",
            new MsixInstalledEntry("Family_8wekyb3d8bbwe", "Name_1.0.0.0_x64__8wekyb3d8bbwe"),
            "Some Catalog App");

        var superseded = InstalledPackagesLoader.FindSupersededLocalArpPackages([githubRow, localRow, catalogRow]);

        Assert.Same(localRow, Assert.Single(superseded));
    }
}
