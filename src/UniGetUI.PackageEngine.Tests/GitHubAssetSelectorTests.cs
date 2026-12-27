#if WINDOWS
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

namespace UniGetUI.PackageEngine.Tests;

[Collection("GitHubManagerTests")]
public sealed class GitHubAssetSelectorTests
{
    [Fact]
    public void SelectReleaseSkipsDraftsAndPrereleasesByDefault()
    {
        GitHubRelease[] releases =
        [
            GitHubTestData.Release("v3.0.0", draft: true),
            GitHubTestData.Release("v2.0.0", prerelease: true),
            GitHubTestData.Release("v1.2.0"),
            GitHubTestData.Release("v1.1.0"),
        ];

        Assert.Equal(
            "v1.2.0",
            GitHubAssetSelector.SelectRelease(releases, includePrereleases: false)?.TagName
        );
        Assert.Equal(
            "v2.0.0",
            GitHubAssetSelector.SelectRelease(releases, includePrereleases: true)?.TagName
        );
        Assert.Equal(
            "v2.0.0",
            GitHubAssetSelector
                .SelectRelease(
                    releases,
                    includePrereleases: false,
                    installedVersion: "v2.0.0-beta.1"
                )
                ?.TagName
        );
        Assert.Equal(
            "v1.2.0",
            GitHubAssetSelector
                .SelectRelease(releases, includePrereleases: false, installedVersion: "v1.0.0")
                ?.TagName
        );
    }

