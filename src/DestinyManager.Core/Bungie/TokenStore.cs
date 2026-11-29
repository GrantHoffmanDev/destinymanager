using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DestinyManager.Core.Config;

namespace DestinyManager.Core.Bungie;

public sealed record AuthTokens(
    string AccessToken,
    DateTimeOffset AccessExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshExpiresAt,
    string? MembershipId);

/// <summary>Stores OAuth tokens encrypted with Windows DPAPI (readable only by this Windows user).</summary>
public sealed class TokenStore
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DestinyManager.tokens.v1");
    readonly string _path = Path.Combine(AppConfig.DataDir, "tokens.bin");

    public AuthTokens? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            var bytes = File.ReadAllBytes(_path);
            if (OperatingSystem.IsWindows()) bytes = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<AuthTokens>(bytes);
        }
        catch
        {
            return null;
        }
    }

    public void Save(AuthTokens tokens)
    {
        Directory.CreateDirectory(AppConfig.DataDir);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(tokens);
        // Windows: encrypted for this Windows user. Browser: kept in the site's own storage, like DIM does.
        if (OperatingSystem.IsWindows()) bytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_path, bytes);
        AppConfig.NotifySaved(_path);
    }

    public void Clear()
    {
        if (File.Exists(_path)) File.Delete(_path);
        AppConfig.NotifySaved(_path);
    }
}
