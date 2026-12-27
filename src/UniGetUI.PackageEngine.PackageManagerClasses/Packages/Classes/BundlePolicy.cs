using System.Text.Json.Nodes;
using UniGetUI.Core.Data;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager.Classes;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.PackageClasses;

public static class BundlePolicy
{
    public const string LatestStable = "latest-stable";
    public const string PinCurrent = "pin-current";

    public static async Task<string> ExportAsync(
        IReadOnlyList<IPackage> packages,
        bool? keepAbsoluteDirectories = null,
        string? versionMode = null
    )
    {
        if (versionMode is not (null or "" or "preserve" or LatestStable or PinCurrent))
            throw new InvalidDataException($"Unsupported bundle version mode: {versionMode}");

        bool portable = !(keepAbsoluteDirectories ?? (InstallDirectoryPolicy.Root.Length == 0));
        var bundle = new SerializableBundle();
        foreach (var package in packages.OrderBy(p => p.Id, StringComparer.Ordinal)
                     .ThenBy(p => p.Name, StringComparer.Ordinal)
                     .ThenByDescending(p => p.NormalizedVersion))
        {
            if (package is not Package || package.Source.IsVirtualManager)
            {
                bundle.incompatible_packages.Add(package.AsSerializable_Incompatible());
                continue;
            }

            // Both native packages (backups) and bundle rows serialize to detached options.
            var raw = await package.AsSerializableAsync();
            var options = raw.InstallationOptions;
            if (portable && InstallDirectoryPolicy.Supports(package.Manager.Id))
            {
                MakePortable(options);
                if (options.InstallFolderAlias.Length > 0)
                    InstallDirectoryPolicy.ValidateAlias(options.InstallFolderAlias);
            }

            if (versionMode == LatestStable)
            {
                options.BundleVersionMode = LatestStable;
                options.Version = "";
                options.PreRelease = false;
            }
            else if (versionMode == PinCurrent)
            {
                // Pin the version recorded in the bundle, not a stale version left in the options editor.
                options.Version = RequireConcreteVersion(raw.Version, package.Id);
                options.BundleVersionMode = PinCurrent;
            }
            bundle.packages.Add(raw);
        }
        return bundle.AsJsonString();
    }

    internal static string RequireConcreteVersion(string version, string id)
    {
        version = version.Trim();
        if (version.Length == 0 || version.Equals("Latest", StringComparison.OrdinalIgnoreCase)
            || version.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || version == CoreTools.Translate("Latest") || version == CoreTools.Translate("Unknown"))
            throw new InvalidDataException(CoreTools.Translate("No current version is available for {0}.", id));
        return version;
    }

    private static void MakePortable(InstallOptions options)
    {
        string location = options.CustomInstallLocation;
        options.CustomInstallLocation = "";
        // An inactive, previously typed path must not become an active alias.
        if (!options.OverridesNextLevelOpts || location.Length == 0)
            return;

        // Windows paths can be opened on another OS. Never resolve them on the importing device.
        string path = location.Replace('\\', '/').TrimEnd('/');
        string leaf = path[(path.LastIndexOf('/') + 1)..];
        try
        {
            options.InstallFolderAlias = InstallDirectoryPolicy.ValidateAlias(leaf);
        }
        catch (InvalidDataException)
        {
            // A drive root, reserved name, or template has no usable leaf. Let the policy name it.
            options.InstallFolderAlias = "";
        }
    }

    public static async Task<SerializableBundle> ParseAsync(string content, BundleFormatType format)
    {
        if (format == BundleFormatType.YAML)
            content = await SerializationHelpers.YAML_to_JSON(content);
        else if (format == BundleFormatType.XML)
            content = await SerializationHelpers.XML_to_JSON(content);

        return await Task.Run(() => new SerializableBundle(
            JsonNode.Parse(content) ?? throw new InvalidDataException("The bundle content could not be parsed.")
        ));
    }

