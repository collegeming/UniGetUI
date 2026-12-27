#if WINDOWS
using System.Security.Cryptography;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.GitHubManager;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Tests;

[Collection("GitHubManagerTests")]
public sealed class GitHubInstallDirectoryTests : IDisposable
{
    private const string Repo = "owner/App";
    private readonly GitHub _manager = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("UniGetUI-GitHubDirectory-");
    private readonly GitHubFakeHttpHandler _http = new();
    private readonly List<InstallerProcess> _started = [];
    private readonly List<string> _log = [];
    private readonly Func<IReadOnlyList<ArpEntry>> _read = ArpEntries.Source;
    private readonly Func<string, IReadOnlyList<string>> _related = InstalledMatcher.RelatedProducts;
    private readonly Func<InstallerProcess, Task<int>> _run = WinInstallerRunner.RunProcess;
    private readonly Func<string, SignatureCheck> _verify = Authenticode.Verify;
    private readonly Func<string, CancellationToken, Task<bool>>? _confirm = InstallDirectoryPolicy.ConfirmFallback;
    private readonly Func<HttpMessageHandler>? _api = GitHubApiClient.TestHandlerFactory;
    private readonly Func<HttpMessageHandler>? _download = GitHubDownloader.TestHandlerFactory;
    private readonly string? _path = GitHubReceipts.TestPathOverride;
    private Package App => new("App", Repo, "1.0", "2.0", _manager.DefaultSource, _manager);
    private string Target => Path.Join(_root.FullName, "应用 Folder");
    private InstallOptions Options => new() { CustomInstallLocation = Target + "\\" };

    public GitHubInstallDirectoryTests()
    {
        CoreData.TEST_DataDirectoryOverride = _root.FullName;
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
        Settings.SetValue(Settings.K.PackageInstallLocationMode, "Strict");
        InstallDirectoryPolicy.ConfirmFallback = null;
        GitHubReceipts.TestPathOverride = Path.Join(_root.FullName, "receipts.json");
        GitHubApiClient.ClearCache();
        GitHubApiClient.TestHandlerFactory = GitHubDownloader.TestHandlerFactory = () => _http;
        ArpEntries.Source = () => [];
        InstalledMatcher.RelatedProducts = _ => [];
        Authenticode.Verify = _ => new SignatureCheck(0, "Test");
        WinInstallerRunner.RunProcess = process =>
        {
            _started.Add(process);
            return Task.FromResult(0);
        };
    }

    public void Dispose()
    {
        WinInstallerRunner.RunProcess = _run;
        Authenticode.Verify = _verify;
        ArpEntries.Source = _read;
        InstalledMatcher.RelatedProducts = _related;
        GitHubApiClient.TestHandlerFactory = _api;
        GitHubDownloader.TestHandlerFactory = _download;
        GitHubApiClient.ClearCache();
        GitHubReceipts.TestPathOverride = _path;
        InstallDirectoryPolicy.ConfirmFallback = _confirm;
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        _http.Dispose();
        _root.Delete(recursive: true);
    }

    private Task<OperationVeredict?> Perform(InstallOptions options, OperationType operation = OperationType.Install) =>
        new GitHubOperationHelper(_manager).TryPerformAsync(App, options, operation, _log.Add, _ => { }, default);

