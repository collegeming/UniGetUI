using System.Net;
using System.Security.Cryptography;
using System.Text;
using UniGetUI.Core.Logging;
#if WINDOWS
using Windows.Security.Credentials;
#endif

namespace UniGetUI.Core.Data;

public static class CoreCredentialStore
{
    public static NetworkCredential? GetCredential(string resourceName, string userName)
    {
        string? secret = GetSecret(resourceName, userName);
        return secret is null
            ? null
            : new NetworkCredential { UserName = userName, Password = secret };
    }

    public static void SetCredential(string resourceName, string userName, string password) =>
        SetSecret(resourceName, userName, password);

    public static string? GetSecret(string resourceName, string userName) =>
        TryGetSecret(resourceName, userName, out string? secret) ? secret : null;

    // A missing entry is a successful read of null, not a vault failure.
    public static bool TryGetSecret(string resourceName, string userName, out string? secret)
    {
        secret = null;
        try
        {
#if WINDOWS
            var credential = new PasswordVault().Retrieve(resourceName, userName);
            credential.RetrievePassword();
            secret = credential.Password;
#else
            secret = File.ReadAllText(GetSecretPath(resourceName, userName));
#endif
            return true;
        }
        catch (Exception ex) when (IsMissing(ex))
        {
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Unable to retrieve secret for resource '{resourceName}': {ex.Message}");
            return false;
        }
    }

    public static void SetSecret(string resourceName, string userName, string secret) =>
        TrySetSecret(resourceName, userName, secret);

    public static bool TrySetSecret(string resourceName, string userName, string secret)
    {
        try
        {
#if WINDOWS
            // Add replaces the matching resource/user. Never erase the old secret before a write.
            var vault = new PasswordVault();
            vault.Add(new PasswordCredential(resourceName, userName, secret));
#else
            Directory.CreateDirectory(GetStorageDirectory());
            File.WriteAllText(GetSecretPath(resourceName, userName), secret);
#endif
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error($"Unable to persist secret for resource '{resourceName}'");
            Logger.Error(ex);
            return false;
        }
    }

    public static void DeleteSecret(string resourceName, string userName) =>
        TryDeleteSecret(resourceName, userName);

    public static bool TryDeleteSecret(string resourceName, string userName)
    {
        try
        {
#if WINDOWS
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(resourceName, userName));
#else
            File.Delete(GetSecretPath(resourceName, userName));
#endif
            return true;
        }
        catch (Exception ex) when (IsMissing(ex))
        {
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error($"Unable to delete secret for resource '{resourceName}'");
            Logger.Error(ex);
            return false;
        }
    }

    private static bool IsMissing(Exception ex) =>
#if WINDOWS
        ex.HResult == unchecked((int)0x80070490); // HRESULT_FROM_WIN32(ERROR_NOT_FOUND)
#else
        ex is FileNotFoundException or DirectoryNotFoundException;
#endif

#if !WINDOWS
    private static string GetStorageDirectory() =>
        Path.Join(CoreData.UniGetUIDataDirectory, "SecureStorage");

    private static string GetSecretPath(string resourceName, string userName) =>
        Path.Join(GetStorageDirectory(), GetStableFileName(resourceName, userName));

    private static string GetStableFileName(string resourceName, string userName)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{resourceName}\n{userName}"));
        return Convert.ToHexString(hash) + ".secret";
    }
#endif
}
