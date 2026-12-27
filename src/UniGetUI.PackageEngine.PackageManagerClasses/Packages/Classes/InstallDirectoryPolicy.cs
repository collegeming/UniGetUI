using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.PackageClasses;

public interface IScoopInstallRoot
{
    string GetAppsDirectory(IPackage package, InstallOptions options);
}

/// <summary>Resolve a location only for a new install. Never save an expanded machine path as a package preference.</summary>
public static class InstallDirectoryPolicy
{
    public static string Root => OperatingSystem.IsWindows() ? Settings.GetValue(Settings.K.DefaultPackageInstallRoot) : "";
    public static string Mode => Settings.GetValue(Settings.K.PackageInstallLocationMode) switch
    {
        "Strict" => "Strict",
        "Compatible" => "Compatible",
        _ => "Ask",
    };

    public static Func<string, CancellationToken, Task<bool>>? ConfirmFallback { get; set; }

    public static bool Supports(string managerId) => SourceFolder(managerId) is not null;

    public static bool AppliesTo(IPackage package, InstallOptions options)
    {
        if (!OperatingSystem.IsWindows() || package.Source.IsVirtualManager)
            return false;
        if (Root.Length > 0)
            return Supports(package.Manager.Id) || package.Manager is IScoopInstallRoot;
        // Retain WinGet's legacy behavior. Explicit GitHub and Chocolatey paths still require checks.
        return (package.Manager.Id is "github" or "chocolatey") && options.CustomInstallLocation.Length > 0;
    }

    private static string? SourceFolder(string managerId) => managerId.ToLowerInvariant() switch
    {
        "github" => "GitHub",
        "winget" => "WinGet",
        "chocolatey" => "Chocolatey",
        _ => null,
    };

