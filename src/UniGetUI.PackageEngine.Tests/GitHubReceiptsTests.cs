#if WINDOWS
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

namespace UniGetUI.PackageEngine.Tests;

[Collection("GitHubManagerTests")]
public sealed class GitHubReceiptsTests : IDisposable
{
    private readonly string _sandboxDirectory;
    private readonly string _receiptsPath;

    public GitHubReceiptsTests()
    {
        GitHubReceipts.TestPathOverride = null;
        _sandboxDirectory = Path.Combine(
            Path.GetTempPath(),
            "unigetui-github-tests-" + Guid.NewGuid().ToString("N")
        );
        _receiptsPath = Path.Combine(_sandboxDirectory, "receipts.json");
        GitHubReceipts.TestPathOverride = _receiptsPath;
    }

    public void Dispose()
    {
        GitHubReceipts.TestPathOverride = null;
        try
        {
            if (Directory.Exists(_sandboxDirectory))
                Directory.Delete(_sandboxDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup of the test sandbox.
        }
    }

    private static GitHubReceipt CreateReceipt(
        string packageId = "Owner.App",
        long releaseId = 101,
        long assetId = 202
    ) =>
        new()
        {
            PackageId = packageId,
            CanonicalFullName = "owner/app",
            ReleaseId = releaseId,
            Tag = "v1.2.3",
            NormalizedVersion = "1.2.3",
            AssetId = assetId,
            AssetName = "App-1.2.3-x64.msi",
            AssetSize = 123456,
            Sha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            InstallerKind = "msi",
            ArpKey = "{ARP-KEY}",
            ArpPerMachine = true,
            ProductCode = "{PRODUCT-CODE}",
            Scope = "machine",
            PublishedAt = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero),
            InstalledAt = new DateTimeOffset(2025, 2, 3, 4, 5, 6, TimeSpan.FromHours(2)),
            DisplayName = "App",
            DisplayVersion = "1.2.3",
        };

    [Fact]
    public void RecordThenLoadAndFindRoundTripAllFields()
    {
        GitHubReceipt receipt = CreateReceipt();

        GitHubReceipts.Record(receipt);

        GitHubReceipt stored = Assert.Single(GitHubReceipts.Load());
        Assert.Equal(receipt.PackageId, stored.PackageId);
        Assert.Equal(receipt.CanonicalFullName, stored.CanonicalFullName);
        Assert.Equal(receipt.ReleaseId, stored.ReleaseId);
        Assert.Equal(receipt.Tag, stored.Tag);
        Assert.Equal(receipt.NormalizedVersion, stored.NormalizedVersion);
        Assert.Equal(receipt.AssetId, stored.AssetId);
        Assert.Equal(receipt.AssetName, stored.AssetName);
        Assert.Equal(receipt.AssetSize, stored.AssetSize);
        Assert.Equal(receipt.Sha256, stored.Sha256);
        Assert.Equal(receipt.InstallerKind, stored.InstallerKind);
        Assert.Equal(receipt.ArpKey, stored.ArpKey);
        Assert.Equal(receipt.ArpPerMachine, stored.ArpPerMachine);
        Assert.Equal(receipt.ProductCode, stored.ProductCode);
        Assert.Equal(receipt.Scope, stored.Scope);
        Assert.Equal(receipt.PublishedAt, stored.PublishedAt);
        Assert.Equal(receipt.InstalledAt, stored.InstalledAt);
        Assert.Equal(receipt.DisplayName, stored.DisplayName);
        Assert.Equal(receipt.DisplayVersion, stored.DisplayVersion);

        GitHubReceipt? found = GitHubReceipts.Find("owner.app");
        Assert.NotNull(found);
        Assert.Equal(receipt.PackageId, found!.PackageId);
        Assert.Equal(receipt.AssetId, found.AssetId);
        Assert.Equal(receipt.InstalledAt, found.InstalledAt);
    }

    [Fact]
    public void RecordPersistsReceiptWithNullOptionalFields()
    {
        var receipt = new GitHubReceipt
        {
            PackageId = "owner.minimal",
            CanonicalFullName = "owner/minimal",
            ReleaseId = 7,
            Tag = "v0.1.0",
            NormalizedVersion = "0.1.0",
            AssetId = 8,
            AssetName = "Minimal-0.1.0.exe",
            AssetSize = 42,
            InstalledAt = new DateTimeOffset(2025, 5, 6, 7, 8, 9, TimeSpan.Zero),
        };

        GitHubReceipts.Record(receipt);

        GitHubReceipt? found = GitHubReceipts.Find("OWNER.MINIMAL");
        Assert.NotNull(found);
        Assert.Null(found!.Sha256);
        Assert.Null(found.InstallerKind);
        Assert.Null(found.ArpKey);
        Assert.False(found.ArpPerMachine);
        Assert.Null(found.ProductCode);
        Assert.Null(found.Scope);
        Assert.Null(found.PublishedAt);
        Assert.Null(found.DisplayName);
        Assert.Null(found.DisplayVersion);
    }

