using System.Net;
using System.Text;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubManager;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.Managers.WingetManager;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.Tests;

public sealed class GitHubAdoptionTests : IDisposable
{
    private const string Key = "{7A9E4C1B-5F82-4D9E-A3E1-8C4B6D2E9F10}_is1";
    private const string Digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly string _root = Directory.CreateTempSubdirectory("UniGetUI-AdoptionTests-").FullName;
    private readonly Func<IReadOnlyList<ArpEntry>> _oldArp = ArpEntries.Source;
    private readonly string? _oldReceipts = GitHubReceipts.TestPathOverride;
    private readonly Func<HttpMessageHandler>? _oldHandler = GitHubApiClient.TestHandlerFactory;
    private readonly Func<ArpInstalledEntry, IReadOnlyList<string>> _oldUrlHints = GitHubAdoption.UrlHintSource;

    public GitHubAdoptionTests()
    {
        GitHubReceipts.TestPathOverride = Path.Combine(_root, "receipts.json");
        GitHubApiClient.TestHandlerFactory = null;
        GitHubAdoption.UrlHintSource = _ => [];
        GitHubApiClient.ClearCache();
    }

    public void Dispose()
    {
        ArpEntries.Source = _oldArp;
        GitHubReceipts.TestPathOverride = _oldReceipts;
        GitHubApiClient.TestHandlerFactory = _oldHandler;
        GitHubAdoption.UrlHintSource = _oldUrlHints;
        GitHubApiClient.ClearCache();
        Directory.Delete(_root, recursive: true);
    }

    private static ArpEntry Entry(
        string key,
        string name,
        string version,
        string publisher,
        bool perMachine = true)
    {
        var location = new ArpInstalledEntry(
            perMachine ? ArpHive.Machine : ArpHive.User,
            ArpView.Registry64,
            key);
        return new ArpEntry(
            key,
            perMachine,
            name,
            version,
            publisher,
            null,
            null,
            false,
            false,
            [],
            location,
            $@"C:\Program Files\{name}");
    }