    public static string ValidateAlias(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name != name.Trim()
            || name.EndsWith('.') || name.Contains('%') || name.Contains('~')
            || name.IndexOfAny(['/', '\\', ':', '"', '?', '*', '|', '<', '>']) >= 0
            || name.Any(char.IsControl) || CoreTools.MakeValidFileName(name) != name
            || IsDeviceName(name.Split('.')[0].TrimEnd()))
        {
            throw new InvalidDataException(CoreTools.Translate("Use a single valid folder name, not a path or a Windows device name."));
        }
        return name;
    }

    private static bool IsDeviceName(string value)
    {
        string name = value.ToUpperInvariant();
        return name is "CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$"
            || (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal))
                && "0123456789¹²³".Contains(name[3]));
    }

    public static string ValidateRoot(string path) => ValidateTarget(path);

    public static string ValidateTarget(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            throw InvalidPath();

        string normalized = path.Replace('/', '\\').TrimEnd('\\');
        if (normalized.Length < 4 || !char.IsAsciiLetter(normalized[0]) || normalized[1..3] != @":\"
            || normalized.Length > 259)
            throw InvalidPath();

        foreach (string component in normalized[3..].Split('\\'))
            ValidateAlias(component);

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length != 0 && (normalized.Equals(windows, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase)))
            throw InvalidPath();

        try
        {
            var drive = new DriveInfo(normalized[..3]);
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram) || !drive.IsReady)
                throw InvalidPath();
            // Reject junctions and symlinks, including a link above a not-yet-created destination.
            for (DirectoryInfo? part = new(normalized); part is not null; part = part.Parent)
            {
                try
                {
                    var attributes = File.GetAttributes(part.FullName);
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                        throw InvalidPath();
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw InvalidPath();
        }
        return normalized;
    }

    private static InvalidDataException InvalidPath() => new(CoreTools.Translate(
        "Choose an absolute folder on a local drive, outside Windows. Drive roots, files and linked folders are not allowed."));

    public static string Preview(IPackage package, InstallOptions options)
    {
        string root = Root;
        if (root.Length == 0)
        {
            return AppliesTo(package, options) ? ValidateTarget(options.CustomInstallLocation) : options.CustomInstallLocation;
        }
        if (package.Manager is IScoopInstallRoot)
        {
            string? scope = package.OverridenOptions.Scope ?? options.InstallationScope;
            bool global = scope?.ToLowerInvariant() is "global" or "machine"
                || options.CustomParameters_Install.Any(a => a.ToLowerInvariant() is "-g" or "--global");
            string folder = global ? "ScoopGlobal" : "Scoop";
            return ValidateTarget(Path.Combine(ValidateRoot(root), folder, "apps", ValidateAlias(package.Id)));
        }
        if (SourceFolder(package.Manager.Id) is not { } source)
            return options.CustomInstallLocation;
        if (options.CustomInstallLocation.Length != 0
            && (options.CustomInstallLocationIsExplicit || options.InstallFolderAlias.Length == 0))
            return ValidateTarget(options.CustomInstallLocation);

        string name = options.InstallFolderAlias;
        if (name.Length == 0)
        {
            name = CoreTools.MakeValidFileName(package.Name.Replace("%", "").Trim());
            if (name is "" or "_")
                name = CoreTools.MakeValidFileName(package.Id.Replace("%", ""));
        }
        return ValidateTarget(Path.Combine(ValidateRoot(root), source, ValidateAlias(name)));
    }

    public static void ValidateRules(string text) => ParseRules(text);

    private static Dictionary<string, string> ParseRules(string text)
    {
        Dictionary<string, string> rules = new(StringComparer.OrdinalIgnoreCase);
        int lineNumber = 0;
        foreach (string raw in text.Split('\n'))
        {
            lineNumber++;
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            int separator = line.IndexOf('=');
            string key = separator > 0 ? line[..separator].Trim() : "";
            string rule = line[(separator + 1)..].Trim();
            string[] parts = key.Split('/');
            bool validId = parts[0].ToLowerInvariant() switch
            {
                "github" => parts.Length == 3,
                "chocolatey" => parts.Length == 2,
                _ => false,
            };
            if (!validId || parts.Any(p => p is "" or "." or ".." || p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
                || rule is not ("inno" or "nsis" or "msi:INSTALLDIR" or "msi:INSTALLFOLDER" or "msi:APPLICATIONFOLDER" or "msi:APPDIR" or "msi:TARGETDIR")
                || !rules.TryAdd(key, rule))
                throw new InvalidDataException(CoreTools.Translate("Invalid or duplicate installation rule on line {0}.", lineNumber));
        }
        return rules;
    }

    public static string GetRule(IPackage package)
    {
        var rules = ParseRules(Settings.GetValue(Settings.K.PackageInstallRules));
        return rules.GetValueOrDefault($"{package.Manager.Id}/{package.Id}", "");
    }

    public static async Task<bool> AllowFallbackAsync(IPackage package, InstallOptions options, string reason, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Mode switch
        {
            "Compatible" => true,
            "Ask" when ConfirmFallback is { } ask => await ask(CoreTools.Translate(
                "{0} cannot use the requested installation folder ({1}). {2} Continue with the default location?",
                package.Name, options.CustomInstallLocation, reason), cancellationToken),
            _ => false,
        };
    }

    private static string ComparisonPath(string path) => path.Replace('/', '\\').TrimEnd('\\');

    public static bool SameLocation(string expected, string actual) => string.Equals(
        ComparisonPath(expected), ComparisonPath(actual), StringComparison.OrdinalIgnoreCase);

    public static bool Overlap(string first, string second)
    {
        string left = ComparisonPath(first);
        string right = ComparisonPath(second);
        if (left.Length == 0 || right.Length == 0)
            return false;
        if (left.Length > right.Length)
            (left, right) = (right, left);
        return right.StartsWith(left, StringComparison.OrdinalIgnoreCase)
            && (right.Length == left.Length || right[left.Length] == '\\');
    }

    public static string? CheckEmptyFolder(string target)
    {
        try
        {
            if (!Directory.EnumerateFileSystemEntries(target).Any())
                return null;
            return CoreTools.Translate("The installation folder is not empty: {0}. Choose another folder name.", target);
        }
        catch (DirectoryNotFoundException)
        {
            // New package folders are normally created by the installer.
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return CoreTools.Translate("Cannot inspect the installation folder: {0}.", target);
        }
    }

    public static string DescribeResult(string requested, string? actual) => string.IsNullOrWhiteSpace(actual)
        ? CoreTools.Translate("Requested folder: {0}. The actual installation folder could not be verified.", requested)
        : SameLocation(requested, actual)
            ? CoreTools.Translate("Installation folder verified: {0}", actual)
            : CoreTools.Translate("Requested folder: {0}. Actual installation folder: {1}.", requested, actual);
}
