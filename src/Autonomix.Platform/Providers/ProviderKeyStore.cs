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
/// The key store's own files are unusable. From the key-management API it is a request error (400) saying what to do; where a key is
/// read for a model call (<see cref="ProviderKeyStore.Get"/>) it becomes a <see cref="ProviderException"/> like any provider failure.
/// </summary>
public sealed class ProviderKeyStoreException(string message) : Exception(message);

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

    /// <summary>
    /// The stored key, or null when none is stored for this provider. Any other outcome is a <see cref="ProviderException"/> that
    /// says why: a missing or damaged secrets.key, a damaged provider-keys.json or entry, a key that no longer decrypts, a file
    /// that cannot be read. It is never null for a key that is stored but unusable, so a call cannot go out without its key.
    /// </summary>
    public string? Get(string provider)
    {
        lock (_lock)
        {
            try
            {
                var m = Load();
                if (!m.Keys.TryGetValue(provider, out var e)) return null;
                if (e is not { Nonce: not null, Cipher: not null, Tag: not null })
                    throw new ProviderKeyStoreException($"the entry for '{provider}' in provider-keys.json is damaged. Enter the key again in Access & keys.");
                var cipher = Convert.FromBase64String(e.Cipher);
                var plain = new byte[cipher.Length];
                using var aes = new AesGcm(MasterKey(create: false), 16);
                aes.Decrypt(Convert.FromBase64String(e.Nonce), cipher, Convert.FromBase64String(e.Tag), plain, Aad(provider));
                return Encoding.UTF8.GetString(plain);
            }
            // Everything here is about the stored key (bad base64, wrong nonce or tag length, failed decryption, an unreadable file),
            // so it is reported as the provider failing, which tasks, failover and the gateway all handle.
            catch (Exception x) when (x is not ProviderException)
            {
                throw new ProviderException(x is ProviderKeyStoreException
                    ? $"the stored key for provider '{provider}' cannot be read: {x.Message}"
                    : $"the stored key for provider '{provider}' cannot be read (the data folder's secrets.key changed or the file was edited); enter the key again in Settings → Access & keys");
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
        // A damaged entry (null, or missing fields) is still listed, so the Owner can see it and replace or remove it.
        lock (_lock) return Load().Keys.Select(kv => new StoredKeyInfo(kv.Key, kv.Value?.Hint, kv.Value?.UpdatedAt ?? default)).OrderBy(x => x.Provider).ToList();
    }

    private static byte[] Aad(string provider) => Encoding.UTF8.GetBytes("autonomix-provider-key:v1:" + provider);

    private FileModel Load()
    {
        if (!File.Exists(_file)) return new(1, new());
        try { return JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_file)) is { Keys: not null } m ? m : new(1, new()); }
        catch (JsonException)
        {
            throw new ProviderKeyStoreException("provider-keys.json in the data folder is damaged, so stored provider keys cannot be read. Move it out of the data folder, then enter the keys again in Access & keys.");
        }
    }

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
            if (k.Length == 32) return k;
            // A key file left empty or short by an interrupted first write protects nothing yet: if no key is stored under it,
            // replace it. If keys are stored, they cannot be decrypted any more and the Owner has to enter them again.
            if (!create || Load().Keys.Count > 0)
                throw new ProviderKeyStoreException("secrets.key in the data folder is damaged, so stored provider keys cannot be read. Move secrets.key and provider-keys.json out of the data folder, then enter the keys again in Access & keys.");
        }
        else if (!create) throw new ProviderKeyStoreException("secrets.key is missing from the data folder, so stored provider keys cannot be read. Move provider-keys.json out of the data folder, then enter the keys again in Access & keys.");
        Directory.CreateDirectory(Path.GetDirectoryName(_keyFile)!);
        var key = RandomNumberGenerator.GetBytes(32);
        // Written to a private temporary file and moved into place, so secrets.key is either absent or complete.
        var tmp = _keyFile + ".tmp";
        File.WriteAllBytes(tmp, []);
        Private(tmp);
        File.WriteAllBytes(tmp, key);
        File.Move(tmp, _keyFile, overwrite: true);
        Private(_keyFile);
        return key;
    }

    private static void Private(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
