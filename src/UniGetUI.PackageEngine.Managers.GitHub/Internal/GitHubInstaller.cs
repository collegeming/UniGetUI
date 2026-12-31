using System.Security.Cryptography;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

internal sealed record GitHubInstalledResult(OperationVeredict Verdict, InstallerMetadata? Metadata, ArpEntry? Entry);

internal sealed class GitHubInstallDirectory(IPackage package, InstallOptions options)
{
    public string Requested { get; } = InstallDirectoryPolicy.ValidateTarget(options.CustomInstallLocation);

    public static string ReinstallRefusal => CoreTools.Translate(
        "The installation folder of an existing GitHub package cannot be changed by reinstalling it. Use Update instead.");

    public async Task<InstallerDetails?> ApplyAsync(InstallerDetails details, Action<string> log, CancellationToken cancellationToken)
    {
        var kind = details.Kind;
        string rule = kind == InstallerKind.Msi ? InstallDirectoryPolicy.GetRule(package) : "";
        string? argument = kind switch
        {
            InstallerKind.Inno => $"/DIR=\"{Requested}\"",
            // NSIS consumes the rest of the command line, including spaces, without quotes.
            InstallerKind.Nsis => $"/D={Requested}",
            InstallerKind.Msi when rule is "msi:INSTALLDIR" or "msi:INSTALLFOLDER" or "msi:APPLICATIONFOLDER"
                or "msi:APPDIR" or "msi:TARGETDIR" => $"{rule[4..]}=\"{Requested}\"",
            _ => null,
        };
        if (argument is not null)
        {
            // The download may have taken long enough for a parent folder to become a junction.
            InstallDirectoryPolicy.ValidateTarget(Requested);
            if (InstallDirectoryPolicy.CheckEmptyFolder(Requested) is { } error)
            {
                log(error);
                return null;
            }
            return details with { InstallArguments = $"{InstallerKinds.InstallArguments(kind)} {argument}" };
        }
        if (!await AllowFallbackAsync(kind, log, cancellationToken).ConfigureAwait(false))
            return null;
        return details;
    }

    internal async Task<bool> AllowFallbackAsync(InstallerKind kind, Action<string> log, CancellationToken cancellationToken)
    {
        string reason = kind == InstallerKind.Msi
            ? CoreTools.Translate("This MSI has no trusted local rule for setting the installation folder.")
            : CoreTools.Translate("UniGetUI does not know how to set the installation folder for {0}.", InstallerKinds.Describe(kind));
        if (!await InstallDirectoryPolicy.AllowFallbackAsync(package, options, reason, cancellationToken).ConfigureAwait(false))
        {
            log(CoreTools.Translate("{0} Installation stopped because using the default folder was not allowed.", reason));
            return false;
        }
        if (InstallerKinds.InstallArguments(kind) is not null)
            log(CoreTools.Translate("{0} The installer will choose the installation folder.", reason));
        return true;
    }
}

internal static class GitHubInstaller
{
    public static string CreateStagingDirectory() => Directory.CreateTempSubdirectory("UniGetUI-github-").FullName;

    public static async Task<GitHubInstalledResult> InstallAsync(
        string staged,
        string expectedSha256,
        GitHubReceipt? receipt,
        Action<string> log,
        Action<OperationProgress> progress,
        CancellationToken cancellationToken,
        GitHubInstallDirectory? directory = null)
    {
        // The downloader closed its file. Recheck the bytes under a lock held through process exit.
        using var held = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read);
        string actual = Convert.ToHexStringLower(SHA256.HashData(held));
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(CoreTools.Translate("The staged GitHub installer does not match the expected SHA-256 digest."));

