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
///    account cannot.
/// 2. An optional master password adds AES-GCM-256 + PBKDF2-SHA256 (100,000
///    rounds) on top. The salt is random per install (_vault/salt.bin), and
///    unlocking verifies the password against _vault/verify.bin.
///
/// Wire formats:
///   "DPAPI:" + b64( ProtectedData( inner ) )
///   inner = plaintext | "V2:" + b64([nonce12][tag16][cipher])  (new, random salt)
///                     | "VAULT:" + b64([nonce12][tag16][cipher]) (legacy, fixed salt)
/// </summary>
public static class SecurityVault
{
    const string DpapiPrefix = "DPAPI:";
    const string VaultPrefix = "VAULT:";
    const string Vault2Prefix = "V2:";
    const string VerifyMagic = "KZ-VAULT-OK-V2";

    static byte[]? _masterKey;   // random-salt key, new writes
    static byte[]? _legacyKey;   // fixed-salt key, legacy reads only
    static readonly byte[] LegacySalt = Encoding.UTF8.GetBytes("KZManager.Vault.Salt.2026");

    static string SaltPath => Path.Combine(Paths.Root, "_vault", "salt.bin");
    static string VerifyPath => Path.Combine(Paths.Root, "_vault", "verify.bin");

    public static bool IsInitialized => File.Exists(VerifyPath);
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
            return RandomNumberGenerator.GetBytes(16);
        }
    }

    /// <summary>设置或解锁主密码；首次设置写入校验密文，后续解锁严格校验口令。</summary>
    public static bool SetMasterPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 6) return false;
        var salt = EnsureSalt();
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        var legacy = Rfc2898DeriveBytes.Pbkdf2(password, LegacySalt, 100_000, HashAlgorithmName.SHA256, 32);

        if (File.Exists(VerifyPath))
        {
            var token = File.ReadAllText(VerifyPath).Trim();
            var prevKey = _masterKey;
            var prevLegacy = _legacyKey;
            _masterKey = key;
            _legacyKey = legacy;
            if (Decrypt(token) != VerifyMagic)
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(legacy);
                _masterKey = prevKey;
                _legacyKey = prevLegacy;
                return false;
            }
            if (prevKey is not null) CryptographicOperations.ZeroMemory(prevKey);
            if (prevLegacy is not null) CryptographicOperations.ZeroMemory(prevLegacy);
            return true;
        }

        if (_masterKey is not null) CryptographicOperations.ZeroMemory(_masterKey);
        if (_legacyKey is not null) CryptographicOperations.ZeroMemory(_legacyKey);
        _masterKey = key;
        _legacyKey = legacy;
        try
        {
            var dir = Path.GetDirectoryName(VerifyPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(VerifyPath, AesWrap(VerifyMagic, _masterKey, Vault2Prefix));
        }
        catch { }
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
        if (IsProtected(plaintext)) return plaintext;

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

        if (inner.StartsWith(Vault2Prefix)) return inner;
        return plaintext;
    }

    /// <summary>Decrypt a value produced by Encrypt, or pass through legacy plaintext.</summary>
    public static string Decrypt(string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return "";
        if (!ciphertext.StartsWith(DpapiPrefix)
            && !ciphertext.StartsWith(VaultPrefix)
            && !ciphertext.StartsWith(Vault2Prefix))
            return ciphertext;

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

    /// <summary>用当前保护层（DPAPI + 已解锁主密码）加密所有实例中的明文敏感字段。</summary>
    public static int ProtectAllProfiles()
    {
        int updated = 0;
        foreach (var name in Store.ListInstances())
        {
            var p = Store.LoadProfile(name);
            bool changed = false;
            foreach (var acc in p.accounts)
            {
                if (!string.IsNullOrEmpty(acc.PasswordMemo) && !IsProtected(acc.PasswordMemo))
                {
                    acc.PasswordMemo = Encrypt(acc.PasswordMemo);
                    changed = true;
                }
                if (!string.IsNullOrEmpty(acc.TwoFactorSecret) && !IsProtected(acc.TwoFactorSecret))
                {
                    acc.TwoFactorSecret = Encrypt(acc.TwoFactorSecret);
                    changed = true;
                }
            }
            if (changed)
            {
                Store.SaveProfile(name, p);
                updated++;
            }
        }
        return updated;
    }
}
