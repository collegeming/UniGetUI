using System.Text;
using System.Text.RegularExpressions;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using Architecture = UniGetUI.PackageEngine.Enums.Architecture;

namespace UniGetUI.PackageEngine.Managers.ChocolateyManager;

internal sealed partial class ChocolateyPkgOperationHelper : BasePkgOperationHelper
{
    [GeneratedRegex(@"\bupgraded (\d+)/\d+ packages", RegexOptions.IgnoreCase)]
    private static partial Regex UpgradeSummary();

    [GeneratedRegex(@"^\s*(\S+) v(\S+) is the latest version available", RegexOptions.IgnoreCase)]
    private static partial Regex LatestVersionAvailable();

    private enum NoOpUpdate
    {
        None,
        AlreadyCurrent,
        NotUpgraded,
    }

    private static bool UpgradedNothing(IReadOnlyList<string> processOutput)
    {
        for (int i = processOutput.Count - 1; i >= 0; i--)
        {
            Match match = UpgradeSummary().Match(processOutput[i]);
            if (match.Success)
                return int.TryParse(match.Groups[1].Value, out int upgraded) && upgraded == 0;
        }

        return false;
    }

    private static string? LatestAvailableVersion(IPackage package, IReadOnlyList<string> processOutput)
    {
        for (int i = processOutput.Count - 1; i >= 0; i--)
        {
            Match match = LatestVersionAvailable().Match(processOutput[i]);
            if (match.Success && match.Groups[1].Value.Equals(package.Id, StringComparison.OrdinalIgnoreCase))
                return match.Groups[2].Value;
        }

        return null;
    }

    private static string? UpdateTarget(IPackage package, InstallOptions? options)
    {
        if (options?.WithoutSavedVersion().Version is { Length: > 0 } requested)
            return requested;

        return package.IsUpgradable && package.NewVersionString.Length > 0 ? package.NewVersionString : null;
    }

    private static bool Reaches(IPackage package, string latest, string target) =>
        package.Manager.CompareVersions(latest, target) is int comparison
            ? comparison >= 0
            : latest.Equals(target, StringComparison.OrdinalIgnoreCase);

    private static NoOpUpdate ClassifyNoOpUpdate(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options
    )
    {
        if (returnCode is not 0 || operation is not OperationType.Update || !UpgradedNothing(processOutput))
            return NoOpUpdate.None;

        if (LatestAvailableVersion(package, processOutput) is not { } latest)
            return NoOpUpdate.NotUpgraded;

        return UpdateTarget(package, options) is not { } target || Reaches(package, latest, target)
            ? NoOpUpdate.AlreadyCurrent
            : NoOpUpdate.NotUpgraded;
    }

    public ChocolateyPkgOperationHelper(Chocolatey manager)
        : base(manager) { }

    internal static Func<IPackageManager, string?> FindChocolateyRoot { get; set; } =
        manager =>
            Chocolatey.RootFolder(
                manager.Status?.ExecutablePath,
                Environment.GetEnvironmentVariable("ChocolateyInstall")
            );

    internal static Func<string, bool> CanWriteTo { get; set; } = ProbeWriteAccess;

    internal static Func<bool> ProcessIsElevated { get; set; } = CoreTools.IsAdministrator;

    public override bool AppliesElevationRequirementsWhenQueued => true;

    public override void ApplyElevationRequirements(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        if (
            package.OverridenOptions.RunAsAdministrator is not null
            || options.RunAsAdministrator
            || Settings.Get(Settings.K.ProhibitElevation)
            || (Settings.Get(Settings.K.UseAgentBroker) && !package.Source.IsVirtualManager)
        )
            return;

        try
        {
            if (ProcessIsElevated() || FindChocolateyRoot(Manager) is not { } root)
                return;

            string folder = Directory.Exists($@"{root}\lib") ? $@"{root}\lib" : $@"{root}\";
            if (!Directory.Exists(folder) || CanWriteTo(folder))
                return;

            Logger.Info(
                $"Chocolatey cannot write to {folder} without administrator rights; "
                    + $"running the {operation} of {package.Id} elevated"
            );
            package.OverridenOptions.RunAsAdministrator = true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not check whether Chocolatey needs administrator rights: {ex.Message}");
        }
    }

