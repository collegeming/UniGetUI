using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

public enum GitHubAuthMode
{
    Anonymous,
    DeviceFlow,
    GhCli,
    Pat,
}

public sealed record GitHubCredential
{
    internal GitHubCredential(string token, GitHubAuthMode source, string? login)
    {
        Token = token;
        Source = source;
        Login = login;
    }

    internal string Token { get; init; }
    public GitHubAuthMode Source { get; init; }
    public string? Login { get; init; }
}

public sealed record GitHubDeviceCode(
    string DeviceCode,
    string UserCode,
    Uri VerificationUri,
    int ExpiresIn,
    int Interval
)
{
    internal long? Session { get; init; }
}

public enum GitHubDevicePollStatus
{
    Success,
    Pending,
    SlowDown,
    Denied,
    Expired,
    Error,
}

public sealed record GitHubDevicePollResult(
    GitHubDevicePollStatus Status,
    GitHubCredential? Credential = null,
    int? NewInterval = null,
    string? Error = null
);

internal static class GitHubTokenStore
{
    private const string ResourceName = "UniGetUI/GitHubReleasesToken";
    private const string NamespaceEnvironmentVariable = "UNIGETUI_GITHUB_RELEASES_TOKEN_NAMESPACE";

    // Override all vault operations together so an empty fake never falls back to the user vault.
    internal static (Func<string?> Read, Func<string?, bool> Save)? TestStore { get; set; }

    public static bool TryGetToken(out string? token)
    {
        if (TestStore is { } store)
        {
            token = store.Read();
            return true;
        }
        return CoreCredentialStore.TryGetSecret(GetScopedResourceName(), Environment.UserName, out token);
    }

    public static string? GetToken() =>
        TryGetToken(out string? token) && !string.IsNullOrWhiteSpace(token) ? token : null;

    public static bool StoreToken(string token) =>
        !string.IsNullOrWhiteSpace(token)
        && (TestStore is { } store
            ? store.Save(token)
            : CoreCredentialStore.TrySetSecret(GetScopedResourceName(), Environment.UserName, token));

    public static bool DeleteToken() => TestStore is { } store
        ? store.Save(null)
        : CoreCredentialStore.TryDeleteSecret(GetScopedResourceName(), Environment.UserName);

    private static string GetScopedResourceName()
    {
        string? credentialNamespace = Environment.GetEnvironmentVariable(
            NamespaceEnvironmentVariable
        );
        return string.IsNullOrWhiteSpace(credentialNamespace)
            ? ResourceName
            : $"{ResourceName}/{credentialNamespace.Trim()}";
    }
}

public sealed class GitHubAuthService
{
    public static readonly GitHubAuthService Default = new();

    private const string DeviceFlowScope = "read:user";
    private const string OAuthClientIdEnvironmentVariable = "UNIGETUI_GITHUB_OAUTH_CLIENT_ID";
    private const int GhCliTimeoutMilliseconds = 5000;
    private const int GhCliOutputTimeoutMilliseconds = 2000;
    private const int GhCliTokenCacheSeconds = 60;
    private const int GhCliMissingCacheSeconds = 15;

    // Only local state transitions hold this lock. Network and CLI work must never block logout.
    private static readonly Lock SessionGate = new();
    private static long _session;
    private static string? _ghCliCachedToken;
    private static DateTimeOffset _ghCliCacheExpiresAt = DateTimeOffset.MinValue;

    private static readonly Uri DeviceCodeEndpoint = new(
        "https://github.com/login/device/code"
    );
    private static readonly Uri AccessTokenEndpoint = new(
        "https://github.com/login/oauth/access_token"
    );

    internal static Func<HttpMessageHandler>? TestHandlerFactory { get; set; }
    internal static Func<string?>? TestGhCliToken { get; set; }

    public const string StorageError = "Could not save GitHub credentials. Check your credential store and try again.";

