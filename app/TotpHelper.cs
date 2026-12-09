using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace KZManager;

/// <summary>
/// RFC 6238 / RFC 4226 TOTP 2FA 动态验证码生成器。
/// 支持标准 Base32 密钥与完整 otpauth://totp/... URI（自动解析 secret/digits/period/algorithm）。
/// </summary>
public static class TotpHelper
{
    public static (bool ok, string code, int remainingSeconds, string error) Generate(string base32Secret, int stepSeconds = 30, int digits = 6)
    {
        if (string.IsNullOrWhiteSpace(base32Secret))
            return (false, "", 0, "密钥为空");

        var plain = SecurityVault.Decrypt(base32Secret).Trim();
        if (plain.StartsWith("["))
            return (false, "", 0, plain);

        string algo = "SHA1";
        if (plain.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var uri = new Uri(plain);
                var q = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
                string? extractedSecret = null;
                foreach (var pair in q)
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length != 2) continue;
                    var k = Uri.UnescapeDataString(kv[0]).ToLowerInvariant();
                    var v = Uri.UnescapeDataString(kv[1]);
                    if (k == "secret") extractedSecret = v;
                    else if (k == "digits" && int.TryParse(v, out var d) && d is >= 4 and <= 10) digits = d;
                    else if (k == "period" && int.TryParse(v, out var p) && p is >= 5 and <= 300) stepSeconds = p;
                    else if (k == "algorithm" && !string.IsNullOrWhiteSpace(v)) algo = v.ToUpperInvariant();
                }
                if (string.IsNullOrWhiteSpace(extractedSecret))
                    return (false, "", 0, "otpauth URI 缺少 secret 参数");
                plain = extractedSecret;
            }
            catch
            {
                return (false, "", 0, "otpauth URI 格式无效");
            }
        }

        if (!TryDecodeBase32(plain, out var keyBytes) || keyBytes.Length == 0)
            return (false, "", 0, "Base32 密钥格式无效");

        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long counter = unix / stepSeconds;
        int remaining = stepSeconds - (int)(unix % stepSeconds);

        var counterBytes = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian) Array.Reverse(counterBytes);

        byte[] hash;
        if (algo == "SHA256")
        {
            using var hmac = new HMACSHA256(keyBytes);
            hash = hmac.ComputeHash(counterBytes);
        }
        else if (algo == "SHA512")
        {
            using var hmac = new HMACSHA512(keyBytes);
            hash = hmac.ComputeHash(counterBytes);
        }
        else
        {
            using var hmac = new HMACSHA1(keyBytes);
            hash = hmac.ComputeHash(counterBytes);
        }
        int offset = hash[^1] & 0x0F;
        int binary =
            ((hash[offset] & 0x7F) << 24) |
            ((hash[offset + 1] & 0xFF) << 16) |
            ((hash[offset + 2] & 0xFF) << 8) |
            (hash[offset + 3] & 0xFF);

        int mod = (int)Math.Pow(10, digits);
        string code = (binary % mod).ToString().PadLeft(digits, '0');
        return (true, code, remaining, "");
    }

    static bool TryDecodeBase32(string input, out byte[] result)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var cleaned = input.Trim().Replace(" ", "").Replace("-", "").TrimEnd('=').ToUpperInvariant();
        var bytes = new List<byte>();
        int buffer = 0, bitsLeft = 0;

        foreach (var ch in cleaned)
        {
            int val = alphabet.IndexOf(ch);
            if (val < 0)
            {
                result = Array.Empty<byte>();
                return false;
            }
            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bytes.Add((byte)((buffer >> (bitsLeft - 8)) & 0xFF));
                bitsLeft -= 8;
            }
        }
        result = bytes.ToArray();
        return result.Length > 0;
    }
}
