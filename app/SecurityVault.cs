using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace KZManager;

/// <summary>
/// Local secret protection — two layers, automatically applied in order.
///
/// 1. DPAPI (Windows ProtectedData, CurrentUser) is the default and needs no
///    user action: the key is bound to the Windows account, so the same user
///    decrypts transparently while a copy of the files on another machine or
///    account cannot. This is the model Chromium uses for saved passwords.
/// 2. An optional master password adds AES-GCM-256 + PBKDF2-SHA256 (100,000
///    rounds) on top. The salt is random per install (_vault/salt.bin),
///    replacing the old fixed string.
///
/// Wire formats:
///   "DPAPI:" + b64( ProtectedData( inner ) )
///   inner = plaintext | "V2:" + b64([nonce12][tag16][cipher])  (new, random salt)
///                     | "VAULT:" + b64([nonce12][tag16][cipher]) (legacy, fixed salt)
/// Legacy "VAULT:" values are still read so existing data does not break,
/// but new writes always use DPAPI + V2.
/// </summary>
public static class SecurityVault
{
    const string DpapiPrefix = "DPAPI:";
    const string VaultPrefix = "VAULT:";
    const string Vault2Prefix = "V2:";

    static byte[]? _masterKey;   // random-salt key, new writes
    static byte[]? _legacyKey;   // fixed-salt key, legacy reads only
    static readonly byte[] LegacySalt = Encoding.UTF8.GetBytes("KZManager.Vault.Salt.2026");

    static string SaltPath => Path.Combine(Paths.Root, "_vault", "salt.bin");

    public static bool IsLocked => _masterKey is null;

    static byte[] EnsureSalt()
    {
        try
        {
            var dir = Path.GetDirectoryName(SaltPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(SaltPath) && new FileInfo(SaltPath).Length == 16)
                return File.ReadAllBytes(SaltPath);
            var salt = RandomNumberGenerator.GetBytes(16);
            File.WriteAllBytes(SaltPath, salt);
            return salt;
        }
        catch
        {
            // No persisted salt: still random per session, never the old
            // universally-known fixed value.
            return RandomNumberGenerator.GetBytes(16);
        }
    }

    public static bool SetMasterPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 6) return false;
        var salt = EnsureSalt();
        _masterKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        _legacyKey = Rfc2898DeriveBytes.Pbkdf2(password, LegacySalt, 100_000, HashAlgorithmName.SHA256, 32);
        return true;
    }

    public static void Lock()
    {
        if (_masterKey is not null) { CryptographicOperations.ZeroMemory(_masterKey); _masterKey = null; }
        if (_legacyKey is not null) { CryptographicOperations.ZeroMemory(_legacyKey); _legacyKey = null; }
    }

    /// <summary>Encrypt a string. Returns a protected value whenever any layer is available.</summary>
    public static string Encrypt(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return "";

        string inner = _masterKey is not null
            ? AesWrap(plaintext, _masterKey, Vault2Prefix)
            : plaintext; // no master password: DPAPI alone is the layer

        if (OperatingSystem.IsWindows())
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(inner);
                var prot = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
                return DpapiPrefix + Convert.ToBase64String(prot);
            }
            catch { }
        }

        // Non-Windows with a master password: still AES-GCM protected.
        if (inner.StartsWith(Vault2Prefix)) return inner;

        // Nothing available. This is the only case that returns plaintext;
        // callers can check IsProtected().
        return plaintext;
    }

    /// <summary>Decrypt a value produced by Encrypt, or pass through legacy plaintext.</summary>
    public static string Decrypt(string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return "";
        if (!ciphertext.StartsWith(DpapiPrefix)
            && !ciphertext.StartsWith(VaultPrefix)
            && !ciphertext.StartsWith(Vault2Prefix))
            return ciphertext; // legacy plaintext, left untouched

        string inner = ciphertext;
        if (inner.StartsWith(DpapiPrefix))
        {
            if (!OperatingSystem.IsWindows()) return "[加密数据 - 需要 Windows 解密]";
            try
            {
                var raw = Convert.FromBase64String(ciphertext.Substring(DpapiPrefix.Length));
                var bytes = ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser);
                inner = Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                return "[解密失败 - 账号或机器不匹配]";
            }
        }

        if (inner.StartsWith(Vault2Prefix))
        {
            if (_masterKey is null) return "[已加密 - 需解锁主密码]";
            return AesUnwrap(inner.Substring(Vault2Prefix.Length), _masterKey);
        }

        if (inner.StartsWith(VaultPrefix))
        {
            // Legacy data: fixed-salt key, only when a master password was set.
            if (_legacyKey is null) return "[已加密 - 需解锁主密码]";
            return AesUnwrap(inner.Substring(VaultPrefix.Length), _legacyKey);
        }

        return inner;
    }

    /// <summary>True when value is in a protected (non-plaintext) wire format.</summary>
    public static bool IsProtected(string value) =>
        !string.IsNullOrEmpty(value) &&
        (value.StartsWith(DpapiPrefix) || value.StartsWith(VaultPrefix) || value.StartsWith(Vault2Prefix));

    static string AesWrap(string plaintext, byte[] key, string prefix)
    {
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, plain, cipher, tag);

        var packed = new byte[12 + 16 + cipher.Length];
        Buffer.BlockCopy(nonce, 0, packed, 0, 12);
        Buffer.BlockCopy(tag, 0, packed, 12, 16);
        Buffer.BlockCopy(cipher, 0, packed, 28, cipher.Length);
        return prefix + Convert.ToBase64String(packed);
    }

    static string AesUnwrap(string b64, byte[] key)
    {
        try
        {
            var raw = Convert.FromBase64String(b64);
            if (raw.Length < 28) return "[密文损坏]";
            var nonce = new byte[12];
            var tag = new byte[16];
            var cipher = new byte[raw.Length - 28];
            Buffer.BlockCopy(raw, 0, nonce, 0, 12);
            Buffer.BlockCopy(raw, 12, tag, 0, 16);
            Buffer.BlockCopy(raw, 28, cipher, 0, cipher.Length);
            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(key, 16))
                aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch { return "[解密失败 - 密码错误]"; }
    }
}