    private static IPackageManager? ResolveManager(string name, IReadOnlyList<IPackageManager> managers) =>
        managers.FirstOrDefault(m => m.Id.Equals(name, StringComparison.OrdinalIgnoreCase)
            || m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            || m.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static bool HasAbsoluteDirectory(SerializablePackage raw, IReadOnlyList<IPackageManager> managers)
    {
        string path = raw.InstallationOptions.CustomInstallLocation;
        return raw.InstallationOptions.OverridesNextLevelOpts
            && (Path.IsPathRooted(path) || path.StartsWith('\\') || path is [_, ':', '/' or '\\', ..])
            && ResolveManager(raw.ManagerName, managers) is { } manager
            && InstallDirectoryPolicy.Supports(manager.Id);
    }

    public static (List<IPackage> Packages, BundleReport Report) Import(
        SerializableBundle bundle,
        IReadOnlyList<IPackageManager> managers,
        bool? keepAbsoluteDirectories = null
    )
    {
        var report = new BundleReport { IsEmpty = true };
        bool allowCli = BundleImportFilter.CliArgumentsAllowed();
        bool allowCommands = BundleImportFilter.PrePostCommandsAllowed();
        bool keep = keepAbsoluteDirectories ?? (InstallDirectoryPolicy.Root.Length == 0);
        List<IPackage> packages = [];
        foreach (var original in bundle.packages)
        {
            var raw = original.Copy();
            var manager = ResolveManager(raw.ManagerName, managers);
            var (sourceName, sourceStatus) = BundleImportFilter.ClassifySource(manager, raw.Source);
            raw.InstallationOptions = BundleImportFilter.Apply(
                ref report,
                new BundleReportSubject(raw.Id, raw.Name, manager?.DisplayName ?? raw.ManagerName, sourceName),
                raw.InstallationOptions, allowCli, allowCommands,
                manager?.CommandLineIsShellInterpreted ?? false, sourceName, sourceStatus
            );
            packages.Add(DeserializePackage(raw, managers, keep));
        }
        foreach (var raw in bundle.incompatible_packages)
            packages.Add(new InvalidImportedPackage(raw, InvalidImportedPackage.ResolveSource(raw, managers)));
        return (packages, report);
    }

    public static IPackage DeserializePackage(
        SerializablePackage raw,
        IReadOnlyList<IPackageManager> managers,
        bool? keepAbsoluteDirectories = null
    )
    {
        var manager = ResolveManager(raw.ManagerName, managers);
        var source = manager?.DefaultSource;
        if (manager?.Capabilities.SupportsCustomSources == true)
        {
            string name = raw.Source.Split(": ")[^1];
            source = manager.SourcesHelper?.Factory.GetSourceIfExists(name);
        }
        if (manager is null || source is null || source.IsVirtualManager)
        {
            var invalid = raw.GetInvalidEquivalent();
            return new InvalidImportedPackage(invalid, InvalidImportedPackage.ResolveSource(invalid, managers));
        }
        var imported = new ImportedPackage(raw, manager, source);
        bool keep = keepAbsoluteDirectories ?? (InstallDirectoryPolicy.Root.Length == 0);
        if (!keep && HasAbsoluteDirectory(raw, managers))
            MakePortable(imported.installation_options);
        return imported;
    }

    public static async Task<IReadOnlyList<BundleInstallEntry>> PreflightAsync(
        IReadOnlyList<IPackage> packages,
        bool includeInstalled = true,
        bool? elevated = null,
        bool? interactive = null,
        bool? noIntegrity = null
    )
    {
        List<BundleInstallEntry> plan = [];
        List<BundleInstallEntry> targets = [];
        foreach (var package in packages)
        {
            var entry = new BundleInstallEntry(package);
            plan.Add(entry);
            if (package is not ImportedPackage imported || package.Source.IsVirtualManager)
            {
                entry.Error = package is InvalidImportedPackage invalid && package.Source is NullSource
                    && invalid.AsSerializable_Incompatible().ManagerName is { Length: > 0 } name
                    ? CoreTools.Translate("Configure {0} in Package Managers before installing this package.", name)
                    : CoreTools.Translate("Unknown package source");
                continue;
            }
            if (!includeInstalled && package.Tag == PackageTag.AlreadyInstalled)
            {
                entry.SkipInstalled = true;
                continue;
            }

            var manager = package.Manager;
            if (!manager.IsEnabled() || (manager.Status.Probed && !manager.IsReady()))
            {
                entry.Error = CoreTools.Translate("Configure {0} in Package Managers before installing this package.", manager.DisplayName);
                continue;
            }
            if (manager.Capabilities.SupportsCustomSources && manager.SourcesHelper?.Factory is { } factory
                && (factory.IsPlaceholder(package.Source) || (manager.IsReady() && factory.GetSourceIfExists(package.Source.Name) is null)))
            {
                entry.Error = CoreTools.Translate("Unknown package source");
                continue;
            }

            try
            {
                entry.Options = await imported.LoadOptionsForInstallationAsync(imported, elevated, interactive, noIntegrity);
                bool managed = InstallDirectoryPolicy.AppliesTo(imported, entry.Options);
                // Reinstalls and upgrades retain their existing location, even if no version matched the bundle tag.
                if (managed && (package.Tag is PackageTag.AlreadyInstalled or PackageTag.IsUpgradable
                    || InstalledPackagesLoader.Instance?.GetEquivalentPackages(package).Count > 0))
                    continue;

                entry.TargetDirectory = InstallDirectoryPolicy.Preview(imported, entry.Options);
                if (!managed || entry.TargetDirectory.Length == 0)
                    continue;
                if (manager is not IScoopInstallRoot)
                    entry.Error = InstallDirectoryPolicy.CheckEmptyFolder(entry.TargetDirectory) ?? "";
                foreach (var other in targets)
                {
                    if (InstallDirectoryPolicy.Overlap(other.TargetDirectory, entry.TargetDirectory))
                        other.Error = entry.Error = CoreTools.Translate("Installation directories in this bundle overlap.");
                }
                targets.Add(entry);
            }
            catch (InvalidDataException ex)
            {
                entry.Error = ex.Message;
            }
        }
        return plan;
    }
}

public sealed class BundleInstallEntry(IPackage package)
{
    public IPackage Package { get; } = package;
    public InstallOptions? Options { get; internal set; }
    public string TargetDirectory { get; internal set; } = "";
    public string Error { get; internal set; } = "";
    public bool SkipInstalled { get; internal set; }
    public bool CanInstall => !SkipInstalled && Error.Length == 0 && Options is not null;
}