    internal static bool ProbeWriteAccess(string folder)
    {
        try
        {
            using FileStream probe = new(
                Path.Join(folder, $".unigetui-write-probe-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose
            );
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation
    ) => _getOperationParameters(package, options, operation, standalone: false);

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        bool standalone
    )
    {
        if (!standalone)
            ApplyElevationRequirements(package, options, operation);

        List<string> parameters =
        [
            operation switch
            {
                OperationType.Install => Manager.Properties.InstallVerb,
                OperationType.Update => Manager.Properties.UpdateVerb,
                OperationType.Uninstall => Manager.Properties.UninstallVerb,
                _ => throw new InvalidDataException("Invalid package operation"),
            },
        ];
        parameters.AddRange([package.Id, "-y"]);

        if (options.InteractiveInstallation)
            parameters.Add("--notsilent");

        if (operation is OperationType.Install or OperationType.Update)
        {
            parameters.Add("--no-progress");

            if (options.Architecture == Architecture.x86)
                parameters.Add("--forcex86");

            if (options.PreRelease)
                parameters.Add("--prerelease");

            if (options.SkipHashCheck)
                parameters.AddRange(["--ignore-checksums", "--force"]);

            if (options.Version != "")
                parameters.AddRange(
                    [
                        CoreTools.EscapeCommandLineArgument($"--version={options.Version}"),
                        "--allow-downgrade",
                    ]
                );
        }

        parameters.Add(Chocolatey.GetProxyArgument());

        // A reinstall-on-update also uses the install verb, but must not retarget an existing app.
        if (operation is OperationType.Install && !package.IsUpgradable && options.CustomInstallLocation.Length != 0
            && InstallDirectoryPolicy.GetRule(package) is { Length: > 0 } rule)
        {
            string target = InstallDirectoryPolicy.ValidateTarget(options.CustomInstallLocation);
            // NSIS consumes everything after /D=, including spaces. Only the outer choco argument is quoted.
            string native = rule switch
            {
                "inno" => $"/DIR=\"{target}\"",
                "nsis" => $"/D={target}",
                "msi:INSTALLDIR" or "msi:INSTALLFOLDER" or "msi:APPLICATIONFOLDER" or "msi:APPDIR" or "msi:TARGETDIR"
                    => $"{rule[4..]}=\"{target}\"",
                _ => throw new InvalidDataException("Invalid Chocolatey install rule."),
            };
            if (!HasMatchingArguments(options.CustomParameters_Install, native))
            {
                parameters.Add("--install-arguments");
                parameters.Add(standalone
                    ? "'" + CoreTools.EscapePowerShellSingleQuotedContent(native.Replace("\"", "\"\"")) + "'"
                    : CoreTools.EscapeCommandLineArgument(native));
            }
        }

        parameters.AddRange(
            operation switch
            {
                OperationType.Update => options.CustomParameters_Update,
                OperationType.Uninstall => options.CustomParameters_Uninstall,
                _ => options.CustomParameters_Install,
            }
        );

        return parameters;
    }

    private static InvalidOperationException ConflictingArguments() => new(CoreTools.Translate(
        "Chocolatey install arguments conflict with the requested installation folder. Check the custom install parameters."
    ));

    [GeneratedRegex(@"(?:^|[\s='"":])(?:/D(?:IR)?|INSTALLDIR|INSTALLFOLDER|APPLICATIONFOLDER|APPDIR|TARGETDIR)\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NativeLocation();

    private static bool SameNativeArgument(string value, string native)
    {
        // NSIS /D and public MSI properties are case-sensitive; Windows paths are not.
        if (!native.StartsWith("/DIR=", StringComparison.Ordinal)
            && !value.StartsWith(native[..(native.IndexOf('=') + 1)], StringComparison.Ordinal))
            return false;
        return value.Equals(native, StringComparison.OrdinalIgnoreCase)
            || (!native.Contains(' ') && value.Equals(native.Replace("\"", ""), StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasMatchingArguments(List<string> parameters, string native)
    {
        if (parameters.Count == 0)
            return false;

        bool found = false;
        using var arguments = CustomArguments(string.Join(' ', parameters)).GetEnumerator();
        while (arguments.MoveNext())
        {
            string argument = arguments.Current.Trim('\'');
            int separator = argument.IndexOfAny(['=', ':']);
            string name = separator < 0 ? argument : argument[..separator];
            if (name.StartsWith('-') || name.StartsWith('/'))
            {
                switch (name.TrimStart('-', '/').Replace("-", "").ToLowerInvariant())
                {
                    case "ia" or "installargs" or "installarguments":
                        string value = separator >= 0 ? argument[(separator + 1)..]
                            : arguments.MoveNext() ? arguments.Current : throw ConflictingArguments();
                        if (found || !SameNativeArgument(value.Trim('\''), native))
                            throw ConflictingArguments();
                        found = true;
                        continue;
                    // Never override package defaults or send a single package's target to dependencies.
                    case "dir" or "directory" or "installdir" or "installdirectory" or "installargumentssensitive":
                    case "o" or "override" or "overrideargs" or "overridearguments":
                    case "argsglobal" or "installargsglobal" or "applyargstodependencies" or "applyinstallargumentstodependencies":
                        throw ConflictingArguments();
                }
            }
            if (NativeLocation().IsMatch(argument))
                throw ConflictingArguments();
        }
        return found;
    }

    // The options editor splits even quoted values at spaces. Read the joined Windows command line,
    // including escaped quotes, without changing the saved arguments or guessing at an unmatched quote.
    private static IEnumerable<string> CustomArguments(string command)
    {
        StringBuilder argument = new();
        bool quoted = false;
        bool started = false;
        for (int i = 0; i < command.Length; i++)
        {
            if (!quoted && char.IsWhiteSpace(command[i]))
            {
                if (started)
                    yield return argument.ToString();
                argument.Clear();
                started = false;
                continue;
            }
            started = true;
            if (command[i] == '"')
            {
                int slashes = 0;
                while (slashes < i && command[i - slashes - 1] == '\\')
                    slashes++;
                argument.Length -= (slashes + 1) / 2;
                if (slashes % 2 != 0)
                    argument.Append('"');
                else if (quoted && i + 1 < command.Length && command[i + 1] == '"')
                {
                    argument.Append('"');
                    i++;
                }
                else
                    quoted = !quoted;
            }
            else
                argument.Append(command[i]);
        }
        if (quoted)
            throw ConflictingArguments();
        if (started)
            yield return argument.ToString();
    }

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode
    ) => _getOperationResult(package, operation, processOutput, returnCode, null);

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options
    )
    {
        if (returnCode is 3010 or 1641)
        {
            return OperationVeredict.RestartRequired;
        }

        switch (ClassifyNoOpUpdate(package, operation, processOutput, returnCode, options))
        {
            case NoOpUpdate.AlreadyCurrent:
                return OperationVeredict.Success;
            case NoOpUpdate.NotUpgraded:
                return OperationVeredict.Failure;
        }

        if (returnCode is 1614 or 1605 or 0)
        {
            return OperationVeredict.Success;
        }

        string output_string = string.Join("\n", processOutput);
        if (
            package.OverridenOptions.RunAsAdministrator != true
            && !Settings.Get(Settings.K.ProhibitElevation)
            && (
                output_string.Contains("Run as administrator")
                || output_string.Contains("The requested operation requires elevation")
                || output_string.Contains("Access to the path")
                || output_string.Contains("Access denied")
                || output_string.Contains("is denied")
                || output_string.Contains(
                    "WARNING: Unable to create shortcut. Error captured was Unable to save shortcut"
                )
                || output_string.Contains("access denied")
                || output_string.Contains("requires Administrative permissions")
                || output_string.Contains("run from elevated prompt")
            )
        )
        {
            package.OverridenOptions.RunAsAdministrator = true;
            return OperationVeredict.AutoRetry;
        }

        return OperationVeredict.Failure;
    }

    public override string? GetFailureExplanation(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    )
    {
        if (ClassifyNoOpUpdate(package, operation, processOutput, returnCode, options) is not NoOpUpdate.NotUpgraded)
            return null;

        return LatestAvailableVersion(package, processOutput) is { } latest
            ? CoreTools.Translate(
                "Chocolatey did not update {0}: version {1} is the newest one its sources offer",
                package.Name,
                latest
            )
            : CoreTools.Translate(
                "Chocolatey did not update {0}. The package may be pinned, or its sources may offer no newer version",
                package.Name
            );
    }
}
