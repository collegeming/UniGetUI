#if WINDOWS
using System.Security.Cryptography;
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
public sealed class GitHubInstallerSafetyTests : IDisposable
{
    private const string Repo = "owner/SafetyTest";
    private const string Product = "{11111111-1111-4111-8111-111111111111}";
    private const string Upgrade = "{22222222-2222-4222-8222-222222222222}";
    private static readonly ArpEntry App = new("app-key", false, "App", "1.0", "Vendor", null, null, false, false, []);
    private readonly string _root = Directory.CreateTempSubdirectory("UniGetUI-GitHubSafety-").FullName;
    private readonly string? _oldPath = GitHubReceipts.TestPathOverride;
    private readonly Func<IReadOnlyList<ArpEntry>> _oldSource = ArpEntries.Source;
    private readonly Func<InstallerProcess, Task<int>> _oldRun = WinInstallerRunner.RunProcess;
    private readonly Func<string, SignatureCheck> _oldVerify = Authenticode.Verify;
    private readonly Func<HttpMessageHandler>? _oldApi = GitHubApiClient.TestHandlerFactory;
    private readonly Func<HttpMessageHandler>? _oldDownload = GitHubDownloader.TestHandlerFactory;
    private readonly bool _oldAllowUnsigned;
    private readonly GitHubFakeHttpHandler _http = new();
    private readonly List<InstallerProcess> _started = [];
    private readonly List<string> _log = [];
    private readonly GitHub _manager = new();

    public GitHubInstallerSafetyTests()
    {
        GitHubReceipts.TestPathOverride = Path.Combine(_root, "receipts.json");
        _oldAllowUnsigned = Settings.Get(Settings.K.GitHubAllowUnsigned);
        Settings.Set(Settings.K.GitHubAllowUnsigned, false);
        GitHubApiClient.ClearCache();
        GitHubApiClient.TestHandlerFactory = GitHubDownloader.TestHandlerFactory = () => _http;
        ArpEntries.Source = () => [];
        WinInstallerRunner.RunProcess = process =>
        {
            _started.Add(process);
            return Task.FromResult(1);
        };
    }

    public void Dispose()
    {
        WinInstallerRunner.RunProcess = _oldRun;
        ArpEntries.Source = _oldSource;
        Authenticode.Verify = _oldVerify;
        GitHubApiClient.TestHandlerFactory = _oldApi;
        GitHubDownloader.TestHandlerFactory = _oldDownload;
        GitHubApiClient.ClearCache();
        GitHubReceipts.TestPathOverride = _oldPath;
        Settings.Set(Settings.K.GitHubAllowUnsigned, _oldAllowUnsigned);
        Directory.Delete(_root, recursive: true);
    }

    private Task<OperationVeredict?> Perform(OperationType operation, InstallOptions? options = null)
    {
        var package = new Package("App", Repo, "1.0", "2.0", _manager.DefaultSource, _manager);
        return new GitHubOperationHelper(_manager).TryPerformAsync(
            package, options ?? new InstallOptions(), operation, _log.Add, _ => { }, default);
    }

    private static GitHubReceipt ExeReceipt(ArpEntry entry, string packageId = Repo, string assetName = "SafetyTest.exe") => new()
    {
        PackageId = packageId,
        CanonicalFullName = packageId,
        Tag = "v1.0",
        NormalizedVersion = "1.0",
        AssetName = assetName,
        InstallerKind = "nsis",
        ArpKey = entry.Key,
        ArpPerMachine = entry.PerMachine,
        Scope = GitHubInstaller.ScopeOf(entry),
        DisplayName = entry.DisplayName,
        DisplayVersion = entry.DisplayVersion,
        Publisher = InstallerDetails.Clean(entry.Publisher),
    };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task UpdateRequiresAReceiptWithAnAssetBeforeNetworkAccess(string? assetName)
    {
        if (assetName is not null)
            GitHubReceipts.Record(ExeReceipt(App, assetName: assetName));
        Assert.Equal(OperationVeredict.Failure, await Perform(OperationType.Update));
        Assert.Empty(_http.Requests);
        Assert.Empty(_started);
    }