    [Fact]
    public void ScanOnlyReturnsLocalPcProgramsNotManagedElsewhereOrAlreadyMapped()
    {
        var winget = new WinGet();
        var npm = new Npm();
        var localKey = "{aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa}_is1";
        var otherManagerKey = "{bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb}_is1";
        var claimedKey = "{cccccccc-cccc-4ccc-8ccc-cccccccccccc}_is1";
        var equallyNamedKey = "{dddddddd-dddd-4ddd-8ddd-dddddddddddd}_is1";
        var orphanKey = "{eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee}_is1";

        var localEntry = Entry(localKey, "Local Tool", "1.0", "Local Publisher");
        var claimedEntry = Entry(claimedKey, "Claimed Tool", "2.0", "Claimed Publisher");
        ArpEntry[] arpEntries =
        [
            localEntry,
            Entry(otherManagerKey, "Other Manager Tool", "1.0", "Other"),
            claimedEntry,
            Entry(equallyNamedKey, "Npm Tool", "1.0", "Npm Publisher"),
            Entry(orphanKey, "Orphan Tool", "1.0", "Orphan"),
        ];
        ArpEntries.Source = () => arpEntries;

        var packages = new List<IPackage>
        {
            new Package("Local Tool", @"ARP\Machine\X64\" + localKey, "1.0", winget.LocalPcSource, winget)
            {
                InstalledEntry = localEntry.Location,
            },
            new Package("Claimed Tool", @"ARP\Machine\X64\" + claimedKey, "2.0", winget.LocalPcSource, winget)
            {
                InstalledEntry = claimedEntry.Location,
            },
            new Package("Other Manager Tool", @"ARP\Machine\X64\" + otherManagerKey, "1.0", winget.LocalPcSource, winget)
            {
                InstalledEntry = Entry(otherManagerKey, "Other Manager Tool", "1.0", "Other").Location,
            },
            new Package("Other Manager Tool", "other-manager-tool", "1.0", npm.DefaultSource, npm),
            new Package("Npm Tool", "npm-tool", "1.0", npm.DefaultSource, npm),
        };
        GitHubReceipt[] receipts =
        [
            new GitHubReceipt
            {
                PackageId = "owner/Claimed-Tool",
                ArpKey = claimedKey,
                ArpPerMachine = true,
            },
        ];

        var candidates = GitHubAdoption.Scan(packages, arpEntries, receipts);

        var only = Assert.Single(candidates);
        Assert.Equal("Local Tool", only.DisplayName);
        Assert.Equal(localEntry.Location, only.Entry);
        Assert.True(only.PerMachine);
        Assert.False(only.IsMsi);
    }

    [Fact]
    public async Task SuggestMatchesRepositoryByNameAndOffersItsWindowsInstaller()
    {
        var candidate = new GitHubAdoptionCandidate(
            new ArpInstalledEntry(ArpHive.Machine, ArpView.Registry64, Key),
            "FluidCursor",
            "2.7.0",
            "FluidCursor Contributors",
            true,
            @"C:\Program Files\FluidCursor",
            false);
        GitHubApiClient.TestHandlerFactory = () => new AdoptionFakeHandler();

        var suggestion = await GitHubAdoption.SuggestAsync(candidate);

        Assert.False(suggestion.RateLimited);
        Assert.Equal("lyfiiu/FluidCursor", suggestion.FullName);
        Assert.Equal("v2.7.0", suggestion.TagName);
        Assert.Equal("FluidCursor-win64-setup.exe", suggestion.AssetName);
        Assert.Null(suggestion.Error);
    }

    [Fact]
    public async Task AdoptCreatesAReceiptForTheConfirmedRepositoryAndArpEntry()
    {
        var arpEntry = Entry(Key, "FluidCursor", "2.7.0", "FluidCursor Contributors");
        ArpEntries.Source = () => [arpEntry];
        GitHubApiClient.TestHandlerFactory = () => new AdoptionFakeHandler();
        var candidate = new GitHubAdoptionCandidate(
            arpEntry.Location!,
            "FluidCursor",
            "2.7.0",
            "FluidCursor Contributors",
            true,
            arpEntry.InstallLocation,
            false);

        var result = await GitHubAdoption.AdoptAsync(candidate, "lyfiiu/FluidCursor");

        Assert.True(result.Success, result.Message);
        var receipt = Assert.Single(GitHubReceipts.Load());
        Assert.Equal("lyfiiu/FluidCursor", receipt.PackageId);
        Assert.Equal("v2.7.0", receipt.Tag);
        Assert.Equal("2.7.0", receipt.NormalizedVersion);
        Assert.Equal("FluidCursor-win64-setup.exe", receipt.AssetName);
        Assert.Equal("FluidCursor", receipt.DisplayName);
        Assert.Equal("2.7.0", receipt.DisplayVersion);
        Assert.Equal(Key, receipt.ArpKey);
        Assert.True(receipt.ArpPerMachine);
        Assert.Equal("machine", receipt.Scope);
        Assert.Equal("FluidCursor Contributors", receipt.Publisher);
        Assert.Equal($"sha256:{Digest["sha256:".Length..]}", $"sha256:{receipt.Sha256}");
        Assert.Equal(arpEntry.InstallLocation, receipt.ActualInstallLocation);
    }

    [Fact]
    public async Task AdoptRejectsAnAlreadyMappedArpEntryAndWritesNothing()
    {
        var arpEntry = Entry(Key, "FluidCursor", "2.7.0", "FluidCursor Contributors");
        ArpEntries.Source = () => [arpEntry];
        GitHubReceipts.Record(new GitHubReceipt
        {
            PackageId = "other/FluidCursor",
            ArpKey = Key,
            ArpPerMachine = true,
        });
        var candidate = new GitHubAdoptionCandidate(
            arpEntry.Location!,
            "FluidCursor",
            "2.7.0",
            "FluidCursor Contributors",
            true,
            arpEntry.InstallLocation,
            false);

        var result = await GitHubAdoption.AdoptAsync(candidate, "lyfiiu/FluidCursor");

        Assert.False(result.Success);
        Assert.Equal("other/FluidCursor", Assert.Single(GitHubReceipts.Load()).PackageId);
    }

    [Fact]
    public async Task AdoptRejectsAProgramWithoutAnInstalledVersion()
    {
        var arpEntry = Entry(Key, "FluidCursor", "", "FluidCursor Contributors");
        ArpEntries.Source = () => [arpEntry];
        GitHubApiClient.TestHandlerFactory = () => new AdoptionFakeHandler();
        var candidate = new GitHubAdoptionCandidate(
            arpEntry.Location!,
            "FluidCursor",
            "",
            "FluidCursor Contributors",
            true,
            arpEntry.InstallLocation,
            false);

        var result = await GitHubAdoption.AdoptAsync(candidate, "lyfiiu/FluidCursor");

        Assert.False(result.Success);
        Assert.Empty(GitHubReceipts.Load());
    }

    [Fact]
    public async Task AdoptedProgramIsListedAndOffersANewerReleaseAsAnUpdate()
    {
        var arpEntry = Entry(Key, "FluidCursor", "2.7.0", "FluidCursor Contributors");
        ArpEntries.Source = () => [arpEntry];
        GitHubApiClient.TestHandlerFactory = () => new AdoptionFakeHandler(includeNewerRelease: true);
        var candidate = new GitHubAdoptionCandidate(
            arpEntry.Location!,
            "FluidCursor",
            "2.7.0",
            "FluidCursor Contributors",
            true,
            arpEntry.InstallLocation,
            false);
        Assert.True((await GitHubAdoption.AdoptAsync(candidate, "lyfiiu/FluidCursor")).Success);

        var installed = Assert.Single(GitHub.ListInstalledEntries());
        Assert.Equal("FluidCursor", installed.Name);
        Assert.Equal("2.7.0", installed.InstalledVersion);

        var manager = new GitHub();
        manager.Initialize();
        var updates = manager.GetAvailableUpdates(out bool failed);

        Assert.False(failed);
        var update = Assert.Single(updates);
        Assert.Equal("lyfiiu/FluidCursor", update.Id);
        Assert.Equal("2.7.0", update.VersionString);
        Assert.Equal("2.8.0", update.NewVersionString);
    }

    [Fact]
    public async Task SuggestFindsAPulseRepositoryBeyondTheFirstThreeAndBreaksAnAssetTie()
    {
        var candidate = new GitHubAdoptionCandidate(
            new ArpInstalledEntry(ArpHive.Machine, ArpView.Registry64, Key),
            "Pulse 1.0.64",
            "1.0.64",
            null,
            true,
            @"E:\SoftWare\Pulse",
            false);
        GitHubApiClient.TestHandlerFactory = () => new PulseFakeHandler();

        var suggestion = await GitHubAdoption.SuggestAsync(candidate);

        Assert.False(suggestion.RateLimited);
        Assert.Equal("jimmgreen/pulse", suggestion.FullName);
        Assert.Equal("v1.0.64", suggestion.TagName);
        Assert.Equal("PulseSetup-1.0.64.exe", suggestion.AssetName);
        Assert.Null(suggestion.Error);

        var arpEntry = Entry(Key, "Pulse 1.0.64", "1.0.64", "");
        arpEntry = arpEntry with { Publisher = null, InstallLocation = @"E:\SoftWare\Pulse" };
        ArpEntries.Source = () => [arpEntry];
        var adopted = await GitHubAdoption.AdoptAsync(
            candidate with { Entry = arpEntry.Location!, Publisher = null, InstallLocation = @"E:\SoftWare\Pulse" },
            "jimmgreen/pulse");
        Assert.True(adopted.Success, adopted.Message);
        Assert.Equal("PulseSetup-1.0.64.exe", Assert.Single(GitHubReceipts.Load()).AssetName);
    }

    [Fact]
    public async Task SuggestUsesHelpLinkOwnerHintAndMatchesTurboByInstalledVersion()
    {
        var candidate = new GitHubAdoptionCandidate(
            new ArpInstalledEntry(ArpHive.User, ArpView.Registry64, "Turbo"),
            "Turbo",
            "158.0.8127.98",
            "The Turbo Authors",
            false,
            @"E:\SoftWare\Turbo",
            false);
        GitHubAdoption.UrlHintSource = _ => ["https://tbrowser.cn/"];
        var handler = new TurboFakeHandler();
        GitHubApiClient.TestHandlerFactory = () => handler;

        var suggestion = await GitHubAdoption.SuggestAsync(candidate);

        Assert.False(suggestion.RateLimited);
        Assert.Equal("tbrowser/Turbo-Browser", suggestion.FullName);
        Assert.Equal("158.0.8127.98", suggestion.TagName);
        Assert.Equal("TurboSetup_158.0.8127.98.exe", suggestion.AssetName);
        Assert.Contains(handler.Requests, uri =>
            uri.Query.Contains("tbrowser", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RemoveMappingRemovesTheReceiptWithoutTouchingTheInstalledProgram()
    {
        GitHubReceipts.Record(new GitHubReceipt
        {
            PackageId = "owner/tool",
            DisplayName = "Tool",
            ArpKey = Key,
            ArpPerMachine = true,
        });
        Assert.Single(GitHubAdoption.ListMappings());

        var result = GitHubAdoption.RemoveMapping("owner/tool");

        Assert.True(result.Success, result.Message);
        Assert.Empty(GitHubReceipts.Load());
        Assert.Empty(GitHubAdoption.ListMappings());
    }

    [Fact]
    public async Task ChangeMappingRestoresTheOldReceiptWhenTheNewRepositoryIsInvalid()
    {
        var arpEntry = Entry(Key, "Tool", "1.0.0", "Tool Publisher");
        ArpEntries.Source = () => [arpEntry];
        var oldReceipt = new GitHubReceipt
        {
            PackageId = "owner/tool",
            CanonicalFullName = "owner/tool",
            DisplayName = "Tool",
            DisplayVersion = "1.0.0",
            NormalizedVersion = "1.0.0",
            ArpKey = Key,
            ArpPerMachine = true,
        };
        GitHubReceipts.Record(oldReceipt);

        var result = await GitHubAdoption.ChangeMappingAsync("owner/tool", "not a repository");

        Assert.False(result.Success);
        Assert.Equal("owner/tool", Assert.Single(GitHubReceipts.Load()).PackageId);
    }

    private sealed class AdoptionFakeHandler(bool includeNewerRelease = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            string json;
            if (path.Equals("/repos/lyfiiu/FluidCursor", StringComparison.OrdinalIgnoreCase))
                json = """
                    {"full_name":"lyfiiu/FluidCursor","name":"FluidCursor","description":"Cursor app","owner":{"login":"lyfiiu"},"html_url":"https://github.com/lyfiiu/FluidCursor"}
                    """;
            else if (path.Equals("/search/repositories", StringComparison.OrdinalIgnoreCase))
                json = """
                    {"total_count":1,"items":[{"full_name":"lyfiiu/FluidCursor","name":"FluidCursor","description":"Cursor app","owner":{"login":"lyfiiu"},"html_url":"https://github.com/lyfiiu/FluidCursor"}]}
                    """;
            else if (path.Equals("/repos/lyfiiu/FluidCursor/releases", StringComparison.OrdinalIgnoreCase))
                json = includeNewerRelease
                    ? """
                        [{"id":504073149,"tag_name":"v2.8.0","name":"FluidCursor v2.8.0","draft":false,"prerelease":false,"published_at":"2027-01-01T00:00:00Z","html_url":"https://github.com/lyfiiu/FluidCursor/releases/tag/v2.8.0","assets":[{"id":972255365,"name":"FluidCursor-win64-setup.exe","size":2732793,"browser_download_url":"https://github.com/lyfiiu/FluidCursor/releases/download/v2.8.0/FluidCursor-win64-setup.exe","digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]},{"id":504073148,"tag_name":"v2.7.0","name":"FluidCursor v2.7.0","draft":false,"prerelease":false,"published_at":"2026-12-30T14:46:48Z","html_url":"https://github.com/lyfiiu/FluidCursor/releases/tag/v2.7.0","assets":[{"id":972255364,"name":"FluidCursor-win64-setup.exe","size":2732792,"browser_download_url":"https://github.com/lyfiiu/FluidCursor/releases/download/v2.7.0/FluidCursor-win64-setup.exe","digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}]
                        """
                    : """
                        [{"id":504073148,"tag_name":"v2.7.0","name":"FluidCursor v2.7.0","draft":false,"prerelease":false,"published_at":"2026-12-30T14:46:48Z","html_url":"https://github.com/lyfiiu/FluidCursor/releases/tag/v2.7.0","assets":[{"id":972255364,"name":"FluidCursor-win64-setup.exe","size":2732792,"browser_download_url":"https://github.com/lyfiiu/FluidCursor/releases/download/v2.7.0/FluidCursor-win64-setup.exe","digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}]
                        """;
            else
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"message":"Not Found"}""", Encoding.UTF8, "application/json"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class PulseFakeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            string json;
            HttpStatusCode status = HttpStatusCode.OK;
            if (path.Equals("/search/repositories", StringComparison.OrdinalIgnoreCase))
                json = """
                    {"total_count":4,"items":[
                      {"full_name":"aaa/pulse","name":"pulse","description":"first","owner":{"login":"aaa"}},
                      {"full_name":"bbb/pulse","name":"pulse","description":"second","owner":{"login":"bbb"}},
                      {"full_name":"ccc/pulse","name":"pulse","description":"third","owner":{"login":"ccc"}},
                      {"full_name":"jimmgreen/pulse","name":"pulse","description":"Pulse file manager","owner":{"login":"jimmgreen"}}
                    ]}
                    """;
            else if (path.Equals("/repos/jimmgreen/pulse", StringComparison.OrdinalIgnoreCase))
                json = """
                    {"full_name":"jimmgreen/pulse","name":"pulse","description":"Pulse file manager","owner":{"login":"jimmgreen"},"html_url":"https://github.com/jimmgreen/pulse"}
                    """;
            else if (path.Equals("/repos/jimmgreen/pulse/releases", StringComparison.OrdinalIgnoreCase))
                json = """
                    [{"id":501,"tag_name":"v1.0.64","name":"Pulse 1.0.64","draft":false,"prerelease":false,"published_at":"2026-12-17T00:00:00Z","html_url":"https://github.com/jimmgreen/pulse/releases/tag/v1.0.64","assets":[
                      {"id":600,"name":"PulseSetup-1.0.64-win81.exe","size":3000,"browser_download_url":"https://github.com/jimmgreen/pulse/releases/download/v1.0.64/PulseSetup-1.0.64-win81.exe","digest":"sha256:1111111111111111111111111111111111111111111111111111111111111111"},
                      {"id":601,"name":"PulseSetup-1.0.64.exe","size":3001,"browser_download_url":"https://github.com/jimmgreen/pulse/releases/download/v1.0.64/PulseSetup-1.0.64.exe","digest":"sha256:2222222222222222222222222222222222222222222222222222222222222222"}
                    ]}]
                    """;
            else if (path.StartsWith("/repos/", StringComparison.OrdinalIgnoreCase)
                     && path.EndsWith("/releases", StringComparison.OrdinalIgnoreCase))
                json = "[]";
            else
            {
                status = HttpStatusCode.NotFound;
                json = """{"message":"Not Found"}""";
            }
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class TurboFakeHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            Requests.Add(uri);
            string path = uri.AbsolutePath;
            string json;
            HttpStatusCode status = HttpStatusCode.OK;
            if (path.Equals("/search/repositories", StringComparison.OrdinalIgnoreCase)
                && uri.Query.Contains("tbrowser", StringComparison.OrdinalIgnoreCase))
                json = """
                    {"total_count":1,"items":[{"full_name":"tbrowser/Turbo-Browser","name":"Turbo-Browser","description":"Turbo Browser","owner":{"login":"tbrowser"}}]}
                    """;
            else if (path.Equals("/repos/tbrowser/Turbo-Browser/releases", StringComparison.OrdinalIgnoreCase))
                json = """
                    [{"id":700,"tag_name":"158.0.8127.98","name":"Turbo 158.0.8127.98","draft":false,"prerelease":false,"published_at":"2026-12-31T00:00:00Z","html_url":"https://github.com/tbrowser/Turbo-Browser/releases/tag/158.0.8127.98","assets":[
                      {"id":701,"name":"TurboSetup_158.0.8127.98.dmg","size":100,"browser_download_url":"https://github.com/tbrowser/Turbo-Browser/releases/download/158.0.8127.98/TurboSetup_158.0.8127.98.dmg","digest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
                      {"id":702,"name":"TurboSetup_158.0.8127.98.exe","size":200,"browser_download_url":"https://github.com/tbrowser/Turbo-Browser/releases/download/158.0.8127.98/TurboSetup_158.0.8127.98.exe","digest":"sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"},
                      {"id":703,"name":"Turbo_158.0.8127.98_portable.7z","size":300,"browser_download_url":"https://github.com/tbrowser/Turbo-Browser/releases/download/158.0.8127.98/Turbo_158.0.8127.98_portable.7z","digest":"sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"}
                    ]}]
                    """;
            else if (path.Equals("/search/repositories", StringComparison.OrdinalIgnoreCase))
                json = """{"total_count":0,"items":[]}""";
            else
            {
                status = HttpStatusCode.NotFound;
                json = """{"message":"Not Found"}""";
            }
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
