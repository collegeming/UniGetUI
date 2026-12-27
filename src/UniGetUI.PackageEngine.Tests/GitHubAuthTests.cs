#if WINDOWS
using System.Net;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

namespace UniGetUI.PackageEngine.Tests;

[Collection("GitHubManagerTests")]
public sealed class GitHubAuthTests : IDisposable
{
    private const string ClientIdEnvironmentVariable = "UNIGETUI_GITHUB_OAUTH_CLIENT_ID";
    private readonly string _testRoot;
    private readonly string? _originalClientId;
    private string? _token;
    private bool _failSave;
    private bool _failDelete;
    private int _writes;

    public GitHubAuthTests()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            nameof(GitHubAuthTests),
            Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();

        _originalClientId = Environment.GetEnvironmentVariable(ClientIdEnvironmentVariable);
        Environment.SetEnvironmentVariable(ClientIdEnvironmentVariable, null);
        GitHubTokenStore.TestStore = (() => _token, SaveToken);
        GitHubAuthService.TestGhCliToken = () => null;
        GitHubApiClient.TestHandlerFactory = () => new GitHubFakeHttpHandler();
        GitHubApiClient.TestCacheTtlOverride = null;
        GitHubAuthService.TestHandlerFactory = () => new GitHubFakeHttpHandler();
        GitHubApiClient.ClearCache();
    }

    private bool SaveToken(string? token)
    {
        ++_writes;
        if (token is null ? _failDelete : _failSave) return false;
        _token = token;
        return true;
    }

    public void Dispose()
    {
        _failDelete = false;
        GitHubAuthService.Logout();
        GitHubTokenStore.TestStore = null;
        GitHubAuthService.TestGhCliToken = null;
        Environment.SetEnvironmentVariable(ClientIdEnvironmentVariable, _originalClientId);
        GitHubApiClient.TestHandlerFactory = null;
        GitHubApiClient.TestCacheTtlOverride = null;
        GitHubAuthService.TestHandlerFactory = null;
        GitHubApiClient.ClearCache();
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        try
        {
            if (Directory.Exists(_testRoot))
            {
                Directory.Delete(_testRoot, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup of the test data directory.
        }
    }

    private static GitHubAuthService CreateService(GitHubFakeHttpHandler handler)
    {
        GitHubAuthService.TestHandlerFactory = () => handler;
        return new GitHubAuthService();
    }

    private static GitHubDeviceCode CreateDeviceCode(int interval = 5) =>
        new(
            "device-code-123",
            "ABCD-EFGH",
            new Uri("https://github.com/login/device"),
            900,
            interval
        );

    [Fact]
    public void ParseModeMapsConfiguredValues()
    {
        Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.ParseMode(null));
        Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.ParseMode(""));
        Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.ParseMode("anonymous"));
        Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.ParseMode("unknown"));
        Assert.Equal(GitHubAuthMode.DeviceFlow, GitHubAuthService.ParseMode("device"));
        Assert.Equal(GitHubAuthMode.DeviceFlow, GitHubAuthService.ParseMode("DeviceFlow"));
        Assert.Equal(GitHubAuthMode.DeviceFlow, GitHubAuthService.ParseMode("  DEVICE  "));
        Assert.Equal(GitHubAuthMode.GhCli, GitHubAuthService.ParseMode("gh"));
        Assert.Equal(GitHubAuthMode.GhCli, GitHubAuthService.ParseMode("ghcli"));
        Assert.Equal(GitHubAuthMode.Pat, GitHubAuthService.ParseMode("pat"));
        Assert.Equal(GitHubAuthMode.Pat, GitHubAuthService.ParseMode("token"));
    }

    [Fact]
    public void GetConfiguredModeReadsAuthModeSetting()
    {
        Settings.SetValue(Settings.K.GitHubAuthMode, "device");
        Assert.Equal(GitHubAuthMode.DeviceFlow, GitHubAuthService.GetConfiguredMode());

        Settings.SetValue(Settings.K.GitHubAuthMode, "token");
        Assert.Equal(GitHubAuthMode.Pat, GitHubAuthService.GetConfiguredMode());

        Settings.SetValue(Settings.K.GitHubAuthMode, "gh");
        Assert.Equal(GitHubAuthMode.GhCli, GitHubAuthService.GetConfiguredMode());

        Settings.SetValue(Settings.K.GitHubAuthMode, "");
        Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.GetConfiguredMode());
    }

    [Fact]
    public void ResolveTokenForAnonymousReturnsNull()
    {
        Settings.SetValue(Settings.K.GitHubAuthMode, "anonymous");
        Assert.Null(GitHubAuthService.ResolveToken());
    }

    [Fact]
    public void ResolveTokenReadsIsolatedTokenStoreForPatAndDeviceFlow()
    {
        GitHubTokenStore.DeleteToken();
        GitHubTokenStore.StoreToken("gho_isolated_test_token");
        try
        {
            Assert.Equal("gho_isolated_test_token", GitHubTokenStore.GetToken());

            Settings.SetValue(Settings.K.GitHubAuthMode, "pat");
            Assert.Equal("gho_isolated_test_token", GitHubAuthService.ResolveToken());

            Settings.SetValue(Settings.K.GitHubAuthMode, "device");
            Assert.Equal("gho_isolated_test_token", GitHubAuthService.ResolveToken());

            Settings.SetValue(Settings.K.GitHubAuthMode, "anonymous");
            Assert.Null(GitHubAuthService.ResolveToken());
        }
        finally
        {
            GitHubTokenStore.DeleteToken();
        }
    }

    [Theory]
    [InlineData("pat")]
    [InlineData("device")]
    public void ResolveTokenReturnsNullWhenIsolatedStoreIsEmpty(string mode)
    {
        Settings.SetValue(Settings.K.GitHubAuthMode, mode);
        GitHubTokenStore.DeleteToken();
        Assert.Null(GitHubAuthService.ResolveToken());
    }

    [Fact]
    public void StoredLoginRoundTripsAndNullClearsIt()
    {
        Assert.Equal("", GitHubAuthService.GetStoredLogin());
        GitHubAuthService.SetStoredLogin("octocat");
        Assert.Equal("octocat", GitHubAuthService.GetStoredLogin());
        GitHubAuthService.SetStoredLogin(null);
        Assert.Equal("", GitHubAuthService.GetStoredLogin());
    }

    [Fact]
    public async Task StartDeviceFlowRequiresConfiguredClientId()
    {
        var handler = new GitHubFakeHttpHandler();
        GitHubAuthService service = CreateService(handler);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.StartDeviceFlowAsync()
        );

        Assert.Contains("not configured", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task WhitespaceClientIdDoesNotEnableDeviceSignIn()
    {
        Environment.SetEnvironmentVariable(ClientIdEnvironmentVariable, "   ");
        Assert.Null(GitHubAuthService.GetOAuthClientIdOrNull());
        await Assert.ThrowsAsync<InvalidOperationException>(() => GitHubAuthService.Default.StartDeviceFlowAsync());
    }

    [Fact]
    public async Task StartDeviceFlowParsesResponseAndPostsConfiguredClientId()
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "  test-client-id  ");
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.DeviceCode("device-123", "ABCD-EFGH", expiresIn: 900, interval: 5)
        );
        GitHubAuthService service = CreateService(handler);

        GitHubDeviceCode code = await service.StartDeviceFlowAsync();

        Assert.Equal("device-123", code.DeviceCode);
        Assert.Equal("ABCD-EFGH", code.UserCode);
        Assert.Equal(new Uri("https://github.com/login/device"), code.VerificationUri);
        Assert.Equal(900, code.ExpiresIn);
        Assert.Equal(5, code.Interval);
        CapturedGitHubRequest request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://github.com/login/device/code", request.Uri.AbsoluteUri);
        Assert.Equal("application/json", request.Header("Accept"));
        Assert.NotNull(request.Header("User-Agent"));
        Assert.Equal("application/x-www-form-urlencoded", request.Header("Content-Type"));
        string body = Assert.IsType<string>(request.Body);
        Assert.Contains("client_id=test-client-id", body);
        Assert.Contains("scope=read%3Auser", body);
    }

    [Fact]
    public async Task StartDeviceFlowFallsBackToEnvironmentClientId()
    {
        Environment.SetEnvironmentVariable(ClientIdEnvironmentVariable, "env-client-id");
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.DeviceCode("device-123", "ABCD-EFGH"));
        GitHubAuthService service = CreateService(handler);

        await service.StartDeviceFlowAsync();

        string body = Assert.IsType<string>(Assert.Single(handler.Requests).Body);
        Assert.Contains("client_id=env-client-id", body);
    }

    [Theory]
    [InlineData("Device flow is disabled for this app", "Device flow is disabled for this app")]
    [InlineData(null, "device_flow_disabled")]
    public async Task StartDeviceFlowSurfacesOAuthErrors(
        string? description,
        string expectedMessage
    )
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "test-client-id");
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.DeviceError("device_flow_disabled", description));
        GitHubAuthService service = CreateService(handler);

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            service.StartDeviceFlowAsync()
        );

        Assert.Equal(expectedMessage, error.Message);
        Assert.Equal(200, error.StatusCode);
    }

    [Fact]
    public async Task StartDeviceFlowRejectsUntrustedVerificationUriAndIncompletePayload()
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "test-client-id");
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.DeviceCode(
                "device-123",
                "ABCD-EFGH",
                verificationUri: "https://evil.example/login/device"
            )
        );
        handler.EnqueueJson("{\"device_code\":\"device-123\"}");
        handler.EnqueueText("not-json");
        GitHubAuthService service = CreateService(handler);

        GitHubApiException uriError = await Assert.ThrowsAsync<GitHubApiException>(() =>
            service.StartDeviceFlowAsync()
        );
        Assert.Contains("verification URI", uriError.Message);

        GitHubApiException incompleteError = await Assert.ThrowsAsync<GitHubApiException>(() =>
            service.StartDeviceFlowAsync()
        );
        Assert.Contains("incomplete", incompleteError.Message);

        GitHubApiException parseError = await Assert.ThrowsAsync<GitHubApiException>(() =>
            service.StartDeviceFlowAsync()
        );
        Assert.Contains("could not be parsed", parseError.Message);
    }

    [Theory]
    [InlineData("authorization_pending", "Pending", null)]
    [InlineData("slow_down", "SlowDown", 10)]
    [InlineData("access_denied", "Denied", null)]
    [InlineData("expired_token", "Expired", null)]
    public async Task PollDeviceFlowMapsOAuthErrors(
        string errorCode,
        string expectedStatus,
        int? expectedInterval
    )
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "test-client-id");
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.DeviceError(errorCode));
        GitHubAuthService service = CreateService(handler);

        GitHubDevicePollResult result = await service.PollDeviceFlowAsync(
            CreateDeviceCode(interval: 5)
        );

        Assert.Equal(expectedStatus, result.Status.ToString());
        Assert.Null(result.Credential);
        Assert.Equal(expectedInterval, result.NewInterval);
        CapturedGitHubRequest request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://github.com/login/oauth/access_token", request.Uri.AbsoluteUri);
        string body = Assert.IsType<string>(request.Body);
        Assert.Contains("client_id=test-client-id", body);
        Assert.Contains("device_code=device-code-123", body);
        Assert.Contains(
            "grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code",
            body
        );
    }

    [Fact]
    public async Task PollDeviceFlowReportsUnknownErrorsAndUnexpectedResponses()
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "test-client-id");
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(
            GitHubTestJson.DeviceError("incorrect_device_code", "The device code is invalid.")
        );
        handler.EnqueueJson("{}");
        GitHubAuthService service = CreateService(handler);

        GitHubDevicePollResult error = await service.PollDeviceFlowAsync(CreateDeviceCode());
        Assert.Equal(GitHubDevicePollStatus.Error, error.Status);
        Assert.Equal("The device code is invalid.", error.Error);
        Assert.Null(error.Credential);

        GitHubDevicePollResult unexpected = await service.PollDeviceFlowAsync(CreateDeviceCode());
        Assert.Equal(GitHubDevicePollStatus.Error, unexpected.Status);
        Assert.Contains("unexpected", unexpected.Error ?? string.Empty);
    }

    [Fact]
    public async Task PollDeviceFlowValidatesTokenStoresSessionAndReturnsCredential()
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "test-client-id");
        var authHandler = new GitHubFakeHttpHandler();
        authHandler.EnqueueJson(GitHubTestJson.AccessToken("gho_device_token"));
        var apiHandler = new GitHubFakeHttpHandler();
        apiHandler.EnqueueJson(GitHubTestJson.User("octocat", name: "The Octocat"));
        GitHubApiClient.TestHandlerFactory = () => apiHandler;
        GitHubAuthService service = CreateService(authHandler);

        try
        {
            GitHubDevicePollResult result = await service.PollDeviceFlowAsync(CreateDeviceCode());

            Assert.Equal(GitHubDevicePollStatus.Success, result.Status);
            Assert.Null(result.Error);
            GitHubCredential credential = Assert.IsType<GitHubCredential>(result.Credential);
            Assert.Equal("gho_device_token", credential.Token);
            Assert.Equal(GitHubAuthMode.DeviceFlow, credential.Source);
            Assert.Equal("octocat", credential.Login);
            Assert.Equal("device", Settings.GetValue(Settings.K.GitHubAuthMode));
            Assert.Equal("octocat", GitHubAuthService.GetStoredLogin());

            CapturedGitHubRequest tokenRequest = Assert.Single(authHandler.Requests);
            Assert.Equal(
                "https://github.com/login/oauth/access_token",
                tokenRequest.Uri.AbsoluteUri
            );
            string tokenBody = Assert.IsType<string>(tokenRequest.Body);
            Assert.Contains("client_id=test-client-id", tokenBody);
            Assert.Contains("device_code=device-code-123", tokenBody);

            CapturedGitHubRequest userRequest = Assert.Single(apiHandler.Requests);
            Assert.Equal("https://api.github.com/user", userRequest.Uri.AbsoluteUri);
            Assert.Equal("Bearer gho_device_token", userRequest.Header("Authorization"));
        }
        finally
        {
            GitHubTokenStore.DeleteToken();
        }
    }

    [Fact]
    public async Task PollDeviceFlowRejectsTokenThatFailsUserValidation()
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "test-client-id");
        Settings.SetValue(Settings.K.GitHubAuthMode, "anonymous");
        var authHandler = new GitHubFakeHttpHandler();
        authHandler.EnqueueJson(GitHubTestJson.AccessToken("gho_bad_token"));
        var apiHandler = new GitHubFakeHttpHandler();
        apiHandler.EnqueueJson(GitHubTestJson.Error("Bad credentials"), HttpStatusCode.Unauthorized);
        GitHubApiClient.TestHandlerFactory = () => apiHandler;
        GitHubAuthService service = CreateService(authHandler);

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            service.PollDeviceFlowAsync(CreateDeviceCode())
        );

        Assert.True(error.IsAuthFailure);
        Assert.Equal("anonymous", Settings.GetValue(Settings.K.GitHubAuthMode));
        Assert.Equal("", GitHubAuthService.GetStoredLogin());
        Assert.Null(GitHubTokenStore.GetToken());
    }

    [Fact]
    public async Task LoginWithPatRejectsBlankTokenBeforeRequest()
    {
        var handler = new GitHubFakeHttpHandler();
        GitHubApiClient.TestHandlerFactory = () => handler;
        var service = new GitHubAuthService();

        await Assert.ThrowsAsync<ArgumentException>(() => service.LoginWithPatAsync("   "));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task LoginWithPatDoesNotPersistRejectedToken()
    {
        Settings.SetValue(Settings.K.GitHubAuthMode, "anonymous");
        var handler = new GitHubFakeHttpHandler();
        handler.EnqueueJson(GitHubTestJson.Error("Bad credentials"), HttpStatusCode.Unauthorized);
        GitHubApiClient.TestHandlerFactory = () => handler;
        var service = new GitHubAuthService();

        GitHubApiException error = await Assert.ThrowsAsync<GitHubApiException>(() =>
            service.LoginWithPatAsync("ghp_invalid")
        );

        Assert.True(error.IsAuthFailure);
        Assert.Equal("anonymous", Settings.GetValue(Settings.K.GitHubAuthMode));
        Assert.Equal("", GitHubAuthService.GetStoredLogin());
        Assert.Null(GitHubTokenStore.GetToken());
        CapturedGitHubRequest request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.github.com/user", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer ghp_invalid", request.Header("Authorization"));
    }

    [Fact]
    public async Task PatSignInAndLogoutPublishOnlySuccessfulVaultChanges()
    {
        GitHubApiClient.TestHandlerFactory = () => new GitHubFakeHttpHandler()
            .EnqueueJson(GitHubTestJson.User("octocat"));
        var credential = await GitHubAuthService.Default.LoginWithPatAsync("  fake-token  ");
        Assert.Equal(GitHubAuthMode.Pat, credential.Source);
        Assert.Equal("fake-token", GitHubAuthService.ResolveToken());
        Assert.Equal("octocat", GitHubAuthService.GetStoredLogin());

        _failDelete = true;
        Assert.False(GitHubAuthService.Logout());
        Assert.Equal(GitHubAuthMode.Pat, GitHubAuthService.GetConfiguredMode());
        Assert.Equal("fake-token", GitHubAuthService.ResolveToken());
        Assert.Equal("octocat", GitHubAuthService.GetStoredLogin());

        _failDelete = false;
        Assert.True(GitHubAuthService.Logout());
        Assert.Null(_token);
        Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.GetConfiguredMode());
        Assert.Empty(GitHubAuthService.GetStoredLogin()!);
        Assert.Null(GitHubAuthService.ResolveToken());
    }

    [Fact]
    public async Task FailedPatOrDeviceWriteKeepsThePreviousAccount()
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "test-client-id");
        Settings.SetValue(Settings.K.GitHubAuthMode, "pat");
        GitHubAuthService.SetStoredLogin("previous");
        _token = "previous-token";
        _failSave = true;
        GitHubApiClient.TestHandlerFactory = () => new GitHubFakeHttpHandler()
            .EnqueueJson(GitHubTestJson.User("new-user"));
        var service = CreateService(new GitHubFakeHttpHandler()
            .EnqueueJson(GitHubTestJson.AccessToken("device-token")));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => service.LoginWithPatAsync("new-token"));
        Assert.Equal(GitHubAuthService.StorageError, failure.Message);
        var poll = await service.PollDeviceFlowAsync(CreateDeviceCode());
        Assert.Equal(GitHubDevicePollStatus.Error, poll.Status);
        Assert.Equal(GitHubAuthService.StorageError, poll.Error);
        Assert.Null(poll.Credential);
        Assert.Equal(2, _writes);
        Assert.Equal(GitHubAuthMode.Pat, GitHubAuthService.GetConfiguredMode());
        Assert.Equal("previous", GitHubAuthService.GetStoredLogin());
        Assert.Equal("previous-token", GitHubAuthService.ResolveToken());
    }

    [Fact]
    public async Task FailedModeWriteRollsBackTheTokenAndLogin()
    {
        string modePath = Path.Join(CoreData.UniGetUIUserConfigurationDirectory,
            Settings.ResolveKey(Settings.K.GitHubAuthMode));
        Directory.CreateDirectory(modePath); // A directory cannot be replaced by a settings file.
        GitHubApiClient.TestHandlerFactory = () => new GitHubFakeHttpHandler()
            .EnqueueJson(GitHubTestJson.User("octocat"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => GitHubAuthService.Default.LoginWithPatAsync("fake-token"));
        Assert.Null(_token);
        Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.GetConfiguredMode());
        Assert.Empty(GitHubAuthService.GetStoredLogin()!);
    }

    [Fact]
    public async Task CliSignInDoesNotBlockTheCallerOrSaveTheCliToken()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GitHubAuthService.TestGhCliToken = () =>
        {
            started.TrySetResult();
            return release.Wait(TimeSpan.FromSeconds(5)) ? "cli-token" : null;
        };
        GitHubApiClient.TestHandlerFactory = () => new GitHubFakeHttpHandler()
            .EnqueueJson(GitHubTestJson.User("cli-user"));
        var pending = GitHubAuthService.Default.LoginWithGhCliAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(pending.IsCompleted);
        release.Set();
        var credential = await pending;
        Assert.Equal(GitHubAuthMode.GhCli, credential?.Source);
        Assert.Null(credential?.Login);
        Assert.Empty(Settings.GetValue(Settings.K.GitHubAuthLogin));
        GitHubAuthService.TestGhCliToken = () => null;
        Assert.Equal("cli-token", GitHubAuthService.ResolveToken());
        Assert.Null(_token);
        Assert.True(GitHubAuthService.Logout());
        Settings.SetValue(Settings.K.GitHubAuthMode, "gh");
        Assert.Null(GitHubAuthService.ResolveToken());
    }

    [Fact]
    public void CliIgnoresLegacyUserNameAndLogsOutWithoutAccessingTheVault()
    {
        Settings.SetValue(Settings.K.GitHubAuthMode, "gh");
        Settings.SetValue(Settings.K.GitHubAuthLogin, "previous-cli-user");
        GitHubTokenStore.TestStore = (() => throw new InvalidOperationException("Unexpected vault read"), SaveToken);
        _token = "unrelated-token";
        _failDelete = true;

        Assert.Empty(GitHubAuthService.GetStoredLogin()!);
        Assert.True(GitHubAuthService.Logout());
        Assert.Equal(0, _writes);
        Assert.Equal("unrelated-token", _token);
        Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.GetConfiguredMode());
        Assert.Empty(Settings.GetValue(Settings.K.GitHubAuthLogin));
    }

    [Theory]
    [InlineData("pat")]
    [InlineData("device")]
    public async Task SwitchingToCliRequiresRemovingThePreviousStoredToken(string previousMode)
    {
        Settings.SetValue(Settings.K.GitHubAuthMode, previousMode);
        GitHubAuthService.SetStoredLogin("previous-user");
        _token = "previous-token";
        GitHubAuthService.TestGhCliToken = () => "cli-token";
        GitHubApiClient.TestHandlerFactory = () => new GitHubFakeHttpHandler()
            .EnqueueJson(GitHubTestJson.User("cli-user"));

        _failDelete = true;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => GitHubAuthService.Default.LoginWithGhCliAsync());
        Assert.Equal(GitHubAuthService.StorageError, failure.Message);
        Assert.Equal(previousMode, Settings.GetValue(Settings.K.GitHubAuthMode));
        Assert.Equal("previous-user", GitHubAuthService.GetStoredLogin());
        Assert.Equal("previous-token", GitHubAuthService.ResolveToken());

        _failDelete = false;
        var cli = await GitHubAuthService.Default.LoginWithGhCliAsync();
        Assert.Equal(GitHubAuthMode.GhCli, cli?.Source);
        Assert.Null(cli?.Login);
        Assert.Null(_token);
        Assert.Empty(Settings.GetValue(Settings.K.GitHubAuthLogin));
        Assert.Equal("cli-token", GitHubAuthService.ResolveToken());
        Assert.True(GitHubAuthService.Logout());
        Assert.Equal(2, _writes); // One failed delete and one successful retry, none on CLI logout.
    }

    [Theory]
    [InlineData(GitHubAuthMode.Pat)]
    [InlineData(GitHubAuthMode.GhCli)]
    [InlineData(GitHubAuthMode.DeviceFlow)]
    public async Task LogoutInvalidatesLateValidationAcrossAllSignInMethods(GitHubAuthMode mode)
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "test-client-id");
        Settings.SetValue(Settings.K.GitHubAuthMode, "pat");
        GitHubAuthService.SetStoredLogin("previous");
        _token = "previous-token";
        GitHubAuthService.TestGhCliToken = () => "cli-token";
        var validation = new DelayedUserHandler();
        GitHubApiClient.TestHandlerFactory = () => validation;
        var service = CreateService(new GitHubFakeHttpHandler()
            .EnqueueJson(GitHubTestJson.AccessToken("device-token")));
        Task pending = mode switch
        {
            GitHubAuthMode.Pat => service.LoginWithPatAsync("new-token"),
            GitHubAuthMode.GhCli => service.LoginWithGhCliAsync(),
            _ => service.PollDeviceFlowAsync(CreateDeviceCode()),
        };
        await validation.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(GitHubAuthService.Logout());
        validation.Release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, _writes); // Only the logout deletion, never a late save.
        Assert.Null(_token);
        Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.GetConfiguredMode());
        Assert.Empty(GitHubAuthService.GetStoredLogin()!);
    }

    [Fact]
    public async Task CancelingValidationDoesNotReplaceTheExistingAccount()
    {
        Settings.SetValue(Settings.K.GitHubAuthMode, "pat");
        _token = "previous-token";
        var validation = new DelayedUserHandler();
        GitHubApiClient.TestHandlerFactory = () => validation;
        using var cts = new CancellationTokenSource();
        var pending = GitHubAuthService.Default.LoginWithPatAsync("new-token", cts.Token);
        await validation.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        validation.Release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, _writes);
        Assert.Equal("previous-token", GitHubAuthService.ResolveToken());
    }

    [Fact]
    public async Task DeviceCodeCannotOverwriteALaterPatSignIn()
    {
        Settings.SetValue(Settings.K.GitHubOAuthClientId, "test-client-id");
        var handler = new GitHubFakeHttpHandler().EnqueueJson(GitHubTestJson.DeviceCode("device-1", "AAAA-BBBB"));
        var service = CreateService(handler);
        var code = await service.StartDeviceFlowAsync();
        GitHubApiClient.TestHandlerFactory = () => new GitHubFakeHttpHandler()
            .EnqueueJson(GitHubTestJson.User("octocat"));
        await service.LoginWithPatAsync("new-token");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PollDeviceFlowAsync(code));
        Assert.Single(handler.Requests);
        Assert.Equal("new-token", GitHubAuthService.ResolveToken());
    }

    private sealed class DelayedUserHandler : HttpMessageHandler
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            // Simulate a successful response already on its way when the page is closed.
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            return GitHubTestResponses.Json(GitHubTestJson.User("late-user"));
        }
    }
}
#endif