    [Fact]
    public async Task AmbiguousOrReassignedKeyDoesNotAuthorizeUninstall()
    {
        GitHubReceipts.Record(ExeReceipt(App));
        string path = Path.Combine(_root, "uninstall.exe");
        File.WriteAllBytes(path, []);
        var entry = App with { UninstallString = $"\"{path}\"" };
        ArpEntries.Source = () => [entry, entry with { Key = entry.Key.ToUpperInvariant() }];
        Assert.Equal(OperationVeredict.Failure, await Perform(OperationType.Uninstall));
        ArpEntries.Source = () => [entry with { Publisher = "Other" }];
        Assert.Equal(OperationVeredict.Failure, await Perform(OperationType.Uninstall));
        ArpEntries.Source = () => [entry with { DisplayName = "App CLI" }];
        Assert.Equal(OperationVeredict.Failure, await Perform(OperationType.Uninstall));
        ArpEntries.Source = () => [entry];
        GitHubReceipts.Record(ExeReceipt(App, "owner/Other"));
        Assert.Equal(OperationVeredict.Failure, await Perform(OperationType.Uninstall));
        Assert.Empty(_started);
        Assert.NotNull(GitHubReceipts.Find(Repo));
    }

    [Theory]
    [InlineData(null, "Vendor")]
    [InlineData(" ", "Vendor")]
    [InlineData("App", null)]
    [InlineData("App", " ")]
    public void IncompleteExeIdentityCannotBindToAnExistingKey(string? name, string? publisher)
    {
        var incomplete = App with { DisplayName = name, Publisher = publisher };
        Assert.Null(GitHubInstaller.FindRegisteredEntry([App], ExeReceipt(incomplete)));
        Assert.Null(GitHubInstaller.FindRegisteredEntry([incomplete], ExeReceipt(App)));
    }

    [Fact]
    public async Task NsisUsesRecordedKindAndKeepsReceiptOnUninstallerFailure()
    {
        GitHubReceipts.Record(ExeReceipt(App with { DisplayName = "APP 1.0 (x64)", Publisher = "vendor" }));
        string path = Path.Combine(_root, "uninstall.exe");
        File.WriteAllBytes(path, []);
        ArpEntries.Source = () => [App with { UninstallString = $"\"{path}\"" }];

        Assert.Equal(OperationVeredict.Failure, await Perform(OperationType.Uninstall));
        var process = Assert.Single(_started);
        Assert.Equal(path, process.FileName);
        Assert.Equal("/S", process.Arguments);
        Assert.NotNull(GitHubReceipts.Find(Repo));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{\"packageId\":\"owner/app\"},{\"packageId\":\"OWNER/APP\"}]")]
    public async Task InvalidStoreBlocksInstallAndRemovalWithoutRewriting(string contents)
    {
        File.WriteAllText(GitHubReceipts.FilePath, contents);
        Assert.Equal(OperationVeredict.Failure, await Perform(OperationType.Install));
        Assert.Throws<InvalidDataException>(() => GitHubReceipts.Remove("owner/app"));
        Assert.Empty(_http.Requests);
        Assert.Equal(contents, File.ReadAllText(GitHubReceipts.FilePath));
    }

    [Fact]
    public void ExeBindingRequiresUniqueNewEntryWithMatchingPublisher()
    {
        var metadata = new InstallerMetadata("App", "App", "2.0", [], new InstallerDetails(InstallerKind.Nsis, App.Publisher));
        var added = App with { Key = "new-key", DisplayVersion = "2.0" };
        Assert.Null(GitHubInstaller.FindInstalledEntry(metadata, null, [App], [App]));
        Assert.Null(GitHubInstaller.FindInstalledEntry(metadata, null, [], [added with { Publisher = null }]));
        Assert.Null(GitHubInstaller.FindInstalledEntry(metadata, null, [], [added with { DisplayName = "App CLI" }]));
        Assert.Null(GitHubInstaller.FindInstalledEntry(metadata, null, [], [App, added]));
        Assert.Same(added, GitHubInstaller.FindInstalledEntry(metadata, null, [App], [App, added]));
        Assert.Null(GitHubInstaller.FindInstalledEntry(metadata, App, [App], [added]));
        var updated = App with { DisplayVersion = "2.0" };
        Assert.Same(updated, GitHubInstaller.FindInstalledEntry(metadata, App, [App], [updated]));
    }

