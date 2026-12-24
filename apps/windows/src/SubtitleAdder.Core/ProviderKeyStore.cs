using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SubtitleAdder.Core;

/// <summary>
/// The encrypted API keys of the translation providers. The format is the one of the Rust desktop app, whose files are read
/// and written in place:
/// <list type="bullet">
/// <item><c>translation-provider-keys.json</c>: <c>{"keys":{"&lt;provider id&gt;":"&lt;base64&gt;"},"version":1}</c>, the id in
/// lower case with dashes, the value <c>nonce (12) ‖ tag (16) ‖ ciphertext</c> of AES-256-GCM with the id as associated data.</item>
/// <item><c>translation-provider-keys.dpapi</c>: the 32-byte data key, protected with DPAPI for the Windows account.</item>
/// </list>
/// What cannot be read is never taken for "no key" and never overwritten: it is reported, and a file that has to be replaced
/// is kept under another name first.
/// </summary>
internal sealed class ProviderKeyStore
{
    public const string FileName = "translation-provider-keys.json";
    public const string DataKeyFileName = "translation-provider-keys.dpapi";

    internal const string DataKeyDescription = "SubtitleAdder provider keys";
    private const int DataKeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int Version = 1;

    private static readonly byte[] DataKeyEntropy = "SubtitleAdder.TranslationProviderKeys.v1"u8.ToArray();
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);

    private enum SidecarState
    {
        Missing,
        Unreadable,
        Damaged,

        /// <summary>Written by a later version; not to be rewritten.</summary>
        Newer,

        Loaded,
    }

    private enum DataKeyState
    {
        Missing,

        /// <summary>The file cannot be read now (locked, no access).</summary>
        Unreadable,

        /// <summary>It was read, but this Windows account cannot decrypt it: damaged, or made by another account.</summary>
        Undecryptable,

        Loaded,
    }

    private readonly string _path;
    private readonly string _dataKeyPath;
    private readonly string _mutexName;

    public ProviderKeyStore(string directory)
    {
        _path = Path.GetFullPath(Path.Combine(directory, FileName));
        _dataKeyPath = Path.GetFullPath(Path.Combine(directory, DataKeyFileName));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToLowerInvariant()));
        _mutexName = $@"Local\SubtitleAdder.ProviderKeys.{Convert.ToHexStringLower(hash.AsSpan(0, 8))}";
    }

    /// <summary>
    /// <c>true</c> with the key, or with an empty one when none is stored; <c>false</c> when there is, or may be, a key that
    /// cannot be read.
    /// </summary>
    public bool TryRead(Guid provider, out string key)
    {
        key = "";
        switch (ReadSidecar(out var entries))
        {
            case SidecarState.Missing: return true;
            case SidecarState.Loaded: break;
            default: return false;
        }
        var entry = EntryName(provider);
        if (!entries.TryGetValue(entry, out var value)) return true;
        if (ReadDataKey(out var dataKey) is not DataKeyState.Loaded || Open(dataKey, entry, value) is not { } opened) return false;
        key = opened;
        return true;
    }

    /// <summary>Encrypts and stores <paramref name="key"/>; <c>true</c> only after it was read back from the disk.</summary>
    /// <param name="replaceUnreadable">
    /// Start over when what is stored is damaged or cannot be decrypted (a copy of each replaced file is set aside first). For
    /// a key the user just entered; without it such a store is left as it is and the result is <c>false</c>. A store that is
    /// only locked is never replaced.
    /// </param>
    public bool Set(Guid provider, string key, bool replaceUnreadable) => Locked(() =>
    {
        var state = ReadSidecar(out var entries);
        if (state is SidecarState.Unreadable or SidecarState.Newer) return false;
        var dataKeyState = ReadDataKey(out var dataKey);
        if (dataKeyState is DataKeyState.Unreadable) return false;

        var entry = EntryName(provider);
        var startOver = dataKeyState is not DataKeyState.Loaded;
        var damaged = state is SidecarState.Damaged || dataKeyState is DataKeyState.Undecryptable || (startOver && entries.Count > 0);
        if (!startOver && entries.TryGetValue(entry, out var old))
        {
            var current = Open(dataKey, entry, old);
            if (current == key) return true;
            damaged |= current is null;
        }
        if (damaged && !replaceUnreadable) return false;
        byte[]? newDataKey = null;
        if (startOver)
        {
            if (NewProtectedDataKey() is not { } created) return false;
            // DPAPI works at this moment. If it accepts the old data key now, the failure was a passing one.
            if (ReadDataKey(out _) != dataKeyState) return false;
            newDataKey = created;
        }
        if (damaged && !ProviderFiles.SetAside(_path)) return false;
        if (newDataKey is not null)
        {
            var replace = dataKeyState is DataKeyState.Undecryptable;
            if (replace && !ProviderFiles.SetAside(_dataKeyPath)) return false;
            entries.Clear();
            // Read back from the disk, so that another instance that was faster wins.
            ProviderFiles.Write(_dataKeyPath, newDataKey, overwrite: replace);
            if (ReadDataKey(out dataKey) is not DataKeyState.Loaded) return false;
        }

        entries[entry] = JsonSerializer.SerializeToElement(Seal(dataKey, entry, key));
        return WriteSidecar(entries) && TryRead(provider, out var stored) && stored == key;
    });

    /// <summary>Deletes the key of a provider; <c>false</c> when it could not be deleted.</summary>
    public bool Remove(Guid provider) => Locked(() => ReadSidecar(out var entries) switch
    {
        SidecarState.Missing => true,
        SidecarState.Loaded => !entries.Remove(EntryName(provider)) || WriteSidecar(entries),
        _ => false,
    });

    private static string EntryName(Guid provider) => provider.ToString("D");

    /// <summary>Runs a change while no other instance changes the files; <c>false</c> when they stay locked.</summary>
    private bool Locked(Func<bool> change)
    {
        try
        {
            using var mutex = new Mutex(initiallyOwned: false, _mutexName);
            try
            {
                if (!mutex.WaitOne(LockTimeout)) return false;
            }
            catch (AbandonedMutexException)
            {
                // The holder crashed. Every write is a swap of a whole file, so the files are still consistent.
            }
            try
            {
                return change();
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            return false;
        }
    }

    private SidecarState ReadSidecar(out SortedDictionary<string, JsonElement> entries)
    {
        entries = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        switch (ProviderFiles.Read(_path, out var content))
        {
            case ProviderFileState.Missing: return SidecarState.Missing;
            case ProviderFileState.Unreadable: return SidecarState.Unreadable;
        }
        try
        {
            using var document = JsonDocument.Parse(ProviderFiles.Decode(content));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return SidecarState.Damaged;
            if (root.TryGetProperty("version", out var version) && version.ValueKind != JsonValueKind.Null)
            {
                if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var number) || number < Version)
                    return SidecarState.Damaged;
                if (number > Version) return SidecarState.Newer;
            }
            if (!root.TryGetProperty("keys", out var keys) || keys.ValueKind == JsonValueKind.Null) return SidecarState.Loaded;
            if (keys.ValueKind != JsonValueKind.Object) return SidecarState.Damaged;
            foreach (var property in keys.EnumerateObject()) entries[property.Name] = property.Value.Clone();
            return SidecarState.Loaded;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            entries.Clear();
            return SidecarState.Damaged;
        }
    }

    private bool WriteSidecar(SortedDictionary<string, JsonElement> entries)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("keys");
            foreach (var (entry, value) in entries)
            {
                writer.WritePropertyName(entry);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
            writer.WriteNumber("version", Version);
            writer.WriteEndObject();
        }
        return ProviderFiles.Write(_path, buffer.ToArray());
    }

    /// <param name="dataKey">Empty unless the result is <see cref="DataKeyState.Loaded"/>.</param>
    private DataKeyState ReadDataKey(out byte[] dataKey)
    {
        dataKey = [];
        switch (ProviderFiles.Read(_dataKeyPath, out var blob))
        {
            case ProviderFileState.Missing: return DataKeyState.Missing;
            case ProviderFileState.Unreadable: return DataKeyState.Unreadable;
        }
        if (!OperatingSystem.IsWindows()) return DataKeyState.Unreadable;
        if (WindowsDataProtection.Unprotect(blob, DataKeyEntropy) is not { Length: DataKeyLength } key) return DataKeyState.Undecryptable;
        dataKey = key;
        return DataKeyState.Loaded;
    }

    /// <summary>A new data key as it goes to the disk; <c>null</c> unless DPAPI can also decrypt it again.</summary>
    private static byte[]? NewProtectedDataKey() =>
        OperatingSystem.IsWindows() &&
        WindowsDataProtection.Protect(RandomNumberGenerator.GetBytes(DataKeyLength), DataKeyEntropy, DataKeyDescription) is { } blob &&
        WindowsDataProtection.Unprotect(blob, DataKeyEntropy) is { Length: DataKeyLength }
            ? blob
            : null;

    private static string Seal(byte[] dataKey, string entry, string key)
    {
        var plain = Encoding.UTF8.GetBytes(key);
        var blob = new byte[NonceLength + TagLength + plain.Length];
        var nonce = blob.AsSpan(0, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(dataKey, TagLength);
        aes.Encrypt(nonce, plain, blob.AsSpan(NonceLength + TagLength), blob.AsSpan(NonceLength, TagLength), Encoding.UTF8.GetBytes(entry));
        return Convert.ToBase64String(blob);
    }

    private static string? Open(byte[] dataKey, string entry, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try
        {
            var blob = Convert.FromBase64String(value.GetString()!);
            if (blob.Length < NonceLength + TagLength) return null;
            var plain = new byte[blob.Length - NonceLength - TagLength];
            using var aes = new AesGcm(dataKey, TagLength);
            aes.Decrypt(
                blob.AsSpan(0, NonceLength), blob.AsSpan(NonceLength + TagLength), blob.AsSpan(NonceLength, TagLength), plain,
                Encoding.UTF8.GetBytes(entry));
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }
}
