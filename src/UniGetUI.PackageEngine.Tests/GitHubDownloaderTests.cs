#if WINDOWS
using System.Net;
using System.Security.Cryptography;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

namespace UniGetUI.PackageEngine.Tests;

[Collection("GitHubManagerTests")]
public sealed class GitHubDownloaderTests : IDisposable
{
    private const string AllowedAssetUrl =
        "https://github.com/owner/repo/releases/download/v1.0.0/App-1.0.0-x64.exe";

    private readonly string _sandboxDirectory;
    private readonly string _destinationPath;

    public GitHubDownloaderTests()
    {
        GitHubDownloader.TestHandlerFactory = null;
        _sandboxDirectory = Path.Combine(
            Path.GetTempPath(),
            "unigetui-github-downloader-tests-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_sandboxDirectory);
        _destinationPath = Path.Combine(_sandboxDirectory, "nested", "App-1.0.0-x64.exe");
    }

    public void Dispose()
    {
        GitHubDownloader.TestHandlerFactory = null;
        TryDeleteDirectory(_sandboxDirectory);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();
        private readonly List<Uri> _requestedUris = [];

        public IReadOnlyList<Uri> RequestedUris => _requestedUris;

        public FakeHandler Enqueue(HttpResponseMessage response)
        {
            _responses.Enqueue(response);
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            Uri uri =
                request.RequestUri
                ?? throw new InvalidOperationException("The request has no URI.");
            _requestedUris.Add(uri);
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException($"Unexpected request to {uri}.");
            }

            return Task.FromResult(_responses.Dequeue());
        }
    }

