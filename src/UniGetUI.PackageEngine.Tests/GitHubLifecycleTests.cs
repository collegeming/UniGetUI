#if WINDOWS
using System.Net;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.GitHubManager;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Tests;

[Collection("GitHubManagerTests")]
public sealed class GitHubLifecycleTests : IDisposable
{
    private const string Repo = "owner/App";
    private const string Product = "{11111111-1111-4111-8111-111111111111}";
    private readonly GitHub _manager = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly Func<IReadOnlyList<ArpEntry>> _read = ArpEntries.Source;
    private readonly Func<InstallerProcess, Task<int>> _run = WinInstallerRunner.RunProcess;
    private readonly List<InstallerProcess> _launched = [];
    private readonly GitHubFakeHttpHandler _api = new();
    private Package Update => new("App", Repo, "1.0.0", "2.0.0", _manager.DefaultSource, _manager);
    private static ArpEntry Entry => new(Product, true, "App", "1.0.0", "Publisher", null, null, true, false, []);

    public GitHubLifecycleTests()
    {
        CoreData.TEST_DataDirectoryOverride = _root.FullName;
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
        GitHubReceipts.TestPathOverride = Path.Join(_root.FullName, "receipts.json");
        GitHubApiClient.ClearCache();
        GitHubApiClient.TestHandlerFactory = () => _api;
        GitHubDownloader.TestHandlerFactory = () => throw new InvalidOperationException("Unexpected download");
        ArpEntries.Source = () => _launched.Count == 0 ? [Entry] : [];
        WinInstallerRunner.RunProcess = process =>
        {
            _launched.Add(process);
            return Task.FromResult(0);
        };
        _manager.Initialize();
        Assert.True(_manager.IsReady());
    }

    public void Dispose()
    {
        WinInstallerRunner.RunProcess = _run;
        ArpEntries.Source = _read;
        GitHubApiClient.TestHandlerFactory = null;
        GitHubDownloader.TestHandlerFactory = null;
        GitHubApiClient.ClearCache();
        GitHubReceipts.TestPathOverride = null;
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        _root.Delete(recursive: true);
    }

    private static GitHubReceipt Receipt(string version = "1.0.0") => new()
    {
        PackageId = Repo, CanonicalFullName = Repo, ArpKey = Product, ArpPerMachine = true,
        ProductCode = Product, InstallerKind = "msi", DisplayName = Entry.DisplayName,
        DisplayVersion = Entry.DisplayVersion, NormalizedVersion = version, Tag = "v" + version,
        AssetName = $"App-{version}-x64.msi",
    };

    private static string Release(string version) => GitHubTestJson.Release(
        "v" + version,
        assets: [GitHubTestJson.Asset($"App-{version}-x64.msi", size: 123,
            url: $"https://github.com/{Repo}/releases/download/v{version}/App-{version}-x64.msi",
            digest: "sha256:" + new string('a', 64))],
        publishedAt: "2026-01-01T00:00:00Z");