    [Fact]
    public void SelectReleaseUsesHighestVersionAndPublishedAtAsFallback()
    {
        GitHubRelease[] versioned =
        [
            GitHubTestData.Release(
                "v1.10.0",
                publishedAt: new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)
            ),
            GitHubTestData.Release(
                "v1.9.0",
                publishedAt: new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero)
            ),
        ];
        Assert.Equal(
            "v1.10.0",
            GitHubAssetSelector.SelectRelease(versioned, includePrereleases: false)?.TagName
        );

        GitHubRelease[] nonVersionTags =
        [
            GitHubTestData.Release(
                "nightly",
                publishedAt: new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)
            ),
            GitHubTestData.Release(
                "latest",
                publishedAt: new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero)
            ),
        ];
        Assert.Equal(
            "latest",
            GitHubAssetSelector.SelectRelease(nonVersionTags, includePrereleases: false)?.TagName
        );

        GitHubRelease[] equalTags =
        [
            GitHubTestData.Release(
                "nightly",
                publishedAt: new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
                name: "old"
            ),
            GitHubTestData.Release(
                "nightly",
                publishedAt: new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero),
                name: "new"
            ),
        ];
        Assert.Equal(
            "new",
            GitHubAssetSelector.SelectRelease(equalTags, includePrereleases: false)?.Name
        );
    }

    [Fact]
    public void SelectReleaseReturnsNullWhenNothingIsEligible()
    {
        Assert.Null(GitHubAssetSelector.SelectRelease([], includePrereleases: false));
        Assert.Null(
            GitHubAssetSelector.SelectRelease(
                [GitHubTestData.Release("v1.0.0", draft: true)],
                includePrereleases: false
            )
        );
        Assert.Null(
            GitHubAssetSelector.SelectRelease(
                [GitHubTestData.Release("v1.0.0", prerelease: true)],
                includePrereleases: false
            )
        );
        Assert.Null(GitHubAssetSelector.SelectRelease(null!, includePrereleases: false));
    }

    [Fact]
    public void SelectAssetPrefersMsiForMatchingArchitecture()
    {
        GitHubRelease release = GitHubTestData.Release(
            "v1.0.0",
            assets:
            [
                GitHubTestData.Asset("App-1.0.0-arm64.msi", id: 1),
                GitHubTestData.Asset("App-1.0.0-x64.exe", id: 2),
                GitHubTestData.Asset("App-1.0.0-amd64.exe", id: 5),
                GitHubTestData.Asset("App-1.0.0-x64.msi", id: 3),
                GitHubTestData.Asset("App-1.0.0-x86.msi", id: 4),
            ]
        );

        GitHubReleaseAsset selected = Assert.IsType<GitHubReleaseAsset>(
            GitHubAssetSelector.SelectAsset(release, "owner/App", "x64")
        );

        Assert.Equal(3, selected.Id);
        Assert.Equal("App-1.0.0-x64.msi", selected.Name);
    }

    [Fact]
    public void SelectAssetRequiresAnInstalledVariantOrPatternToResolveTiedProducts()
    {
        var desktop = GitHubTestData.Asset("App-Desktop-x64.msi");
        var cli = GitHubTestData.Asset("App-CLI-x64.msi", id: 2);
        var release = GitHubTestData.Release(
            "v2.0",
            assets: [desktop, cli, GitHubTestData.Asset("App-setup.exe", id: 3)]
        );

        Assert.Null(GitHubAssetSelector.SelectAsset(release, "App", "x64"));
        Assert.Same(cli, GitHubAssetSelector.SelectAsset(release, "App", "x64", "*-CLI-*"));
        Assert.Same(
            desktop,
            GitHubAssetSelector.SelectAsset(release, "App", "x64", installedAssetName: desktop.Name)
        );
        Assert.Null(GitHubAssetSelector.SelectAsset(release, "App", "x64", "*-CLI-*", desktop.Name));
    }

    [Theory]
    [InlineData("App2-Desktop-2.0-x64.exe", true)]
    [InlineData("APP2-Desktop-v2.0.0.1-x64.exe", true)]
    [InlineData("App2-CLI-2.0-x64.exe", false)]
    [InlineData("App3-Desktop-2.0-x64.exe", false)]
    [InlineData("App2-Desktop-2.0-x64.msi", false)]
    [InlineData("App2-Desktop-2.0-arm64.exe", false)]
    public void SelectAssetOnlyAllowsVersionChangesOnUpdate(string name, bool matches)
    {
        var candidate = GitHubTestData.Asset(name);
        var release = GitHubTestData.Release(
            "v2.0",
            assets: [GitHubTestData.Asset("App2-CLI-setup-x64.msi", id: 2), candidate]
        );

        Assert.Same(
            matches ? candidate : null,
            GitHubAssetSelector.SelectAsset(release, "App2", "x64", "*", "App2-Desktop-v1.2.3-x64.exe")
        );
    }

    [Fact]
    public void SelectAssetRejectsMultipleMatchesForInstalledVariant()
    {
        var release = GitHubTestData.Release(
            "v2.0",
            assets:
            [
                GitHubTestData.Asset("App-2.0-x64.msi"),
                GitHubTestData.Asset("App-v2.0.0-x64.msi", id: 2),
            ]
        );

        Assert.Null(GitHubAssetSelector.SelectAsset(release, "App", "x64", null, "App-1.0-x64.msi"));
    }

    [Theory]
    [InlineData("x64", "App-1.0.0-x64.msi", true)]
    [InlineData("amd64", "App-1.0.0-amd64.exe", true)]
    [InlineData("x86_64", "App-1.0.0-x86_64.exe", true)]
    [InlineData("x86-64", "App-1.0.0-x64.msi", true)]
    [InlineData("arm64", "App-1.0.0-arm64.msi", true)]
    [InlineData("aarch64", "App-1.0.0-aarch64.exe", true)]
    [InlineData("x86", "App-1.0.0-x86.exe", true)]
    [InlineData("win32", "App-1.0.0-win32.exe", true)]
    [InlineData("ia32", "App-1.0.0-ia32.exe", true)]
    [InlineData("i386", "App-1.0.0-i386.exe", true)]
    [InlineData("x64", "App-1.0.0-arm64.msi", false)]
    [InlineData("x64", "App-1.0.0-x86.msi", false)]
    [InlineData("arm64", "App-1.0.0-x64.msi", false)]
    [InlineData("x86", "App-1.0.0-x64.msi", false)]
    public void SelectAssetMatchesRequestedArchitecture(
        string architecture,
        string assetName,
        bool expected
    )
    {
        GitHubRelease release = GitHubTestData.Release(
            "v1.0.0",
            assets: [GitHubTestData.Asset(assetName)]
        );

        GitHubReleaseAsset? selected = GitHubAssetSelector.SelectAsset(
            release,
            "owner/App",
            architecture
        );

        Assert.Equal(expected, selected is not null);
    }

    [Fact]
    public void SelectAssetAcceptsGenericAssetsButPrefersExactArchitecture()
    {
        GitHubRelease genericOnly = GitHubTestData.Release(
            "v1.0.0",
            assets: [GitHubTestData.Asset("App-1.0.0-setup.exe", id: 1)]
        );
        GitHubReleaseAsset genericSelected = Assert.IsType<GitHubReleaseAsset>(
            GitHubAssetSelector.SelectAsset(genericOnly, "owner/App", "x64")
        );
        Assert.Equal(1, genericSelected.Id);

        GitHubRelease both = GitHubTestData.Release(
            "v1.0.0",
            assets:
            [
                GitHubTestData.Asset("App-1.0.0-setup.exe", id: 1),
                GitHubTestData.Asset("App-1.0.0-x64.exe", id: 2),
            ]
        );
        GitHubReleaseAsset exactSelected = Assert.IsType<GitHubReleaseAsset>(
            GitHubAssetSelector.SelectAsset(both, "owner/App", "x64")
        );
        Assert.Equal(2, exactSelected.Id);
    }

    [Fact]
    public void SelectAssetExcludesNonInstallerUnwantedAndConflictingAssets()
    {
        GitHubRelease release = GitHubTestData.Release(
            "v1.0.0",
            assets:
            [
                GitHubTestData.Asset("App-1.0.0-x64.zip", id: 1),
                GitHubTestData.Asset("App-1.0.0-x64.msix", id: 2),
                GitHubTestData.Asset("App-1.0.0-x64.msi.sha256", id: 3),
                GitHubTestData.Asset("App-1.0.0-x64-sbom.msi", id: 4),
                GitHubTestData.Asset("App-1.0.0-x64-debug.exe", id: 5),
                GitHubTestData.Asset("App-1.0.0-linux-x64.msi", id: 6),
                GitHubTestData.Asset("App-1.0.0-macos-x64.msi", id: 7),
                GitHubTestData.Asset("App-1.0.0-x64-checksum.exe", id: 8),
                GitHubTestData.Asset("App-1.0.0-arm64.msi", id: 9),
                GitHubTestData.Asset("App-1.0.0-x64.msi", id: 10),
            ]
        );
        GitHubReleaseAsset selected = Assert.IsType<GitHubReleaseAsset>(
            GitHubAssetSelector.SelectAsset(release, "owner/App", "x64")
        );
        Assert.Equal(10, selected.Id);

        GitHubRelease onlyUnsuitable = GitHubTestData.Release(
            "v1.0.0",
            assets:
            [
                GitHubTestData.Asset("App-1.0.0-x64.zip"),
                GitHubTestData.Asset("App-1.0.0-x64.msix"),
                GitHubTestData.Asset("App-1.0.0-x64-debug.exe"),
                GitHubTestData.Asset("App-1.0.0-linux-x64.msi"),
                GitHubTestData.Asset("App-1.0.0-arm64.msi"),
            ]
        );
        Assert.Null(GitHubAssetSelector.SelectAsset(onlyUnsuitable, "owner/App", "x64"));
    }

    [Theory]
    [InlineData("App-1.0.0-x64-setup.exe", "*-x64-*.exe", true)]
    [InlineData("App-1.0.0-x64-setup.exe", "APP-?.?.?-x64-*.EXE", true)]
    [InlineData("App-1.0.0-x64-setup.exe", "App-1.0.10-x64-*.exe", false)]
    [InlineData("App-1.0.0-x64.msi", "*.exe", false)]
    [InlineData("App-1.0.0-x64.msi", "*", true)]
    [InlineData("App-1.0.0-x64.msi", "App-*.msi", true)]
    [InlineData("App-1.0.0-x64.msi", "", false)]
    [InlineData("App-1.0.0-x64.msi", null, false)]
    public void MatchesPatternSupportsWildcards(string name, string? pattern, bool expected)
    {
        Assert.Equal(expected, GitHubAssetSelector.MatchesPattern(name, pattern!));
    }

    [Fact]
    public void SelectAssetFiltersByWildcardAssetPattern()
    {
        GitHubRelease release = GitHubTestData.Release(
            "v1.0.0",
            assets:
            [
                GitHubTestData.Asset("App-1.0.0-x64.msi", id: 1),
                GitHubTestData.Asset("App-1.0.0-x64-portable.exe", id: 2),
                GitHubTestData.Asset("App-1.0.0-x64-offline.exe", id: 3),
            ]
        );

        GitHubReleaseAsset portable = Assert.IsType<GitHubReleaseAsset>(
            GitHubAssetSelector.SelectAsset(release, "owner/App", "x64", "*-portable.exe")
        );
        Assert.Equal(2, portable.Id);

        GitHubReleaseAsset offline = Assert.IsType<GitHubReleaseAsset>(
            GitHubAssetSelector.SelectAsset(release, "owner/App", "x64", "*offline*")
        );
        Assert.Equal(3, offline.Id);

        Assert.Null(GitHubAssetSelector.SelectAsset(release, "owner/App", "x64", "*-arm64.exe"));
    }

    [Fact]
    public void SelectAssetPrefersAssetNamedAfterRepository()
    {
        GitHubRelease release = GitHubTestData.Release(
            "v1.0.0",
            assets:
            [
                GitHubTestData.Asset("Other-1.0.0-x64.exe", id: 1),
                GitHubTestData.Asset("App-1.0.0-x64.exe", id: 2),
            ]
        );

        GitHubReleaseAsset selected = Assert.IsType<GitHubReleaseAsset>(
            GitHubAssetSelector.SelectAsset(release, "owner/App", "x64")
        );
        Assert.Equal(2, selected.Id);
    }

    private const string Sha256Lower =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Sha256Upper =
        "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    [Fact]
    public void NormalizeSha256AcceptsPrefixedBareAndUppercaseDigests()
    {
        Assert.Equal(Sha256Lower, GitHubAssetSelector.NormalizeSha256("sha256:" + Sha256Lower));
        Assert.Equal(Sha256Lower, GitHubAssetSelector.NormalizeSha256("SHA256:" + Sha256Upper));
        Assert.Equal(Sha256Lower, GitHubAssetSelector.NormalizeSha256(Sha256Upper));
        Assert.Equal(
            Sha256Lower,
            GitHubAssetSelector.NormalizeSha256("  " + Sha256Lower + "  ")
        );
        Assert.Equal(
            Sha256Lower,
            GitHubAssetSelector.NormalizeSha256("sha256:  " + Sha256Upper)
        );
    }

    [Fact]
    public void NormalizeSha256RejectsInvalidDigests()
    {
        Assert.Null(GitHubAssetSelector.NormalizeSha256(null));
        Assert.Null(GitHubAssetSelector.NormalizeSha256(""));
        Assert.Null(GitHubAssetSelector.NormalizeSha256("   "));
        Assert.Null(GitHubAssetSelector.NormalizeSha256(Sha256Lower[..63]));
        Assert.Null(GitHubAssetSelector.NormalizeSha256(Sha256Lower + "a"));
        Assert.Null(GitHubAssetSelector.NormalizeSha256("g" + Sha256Lower[1..]));
        Assert.Null(GitHubAssetSelector.NormalizeSha256("md5:" + Sha256Lower));
        Assert.Null(GitHubAssetSelector.NormalizeSha256("sha256:" + Sha256Lower[..63]));
        Assert.Null(GitHubAssetSelector.NormalizeSha256("sha256:"));
    }
}

