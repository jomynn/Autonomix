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
    /// <summary>Moves provider-keys.json and secrets.key aside as dated backups (never deletes them) and starts empty. Returns the backup paths.</summary>
    IReadOnlyList<string> Reset();
    /// <summary>Why stored keys cannot be used now (for example secrets.key is missing while keys are stored), or null. Never throws.</summary>
    ProviderKeyStoreException? Problem();
}

public sealed record StoredKeyInfo(string Provider, string? Hint, DateTime UpdatedAt);

/// <summary>
/// The key store's own files are unusable. From the key-management API it is a request error (400) saying what to do; where a key is
/// read for a model call (<see cref="ProviderKeyStore.Get"/>) it becomes a <see cref="ProviderException"/> like any provider failure.
/// <see cref="Code"/> says what the Owner can do about it:
/// <list type="bullet">
/// <item><see cref="DamagedCode"/>: provider-keys.json is damaged or a folder, or secrets.key is damaged or a folder. "Reset stored keys" fixes it.</item>
/// <item><see cref="SecretMissingCode"/>: secrets.key is missing while keys are stored. Restoring it from a backup is the better fix; reset is the fallback.</item>
/// <item>null: anything else, such as a file that cannot be read (permissions, a disk error). Resetting would throw healthy keys away.</item>
/// </list>
/// </summary>
public sealed class ProviderKeyStoreException(string message, string? code = null, Exception? inner = null) : Exception(message, inner)
{
    public const string DamagedCode = "provider_keys_damaged";
    public const string SecretMissingCode = "provider_keys_secret_missing";
    public string? Code { get; } = code;
    /// <summary>Where the Owner manages stored keys. Every message that sends them there uses this.</summary>
    public const string Page = "Governance → Access → Provider API keys";
    internal const string ResetAdvice = "Use \"Reset stored keys\" in " + Page + " (it keeps both files as backups), then enter the keys again.";
}

