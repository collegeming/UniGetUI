using UniGetUI.PackageEngine.Classes.Manager.Providers;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.Managers.GitHubManager;

internal sealed class GitHubSourceHelper : ReadOnlySourceHelper
{
    public GitHubSourceHelper(GitHub manager)
        : base(manager, "GitHub Releases are read from github.com; custom sources are not supported.")
    { }

    protected override IReadOnlyList<IManagerSource> GetSources_UnSafe() =>
        [Manager.Properties.DefaultSource];
}