    private static HttpResponseMessage BodyResponse(byte[] body, long? contentLength = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(body),
        };
        response.Content.Headers.ContentLength = contentLength ?? body.Length;
        return response;
    }

    private static HttpResponseMessage RedirectResponse(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found)
        {
            Content = new ByteArrayContent([]),
        };
        response.Headers.Location = new Uri(location);
        return response;
    }

    private static Task DownloadAsync(
        Uri url,
        string destinationPath,
        long expectedSize,
        string? expectedSha256,
        Action<string>? log = null,
        Action<OperationProgress>? progress = null
    ) =>
        GitHubDownloader.DownloadAsync(
            url,
            destinationPath,
            expectedSize,
            expectedSha256,
            log ?? (_ => { }),
            progress ?? (_ => { }),
            CancellationToken.None
        );

    private static string Sha256Of(byte[] payload) =>
        Convert.ToHexStringLower(SHA256.HashData(payload));

    private static byte[] Payload()
    {
        // Larger than one byte so a partial read still yields progress callbacks, but well
        // below the downloader's 1 MiB buffer so the read completes in a single chunk.
        var payload = new byte[4096];
        for (int index = 0; index < payload.Length; index++)
        {
            payload[index] = (byte)(index % 251);
        }

        return payload;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup of the test sandbox.
        }
    }

    [Theory]
    [InlineData("https://github.com/owner/repo/releases/download/v1.0.0/App-1.0.0-x64.msi")]
    [InlineData("https://github.com./owner/repo/releases/download/v1.0.0/App-1.0.0-x64.msi")]
    [InlineData("https://api.github.com/repos/owner/repo/releases/assets/1")]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-123/abc")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset-123/abc")]
    [InlineData("https://github-releases.githubusercontent.com/github-production-release-asset-123/abc")]
    [InlineData("https://raw.githubusercontent.com/owner/repo/main/SHA256SUMS.txt")]
    public void IsAllowedDownloadHostAllowsGitHubHttpsHosts(string url)
    {
        Assert.True(GitHubDownloader.IsAllowedDownloadHost(new Uri(url)));
    }

    [Theory]
    [InlineData("http://github.com/owner/repo/releases/download/v1.0.0/App-1.0.0-x64.exe")]
    [InlineData("http://objects.githubusercontent.com/github-production-release-asset-123/abc")]
    [InlineData("ftp://github.com/App-1.0.0-x64.exe")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("https://example.com/App-1.0.0-x64.exe")]
    [InlineData("https://github.com.evil.example/App-1.0.0-x64.exe")]
    [InlineData("https://evilgithubusercontent.com/App-1.0.0-x64.exe")]
    [InlineData("https://user@github.com/App-1.0.0-x64.exe")]
    [InlineData("https://user:secret@github.com/App-1.0.0-x64.exe")]
    [InlineData("https://github.com@evil.example/App-1.0.0-x64.exe")]
    public void IsAllowedDownloadHostRejectsUnsafeUrls(string url)
    {
        Assert.False(GitHubDownloader.IsAllowedDownloadHost(new Uri(url)));
    }

    [Fact]
    public void IsAllowedDownloadHostRejectsRelativeAndNullUris()
    {
        Assert.False(
            GitHubDownloader.IsAllowedDownloadHost(
                new Uri("releases/App-1.0.0-x64.exe", UriKind.Relative)
            )
        );
        Assert.False(GitHubDownloader.IsAllowedDownloadHost(null!));
    }

    [Fact]
    public void ComputeSha256MatchesKnownDigest()
    {
        byte[] payload = Payload();
        string path = Path.Combine(_sandboxDirectory, "payload.bin");
        File.WriteAllBytes(path, payload);

        string hash = GitHubDownloader.ComputeSha256(path);

        Assert.Equal(Sha256Of(payload), hash);
        Assert.Equal(64, hash.Length);
        Assert.Equal(hash.ToLowerInvariant(), hash);
    }

    [Fact]
    public async Task DownloadAsyncVerifiesDigestWritesDestinationAndReportsProgress()
    {
        byte[] payload = Payload();
        string sha256 = Sha256Of(payload);
        var handler = new FakeHandler().Enqueue(BodyResponse(payload));
        GitHubDownloader.TestHandlerFactory = () => handler;
        int progressCalls = 0;
        OperationProgress? lastProgress = null;
        var logs = new List<string>();

        await DownloadAsync(
            new Uri(AllowedAssetUrl),
            _destinationPath,
            payload.Length,
            sha256,
            log: logs.Add,
            progress: progress =>
            {
                Interlocked.Increment(ref progressCalls);
                lastProgress = progress;
            }
        );

        Assert.Equal(payload, await File.ReadAllBytesAsync(_destinationPath));
        Assert.False(File.Exists(_destinationPath + ".part"));
        Assert.Equal(sha256, GitHubDownloader.ComputeSha256(_destinationPath));
        Assert.True(progressCalls >= 1);
        Assert.NotNull(lastProgress);
        OperationProgress observed = lastProgress!;
        Assert.Equal(OperationProgressStage.Downloading, observed.Stage);
        Assert.Equal((ulong)payload.Length, observed.BytesDownloaded);
        Assert.Equal((ulong)payload.Length, observed.BytesTotal);
        Assert.Equal(100.0, observed.Percentage);
        string log = Assert.Single(logs);
        Assert.Contains("App-1.0.0-x64.exe", log);
        Uri requested = Assert.Single(handler.RequestedUris);
        Assert.Equal("github.com", requested.Host);
    }

    [Fact]
    public async Task InvalidDigestIsRejectedBeforeAnyRequest()
    {
        var handler = new FakeHandler();
        GitHubDownloader.TestHandlerFactory = () => handler;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DownloadAsync(new Uri(AllowedAssetUrl), _destinationPath, 1024, "sha256:invalid"));
        Assert.Empty(handler.RequestedUris);
        Assert.False(File.Exists(_destinationPath));
    }

    [Fact]
    public async Task DownloadAsyncRejectsMismatchedSha256AndCleansUpFiles()
    {
        byte[] payload = Payload();
        string wrongSha256 = new('a', 64);
        Assert.NotEqual(Sha256Of(payload), wrongSha256);
        var handler = new FakeHandler().Enqueue(BodyResponse(payload));
        GitHubDownloader.TestHandlerFactory = () => handler;

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            DownloadAsync(
                new Uri(AllowedAssetUrl),
                _destinationPath,
                payload.Length,
                wrongSha256
            )
        );

        Assert.Contains("SHA-256", exception.Message);
        Assert.False(File.Exists(_destinationPath));
        Assert.False(File.Exists(_destinationPath + ".part"));
    }

    [Fact]
    public async Task DownloadAsyncRejectsMissingDigest()
    {
        byte[] payload = Payload();
        var handler = new FakeHandler().Enqueue(BodyResponse(payload));
        GitHubDownloader.TestHandlerFactory = () => handler;

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            DownloadAsync(
                new Uri(AllowedAssetUrl),
                _destinationPath,
                payload.Length,
                expectedSha256: null
            )
        );

        Assert.Contains("SHA-256", exception.Message);
        Assert.False(File.Exists(_destinationPath));
        Assert.False(File.Exists(_destinationPath + ".part"));
    }

    [Fact]
    public async Task DownloadAsyncRejectsSizeMismatchAnnouncedByResponseHeaders()
    {
        byte[] payload = Payload();
        string sha256 = Sha256Of(payload);
        var handler = new FakeHandler().Enqueue(BodyResponse(payload));
        GitHubDownloader.TestHandlerFactory = () => handler;

        await Assert.ThrowsAsync<GitHubDownloadException>(() =>
            DownloadAsync(
                new Uri(AllowedAssetUrl),
                _destinationPath,
                expectedSize: payload.Length + 1,
                sha256
            )
        );

        Assert.False(File.Exists(_destinationPath));
        Assert.False(File.Exists(_destinationPath + ".part"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task DownloadAsyncRejectsSizeMismatchBetweenBodyAndExpectedSize(int difference)
    {
        byte[] payload = Payload();
        string sha256 = Sha256Of(payload);
        // The response headers claim the expected size, but the body delivers a different length.
        var handler = new FakeHandler().Enqueue(
            BodyResponse(payload, contentLength: payload.Length + difference)
        );
        GitHubDownloader.TestHandlerFactory = () => handler;

        await Assert.ThrowsAsync<GitHubDownloadException>(() =>
            DownloadAsync(
                new Uri(AllowedAssetUrl),
                _destinationPath,
                expectedSize: payload.Length + difference,
                sha256
            )
        );

        Assert.False(File.Exists(_destinationPath));
        Assert.False(File.Exists(_destinationPath + ".part"));
    }

    [Fact]
    public async Task DownloadAsyncFollowsRedirectFromGitHubToAllowedReleaseHost()
    {
        byte[] payload = Payload();
        string sha256 = Sha256Of(payload);
        const string redirectTarget =
            "https://release-assets.githubusercontent.com/github-production-release-asset-123/abc?se=1";
        var handler = new FakeHandler()
            .Enqueue(RedirectResponse(redirectTarget))
            .Enqueue(BodyResponse(payload));
        GitHubDownloader.TestHandlerFactory = () => handler;

        await DownloadAsync(
            new Uri(AllowedAssetUrl),
            _destinationPath,
            payload.Length,
            sha256
        );

        Assert.Equal(2, handler.RequestedUris.Count);
        Assert.Equal("github.com", handler.RequestedUris[0].Host);
        Assert.Equal(
            "release-assets.githubusercontent.com",
            handler.RequestedUris[1].Host
        );
        Assert.Equal(new Uri(redirectTarget), handler.RequestedUris[1]);
        Assert.Equal(payload, await File.ReadAllBytesAsync(_destinationPath));
        Assert.False(File.Exists(_destinationPath + ".part"));
    }

    [Fact]
    public async Task DownloadAsyncRejectsRedirectToDisallowedHostWithoutContactingIt()
    {
        byte[] payload = Payload();
        var handler = new FakeHandler().Enqueue(
            RedirectResponse("https://example.com/malware.exe")
        );
        GitHubDownloader.TestHandlerFactory = () => handler;

        await Assert.ThrowsAsync<GitHubDownloadException>(() =>
            DownloadAsync(
                new Uri(AllowedAssetUrl),
                _destinationPath,
                payload.Length,
                Sha256Of(payload)
            )
        );

        Uri requested = Assert.Single(handler.RequestedUris);
        Assert.Equal("github.com", requested.Host);
        Assert.False(File.Exists(_destinationPath));
        Assert.False(File.Exists(_destinationPath + ".part"));
    }

    [Fact]
    public async Task DownloadAsyncRejectsDisallowedInitialUrlWithoutSendingRequest()
    {
        var handler = new FakeHandler();
        GitHubDownloader.TestHandlerFactory = () => handler;

        await Assert.ThrowsAsync<GitHubDownloadException>(() =>
            DownloadAsync(
                new Uri("http://github.com/owner/repo/releases/download/v1.0.0/App.exe"),
                _destinationPath,
                expectedSize: 4,
                expectedSha256: null
            )
        );

        Assert.Empty(handler.RequestedUris);
        Assert.False(File.Exists(_destinationPath));
        Assert.False(File.Exists(_destinationPath + ".part"));
    }
}
#endif
