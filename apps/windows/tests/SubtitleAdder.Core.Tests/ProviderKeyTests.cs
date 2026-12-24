using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SubtitleAdder.Core.Tests;

/// <summary>
/// The encrypted API keys next to <c>translation-providers.json</c>, in the format of the Rust desktop app. All keys are
/// made up.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProviderKeyTests : IDisposable
{
    private static readonly Guid Lan = Guid.Parse("1bed0ce2-2d54-4a5d-a9fa-52fd7ad76929");
    private static readonly Guid Cloud = Guid.Parse("adf244d7-d14a-4a40-abf1-2da9a43ba655");
    private const string LanKey = "lan-ğüşiöç-key";
    private const string CloudKey = "sk-rust-fixture-0123456789";
    private const string TypedKey = "sk-typed-later-987654";

    /// <summary>
    /// Written by the Rust app's own store (branch rust-final, sa-providers/src/secrets.rs) with the data key 00 01 … 1f.
    /// </summary>
    private const string RustKeys =
        """{"keys":{"1bed0ce2-2d54-4a5d-a9fa-52fd7ad76929":"bBBrOuFfDbF5zyGPqJCwDXl6+l5nY+Ck8FjsUvHo1vR4RPu1MAtulqqI47Z/BIE=","adf244d7-d14a-4a40-abf1-2da9a43ba655":"gUW5tOfJnFowT5fg9NhvVXmY30koRmSNyleJbYCZoJsXWC4N9VCq3AbAxwEfMoE8f2hy7nYK"},"version":1}""";

    private static readonly byte[] RustDataKey = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];
    private static readonly byte[] RustEntropy = "SubtitleAdder.TranslationProviderKeys.v1"u8.ToArray();

    /// <summary>As the Rust app writes it (its fixture rust-rewritten.json); <c>@KEY@</c> marks the cloud provider's key.</summary>
    private static readonly string ProvidersJson = """
        {
          "activeProviderId": "adf244d7-d14a-4a40-abf1-2da9a43ba655",
          "providers": [
            {
              "id": "1bed0ce2-2d54-4a5d-a9fa-52fd7ad76929",
              "name": "Yerel A\u011F (Ollama / LM Studio)",
              "presetId": "lan",
              "baseUrl": "http://192.168.68.58:11434",
              "apiKey": "",
              "model": "gemma4:12b",
              "asyncTranslation": true,
              "discoveredModels": [
                "gemma4:e2b",
                "qwen3.5:4b"
              ]
            },
            {
              "id": "adf244d7-d14a-4a40-abf1-2da9a43ba655",
              "name": "\u015Eirket \u003Ctest\u003E \u0026 \u0027quote\u0027 \u002B \u0060tick\u0060 \u0022dq\u0022 \\ \uD83D\uDE00",
              "presetId": "opencode-go",
              "baseUrl": "https://opencode.ai/inference/go/openai/v1",
              "apiKey": "@KEY@",
              "model": "glm-5.3-flash",
              "asyncTranslation": false,
              "discoveredModels": []
            }
          ]
        }
        """.ReplaceLineEndings("\r\n");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"subtitle-adder-keys-{Guid.NewGuid():N}");
    private readonly string _providersPath;
    private readonly string _keysPath;
    private readonly string _dataKeyPath;

    public ProviderKeyTests()
    {
        Directory.CreateDirectory(_dir);
        _providersPath = Path.Combine(_dir, "translation-providers.json");
        _keysPath = Path.Combine(_dir, "translation-provider-keys.json");
        _dataKeyPath = Path.Combine(_dir, "translation-provider-keys.dpapi");
    }

    public void Dispose()
    {
        ExternalLlmState.Shared.Set(enabled: false, url: "", model: "", apiKey: "");
        LanguageState.Shared.Language = UILanguage.Tr;
        Directory.Delete(_dir, recursive: true);
    }

    private void WriteProviders(string cloudKey = "") => File.WriteAllText(_providersPath, ProvidersJson.Replace("@KEY@", cloudKey));

    private void WriteRustKeys()
    {
        File.WriteAllText(_keysPath, RustKeys);
        File.WriteAllBytes(_dataKeyPath, WindowsDataProtection.Protect(RustDataKey, RustEntropy, "SubtitleAdder provider keys")!);
    }

    private TranslationProviderManager Open(HttpMessageHandler? handler = null) => new(_providersPath, handler);

    private static TranslationProviderProfile Get(TranslationProviderManager manager, Guid id) => manager.Providers.Single(p => p.Id == id);

    private string[] SetAside(string stem, string extension = "json") => Directory.GetFiles(_dir, $"{stem}.corrupt-*.{extension}");

    /// <summary>No file in the folder holds one of the keys in the clear, not even a temporary or a set-aside one.</summary>
    private void AssertNowhereInTheClear(params string[] keys)
    {
        foreach (var file in Directory.GetFiles(_dir))
        {
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            foreach (var key in keys) Assert.False(text.Contains(key, StringComparison.Ordinal), $"key in {Path.GetFileName(file)}");
        }
    }

    private string? Entry(Guid id) =>
        JsonDocument.Parse(File.ReadAllText(_keysPath)).RootElement.GetProperty("keys").TryGetProperty(id.ToString(), out var value)
            ? value.GetString()
            : null;

    // MARK: - Format

    [Fact]
    public void FilesOfTheRustAppAreReadAsTheyAre()
    {
        WriteProviders();
        WriteRustKeys();
        var dataKey = File.ReadAllBytes(_dataKeyPath);

        var manager = Open();

        Assert.Equal(LanKey, Get(manager, Lan).ApiKey);
        Assert.Equal(CloudKey, Get(manager, Cloud).ApiKey);
        Assert.Equal("Şirket <test> & 'quote' + `tick` \"dq\" \\ 😀", manager.ActiveProvider!.Name);
        Assert.Equal(CloudKey, ExternalLlmState.Shared.ActiveApiKey);
        Assert.Equal(ProvidersJson.Replace("@KEY@", ""), File.ReadAllText(_providersPath));
        Assert.Equal(RustKeys, File.ReadAllText(_keysPath));
        Assert.Equal(dataKey, File.ReadAllBytes(_dataKeyPath));
    }

    [Fact]
    public void KeysAreWrittenInTheFormatOfTheRustApp()
    {
        var manager = Open();
        var provider = manager.AddProvider("groq", apiKey: "gsk_ğüş_0123456789");

        var text = File.ReadAllText(_keysPath);
        Assert.Matches($"^\\{{\"keys\":\\{{\"{provider.Id:D}\":\"[A-Za-z0-9+/]+=*\"\\}},\"version\":1\\}}$", text);

        // Decoded by hand: DPAPI with the entropy, then nonce (12), tag (16), ciphertext with the lower-case id as AAD.
        var dataKey = WindowsDataProtection.Unprotect(File.ReadAllBytes(_dataKeyPath), RustEntropy)!;
        Assert.Equal(32, dataKey.Length);
        var blob = Convert.FromBase64String(Entry(provider.Id)!);
        var plain = new byte[blob.Length - 28];
        using var aes = new AesGcm(dataKey, 16);
        aes.Decrypt(blob[..12], blob[28..], blob[12..28], plain, Encoding.UTF8.GetBytes(provider.Id.ToString("D").ToLowerInvariant()));
        Assert.Equal("gsk_ğüş_0123456789", Encoding.UTF8.GetString(plain));

        Assert.Contains("\"apiKey\": \"\"", File.ReadAllText(_providersPath));
        AssertNowhereInTheClear("gsk_ğüş_0123456789");
        Assert.Equal("gsk_ğüş_0123456789", Get(Open(), provider.Id).ApiKey);
    }

    // MARK: - Plain-text keys of a version that does not know the encrypted store

    [Theory]
    [InlineData(TypedKey)]
    [InlineData("  " + TypedKey + "\\n")]
    public void APlaintextKeyIsNewerThanTheEncryptedOneAndReplacesIt(string inFile)
    {
        WriteProviders(inFile);
        WriteRustKeys();
        using var rust = JsonDocument.Parse(RustKeys);
        var lanEntry = rust.RootElement.GetProperty("keys").GetProperty(Lan.ToString()).GetString();

        var manager = Open();

        Assert.Equal(TypedKey, Get(manager, Cloud).ApiKey);
        Assert.Equal(TypedKey, ExternalLlmState.Shared.ActiveApiKey);
        Assert.Equal(ProvidersJson.Replace("@KEY@", ""), File.ReadAllText(_providersPath));
        AssertNowhereInTheClear(TypedKey);
        // The provider with an empty field keeps its entry, byte for byte.
        Assert.Equal(LanKey, Get(manager, Lan).ApiKey);
        Assert.Equal(lanEntry, Entry(Lan));

        var reopened = Open();
        Assert.Equal(TypedKey, Get(reopened, Cloud).ApiKey);
        Assert.Equal(LanKey, Get(reopened, Lan).ApiKey);
    }

    [Fact]
    public void APlaintextKeyEqualToTheEncryptedOneIsOnlyBlanked()
    {
        WriteProviders(CloudKey);
        WriteRustKeys();

        Assert.Equal(CloudKey, Get(Open(), Cloud).ApiKey);

        Assert.Equal(ProvidersJson.Replace("@KEY@", ""), File.ReadAllText(_providersPath));
        Assert.Equal(RustKeys, File.ReadAllText(_keysPath));
    }

    [Fact]
    public void APlaintextKeyWithoutAnEncryptedStoreIsMovedThere()
    {
        WriteProviders(TypedKey);

        Assert.Equal(TypedKey, Get(Open(), Cloud).ApiKey);

        Assert.Equal(ProvidersJson.Replace("@KEY@", ""), File.ReadAllText(_providersPath));
        AssertNowhereInTheClear(TypedKey);
        var reopened = Open();
        Assert.Equal(TypedKey, Get(reopened, Cloud).ApiKey);
        Assert.Equal("", Get(reopened, Lan).ApiKey);
        Assert.Equal(ApiKeyStatus.Stored, Get(reopened, Lan).KeyStatus);
    }

    public static TheoryData<string> UnreadableStores => new() { "locked", "damaged", "newer", "no data key", "damaged data key", "data key of another account" };

    private IDisposable? MakeStoreUnreadable(string how)
    {
        switch (how)
        {
            case "locked": return new FileStream(_keysPath, FileMode.Open, FileAccess.Read, FileShare.None);
            case "locked data key": return new FileStream(_dataKeyPath, FileMode.Open, FileAccess.Read, FileShare.None);
            case "damaged": File.WriteAllText(_keysPath, RustKeys[..60]); break;
            case "newer": File.WriteAllText(_keysPath, RustKeys.Replace("\"version\":1", "\"version\":2")); break;
            case "no data key": File.Delete(_dataKeyPath); break;
            case "damaged data key": File.WriteAllText(_dataKeyPath, "garbage"); break;
            default: File.WriteAllBytes(_dataKeyPath, WindowsDataProtection.Protect(RustDataKey, "another entropy"u8.ToArray())!); break;
        }
        return null;
    }

    private Dictionary<string, string> Snapshot() =>
        Directory.GetFiles(_dir).ToDictionary(f => Path.GetFileName(f), f => Convert.ToBase64String(File.ReadAllBytes(f)));

    [Theory]
    [MemberData(nameof(UnreadableStores))]
    public void WithAnUnreadableStoreThePlaintextKeyStaysInTheFileAndInUse(string how)
    {
        WriteProviders(TypedKey);
        WriteRustKeys();
        if (how != "locked") MakeStoreUnreadable(how);
        var before = Snapshot();

        using (how == "locked" ? MakeStoreUnreadable(how) : null)
        {
            var manager = Open();
            Assert.Equal(TypedKey, Get(manager, Cloud).ApiKey);
            Assert.Equal(TypedKey, ExternalLlmState.Shared.ActiveApiKey);
            Assert.Equal(ApiKeyStatus.Unreadable, Get(manager, Lan).KeyStatus);
            // Another change is saved, and still nothing is lost.
            manager.UpdateProviderModel(Cloud, "glm-5.3-flash-2");
            manager.UpdateProviderModel(Cloud, "glm-5.3-flash");
        }
        Assert.Equal(before, Snapshot());

        // The next start tries again.
        WriteRustKeys();
        Assert.Equal(TypedKey, Get(Open(), Cloud).ApiKey);
        AssertNowhereInTheClear(TypedKey);
        Assert.Equal(LanKey, Get(Open(), Lan).ApiKey);
    }

    // MARK: - "Could not be read" is not "no key"

    [Theory]
    [MemberData(nameof(UnreadableStores))]
    public async Task AnUnreadableKeyIsReportedAndKept(string how)
    {
        WriteProviders();
        WriteRustKeys();
        var requests = 0;
        using var handler = new Handler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        using (MakeStoreUnreadable(how))
        {
            var manager = Open(handler);
            var cloud = Get(manager, Cloud);
            Assert.Equal(ApiKeyStatus.Unreadable, cloud.KeyStatus);
            Assert.Equal("Anahtar okunamadı", cloud.MaskedApiKey);
            LanguageState.Shared.Language = UILanguage.En;
            Assert.Equal("Key could not be read", cloud.MaskedApiKey);

            var (success, message, _) = await manager.TestAndFetchModelsAsync(Cloud);
            Assert.False(success);
            Assert.StartsWith("Couldn’t read the API key for ", message);
            Assert.Equal(0, requests);

            // Saving the form with its empty key field keeps the key.
            manager.UpdateProvider(Cloud, "Renamed", cloud.BaseUrl, apiKey: "", cloud.Model, asyncTranslation: true);
            Assert.Equal(ApiKeyStatus.Unreadable, Get(manager, Cloud).KeyStatus);
        }
        WriteRustKeys();
        var reopened = Open();
        Assert.Equal("Renamed", Get(reopened, Cloud).Name);
        Assert.Equal(CloudKey, Get(reopened, Cloud).ApiKey);
        Assert.Equal(LanKey, Get(reopened, Lan).ApiKey);
    }

    [Fact]
    public void AKeyThatWasLockedOnlyForAMomentIsUsedAgain()
    {
        WriteProviders();
        WriteRustKeys();
        TranslationProviderManager manager;
        using (MakeStoreUnreadable("locked")) manager = Open();
        Assert.Null(ExternalLlmState.Shared.ActiveApiKey);
        manager.SyncToEngineState();
        Assert.Equal(CloudKey, ExternalLlmState.Shared.ActiveApiKey);
        Assert.Equal(ApiKeyStatus.Stored, Get(manager, Cloud).KeyStatus);
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("no data key")]
    public void AnEnteredKeyStartsANewStoreAndSetsTheUnreadableOneAside(string how)
    {
        WriteProviders();
        WriteRustKeys();
        MakeStoreUnreadable(how);
        var old = File.ReadAllText(_keysPath);
        var manager = Open();
        var cloud = Get(manager, Cloud);

        manager.UpdateProvider(Cloud, cloud.Name, cloud.BaseUrl, TypedKey, cloud.Model, asyncTranslation: true);

        Assert.Equal(ApiKeyStatus.Stored, Get(manager, Cloud).KeyStatus);
        Assert.Equal(TypedKey, Get(Open(), Cloud).ApiKey);
        var aside = Assert.Single(SetAside("translation-provider-keys"));
        Assert.Matches(new Regex(@"\.corrupt-\d{8}-\d{6}\.json$"), aside);
        Assert.Equal(old, File.ReadAllText(aside));
    }

    /// <summary>Files restored to another Windows account, for example: nothing in them can ever be decrypted again.</summary>
    [Theory]
    [InlineData("damaged data key")]
    [InlineData("data key of another account")]
    public void AnEnteredKeyStartsANewStoreWhenTheDataKeyCannotBeDecrypted(string how)
    {
        WriteProviders();
        WriteRustKeys();
        MakeStoreUnreadable(how);
        var oldDataKey = File.ReadAllBytes(_dataKeyPath);
        var before = Snapshot();
        var manager = Open();
        var cloud = Get(manager, Cloud);

        // Nothing changes until the user types a key.
        manager.UpdateProviderModel(Cloud, "other");
        manager.UpdateProviderModel(Cloud, cloud.Model);
        Assert.Equal(before, Snapshot());
        Assert.Equal(ApiKeyStatus.Unreadable, Get(manager, Cloud).KeyStatus);

        manager.UpdateProvider(Cloud, cloud.Name, cloud.BaseUrl, TypedKey, cloud.Model, asyncTranslation: true);
        var added = manager.AddProvider("groq", apiKey: "gsk-new-key-1");

        Assert.Equal(ApiKeyStatus.Stored, Get(manager, Cloud).KeyStatus);
        Assert.Equal(ApiKeyStatus.Stored, added.KeyStatus);
        var reopened = Open();
        Assert.Equal(TypedKey, Get(reopened, Cloud).ApiKey);
        Assert.Equal("gsk-new-key-1", Get(reopened, added.Id).ApiKey);
        // Both old files are kept, once.
        Assert.Equal(RustKeys, File.ReadAllText(Assert.Single(SetAside("translation-provider-keys"))));
        Assert.Equal(oldDataKey, File.ReadAllBytes(Assert.Single(SetAside("translation-provider-keys", "dpapi"))));
        AssertNowhereInTheClear(TypedKey, "gsk-new-key-1");
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("locked data key")]
    [InlineData("newer")]
    public void AnEnteredKeyDoesNotReplaceAStoreThatIsOnlyLockedOrNewer(string how)
    {
        WriteProviders();
        WriteRustKeys();
        var dataKey = File.ReadAllBytes(_dataKeyPath);
        TranslationProviderManager manager;
        using (MakeStoreUnreadable(how))
        {
            manager = Open();
            var cloud = Get(manager, Cloud);
            manager.UpdateProvider(Cloud, cloud.Name, cloud.BaseUrl, TypedKey, cloud.Model, asyncTranslation: true);
            Assert.Equal(ApiKeyStatus.NotSaved, Get(manager, Cloud).KeyStatus);
            Assert.Equal(TypedKey, ExternalLlmState.Shared.ActiveApiKey);
        }
        Assert.Empty(SetAside("translation-provider-keys"));
        Assert.Empty(SetAside("translation-provider-keys", "dpapi"));
        Assert.Equal(dataKey, File.ReadAllBytes(_dataKeyPath));
        if (how == "newer") return;

        // Once the lock is gone the next save stores the key, and the other one is still there.
        manager.UpdateProviderModel(Cloud, "other");
        Assert.Equal(TypedKey, Get(Open(), Cloud).ApiKey);
        Assert.Equal(LanKey, Get(Open(), Lan).ApiKey);
    }

    [Fact]
    public void AnEnteredKeyReplacesOneThatCannotBeDecryptedAndKeepsACopy()
    {
        WriteProviders();
        WriteRustKeys();
        var tampered = RustKeys.Replace("gUW5", "gUW6");
        File.WriteAllText(_keysPath, tampered);
        var manager = Open();
        var cloud = Get(manager, Cloud);
        Assert.Equal(ApiKeyStatus.Unreadable, cloud.KeyStatus);
        Assert.Equal(LanKey, Get(manager, Lan).ApiKey);

        manager.UpdateProvider(Cloud, cloud.Name, cloud.BaseUrl, TypedKey, cloud.Model, asyncTranslation: true);

        Assert.Equal(tampered, File.ReadAllText(Assert.Single(SetAside("translation-provider-keys"))));
        var reopened = Open();
        Assert.Equal(TypedKey, Get(reopened, Cloud).ApiKey);
        Assert.Equal(LanKey, Get(reopened, Lan).ApiKey);
    }

    [Fact]
    public void AKeyThatCannotBeStoredIsUsedForTheSessionAndNeverWrittenInTheClear()
    {
        WriteProviders();
        WriteRustKeys();
        TranslationProviderManager manager;
        TranslationProviderProfile added;
        using (MakeStoreUnreadable("locked data key"))
        {
            manager = Open();
            added = manager.AddProvider("openai", apiKey: TypedKey);
        }

        Assert.Equal(TypedKey, ExternalLlmState.Shared.ActiveApiKey);
        Assert.Equal(ApiKeyStatus.NotSaved, added.KeyStatus);
        Assert.Equal("sk-••••7654 · API anahtarı kaydedilemedi. Yeniden girip tekrar dene.", added.MaskedApiKey);
        AssertNowhereInTheClear(TypedKey);
        Assert.Equal(RustKeys, File.ReadAllText(_keysPath));

        // Tried again with the next save.
        manager.UpdateProviderModel(added.Id, "gpt-4.1-mini");
        Assert.Equal(ApiKeyStatus.Stored, Get(manager, added.Id).KeyStatus);
        Assert.Equal(TypedKey, Get(Open(), added.Id).ApiKey);
        AssertNowhereInTheClear(TypedKey);
    }

    // MARK: - Deleting

    [Fact]
    public void ClearingAKeyOrRemovingAProviderDeletesTheStoredKey()
    {
        WriteProviders();
        WriteRustKeys();
        var manager = Open();
        var cloud = Get(manager, Cloud);

        manager.UpdateProvider(Cloud, cloud.Name, cloud.BaseUrl, apiKey: " ", cloud.Model, asyncTranslation: true);
        Assert.Null(Entry(Cloud));
        Assert.NotNull(Entry(Lan));
        Assert.Equal("Anahtar yok", Get(Open(), Cloud).MaskedApiKey);

        manager.RemoveProvider(Lan);
        Assert.Equal("""{"keys":{},"version":1}""", File.ReadAllText(_keysPath));
    }

    [Fact]
    public void TheTextOfAProviderHoldsNoKey()
    {
        var provider = new TranslationProviderProfile { Id = Cloud, Name = "Test", ApiKey = CloudKey };
        Assert.DoesNotContain(CloudKey, provider.ToString());
        Assert.Contains("Test", provider.ToString());
    }

    // MARK: - translation-providers.json itself

    [Fact]
    public void ADamagedProvidersFileIsSetAsideBeforeTheFirstSave()
    {
        WriteProviders();
        WriteRustKeys();
        var damaged = File.ReadAllText(_providersPath)[..^40];
        File.WriteAllText(_providersPath, damaged);

        var manager = Open();
        Assert.Empty(manager.Providers);
        Assert.Equal(damaged, File.ReadAllText(_providersPath));
        Assert.Empty(SetAside("translation-providers"));

        var added = manager.AddProvider("groq", apiKey: "gsk-new-key-1");
        Assert.Equal(damaged, File.ReadAllText(Assert.Single(SetAside("translation-providers"))));
        Assert.Equal(added.Id, Assert.Single(Open().Providers).Id);
        // The keys of the providers in the damaged file are still there.
        Assert.NotNull(Entry(Cloud));
        Assert.NotNull(Entry(Lan));

        // Once is enough.
        manager.UpdateProviderModel(added.Id, "other");
        Assert.Single(SetAside("translation-providers"));
    }

    [Fact]
    public void AProvidersFileThatCouldNotBeReadIsMergedNotOverwritten()
    {
        WriteProviders();
        WriteRustKeys();
        TranslationProviderManager manager;
        TranslationProviderProfile added;
        using (new FileStream(_providersPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            manager = Open();
            Assert.Empty(manager.Providers);
            added = manager.AddProvider("groq", apiKey: "gsk-new-key-1", setActive: false);
        }
        Assert.Equal(ProvidersJson.Replace("@KEY@", ""), File.ReadAllText(_providersPath));

        manager.UpdateProviderModel(added.Id, "other");

        Assert.Equal([Lan, Cloud, added.Id], manager.Providers.Select(p => p.Id));
        Assert.Equal(Cloud, manager.ActiveProviderId);
        var reopened = Open();
        Assert.Equal([Lan, Cloud, added.Id], reopened.Providers.Select(p => p.Id));
        Assert.Equal(CloudKey, Get(reopened, Cloud).ApiKey);
        Assert.Empty(SetAside("translation-providers"));
    }

    [Fact]
    public void NullsInTheProvidersFileMeanTheDefaults()
    {
        File.WriteAllText(_providersPath, $$"""
            {"activeProviderId": null, "providers": [null, {"id": "{{Cloud}}", "name": null, "presetId": null, "baseUrl": null, "apiKey": null, "model": null, "discoveredModels": null}]}
            """);
        var provider = Assert.Single(Open().Providers);
        Assert.Equal(("", "custom", "", "", ""), (provider.Name, provider.PresetId, provider.BaseUrl, provider.ApiKey, provider.Model));
        Assert.Empty(provider.AvailableModels);
    }

    [Fact]
    public async Task AnotherInstanceSeesAChangedKey()
    {
        var first = Open();
        var second = Open();
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Changed += (_, _) => seen.TrySetResult();
        var added = first.AddProvider("groq", apiKey: "gsk-first-key-1");
        await seen.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("gsk-first-key-1", Get(second, added.Id).ApiKey);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
