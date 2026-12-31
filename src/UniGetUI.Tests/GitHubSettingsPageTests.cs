#if WINDOWS
using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;
using UniGetUI.Avalonia.Views.Pages.SettingsPages;
using UniGetUI.PackageEngine.Managers.GitHubManager;
using UniGetUI.PackageEngine.Managers.GitHubManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;
using Filter = UniGetUI.Avalonia.ViewModels.Pages.PackagesPageViewModel.FilterHelpers;

namespace UniGetUI.Tests;

public sealed class GitHubSettingsPageTests
{
    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(GitHubSettingsPageTests).Assembly);

    [Theory]
    [InlineData("Devolutions/UniGetUI")]
    [InlineData("https://github.com/Devolutions/UniGetUI")]
    public void DiscoverKeepsResolvedRepositoryVisible(string query)
    {
        var manager = new GitHub();
        var package = new Package("UniGetUI", "Devolutions/UniGetUI", "2027.1.0", manager.DefaultSource, manager);

        string search = Filter.DiscoveryQuery(query.Trim());
        Assert.Equal(package.Id, search);
        List<Func<string, string>> filters = [Filter.NormalizeCase, Filter.NormalizeSpecialCharacters];
        foreach (var normalize in filters) search = normalize(search);
        Assert.True(Filter.NameOrIdContains(package, search, filters));
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid-test-token")]
    public Task EmptyOrRejectedPatKeepsErrorVisibleWithoutSavingCredentials(string token) => _session.Dispatch(async () =>
    {
        using var fixture = new AgentSkillsSettingsTestFixture();
        const string clientId = "UNIGETUI_GITHUB_OAUTH_CLIENT_ID";
        string? previousClientId = Environment.GetEnvironmentVariable(clientId);
        var previousStore = GitHubTokenStore.TestStore;
        var previousApiHandler = GitHubApiClient.TestHandlerFactory;
        var previousAuthHandler = GitHubAuthService.TestHandlerFactory;
        try
        {
            Environment.SetEnvironmentVariable(clientId, null);
            string? storedToken = null;
            GitHubTokenStore.TestStore = (() => storedToken, value => { storedToken = value; return true; });
            List<Uri?> requests = [];
            GitHubApiClient.TestHandlerFactory = () => new RejectTokenHandler(requests);
            GitHubAuthService.TestHandlerFactory = GitHubApiClient.TestHandlerFactory;

            var manager = new GitHub();
            manager.Initialize();
            var page = new PackageManagerPage(manager);
            using var host = new AgentSkillsSettingsTestWindow(page, 970, height: 1450);
            T Named<T>(string name) where T : Control =>
                Assert.Single(page.GetVisualDescendants().OfType<T>(), control => control.Name == name);

            // Let the page finish loading its defaults before the settings sandbox is released.
            var panel = Assert.IsType<InstallOptionsPanel>(page.FindControl<ContentControl>("InstallOptionsHolder")!.Content);
            var options = Assert.IsType<InstallOptionsPanelViewModel>(panel.DataContext);
            await AgentSkillsSettingsTestFixture.When(options, () => !options.IsLoading).WaitAsync(TimeSpan.FromSeconds(5));
            host.Pump();

            var input = Assert.Single(page.GetVisualDescendants().OfType<TextBox>(), box => box.PasswordChar != '\0');
            var submit = Named<Button>("GitHubPatSignIn");
            string? anonymousStatus = Named<TextBlock>("GitHubAuthStatus").Text;
            Assert.Equal("GitHubPatInput", input.Name);
            Assert.False(input.IsEffectivelyVisible);
            Assert.False(Named<Button>("GitHubDeviceSignIn").IsEffectivelyEnabled);
            host.Space(Named<Button>("GitHubPatToggle"));
            host.Pump();
            Assert.True(input.IsEffectivelyVisible);
            Assert.True(submit.IsEffectivelyEnabled);
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Name == "GitHubAuthError" && text.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(text.Text));
            if (token.Length > 0) host.EnterText(input, token);
            host.Space(submit);
            await AgentSkillsSettingsTestFixture.When(submit, () => submit.IsEffectivelyEnabled).WaitAsync(TimeSpan.FromSeconds(5));
            host.Pump();

            var error = Named<TextBlock>("GitHubAuthError");
            Assert.True(error.IsEffectivelyVisible);
            Assert.False(string.IsNullOrWhiteSpace(error.Text));
            Assert.NotEqual(anonymousStatus, error.Text);
            Assert.True(submit.IsEffectivelyEnabled);
            Assert.True(string.IsNullOrEmpty(input.Text));
            Assert.Equal(GitHubAuthMode.Anonymous, GitHubAuthService.GetConfiguredMode());
            Assert.True(string.IsNullOrEmpty(GitHubAuthService.GetStoredLogin()));
            Assert.Null(storedToken);
            if (token.Length == 0)
                Assert.Empty(requests);
            else
            {
                Assert.Equal(new Uri("https://api.github.com/user"), Assert.Single(requests));
                Assert.DoesNotContain(token, error.Text);
            }
            return true;
        }
        finally
        {
            GitHubAuthService.TestHandlerFactory = previousAuthHandler;
            GitHubApiClient.TestHandlerFactory = previousApiHandler;
            GitHubTokenStore.TestStore = previousStore;
            Environment.SetEnvironmentVariable(clientId, previousClientId);
        }
    }, CancellationToken.None);

    private sealed class RejectTokenHandler(List<Uri?> requests) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add(request.RequestUri);
            await Task.Yield();
            return new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"message":"Bad credentials"}"""),
            };
        }
    }
}
#endif