    [Fact]
    public void MsiUpgradeRequiresRecordedFamilyAndBindsOnlyTheNewProductInScope()
    {
        var old = App with { Key = Product, WindowsInstaller = true };
        var updated = old with { Key = "{33333333-3333-4333-8333-333333333333}", DisplayVersion = "2.0" };
        GitHubReceipts.Record(new GitHubReceipt { PackageId = Repo, ArpKey = Product, ProductCode = Product, UpgradeCode = Upgrade });
        var receipt = Assert.Single(GitHubReceipts.Load());
        var target = new InstallerDetails(InstallerKind.Msi, ProductCode: updated.Key, UpgradeCode: Upgrade, Scope: "user");
        static InstallerMetadata Metadata(InstallerDetails details) => new(Upgrade, "App", "2.0", [], details);
        Assert.False(GitHubInstaller.MatchesUpdate(receipt, old, Metadata(target with { UpgradeCode = null })));
        Assert.False(GitHubInstaller.MatchesUpdate(receipt, old, Metadata(target with { UpgradeCode = Product })));
        Assert.False(GitHubInstaller.MatchesUpdate(receipt, old, Metadata(target with { Scope = "machine" })));
        var metadata = Metadata(target);
        Assert.True(GitHubInstaller.MatchesUpdate(receipt, old, metadata));
        Assert.Null(GitHubInstaller.FindInstalledEntry(metadata, old, [old], [old, updated with { PerMachine = true }]));
        Assert.Same(updated, GitHubInstaller.FindInstalledEntry(metadata, old, [old], [old, updated]));
    }

