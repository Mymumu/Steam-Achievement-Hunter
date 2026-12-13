using System.IO;
using System.Security.Cryptography;

namespace SteamAchievementHunter.Services;

/// <summary>
/// Cross-platform local secret protection:
/// - Windows: native DPAPI (ProtectedData / CurrentUser) — 100% compatible with existing Windows installs.
/// - Android / other platforms: AES-256-GCM authenticated encryption backed by a 32-byte key stored in app sandbox.
/// </summary>
public static class DataProtectionHelper
{
#if !WINDOWS
    private static readonly byte[] MagicHeader = "SAH1"u8.ToArray();
    private static readonly object KeyLock = new();
    private static byte[]? _cachedKey;
#endif
    private static string? _appDataDir;

    public static void Initialize(string appDataDir)
    {
        if (!string.IsNullOrWhiteSpace(appDataDir))
        {
            _appDataDir = appDataDir;
        }
    }

    public static byte[] Protect(byte[] plain)
    {
#if WINDOWS
        return ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
#else
        var key = GetOrCreatePlatformKey();
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, cipher, tag);

        byte[] output = new byte[MagicHeader.Length + nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(MagicHeader, 0, output, 0, MagicHeader.Length);
        Buffer.BlockCopy(nonce, 0, output, MagicHeader.Length, nonce.Length);
        Buffer.BlockCopy(tag, 0, output, MagicHeader.Length + nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, output, MagicHeader.Length + nonce.Length + tag.Length, cipher.Length);
        return output;
#endif
    }

    public static byte[] Unprotect(byte[] encrypted)
    {
#if WINDOWS
        return ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
#else
        if (encrypted.Length < MagicHeader.Length + 12 + 16 ||
            encrypted[0] != MagicHeader[0] ||
            encrypted[1] != MagicHeader[1] ||
            encrypted[2] != MagicHeader[2] ||
            encrypted[3] != MagicHeader[3])
        {
            throw new CryptographicException("Unsupported encrypted payload header.");
        }

        var key = GetOrCreatePlatformKey();
        int offset = MagicHeader.Length;
        byte[] nonce = new byte[12];
        byte[] tag = new byte[16];
        int cipherLen = encrypted.Length - offset - 12 - 16;
        byte[] cipher = new byte[cipherLen];
        byte[] plain = new byte[cipherLen];

        Buffer.BlockCopy(encrypted, offset, nonce, 0, 12);
        Buffer.BlockCopy(encrypted, offset + 12, tag, 0, 16);
        Buffer.BlockCopy(encrypted, offset + 28, cipher, 0, cipherLen);

        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
#endif
    }

#if !WINDOWS
    private static byte[] GetOrCreatePlatformKey()
    {
        lock (KeyLock)
        {
            if (_cachedKey != null && _cachedKey.Length == 32)
                return _cachedKey;

            var fallbackPath = GetFallbackKeyPath();
            try
            {
                if (File.Exists(fallbackPath))
                {
                    var fromFile = File.ReadAllBytes(fallbackPath);
                    if (fromFile.Length == 32)
                    {
                        _cachedKey = fromFile;
                        return _cachedKey;
                    }
                }
            }
            catch { }

            var generated = RandomNumberGenerator.GetBytes(32);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fallbackPath)!);
                File.WriteAllBytes(fallbackPath, generated);
            }
            catch { }

            _cachedKey = generated;
            return _cachedKey;
        }
    }

    private static string GetFallbackKeyPath()
    {
        var dir = !string.IsNullOrWhiteSpace(_appDataDir)
            ? _appDataDir!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "SteamAchievementHunter");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, ".device_key.bin");
    }
#endif
}
