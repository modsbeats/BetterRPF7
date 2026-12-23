using System.Security.Cryptography;

namespace BetterRPF7.Core.Crypto;

/// <summary>
/// AES-256 ECB as used by RAGE: only whole 16-byte blocks are transformed; a trailing
/// partial block is left untouched. Some archives apply the cipher 16 times ("sixteen rounds").
/// The key is NOT shipped with the app: load it from a user-supplied file (see <see cref="KeyStore"/>).
/// </summary>
public static class RageAes
{
    public static byte[] Decrypt(byte[] data, byte[] key, int rounds = 1)
    {
        var res = (byte[])data.Clone();
        DecryptInPlace(res, 0, res.Length, key, rounds);
        return res;
    }

    public static void DecryptInPlace(byte[] data, int offset, int count, byte[] key, int rounds = 1)
    {
        int blocks = count / 16 * 16;
        if (blocks == 0) return;
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var dec = aes.CreateDecryptor();
        for (int r = 0; r < rounds; r++)
            dec.TransformBlock(data, offset, blocks, data, offset);
    }

    public static void EncryptInPlace(byte[] data, int offset, int count, byte[] key, int rounds = 1)
    {
        int blocks = count / 16 * 16;
        if (blocks == 0) return;
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        for (int r = 0; r < rounds; r++)
            enc.TransformBlock(data, offset, blocks, data, offset);
    }
}

/// <summary>Holds the per-platform AES keys the user supplied (32 raw bytes, or 64 hex chars in a text file).</summary>
public static class KeyStore
{
    private static readonly Dictionary<Model.GamePlatform, byte[]> Keys = new();

    public static void Set(Model.GamePlatform platform, byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("AES-256 key must be 32 bytes.");
        Keys[platform] = key;
    }

    public static bool Has(Model.GamePlatform platform) => Keys.ContainsKey(platform);

    public static byte[] Get(Model.GamePlatform platform) =>
        Keys.TryGetValue(platform, out var k)
            ? k
            : throw new MissingKeyException(platform);

    /// <summary>Loads a key from a 32-byte binary file or a text file holding 64 hex characters.</summary>
    public static void LoadFromFile(Model.GamePlatform platform, string path)
    {
        var raw = File.ReadAllBytes(path);
        if (raw.Length == 32) { Set(platform, raw); return; }
        var text = System.Text.Encoding.ASCII.GetString(raw).Trim().Replace(" ", "").Replace("-", "");
        if (text.Length == 64) { Set(platform, Convert.FromHexString(text)); return; }
        throw new InvalidDataException($"'{path}' is neither a 32-byte key nor 64 hex characters.");
    }
}

public sealed class MissingKeyException : Exception
{
    public Model.GamePlatform Platform { get; }
    public MissingKeyException(Model.GamePlatform p)
        : base($"No AES key loaded for {p}. Use Settings → Keys to load it from a file.") => Platform = p;
}
