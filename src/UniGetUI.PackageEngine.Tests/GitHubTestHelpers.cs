#if WINDOWS
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

namespace UniGetUI.PackageEngine.Tests;

internal sealed record CapturedGitHubRequest(
    HttpMethod Method,
    Uri Uri,
    IReadOnlyDictionary<string, string> Headers,
    string? Body
)
{
    public string? Header(string name) =>
        Headers.TryGetValue(name, out string? value) ? value : null;
}

internal sealed class GitHubFakeHttpHandler : HttpMessageHandler
{
    private readonly Queue<Func<CapturedGitHubRequest, HttpResponseMessage>> _responders = new();
    private readonly List<CapturedGitHubRequest> _requests = [];

    public IReadOnlyList<CapturedGitHubRequest> Requests => _requests;

    public GitHubFakeHttpHandler Enqueue(
        Func<CapturedGitHubRequest, HttpResponseMessage> responder
    )
    {
        ArgumentNullException.ThrowIfNull(responder);
        _responders.Enqueue(responder);
        return this;
    }

    public GitHubFakeHttpHandler Enqueue(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        _responders.Enqueue(_ => response);
        return this;
    }

    public GitHubFakeHttpHandler EnqueueJson(
        string json,
        HttpStatusCode status = HttpStatusCode.OK,
        params (string Name, string Value)[] headers
    ) => Enqueue(GitHubTestResponses.Json(json, status, headers));

    public GitHubFakeHttpHandler EnqueueText(
        string text,
        HttpStatusCode status = HttpStatusCode.OK,
        params (string Name, string Value)[] headers
    ) => Enqueue(GitHubTestResponses.Text(text, status, headers));

    public GitHubFakeHttpHandler EnqueueEmpty(
        HttpStatusCode status = HttpStatusCode.OK,
        params (string Name, string Value)[] headers
    ) => Enqueue(GitHubTestResponses.Empty(status, headers));

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        CapturedGitHubRequest captured = await CaptureAsync(request, cancellationToken)
            .ConfigureAwait(false);
        _requests.Add(captured);
        if (_responders.Count == 0)
        {
            throw new InvalidOperationException(
                $"No fake GitHub response was queued for {captured.Method} {captured.Uri}."
            );
        }

        return _responders.Dequeue()(captured);
    }

    private static async Task<CapturedGitHubRequest> CaptureAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            headers[header.Key] = string.Join(", ", header.Value);
        }

        if (request.Content is not null)
        {
            foreach (
                KeyValuePair<string, IEnumerable<string>> header in request.Content.Headers
            )
            {
                headers[header.Key] = string.Join(", ", header.Value);
            }
        }

        string? body = null;
        if (request.Content is not null)
        {
            body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }

        Uri uri =
            request.RequestUri
            ?? throw new InvalidOperationException("The captured request has no URI.");
        return new CapturedGitHubRequest(request.Method, uri, headers, body);
    }
}

internal static class GitHubTestResponses
{
    public static HttpResponseMessage Json(
        string json,
        HttpStatusCode status = HttpStatusCode.OK,
        params (string Name, string Value)[] headers
    ) => Create(status, new StringContent(json, Encoding.UTF8, "application/json"), headers);

    public static HttpResponseMessage Text(
        string text,
        HttpStatusCode status = HttpStatusCode.OK,
        params (string Name, string Value)[] headers
    ) => Create(status, new StringContent(text, Encoding.UTF8, "text/plain"), headers);

    public static HttpResponseMessage Empty(
        HttpStatusCode status = HttpStatusCode.OK,
        params (string Name, string Value)[] headers
    ) => Create(status, new ByteArrayContent([]), headers);

