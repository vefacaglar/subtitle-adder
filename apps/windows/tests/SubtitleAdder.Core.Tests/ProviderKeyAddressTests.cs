using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;

namespace SubtitleAdder.Core.Tests;

/// <summary>
/// A stored API key only goes to the server it was saved for, however the address of its provider changes. All keys are
/// made up.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProviderKeyAddressTests : IDisposable
{
    private const string KeyA = "key-of-server-a-1111";
    private const string KeyB = "key-of-server-b-2222";
    private const string ServerA = "http://192.168.1.10:11434";
    private const string ServerB = "http://192.168.1.20:11434";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"subtitle-adder-key-address-{Guid.NewGuid():N}");
    private readonly string _providersPath;
    private readonly string _dataKeyPath;
    private readonly InMemorySettingsStore _settings = new();

    public ProviderKeyAddressTests()
    {
        Directory.CreateDirectory(_dir);
        _providersPath = Path.Combine(_dir, "translation-providers.json");
        _dataKeyPath = Path.Combine(_dir, "translation-provider-keys.dpapi");
    }

    public void Dispose()
    {
        ExternalLlmState.Shared.Set(enabled: false, url: "", model: "", apiKey: "");
        LanguageState.Shared.Language = UILanguage.Tr;
        Directory.Delete(_dir, recursive: true);
    }

    private TranslationProviderManager Open(HttpMessageHandler? handler = null) => new(_providersPath, handler);

    private SubtitleViewModel ViewModel() =>
        new(new ModelCatalog(new FakeEngineClient()), _settings, ImmediateDispatcher.Instance, new LanguageState());

    /// <summary>What the app does at every start.</summary>
    private (TranslationProviderManager Manager, SubtitleViewModel ViewModel) Start()
    {
        var viewModel = ViewModel();
        var manager = Open();
        manager.EnsureMigratedFromViewModel(viewModel);
        manager.PropertyChanged += (_, _) => manager.ApplyToViewModel(viewModel);
        return (manager, viewModel);
    }

    private static TranslationProviderProfile Get(TranslationProviderManager manager, Guid id) => manager.Providers.Single(p => p.Id == id);

    private static void AssertEngineUses(string url, string? key)
    {
        Assert.Equal(url, ExternalLlmState.Shared.ActiveUrl);
        Assert.Equal(key, ExternalLlmState.Shared.ActiveApiKey);
    }

    // MARK: - The next start

    [Fact]
    public void AStartNeverGivesOneLanProviderTheAddressOfAnother()
    {
        var (manager, _) = Start();
        var a = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");
        var b = manager.AddProvider("lan", baseUrl: ServerB, apiKey: KeyB, model: "model-b");
        Assert.Equal(b.Id, manager.ActiveProviderId);

        var (next, viewModel) = Start();

        Assert.Equal((ServerA, "model-a", KeyA), (Get(next, a.Id).BaseUrl, Get(next, a.Id).Model, Get(next, a.Id).ApiKey));
        Assert.Equal((ServerB, "model-b", KeyB), (Get(next, b.Id).BaseUrl, Get(next, b.Id).Model, Get(next, b.Id).ApiKey));
        Assert.Equal(ServerB, viewModel.ExternalLlmUrl);
        AssertEngineUses(ServerB, KeyB);
        next.SetActiveProvider(a.Id);
        AssertEngineUses(ServerA, KeyA);
    }

    [Fact]
    public void AStartDoesNotRevertAnInactiveProviderThatWasEdited()
    {
        var (manager, _) = Start();
        var lan = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");
        var cloud = manager.AddProvider("openai", apiKey: "sk-cloud-3333");
        manager.UpdateProvider(lan.Id, lan.Name, ServerB, KeyB, "model-b", asyncTranslation: false);
        Assert.Equal(cloud.Id, manager.ActiveProviderId);

        var (next, _) = Start();

        var kept = Get(next, lan.Id);
        Assert.Equal((ServerB, "model-b", KeyB, false), (kept.BaseUrl, kept.Model, kept.ApiKey, kept.AsyncTranslation));
        Assert.Equal(2, next.Providers.Count);
        Assert.Equal("sk-cloud-3333", ExternalLlmState.Shared.ActiveApiKey);
    }

    [Fact]
    public void AStartDoesNotBringARemovedProviderBack()
    {
        var (manager, _) = Start();
        var lan = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");
        manager.AddProvider("openai", apiKey: "sk-cloud-3333");
        manager.RemoveProvider(lan.Id);

        Assert.Equal("openai", Assert.Single(Start().Manager.Providers).PresetId);
    }

    // MARK: - The LAN section of the settings

    [Fact]
    public void TheLanSectionChangesOnlyTheActiveProvider()
    {
        var (manager, viewModel) = Start();
        var a = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");
        var b = manager.AddProvider("lan", baseUrl: ServerB, apiKey: KeyB, model: "model-b");

        viewModel.ExternalLlmModel = "model-c";
        manager.SyncFromLegacyLanSettings(viewModel);

        Assert.Equal((ServerA, "model-a", KeyA), (Get(manager, a.Id).BaseUrl, Get(manager, a.Id).Model, Get(manager, a.Id).ApiKey));
        Assert.Equal((ServerB, "model-c", KeyB), (Get(manager, b.Id).BaseUrl, Get(manager, b.Id).Model, Get(manager, b.Id).ApiKey));
        Assert.Equal(b.Id, manager.ActiveProviderId);
        AssertEngineUses(ServerB, KeyB);
    }

    [Fact]
    public void AnotherAddressInTheLanSectionLeavesTheKeyBehind()
    {
        var (manager, viewModel) = Start();
        var a = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");

        viewModel.ExternalLlmUrl = ServerB;
        manager.SyncFromLegacyLanSettings(viewModel);

        Assert.Equal((ServerB, ""), (Get(manager, a.Id).BaseUrl, Get(manager, a.Id).ApiKey));
        AssertEngineUses(ServerB, null);
        Assert.Equal((ServerB, ""), (Get(Open(), a.Id).BaseUrl, Get(Open(), a.Id).ApiKey));
        AssertEngineUses(ServerB, null);
    }

    [Fact]
    public void WhileACloudProviderIsActiveTheLanSectionLeavesOtherAddressesAlone()
    {
        var (manager, viewModel) = Start();
        var a = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");
        var cloud = manager.AddProvider("openai", apiKey: "sk-cloud-3333");

        viewModel.ExternalLlmUrl = ServerB;
        viewModel.ExternalLlmModel = "model-b";
        manager.SyncFromLegacyLanSettings(viewModel);

        Assert.Equal((ServerA, "model-a", KeyA), (Get(manager, a.Id).BaseUrl, Get(manager, a.Id).Model, Get(manager, a.Id).ApiKey));
        Assert.Equal(cloud.Id, manager.ActiveProviderId);
        Assert.Equal("sk-cloud-3333", ExternalLlmState.Shared.ActiveApiKey);
    }

    [Fact]
    public void TheLanSectionUsesTheKeyAgainWhenItsAddressComesBack()
    {
        var (manager, viewModel) = Start();
        var a = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");

        // Every keystroke arrives, half an address included.
        foreach (var typed in new[] { "http://192.168.1.1", "http://192.168.1", "h", "http://192.168.1.20:11434" })
        {
            viewModel.ExternalLlmUrl = typed;
            manager.SyncFromLegacyLanSettings(viewModel);
            Assert.Equal((typed, "", ApiKeyStatus.Withheld), (Get(manager, a.Id).BaseUrl, Get(manager, a.Id).ApiKey, Get(manager, a.Id).KeyStatus));
            AssertEngineUses(typed, null);
        }
        Assert.Single(manager.Providers);
        Assert.Equal("Adres değişti: kayıtlı anahtar bu sunucuya gönderilmez, gerekiyorsa yeniden gir.", Get(manager, a.Id).MaskedApiKey);

        // Also in the next session, where another port of the same computer is enough.
        var (next, nextViewModel) = Start();
        AssertEngineUses(ServerB, null);
        nextViewModel.ExternalLlmUrl = "http://192.168.1.10:1234";
        next.SyncFromLegacyLanSettings(nextViewModel);
        AssertEngineUses("http://192.168.1.10:1234", KeyA);
        Assert.Equal(KeyA, Get(Open(), a.Id).ApiKey);
        Assert.DoesNotContain("keyBaseUrl", File.ReadAllText(_providersPath));
    }

    /// <summary>The encrypted store can never be used here, so the plain text in the file is the only copy of the key.</summary>
    [Fact]
    public void APlaintextKeyThatCannotBeEncryptedStaysInTheFileWhenTheAddressChanges()
    {
        var (first, _) = Start();
        var a = first.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");
        File.WriteAllBytes(_dataKeyPath, [1, 2, 3]);
        var json = File.ReadAllText(_providersPath);
        Assert.Contains("\"apiKey\": \"\"", json);
        File.WriteAllText(_providersPath, json.Replace("\"apiKey\": \"\"", $"\"apiKey\": \"{KeyA}\""));

        var (manager, viewModel) = Start();
        AssertEngineUses(ServerA, KeyA);
        foreach (var typed in new[] { "http://192.168.1.2", ServerB })
        {
            viewModel.ExternalLlmUrl = typed;
            manager.SyncFromLegacyLanSettings(viewModel);
            Assert.Equal(("", ApiKeyStatus.Withheld), (Get(manager, a.Id).ApiKey, Get(manager, a.Id).KeyStatus));
            AssertEngineUses(typed, null);
            Assert.Contains(KeyA, File.ReadAllText(_providersPath));
        }

        // The next session does not use it for the new server either, and it works again at its own.
        var (next, nextViewModel) = Start();
        AssertEngineUses(ServerB, null);
        nextViewModel.ExternalLlmUrl = ServerA;
        next.SyncFromLegacyLanSettings(nextViewModel);
        AssertEngineUses(ServerA, KeyA);
        Assert.Equal(ApiKeyStatus.PlaintextOnDisk, Get(next, a.Id).KeyStatus);
        Assert.DoesNotContain("keyBaseUrl", File.ReadAllText(_providersPath));
    }

    [Fact]
    public void APlaintextKeyOfAnEarlierVersionIsWithheldNotLost()
    {
        var (manager, _) = Start();
        var a = manager.AddProvider("lan", baseUrl: ServerA, apiKey: "older-key-0000", model: "model-a");
        File.WriteAllText(_providersPath, File.ReadAllText(_providersPath).Replace("\"apiKey\": \"\"", $"\"apiKey\": \"{KeyA}\""));
        SubtitleViewModel viewModel;
        using (new FileStream(_dataKeyPath, FileMode.Open, FileAccess.Read, FileShare.None)) (manager, viewModel) = Start();
        Assert.Equal((KeyA, ApiKeyStatus.PlaintextOnDisk), (Get(manager, a.Id).ApiKey, Get(manager, a.Id).KeyStatus));

        viewModel.ExternalLlmUrl = ServerB;
        manager.SyncFromLegacyLanSettings(viewModel);
        AssertEngineUses(ServerB, null);
        Assert.DoesNotContain(KeyA, File.ReadAllText(_providersPath));

        viewModel.ExternalLlmUrl = ServerA;
        manager.SyncFromLegacyLanSettings(viewModel);
        AssertEngineUses(ServerA, KeyA);
    }

    [Fact]
    public void TheLanSectionTurnsOnTheProviderWithItsAddressAndNoOther()
    {
        var (manager, viewModel) = Start();
        var a = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");
        var b = manager.AddProvider("lan", baseUrl: ServerB, apiKey: KeyB, model: "model-b");
        manager.SetActiveProvider(null);
        Assert.False(viewModel.ExternalLlmEnabled);

        viewModel.ExternalLlmEnabled = true;
        manager.SyncFromLegacyLanSettings(viewModel);
        Assert.Equal(b.Id, manager.ActiveProviderId);
        AssertEngineUses(ServerB, KeyB);

        // Its provider is removed: the address of the section becomes a new one, without a key.
        manager.RemoveProvider(b.Id);
        viewModel.ExternalLlmEnabled = true;
        manager.SyncFromLegacyLanSettings(viewModel);
        Assert.Equal((ServerA, KeyA), (Get(manager, a.Id).BaseUrl, Get(manager, a.Id).ApiKey));
        Assert.Equal((ServerB, ""), (manager.ActiveProvider!.BaseUrl, manager.ActiveProvider.ApiKey));
        AssertEngineUses(ServerB, null);
    }

    [Fact]
    public void ALanServerTypedWhileACloudProviderIsActiveIsAddedOnce()
    {
        var (manager, viewModel) = Start();
        var cloud = manager.AddProvider("openai", apiKey: "sk-cloud-3333");
        viewModel.ExternalLlmEnabled = true;

        foreach (var typed in new[] { "h", "http://192.168.1.2", "http://192.168.1.20", ServerB })
        {
            viewModel.ExternalLlmUrl = typed;
            manager.SyncFromLegacyLanSettings(viewModel);
        }

        Assert.Equal([("openai", "https://api.openai.com/v1"), ("lan", ServerB)], manager.Providers.Select(p => (p.PresetId, p.BaseUrl)));
        Assert.Equal(cloud.Id, manager.ActiveProviderId);
        Assert.Equal("sk-cloud-3333", ExternalLlmState.Shared.ActiveApiKey);
    }

    [Fact]
    public void TheLanSectionDoesNotTakeAChangeInTheProvidersListBack()
    {
        var (manager, viewModel) = Start();
        var lan = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA, model: "model-a");
        manager.AddProvider("openai", apiKey: "sk-cloud-3333");
        manager.UpdateProviderModel(lan.Id, "model-picked-in-the-list");

        viewModel.ExternalLlmAsync = !viewModel.ExternalLlmAsync;
        manager.SyncFromLegacyLanSettings(viewModel);

        Assert.Equal("model-picked-in-the-list", Get(manager, lan.Id).Model);
        Assert.Equal(viewModel.ExternalLlmAsync, Get(manager, lan.Id).AsyncTranslation);
    }

    // MARK: - Saving a provider

    [Theory]
    [InlineData("https://api.openai.com/v1", "https://API.openai.com/v2", true)]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com:8443", true)]
    [InlineData("http://192.168.1.10:11434", "192.168.1.10:1234/v1", true)]
    [InlineData("http://nas:1234", "https://nas:1234", true)]
    [InlineData("https://nas:1234", "http://nas:1234", false)]
    [InlineData("https://nas:1234", "nas:1234", false)]
    [InlineData("https://api.openai.com/v1", "https://api.groq.com/openai/v1", false)]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com.example.com/v1", false)]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com@example.com/v1", false)]
    [InlineData("http://192.168.1.10", "http://192.168.1.1", false)]
    [InlineData("http://192.168.1.10", "", false)]
    [InlineData("", "http://192.168.1.10", false)]
    [InlineData("", " ", true)]
    public void AKeyMayFollowToTheSameHostButNotFromHttpsToHttp(string saved, string address, bool expected) =>
        Assert.Equal(expected, TranslationProviderManager.KeyMayFollow(saved, address));

    [Theory]
    [InlineData("https://api.groq.com/openai/v1")]
    [InlineData("http://192.168.1.50:11434")]
    [InlineData("http://api.openai.com/v1")]
    public void AStoredKeyWithNothingTypedDoesNotFollowToAnotherServer(string address)
    {
        var manager = Open();
        var provider = manager.AddProvider("openai", apiKey: KeyA);

        manager.UpdateProvider(provider.Id, provider.Name, address, apiKey: null, provider.Model, asyncTranslation: true);

        AssertEngineUses(address, null);
        Assert.Equal(("", ApiKeyStatus.Stored), (Get(manager, provider.Id).ApiKey, Get(manager, provider.Id).KeyStatus));
        Assert.DoesNotContain("keyBaseUrl", File.ReadAllText(_providersPath));
        // It is gone, so going back does not bring it back.
        manager.UpdateProvider(provider.Id, provider.Name, provider.BaseUrl, apiKey: null, provider.Model, asyncTranslation: true);
        Assert.Equal("", Get(Open(), provider.Id).ApiKey);
    }

    [Fact]
    public void APathOrModelChangeKeepsTheKey()
    {
        var manager = Open();
        var provider = manager.AddProvider("openai", apiKey: KeyA);
        manager.UpdateProvider(provider.Id, provider.Name, "https://API.openai.com/v2", apiKey: null, "another", asyncTranslation: true);
        AssertEngineUses("https://API.openai.com/v2", KeyA);
        Assert.Equal(KeyA, Get(Open(), provider.Id).ApiKey);
    }

    [Theory]
    [InlineData(KeyB)]
    [InlineData(KeyA)] // the same text, but typed for the new address
    public void AKeyTypedWithANewAddressIsUsedThere(string typed)
    {
        var manager = Open();
        var provider = manager.AddProvider("openai", apiKey: KeyA);

        manager.UpdateProvider(
            provider.Id, "Groq", "https://api.groq.com/openai/v1", typed, "llama", asyncTranslation: true, presetId: "groq");

        AssertEngineUses("https://api.groq.com/openai/v1", typed);
        var reopened = Get(Open(), provider.Id);
        Assert.Equal((typed, "groq", "Groq"), (reopened.ApiKey, reopened.PresetId, reopened.Name));
        Assert.DoesNotContain("keyBaseUrl", File.ReadAllText(_providersPath));
    }

    [Fact]
    public void AnUnreadableKeyIsKeptButNotUsedForTheNewServer()
    {
        var manager = Open();
        var provider = manager.AddProvider("openai", apiKey: KeyA);
        using (new FileStream(_dataKeyPath, FileMode.Open, FileAccess.Read, FileShare.None))
            manager.UpdateProvider(provider.Id, provider.Name, ServerB, apiKey: null, provider.Model, asyncTranslation: true);
        AssertEngineUses(ServerB, null);
        Assert.Equal(ApiKeyStatus.Withheld, Get(manager, provider.Id).KeyStatus);
        // The field the macOS app reads.
        using (var file = JsonDocument.Parse(File.ReadAllText(_providersPath)))
        {
            var saved = file.RootElement.GetProperty("providers")[0];
            Assert.Equal(("https://api.openai.com/v1", ServerB), (saved.GetProperty("keyBaseUrl").GetString(), saved.GetProperty("baseUrl").GetString()));
        }

        // Readable again, and after a restart: still not used for the new address, whatever else is saved.
        var reopened = Open();
        reopened.UpdateProviderModel(provider.Id, "other");
        reopened.SyncToEngineState();
        AssertEngineUses(ServerB, null);
        Assert.Equal(ApiKeyStatus.Withheld, Get(reopened, provider.Id).KeyStatus);

        // Back at its own server it is used again.
        reopened.UpdateProvider(provider.Id, provider.Name, provider.BaseUrl, apiKey: null, provider.Model, asyncTranslation: true);
        AssertEngineUses(provider.BaseUrl, KeyA);
        Assert.DoesNotContain("keyBaseUrl", File.ReadAllText(_providersPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(KeyB)]
    public void AWithheldKeyIsRemovedOrReplacedByTheNextSave(string? typed)
    {
        var manager = Open();
        var provider = manager.AddProvider("openai", apiKey: KeyA);
        using (new FileStream(_dataKeyPath, FileMode.Open, FileAccess.Read, FileShare.None))
            manager.UpdateProvider(provider.Id, provider.Name, ServerB, apiKey: null, provider.Model, asyncTranslation: true);

        manager = Open();
        manager.UpdateProvider(provider.Id, provider.Name, ServerB, typed, provider.Model, asyncTranslation: true);

        AssertEngineUses(ServerB, typed);
        Assert.Equal(typed ?? "", Get(Open(), provider.Id).ApiKey);
        Assert.DoesNotContain("keyBaseUrl", File.ReadAllText(_providersPath));
    }

    /// <summary>The next start would read the old address and the new key together.</summary>
    [Fact]
    public void ANewKeyIsNotStoredWhileTheFileStillNamesTheOldServer()
    {
        var manager = Open();
        var provider = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA);
        // Readable, but not replaceable.
        using (new FileStream(_providersPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            manager.UpdateProvider(provider.Id, provider.Name, ServerB, KeyB, provider.Model, asyncTranslation: true);
            AssertEngineUses(ServerB, KeyB);
            Assert.Equal(ApiKeyStatus.NotSaved, Get(manager, provider.Id).KeyStatus);
            Assert.Equal((ServerA, KeyA), (Get(Open(), provider.Id).BaseUrl, Get(Open(), provider.Id).ApiKey));
        }

        manager.UpdateProviderModel(provider.Id, "other");
        Assert.Equal(ApiKeyStatus.Stored, Get(manager, provider.Id).KeyStatus);
        Assert.Equal((ServerB, KeyB), (Get(Open(), provider.Id).BaseUrl, Get(Open(), provider.Id).ApiKey));
    }

    /// <summary>Same for a key that is only removed: the old address keeps its key until the file names the new one.</summary>
    [Fact]
    public void AKeyIsNotRemovedWhileTheFileStillNamesItsServer()
    {
        var manager = Open();
        var provider = manager.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA);
        using (new FileStream(_providersPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            manager.UpdateProvider(provider.Id, provider.Name, ServerB, apiKey: null, provider.Model, asyncTranslation: true);
            AssertEngineUses(ServerB, null);
            Assert.Equal((ServerA, KeyA), (Get(Open(), provider.Id).BaseUrl, Get(Open(), provider.Id).ApiKey));
        }
        AssertEngineUses(ServerA, KeyA); // the last manager opened
        manager.UpdateProviderModel(provider.Id, "other");
        AssertEngineUses(ServerB, null);
        Assert.Equal((ServerB, ""), (Get(Open(), provider.Id).BaseUrl, Get(Open(), provider.Id).ApiKey));
    }

    [Fact]
    public void AKeyThatIsNotSavedYetDoesNotGoToAnAddressFromAnotherWindow()
    {
        var first = Open();
        var provider = first.AddProvider("lan", baseUrl: ServerA, apiKey: KeyA);
        var second = Open();
        using (new FileStream(_dataKeyPath, FileMode.Open, FileAccess.Read, FileShare.None))
            second.UpdateProvider(provider.Id, provider.Name, ServerA, "typed-for-a-4444", provider.Model, asyncTranslation: true);
        Assert.Equal(("typed-for-a-4444", ApiKeyStatus.NotSaved), (Get(second, provider.Id).ApiKey, Get(second, provider.Id).KeyStatus));

        first.UpdateProvider(provider.Id, provider.Name, ServerB, KeyB, provider.Model, asyncTranslation: true);

        // Delivered at once: both managers share the broker of this process.
        Assert.Equal((ServerB, KeyB), (Get(second, provider.Id).BaseUrl, Get(second, provider.Id).ApiKey));
    }

    [Fact]
    public async Task ATestOfASavedProviderSendsNoWithheldKey()
    {
        var seen = new List<string?>();
        using var handler = new Handler(request =>
        {
            seen.Add(request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"m"}]}""") };
        });
        var manager = Open(handler);
        var provider = manager.AddProvider("openai", apiKey: KeyA);
        using (new FileStream(_dataKeyPath, FileMode.Open, FileAccess.Read, FileShare.None))
            manager.UpdateProvider(provider.Id, provider.Name, ServerB, apiKey: null, provider.Model, asyncTranslation: true);

        Assert.True((await manager.TestAndFetchModelsAsync(provider.Id)).Success);

        Assert.Equal([null], seen);
    }

    // MARK: - The edit form

    [Fact]
    public void TheFormSendsTheStoredKeyOnlyToItsServer()
    {
        var manager = Open();
        var openAi = manager.AddProvider("openai", apiKey: "sk-openai-secret-5555");
        const string stub = "sk-... (Yerel ağ için boş bırakılabilir)";
        const string note = "Adres değişti: kayıtlı anahtar bu sunucuya gönderilmez, gerekiyorsa yeniden gir.";

        var unchanged = new ProviderKeyDraft(openAi, typed: "", openAi.BaseUrl);
        Assert.Equal((null, "sk-openai-secret-5555"), (unchanged.KeyToSave, unchanged.KeyToTest));
        Assert.Equal(("Kayıtlı anahtar korunur: sk-••••5555", "Alan boş bırakılırsa kayıtlı anahtar korunur."), (unchanged.Placeholder, unchanged.Note));
        Assert.True(unchanged.CanRemoveStoredKey);

        // Another provider type was picked, or another address typed.
        var moved = new ProviderKeyDraft(openAi, typed: " ", TranslationProviderManager.GetPreset("groq").BaseUrl);
        Assert.Equal((null, ""), (moved.KeyToSave, moved.KeyToTest));
        Assert.Equal((stub, note), (moved.Placeholder, moved.Note));
        Assert.False(moved.CanRemoveStoredKey);
        LanguageState.Shared.Language = UILanguage.En;
        Assert.Equal("The address changed: the saved key is not sent to this server, enter it again if needed.", moved.Note);
        LanguageState.Shared.Language = UILanguage.Tr;

        var typed = new ProviderKeyDraft(openAi, typed: " gsk-new ", TranslationProviderManager.GetPreset("groq").BaseUrl);
        Assert.Equal(("gsk-new", "gsk-new", null), (typed.KeyToSave, typed.KeyToTest, typed.Note));

        // Nothing is said while there is no address yet.
        var noAddress = new ProviderKeyDraft(openAi, typed: "", address: "");
        Assert.Equal((null, ""), (noAddress.KeyToSave, noAddress.KeyToTest));
        Assert.False(noAddress.DropsStoredKeyForNewAddress);

        var removed = new ProviderKeyDraft(openAi, typed: "", openAi.BaseUrl, removeStored: true);
        Assert.Equal(("", "", "Kayıtlı anahtar kaydedilince silinecek."), (removed.KeyToSave, removed.KeyToTest, removed.Note));
        manager.UpdateProvider(openAi.Id, openAi.Name, openAi.BaseUrl, removed.KeyToSave, openAi.Model, asyncTranslation: true);
        Assert.Equal("", Get(Open(), openAi.Id).ApiKey);
    }

    [Fact]
    public void TheFormOfANewProviderOrOneWithoutAKeyHasNothingToSay()
    {
        var added = new ProviderKeyDraft(saved: null, typed: "", "https://api.groq.com/openai/v1");
        Assert.Equal(("", "", null), (added.KeyToSave, added.KeyToTest, added.Note));
        var keyless = new ProviderKeyDraft(new TranslationProviderProfile { PresetId = "lan", BaseUrl = ServerA }, typed: "", ServerB);
        Assert.Equal((null, "", null), (keyless.KeyToSave, keyless.KeyToTest, keyless.Note));
        Assert.False(keyless.CanRemoveStoredKey);
    }

    [Fact]
    public void TheFormTellsAnUnreadableKeyFromAWithheldOne()
    {
        var unreadable = new TranslationProviderProfile { PresetId = "openai", BaseUrl = "https://api.openai.com/v1", KeyStatus = ApiKeyStatus.Unreadable };
        var draft = new ProviderKeyDraft(unreadable, typed: "", unreadable.BaseUrl);
        Assert.Equal((null, "", "API anahtarı okunamadı. Alan boş bırakılırsa anahtar silinmez."), (draft.KeyToSave, draft.KeyToTest, draft.Note));
        Assert.True(new ProviderKeyDraft(unreadable, typed: "", ServerB).DropsStoredKeyForNewAddress);

        var withheld = unreadable with { BaseUrl = ServerB, KeyBaseUrl = ServerA, KeyStatus = ApiKeyStatus.Withheld };
        Assert.True(new ProviderKeyDraft(withheld, typed: "", ServerB).DropsStoredKeyForNewAddress);
        Assert.Equal("Alan boş bırakılırsa kayıtlı anahtar korunur.", new ProviderKeyDraft(withheld, typed: "", ServerA).Note);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
