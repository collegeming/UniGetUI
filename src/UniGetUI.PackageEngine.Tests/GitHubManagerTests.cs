#if WINDOWS
using System.Net;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubManager;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.PackageEngine.Tests;

[Collection("GitHubManagerTests")]
public sealed class GitHubManagerTests : IDisposable
{
    private const string DetailsDigestUpper =
        "sha256:0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private const string DetailsDigestLower =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly string RepositoryJson = GitHubTestJson.Repository(
        "owner/repo",
        description: "A GitHub repository",
        htmlUrl: "https://github.com/owner/repo",
        owner: "owner"
    );

    private static readonly string ReleasesJson = GitHubTestJson.ReleasesJson(
        GitHubTestJson.Release(
            "v1.2.0",
            prerelease: false,
            publishedAt: "2025-01-02T03:04:05Z",
            assets: [GitHubTestJson.Asset("App-1.2.0-setup.exe", id: 11, size: 100)]
        ),
        GitHubTestJson.Release(
            "v2.0.0-beta",
            prerelease: true,
            publishedAt: "2025-02-03T04:05:06Z",
            assets: [GitHubTestJson.Asset("App-2.0.0-beta-setup.exe", id: 12, size: 200)]
        )
    );

    private readonly bool _savedIncludePreReleases;
    private readonly string _savedWatchedRepositories;
    private readonly string _savedAssetOverrides;
    private readonly string _savedAuthMode;
    private readonly string? _savedReceiptsPath;

    public GitHubManagerTests()
    {
        _savedIncludePreReleases = Settings.Get(Settings.K.GitHubIncludePreReleases);
        _savedWatchedRepositories = Settings.GetValue(Settings.K.GitHubWatchedRepositories);
        _savedAssetOverrides = Settings.GetValue(Settings.K.GitHubAssetOverrides);
        _savedAuthMode = Settings.GetValue(Settings.K.GitHubAuthMode);
        _savedReceiptsPath = GitHubReceipts.TestPathOverride;

        Settings.Set(Settings.K.GitHubIncludePreReleases, false);
        Settings.SetValue(Settings.K.GitHubWatchedRepositories, string.Empty);
        Settings.SetValue(Settings.K.GitHubAssetOverrides, string.Empty);
        Settings.SetValue(Settings.K.GitHubAuthMode, string.Empty);
        GitHubReceipts.TestPathOverride = Path.Combine(
            Path.GetTempPath(),
            "UniGetUI.GitHubManagerTests",
            Guid.NewGuid().ToString("N"),
            "receipts.json"
        );

        GitHubApiClient.TestHandlerFactory = null;
        GitHubApiClient.TestCacheTtlOverride = TimeSpan.FromMinutes(15);
        GitHubApiClient.ClearCache();
    }

    public void Dispose()
    {
        GitHubApiClient.TestHandlerFactory = null;
        GitHubApiClient.TestCacheTtlOverride = null;
        GitHubApiClient.ClearCache();
        GitHubReceipts.TestPathOverride = _savedReceiptsPath;
        Settings.Set(Settings.K.GitHubIncludePreReleases, _savedIncludePreReleases);
        Settings.SetValue(Settings.K.GitHubWatchedRepositories, _savedWatchedRepositories);
        Settings.SetValue(Settings.K.GitHubAssetOverrides, _savedAssetOverrides);
        Settings.SetValue(Settings.K.GitHubAuthMode, _savedAuthMode);
    }

    [Fact]
    public void ConstructorSetsMetadataCapabilitiesAndDefaultSource()
    {
        var manager = new GitHub();

        Assert.Equal("GitHub", manager.Name);
        Assert.Equal("github", manager.Properties.Id);
        Assert.Equal("GitHub Releases", manager.Properties.DisplayName);
        Assert.Equal("PACKAGE_MANAGERS.md#github", manager.Properties.SetupGuide);

        Assert.True(manager.Capabilities.CanUninstall);
        Assert.True(manager.Capabilities.CanDownloadInstaller);
        Assert.False(manager.Capabilities.CanReinstallOnUpdate);
        Assert.True(manager.Capabilities.SupportsEmptySearchQuery);
        Assert.True(manager.Capabilities.SupportsPreRelease);
        Assert.True(manager.Capabilities.CanListVersions);
        Assert.True(manager.Capabilities.SupportsCustomVersions);
        Assert.True(manager.Capabilities.SupportsReleaseNotes);
        Assert.False(manager.Capabilities.Sources.CanBeEdited);

        Assert.Equal(new Uri("https://github.com"), manager.DefaultSource.Url);
        Assert.Equal("GitHub Releases", manager.DefaultSource.Name);
    }

    [Theory]
    [InlineData("owner/repo", "owner/repo")]
    [InlineData("https://github.com/owner/repo", "owner/repo")]
    [InlineData("github.com/owner/repo.git", "owner/repo")]
    [InlineData("https://github.com/owner/repo/", "owner/repo")]
    public void TryParseRepositoryIdAcceptsValidRepositories(string input, string expected)
    {
        Assert.True(GitHub.TryParseRepositoryId(input, out string fullName));
        Assert.Equal(expected, fullName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("singleword")]
    [InlineData("https://gitlab.com/owner/repo")]
    [InlineData("https://github.com/owner/repo/issues")]
    [InlineData("https://github.com/owner/repo/extra/path")]
    public void TryParseRepositoryIdRejectsInvalidRepositories(string input)
    {
        Assert.False(GitHub.TryParseRepositoryId(input, out string fullName));
        Assert.Equal(string.Empty, fullName);
    }

    [Fact]
    public void CompareVersionsHandlesNumericPrereleaseAndNonNumericVersions()
    {
        var manager = new GitHub();

        Assert.True(manager.CompareVersions("v1.10.0", "1.9.0") is > 0);
        Assert.True(manager.CompareVersions("1.0.0-beta", "1.0.0") is < 0);

        Exception? exception = Record.Exception(() =>
            manager.CompareVersions("nightly", "1.2.3")
        );
        Assert.Null(exception);
    }

    [Fact]
    public void ChangedWindowsVersionSupersedesRecordedRelease()
    {
        var entry = new ArpEntry("app-key", false, "App", "1.0.0", "Vendor", null, null, false, false, []);
        GitHubReceipts.Record(new GitHubReceipt
        {
            PackageId = "owner/repo",
            ArpKey = entry.Key,
            DisplayName = entry.DisplayName,
            DisplayVersion = entry.DisplayVersion,
            Tag = "v1.0.1",
            Publisher = entry.Publisher,
            AssetName = "App-1.0.1-setup.exe",
        });
        var read = ArpEntries.Source;
        try
        {
            ArpEntries.Source = () => [entry];
            Assert.Equal("1.0.1", Assert.Single(GitHub.ListInstalledEntries()).InstalledVersion);
            entry = entry with { DisplayVersion = "2.0.0" };
            Assert.Equal("2.0.0", Assert.Single(GitHub.ListInstalledEntries()).InstalledVersion);
            entry = entry with { Publisher = "Different vendor" };
            Assert.Empty(GitHub.ListInstalledEntries());
            entry = entry with { Publisher = "Vendor" };
            GitHubReceipts.Record(new GitHubReceipt
            {
                PackageId = "owner/other",
                ArpKey = "APP-KEY",
                DisplayName = entry.DisplayName,
                Publisher = entry.Publisher,
                AssetName = "App-2.0.0-setup.exe",
            });
            Assert.Empty(GitHub.ListInstalledEntries());
        }
        finally
        {
            ArpEntries.Source = read;
            File.Delete(GitHubReceipts.FilePath);
            Directory.Delete(Path.GetDirectoryName(GitHubReceipts.FilePath)!);
        }
    }

    [Fact]
    public void FindPackagesExactRepositorySelectsStableReleaseAndRespectsPreReleaseSetting()
    {
        var stableHandler = new GitHubFakeHttpHandler();
        stableHandler.EnqueueJson(RepositoryJson);
        stableHandler.EnqueueJson(ReleasesJson);
        GitHubApiClient.TestHandlerFactory = () => stableHandler;
        GitHub manager = CreateReadyManager();

        IPackage stable = Assert.Single(manager.FindPackages("owner/repo"));
        Assert.Equal("repo", stable.Name);
        Assert.Equal("owner/repo", stable.Id);
        Assert.Equal("1.2.0", stable.VersionString);
        Assert.Equal(2, stableHandler.Requests.Count);
        Assert.Equal(
            "https://api.github.com/repos/owner/repo",
            stableHandler.Requests[0].Uri.AbsoluteUri
        );
        Assert.Equal(
            "https://api.github.com/repos/owner/repo/releases?per_page=20",
            stableHandler.Requests[1].Uri.AbsoluteUri
        );

        Settings.Set(Settings.K.GitHubIncludePreReleases, true);
        try
        {
            GitHubApiClient.ClearCache();
            var preReleaseHandler = new GitHubFakeHttpHandler();
            preReleaseHandler.EnqueueJson(RepositoryJson);
            preReleaseHandler.EnqueueJson(ReleasesJson);
            GitHubApiClient.TestHandlerFactory = () => preReleaseHandler;

            IPackage preRelease = Assert.Single(manager.FindPackages("owner/repo"));
            Assert.Equal("repo", preRelease.Name);
            Assert.Equal("owner/repo", preRelease.Id);
            Assert.Equal("2.0.0-beta", preRelease.VersionString);
        }
        finally
        {
            Settings.Set(Settings.K.GitHubIncludePreReleases, false);
            GitHubApiClient.TestHandlerFactory = null;
        }
    }

    [Fact]
    public async Task PinnedReleaseRequiresUniqueEligibleTagAndPrefersExactSpelling()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.ReleasesJson(
            GitHubTestJson.Release("v2.0", prerelease: true),
            GitHubTestJson.Release("2.0"),
            GitHubTestJson.Release("v3.0", prerelease: true),
            GitHubTestJson.Release("v4.0"),
            GitHubTestJson.Release("V4.0"),
            GitHubTestJson.Release("5.0"),
            GitHubTestJson.Release("5.0"),
            GitHubTestJson.Release("6.0", draft: true),
            GitHubTestJson.Release("v6.0")
        ));
        GitHubApiClient.TestHandlerFactory = () => handler;
        using var api = new GitHubApiClient();
        Task<GitHubRelease?> Resolve(string version, bool pre = false) =>
            GitHub.GetReleaseAsync(api, "owner/repo", version, includePreReleases: pre);

        Assert.Equal("2.0", (await Resolve("2.0"))?.TagName);
        Assert.Equal("2.0", (await Resolve("2.0", pre: true))?.TagName);
        Assert.Equal("v2.0", (await Resolve("v2.0", pre: true))?.TagName);
        Assert.Null(await Resolve("3.0"));
        Assert.Equal("v3.0", (await Resolve("3.0", pre: true))?.TagName);
        Assert.Null(await Resolve("4.0"));
        Assert.Equal("V4.0", (await Resolve("V4.0"))?.TagName);
        Assert.Null(await Resolve("5.0"));
        Assert.Equal("v6.0", (await Resolve("6.0"))?.TagName);
        Settings.Set(Settings.K.GitHubIncludePreReleases, true);
        Assert.Equal("v3.0", (await Resolve("3.0"))?.TagName);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("1.0", "1.0")]
    [InlineData("V1.0", null)]
    public async Task PinnedReleaseResolvesAliasesAcrossPages(string laterTag, string? expected)
    {
        var handler = new GitHubFakeHttpHandler();
        string[] first = Enumerable.Range(1, 49).Select(i => GitHubTestJson.Release($"2.{i}"))
            .Append(GitHubTestJson.Release("v1.0")).ToArray();
        handler.EnqueueJson(GitHubTestJson.ReleasesJson(first));
        handler.EnqueueJson(GitHubTestJson.ReleasesJson(GitHubTestJson.Release(laterTag)));
        GitHubApiClient.TestHandlerFactory = () => handler;
        using var api = new GitHubApiClient();
        var result = await GitHub.GetReleaseAsync(api, "owner/repo", "1.0");
        Assert.Equal(expected, result?.TagName);
        Assert.Equal(2, handler.Requests.Count);
        Assert.EndsWith("per_page=50&page=2", handler.Requests[1].Uri.Query);
    }

    [Fact]
    public void StableBundleDetailsIgnoreGlobalPreviewAndStaleSelection()
    {
        Settings.Set(Settings.K.GitHubIncludePreReleases, true);
        var handler = new GitHubFakeHttpHandler();
        string releases = GitHubTestJson.ReleasesJson(
            GitHubTestJson.Release("v3.0", prerelease: true, assets: [GitHubTestJson.Asset("preview.exe")]),
            GitHubTestJson.Release("v2.0", assets: [GitHubTestJson.Asset("stable.exe")])
        );
        handler.EnqueueJson(RepositoryJson);
        handler.EnqueueJson(releases);
        handler.EnqueueJson(releases);
        GitHubApiClient.TestHandlerFactory = () => handler;
        var manager = CreateReadyManager();
        var package = new ImportedPackage(new SerializablePackage { Name = "repo", Id = "owner/repo" }, manager, manager.DefaultSource);
        package.installation_options.BundleVersionMode = BundlePolicy.LatestStable;
        package.installation_options.Version = "3.0";
        manager.DetailsHelper.GetDetails(package.Details);
        Assert.EndsWith("/stable.exe", package.Details.InstallerUrl?.AbsoluteUri);
        Assert.Equal("2.0", Assert.Single(manager.DetailsHelper.GetVersions(package)));
    }

    [Fact]
    public void BundleVersionListAndDetailsUseTheSameEligibleTag()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.ReleasesJson(
            GitHubTestJson.Release("v2.0", prerelease: true, assets: [GitHubTestJson.Asset("preview.exe")]),
            GitHubTestJson.Release("2.0", assets: [GitHubTestJson.Asset("stable.exe")]),
            GitHubTestJson.Release("v3.0", prerelease: true, assets: [GitHubTestJson.Asset("next.exe")]),
            GitHubTestJson.Release("v4.0", assets: [GitHubTestJson.Asset("first.exe")]),
            GitHubTestJson.Release("V4.0", assets: [GitHubTestJson.Asset("second.exe")])
        ));
        handler.EnqueueJson(RepositoryJson);
        GitHubApiClient.TestHandlerFactory = () => handler;
        GitHub manager = CreateReadyManager();
        var package = new ImportedPackage(
            new SerializablePackage { Name = "repo", Id = "owner/repo" }, manager, manager.DefaultSource
        );
        Assert.Equal("2.0", Assert.Single(manager.DetailsHelper.GetVersions(package)));
        package.installation_options.PreRelease = true;
        Assert.Equal(new[] { "3.0", "2.0" }, manager.DetailsHelper.GetVersions(package));
        package.installation_options.Version = "2.0";
        manager.DetailsHelper.GetDetails(package.Details);
        Assert.EndsWith("/stable.exe", package.Details.InstallerUrl?.AbsoluteUri);
        package.installation_options.Version = "3.0";
        manager.DetailsHelper.GetDetails(package.Details);
        Assert.EndsWith("/next.exe", package.Details.InstallerUrl?.AbsoluteUri);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public void FindPackagesKeywordQueryUsesSearchAndDoesNotFetchReleases()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.SearchResponse(
                GitHubTestJson.Repository("owner/ripgrep"),
                GitHubTestJson.Repository("owner/ripgrep-gui")
            )
        );
        GitHubApiClient.TestHandlerFactory = () => handler;
        GitHub manager = CreateReadyManager();

        IReadOnlyList<IPackage> packages = manager.FindPackages("ripgrep");

        Assert.Equal(2, packages.Count);
        Assert.Equal(
            new[] { "owner/ripgrep", "owner/ripgrep-gui" },
            packages.Select(package => package.Id).ToArray()
        );
        Assert.All(packages, package =>
        {
            Assert.False(package.HasConcreteVersion);
            Assert.Equal("Latest", package.VersionString);
        });
        Assert.Single(handler.Requests);
        Assert.Contains("/search/repositories", handler.Requests[0].Uri.AbsoluteUri);
        Assert.All(
            handler.Requests,
            request => Assert.DoesNotContain("/releases", request.Uri.AbsoluteUri)
        );
    }

    [Fact]
    public void FindPackagesEmptyQueryUsesWatchedRepositories()
    {
        Settings.SetValue(Settings.K.GitHubWatchedRepositories, "owner/repo");
        try
        {
            var handler = new GitHubFakeHttpHandler();
            handler.EnqueueJson(ReleasesJson);
            GitHubApiClient.TestHandlerFactory = () => handler;
            GitHub manager = CreateReadyManager();

            IPackage package = Assert.Single(manager.FindPackages(string.Empty));

            Assert.Equal("repo", package.Name);
            Assert.Equal("owner/repo", package.Id);
            Assert.Equal("1.2.0", package.VersionString);
            Assert.Single(handler.Requests);
            Assert.Equal(
                "https://api.github.com/repos/owner/repo/releases?per_page=20",
                handler.Requests[0].Uri.AbsoluteUri
            );
        }
        finally
        {
            Settings.SetValue(Settings.K.GitHubWatchedRepositories, string.Empty);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public void FindPackagesReportsApiFailureWithoutFastRepair(HttpStatusCode status)
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.Error("server error"), status);
        GitHubApiClient.TestHandlerFactory = () => handler;
        GitHub manager = CreateReadyManager();

        IReadOnlyList<IPackage> packages = manager.FindPackages("owner/repo", out bool failed);

        Assert.True(failed);
        Assert.Empty(packages);
        Assert.Single(handler.Requests);
        Assert.Equal(
            "https://api.github.com/repos/owner/repo",
            handler.Requests[0].Uri.AbsoluteUri
        );
    }

    [Theory]
    [InlineData("owner/repo")]
    [InlineData("")]
    public void KnownRepositoryWithoutCompatibleInstallerIsNotOffered(string query)
    {
        Settings.SetValue(Settings.K.GitHubWatchedRepositories, "owner/repo");
        var handler = new GitHubFakeHttpHandler();
        if (query.Length > 0)
            handler.EnqueueJson(RepositoryJson);
        handler.EnqueueJson(GitHubTestJson.ReleasesJson(
            GitHubTestJson.Release("v1.0", assets: [GitHubTestJson.Asset("app.zip")])
        ));
        GitHubApiClient.TestHandlerFactory = () => handler;
        GitHub manager = CreateReadyManager();

        Assert.Empty(manager.FindPackages(query, out bool failed));
        Assert.False(failed);
        Assert.Equal(query.Length > 0 ? 2 : 1, handler.Requests.Count);
    }

    [Fact]
    public void WatchedRepositoryTimeoutDoesNotHideLaterResults()
    {
        Settings.SetValue(Settings.K.GitHubWatchedRepositories, "owner/slow; owner/repo");
        var handler = new GitHubFakeHttpHandler();
        handler.Enqueue(_ => throw new TaskCanceledException());
        handler.EnqueueJson(ReleasesJson);
        GitHubApiClient.TestHandlerFactory = () => handler;
        GitHub manager = CreateReadyManager();

        Assert.Equal("owner/repo", Assert.Single(manager.FindPackages("", out bool failed)).Id);
        Assert.True(failed);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public void BundleDetailsFollowCurrentPinOrPreReleaseChoiceAndClearStaleDownloads()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(RepositoryJson);
        handler.EnqueueJson(GitHubTestJson.ReleasesJson(
            CreateDetailsReleaseJson(), GitHubTestJson.Release("v1.1.0")
        ));
        handler.EnqueueJson(ReleasesJson);
        GitHubApiClient.TestHandlerFactory = () => handler;
        GitHub manager = CreateReadyManager();
        var package = new ImportedPackage(
            new SerializablePackage { Name = "repo", Id = "owner/repo", Version = "0.9.0" },
            manager,
            manager.DefaultSource
        );
        package.installation_options.Version = "1.2.0";
        manager.DetailsHelper.GetDetails(package.Details);
        Assert.Equal("1.2.0", package.Details.Version);
        Assert.Equal(DetailsDigestLower, package.Details.InstallerHash);

        package.installation_options.Version = "";
        package.installation_options.PreRelease = true;
        manager.DetailsHelper.GetDetails(package.Details);
        Assert.Equal("2.0.0-beta", package.Details.Version);
        Assert.NotNull(package.Details.InstallerUrl);

        package.installation_options.Version = "1.1.0";
        manager.DetailsHelper.GetDetails(package.Details);
        Assert.Null(package.Details.Version);
        Assert.Null(package.Details.InstallerUrl);
        Assert.Null(package.Details.InstallerHash);
        Assert.False(string.IsNullOrWhiteSpace(package.Details.Description));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public void SourceHelperReturnsOnlyDefaultSourceAndSourcesAreNotEditable()
    {
        var manager = new GitHub();
        var helper = new GitHubSourceHelper(manager);

        IReadOnlyList<IManagerSource> sources = helper.GetSources();

        IManagerSource source = Assert.Single(sources);
        Assert.Same(manager.DefaultSource, source);
        Assert.Equal(new Uri("https://github.com"), source.Url);
        Assert.False(manager.Capabilities.Sources.CanBeEdited);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DetailsHelperPopulatesReleaseAssetAndMetadata(bool update)
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(RepositoryJson);
        handler.EnqueueJson(GitHubTestJson.ReleasesJson(
            GitHubTestJson.Release("v1.0.0", publishedAt: "2024-01-01T00:00:00Z"),
            CreateDetailsReleaseJson()
        ));
        GitHubApiClient.TestHandlerFactory = () => handler;
        GitHub manager = CreateReadyManager();
        var package = update
            ? new Package("repo", "owner/repo", "1.0.0", "1.2.0", manager.DefaultSource, manager)
            : new Package("repo", "owner/repo", "1.2.0", manager.DefaultSource, manager);
        IPackageDetails details = package.Details;

        manager.DetailsHelper.GetDetails(details);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(
            "https://api.github.com/repos/owner/repo",
            handler.Requests[0].Uri.AbsoluteUri
        );
        Assert.Equal(
            "https://api.github.com/repos/owner/repo/releases?per_page=50",
            handler.Requests[1].Uri.AbsoluteUri
        );

        Assert.Equal("1.2.0", details.Version);
        Assert.Equal("2025-02-03T04:05:06.0000000+00:00", details.UpdateDate);
        Assert.Equal("A GitHub repository", details.Description);
        Assert.Equal("owner", details.Publisher);
        Assert.Equal("owner", details.Author);
        Assert.Equal(new[] { "owner" }, details.Tags);
        Assert.Equal(
            new Uri("https://github.com/owner/repo"),
            Assert.IsType<Uri>(details.HomepageUrl)
        );

        Uri installerUrl = Assert.IsType<Uri>(details.InstallerUrl);
        Assert.Equal("github.com", installerUrl.Host);
        Assert.Equal(
            "https://github.com/owner/repo/releases/download/v1.2.0/App-1.2.0-setup.exe",
            installerUrl.AbsoluteUri
        );
        Assert.Equal(DetailsDigestLower, details.InstallerHash);
        Assert.Matches("^[0-9a-f]{64}$", details.InstallerHash);
        Assert.Equal(123456L, details.InstallerSize);
        Assert.Equal("exe", details.InstallerType);
        Assert.Equal("Release notes for 1.2.0", details.ReleaseNotes);
        Assert.Equal(
            new Uri("https://github.com/owner/repo/releases/tag/v1.2.0"),
            Assert.IsType<Uri>(details.ReleaseNotesUrl)
        );
        Assert.Equal(
            new Uri("https://github.com/owner/repo/releases/tag/v1.2.0"),
            Assert.IsType<Uri>(details.ManifestUrl)
        );
        Assert.Null(manager.DetailsHelper.GetIcon(package));
        Assert.Empty(manager.DetailsHelper.GetScreenshots(package));
    }

    private static GitHub CreateReadyManager()
    {
        var manager = new GitHub();
        manager.Initialize();
        Assert.True(manager.IsReady());
        return manager;
    }

    private static string CreateDetailsReleaseJson()
    {
        string asset = GitHubTestJson.Asset(
            "App-1.2.0-setup.exe",
            id: 21,
            size: 123456,
            url: "https://github.com/owner/repo/releases/download/v1.2.0/App-1.2.0-setup.exe",
            digest: DetailsDigestUpper
        );
        return $$"""
            {
              "id": 42,
              "tag_name": "v1.2.0",
              "name": "Version 1.2.0",
              "draft": false,
              "prerelease": false,
              "published_at": "2025-02-03T04:05:06Z",
              "html_url": "https://github.com/owner/repo/releases/tag/v1.2.0",
              "body": "Release notes for 1.2.0",
              "assets": [{{asset}}]
            }
            """;
    }
}
#endif
