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
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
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
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(tokens), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_path, bytes);
    }

    public void Clear()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }
}
