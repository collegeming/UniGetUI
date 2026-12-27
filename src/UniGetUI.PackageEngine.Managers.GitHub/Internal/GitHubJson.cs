using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace UniGetUI.PackageEngine.Managers.GitHubManager.Internal;

internal static class GitHubJson
{
    internal static T Deserialize<T>(ReadOnlySpan<byte> utf8Json, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        T? value = JsonSerializer.Deserialize(utf8Json, typeInfo);
        if (value is null)
        {
            throw new JsonException("The GitHub JSON payload was empty or null.");
        }

        return value;
    }

    internal static byte[] SerializeToUtf8Bytes<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        return JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
    }
}

[JsonSourceGenerationOptions(
    AllowTrailingCommas = true,
    PropertyNameCaseInsensitive = true
)]
[JsonSerializable(typeof(GitHubOwner))]
[JsonSerializable(typeof(GitHubRepository))]
[JsonSerializable(typeof(GitHubRepository[]))]
[JsonSerializable(typeof(GitHubReleaseAsset))]
[JsonSerializable(typeof(GitHubRelease))]
[JsonSerializable(typeof(GitHubRelease[]))]
[JsonSerializable(typeof(GitHubSearchResponse))]
[JsonSerializable(typeof(GitHubUser))]
[JsonSerializable(typeof(GitHubErrorResponse))]
[JsonSerializable(typeof(GitHubRateLimitResource))]
[JsonSerializable(typeof(GitHubRateLimitResources))]
[JsonSerializable(typeof(GitHubRateLimitResponse))]
[JsonSerializable(typeof(GitHubDeviceCodeResponse))]
[JsonSerializable(typeof(GitHubAccessTokenResponse))]
internal sealed partial class GitHubJsonContext : JsonSerializerContext;