    [Fact]
    public async Task ChangedStagedFileIsRejectedBeforeMetadataOrSignatureChecks()
    {
        string staged = Path.Combine(_root, "test.exe");
        File.WriteAllText(staged, "replaced");
        Authenticode.Verify = _ => throw new InvalidOperationException("Unexpected signature check");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => GitHubInstaller.InstallAsync(
            staged, new string('0', 64), null, _log.Add, _ => { }, default));
        Assert.Contains("SHA-256", error.Message);
        Assert.Empty(_started);
    }

    private (string Digest, ArpEntry Entry) QueueInstaller(string tag, bool prerelease = false)
    {
        // Use the manager's version resource, independent of the test assembly's name and size.
        byte[] bytes = [.. File.ReadAllBytes(typeof(GitHub).Assembly.Location), .. "NullsoftInst"u8];
        string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string asset = GitHubTestJson.Asset("SafetyTest.exe", size: bytes.Length, digest: digest,
            url: $"https://github.com/{Repo}/releases/download/{tag}/SafetyTest.exe");
        _http.EnqueueJson(GitHubTestJson.Repository(Repo))
            .EnqueueJson(GitHubTestJson.ReleasesJson(GitHubTestJson.Release(tag, prerelease: prerelease, assets: [asset])))
            .Enqueue(new HttpResponseMessage { Content = new ByteArrayContent(bytes) });
        using var stream = new MemoryStream(bytes);
        var pe = PeReader.Read(stream);
        var entry = App with { DisplayName = pe.String("ProductName"), Publisher = pe.String("CompanyName") };
        Authenticode.Verify = _ => new SignatureCheck(0, "Test");
        WinInstallerRunner.RunProcess = process =>
        {
            _started.Add(process);
            Assert.Throws<IOException>(() => File.WriteAllBytes(process.FileName, []));
            ArpEntries.Source = () => [entry];
            return Task.FromResult(0);
        };
        return (digest, entry);
    }

    [Fact]
    public async Task MatchingDigestCannotWaiveSignatureCheck()
    {
        QueueInstaller("v2.0");
        Authenticode.Verify = _ => new SignatureCheck(unchecked((int)0x800B0100), null);
        await Assert.ThrowsAsync<InvalidDataException>(() => Perform(OperationType.Install, new InstallOptions { SkipHashCheck = true }));
        Assert.Empty(_started);
        Assert.Empty(GitHubReceipts.Load());
    }

    [Fact]
    public async Task UnsignedInstallerIsBlockedByDefaultWithActionableMessage()
    {
        QueueInstaller("v2.0");
        Authenticode.Verify = _ => new SignatureCheck(unchecked((int)0x800B0100), null);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Perform(OperationType.Install));

        Assert.Contains("not signed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(CoreTools.Translate(
            "To install unsigned installers from GitHub Releases, turn on “Allow unsigned installers from GitHub Releases” in the GitHub Releases settings. Only do this for publishers you trust."),
            error.Message);
        Assert.Empty(_started);
        Assert.Empty(GitHubReceipts.Load());
    }

    [Fact]
    public async Task UnsignedInstallerIsAcceptedOnlyWhenTheSettingAllowsIt()
    {
        var (digest, _) = QueueInstaller("v2.0");
        Authenticode.Verify = _ => new SignatureCheck(unchecked((int)0x800B0100), null);
        Settings.Set(Settings.K.GitHubAllowUnsigned, true);

        Assert.Equal(OperationVeredict.Success, await Perform(OperationType.Install));

        Assert.Single(_started);
        Assert.Contains(
            CoreTools.Translate("The installer is not signed. It will be installed because unsigned installers are allowed in the GitHub Releases settings."),
            _log);
        var receipt = Assert.Single(GitHubReceipts.Load());
        Assert.Equal(digest, receipt.Sha256);
    }

    [Theory]
    [InlineData(unchecked((int)0x80096010))]
    [InlineData(unchecked((int)0x800B0109))]
    [InlineData(unchecked((int)0x800B010C))]
    public async Task AllowingUnsignedInstallersNeverAllowsAnInvalidSignature(int status)
    {
        QueueInstaller("v2.0");
        Authenticode.Verify = _ => new SignatureCheck(status, null);
        Settings.Set(Settings.K.GitHubAllowUnsigned, true);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Perform(OperationType.Install));

        Assert.Contains(CoreTools.Translate("Installers with an invalid or untrusted signature are always blocked."), error.Message);
        Assert.Empty(_started);
        Assert.Empty(GitHubReceipts.Load());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExeUpdateRejectsAnotherProductOrPublisherBeforeLaunch(bool samePublisher)
    {
        var (_, target) = QueueInstaller("v2.0");
        var original = samePublisher
            ? target with { DisplayName = target.DisplayName + " CLI" }
            : target with { Publisher = "Another vendor" };
        ArpEntries.Source = () => [original];
        GitHubReceipts.Record(ExeReceipt(original));

        Assert.Equal(OperationVeredict.Failure, await Perform(OperationType.Update));
        Assert.Contains(_http.Requests, r => r.Uri.AbsolutePath.EndsWith("/SafetyTest.exe", StringComparison.Ordinal));
        Assert.Empty(_started);
        Assert.Equal("v1.0", Assert.Single(GitHubReceipts.Load()).Tag);
    }

    [Fact]
    public async Task VerifiedUpdateRecordsNewTagEvenWhenArpVersionDoesNotChange()
    {
        var (_, entry) = QueueInstaller("v1.5");
        var original = entry with { DisplayName = entry.DisplayName + " 1.0 (x64)" };
        ArpEntries.Source = () => [original];
        GitHubReceipts.Record(ExeReceipt(original));
        Assert.Equal(OperationVeredict.Success, await Perform(OperationType.Update, new InstallOptions { Version = "1.5", VersionIsExplicit = true }));
        Assert.Single(_started);
        var receipt = Assert.Single(GitHubReceipts.Load());
        Assert.Equal("v1.5", receipt.Tag);
        Assert.Equal("1.5", receipt.NormalizedVersion);
        Assert.Equal(entry.DisplayName, receipt.DisplayName);
        Assert.Equal(entry.Publisher, receipt.Publisher);
        Assert.Equal(entry.DisplayVersion, receipt.DisplayVersion);
        Assert.Equal(entry.Key, receipt.ArpKey);
    }

    [Fact]
    public async Task InstallationReportsLockedStoreAndLeavesRecoverableReceipt()
    {
        var (digest, _) = QueueInstaller("v2.0-beta", prerelease: true);
        File.WriteAllText(GitHubReceipts.FilePath, "[]");
        using var locked = File.OpenRead(GitHubReceipts.FilePath);
        Assert.Equal(OperationVeredict.Failure, await Perform(OperationType.Install, new InstallOptions { PreRelease = true }));
        Assert.Single(_started);
        Assert.Equal("[]", File.ReadAllText(GitHubReceipts.FilePath));
        string recovery = Assert.Single(Directory.GetFiles(_root, "*.recovery.json"));
        Assert.Contains(_log, message => message.Contains(recovery, StringComparison.Ordinal));
        GitHubReceipts.TestPathOverride = recovery;
        var receipt = Assert.Single(GitHubReceipts.Load());
        Assert.Equal(digest, receipt.Sha256);
        Assert.Equal("v2.0-beta", receipt.Tag);
        Assert.Equal(App.Key, receipt.ArpKey);
    }
}
#endif
