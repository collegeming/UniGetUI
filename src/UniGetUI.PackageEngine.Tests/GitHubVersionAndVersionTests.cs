#if WINDOWS
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

namespace UniGetUI.PackageEngine.Tests;

[Collection("GitHubManagerTests")]
public sealed class GitHubVersionTests
{
    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("V2.0.0", "2.0.0")]
    [InlineData("  v1.0.0  ", "1.0.0")]
    [InlineData("v1", "1")]
    [InlineData("vNext", "vNext")]
    [InlineData("vv1.0.0", "vv1.0.0")]
    [InlineData("version-1.0.0", "version-1.0.0")]
    [InlineData("V", "V")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void NormalizeStripsVOnlyWhenFollowedByDigit(string? tag, string expected)
    {
        Assert.Equal(expected, GitHubVersion.Normalize(tag));
    }

    [Fact]
    public void CompareOrdersCoreVersionsNumerically()
    {
        Assert.True(GitHubVersion.Compare("v1.2.10", "v1.2.9") > 0);
        Assert.True(GitHubVersion.Compare("v1.2.9", "v1.2.10") < 0);
        Assert.Equal(0, GitHubVersion.Compare("1.2.3", "v1.2.3"));
        Assert.True(GitHubVersion.Compare("2.0.0", "1.99.99") > 0);
        Assert.True(GitHubVersion.Compare("1.0.0.1", "1.0.0") > 0);
        Assert.Equal(0, GitHubVersion.Compare("1.0", "1.0.0"));
        Assert.Equal(0, GitHubVersion.Compare("1.02.3", "1.2.3"));
        Assert.Equal(0, GitHubVersion.Compare("1.0.0+build.1", "1.0.0+build.2"));
    }

    [Fact]
    public void CompareOrdersPrereleasesBelowTheirRelease()
    {
        Assert.True(GitHubVersion.Compare("1.0.0", "1.0.0-beta.1") > 0);
        Assert.True(GitHubVersion.Compare("1.0.0-beta.1", "1.0.0") < 0);
        Assert.True(GitHubVersion.Compare("1.0.0-alpha", "1.0.0-beta") < 0);
        Assert.True(GitHubVersion.Compare("1.0.0-alpha", "1.0.0-alpha.1") < 0);
        Assert.True(GitHubVersion.Compare("1.0.0-alpha.1", "1.0.0-alpha.beta") < 0);
        Assert.True(GitHubVersion.Compare("1.0.0-alpha.2", "1.0.0-alpha.10") < 0);
        Assert.True(GitHubVersion.Compare("1.0.0-rc.1", "1.0.0-beta.11") > 0);
        Assert.Equal(0, GitHubVersion.Compare("1.0.0-alpha", "1.0.0-alpha"));
        Assert.Equal(0, GitHubVersion.Compare("1.0.0-alpha", "v1.0.0-alpha"));
    }

    [Theory]
    [InlineData("nightly", "1.0.0")]
    [InlineData("release-2024", "1.0.0")]
    [InlineData("1", "1.0.0")]
    [InlineData("1.0.0-", "1.0.0")]
    [InlineData("1.0.0-alpha..1", "1.0.0")]
    [InlineData("1.0.x", "1.0.0")]
    [InlineData(null, "1.0.0")]
    [InlineData("", "1.0.0")]
    [InlineData("1.0.0", null)]
    [InlineData("1.0.0", "nightly")]
    [InlineData("1.0.0", "1.0.0-")]
    public void CompareReturnsNullWhenEitherTagIsNotAVersion(string? left, string? right)
    {
        Assert.Null(GitHubVersion.Compare(left, right));
    }

    [Theory]
    [InlineData("1.0.0-beta.1", true)]
    [InlineData("v2.0.0-rc.1", true)]
    [InlineData("1.0.0-alpha+build.5", true)]
    [InlineData("1.0.0", false)]
    [InlineData("v1.2.3", false)]
    [InlineData("1.0.0+build.5", false)]
    [InlineData("nightly", false)]
    [InlineData(null, false)]
    public void IsPreReleaseDetectsPrereleaseIdentifiers(string? tag, bool expected)
    {
        Assert.Equal(expected, GitHubVersion.IsPreRelease(tag));
    }
}
#endif
