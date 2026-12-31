using UniGetUI.Core.Logging;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.PackageLoader
{
    public class InstalledPackagesLoader : AbstractPackageLoader
    {
        public static InstalledPackagesLoader Instance = null!;

        public InstalledPackagesLoader(IReadOnlyList<IPackageManager> managers)
            : base(
                managers,
                identifier: "INSTALLED_PACKAGES",
                AllowMultiplePackageVersions: true,
                DisableReload: false,
                CheckedBydefault: false,
                RequiresInternet: true
            )
        {
            Instance = this;
        }

        protected override bool DistinguishReportedScopes => true;

        protected override Task<bool> IsPackageValid(IPackage package)
        {
            if (!IsWinGetVirtualArpPackage(package))
                return Task.FromResult(true);
            var candidate = (ArpInstalledEntry)package.InstalledEntry!;
            return Task.FromResult(
                !Packages.Any(existing =>
                    IsGitHubArpPackage(existing)
                    && SameArpEntry((ArpInstalledEntry)existing.InstalledEntry!, candidate)));
        }

        protected override Task OnPackagesLoadedAsync()
        {
            RemoveSupersededLocalArpPackages();
            return Task.CompletedTask;
        }

        /// <summary>
        /// WinGet's Local PC virtual source lists raw Apps and Features entries. When a GitHub
        /// Releases receipt already represents the same ARP entry, the GitHub row is the managed
        /// one (it can check for updates and keep the receipt in sync), so the Local PC duplicate
        /// is hidden. A Local PC row stays visible whenever no GitHub row claims it, for example
        /// when the GitHub manager is disabled or its listing failed.
        /// </summary>
        internal static IReadOnlyList<IPackage> FindSupersededLocalArpPackages(IEnumerable<IPackage> packages)
        {
            var list = packages as IReadOnlyList<IPackage> ?? packages.ToArray();
            var claimed = list
                .Where(IsGitHubArpPackage)
                .Select(package => (ArpInstalledEntry)package.InstalledEntry!)
                .ToArray();
            if (claimed.Length == 0)
                return [];
            return list
                .Where(package => IsWinGetVirtualArpPackage(package)
                    && claimed.Any(entry => SameArpEntry(entry, (ArpInstalledEntry)package.InstalledEntry!)))
                .ToArray();
        }

        private void RemoveSupersededLocalArpPackages()
        {
            var superseded = FindSupersededLocalArpPackages(Packages);
            if (superseded.Count == 0)
                return;
            var removed = new List<IPackage>();
            foreach (IPackage duplicate in superseded)
            {
                if (PackageReference.Remove(HashPackage(duplicate), out IPackage? stored))
                    removed.Add(stored);
            }
            if (removed.Count > 0)
            {
                Logger.Info(
                    $"Hid {removed.Count} Local PC ARP row(s) already represented by a GitHub Releases package.");
                InvokePackagesChangedEvent(true, [], removed);
            }
        }

        private static bool IsGitHubArpPackage(IPackage package) =>
            string.Equals(package.Manager.Id, "github", StringComparison.OrdinalIgnoreCase)
            && package.InstalledEntry is ArpInstalledEntry;

        private static bool IsWinGetVirtualArpPackage(IPackage package) =>
            string.Equals(package.Manager.Id, "winget", StringComparison.OrdinalIgnoreCase)
            && package.Source.IsVirtualManager
            && package.InstalledEntry is ArpInstalledEntry;

        private static bool SameArpEntry(ArpInstalledEntry left, ArpInstalledEntry right) =>
            left.Hive == right.Hive
            && left.View == right.View
            && string.Equals(left.Key, right.Key, StringComparison.OrdinalIgnoreCase);

        protected override IReadOnlyList<IPackage> LoadPackagesFromManager(IPackageManager manager)
        {
            return manager.GetInstalledPackages();
        }

        protected override IReadOnlyList<IPackage> LoadPackagesFromManager(
            IPackageManager manager,
            out bool failed
        )
        {
            return manager.GetInstalledPackages(out failed);
        }

        protected override IReadOnlyList<IPackage> ListPackagesFromManager(
            IPackageManager manager,
            out ListingFailureKind failure
        )
        {
            return manager.ListInstalledPackages(out failure);
        }

        protected override async Task WhenAddingPackage(IPackage package)
        {
            if (await package.HasUpdatesIgnoredAsync(version: "*"))
            {
                package.Tag = PackageTag.Pinned;
            }
            else if (package.GetUpgradablePackage() is not null)
            {
                package.Tag = PackageTag.IsUpgradable;
            }

            package.GetAvailablePackage()?.SetTag(PackageTag.AlreadyInstalled);
        }

        public async Task ReloadPackagesSilently()
        {
            TaskCompletionSource? completion = BeginExternalLoad();
            if (completion is null)
            {
                Logger.Debug($"[{this.GetType()}] Packages are already being loaded!!!");
                return;
            }

            try
            {
                InvokeStartedLoadingEvent();

                List<Task<IReadOnlyList<IPackage>>> tasks = [];

                foreach (IPackageManager manager in Managers)
                {
                    if (manager.IsEnabled() && manager.Status.Found)
                    {
                        Task<IReadOnlyList<IPackage>> task = Task.Run(() =>
                            LoadPackagesFromManager(manager)
                        );
                        tasks.Add(task);
                    }
                }

                while (tasks.Count > 0)
                {
                    foreach (Task<IReadOnlyList<IPackage>> task in tasks.ToArray())
                    {
                        if (!task.IsCompleted)
                        {
                            await Task.Delay(100);
                        }

                        if (task.IsCompleted)
                        {
                            if (task.IsCompletedSuccessfully)
                            {
                                var toAdd = new List<IPackage>();
                                foreach (IPackage package in task.Result)
                                {
                                    if (Contains(package) || !await IsPackageValid(package))
                                    {
                                        continue;
                                    }

                                    Logger.ImportantInfo(
                                        $"Adding missing package {package.Id} to installed packages list"
                                    );
                                    toAdd.Add(package);
                                    await AddPackage(package);
                                }

                                InvokePackagesChangedEvent(true, toAdd, []);
                            }

                            tasks.Remove(task);
                        }
                    }
                }

                RemoveSupersededLocalArpPackages();
                EndExternalLoad(completion);
                InvokeFinishedLoadingEvent();
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                EndExternalLoad(completion);
            }
        }
    }
}
