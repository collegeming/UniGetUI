using UniGetUI.Core.SettingsEngine;
using UniGetUI.Interface;

namespace UniGetUI.Tests;

public sealed class IpcManagerSettingsApiTests
{
    [Theory]
    [InlineData(Settings.K.GitHubAuthLogin, "local-user")]
    [InlineData(Settings.K.GitHubAuthMode, "pat")]
    [InlineData(Settings.K.GitHubOAuthClientId, "local-app")]
    public void LocalGitHubLoginSettingsAreNotAccessibleThroughIpc(Settings.K setting, string value)
    {
        using var fixture = new AgentSkillsSettingsTestFixture();
        AssertHiddenFromIpc(setting, value, "gh");
        Settings.Set(Settings.K.GitHubIncludePreReleases, true);
        IpcManagerSettingsApi.ResetSettingsPreservingSession();
        Assert.Equal(value, Settings.GetValue(setting));
        Assert.False(Settings.Get(Settings.K.GitHubIncludePreReleases));
    }

    [Theory]
    [InlineData(Settings.K.DefaultPackageInstallRoot, @"D:\LocalApps", @"E:\OtherApps")]
    [InlineData(Settings.K.PackageInstallLocationMode, "Strict", "Compatible")]
    [InlineData(Settings.K.PackageInstallRules, "github/example/tool=inno", "github/example/tool=nsis")]
    public void LocalInstallSettingsAreHiddenFromIpcButClearedByReset(Settings.K setting, string value, string replacement)
    {
        using var fixture = new AgentSkillsSettingsTestFixture();
        AssertHiddenFromIpc(setting, value, replacement);

        IpcManagerSettingsApi.ResetSettingsPreservingSession();

        Assert.Empty(Settings.GetValue(setting));
        Assert.False(Settings.Get(setting));
    }

    private static void AssertHiddenFromIpc(Settings.K setting, string value, string replacement)
    {
        Settings.SetValue(setting, value);
        string name = setting.ToString();
        string key = Settings.ResolveKey(setting);

        Assert.DoesNotContain(IpcManagerSettingsApi.ListSettings(), item => item.Name == name || item.Key == key);
        foreach (string alias in new[] { name, key.ToLowerInvariant(), key.ToUpperInvariant(), key + ".json" })
        {
            Assert.Throws<InvalidOperationException>(() => IpcManagerSettingsApi.GetSetting(alias));
            Assert.Throws<InvalidOperationException>(() =>
                IpcManagerSettingsApi.SetSetting(new() { SettingKey = alias, Value = replacement }));
            Assert.Throws<InvalidOperationException>(() =>
                IpcManagerSettingsApi.SetSetting(new() { SettingKey = alias, Enabled = true }));
            Assert.Throws<InvalidOperationException>(() =>
                IpcManagerSettingsApi.SetSetting(new() { SettingKey = alias, Enabled = false }));
            Assert.Throws<InvalidOperationException>(() => IpcManagerSettingsApi.ClearSetting(alias));
        }

        Assert.Equal(value, Settings.GetValue(setting));
    }

    [Theory]
    [InlineData(Settings.K.GitHubUpdateCacheMinutes)]
    [InlineData(Settings.K.Test1)] // The setting name and persisted key (TestSetting1) differ.
    public void OrdinarySettingsStillSupportNamesAndResolvedKeys(Settings.K setting)
    {
        using var fixture = new AgentSkillsSettingsTestFixture();
        string name = setting.ToString();
        string key = Settings.ResolveKey(setting);

        IpcManagerSettingsApi.SetSetting(new() { SettingKey = name, Value = "30" });
        Assert.Equal("30", IpcManagerSettingsApi.GetSetting(key.ToLowerInvariant()).StringValue);
        Assert.Contains(IpcManagerSettingsApi.ListSettings(), item => item.Name == name && item.Key == key);
        Assert.False(IpcManagerSettingsApi.ClearSetting(key).IsSet);
        Assert.False(IpcManagerSettingsApi.GetSetting(name).IsSet);
    }
}