    [Fact]
    public void RecordReplacesSamePackageCaseInsensitivelyAndFindIsCaseInsensitive()
    {
        GitHubReceipts.Record(CreateReceipt("Owner.App", releaseId: 1, assetId: 10));
        GitHubReceipts.Record(CreateReceipt("other.Pkg", releaseId: 2, assetId: 20));
        GitHubReceipts.Record(CreateReceipt("OWNER.APP", releaseId: 3, assetId: 30));

        Assert.Equal(2, GitHubReceipts.Load().Count);
        GitHubReceipt? found = GitHubReceipts.Find("owner.app");
        Assert.NotNull(found);
        Assert.Equal(3, found!.ReleaseId);
        Assert.Equal(30, found.AssetId);
        Assert.Null(GitHubReceipts.Find("missing.pkg"));
    }

    [Fact]
    public void RemoveDeletesMatchingPackageCaseInsensitivelyAndIgnoresMissing()
    {
        GitHubReceipts.Record(CreateReceipt("Owner.App"));
        GitHubReceipts.Record(CreateReceipt("Other.Pkg"));

        GitHubReceipts.Remove("OWNER.app");

        GitHubReceipt remaining = Assert.Single(GitHubReceipts.Load());
        Assert.Equal("Other.Pkg", remaining.PackageId);
        Assert.Null(GitHubReceipts.Find("owner.app"));

        Exception? missingRemove = Record.Exception(() =>
            GitHubReceipts.Remove("not.there")
        );
        Assert.Null(missingRemove);
        GitHubReceipt stillRemaining = Assert.Single(GitHubReceipts.Load());
        Assert.Equal("Other.Pkg", stillRemaining.PackageId);
    }

    [Fact]
    public void RemoveOnEmptyStoreDoesNotThrowOrCreateFile()
    {
        GitHubReceipts.Remove("not.there");

        Assert.False(File.Exists(_receiptsPath));
        Assert.Empty(GitHubReceipts.Load());
    }

    [Fact]
    public void FindAndRemoveIgnoreEmptyOrNullPackageIds()
    {
        GitHubReceipts.Record(CreateReceipt());

        Assert.Null(GitHubReceipts.Find(""));
        Assert.Null(GitHubReceipts.Find(null!));

        GitHubReceipts.Remove("");
        GitHubReceipts.Remove(null!);
        GitHubReceipts.Record(null!);

        Assert.Single(GitHubReceipts.Load());
        Assert.NotNull(GitHubReceipts.Find("Owner.App"));
    }

    [Fact]
    public void LoadReturnsEmptyWhenFileIsMissingEmptyOrCorrupt()
    {
        Assert.Empty(GitHubReceipts.Load());

        Directory.CreateDirectory(_sandboxDirectory);
        File.WriteAllBytes(_receiptsPath, []);
        Assert.Empty(GitHubReceipts.Load());

        File.WriteAllText(_receiptsPath, "{ this is not valid json");
        Assert.Empty(GitHubReceipts.Load());

        File.WriteAllText(_receiptsPath, "{\"packageId\":\"not-an-array\"}");
        Assert.Empty(GitHubReceipts.Load());
    }

    [Fact]
    public void SavedJsonUsesCamelCasePropertyNames()
    {
        GitHubReceipts.Record(CreateReceipt());

        string json = File.ReadAllText(_receiptsPath);

        Assert.Contains("\"packageId\"", json);
        Assert.Contains("\"canonicalFullName\"", json);
        Assert.Contains("\"releaseId\"", json);
        Assert.Contains("\"normalizedVersion\"", json);
        Assert.Contains("\"assetName\"", json);
        Assert.Contains("\"assetSize\"", json);
        Assert.Contains("\"installerKind\"", json);
        Assert.Contains("\"arpPerMachine\"", json);
        Assert.Contains("\"installedAt\"", json);
        Assert.Contains("\"displayVersion\"", json);
        Assert.DoesNotContain("\"PackageId\"", json);
        Assert.DoesNotContain("\"CanonicalFullName\"", json);
        Assert.DoesNotContain("\"AssetName\"", json);
        Assert.DoesNotContain("\"InstalledAt\"", json);
    }
}
#endif