    private ArpEntry QueueInstaller(InstallerKind kind, string? actual)
    {
        byte[] image = File.ReadAllBytes(typeof(GitHub).Assembly.Location);
        if (kind == InstallerKind.Burn)
        {
            // Only the section name is needed for Burn detection. This fixture is never executed.
            int section = image.AsSpan().IndexOf(".text\0\0\0"u8);
            Assert.True(section >= 0);
            ".wixburn"u8.CopyTo(image.AsSpan(section));
        }
        else if (kind == InstallerKind.Nsis)
            image = [.. image, .. "NullsoftInst"u8];
        else if (kind == InstallerKind.Inno)
            image = [.. image, .. "Inno Setup Setup Data"u8];

        using var stream = new MemoryStream(image);
        var pe = PeReader.Read(stream);
        Assert.Equal(kind, InstallerKinds.Detect(pe));
        var entry = new ArpEntry("app-key", false, pe.String("ProductName"), "2.0", pe.String("CompanyName"),
            null, null, false, false, [], InstallLocation: actual);
        ArpEntries.Source = () => _started.Count == 0 ? [] : [entry];
        string asset = GitHubTestJson.Asset("App.exe", size: image.Length,
            url: $"https://github.com/{Repo}/releases/download/v2.0/App.exe", digest: Convert.ToHexStringLower(SHA256.HashData(image)));
        _http.EnqueueJson(GitHubTestJson.Repository(Repo))
            .EnqueueJson(GitHubTestJson.ReleasesJson(
                GitHubTestJson.Release("v4.0", draft: true), GitHubTestJson.Release("v3.0-beta", prerelease: true),
                GitHubTestJson.Release("v2.0", assets: [asset]), GitHubTestJson.Release("v1.0")))
            .Enqueue(new HttpResponseMessage { Content = new ByteArrayContent(image) });
        return entry;
    }

    [Fact]
    public async Task FolderPopulatedDuringDownloadPreventsLaunchEvenInCompatibleMode()
    {
        Settings.SetValue(Settings.K.PackageInstallLocationMode, "Compatible");
        QueueInstaller(InstallerKind.Nsis, Target);
        Directory.CreateDirectory(Target);
        string existing = Path.Join(Target, "existing.txt");
        File.WriteAllText(existing, "original");

        Assert.Equal(OperationVeredict.Failure, await Perform(Options));
        Assert.Empty(_started);
        Assert.Empty(GitHubReceipts.Load());
        Assert.Equal("original", File.ReadAllText(existing));
    }

    [Theory]
    [InlineData("inno", @"C:\Actual Folder")]
    [InlineData("nsis", null)]
    public async Task VerifiedInstallerUsesNormalizedFolderAndRecordsOnlyWhatWindowsReports(string kind, string? actual)
    {
        Assert.True(_manager.Capabilities.SupportsCustomLocations);
        QueueInstaller(InstallerKinds.Parse(kind)!.Value, actual);
        Assert.Equal(OperationVeredict.Success, await Perform(Options));
        Assert.Equal(kind == "inno" ? $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR=\"{Target}\"" : $"/S /D={Target}",
            Assert.Single(_started).Arguments);
        var receipt = Assert.Single(GitHubReceipts.Load());
        Assert.Equal(Target, receipt.RequestedInstallLocation);
        Assert.Equal(actual, receipt.ActualInstallLocation);
        Assert.Contains(InstallDirectoryPolicy.DescribeResult(Target, actual), _log);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData(@"\\server\share\App")]
    [InlineData(@"C:\Apps\..\Other")]
    [InlineData("C:\\Apps\" /S")]
    [InlineData("C:\\Apps\r\nOTHER=1")]
    public async Task InvalidPathCannotBeDowngradedToDefault(string target)
    {
        Settings.SetValue(Settings.K.PackageInstallLocationMode, "Compatible");
        await Assert.ThrowsAsync<InvalidDataException>(() => Perform(new InstallOptions { CustomInstallLocation = target }));
        Assert.Empty(_http.Requests);
        Assert.Empty(_started);
    }

    [Theory]
    [InlineData("INSTALLDIR")]
    [InlineData("INSTALLFOLDER")]
    [InlineData("APPLICATIONFOLDER")]
    [InlineData("APPDIR")]
    [InlineData("TARGETDIR")]
    public async Task MsiUsesOnlyTheExplicitLocalDirectoryProperty(string property)
    {
        Settings.SetValue(Settings.K.PackageInstallRules, $"github/{Repo}=msi:{property}");
        var details = new InstallerDetails(InstallerKind.Msi, Scope: "user");
        var configured = await new GitHubInstallDirectory(App, Options).ApplyAsync(details, _log.Add, default);
        Assert.NotNull(configured);
        var process = WinInstallerRunner.InstallProcess("App", configured, "app.msi", "app.log");
        Assert.Equal($"/i \"app.msi\" /qn /norestart {property}=\"{Target}\" /l*v \"app.log\"", process.Arguments);
        Assert.Equal("/i \"app.msi\" /qn /norestart /l*v \"app.log\"",
            WinInstallerRunner.InstallProcess("App", details, "app.msi", "app.log").Arguments);
    }