        // Only the installer was authenticated, not a local feed manifest beside it.
        string stem = Path.GetFileNameWithoutExtension(staged);
        InstallerMetadata metadata;
        if (InstallerFile.IsMsi(staged))
            metadata = InstallerFile.FromMsi(MsiDatabase.Read(staged), null, stem);
        else
        {
            var pe = PeReader.Read(held);
            if (directory is not null)
            {
                var kind = InstallerKinds.Detect(pe);
                // FromExe rejects unknown silent switches even when the default folder is allowed.
                if (InstallerKinds.InstallArguments(kind) is null
                    && !await directory.AllowFallbackAsync(kind, log, cancellationToken).ConfigureAwait(false))
                    return new(OperationVeredict.Failure, null, null);
            }
            metadata = InstallerFile.FromExe(pe, null, stem);
        }
        var before = ArpEntries.Read().ToArray();
        ArpEntry? original = receipt is null ? null : FindRegisteredEntry(before, receipt);
        if (receipt is not null && (original is null || !MatchesUpdate(receipt, original, metadata)))
        {
            log(CoreTools.Translate("The installer or installed product no longer matches the GitHub receipt for {0}. Update canceled.", receipt.PackageId));
            return new(OperationVeredict.Failure, metadata, null);
        }

        var details = metadata.Details;
        if (directory is not null)
        {
            // An Install may also target an unmanaged copy or one whose receipt was lost.
            if (receipt is not null || AlreadyInstalled(metadata, before))
            {
                log(GitHubInstallDirectory.ReinstallRefusal);
                return new(OperationVeredict.Failure, metadata, null);
            }
            if (await directory.ApplyAsync(details, log, cancellationToken).ConfigureAwait(false) is not { } configured)
                return new(OperationVeredict.Failure, metadata, null);
            details = configured;
        }

        var verdict = await WinInstallerRunner.InstallFileAsync(
            staged,
            metadata.Name,
            details,
            GitHub.AllowUnsigned ? InstallerSignaturePolicy.AllowUnsigned : InstallerSignaturePolicy.RequireTrusted,
            log,
            progress,
            cancellationToken,
            unsignedHint: CoreTools.Translate(
                "To install unsigned installers from GitHub Releases, turn on “Allow unsigned installers from GitHub Releases” in the GitHub Releases settings. Only do this for publishers you trust."),
            invalidHint: CoreTools.Translate(
                "Installers with an invalid or untrusted signature are always blocked.")).ConfigureAwait(false);
        if (verdict != OperationVeredict.Success)
            return new(verdict, metadata, null);

