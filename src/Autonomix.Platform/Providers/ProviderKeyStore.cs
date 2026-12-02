using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autonomix.Platform.Config;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Providers;

/// <summary>API keys for providers, entered in the UI. Environment variables still take priority over stored keys.</summary>
public interface IProviderKeyStore
{
    string? Get(string provider);
    void Set(string provider, string key);
    bool Remove(string provider);
    IReadOnlyList<StoredKeyInfo> List();
}

public sealed record StoredKeyInfo(string Provider, string? Hint, DateTime UpdatedAt);

/// <summary>
/// Keys are encrypted with AES-256-GCM in <c>provider-keys.json</c> in the data folder, under a random master key in
/// <c>secrets.key</c> (both mode 0600). The provider name is bound in as associated data, so a key cannot be moved to another
/// provider's entry. The master key lives on the same disk: this keeps keys out of the database, backups of it, logs and casual
/// reading of the file, but it does NOT protect them from someone who can read the whole data folder as this user.
/// </summary>
public sealed class ProviderKeyStore : IProviderKeyStore
{
    private sealed record Entry(string Nonce, string Cipher, string Tag, string? Hint, DateTime UpdatedAt);
    private sealed record FileModel(int Version, Dictionary<string, Entry> Keys);

    private readonly string _file, _keyFile;
    private readonly object _lock = new();

    public ProviderKeyStore(IOptions<AutonomixOptions> opts)
    {
        _file = Path.Combine(opts.Value.DataDir, "provider-keys.json");
        _keyFile = Path.Combine(opts.Value.DataDir, "secrets.key");
    }

    public static string? HintOf(string key) => key.Length >= 12 ? "…" + key[^4..] : null;

    public string? Get(string provider)
    {
        lock (_lock)
        {
            var m = Load();
            if (!m.Keys.TryGetValue(provider, out var e) || !File.Exists(_keyFile)) return null;
            var plain = new byte[Convert.FromBase64String(e.Cipher).Length];
            try
            {
                using var aes = new AesGcm(MasterKey(create: false), 16);
                aes.Decrypt(Convert.FromBase64String(e.Nonce), Convert.FromBase64String(e.Cipher), Convert.FromBase64String(e.Tag), plain, Aad(provider));
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception x) when (x is CryptographicException or FormatException or InvalidOperationException)
            {
                throw new ProviderException($"the stored key for provider '{provider}' cannot be read (the data folder's secrets.key changed or the file was edited); enter the key again in Settings → Access & keys");
            }
        }
    }

    public void Set(string provider, string key)
    {
        lock (_lock)
        {
            var m = Load();
            var nonce = RandomNumberGenerator.GetBytes(12);
            var plain = Encoding.UTF8.GetBytes(key);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(MasterKey(create: true), 16)) aes.Encrypt(nonce, plain, cipher, tag, Aad(provider));
            CryptographicOperations.ZeroMemory(plain);
            m.Keys[provider] = new Entry(Convert.ToBase64String(nonce), Convert.ToBase64String(cipher), Convert.ToBase64String(tag), HintOf(key), DateTime.UtcNow);
            Save(m);
        }
    }

    public bool Remove(string provider)
    {
        lock (_lock)
        {
            var m = Load();
            if (!m.Keys.Remove(provider)) return false;
            Save(m);
            return true;
        }
    }

    public IReadOnlyList<StoredKeyInfo> List()
    {
        lock (_lock) return Load().Keys.Select(kv => new StoredKeyInfo(kv.Key, kv.Value.Hint, kv.Value.UpdatedAt)).OrderBy(x => x.Provider).ToList();
    }

    private static byte[] Aad(string provider) => Encoding.UTF8.GetBytes("autonomix-provider-key:v1:" + provider);

    private FileModel Load() =>
        File.Exists(_file) ? JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_file)) ?? new(1, new()) : new(1, new());

    private void Save(FileModel m)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, "");
        Private(tmp);
        File.WriteAllText(tmp, JsonSerializer.Serialize(m));
        File.Move(tmp, _file, overwrite: true);
        Private(_file);
    }

    private byte[] MasterKey(bool create)
    {
        if (File.Exists(_keyFile))
        {
            var k = File.ReadAllBytes(_keyFile);
            if (k.Length != 32) throw new InvalidOperationException("secrets.key in the data folder is damaged; stored provider keys cannot be read");
            return k;
        }
        if (!create) throw new InvalidOperationException("secrets.key is missing from the data folder; stored provider keys cannot be read");
        Directory.CreateDirectory(Path.GetDirectoryName(_keyFile)!);
        var key = RandomNumberGenerator.GetBytes(32);
        using (var f = new FileStream(_keyFile, FileMode.CreateNew, FileAccess.Write)) { }
        Private(_keyFile);
        File.WriteAllBytes(_keyFile, key);
        return key;
    }

    private static void Private(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
