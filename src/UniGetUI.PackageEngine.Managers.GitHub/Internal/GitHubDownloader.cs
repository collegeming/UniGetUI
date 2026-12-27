using System.Net;
using System.Security.Cryptography;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;

namespace UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

internal sealed class GitHubDownloadException : Exception
{
    public GitHubDownloadException(string message) : base(message) { }

    public GitHubDownloadException(string message, Exception inner) : base(message, inner) { }
}

internal static class GitHubDownloader
{
    private const int MaxRedirects = 5;
    private const int BufferSize = 1024 * 1024;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(2);

    internal static Func<HttpMessageHandler>? TestHandlerFactory { get; set; }

    public static bool IsAllowedDownloadHost(Uri uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return false;
        if (!uri.IsDefaultPort)
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;
        string host = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
            return false;
        if (host is "github.com" or "api.github.com" or "objects.githubusercontent.com"
            or "release-assets.githubusercontent.com" or "github-releases.githubusercontent.com")
            return true;
        return host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    public static async Task DownloadAsync(Uri url, string destinationPath, long expectedSize, string? expectedSha256, Action<string> log, Action<OperationProgress> progress, CancellationToken cancellationToken)
    {
        if (!IsAllowedDownloadHost(url))
            throw new GitHubDownloadException($"Refusing to download from {url?.Host}: only GitHub HTTPS URLs are allowed.");
        string expected = GitHubAssetSelector.NormalizeSha256(expectedSha256)
            ?? throw new InvalidDataException("A valid SHA-256 digest is required to install this GitHub asset.");
        string? directory = Path.GetDirectoryName(destinationPath);
        string partPath = destinationPath + ".part";

        using var client = CreateClient();
        var (response, finalUri) = await SendFollowingRedirectsAsync(client, url, cancellationToken).ConfigureAwait(false);
        using (response)
        {
            try
            {
                long? contentLength = response.Content.Headers.ContentLength;
                if (expectedSize > 0 && contentLength is { } announced && announced != expectedSize)
                    throw new GitHubDownloadException($"GitHub announces {announced} bytes for this asset, but {expectedSize} bytes were expected.");
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                long totalBytes = expectedSize > 0 ? expectedSize : (contentLength ?? 0);
                ulong total = totalBytes > 0 ? (ulong)totalBytes : 0;
                progress(OperationProgress.ForStage(OperationProgressStage.Downloading));

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long copied = 0;
                byte[] buffer = new byte[BufferSize];
                await using (Stream input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    while (true)
                    {
                        int read;
                        using (var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                        {
                            stall.CancelAfter(StallTimeout);
                            try
                            {
                                read = await input.ReadAsync(buffer.AsMemory(), stall.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                            {
                                throw new GitHubDownloadException("The download stopped arriving from GitHub for more than two minutes.");
                            }
                        }
                        if (read == 0)
                            break;
                        if (totalBytes > 0 && read > totalBytes - copied)
                            throw new GitHubDownloadException($"The download exceeds the expected size of {totalBytes} bytes.");
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        copied += read;
                        progress(OperationProgress.FromDownload((ulong)copied, total));
                    }
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                if (expectedSize > 0 && copied != expectedSize)
                    throw new GitHubDownloadException($"GitHub announced {expectedSize} bytes but {copied} bytes arrived.");

                string actualSha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (!string.Equals(actualSha256, expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The downloaded file's SHA-256 is {actualSha256}, but GitHub announces {expected}.");

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(partPath, destinationPath, overwrite: true);
                log($"Downloaded {Path.GetFileName(destinationPath)} ({copied} bytes) from {finalUri.Host}.");
            }
            catch
            {
                TryDelete(partPath);
                throw;
            }
        }
    }

    public static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static HttpClient CreateClient()
    {
        if (TestHandlerFactory is { } factory)
            return new HttpClient(factory(), disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        HttpClientHandler handler = CoreTools.GenericHttpClientParameters;
        handler.AllowAutoRedirect = false;
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static async Task<(HttpResponseMessage Response, Uri FinalUri)> SendFollowingRedirectsAsync(HttpClient client, Uri url, CancellationToken cancellationToken)
    {
        Uri current = url;
        for (int redirects = 0; ; redirects++)
        {
            if (!IsAllowedDownloadHost(current))
                throw new GitHubDownloadException($"Refusing to download from {current.Host}: only GitHub HTTPS URLs are allowed.");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("UniGetUI");
            HttpResponseMessage response;
            try
            {
                using var headersTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headersTimeout.CancelAfter(StallTimeout);
                response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersTimeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GitHubDownloadException($"Timed out waiting for response headers from {current.Host}.");
            }
            catch (HttpRequestException ex)
            {
                throw new GitHubDownloadException($"Could not reach GitHub at {current.Host}: {ex.Message}", ex);
            }
            int status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                Uri? location = response.Headers.Location;
                response.Dispose();
                if (location is null)
                    throw new GitHubDownloadException($"GitHub answered HTTP {status} from {current.Host} without a redirect location.");
                if (redirects >= MaxRedirects)
                    throw new GitHubDownloadException($"GitHub redirected more than {MaxRedirects} times while downloading from {url.Host}.");
                Uri next;
                if (location.IsAbsoluteUri)
                {
                    next = location;
                }
                else if (!Uri.TryCreate(current, location, out Uri? relative))
                {
                    throw new GitHubDownloadException($"GitHub answered HTTP {status} with an invalid redirect location.");
                }
                else
                {
                    next = relative;
                }
                if (!IsAllowedDownloadHost(next))
                    throw new GitHubDownloadException($"Refusing to follow a GitHub redirect to {next.Host}: only GitHub HTTPS URLs are allowed.");
                current = next;
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                HttpStatusCode code = response.StatusCode;
                response.Dispose();
                throw new GitHubDownloadException($"GitHub returned HTTP {(int)code} ({code}) from {current.Host}.");
            }
            return (response, current);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup of the partial download.
        }
    }
}
