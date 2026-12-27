using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

internal sealed class GitHubApiException : Exception
{
    public GitHubApiException(
        string message,
        int statusCode,
        bool isRateLimited = false,
        bool isAuthFailure = false,
        DateTimeOffset? resetAt = null
    )
        : base(message)
    {
        StatusCode = statusCode;
        IsRateLimited = isRateLimited;
        IsAuthFailure = isAuthFailure;
        ResetAt = resetAt;
    }

    public int StatusCode { get; }

    public bool IsRateLimited { get; }

    public bool IsAuthFailure { get; }

    public DateTimeOffset? ResetAt { get; }
}

internal sealed class GitHubApiClient : IDisposable
{
    public const string ApiBase = "https://api.github.com";

    private const int DefaultCacheMinutes = 15;
    private const int MinCacheMinutes = 1;
    private const int MaxCacheMinutes = 1440;
    private const int MaxPerPage = 100;
    private const int MaxDownloadBufferSize = 81920;

    private static readonly Uri ApiBaseUri = new(ApiBase + "/");
    private static readonly ConcurrentDictionary<string, DateTimeOffset> RateLimitedUntil = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<
        string,
        CacheEntry<GitHubRepository>
    > RepositoryCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<
        string,
        CacheEntry<GitHubRelease[]>
    > ReleaseCache = new(StringComparer.Ordinal);

    private readonly HttpClient _httpClient;
    private string? _token;

    internal static Func<HttpMessageHandler>? TestHandlerFactory { get; set; }

    internal static TimeSpan? TestCacheTtlOverride { get; set; }