    private static HttpResponseMessage Create(
        HttpStatusCode status,
        HttpContent content,
        params (string Name, string Value)[] headers
    )
    {
        var response = new HttpResponseMessage(status) { Content = content };
        foreach ((string name, string value) in headers)
        {
            if (string.Equals(name, "ETag", StringComparison.OrdinalIgnoreCase))
            {
                response.Headers.ETag = new EntityTagHeaderValue(value);
            }
            else
            {
                response.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return response;
    }
}

internal static class GitHubTestJson
{
    public static string Asset(
        string name,
        long id = 1,
        long size = 0,
        string? url = null,
        string? digest = null
    )
    {
        string digestJson = digest is null ? "null" : Quote(digest);
        string urlJson = Quote(
            url ?? $"https://github.com/owner/repo/releases/download/v1.0.0/{name}"
        );
        return $"{{\"id\":{id},\"name\":{Quote(name)},\"size\":{size},\"browser_download_url\":{urlJson},\"digest\":{digestJson}}}";
    }

    public static string Release(
        string tagName,
        bool draft = false,
        bool prerelease = false,
        string? publishedAt = null,
        string? name = null,
        IReadOnlyList<string>? assets = null
    )
    {
        string assetsJson =
            assets is null || assets.Count == 0 ? "[]" : "[" + string.Join(",", assets) + "]";
        return $"{{\"id\":1,\"tag_name\":{Quote(tagName)},\"name\":{(name is null ? "null" : Quote(name))},\"draft\":{(draft ? "true" : "false")},\"prerelease\":{(prerelease ? "true" : "false")},\"published_at\":{(publishedAt is null ? "null" : Quote(publishedAt))},\"html_url\":null,\"body\":null,\"assets\":{assetsJson}}}";
    }

    public static string ReleasesJson(params string[] releases) =>
        releases.Length == 0 ? "[]" : "[" + string.Join(",", releases) + "]";

    public static string Repository(
        string fullName,
        string? description = null,
        int stars = 0,
        string? htmlUrl = null,
        string? owner = null,
        string? defaultBranch = "main",
        long id = 1
    )
    {
        string[] parts = fullName.Split('/', 2);
        string ownerLogin = owner ?? (parts.Length == 2 ? parts[0] : fullName);
        string repoName = parts.Length == 2 ? parts[1] : fullName;
        string ownerJson = $"{{\"login\":{Quote(ownerLogin)}}}";
        return $"{{\"id\":{id},\"full_name\":{Quote(fullName)},\"name\":{Quote(repoName)},\"description\":{(description is null ? "null" : Quote(description))},\"html_url\":{(htmlUrl is null ? "null" : Quote(htmlUrl))},\"stargazers_count\":{stars},\"owner\":{ownerJson},\"default_branch\":{(defaultBranch is null ? "null" : Quote(defaultBranch))}}}";
    }

    public static string SearchResponse(params string[] items) =>
        $"{{\"total_count\":{items.Length},\"items\":[{string.Join(",", items)}]}}";

    public static string User(string login, string? name = null, string? avatarUrl = null) =>
        $"{{\"login\":{Quote(login)},\"name\":{(name is null ? "null" : Quote(name))},\"avatar_url\":{(avatarUrl is null ? "null" : Quote(avatarUrl))}}}";

    public static string Error(string message) => $"{{\"message\":{Quote(message)}}}";

    public static string DeviceCode(
        string deviceCode,
        string userCode,
        string verificationUri = "https://github.com/login/device",
        int expiresIn = 900,
        int interval = 5
    ) =>
        $"{{\"device_code\":{Quote(deviceCode)},\"user_code\":{Quote(userCode)},\"verification_uri\":{Quote(verificationUri)},\"expires_in\":{expiresIn},\"interval\":{interval}}}";

    public static string AccessToken(
        string token,
        string tokenType = "bearer",
        string scope = "read:user"
    ) =>
        $"{{\"access_token\":{Quote(token)},\"token_type\":{Quote(tokenType)},\"scope\":{Quote(scope)}}}";

    public static string DeviceError(string error, string? description = null) =>
        $"{{\"error\":{Quote(error)},\"error_description\":{(description is null ? "null" : Quote(description))}}}";

    public static string Quote(string value) => "\"" + JsonEncodedText.Encode(value).Value + "\"";
}

internal static class GitHubTestData
{
    public static GitHubReleaseAsset Asset(
        string name,
        long id = 1,
        long size = 0,
        string? url = null,
        string? digest = null
    ) =>
        new()
        {
            Id = id,
            Name = name,
            Size = size,
            BrowserDownloadUrl =
                url ?? $"https://github.com/owner/repo/releases/download/v1.0.0/{name}",
            Digest = digest,
        };

    public static GitHubRelease Release(
        string tagName,
        bool draft = false,
        bool prerelease = false,
        DateTimeOffset? publishedAt = null,
        string? name = null,
        IReadOnlyList<GitHubReleaseAsset>? assets = null
    ) =>
        new()
        {
            TagName = tagName,
            Name = name ?? tagName,
            Draft = draft,
            Prerelease = prerelease,
            PublishedAt = publishedAt,
            Assets = assets is null ? Array.Empty<GitHubReleaseAsset>() : assets.ToArray(),
        };
}
#endif