[Collection("GitHubManagerTests")]
public sealed class GitHubChecksumsTests
{
    private const string Sha256 =
        "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    private const string AssetName = "App-1.0.0-x64.exe";

    [Fact]
    public void ParseExpectedSha256SupportsCommonChecksumFormats()
    {
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256($"{Sha256}  {AssetName}", AssetName)
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256($"{Sha256} *{AssetName}", AssetName)
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256($"SHA256 ({AssetName}) = {Sha256}", AssetName)
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256($"{AssetName}: {Sha256}", AssetName)
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256($"{Sha256}  ./dist/{AssetName}", AssetName)
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256($"{Sha256}  /release/{AssetName}", AssetName)
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256($"{Sha256}  dist\\{AssetName}", AssetName)
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256(
                $"{Sha256.ToUpperInvariant()}  {AssetName}",
                AssetName
            )
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256($"{Sha256}  \"{AssetName}\"", AssetName)
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256(
                $"{Sha256}  {AssetName}".ToUpperInvariant(),
                AssetName
            )
        );
        Assert.Equal(
            Sha256,
            GitHubChecksums.ParseExpectedSha256(
                $"{Sha256}  {AssetName.ToLowerInvariant()}",
                AssetName
            )
        );
    }

    [Fact]
    public void ParseExpectedSha256HandlesMultilineFilesCommentsBomAndOtherFiles()
    {
        string checksumText =
            "\uFEFF# checksums\r\n"
            + $"{new string('1', 64)}  Other-1.0.0-x64.exe\r\n"
            + "; legacy comment\r\n"
            + "// another comment\r\n"
            + $"{Sha256}  ./dist/{AssetName}\r\n";

        Assert.Equal(Sha256, GitHubChecksums.ParseExpectedSha256(checksumText, AssetName));
        Assert.Equal(Sha256, GitHubChecksums.FindSha256Line(checksumText, AssetName));
        Assert.Null(GitHubChecksums.ParseExpectedSha256(checksumText, "Other-2.0.0-x64.exe"));
    }

    [Fact]
    public void ParseExpectedSha256RejectsInvalidOrMissingEntries()
    {
        Assert.Null(GitHubChecksums.ParseExpectedSha256(null!, AssetName));
        Assert.Null(GitHubChecksums.ParseExpectedSha256("", AssetName));
        Assert.Null(GitHubChecksums.ParseExpectedSha256($"{Sha256}  {AssetName}", ""));
        Assert.Null(GitHubChecksums.ParseExpectedSha256($"{Sha256}  {AssetName}", null!));
        Assert.Null(GitHubChecksums.ParseExpectedSha256($"{Sha256}  Other.exe", AssetName));
        Assert.Null(GitHubChecksums.ParseExpectedSha256($"{Sha256[..63]}  {AssetName}", AssetName));
        Assert.Null(GitHubChecksums.ParseExpectedSha256($"g{Sha256[1..]}  {AssetName}", AssetName));
        Assert.Null(
            GitHubChecksums.ParseExpectedSha256($"{AssetName}: {Sha256[..63]}", AssetName)
        );
        Assert.Null(
            GitHubChecksums.ParseExpectedSha256($"{AssetName}: not-a-hash", AssetName)
        );
        Assert.Null(GitHubChecksums.ParseExpectedSha256(Sha256, AssetName));
        Assert.Null(GitHubChecksums.ParseExpectedSha256($"sha256:{Sha256}", AssetName));
    }

    [Fact]
    public void FindChecksumAssetPrefersSha256AndTargetFilenameMention()
    {
        GitHubReleaseAsset target = GitHubTestData.Asset(AssetName, id: 1);
        GitHubRelease release = GitHubTestData.Release(
            "v1.0.0",
            assets:
            [
                target,
                GitHubTestData.Asset("checksums.txt", id: 2),
                GitHubTestData.Asset("SHA256SUMS.txt", id: 3),
                GitHubTestData.Asset("other-sha256.txt", id: 4),
                GitHubTestData.Asset($"{AssetName}.sha256", id: 5),
                GitHubTestData.Asset("App-1.0.0-sha256.txt", id: 6),
            ]
        );

        GitHubReleaseAsset selected = Assert.IsType<GitHubReleaseAsset>(
            GitHubChecksums.FindChecksumAsset(release, target)
        );

        Assert.Equal(5, selected.Id);
        Assert.Equal($"{AssetName}.sha256", selected.Name);
    }

    [Fact]
    public void FindChecksumAssetScoresStemAndFilenameMentions()
    {
        GitHubReleaseAsset target = GitHubTestData.Asset("App-1.0.exe", id: 1);
        GitHubRelease release = GitHubTestData.Release(
            "v1.0.0",
            assets:
            [
                target,
                GitHubTestData.Asset("other-sha256.txt", id: 2),
                GitHubTestData.Asset("App-1.0-sha256.txt", id: 3),
                GitHubTestData.Asset("App-1.0.exe.sha256", id: 4),
            ]
        );

        GitHubReleaseAsset selected = Assert.IsType<GitHubReleaseAsset>(
            GitHubChecksums.FindChecksumAsset(release, target)
        );
        Assert.Equal(4, selected.Id);
    }

    [Fact]
    public void FindChecksumAssetFallsBackToGenericChecksumFile()
    {
        GitHubReleaseAsset target = GitHubTestData.Asset(AssetName, id: 1);
        GitHubRelease release = GitHubTestData.Release(
            "v1.0.0",
            assets: [target, GitHubTestData.Asset("checksums.txt", id: 2)]
        );

        GitHubReleaseAsset selected = Assert.IsType<GitHubReleaseAsset>(
            GitHubChecksums.FindChecksumAsset(release, target)
        );
        Assert.Equal(2, selected.Id);
    }

    [Fact]
    public void FindChecksumAssetIgnoresInstallerAndUnrelatedAssets()
    {
        GitHubReleaseAsset target = GitHubTestData.Asset(AssetName, id: 1);
        GitHubRelease release = GitHubTestData.Release(
            "v1.0.0",
            assets:
            [
                target,
                GitHubTestData.Asset(AssetName, id: 2),
                GitHubTestData.Asset($"{AssetName}.sha256", id: 1),
                GitHubTestData.Asset("App-1.0.0-x64-sha256.exe", id: 3),
                GitHubTestData.Asset("digests.txt", id: 4),
                GitHubTestData.Asset("notes.md", id: 5),
            ]
        );

        Assert.Null(GitHubChecksums.FindChecksumAsset(release, target));
        Assert.Null(GitHubChecksums.FindChecksumAsset(null!, target));
        Assert.Null(GitHubChecksums.FindChecksumAsset(release, null!));
    }
}
#endif