/// <summary>
/// Keys are encrypted with AES-256-GCM in <c>provider-keys.json</c> in the data folder, under a random master key in
/// <c>secrets.key</c> (both mode 0600). The provider name is bound in as associated data, so a key cannot be moved to another
/// provider's entry. The master key lives on the same disk: this keeps keys out of the database, backups of it, logs and casual
/// reading of the file, but it does NOT protect them from someone who can read the whole data folder as this user.
/// </summary>
public sealed class ProviderKeyStore : IProviderKeyStore
{
    private sealed record Entry(string Nonce, string Cipher, string Tag, string? Hint, DateTime UpdatedAt);
    /// <summary>A null entry is a damaged one: kept and listed so the Owner can replace or remove it, never decrypted.</summary>
    private sealed record FileModel(int Version, Dictionary<string, Entry?> Keys);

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
                if (!Usable(e))
                    throw new ProviderKeyStoreException($"the entry for '{provider}' in provider-keys.json is damaged. Enter the key again in {ProviderKeyStoreException.Page}.");
                var cipher = Convert.FromBase64String(e.Cipher);
                var plain = new byte[cipher.Length];
                using var aes = new AesGcm(MasterKey(create: false), 16);
                aes.Decrypt(Convert.FromBase64String(e.Nonce), cipher, Convert.FromBase64String(e.Tag), plain, Aad(provider));
                return Encoding.UTF8.GetString(plain);
            }
            // Everything here is about the stored key (bad base64, wrong nonce or tag length, failed decryption, an unreadable file),
            // so it is reported as the provider failing, which tasks, failover and the gateway all handle.
            catch (Exception x) when (x is ProviderKeyStoreException or CryptographicException or FormatException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                throw new ProviderException(x is ProviderKeyStoreException
                    ? $"the stored key for provider '{provider}' cannot be read: {x.Message}"
                    : $"the stored key for provider '{provider}' cannot be read (the data folder's secrets.key changed or the file was edited); enter the key again in {ProviderKeyStoreException.Page}");
            }
        }
    }

    public void Set(string provider, string key)
    {
        lock (_lock) FileAccess(() =>
        {
            var m = Load();
            var nonce = RandomNumberGenerator.GetBytes(12);
            var plain = Encoding.UTF8.GetBytes(key);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(MasterKey(create: true, replacing: provider), 16)) aes.Encrypt(nonce, plain, cipher, tag, Aad(provider));
            CryptographicOperations.ZeroMemory(plain);
            m.Keys[provider] = new Entry(Convert.ToBase64String(nonce), Convert.ToBase64String(cipher), Convert.ToBase64String(tag), HintOf(key), DateTime.UtcNow);
            Save(m);
            return 0;
        });
    }

    public bool Remove(string provider)
    {
        lock (_lock) return FileAccess(() =>
        {
            var m = Load();
            if (!m.Keys.Remove(provider)) return false;
            Save(m);
            return true;
        });
    }

    public IReadOnlyList<StoredKeyInfo> List()
    {
        // A damaged entry (null, or missing fields) is still listed, so the Owner can see it and replace or remove it.
        lock (_lock) return FileAccess(() => Load().Keys.Select(kv => new StoredKeyInfo(kv.Key, kv.Value?.Hint, kv.Value?.UpdatedAt ?? default)).OrderBy(x => x.Provider).ToList());
    }

    public ProviderKeyStoreException? Problem()
    {
        // If keys are stored, secrets.key must be readable to use them: the page that lists the keys says what the model calls would.
        lock (_lock)
            try { FileAccess(() => { if (Load().Keys.Values.Any(Usable)) MasterKey(create: false); return 0; }); return null; }
            catch (ProviderKeyStoreException x) { return x; }
    }

    public IReadOnlyList<string> Reset()
    {
        lock (_lock) return FileAccess(() =>
        {
            // Both files together (a damaged provider-keys.json may still be repaired by hand with the secrets.key it was written
            // under), plus temporary files an interrupted write left behind (secrets.key.tmp can hold an old master key).
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
            var present = new[] { _file, _keyFile, _file + ".tmp", _keyFile + ".tmp" }.Where(f => File.Exists(f) || Directory.Exists(f));
            return MoveAllOrNothing(present.Select(f => (f, BackupName(f, stamp))).ToList(), MovePath);
        });
    }

    /// <summary><c>{path}.reset-{stamp}</c>, or with <c>-2</c>, <c>-3</c>… added when that name is taken (two resets in the same millisecond).</summary>
    public static string BackupName(string path, string stamp)
    {
        var name = $"{path}.reset-{stamp}";
        for (var i = 2; File.Exists(name) || Directory.Exists(name); i++) name = $"{path}.reset-{stamp}-{i}";
        return name;
    }

    private static void MovePath(string from, string to)
    {
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
    }

    /// <summary>
    /// Moves each pair in order. If one fails, the ones already moved are moved back and the failure is rethrown: a half-done reset
    /// would make every stored key look gone, with no record of where it went. If a file cannot be moved back either, the error
    /// names where it is now, so it can be moved back by hand.
    /// </summary>
    public static IReadOnlyList<string> MoveAllOrNothing(IReadOnlyList<(string From, string To)> moves, Action<string, string> move)
    {
        var done = new List<(string From, string To)>();
        try
        {
            foreach (var m in moves) { move(m.From, m.To); done.Add(m); }
        }
        catch (Exception first)
        {
            var stuck = new List<(string From, string To)>();
            foreach (var (from, to) in Enumerable.Reverse(done))
                try { move(to, from); } catch { stuck.Add((from, to)); }
            if (stuck.Count == 0)
                throw new ProviderKeyStoreException("the reset failed (" + first.GetType().Name + ": " + first.Message + ") and nothing was changed: every file is where it was.", inner: first);
            throw new ProviderKeyStoreException("the reset failed (" + first.GetType().Name + ": " + first.Message + ") and these files could not be put back. Move them back by hand: "
                + string.Join("; ", stuck.Select(s => $"{s.To} → {s.From}")), inner: first);
        }
        return done.Select(m => m.To).ToList();
    }

    /// <summary>A file that cannot be read or written (permissions, a folder in its place, a disk error) is the store's error, not a 403 or 500.</summary>
    private static T FileAccess<T>(Func<T> f)
    {
        try { return f(); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            throw new ProviderKeyStoreException("the provider key files in the data folder cannot be read or written (" + x.GetType().Name + "). Check that provider-keys.json and secrets.key are files owned and readable by the user running Autonomix.");
        }
    }

    private static byte[] Aad(string provider) => Encoding.UTF8.GetBytes("autonomix-provider-key:v1:" + provider);

    private FileModel Load()
    {
        // A folder in the file's place is not "no keys stored": the keys that were there are unreachable, and saying none are would hide it.
        if (Directory.Exists(_file)) throw new ProviderKeyStoreException("provider-keys.json in the data folder is a folder, not a file. " + ProviderKeyStoreException.ResetAdvice, ProviderKeyStoreException.DamagedCode);
        if (!File.Exists(_file)) return new(1, new());
        // Read whole or not at all. Anything this store did not write (not an object, Keys missing or not an object, a field of the
        // wrong type, a provider listed twice) makes the file damaged, and a damaged file is never written back: rewriting what
        // could not be read would lose it. Entries that are null or lack fields read fine and stay as they are until replaced.
        try
        {
            if (JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_file), Strict) is { Keys: not null } m) return m;
        }
        catch (Exception x) when (x is JsonException or ArgumentException or NotSupportedException or InvalidOperationException) { /* damaged, below */ }
        throw new ProviderKeyStoreException("provider-keys.json in the data folder is damaged, so stored provider keys cannot be read. " + ProviderKeyStoreException.ResetAdvice, ProviderKeyStoreException.DamagedCode);
    }

    private static readonly JsonSerializerOptions Strict = new() { AllowDuplicateProperties = false };

    private static bool Usable([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Entry? e) => e is { Nonce: not null, Cipher: not null, Tag: not null };

    private void Save(FileModel m)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        WriteAtomically(_file, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(m)));
    }

    /// <summary>
    /// Writes a private (0600) temporary file, flushes it to disk, then renames it over <paramref name="path"/>: after a crash of the
    /// process the file is the old version or the new one, never empty or partial. After a power loss the data is on disk, but the
    /// rename itself may not be (the folder is not flushed), so the old version can come back; a new secrets.key lost that way
    /// shows up as "the stored key cannot be read", never as a key silently missing.
    /// </summary>
    private static void WriteAtomically(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        using (var f = new FileStream(tmp, FileMode.Create, System.IO.FileAccess.Write, FileShare.None))
        {
            Private(tmp);
            f.Write(data);
            f.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
        Private(path);
    }

    /// <param name="replacing">The provider whose key is being set: its own old entry does not count as a key that would be orphaned.</param>
    private byte[] MasterKey(bool create, string? replacing = null)
    {
        // A folder in its place is damage, not "missing": a new key could not be written there anyway.
        if (Directory.Exists(_keyFile))
            throw new ProviderKeyStoreException("secrets.key in the data folder is a folder, not a file. " + ProviderKeyStoreException.ResetAdvice, ProviderKeyStoreException.DamagedCode);
        if (File.Exists(_keyFile))
        {
            var k = File.ReadAllBytes(_keyFile);
            if (k.Length == 32) return k;
            // A key file left empty or short by an interrupted first write protects nothing yet: if no key is stored under it,
            // replace it. If keys are stored, they cannot be decrypted any more and the Owner has to enter them again.
            if (!create || Orphans(replacing))
                throw new ProviderKeyStoreException("secrets.key in the data folder is damaged, so stored provider keys cannot be read. " + ProviderKeyStoreException.ResetAdvice, ProviderKeyStoreException.DamagedCode);
        }
        // A new master key would leave every other stored key undecryptable for good (and break this one if the old secrets.key
        // came back). So it is made only when no other key is stored under the old one.
        else if (!create || Orphans(replacing))
            throw new ProviderKeyStoreException("secrets.key is missing from the data folder, so stored provider keys cannot be read. If a backup of the data folder has it, put it back and the stored keys work again. Otherwise: " + ProviderKeyStoreException.ResetAdvice, ProviderKeyStoreException.SecretMissingCode);
        var key = RandomNumberGenerator.GetBytes(32);
        WriteAtomically(_keyFile, key);
        return key;
    }

    /// <summary>Whether a new master key would leave another provider's usable key undecryptable. A damaged entry can never be decrypted, so it does not count.</summary>
    private bool Orphans(string? replacing) => Load().Keys.Any(kv => kv.Key != replacing && Usable(kv.Value));

    private static void Private(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
