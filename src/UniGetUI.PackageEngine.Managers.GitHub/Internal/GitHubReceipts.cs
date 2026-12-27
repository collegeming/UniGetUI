using System.Text.Json;
using System.Text.Json.Serialization;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

internal sealed class GitHubReceipt
{
    [JsonPropertyName("packageId")]
    public string PackageId { get; set; } = "";

    [JsonPropertyName("canonicalFullName")]
    public string CanonicalFullName { get; set; } = "";

    [JsonPropertyName("releaseId")]
    public long ReleaseId { get; set; }

    [JsonPropertyName("tag")]
    public string Tag { get; set; } = "";

    [JsonPropertyName("normalizedVersion")]
    public string NormalizedVersion { get; set; } = "";

    [JsonPropertyName("assetId")]
    public long AssetId { get; set; }

    [JsonPropertyName("assetName")]
    public string AssetName { get; set; } = "";

    [JsonPropertyName("assetSize")]
    public long AssetSize { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("installerKind")]
    public string? InstallerKind { get; set; }

    [JsonPropertyName("arpKey")]
    public string? ArpKey { get; set; }

    [JsonPropertyName("arpPerMachine")]
    public bool ArpPerMachine { get; set; }

    [JsonPropertyName("productCode")]
    public string? ProductCode { get; set; }

    [JsonPropertyName("upgradeCode")]
    public string? UpgradeCode { get; set; }

    [JsonPropertyName("publisher")]
    public string? Publisher { get; set; }

    [JsonPropertyName("scope")]
    public string? Scope { get; set; }

    [JsonPropertyName("requestedInstallLocation")]
    public string? RequestedInstallLocation { get; set; }

    [JsonPropertyName("actualInstallLocation")]
    public string? ActualInstallLocation { get; set; }

    [JsonPropertyName("publishedAt")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("installedAt")]
    public DateTimeOffset InstalledAt { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("displayVersion")]
    public string? DisplayVersion { get; set; }
}

internal static class GitHubReceipts
{
    private static readonly Lock Gate = new();

    internal static string? TestPathOverride { get; set; }

    public static string FilePath => TestPathOverride ?? Path.Combine(CoreData.UniGetUIDataDirectory, "GitHub", "receipts.json");

    // Listings are best effort. Operations must never treat an unreadable store as an empty one.
    public static IReadOnlyList<GitHubReceipt> Load()
    {
        try
        {
            lock (Gate)
                return LoadUnsafe();
        }
        catch (InvalidDataException ex)
        {
            Logger.Warn(ex.Message);
            PackageListingScope.ReportIncomplete(ex);
            return [];
        }
    }

    public static GitHubReceipt? Find(string packageId, bool requireUniqueBinding = false)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            return null;
        lock (Gate)
        {
            var receipts = LoadUnsafe();
            var receipt = receipts.FirstOrDefault(r => string.Equals(r.PackageId, packageId, StringComparison.OrdinalIgnoreCase));
            if (requireUniqueBinding && receipt is not null && !string.IsNullOrWhiteSpace(receipt.ArpKey)
                && receipts.Any(other => other != receipt && other.ArpPerMachine == receipt.ArpPerMachine
                    && string.Equals(other.ArpKey, receipt.ArpKey, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Multiple GitHub receipts claim the same installed product as {packageId}.");
            return receipt;
        }
    }

    public static void Record(GitHubReceipt receipt)
    {
        if (receipt is null || string.IsNullOrWhiteSpace(receipt.PackageId))
            return;
        lock (Gate)
        {
            var receipts = LoadUnsafe()
                .Where(r => !string.Equals(r.PackageId, receipt.PackageId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            receipts.Add(receipt);
            SaveUnsafe(receipts);
        }
    }

    public static void Remove(string packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            return;
        lock (Gate)
        {
            GitHubReceipt[] existing = LoadUnsafe();
            GitHubReceipt[] remaining = existing
                .Where(r => !string.Equals(r.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (remaining.Length != existing.Length)
                SaveUnsafe(remaining);
        }
    }

    private static GitHubReceipt[] LoadUnsafe()
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(FilePath);
            var receipts = JsonSerializer.Deserialize(bytes, GitHubReceiptJsonContext.Default.GitHubReceiptArray);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (receipts is null || receipts.Any(r => r is null || string.IsNullOrWhiteSpace(r.PackageId) || !ids.Add(r.PackageId)))
                throw new JsonException("Expected an array of receipts with unique package IDs.");
            return receipts;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException($"Could not read GitHub installation receipts at {FilePath}: {ex.Message}", ex);
        }
    }

    private static void SaveUnsafe(IReadOnlyList<GitHubReceipt> receipts)
    {
        string path = FilePath;
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // Never truncate the live store. A complete replacement that Windows could not move
        // stays beside it for manual recovery, never loaded automatically as trusted receipts.
        string recovery = path + "." + Guid.NewGuid().ToString("N") + ".recovery.json";
        var stream = new FileStream(recovery, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, receipts.ToArray(), GitHubReceiptJsonContext.Default.GitHubReceiptArray);
                stream.Flush(flushToDisk: true);
            }
        }
        catch
        {
            // A partial write is not a recovery copy.
            try { File.Delete(recovery); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
        try
        {
            File.Move(recovery, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Could not save GitHub installation receipts. Recovery copy: {recovery}. {ex.Message}", ex);
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, AllowTrailingCommas = true)]
[JsonSerializable(typeof(GitHubReceipt[]))]
internal partial class GitHubReceiptJsonContext : JsonSerializerContext;