    public GitHubApiClient(string? token = null, string? userAgent = null)
    {
        HttpMessageHandler handler = TestHandlerFactory is { } factory
            ? factory()
            : CoreTools.GenericHttpClientParameters;

        _httpClient = new HttpClient(handler)
        {
            BaseAddress = ApiBaseUri,
            Timeout = TimeSpan.FromSeconds(30),
        };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            string.IsNullOrWhiteSpace(userAgent) ? CoreData.UserAgentString : userAgent
        );
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept",
            "application/vnd.github+json"
        );
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-GitHub-Api-Version",
            "2022-11-28"
        );

        _token = NormalizeToken(token);
    }

    public string? Token
    {
        get => _token;
        set => SetToken(value);
    }

    public void SetToken(string? token)
    {
        string? normalized = NormalizeToken(token);
        if (string.Equals(_token, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _token = normalized;
    }

    internal static void ClearCache()
    {
        RepositoryCache.Clear();
        ReleaseCache.Clear();
        RateLimitedUntil.Clear();
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    public Task<GitHubRepository> GetRepositoryAsync(
        string fullName,
        CancellationToken ct = default
    )
    {
        return GetCachedJsonAsync(
            RepositoryCache,
            BuildRepositoryUri(fullName),
            GitHubJsonContext.Default.GitHubRepository,
            ct
        );
    }

    public async Task<IReadOnlyList<GitHubRepository>> SearchRepositoriesAsync(
        string query,
        int perPage = 20,
        CancellationToken ct = default
    )
    {
        int clampedPerPage = Math.Clamp(perPage, 1, MaxPerPage);
        Uri uri = new(
            ApiBaseUri,
            $"search/repositories?q={Uri.EscapeDataString(query ?? string.Empty)}&per_page={clampedPerPage}"
        );
        GitHubSearchResponse response = await GetJsonAsync(
                uri,
                GitHubJsonContext.Default.GitHubSearchResponse,
                ct
            )
            .ConfigureAwait(false);
        return response.Items;
    }

    public async Task<IReadOnlyList<GitHubRelease>> GetReleasesAsync(
        string fullName,
        int perPage = 20,
        CancellationToken ct = default,
        int page = 1
    )
    {
        GitHubRelease[] releases = await GetCachedJsonAsync(
                ReleaseCache,
                BuildReleasesUri(fullName, perPage, page),
                GitHubJsonContext.Default.GitHubReleaseArray,
                ct
            )
            .ConfigureAwait(false);
        return releases;
    }

    public async Task<GitHubRelease?> GetLatestReleaseAsync(
        string fullName,
        bool includePrereleases,
        CancellationToken ct = default
    )
    {
        const int pageSize = 20;
        const int maxPages = 10;

        for (int page = 1; page <= maxPages; page++)
        {
            IReadOnlyList<GitHubRelease> releases = await GetReleasesAsync(
                    fullName,
                    pageSize,
                    ct,
                    page
                )
                .ConfigureAwait(false);

            GitHubRelease? best = null;

            foreach (GitHubRelease release in releases)
            {
                if (release is null || release.Draft)
                {
                    continue;
                }

                if (!includePrereleases && release.Prerelease)
                {
                    continue;
                }

                if (best is null)
                {
                    best = release;
                    continue;
                }

                int? comparison = GitHubVersion.Compare(release.TagName, best.TagName);
                if (comparison is > 0)
                {
                    best = release;
                }
                else if ((comparison is null or 0) && IsLaterPublished(release, best))
                {
                    best = release;
                }
            }

            if (best is not null)
            {
                return best;
            }

            if (releases.Count < pageSize)
            {
                break;
            }
        }

        return null;
    }

    public Task<GitHubUser> GetUserAsync(CancellationToken ct = default)
    {
        Uri uri = new(ApiBaseUri, "user");
        return GetJsonAsync(uri, GitHubJsonContext.Default.GitHubUser, ct);
    }

    public Task<GitHubRateLimitResponse> GetRateLimitAsync(CancellationToken ct = default)
    {
        Uri uri = new(ApiBaseUri, "rate_limit");
        return GetJsonAsync(uri, GitHubJsonContext.Default.GitHubRateLimitResponse, ct);
    }

    public async Task<string> DownloadTextAsync(
        Uri uri,
        int maxBytes = 1_000_000,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        if (!IsAllowedDownloadUri(uri))
        {
            throw new ArgumentException(
                "Only HTTPS downloads from GitHub hosts are allowed.",
                nameof(uri)
            );
        }

        using HttpRequestMessage request = CreateRequest(HttpMethod.Get, uri);
        using HttpResponseMessage response = await SendAsync(request, ct, HttpCompletionOption.ResponseHeadersRead)
            .ConfigureAwait(false);

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
        long limit = (long)maxBytes + 1;
        byte[] buffer = new byte[(int)Math.Min(limit, MaxDownloadBufferSize)];
        using MemoryStream output = new();

        while (output.Length < limit)
        {
            int readSize = (int)Math.Min(buffer.Length, limit - output.Length);
            int read = await stream.ReadAsync(buffer.AsMemory(0, readSize), ct);
            if (read == 0)
            {
                break;
            }

            output.Write(buffer, 0, read);
        }

        if (output.Length > maxBytes)
        {
            throw new InvalidDataException(
                $"The downloaded text exceeds the maximum allowed size of {maxBytes} bytes."
            );
        }

        string text = Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        return text;
    }

    private async Task<T> GetJsonAsync<T>(
        Uri uri,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct
    )
        where T : class
    {
        using HttpRequestMessage request = CreateRequest(HttpMethod.Get, uri);
        using HttpResponseMessage response = await SendAsync(request, ct).ConfigureAwait(false);

        byte[] body = await response.Content.ReadAsByteArrayAsync(ct);
        return ParseJson(body, typeInfo, (int)response.StatusCode);
    }

    private async Task<T> GetCachedJsonAsync<T>(
        ConcurrentDictionary<string, CacheEntry<T>> cache,
        Uri uri,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct
    )
        where T : class
    {
        ct.ThrowIfCancellationRequested();
        using HttpRequestMessage request = CreateRequest(HttpMethod.Get, uri);
        string key = $"{uri.AbsoluteUri}|{AccountKey(request)}";
        TimeSpan ttl = GetCacheTtl();
        cache.TryGetValue(key, out CacheEntry<T>? cached);
        if (cached is not null && DateTimeOffset.UtcNow < cached.ExpiresAt)
        {
            return cached.Value;
        }

        string? etag = cached?.ETag;
        if (!string.IsNullOrEmpty(etag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        using HttpResponseMessage response = await SendAsync(request, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
        {
            cached.ExpiresAt = DateTimeOffset.UtcNow + ttl;
            return cached.Value;
        }

        byte[] body = await response.Content.ReadAsByteArrayAsync(ct);
        T value = ParseJson(body, typeInfo, (int)response.StatusCode);

        cache[key] = new CacheEntry<T>(
            value,
            response.Headers.ETag?.ToString(),
            DateTimeOffset.UtcNow + ttl
        );
        return value;
    }

    private static T ParseJson<T>(byte[] body, JsonTypeInfo<T> typeInfo, int statusCode)
        where T : class
    {
        try
        {
            return GitHubJson.Deserialize(body, typeInfo);
        }
        catch (JsonException)
        {
            throw new GitHubApiException(
                "GitHub returned a response that could not be parsed.",
                statusCode
            );
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead
    )
    {
        ct.ThrowIfCancellationRequested();
        string? account = IsApiHost(request.RequestUri!) ? AccountKey(request) : null;
        if (account is not null && RateLimitedUntil.TryGetValue(account, out var until))
        {
            if (until > DateTimeOffset.UtcNow)
                throw new GitHubApiException(
                    $"GitHub API rate limit exceeded. Retry after {until:u}.",
                    429, isRateLimited: true, resetAt: until
                );
            RateLimitedUntil.TryRemove(new KeyValuePair<string, DateTimeOffset>(account, until));
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, completion, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The GitHub request timed out.", ex);
        }

        if (response.IsSuccessStatusCode
            || (response.StatusCode == HttpStatusCode.NotModified && request.Headers.Contains("If-None-Match")))
        {
            if (account is not null && ParseIntHeader(response.Headers, "X-RateLimit-Remaining") == 0
                && ParseResetAt(response) is { } reset)
                PauseRequests(account, reset);
            return response;
        }

        using (response)
        {
            GitHubApiException error = await CreateApiExceptionAsync(response, ct).ConfigureAwait(false);
            if (account is not null && error.IsRateLimited)
                PauseRequests(account, error.ResetAt ?? DateTimeOffset.UtcNow.AddMinutes(1));
            throw error;
        }
    }

    private static void PauseRequests(string account, DateTimeOffset until) =>
        RateLimitedUntil.AddOrUpdate(account, until, (_, current) => current > until ? current : until);

    private async Task<GitHubApiException> CreateApiExceptionAsync(
        HttpResponseMessage response,
        CancellationToken ct
    )
    {
        int statusCode = (int)response.StatusCode;
        string? bodyMessage = null;
        try
        {
            byte[] body = await response.Content.ReadAsByteArrayAsync(ct);
            if (body.Length > 0)
            {
                GitHubErrorResponse error = GitHubJson.Deserialize(
                    body,
                    GitHubJsonContext.Default.GitHubErrorResponse
                );
                if (!string.IsNullOrWhiteSpace(error.Message))
                {
                    bodyMessage = error.Message;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            bodyMessage = null;
        }

        DateTimeOffset? retryAfterAt = ParseRetryAfter(response);
        bool isAuthFailure = statusCode == 401;
        int? remaining = ParseIntHeader(response.Headers, "X-RateLimit-Remaining");
        bool isRateLimited =
            statusCode == 429
            || (statusCode == 403 && (remaining == 0 || retryAfterAt is not null
                || bodyMessage?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) == true));
        DateTimeOffset? resetAt = isRateLimited ? ParseResetAt(response) : null;
        // A secondary limit can require a longer pause than the primary quota reset.
        if (isRateLimited && retryAfterAt is { } retry && (resetAt is null || retry > resetAt))
            resetAt = retry;

        string message;
        if (isAuthFailure)
        {
            message =
                "GitHub authentication failed. The configured token is invalid, expired, or lacks permission.";
        }
        else if (isRateLimited)
        {
            string limitMessage = string.IsNullOrEmpty(_token)
                ? "GitHub API rate limit exceeded. Sign in to GitHub to raise the limit to 5,000 requests per hour."
                : "GitHub API rate limit exceeded for the authenticated GitHub token.";
            message =
                resetAt is DateTimeOffset reset
                    ? $"{limitMessage} The limit resets at {reset:u}."
                    : limitMessage;
        }
        else if (!string.IsNullOrWhiteSpace(bodyMessage))
        {
            message = bodyMessage;
        }
        else
        {
            message =
                $"GitHub API request failed with status code {statusCode} ({response.ReasonPhrase}).";
        }

        return new GitHubApiException(
            message,
            statusCode,
            isRateLimited: isRateLimited,
            isAuthFailure: isAuthFailure,
            resetAt: resetAt
        );
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        HttpRequestMessage request = new(method, uri);
        if (!string.IsNullOrEmpty(_token) && IsApiHost(uri))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }

        return request;
    }

    private static string AccountKey(HttpRequestMessage request) =>
        request.Headers.Authorization?.Parameter is { } token
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)))
            : string.Empty;

    private static bool IsApiHost(Uri uri)
    {
        return uri.IsAbsoluteUri
            && uri.IsDefaultPort
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedDownloadUri(Uri uri)
    {
        if (
            !uri.IsAbsoluteUri
            || !uri.IsDefaultPort
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        )
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        string host = uri.Host;
        if (
            string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                host,
                "objects.githubusercontent.com",
                StringComparison.OrdinalIgnoreCase
            )
            || string.Equals(
                host,
                "release-assets.githubusercontent.com",
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            return true;
        }

        return host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeToken(string? token)
    {
        return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    private static string NormalizeFullName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            throw new ArgumentException(
                "A GitHub repository full name is required.",
                nameof(fullName)
            );
        }

        string normalized = fullName.Trim().Trim('/');
        if (normalized.Length == 0)
        {
            throw new ArgumentException(
                "A GitHub repository full name is required.",
                nameof(fullName)
            );
        }

        return normalized;
    }

    private static Uri BuildRepositoryUri(string fullName)
    {
        return new Uri(ApiBaseUri, $"repos/{NormalizeFullName(fullName)}");
    }

    private static Uri BuildReleasesUri(string fullName, int perPage, int page = 1)
    {
        int clampedPerPage = Math.Clamp(perPage, 1, MaxPerPage);
        int clampedPage = Math.Max(1, page);
        string query = clampedPage > 1
            ? $"per_page={clampedPerPage}&page={clampedPage}"
            : $"per_page={clampedPerPage}";
        return new Uri(
            ApiBaseUri,
            $"repos/{NormalizeFullName(fullName)}/releases?{query}"
        );
    }

    private static bool IsLaterPublished(GitHubRelease candidate, GitHubRelease current)
    {
        if (candidate.PublishedAt is null)
        {
            return false;
        }

        return current.PublishedAt is null || candidate.PublishedAt > current.PublishedAt;
    }

    private static TimeSpan GetCacheTtl()
    {
        if (TestCacheTtlOverride is TimeSpan overrideTtl)
        {
            return overrideTtl;
        }

        int minutes = DefaultCacheMinutes;
        try
        {
            string raw = Settings.GetValue(Settings.K.GitHubUpdateCacheMinutes).Trim();
            if (
                int.TryParse(
                    raw,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int parsed
                )
            )
            {
                minutes = Math.Clamp(parsed, MinCacheMinutes, MaxCacheMinutes);
            }
        }
        catch (Exception)
        {
            minutes = DefaultCacheMinutes;
        }

        return TimeSpan.FromMinutes(minutes);
    }

    private static int? ParseIntHeader(HttpResponseHeaders headers, string name)
    {
        if (!headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            return null;
        }

        foreach (string value in values)
        {
            if (
                int.TryParse(
                    value.Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int parsed
                )
            )
            {
                return parsed;
            }
        }

        return null;
    }

    private static long? ParseLongHeader(HttpResponseHeaders headers, string name)
    {
        if (!headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            return null;
        }

        foreach (string value in values)
        {
            if (
                long.TryParse(
                    value.Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long parsed
                )
            )
            {
                return parsed;
            }
        }

        return null;
    }

    private static DateTimeOffset? ParseResetAt(HttpResponseMessage response)
    {
        if (
            ParseLongHeader(response.Headers, "X-RateLimit-Reset") is long unixSeconds
            && unixSeconds > 0
        )
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
            }
            catch (ArgumentOutOfRangeException)
            {
                // Ignore an out-of-range timestamp and fall back to Retry-After.
            }
        }

        return null;
    }

    private static DateTimeOffset? ParseRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is TimeSpan delta && delta >= TimeSpan.Zero)
            {
                return DateTimeOffset.UtcNow.Add(delta);
            }

            if (retryAfter.Date is DateTimeOffset date)
            {
                return date;
            }
        }

        if (response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values))
        {
            foreach (string value in values)
            {
                string trimmed = value.Trim();
                if (
                    int.TryParse(
                        trimmed,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out int seconds
                    )
                    && seconds >= 0
                )
                {
                    return DateTimeOffset.UtcNow.AddSeconds(seconds);
                }

                if (
                    DateTimeOffset.TryParse(
                        trimmed,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal,
                        out DateTimeOffset parsed
                    )
                )
                {
                    return parsed;
                }
            }
        }

        return null;
    }

    private sealed class CacheEntry<T>
    {
        public CacheEntry(T value, string? etag, DateTimeOffset expiresAt)
        {
            Value = value;
            ETag = etag;
            ExpiresAt = expiresAt;
        }

        public T Value { get; }

        public string? ETag { get; }

        public DateTimeOffset ExpiresAt { get; set; }
    }
}