    public static string DescribeSignInFailure(Exception error) => error switch
    {
        GitHubApiException { IsAuthFailure: true } => CoreTools.Translate(
            "GitHub rejected the credentials. Check that the token is valid and has not expired."),
        GitHubApiException { IsRateLimited: true } => CoreTools.Translate(
            "GitHub's API rate limit was reached. Try again later."),
        InvalidOperationException { Message: StorageError } => CoreTools.Translate(StorageError),
        OperationCanceledException or TimeoutException => CoreTools.Translate("GitHub sign-in timed out. Try again."),
        _ => CoreTools.Translate("GitHub sign-in failed. Check your connection and try again."),
    };

    public static GitHubAuthMode ParseMode(string? value)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "device":
            case "deviceflow":
                return GitHubAuthMode.DeviceFlow;
            case "gh":
            case "ghcli":
                return GitHubAuthMode.GhCli;
            case "pat":
            case "token":
                return GitHubAuthMode.Pat;
            default:
                return GitHubAuthMode.Anonymous;
        }
    }

    public static GitHubAuthMode GetConfiguredMode()
    {
        return ParseMode(Settings.GetValue(Settings.K.GitHubAuthMode));
    }

    public static string? ResolveToken()
    {
        long session;
        lock (SessionGate)
        {
            switch (GetConfiguredMode())
            {
                case GitHubAuthMode.Pat:
                case GitHubAuthMode.DeviceFlow:
                    return GitHubTokenStore.GetToken();
                case GitHubAuthMode.GhCli:
                    if (DateTimeOffset.UtcNow < _ghCliCacheExpiresAt)
                        return _ghCliCachedToken;
                    session = _session;
                    break;
                default:
                    return null;
            }
        }

        string? token = TryGetGhCliToken();
        lock (SessionGate)
        {
            if (session != _session || GetConfiguredMode() != GitHubAuthMode.GhCli)
                return null;
            UpdateGhCliCache(token);
            return token;
        }
    }

    // gh auth switch can change the active account outside UniGetUI. Ignore legacy snapshots too.
    public static string? GetStoredLogin() => GetConfiguredMode() == GitHubAuthMode.GhCli
        ? string.Empty
        : Settings.GetValue(Settings.K.GitHubAuthLogin);

    /// <summary>Reads the account behind the currently configured credentials, if GitHub is reachable.</summary>
    public static async Task<(string Login, string? Name)?> GetSignedInUserAsync(
        CancellationToken ct = default)
    {
        if (GetConfiguredMode() == GitHubAuthMode.Anonymous || ResolveToken() is null)
            return null;
        try
        {
            using GitHubApiClient api = GitHub.CreateApiClient();
            GitHubUser user = await api.GetUserAsync(ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(user.Login)
                ? null
                : (user.Login, string.IsNullOrWhiteSpace(user.Name) ? null : user.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public static void SetStoredLogin(string? login)
    {
        Settings.SetValue(Settings.K.GitHubAuthLogin,
            GetConfiguredMode() == GitHubAuthMode.GhCli ? string.Empty : login ?? string.Empty);
    }

    private static bool UsesStoredToken() =>
        GetConfiguredMode() is GitHubAuthMode.Pat or GitHubAuthMode.DeviceFlow;

    public async Task<GitHubCredential> LoginWithPatAsync(
        string token,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException(
                "A GitHub personal access token is required.",
                nameof(token)
            );
        }

        long session = BeginSignIn(ct);
        return await ValidateAndCommitAsync(token.Trim(), GitHubAuthMode.Pat, session, ct)
            .ConfigureAwait(false);
    }

    public async Task<GitHubCredential?> LoginWithGhCliAsync(CancellationToken ct = default)
    {
        long session = BeginSignIn(ct);
        string? token = await Task.Run(TryGetGhCliToken, ct).WaitAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
            return null;

        try
        {
            return await ValidateAndCommitAsync(token, GitHubAuthMode.GhCli, session, ct)
                .ConfigureAwait(false);
        }
        catch (GitHubApiException ex) when (ex.IsAuthFailure)
        {
            Logger.Warn("The GitHub CLI token could not be validated.");
            return null;
        }
    }

    public async Task<GitHubDeviceCode> StartDeviceFlowAsync(CancellationToken ct = default)
    {
        string clientId = GetRequiredClientId();
        long session = BeginSignIn(ct);
        using HttpClient client = CreateAuthHttpClient();
        using FormUrlEncodedContent form = new(
            new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["scope"] = DeviceFlowScope,
            }
        );
        using HttpRequestMessage request = new(HttpMethod.Post, DeviceCodeEndpoint)
        {
            Content = form,
        };
        using HttpResponseMessage response = await client
            .SendAsync(request, ct)
            .ConfigureAwait(false);

        int statusCode = (int)response.StatusCode;
        GitHubDeviceCodeResponse? payload = await TryReadJsonAsync(
                response,
                GitHubJsonContext.Default.GitHubDeviceCodeResponse,
                ct
            )
            .ConfigureAwait(false);
        if (payload is not null)
        {
            string? error = payload.Error;
            if (!string.IsNullOrWhiteSpace(error))
            {
                string? description = payload.ErrorDescription;
                string message = !string.IsNullOrWhiteSpace(description) ? description : error;
                throw new GitHubApiException(message, statusCode);
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"GitHub request failed with status code {statusCode} ({response.ReasonPhrase}).",
                null,
                response.StatusCode
            );
        }

        if (payload is null)
        {
            throw new GitHubApiException(
                "GitHub returned a response that could not be parsed.",
                statusCode
            );
        }

        string? deviceCode = payload.DeviceCode;
        string? userCode = payload.UserCode;
        if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode))
        {
            throw new GitHubApiException(
                "GitHub returned an incomplete device authorization response.",
                statusCode
            );
        }

        Uri? verificationUri = ParseVerificationUri(payload.VerificationUri);
        if (verificationUri is null)
        {
            throw new GitHubApiException(
                "GitHub returned an unexpected verification URI.",
                statusCode
            );
        }

        EnsureCurrent(session, ct);
        return new GitHubDeviceCode(
            deviceCode,
            userCode,
            verificationUri,
            payload.ExpiresIn,
            payload.Interval
        ) { Session = session };
    }

    public async Task<GitHubDevicePollResult> PollDeviceFlowAsync(
        GitHubDeviceCode code,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(code);
        long session = code.Session ?? BeginSignIn(ct);
        EnsureCurrent(session, ct);
        string clientId = GetRequiredClientId();
        using HttpClient client = CreateAuthHttpClient();
        using FormUrlEncodedContent form = new(
            new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["device_code"] = code.DeviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            }
        );
        using HttpRequestMessage request = new(HttpMethod.Post, AccessTokenEndpoint)
        {
            Content = form,
        };
        using HttpResponseMessage response = await client
            .SendAsync(request, ct)
            .ConfigureAwait(false);

        int statusCode = (int)response.StatusCode;
        GitHubAccessTokenResponse? payload = await TryReadJsonAsync(
                response,
                GitHubJsonContext.Default.GitHubAccessTokenResponse,
                ct
            )
            .ConfigureAwait(false);
        if (payload is null)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"GitHub request failed with status code {statusCode} ({response.ReasonPhrase}).",
                    null,
                    response.StatusCode
                );
            }

            throw new GitHubApiException(
                "GitHub returned a response that could not be parsed.",
                statusCode
            );
        }

        string? accessToken = payload.AccessToken;
        if (response.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(accessToken))
        {
            try
            {
                GitHubCredential credential = await ValidateAndCommitAsync(
                    accessToken.Trim(), GitHubAuthMode.DeviceFlow, session, ct
                ).ConfigureAwait(false);
                return new GitHubDevicePollResult(GitHubDevicePollStatus.Success, credential);
            }
            catch (InvalidOperationException ex) when (ex.Message == StorageError)
            {
                return new GitHubDevicePollResult(GitHubDevicePollStatus.Error, Error: StorageError);
            }
        }

        string? error = payload.Error;
        if (!string.IsNullOrWhiteSpace(error))
        {
            string? description = payload.ErrorDescription;
            switch (error.Trim().ToLowerInvariant())
            {
                case "authorization_pending":
                    return new GitHubDevicePollResult(GitHubDevicePollStatus.Pending);
                case "slow_down":
                    return new GitHubDevicePollResult(
                        GitHubDevicePollStatus.SlowDown,
                        NewInterval: code.Interval + 5
                    );
                case "access_denied":
                    return new GitHubDevicePollResult(GitHubDevicePollStatus.Denied);
                case "expired_token":
                    return new GitHubDevicePollResult(GitHubDevicePollStatus.Expired);
                default:
                    string message = !string.IsNullOrWhiteSpace(description)
                        ? description
                        : error;
                    return new GitHubDevicePollResult(
                        GitHubDevicePollStatus.Error,
                        Error: message
                    );
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"GitHub request failed with status code {statusCode} ({response.ReasonPhrase}).",
                null,
                response.StatusCode
            );
        }

        return new GitHubDevicePollResult(
            GitHubDevicePollStatus.Error,
            Error: "GitHub returned an unexpected response."
        );
    }

    private static long BeginSignIn(CancellationToken ct)
    {
        lock (SessionGate)
        {
            ct.ThrowIfCancellationRequested();
            return ++_session;
        }
    }

    private static void EnsureCurrent(long session, CancellationToken ct)
    {
        lock (SessionGate)
        {
            ct.ThrowIfCancellationRequested();
            if (session != _session)
                throw new OperationCanceledException("GitHub sign-in was superseded.");
        }
    }

    private static async Task<GitHubCredential> ValidateAndCommitAsync(
        string token, GitHubAuthMode source, long session, CancellationToken ct)
    {
        EnsureCurrent(session, ct);
        using GitHubApiClient api = new(token);
        GitHubUser user = await api.GetUserAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(user.Login))
            throw new GitHubApiException("GitHub returned an incomplete user profile.", 200);

        lock (SessionGate)
        {
            EnsureCurrent(session, ct);
            string mode = source switch
            {
                GitHubAuthMode.Pat => "pat",
                GitHubAuthMode.DeviceFlow => "device",
                GitHubAuthMode.GhCli => "gh",
                _ => throw new ArgumentOutOfRangeException(nameof(source)),
            };
            string? oldLogin = GetStoredLogin();
            string? oldToken = null;
            bool useCli = source == GitHubAuthMode.GhCli;
            string? login = useCli ? null : user.Login;
            bool changeVault = !useCli || UsesStoredToken();
            if (changeVault)
            {
                if (!GitHubTokenStore.TryGetToken(out oldToken))
                    throw new InvalidOperationException(StorageError);
                ct.ThrowIfCancellationRequested();
                if (!(useCli ? GitHubTokenStore.DeleteToken() : GitHubTokenStore.StoreToken(token)))
                    throw new InvalidOperationException(StorageError);
            }

            // Publish the new mode last. If saving settings fails, restore the previous account.
            if (ct.IsCancellationRequested
                || !Settings.TrySetValue(Settings.K.GitHubAuthLogin, login ?? string.Empty)
                || !Settings.TrySetValue(Settings.K.GitHubAuthMode, mode))
            {
                if (changeVault)
                {
                    bool restored = oldToken is null
                        ? GitHubTokenStore.DeleteToken()
                        : GitHubTokenStore.StoreToken(oldToken);
                    if (!restored)
                        Logger.Error("Unable to restore the previous GitHub credential.");
                }
                Settings.TrySetValue(Settings.K.GitHubAuthLogin, oldLogin ?? string.Empty);
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException(StorageError);
            }

            ++_session;
            UpdateGhCliCache(useCli ? token : null);
            return new GitHubCredential(token, source, login);
        }
    }

    public static bool Logout()
    {
        lock (SessionGate)
        {
            ++_session;
            if (UsesStoredToken() && !GitHubTokenStore.DeleteToken())
                return false;
            _ghCliCachedToken = null;
            _ghCliCacheExpiresAt = DateTimeOffset.MinValue;
            return Settings.TrySetValue(Settings.K.GitHubAuthMode, "anonymous")
                && Settings.TrySetValue(Settings.K.GitHubAuthLogin, string.Empty);
        }
    }

    private static void UpdateGhCliCache(string? token)
    {
        _ghCliCachedToken = token;
        _ghCliCacheExpiresAt = DateTimeOffset.UtcNow.AddSeconds(
            token is null ? GhCliMissingCacheSeconds : GhCliTokenCacheSeconds
        );
    }

    private static string GetRequiredClientId()
    {
        string? clientId = GetOAuthClientIdOrNull();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new InvalidOperationException(
                "GitHub OAuth client id is not configured. Set GitHubOAuthClientId in the UniGetUI settings or the UNIGETUI_GITHUB_OAUTH_CLIENT_ID environment variable."
            );
        }

        return clientId!;
    }

    public static string? GetOAuthClientIdOrNull()
    {
        string configured = Settings.GetValue(Settings.K.GitHubOAuthClientId).Trim();
        if (configured.Length > 0)
            return configured;

        string? value = Environment.GetEnvironmentVariable(OAuthClientIdEnvironmentVariable)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static HttpClient CreateAuthHttpClient()
    {
        HttpMessageHandler handler = TestHandlerFactory is { } factory
            ? factory()
            : CoreTools.GenericHttpClientParameters;

        HttpClient client = new(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    private static async Task<T?> TryReadJsonAsync<T>(
        HttpResponseMessage response,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct
    )
        where T : class
    {
        byte[] body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (body.Length == 0)
        {
            return null;
        }

        try
        {
            return GitHubJson.Deserialize(body, typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Uri? ParseVerificationUri(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? verificationUri))
        {
            return null;
        }

        if (
            !string.Equals(
                verificationUri.Scheme,
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            return null;
        }

        bool allowedHost =
            string.Equals(verificationUri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                verificationUri.Host,
                "www.github.com",
                StringComparison.OrdinalIgnoreCase
            );
        return allowedHost ? verificationUri : null;
    }

    private static string? TryGetGhCliToken()
    {
        if (TestGhCliToken is { } read)
            return read();

        try
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = "gh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("auth");
            startInfo.ArgumentList.Add("token");
            startInfo.ArgumentList.Add("--hostname");
            startInfo.ArgumentList.Add("github.com");

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(GhCliTimeoutMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                    when (ex
                        is InvalidOperationException
                            or NotSupportedException
                            or System.ComponentModel.Win32Exception
                    )
                {
                    // The process may have exited between the timeout and the kill call.
                }

                Logger.Warn("Timed out while reading the GitHub CLI token.");
                return null;
            }

            if (!Task.WhenAll(stdoutTask, stderrTask).Wait(GhCliOutputTimeoutMilliseconds))
            {
                Logger.Warn("Timed out while reading the GitHub CLI token output.");
                return null;
            }

            if (process.ExitCode != 0)
            {
                return null;
            }

            string token = stdoutTask.Result.Trim();
            return token.Length == 0 ? null : token;
        }
        catch (Exception ex)
            when (ex
                is System.ComponentModel.Win32Exception
                    or InvalidOperationException
                    or IOException
                    or AggregateException
                    or UnauthorizedAccessException
            )
        {
            Logger.Debug($"Unable to read a token from the GitHub CLI: {ex.Message}");
            return null;
        }
    }
}