    private Task<OperationVeredict?> UninstallAsync() => new GitHubOperationHelper(_manager)
        .TryPerformAsync(Update, new InstallOptions(), OperationType.Uninstall, _ => { }, _ => { }, default);

    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("other-scope")]
    [InlineData("duplicate")]
    [InlineData("wrong-product")]
    public async Task UninstallMustNotTargetAnotherProduct(string scenario)
    {
        var receipt = Receipt();
        if (scenario == "stale") receipt.ArpKey = "original";
        if (scenario == "other-scope") receipt.ArpPerMachine = false;
        if (scenario == "wrong-product") receipt.ProductCode = "{22222222-2222-4222-8222-222222222222}";
        if (scenario == "duplicate") ArpEntries.Source = () => [Entry, Entry];
        if (scenario != "missing") GitHubReceipts.Record(receipt);

        Assert.NotEqual(OperationVeredict.Success, await UninstallAsync());
        Assert.Empty(_launched);
        if (scenario != "missing") Assert.NotNull(GitHubReceipts.Find(Repo));
    }

    [Fact]
    public async Task MatchedReceiptUsesCorrectMsiAndClearsRecord()
    {
        GitHubReceipts.Record(Receipt());
        Assert.Equal(OperationVeredict.Success, await UninstallAsync());
        Assert.Contains(Product, Assert.Single(_launched).Arguments);
        Assert.Null(GitHubReceipts.Find(Repo));
    }

    [Fact]
    public void UpdateHonorsExplicitTarget() => Assert.Equal("1.5.0",
        GitHubOperationHelper.TargetVersion(Update, new InstallOptions { Version = "1.5.0" }, OperationType.Update));

    [Fact]
    public void ReinstallBeforeUpdateIsDisabled()
    {
        Assert.False(_manager.Capabilities.CanReinstallOnUpdate);
        Assert.False(string.IsNullOrWhiteSpace(_manager.OperationHelper.GetReinstallRefusal(Update, new InstallOptions())));
    }

    [Fact]
    public void UpdateDetailsShouldUseNewVersion()
    {
        GitHubReceipts.Record(Receipt());
        _api.EnqueueJson(GitHubTestJson.Repository(Repo));
        _api.EnqueueJson(GitHubTestJson.ReleasesJson(Release("2.0.0"), Release("1.0.0")));
        var item = Update;
        _manager.DetailsHelper.GetDetails(item.Details);
        Assert.Equal("2.0.0", item.Details.Version);
        Assert.EndsWith("/v2.0.0/App-2.0.0-x64.msi", item.Details.InstallerUrl?.AbsoluteUri);
        Assert.Equal(new string('a', 64), item.Details.InstallerHash, ignoreCase: true);
    }

    [Fact]
    public void UninstallableReleasesAreNotVersionChoices()
    {
        _api.EnqueueJson(GitHubTestJson.ReleasesJson(Release("2.0.0"), GitHubTestJson.Release("v1.9.0")));
        var versions = _manager.DetailsHelper.GetVersions(Update);
        Assert.Contains("2.0.0", versions);
        Assert.DoesNotContain("1.9.0", versions);
    }

    [Fact]
    public void StoredReleaseNotOfferedAgain()
    {
        GitHubReceipts.Record(Receipt("1.0.1"));
        _api.EnqueueJson(GitHubTestJson.ReleasesJson(Release("1.0.1")));
        Assert.Empty(_manager.GetAvailableUpdates(out bool failed));
        Assert.False(failed);
        Assert.Single(_api.Requests);
    }

    [Fact]
    public void TimeoutInSecondRepoPreservesFirstUpdate()
    {
        GitHubReceipts.Record(Receipt());
        GitHubReceipts.Record(new GitHubReceipt
        {
            PackageId = "owner/Other", ArpKey = "other", ArpPerMachine = true,
            DisplayName = "Other", Publisher = Entry.Publisher,
            NormalizedVersion = "1.0.0", AssetName = "Other-1.0.0-x64.exe",
        });
        ArpEntries.Source = () => [Entry, Entry with { Key = "other", WindowsInstaller = false, DisplayName = "Other" }];
        _api.EnqueueJson(GitHubTestJson.ReleasesJson(Release("2.0.0")));
        _api.Enqueue(_ => throw new TaskCanceledException("Test timeout"));
        var updates = _manager.GetAvailableUpdates(out bool failed);
        Assert.Equal(2, _api.Requests.Count);
        Assert.Equal(Repo, Assert.Single(updates).Id);
        Assert.True(failed);
    }

    [Fact]
    public void RateLimitMustNotBeSuccessfulEmptySearch()
    {
        _api.EnqueueJson(GitHubTestJson.Error("rate limit"), HttpStatusCode.TooManyRequests, ("Retry-After", "120"));
        Assert.Empty(_manager.FindPackages("uniquequery", out bool failed));
        Assert.True(failed);
        Assert.Single(_api.Requests);
    }

    [Fact]
    public void CorruptReceiptsMustBePreserved()
    {
        const string raw = "[{\"packageId\":\"owner/Previous\"},";
        File.WriteAllText(GitHubReceipts.FilePath, raw);
        Assert.Empty(_manager.GetInstalledPackages(out bool installedFailed));
        Assert.True(installedFailed);
        Assert.Empty(_manager.GetAvailableUpdates(out bool updatesFailed));
        Assert.True(updatesFailed);
        Assert.Throws<InvalidDataException>(() => GitHubReceipts.Record(Receipt()));
        Assert.Equal(raw, File.ReadAllText(GitHubReceipts.FilePath));
    }
}
#endif