        var entry = FindInstalledEntry(metadata, original, before, ArpEntries.Read());
        string? expected = directory?.Requested ?? IPackage.NormalizeInstallLocation(original?.InstallLocation)
            ?? IPackage.NormalizeInstallLocation(receipt?.ActualInstallLocation)
            ?? IPackage.NormalizeInstallLocation(receipt?.RequestedInstallLocation);
        if (expected is not null)
            log(InstallDirectoryPolicy.DescribeResult(expected, IPackage.NormalizeInstallLocation(entry?.InstallLocation)));
        return new(verdict, metadata, entry);
    }

    internal static bool AlreadyInstalled(InstallerMetadata metadata, IReadOnlyList<ArpEntry> entries)
    {
        var details = metadata.Details;
        if (details.Kind != InstallerKind.Msi)
            return entries.Any(e => !e.WindowsInstaller && MatchesExeIdentity(e, metadata.Name, details.Publisher));
        return entries.Any(e => e.WindowsInstaller && InstallerDetails.Guid(e.Key) == details.ProductCode)
            || (details.UpgradeCode is { } upgrade && InstalledMatcher.RelatedProducts(upgrade).Count > 0);
    }

    internal static ArpEntry? FindRegisteredEntry(IReadOnlyList<ArpEntry> entries, GitHubReceipt receipt)
    {
        var entry = GitHub.FindArpEntry(entries, receipt);
        // A malformed MSI key would make the runner fall back to a registry command.
        if (entry is null || (entry.WindowsInstaller && InstallerDetails.Guid(entry.Key) is null))
            return null;
        // An EXE key can be reused by another product from the same publisher.
        if (!entry.WindowsInstaller)
            return MatchesExeIdentity(entry, receipt.DisplayName, receipt.Publisher) ? entry : null;
        return receipt.Publisher is null || SamePublisher(receipt.Publisher, entry.Publisher) ? entry : null;
    }

    internal static bool MatchesUpdate(GitHubReceipt receipt, ArpEntry original, InstallerMetadata metadata)
    {
        var target = metadata.Details;
        if ((target.Kind == InstallerKind.Msi) != original.WindowsInstaller
            || (InstallerKinds.Parse(receipt.InstallerKind) is { } kind && kind != target.Kind)
            || (target.Scope is not null && target.Scope != ScopeOf(original)))
            return false;
        if (receipt.UpgradeCode is not null)
            return target.Kind == InstallerKind.Msi && InstallerDetails.Guid(receipt.UpgradeCode) is { } upgrade
                && upgrade == InstallerDetails.Guid(target.UpgradeCode);

        // Older MSI receipts have only a product code. A major upgrade must still be related.
        if (target.Kind == InstallerKind.Msi)
            return InstallerDetails.Guid(original.Key) == target.ProductCode
                || (target.UpgradeCode is { } code && InstalledMatcher.RelatedProducts(code).Contains(original.Key, StringComparer.OrdinalIgnoreCase));
        return MatchesExeIdentity(original, metadata.Name, target.Publisher);
    }

    internal static ArpEntry? FindInstalledEntry(InstallerMetadata metadata, ArpEntry? original,
        IReadOnlyList<ArpEntry> before, IReadOnlyList<ArpEntry> after)
    {
        var details = metadata.Details;
        ArpEntry? match = null;
        foreach (var entry in after)
        {
            if (!IPackage.IsValidArpKey(entry.Key) || string.IsNullOrWhiteSpace(entry.Key)
                || (details.Scope is not null && details.Scope != ScopeOf(entry))
                || (original is not null && entry.PerMachine != original.PerMachine))
                continue;

            if (details.Kind == InstallerKind.Msi)
            {
                // Related products may include other editions or the old version. Bind only this MSI.
                if (!entry.WindowsInstaller || InstallerDetails.Guid(entry.Key) is not { } product || product != details.ProductCode)
                    continue;
            }
            else if (entry.WindowsInstaller || entry.Hidden || !MatchesExeIdentity(entry, metadata.Name, details.Publisher)
                || (original is not null && !SameKey(original, entry)))
            {
                continue;
            }

            // Only the verified original may predate the install. Its ARP version can lag the release tag.
            if (before.Any(old => SameKey(old, entry)) && (original is null || !SameKey(original, entry)))
                continue;
            if (match is not null || after.Count(other => SameKey(other, entry)) != 1)
                return null;
            match = entry;
        }
        return match;
    }

    private static bool SameKey(ArpEntry a, ArpEntry b) =>
        a.PerMachine == b.PerMachine && string.Equals(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesExeIdentity(ArpEntry entry, string? name, string? publisher) =>
        SamePublisher(entry.Publisher, publisher)
        && InstallerFile.CleanName(entry.DisplayName) is { } registeredName
        && string.Equals(registeredName, InstallerFile.CleanName(name), StringComparison.OrdinalIgnoreCase);

    private static bool SamePublisher(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static string ScopeOf(ArpEntry entry) => entry.PerMachine ? InstallerDetails.MachineScope : InstallerDetails.UserScope;

    public static Task<OperationVeredict> UninstallAsync(string name, GitHubReceipt receipt, ArpEntry entry,
        Action<string> log, Action<OperationProgress> progress)
    {
        var details = InstallerKinds.Parse(receipt.InstallerKind) is { } kind ? new InstallerDetails(kind) : null;
        return WinInstallerRunner.UninstallAsync(name, details, entry, log, progress);
    }
}
