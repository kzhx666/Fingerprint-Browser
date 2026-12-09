using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace KZManager;

/// <summary>
/// 26. 本地数据保险箱 (Master Password Vault)。
/// 采用每工作区独立随机盐 + PBKDF2-SHA256 (100,000 轮) + AES-GCM-256，
/// 支持校验口令正确性、解锁/锁定、以及敏感代理/账号凭证加解密。
/// </summary>
public static class SecurityVault
{
    static byte[]? _masterKey;
    static readonly byte[] LegacySalt = Encoding.UTF8.GetBytes("KZManager.Vault.Salt.2026");

    static string SaltFile => Path.Combine(Paths.Root, "_vault-salt");
    static string VerifyFile => Path.Combine(Paths.Root, "_vault-verify");
    const string VerifyMagic = "KZ-VAULT-OK-V2";

    public static bool IsInitialized => File.Exists(VerifyFile);
    public static bool IsLocked => _masterKey is null;

    static byte[] LoadOrCreateSalt()
    {
        try
        {
            if (File.Exists(SaltFile))
            {
                var raw = Convert.FromBase64String(File.ReadAllText(SaltFile).Trim());
                if (raw.Length >= 16) return raw;
            }
        }
        catch { }

        var salt = RandomNumberGenerator.GetBytes(16);
        try
        {
            Directory.CreateDirectory(Paths.Root);
            File.WriteAllText(SaltFile, Convert.ToBase64String(salt));
        }
        catch { }
        return salt;
    }

    /// <summary>设置或解锁主密码；首次设置写入校验密文，后续解锁严格校验口令。</summary>
    public static bool SetMasterPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 6) return false;
        var salt = LoadOrCreateSalt();
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);

        if (File.Exists(VerifyFile))
        {
            var token = File.ReadAllText(VerifyFile).Trim();
            var prev = _masterKey;
            _masterKey = key;
            if (Decrypt(token) != VerifyMagic)
            {
                CryptographicOperations.ZeroMemory(key);
                _masterKey = prev;
                return false;
            }
            if (prev is not null) CryptographicOperations.ZeroMemory(prev);
            return true;
        }

        if (_masterKey is not null) CryptographicOperations.ZeroMemory(_masterKey);
        _masterKey = key;
        try
        {
            File.WriteAllText(VerifyFile, Encrypt(VerifyMagic));
        }
        catch { }
        return true;
    }

    public static void Lock()
    {
        if (_masterKey is not null)
        {
            CryptographicOperations.ZeroMemory(_masterKey);
            _masterKey = null;
        }
    }

    /// <summary>AES-GCM-256 加密字符串，返回 VAULT:Base64。</summary>
    public static string Encrypt(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return "";
        if (plaintext.StartsWith("VAULT:")) return plaintext;
        if (_masterKey is null) return plaintext;

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plainBytes.Length];

        using var aes = new AesGcm(_masterKey, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        var packed = new byte[12 + 16 + cipher.Length];
        Buffer.BlockCopy(nonce, 0, packed, 0, 12);
        Buffer.BlockCopy(tag, 0, packed, 12, 16);
        Buffer.BlockCopy(cipher, 0, packed, 28, cipher.Length);

        return "VAULT:" + Convert.ToBase64String(packed);
    }

    /// <summary>AES-GCM-256 解密密文。</summary>
    public static string Decrypt(string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return "";
        if (!ciphertext.StartsWith("VAULT:")) return ciphertext;
        if (_masterKey is null) return "[已加密 - 需解锁主密码]";

        return DecryptWithKey(ciphertext, _masterKey) ?? "[解密失败 - 密码错误]";
    }

    static string? DecryptWithKey(string ciphertext, byte[] key)
    {
        try
        {
            var raw = Convert.FromBase64String(ciphertext.Substring(6));
            if (raw.Length < 28) return null;

            var nonce = new byte[12];
            var tag = new byte[16];
            var cipher = new byte[raw.Length - 28];

            Buffer.BlockCopy(raw, 0, nonce, 0, 12);
            Buffer.BlockCopy(raw, 12, tag, 0, 16);
            Buffer.BlockCopy(raw, 28, cipher, 0, cipher.Length);

            var plainBytes = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plainBytes);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>用已解锁的主密码加密所有实例中的敏感字段（账号密码备忘、2FA 密钥）。</summary>
    public static int ProtectAllProfiles()
    {
        if (IsLocked) return 0;
        int updated = 0;
        foreach (var name in Store.ListInstances())
        {
            var p = Store.LoadProfile(name);
            bool changed = false;
            foreach (var acc in p.accounts)
            {
                if (!string.IsNullOrEmpty(acc.PasswordMemo) && !acc.PasswordMemo.StartsWith("VAULT:"))
                {
                    acc.PasswordMemo = Encrypt(acc.PasswordMemo);
                    changed = true;
                }
                if (!string.IsNullOrEmpty(acc.TwoFactorSecret) && !acc.TwoFactorSecret.StartsWith("VAULT:"))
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
