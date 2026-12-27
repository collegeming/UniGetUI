#if WINDOWS
using System.Globalization;
using System.Net;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

namespace UniGetUI.PackageEngine.Tests;

[Collection("GitHubManagerTests")]
public sealed class GitHubApiClientTests : IDisposable
{
    public GitHubApiClientTests()
    {
        GitHubApiClient.TestHandlerFactory = null;
        GitHubApiClient.TestCacheTtlOverride = TimeSpan.FromMinutes(15);
        GitHubApiClient.ClearCache();
    }

    public void Dispose()
    {
        GitHubApiClient.TestHandlerFactory = null;
        GitHubApiClient.TestCacheTtlOverride = null;
        GitHubApiClient.ClearCache();
    }

    private static GitHubApiClient CreateClient(
        GitHubFakeHttpHandler handler,
        string? token = null,
        string? userAgent = null
    )
    {
        GitHubApiClient.TestHandlerFactory = () => handler;
        return new GitHubApiClient(token, userAgent);
    }

    [Fact]
    public async Task RequestsIncludeGitHubHeadersAndBearerTokenForApiHost()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.Repository("owner/repo"));
        handler.EnqueueText("checksum-text");
        using var client = CreateClient(handler, "  ghp_secret  ", "UniGetUI-Tests/1.0");

        GitHubRepository repository = await client.GetRepositoryAsync("owner/repo");
        Assert.Equal("owner/repo", repository.FullName);

        CapturedGitHubRequest apiRequest = handler.Requests[0];
        Assert.Equal(HttpMethod.Get, apiRequest.Method);
        Assert.Equal("https://api.github.com/repos/owner/repo", apiRequest.Uri.AbsoluteUri);
        Assert.Equal("application/vnd.github+json", apiRequest.Header("Accept"));
        Assert.Equal("2022-11-28", apiRequest.Header("X-GitHub-Api-Version"));
        Assert.Equal("UniGetUI-Tests/1.0", apiRequest.Header("User-Agent"));
        Assert.Equal("Bearer ghp_secret", apiRequest.Header("Authorization"));

        string text = await client.DownloadTextAsync(
            new Uri("https://raw.githubusercontent.com/owner/repo/main/SHA256SUMS.txt")
        );
        Assert.Equal("checksum-text", text);
        CapturedGitHubRequest downloadRequest = handler.Requests[1];
        Assert.Equal("raw.githubusercontent.com", downloadRequest.Uri.Host);
        Assert.Null(downloadRequest.Header("Authorization"));
    }

    [Fact]
    public async Task GetRepositoryAsyncParsesFieldsAndNormalizesFullName()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.Repository(
                "owner/repo",
                description: "A repository",
                stars: 42,
                htmlUrl: "https://github.com/owner/repo",
                owner: "owner",
                defaultBranch: "trunk"
            )
        );
        using var client = CreateClient(handler);

        GitHubRepository repository = await client.GetRepositoryAsync(" /owner/repo/ ");

        Assert.Equal("owner/repo", repository.FullName);
        Assert.Equal("repo", repository.Name);
        Assert.Equal("A repository", repository.Description);
        Assert.Equal("https://github.com/owner/repo", repository.HtmlUrl);
        Assert.Equal(42, repository.StargazersCount);
        Assert.Equal("owner", repository.Owner?.Login);
        Assert.Equal("trunk", repository.DefaultBranch);
        CapturedGitHubRequest request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.github.com/repos/owner/repo", request.Uri.AbsoluteUri);
        Assert.Null(request.Header("Authorization"));

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetRepositoryAsync("  "));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetRepositoryAsync("/"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task SearchRepositoriesAsyncParsesItemsAndClampsPerPage()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.SearchResponse(
                GitHubTestJson.Repository("owner/alpha", description: "Alpha", stars: 10),
                GitHubTestJson.Repository("owner/beta", stars: 3)
            )
        );
        using var client = CreateClient(handler);

        IReadOnlyList<GitHubRepository> items = await client.SearchRepositoriesAsync(
            "unigetui manager",
            perPage: 500
        );

        Assert.Equal(2, items.Count);
        Assert.Equal("owner/alpha", items[0].FullName);
        Assert.Equal("Alpha", items[0].Description);
        Assert.Equal(10, items[0].StargazersCount);
        Assert.Equal("owner/beta", items[1].FullName);
        CapturedGitHubRequest request = Assert.Single(handler.Requests);
        Assert.Equal(
            "https://api.github.com/search/repositories?q=unigetui%20manager&per_page=100",
            request.Uri.AbsoluteUri
        );
    }

    [Fact]
    public async Task GetReleasesAsyncParsesReleaseAndAssetFields()
    {
        const string digest =
            "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.ReleasesJson(
                GitHubTestJson.Release(
                    "v1.2.0",
                    publishedAt: "2024-05-01T12:34:56Z",
                    name: "Release 1.2.0",
                    assets:
                    [
                        GitHubTestJson.Asset(
                            "App-1.2.0-x64.msi",
                            id: 7,
                            size: 12345,
                            url: "https://github.com/owner/repo/releases/download/v1.2.0/App-1.2.0-x64.msi",
                            digest: digest
                        ),
                    ]
                )
            )
        );
        using var client = CreateClient(handler);

        IReadOnlyList<GitHubRelease> releases = await client.GetReleasesAsync(
            "owner/repo",
            perPage: 5
        );

        GitHubRelease release = Assert.Single(releases);
        Assert.Equal("v1.2.0", release.TagName);
        Assert.Equal("Release 1.2.0", release.Name);
        Assert.False(release.Draft);
        Assert.False(release.Prerelease);
        Assert.NotNull(release.PublishedAt);
        Assert.Equal(
            new DateTimeOffset(2024, 5, 1, 12, 34, 56, TimeSpan.Zero),
            release.PublishedAt.Value
        );
        GitHubReleaseAsset asset = Assert.Single(release.Assets);
        Assert.Equal(7, asset.Id);
        Assert.Equal("App-1.2.0-x64.msi", asset.Name);
        Assert.Equal(12345, asset.Size);
        Assert.Equal(
            "https://github.com/owner/repo/releases/download/v1.2.0/App-1.2.0-x64.msi",
            asset.BrowserDownloadUrl
        );
        Assert.Equal(digest, asset.Digest);
        Assert.Equal(
            "https://api.github.com/repos/owner/repo/releases?per_page=5",
            Assert.Single(handler.Requests).Uri.AbsoluteUri
        );
    }

    [Fact]
    public async Task GetLatestReleaseAsyncExcludesDraftsAndPrereleasesAndUsesCache()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.ReleasesJson(
                GitHubTestJson.Release(
                    "v9.0.0",
                    draft: true,
                    publishedAt: "2024-09-01T00:00:00Z"
                ),
                GitHubTestJson.Release(
                    "v8.0.0",
                    prerelease: true,
                    publishedAt: "2024-08-01T00:00:00Z"
                ),
                GitHubTestJson.Release("v1.2.0", publishedAt: "2024-01-01T00:00:00Z"),
                GitHubTestJson.Release("v1.10.0", publishedAt: "2024-02-01T00:00:00Z"),
                GitHubTestJson.Release("v1.9.0", publishedAt: "2024-03-01T00:00:00Z")
            )
        );
        using var client = CreateClient(handler);

        GitHubRelease? stable = await client.GetLatestReleaseAsync(
            "owner/repo",
            includePrereleases: false
        );
        Assert.Equal("v1.10.0", stable?.TagName);

        GitHubRelease? latest = await client.GetLatestReleaseAsync(
            "owner/repo",
            includePrereleases: true
        );
        Assert.Equal("v8.0.0", latest?.TagName);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetLatestReleaseAsyncFallsBackToPublishedAtForUnparseableTags()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.ReleasesJson(
                GitHubTestJson.Release(
                    "nightly",
                    publishedAt: "2024-01-01T00:00:00Z",
                    name: "old"
                ),
                GitHubTestJson.Release(
                    "nightly",
                    publishedAt: "2024-03-01T00:00:00Z",
                    name: "new"
                )
            )
        );
        using var client = CreateClient(handler);

        GitHubRelease? latest = await client.GetLatestReleaseAsync(
            "owner/repo",
            includePrereleases: false
        );
        Assert.Equal("new", latest?.Name);
    }

    [Fact]
    public async Task CachingAvoidsDuplicateRequestsAndClearCacheForcesRefresh()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.Repository("owner/repo", description: "first"));
        handler.EnqueueJson(GitHubTestJson.Repository("owner/repo", description: "second"));
        handler.EnqueueJson(GitHubTestJson.Repository("owner/repo", description: "third"));
        using var client = CreateClient(handler, "ghp_first");

        GitHubRepository first = await client.GetRepositoryAsync("owner/repo");
        GitHubRepository cached = await client.GetRepositoryAsync("owner/repo");
        Assert.Equal("first", first.Description);
        Assert.Same(first, cached);
        Assert.Single(handler.Requests);

        GitHubApiClient.ClearCache();
        GitHubRepository afterClear = await client.GetRepositoryAsync("owner/repo");
        Assert.Equal("second", afterClear.Description);
        Assert.Equal(2, handler.Requests.Count);

        client.SetToken("  ghp_second  ");
        Assert.Equal("ghp_second", client.Token);
        GitHubRepository afterTokenChange = await client.GetRepositoryAsync("owner/repo");
        Assert.Equal("third", afterTokenChange.Description);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("Bearer ghp_first", handler.Requests[0].Header("Authorization"));
        Assert.Equal("Bearer ghp_second", handler.Requests[2].Header("Authorization"));
    }

    [Fact]
    public async Task ExpiredCacheEntryRevalidatesWithETagAnd304ReturnsCachedValue()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.Repository("owner/repo", description: "cached"),
            HttpStatusCode.OK,
            ("ETag", "\"etag-1\"")
        );
        handler.EnqueueEmpty(HttpStatusCode.NotModified);
        using var client = CreateClient(handler);
        GitHubApiClient.TestCacheTtlOverride = TimeSpan.Zero;

        GitHubRepository first = await client.GetRepositoryAsync("owner/repo");
        GitHubRepository revalidated = await client.GetRepositoryAsync("owner/repo");

        Assert.Same(first, revalidated);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Null(handler.Requests[0].Header("If-None-Match"));
        Assert.Equal("\"etag-1\"", handler.Requests[1].Header("If-None-Match"));
    }

    [Fact]
    public async Task UnauthorizedResponseThrowsAuthFailure()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.Error("Bad credentials"), HttpStatusCode.Unauthorized);
        using var client = CreateClient(handler, "ghp_bad");

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.GetUserAsync()
        );

        Assert.True(error.IsAuthFailure);
        Assert.False(error.IsRateLimited);
        Assert.Equal(401, error.StatusCode);
        Assert.Null(error.ResetAt);
        Assert.Contains("authentication failed", error.Message);
    }

    [Fact]
    public async Task ForbiddenWithZeroRemainingReportsRateLimitAndAnonymousHint()
    {
        const long resetUnixSeconds = 1_900_000_000;
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.Error("API rate limit exceeded"),
            HttpStatusCode.Forbidden,
            ("X-RateLimit-Remaining", "0"),
            ("X-RateLimit-Reset", resetUnixSeconds.ToString(CultureInfo.InvariantCulture))
        );
        using var client = CreateClient(handler);

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.GetRepositoryAsync("owner/repo")
        );

        Assert.True(error.IsRateLimited);
        Assert.False(error.IsAuthFailure);
        Assert.Equal(403, error.StatusCode);
        Assert.NotNull(error.ResetAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(resetUnixSeconds), error.ResetAt.Value);
        Assert.Contains("5,000", error.Message);
        Assert.Contains("resets at", error.Message);
        using var next = CreateClient(handler);
        GitHubApiException paused = await Assert.ThrowsAsync<GitHubApiException>(() =>
            next.GetReleasesAsync("owner/other")
        );
        Assert.Equal(error.ResetAt, paused.ResetAt);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ForbiddenWithTokenUsesAuthenticatedRateLimitMessage()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.Error("API rate limit exceeded"),
            HttpStatusCode.Forbidden,
            ("X-RateLimit-Remaining", "0")
        );
        using var client = CreateClient(handler, "ghp_token");

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.GetUserAsync()
        );

        Assert.True(error.IsRateLimited);
        Assert.Contains("authenticated GitHub token", error.Message);
        Assert.DoesNotContain("5,000", error.Message);
        Assert.Null(error.ResetAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RetryAfterHeaderIsReportedAsRateLimitReset(HttpStatusCode status)
    {
        var handler = new GitHubFakeHttpHandler();
        DateTimeOffset before = DateTimeOffset.UtcNow;
        handler.EnqueueJson(GitHubTestJson.Error("rate limited"), status, ("Retry-After", "120"));
        using var client = CreateClient(handler);

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.GetUserAsync()
        );
        DateTimeOffset after = DateTimeOffset.UtcNow;

        Assert.True(error.IsRateLimited);
        Assert.Equal((int)status, error.StatusCode);
        Assert.NotNull(error.ResetAt);
        Assert.InRange(error.ResetAt.Value, before.AddSeconds(120), after.AddSeconds(120));
        GitHubApiException paused = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.SearchRepositoriesAsync("another")
        );
        Assert.True(paused.IsRateLimited);
        Assert.Equal(error.ResetAt, paused.ResetAt);
        Assert.Single(handler.Requests);

        client.SetToken("ghp_other");
        handler.EnqueueJson(GitHubTestJson.User("other"));
        Assert.Equal("other", (await client.GetUserAsync()).Login);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task HttpTimeoutIsNotCallerCancellation()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.Enqueue(_ => throw new TaskCanceledException("Request timeout"));
        using var client = CreateClient(handler);
        await Assert.ThrowsAsync<TimeoutException>(() => client.GetReleasesAsync("owner/repo"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetReleasesAsync("owner/repo", ct: cancellation.Token)
        );
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ForbiddenWithRemainingQuotaUsesErrorMessage()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.Error("Resource not accessible by integration"),
            HttpStatusCode.Forbidden,
            ("X-RateLimit-Remaining", "4999")
        );
        using var client = CreateClient(handler);

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.GetUserAsync()
        );

        Assert.False(error.IsRateLimited);
        Assert.False(error.IsAuthFailure);
        Assert.Equal("Resource not accessible by integration", error.Message);
        Assert.Null(error.ResetAt);
    }

    [Fact]
    public async Task NotFoundUsesErrorMessageFromJsonBody()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.Error("Not Found"), HttpStatusCode.NotFound);
        using var client = CreateClient(handler);

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.GetRepositoryAsync("owner/missing")
        );

        Assert.Equal(404, error.StatusCode);
        Assert.Equal("Not Found", error.Message);
        Assert.False(error.IsAuthFailure);
        Assert.False(error.IsRateLimited);
    }

    [Fact]
    public async Task InvalidErrorBodyFallsBackToStatusCodeMessage()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueText("<html>gateway error</html>", HttpStatusCode.BadGateway);
        using var client = CreateClient(handler);

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.GetUserAsync()
        );

        Assert.Equal(502, error.StatusCode);
        Assert.Contains("502", error.Message);
    }

    [Fact]
    public async Task MalformedSuccessBodyThrowsParseFailure()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueText("not-json", HttpStatusCode.OK);
        using var client = CreateClient(handler);

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.GetUserAsync()
        );

        Assert.Equal(200, error.StatusCode);
        Assert.Contains("could not be parsed", error.Message);
        Assert.False(error.IsAuthFailure);
        Assert.False(error.IsRateLimited);
    }

    [Theory]
    [InlineData("https://raw.githubusercontent.com/owner/repo/main/SHA256SUMS.txt")]
    [InlineData("https://github.com/owner/repo/releases/download/v1.0.0/SHA256SUMS.txt")]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/123/456")]
    [InlineData("https://release-assets.githubusercontent.com/asset")]
    public async Task DownloadTextAllowsTrustedHostsWithoutAuthorizationHeader(string url)
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueText("payload");
        using var client = CreateClient(handler, "ghp_secret");

        string text = await client.DownloadTextAsync(new Uri(url));

        Assert.Equal("payload", text);
        CapturedGitHubRequest request = Assert.Single(handler.Requests);
        Assert.Equal(url, request.Uri.AbsoluteUri);
        Assert.Null(request.Header("Authorization"));
    }

    [Theory]
    [InlineData("http://github.com/owner/repo/releases/download/v1.0.0/file.exe")]
    [InlineData("https://evil.example/file.exe")]
    [InlineData("https://github.com.evil.example/file.exe")]
    [InlineData("https://api.github.com.evil.example/file.exe")]
    [InlineData("https://user:password@github.com/file.exe")]
    [InlineData("https://notgithubusercontent.com/file.exe")]
    public async Task DownloadTextRejectsUntrustedHostsBeforeAnyRequest(string url)
    {
        var handler = new GitHubFakeHttpHandler();
        using var client = CreateClient(handler, "ghp_secret");

        await Assert.ThrowsAsync<ArgumentException>(() => client.DownloadTextAsync(new Uri(url)));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DownloadTextStripsBomAndEnforcesMaximumSize()
    {
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueText("\uFEFFabc");
        handler.EnqueueText("12345");
        using var client = CreateClient(handler);
        Uri uri = new("https://raw.githubusercontent.com/owner/repo/main/file.txt");

        Assert.Equal("abc", await client.DownloadTextAsync(uri, maxBytes: 6));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadTextAsync(uri, maxBytes: 4)
        );
    }
}
#endif