    [Theory]
    [InlineData("msi:InstallDir")]
    [InlineData("msi:ALLUSERS")]
    [InlineData("msi:INSTALLDIR OTHER=1")]
    [InlineData("msi:INSTALLDIR\" /quiet")]
    public async Task InvalidMsiRulesAreNotCommandLineFragments(string rule)
    {
        Settings.SetValue(Settings.K.PackageInstallRules, $"github/{Repo}={rule}");
        var directory = new GitHubInstallDirectory(App, Options);
        await Assert.ThrowsAsync<InvalidDataException>(() => directory.ApplyAsync(new InstallerDetails(InstallerKind.Msi), _log.Add, default));
    }

    [Theory]
    [InlineData("msi")]
    [InlineData("exe")]
    [InlineData("installshield")]
    public async Task UnrelatedRuleNeverEnablesUnknownDirectorySwitches(string kind)
    {
        Settings.SetValue(Settings.K.PackageInstallRules, "github/owner/Other=msi:INSTALLDIR");
        var details = new InstallerDetails(InstallerKinds.Parse(kind)!.Value);
        Assert.Null(await new GitHubInstallDirectory(App, Options).ApplyAsync(details, _log.Add, default));
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(_log)));
    }

    [Theory]
    [InlineData("Strict", false)]
    [InlineData("Ask", false)]
    [InlineData("Ask", true)]
    [InlineData("Compatible", true)]
    public async Task UnsupportedDirectoryRequiresAnApprovedFallback(string mode, bool allow)
    {
        Settings.SetValue(Settings.K.PackageInstallLocationMode, mode);
        int prompts = 0;
        InstallDirectoryPolicy.ConfirmFallback = (message, _) =>
        {
            prompts++;
            Assert.Contains(Target, message);
            return Task.FromResult(allow);
        };
        QueueInstaller(InstallerKind.Burn, @"C:\Actual");
        Assert.Equal(allow ? OperationVeredict.Success : OperationVeredict.Failure, await Perform(Options));
        Assert.Equal(mode == "Ask" ? 1 : 0, prompts);
        Assert.Contains(_log, line => line.Contains(InstallerKinds.Describe(InstallerKind.Burn), StringComparison.Ordinal));
        if (allow)
        {
            Assert.Equal("/quiet /norestart", Assert.Single(_started).Arguments);
            var receipt = Assert.Single(GitHubReceipts.Load());
            Assert.Equal(Target, receipt.RequestedInstallLocation);
            Assert.Equal(@"C:\Actual", receipt.ActualInstallLocation);
        }
        else
        {
            Assert.Empty(_started);
            Assert.Empty(GitHubReceipts.Load());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownExeUsesThePolicyButNeverGuessesSilentSwitches(bool allow)
    {
        QueueInstaller(InstallerKind.Exe, null);
        Settings.SetValue(Settings.K.PackageInstallLocationMode, "Ask");
        int prompts = 0;
        InstallDirectoryPolicy.ConfirmFallback = (_, _) =>
        {
            prompts++;
            return Task.FromResult(allow);
        };
        if (allow)
            await Assert.ThrowsAsync<InvalidDataException>(() => Perform(Options));
        else
            Assert.Equal(OperationVeredict.Failure, await Perform(Options));
        Assert.Equal(1, prompts);
        Assert.Empty(_started);
        Assert.Empty(GitHubReceipts.Load());
    }

    [Fact]
    public async Task ApprovedFallbackNeverWaivesSignatureChecks()
    {
        Settings.SetValue(Settings.K.PackageInstallLocationMode, "Compatible");
        QueueInstaller(InstallerKind.Burn, null);
        Authenticode.Verify = _ => new SignatureCheck(unchecked((int)0x800B0100), null);
        await Assert.ThrowsAsync<InvalidDataException>(() => Perform(Options));
        Assert.Empty(_started);
        Assert.Empty(GitHubReceipts.Load());
    }

    [Fact]
    public async Task UpdateNeverReplaysSavedOrNewDirectoryAndReinstallCannotMoveIt()
    {
        const string original = @"C:\Original";
        var entry = QueueInstaller(InstallerKind.Nsis, original);
        ArpEntries.Source = () => [entry];
        GitHubReceipts.Record(new GitHubReceipt
        {
            PackageId = Repo, AssetName = "App.exe", InstallerKind = "nsis", ArpKey = entry.Key,
            Publisher = entry.Publisher, DisplayName = entry.DisplayName,
            RequestedInstallLocation = @"C:\OldRequest", ActualInstallLocation = original,
        });
        Assert.Equal(OperationVeredict.Failure, await Perform(Options));
        Assert.Empty(_http.Requests);
        Assert.Equal(OperationVeredict.Success, await Perform(Options, OperationType.Update));
        Assert.Equal("/S", Assert.Single(_started).Arguments);
        var receipt = Assert.Single(GitHubReceipts.Load());
        Assert.Equal(@"C:\OldRequest", receipt.RequestedInstallLocation);
        Assert.Equal(original, receipt.ActualInstallLocation);
        Assert.Contains(InstallDirectoryPolicy.DescribeResult(original, original), _log);
    }

    [Fact]
    public async Task ExistingUnmanagedExeCannotBeRelocatedThroughInstall()
    {
        var entry = QueueInstaller(InstallerKind.Inno, @"C:\Existing");
        ArpEntries.Source = () => [entry];
        Assert.Equal(OperationVeredict.Failure, await Perform(Options));
        Assert.Empty(_started);
        Assert.Empty(GitHubReceipts.Load());
        Assert.Contains(GitHubInstallDirectory.ReinstallRefusal, _log);
    }

    [Fact]
    public void MsiReinstallGuardIncludesRelatedProducts()
    {
        string product = Guid.NewGuid().ToString("B").ToUpperInvariant();
        string upgrade = Guid.NewGuid().ToString("B").ToUpperInvariant();
        var details = new InstallerDetails(InstallerKind.Msi, ProductCode: product, UpgradeCode: upgrade);
        var metadata = new InstallerMetadata(upgrade, "App", "2.0", [], details);
        Assert.False(GitHubInstaller.AlreadyInstalled(metadata, []));
        Assert.True(GitHubInstaller.AlreadyInstalled(metadata, [new ArpEntry(product, false, null, null, null, null, null, true, false, [])]));
        InstalledMatcher.RelatedProducts = id => id == upgrade ? [Guid.NewGuid().ToString("B")] : [];
        Assert.True(GitHubInstaller.AlreadyInstalled(metadata, []));
    }

    [Fact]
    public async Task LatestStableBundleIgnoresSavedPinAndGlobalPrereleasePreference()
    {
        Settings.Set(Settings.K.GitHubIncludePreReleases, true);
        QueueInstaller(InstallerKind.Nsis, @"C:\Default");
        var options = new InstallOptions { BundleVersionMode = "latest-stable", Version = "1.0", PreRelease = true };
        Assert.Equal(OperationVeredict.Success, await Perform(options));
        Assert.Equal("/S", Assert.Single(_started).Arguments);
        var receipt = Assert.Single(GitHubReceipts.Load());
        Assert.Equal("v2.0", receipt.Tag);
        Assert.Null(receipt.RequestedInstallLocation);
        Assert.Equal(@"C:\Default", receipt.ActualInstallLocation);
    }
}
#endif
