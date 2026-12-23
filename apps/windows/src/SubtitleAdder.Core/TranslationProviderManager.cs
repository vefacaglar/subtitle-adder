using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using SubtitleAdder.EngineKit;
using static SubtitleAdder.Core.Strings;

namespace SubtitleAdder.Core;

/// <summary>
/// Built-in configuration template for an OpenAI-compatible translation API provider or local LAN server.
/// </summary>
public sealed record TranslationProviderPreset(
    string Id,
    string RawName,
    string BaseUrl,
    bool RequiresApiKey,
    IReadOnlyList<string> SuggestedModels,
    bool LocalizeName = false)
{
    public string Name => LocalizeName ? L(RawName) : RawName;
}

/// <summary>How the API key of a provider in memory relates to the stored one.</summary>
public enum ApiKeyStatus
{
    /// <summary>As stored: the encrypted key, or none.</summary>
    Stored,

    /// <summary>There is, or may be, a stored key that cannot be read. It is kept until a new one is entered.</summary>
    Unreadable,

    /// <summary>The change could not be stored: it holds for this session and is tried again with every save.</summary>
    NotSaved,

    /// <summary>A plain-text key of an earlier version that could not be encrypted yet: in use, and still in the file.</summary>
    PlaintextOnDisk,
}

/// <summary>
/// A saved translation provider configuration profile (cloud API or LAN server).
/// </summary>
public sealed record TranslationProviderProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string PresetId { get; init; } = "custom";
    public string BaseUrl { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public string Model { get; init; } = "";
    public bool AsyncTranslation { get; init; } = true;
    public IReadOnlyList<string> DiscoveredModels { get; init; } = [];

    [JsonIgnore]
    public ApiKeyStatus KeyStatus { get; init; }

    [JsonIgnore]
    public string PresetName => TranslationProviderManager.GetPreset(PresetId).Name;

    [JsonIgnore]
    public string MaskedApiKey
    {
        get
        {
            var trimmed = ApiKey.Trim();
            var masked = trimmed.Length switch
            {
                0 => L("Anahtar yok"),
                <= 4 => "••••",
                <= 8 => $"••••{trimmed[^4..]}",
                _ => $"{trimmed[..3]}••••{trimmed[^4..]}",
            };
            return KeyStatus switch
            {
                ApiKeyStatus.Unreadable => L("Anahtar okunamadı"),
                ApiKeyStatus.NotSaved => $"{masked} · {L("API anahtarı kaydedilemedi. Yeniden girip tekrar dene.")}",
                _ => masked,
            };
        }
    }

    /// <summary>Keeps the key out of <see cref="object.ToString"/>, and so out of logs and crash reports.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Id = {Id}, PresetId = {PresetId}, Name = {Name}");
        return true;
    }

    [JsonIgnore]
    public IReadOnlyList<string> AvailableModels
    {
        get
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in DiscoveredModels)
            {
                if (!string.IsNullOrWhiteSpace(m) && seen.Add(m.Trim()))
                    result.Add(m.Trim());
            }
            if (DiscoveredModels.Count == 0 || !string.Equals(PresetId, "lan", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var m in TranslationProviderManager.GetPreset(PresetId).SuggestedModels)
                {
                    if (!string.IsNullOrWhiteSpace(m) && seen.Add(m.Trim()))
                        result.Add(m.Trim());
                }
            }
            if (!string.IsNullOrWhiteSpace(Model) && seen.Add(Model.Trim()))
            {
                result.Insert(0, Model.Trim());
            }
            return result;
        }
    }
}

/// <summary>
/// Manages multiple OpenAI-compatible API translation providers (OpenCode Go, OpenRouter, OpenAI, DeepSeek,
/// Groq, Google Gemini, LAN Ollama/LM Studio, Custom), persists them to <c>translation-providers.json</c> and their API
/// keys, encrypted, to the files of <see cref="ProviderKeyStore"/> next to it (<c>apiKey</c> in the JSON stays empty),
/// and synchronizes the active provider with <see cref="ExternalLlmState.Shared"/>.
/// </summary>
public sealed partial class TranslationProviderManager : ObservableObject
{
    // https://opencode.ai/v2/docs/console/go/ — discovery uses /inference/go/v1/models.
    private const string OpenCodeGoBaseUrl = "https://opencode.ai/inference/go/openai/v1";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static IReadOnlyList<TranslationProviderPreset> Presets { get; } =
    [
        new(
            Id: "opencode-go",
            RawName: "OpenCode Go",
            BaseUrl: OpenCodeGoBaseUrl,
            RequiresApiKey: true,
            SuggestedModels: ["glm-5.3-flash", "kimi-k3.1-pro", "minimax-m3.1-flash", "deepseek-v4.1-flash", "deepseek-v4-pro"]),
        new(
            Id: "openrouter",
            RawName: "OpenRouter",
            BaseUrl: "https://openrouter.ai/api/v1",
            RequiresApiKey: true,
            SuggestedModels: ["google/gemma-3-27b-it", "deepseek/deepseek-chat-v3-0324", "qwen/qwen-2.5-72b-instruct", "openai/gpt-4o-mini"]),
        new(
            Id: "openai",
            RawName: "OpenAI",
            BaseUrl: "https://api.openai.com/v1",
            RequiresApiKey: true,
            SuggestedModels: ["gpt-4o-mini", "gpt-4.1-mini", "gpt-4.1-nano"]),
        new(
            Id: "deepseek",
            RawName: "DeepSeek",
            BaseUrl: "https://api.deepseek.com/v1",
            RequiresApiKey: true,
            SuggestedModels: ["deepseek-chat"]),
        new(
            Id: "groq",
            RawName: "Groq",
            BaseUrl: "https://api.groq.com/openai/v1",
            RequiresApiKey: true,
            SuggestedModels: ["llama-3.3-70b-versatile", "gemma2-9b-it"]),
        new(
            Id: "gemini",
            RawName: "Google Gemini",
            BaseUrl: "https://generativelanguage.googleapis.com/v1beta/openai",
            RequiresApiKey: true,
            SuggestedModels: ["gemini-2.5-flash", "gemini-2.5-pro"]),
        new(
            Id: "lan",
            RawName: K("Yerel Ağ (Ollama / LM Studio)"),
            BaseUrl: "http://127.0.0.1:11434",
            RequiresApiKey: false,
            SuggestedModels: ["gemma4:e4b", "qwen3.5:4b"],
            LocalizeName: true),
        new(
            Id: "custom",
            RawName: K("Özel (OpenAI Uyumlu)"),
            BaseUrl: "",
            RequiresApiKey: true,
            SuggestedModels: [],
            LocalizeName: true),
    ];

    public static TranslationProviderPreset GetPreset(string? presetId) =>
        Presets.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase))
        ?? Presets[^1];

    public static string DefaultFilePath { get; } = Path.Combine(
        AppDataFolder.Root,
        "translation-providers.json");

    public static TranslationProviderManager Shared { get; } = new();

    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private readonly Lock _lock = new();
    private readonly HttpClient _http;
    private readonly ProviderKeyStore _keys;
    private readonly StateSyncBroker _broker;
    private readonly IDisposable _brokerSubscription;
    private List<TranslationProviderProfile> _providers = [];
    private Guid? _activeProviderId;
    private FileProblem _fileProblem;
    private bool _isTesting;

    public TranslationProviderManager(string? filePath = null, HttpMessageHandler? httpHandler = null, StateSyncBroker? broker = null)
    {
        FilePath = Path.GetFullPath(filePath ?? DefaultFilePath);
        _keys = new ProviderKeyStore(Path.GetDirectoryName(FilePath)!);
        _broker = broker ?? StateSyncBroker.Shared;
        _http = httpHandler is not null
            ? new HttpClient(httpHandler) { Timeout = TimeSpan.FromSeconds(8) }
            : new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        LoadFromDisk();
        SyncToEngineState();
        _brokerSubscription = _broker.Subscribe(StateSyncTopics.Providers, OnBrokerEvent);
    }

    public string FilePath { get; }

    public event EventHandler? Changed;

    public IReadOnlyList<TranslationProviderProfile> Providers
    {
        get
        {
            lock (_lock) return [.. _providers];
        }
    }

    public Guid? ActiveProviderId
    {
        get
        {
            lock (_lock) return _activeProviderId;
        }
        set => SetActiveProvider(value);
    }

    public TranslationProviderProfile? ActiveProvider
    {
        get
        {
            lock (_lock)
            {
                return _activeProviderId is { } id
                    ? _providers.FirstOrDefault(p => p.Id == id)
                    : null;
            }
        }
    }

    public bool IsExternalProviderActive => ActiveProvider is not null;

    public bool IsTesting
    {
        get => _isTesting;
        private set => SetProperty(ref _isTesting, value);
    }

    public TranslationProviderProfile AddProvider(
        string presetId,
        string? name = null,
        string? baseUrl = null,
        string? apiKey = null,
        string? model = null,
        bool asyncTranslation = true,
        bool setActive = true)
    {
        var preset = GetPreset(presetId);
        var resolvedName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : preset.Name;
        var resolvedUrl = !string.IsNullOrWhiteSpace(baseUrl) ? baseUrl.Trim() : preset.BaseUrl;
        var resolvedKey = (apiKey ?? "").Trim();
        var resolvedModel = !string.IsNullOrWhiteSpace(model)
            ? model.Trim()
            : (preset.SuggestedModels.FirstOrDefault() ?? "");

        var profile = new TranslationProviderProfile
        {
            Id = Guid.NewGuid(),
            Name = resolvedName,
            PresetId = preset.Id,
            BaseUrl = resolvedUrl,
            Model = resolvedModel,
            AsyncTranslation = asyncTranslation,
            DiscoveredModels = [],
        };

        lock (_lock)
        {
            if (resolvedKey.Length > 0) profile = StoreEnteredKey(profile, resolvedKey);
            _providers.Add(profile);
            if (setActive)
            {
                _activeProviderId = profile.Id;
            }
            SaveToDiskLocked();
        }

        SyncToEngineState();
        NotifyStateChanged();
        return profile;
    }

    /// <summary>
    /// An empty <paramref name="apiKey"/> deletes the stored key, unless that key could not be read: the form was empty for
    /// that reason only, and the key is kept.
    /// </summary>
    public void UpdateProvider(
        Guid id,
        string name,
        string baseUrl,
        string apiKey,
        string model,
        bool asyncTranslation)
    {
        var updated = false;
        lock (_lock)
        {
            var index = _providers.FindIndex(p => p.Id == id);
            if (index < 0) return;
            var existing = _providers[index];
            var preset = GetPreset(existing.PresetId);
            var next = existing with
            {
                Name = !string.IsNullOrWhiteSpace(name) ? name.Trim() : preset.Name,
                BaseUrl = (baseUrl ?? "").Trim(),
                Model = (model ?? "").Trim(),
                AsyncTranslation = asyncTranslation,
            };
            var enteredKey = (apiKey ?? "").Trim();
            _providers[index] = enteredKey == existing.ApiKey ? next : StoreEnteredKey(next, enteredKey);
            SaveToDiskLocked();
            updated = true;
        }

        if (updated)
        {
            SyncToEngineState();
            NotifyStateChanged();
        }
    }

    public void UpdateProviderModel(Guid id, string model)
    {
        var updated = false;
        lock (_lock)
        {
            var index = _providers.FindIndex(p => p.Id == id);
            if (index < 0) return;
            var existing = _providers[index];
            var nextModel = (model ?? "").Trim();
            if (existing.Model == nextModel) return;
            _providers[index] = existing with { Model = nextModel };
            SaveToDiskLocked();
            updated = true;
        }

        if (updated)
        {
            SyncToEngineState();
            NotifyStateChanged();
        }
    }

    public void RemoveProvider(Guid id)
    {
        var removed = false;
        lock (_lock)
        {
            var count = _providers.RemoveAll(p => p.Id == id);
            if (count > 0)
            {
                if (_activeProviderId == id)
                {
                    _activeProviderId = null;
                }
                SaveToDiskLocked();
                _keys.Remove(id);
                removed = true;
            }
        }

        if (removed)
        {
            SyncToEngineState();
            NotifyStateChanged();
        }
    }

    public void SetActiveProvider(Guid? id)
    {
        var changed = false;
        lock (_lock)
        {
            Guid? resolved = null;
            if (id is { } targetId && _providers.Any(p => p.Id == targetId))
            {
                resolved = targetId;
            }
            if (_activeProviderId != resolved)
            {
                _activeProviderId = resolved;
                SaveToDiskLocked();
                changed = true;
            }
        }

        SyncToEngineState();
        if (changed)
        {
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Synchronizes <see cref="ActiveProvider"/> into <see cref="ExternalLlmState.Shared"/> (<c>Enabled</c>, <c>Url</c>,
    /// <c>Model</c>, and <c>ApiKey</c>).
    /// </summary>
    public void SyncToEngineState()
    {
        lock (_lock)
        {
            var index = _providers.FindIndex(p => p.Id == _activeProviderId);
            if (index < 0 || string.IsNullOrWhiteSpace(_providers[index].BaseUrl))
            {
                ExternalLlmState.Shared.Set(enabled: false, url: "", model: "", apiKey: "");
                return;
            }
            // The key files may have been locked only for a moment.
            if (_providers[index].KeyStatus == ApiKeyStatus.Unreadable) _providers[index] = ReadKey(_providers[index]);
            var active = _providers[index];
            ExternalLlmState.Shared.Set(
                enabled: true, active.BaseUrl.Trim(), active.Model.Trim(), active.ApiKey, apiKeyUnreadable: IsKeyMissing(active));
        }
    }

    /// <summary>The provider needs a key and has one that cannot be read, so a request could only be rejected.</summary>
    private static bool IsKeyMissing(TranslationProviderProfile provider) =>
        provider.KeyStatus == ApiKeyStatus.Unreadable && GetPreset(provider.PresetId).RequiresApiKey;

    public void UpdateProviderDiscoveredModels(Guid id, IReadOnlyList<string> discoveredModels, string? selectedModel = null)
    {
        var updated = false;
        lock (_lock)
        {
            var idx = _providers.FindIndex(p => p.Id == id);
            if (idx < 0) return;
            var current = _providers[idx];
            var nextModel = !string.IsNullOrWhiteSpace(selectedModel)
                ? selectedModel.Trim()
                : (!string.IsNullOrWhiteSpace(current.Model) ? current.Model : (discoveredModels.FirstOrDefault() ?? ""));
            _providers[idx] = current with
            {
                DiscoveredModels = [.. discoveredModels],
                Model = nextModel,
            };
            SaveToDiskLocked();
            updated = true;
        }
        if (updated)
        {
            SyncToEngineState();
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Models found by the LAN server test of the settings; they concern the LAN provider only, whichever one is active.
    /// </summary>
    internal void UpdateLanDiscoveredModels(IReadOnlyList<string> discoveredModels, string? selectedModel)
    {
        if (Providers.FirstOrDefault(IsLan) is { } lan) UpdateProviderDiscoveredModels(lan.Id, discoveredModels, selectedModel);
    }

    /// <summary>
    /// The key for the LAN server at <paramref name="baseUrl"/> (normalized): the one saved with the LAN provider, if that
    /// provider has the same address. Never the key of another provider.
    /// </summary>
    internal string LanServerKey(string baseUrl) =>
        Providers.FirstOrDefault(p => IsLan(p) && string.Equals(
            SubtitleViewModel.NormalizeExternalBaseUrl(p.BaseUrl), baseUrl, StringComparison.OrdinalIgnoreCase))?.ApiKey ?? "";

    private static bool IsLan(TranslationProviderProfile provider) =>
        string.Equals(provider.PresetId, "lan", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns true if <paramref name="url"/> belongs to a remote cloud provider endpoint (OpenCode Go, OpenRouter,
    /// OpenAI, DeepSeek, Groq, Gemini) and must therefore never overwrite the local LAN server configuration.
    /// </summary>
    public static bool IsCloudProviderUrl(string? url)
    {
        var trimmed = (url ?? "").Trim();
        if (trimmed.Length == 0) return false;
        foreach (var preset in Presets)
        {
            if (!string.Equals(preset.Id, "lan", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(preset.BaseUrl) &&
                trimmed.StartsWith(preset.BaseUrl.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return trimmed.Contains("opencode.ai", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("api.deepseek.com", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("api.groq.com", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Migrates or synchronizes existing LAN/Ollama settings from <paramref name="viewModel"/> into saved providers on startup
    /// so upgrading users never lose their active Ollama configuration or models.
    /// </summary>
    public void EnsureMigratedFromViewModel(SubtitleViewModel? viewModel)
    {
        if (viewModel is null) return;

        var vmUrl = (viewModel.ExternalLlmUrl ?? "").Trim();
        var vmModel = (viewModel.ExternalLlmModel ?? "").Trim();
        var vmAsync = viewModel.ExternalLlmAsync;
        var vmEnabled = viewModel.ExternalLlmEnabled;

        if (!string.IsNullOrWhiteSpace(vmUrl) && !IsCloudProviderUrl(vmUrl))
        {
            TranslationProviderProfile? lanProfile = null;
            var changed = false;
            lock (_lock)
            {
                lanProfile = _providers.FirstOrDefault(p =>
                    string.Equals(p.PresetId, "lan", StringComparison.OrdinalIgnoreCase));

                if (lanProfile is null && (_providers.Count == 0 || vmEnabled))
                {
                    var preset = GetPreset("lan");
                    lanProfile = new TranslationProviderProfile
                    {
                        Id = Guid.NewGuid(),
                        Name = preset.Name,
                        PresetId = "lan",
                        BaseUrl = vmUrl,
                        ApiKey = "",
                        Model = vmModel,
                        AsyncTranslation = vmAsync,
                        DiscoveredModels = viewModel.ExternalLlmModels.Count > 0 ? [.. viewModel.ExternalLlmModels] : [],
                    };
                    _providers.Add(lanProfile);
                    if (vmEnabled && _activeProviderId is null)
                    {
                        _activeProviderId = lanProfile.Id;
                    }
                    SaveToDiskLocked();
                    changed = true;
                }
                else if (lanProfile is not null)
                {
                    var idx = _providers.FindIndex(p => p.Id == lanProfile.Id);
                    if (idx >= 0)
                    {
                        var updatedModel = !string.IsNullOrWhiteSpace(vmModel) ? vmModel : lanProfile.Model;
                        var updatedModels = viewModel.ExternalLlmModels.Count > 0
                            ? [.. viewModel.ExternalLlmModels]
                            : lanProfile.DiscoveredModels;
                        var nextProfile = lanProfile with
                        {
                            BaseUrl = vmUrl,
                            Model = updatedModel,
                            AsyncTranslation = vmAsync,
                            DiscoveredModels = updatedModels,
                        };
                        if (nextProfile != lanProfile)
                        {
                            _providers[idx] = nextProfile;
                            changed = true;
                        }
                        if (vmEnabled && _activeProviderId is null)
                        {
                            _activeProviderId = lanProfile.Id;
                            changed = true;
                        }
                        if (changed)
                        {
                            SaveToDiskLocked();
                        }
                    }
                }
            }

            if (changed)
            {
                SyncToEngineState();
                NotifyStateChanged();
            }
        }

        if (IsExternalProviderActive)
        {
            ApplyToViewModel(viewModel);
        }
    }

    /// <summary>
    /// Keeps the saved LAN/Ollama provider synchronized when the user edits the LAN LLM section in Settings.
    /// Never overwrites the LAN provider with a cloud provider URL.
    /// </summary>
    public void SyncFromLegacyLanSettings(SubtitleViewModel? viewModel)
    {
        if (viewModel is null) return;
        var vmUrl = (viewModel.ExternalLlmUrl ?? "").Trim();
        var vmModel = (viewModel.ExternalLlmModel ?? "").Trim();
        var vmAsync = viewModel.ExternalLlmAsync;
        var vmEnabled = viewModel.ExternalLlmEnabled;

        if (!string.IsNullOrWhiteSpace(vmUrl) && !IsCloudProviderUrl(vmUrl))
        {
            lock (_lock)
            {
                var existing = _providers.FirstOrDefault(p =>
                    string.Equals(p.PresetId, "lan", StringComparison.OrdinalIgnoreCase));
                var activeIsCloud = _activeProviderId is { } curActiveId &&
                    _providers.FirstOrDefault(p => p.Id == curActiveId) is { } curActive &&
                    !string.Equals(curActive.PresetId, "lan", StringComparison.OrdinalIgnoreCase);

                if (existing is not null)
                {
                    var idx = _providers.FindIndex(p => p.Id == existing.Id);
                    var discovered = viewModel.ExternalLlmModels.Count > 0
                        ? [.. viewModel.ExternalLlmModels]
                        : existing.DiscoveredModels;
                    _providers[idx] = existing with
                    {
                        BaseUrl = vmUrl,
                        Model = !string.IsNullOrWhiteSpace(vmModel) ? vmModel : existing.Model,
                        AsyncTranslation = vmAsync,
                        DiscoveredModels = discovered,
                    };
                    if (vmEnabled && !activeIsCloud)
                    {
                        _activeProviderId = existing.Id;
                    }
                    else if (!vmEnabled && _activeProviderId == existing.Id)
                    {
                        _activeProviderId = null;
                    }
                    SaveToDiskLocked();
                }
                else if (vmEnabled)
                {
                    var preset = GetPreset("lan");
                    var created = new TranslationProviderProfile
                    {
                        Id = Guid.NewGuid(),
                        Name = preset.Name,
                        PresetId = "lan",
                        BaseUrl = vmUrl,
                        ApiKey = "",
                        Model = vmModel,
                        AsyncTranslation = vmAsync,
                        DiscoveredModels = viewModel.ExternalLlmModels.Count > 0 ? [.. viewModel.ExternalLlmModels] : [],
                    };
                    _providers.Add(created);
                    if (!activeIsCloud)
                    {
                        _activeProviderId = created.Id;
                    }
                    SaveToDiskLocked();
                }
            }
            SyncToEngineState();
            NotifyStateChanged();
        }
        else if (!vmEnabled)
        {
            if (ActiveProvider is { } active && string.Equals(active.PresetId, "lan", StringComparison.OrdinalIgnoreCase))
            {
                SetActiveProvider(null);
            }
        }
    }

    /// <summary>
    /// Synchronizes the active provider into both <see cref="ExternalLlmState.Shared"/> and <paramref name="viewModel"/>.
    /// When a non-LAN cloud provider is active, preserves <see cref="SubtitleViewModel.ExternalLlmUrl"/> and
    /// <see cref="SubtitleViewModel.ExternalLlmModel"/> so the user's local LAN address (<c>mac-studio.local</c>) is never overwritten.
    /// </summary>
    public void ApplyToViewModel(SubtitleViewModel? viewModel)
    {
        SyncToEngineState();
        if (viewModel is null) return;
        var active = ActiveProvider;
        if (active is not null && !string.IsNullOrWhiteSpace(active.BaseUrl))
        {
            var isLan = string.Equals(active.PresetId, "lan", StringComparison.OrdinalIgnoreCase);
            if (isLan)
            {
                viewModel.ActiveProviderName = null;
                viewModel.ActiveProviderModel = null;
                viewModel.ActiveProviderAsync = false;
                if (!IsCloudProviderUrl(active.BaseUrl))
                {
                    viewModel.ExternalLlmUrl = active.BaseUrl.Trim();
                }
                if (!string.IsNullOrWhiteSpace(active.Model))
                {
                    viewModel.ExternalLlmModel = active.Model.Trim();
                }
                viewModel.ExternalLlmAsync = active.AsyncTranslation;
                viewModel.ExternalLlmEnabled = true;
            }
            else
            {
                viewModel.ActiveProviderName = active.Name;
                viewModel.ActiveProviderModel = active.Model.Trim();
                viewModel.ActiveProviderAsync = active.AsyncTranslation;
            }
        }
        else
        {
            viewModel.ActiveProviderName = null;
            viewModel.ActiveProviderModel = null;
            viewModel.ActiveProviderAsync = false;
            viewModel.ExternalLlmEnabled = false;
        }
        // The view model's setters wrote their own values into the shared state.
        SyncToEngineState();
    }

    /// <summary>
    /// Tests connectivity to a saved provider, fetches available models from <c>/models</c> (or falls back to a minimal
    /// <c>/chat/completions</c> probe for gateways like OpenCode Go that only expose chat completions), merges with
    /// the preset's suggested models, and updates <see cref="TranslationProviderProfile.DiscoveredModels"/>.
    /// </summary>
    public async Task<(bool Success, string Message, IReadOnlyList<string> Models)> TestAndFetchModelsAsync(
        Guid providerId,
        CancellationToken cancellationToken = default)
    {
        var profile = Providers.FirstOrDefault(p => p.Id == providerId);
        if (profile is null)
        {
            return (false, L("Sağlayıcı bulunamadı."), []);
        }
        if (profile.KeyStatus == ApiKeyStatus.Unreadable) profile = ReadKey(profile);
        if (IsKeyMissing(profile))
        {
            return (false, L("%@ için API anahtarı okunamadı. Anahtarı yeniden girip tekrar dene.", profile.Name), profile.AvailableModels);
        }

        var (success, message, models) = await TestAndFetchModelsAsync(
            profile.PresetId,
            profile.BaseUrl,
            profile.ApiKey,
            profile.Model,
            cancellationToken).ConfigureAwait(true);

        if (success && models.Count > 0)
        {
            var updated = false;
            lock (_lock)
            {
                var idx = _providers.FindIndex(p => p.Id == providerId);
                if (idx >= 0)
                {
                    var current = _providers[idx];
                    var nextModel = string.IsNullOrWhiteSpace(current.Model) ? models[0] : current.Model;
                    _providers[idx] = current with
                    {
                        DiscoveredModels = models,
                        Model = nextModel,
                    };
                    SaveToDiskLocked();
                    updated = true;
                }
            }
            if (updated)
            {
                SyncToEngineState();
                NotifyStateChanged();
            }
        }

        return (success, message, models);
    }

    /// <summary>
    /// Tests connectivity and fetches models for arbitrary provider credentials (used both for saved profiles and
    /// the "Add Provider" draft form before saving).
    /// </summary>
    public async Task<(bool Success, string Message, IReadOnlyList<string> Models)> TestAndFetchModelsAsync(
        string presetId,
        string baseUrl,
        string apiKey,
        string? model = null,
        CancellationToken cancellationToken = default)
    {
        var preset = GetPreset(presetId);
        var rawUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        if (rawUrl.Length == 0)
        {
            return (false, L("Lütfen geçerli bir sunucu adresi girin."), preset.SuggestedModels);
        }
        if (!rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            rawUrl = "http://" + rawUrl;
        }
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return (false, L("Lütfen geçerli bir sunucu adresi girin."), preset.SuggestedModels);
        }

        IsTesting = true;
        try
        {
            var resolvedUrl = rawUrl;
            var hostLabel = uri.Host;
            var hasKey = !string.IsNullOrWhiteSpace(apiKey);
            if (await ExternalLlmState.Shared.ResolveLocalHostAsync(uri, hasKey, cancellationToken).ConfigureAwait(true) is { } resolvedIp)
            {
                hostLabel = $"{uri.Host} → {resolvedIp}";
                resolvedUrl = ExternalLlmAddress.WithHost(uri, resolvedIp);
            }
            if (hasKey && !ExternalLlmAddress.KeyTransportAllowed(resolvedUrl))
            {
                return (false, InsecureKeyMessage, preset.SuggestedModels);
            }

            var sw = Stopwatch.StartNew();
            var discovered = new List<string>();
            var reachable = false;
            int? authFailureCode = null;
            string? lastError = null;

            foreach (var endpoint in BuildCandidateModelEndpoints(resolvedUrl))
            {
                try
                {
                    using var req = CreateRequest(HttpMethod.Get, endpoint, apiKey);
                    using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(true);
                    var statusCode = (int)resp.StatusCode;
                    if (statusCode is 401 or 403)
                    {
                        authFailureCode = statusCode;
                        break;
                    }
                    if (resp.IsSuccessStatusCode)
                    {
                        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true);
                        reachable = true;
                        discovered = SubtitleViewModel.ParseSuitableExternalModels(json);
                        if (discovered.Count > 0) break;
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    lastError = RedactKey(ex.Message, apiKey);
                }
            }

            if (authFailureCode is { } code)
            {
                return (false, L("API anahtarı geçersiz veya yetkisiz (HTTP %lld).", (long)code), preset.SuggestedModels);
            }

            // If /models isn't exposed by the gateway (e.g. OpenCode Go or custom proxy), probe /chat/completions with max_tokens: 1.
            if (!reachable)
            {
                var chatEndpoint = BuildChatCompletionsEndpoint(resolvedUrl);
                var testModel = !string.IsNullOrWhiteSpace(model)
                    ? model.Trim()
                    : (preset.SuggestedModels.FirstOrDefault() ?? "gpt-4o-mini");
                var probePayload = JsonSerializer.Serialize(new
                {
                    model = testModel,
                    messages = new[] { new { role = "user", content = "hi" } },
                    max_tokens = 1,
                    stream = false,
                });

                try
                {
                    using var req = CreateRequest(HttpMethod.Post, chatEndpoint, apiKey);
                    req.Content = new StringContent(probePayload, Encoding.UTF8, "application/json");
                    using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(true);
                    var statusCode = (int)resp.StatusCode;
                    if (statusCode is 401 or 403)
                    {
                        return (false, L("API anahtarı geçersiz veya yetkisiz (HTTP %lld).", (long)statusCode), preset.SuggestedModels);
                    }
                    if (resp.IsSuccessStatusCode)
                    {
                        reachable = true;
                    }
                    else
                    {
                        lastError = await ReadProviderErrorAsync(resp, apiKey, cancellationToken).ConfigureAwait(true);
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    lastError = RedactKey(ex.Message, apiKey);
                }
            }

            sw.Stop();
            var suggestedFallback = discovered.Count > 0 && string.Equals(preset.Id, "lan", StringComparison.OrdinalIgnoreCase)
                ? []
                : preset.SuggestedModels;
            var merged = MergeModels(discovered, suggestedFallback, model);
            if (!reachable)
            {
                return (false, L("Sunucuya ulaşılamadı: %@", lastError ?? "timeout"), merged);
            }

            var ms = Math.Max(1, sw.ElapsedMilliseconds);
            return (true, L("Bağlantı başarılı (%@ · %lld ms · %lld uygun model bulundu)",
                hostLabel, ms, (long)merged.Count), merged);
        }
        finally
        {
            IsTesting = false;
        }
    }

    /// <summary>The engine's own message for the same refusal (<c>external_llm_key_insecure</c>).</summary>
    internal static string InsecureKeyMessage =>
        L("API anahtarı şifrelenmemiş bağlantıyla (http) gönderilmez; adresi https:// ile girin.");

    private static string RedactKey(string text, string? apiKey)
    {
        var key = (apiKey ?? "").Trim();
        return key.Length == 0 ? text : text.Replace(key, "[redacted]", StringComparison.Ordinal);
    }

    /// <summary>
    /// Refuses a key that would travel over plain http to a host outside the local network. A redirect never carries the key
    /// on: <see cref="HttpClient"/> drops the <c>Authorization</c> header when it follows one.
    /// </summary>
    private HttpRequestMessage CreateRequest(HttpMethod method, string url, string? apiKey)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "SubtitleAdder/1.0");
        if (IsOpenCodeGoUrl(url) || url == "https://opencode.ai/inference/go/v1/models")
            req.Headers.TryAddWithoutValidation("x-opencode-session", _instanceId);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var trimmedKey = (apiKey ?? "").Trim();
        if (trimmedKey.Length > 0)
        {
            if (!ExternalLlmAddress.KeyTransportAllowed(url)) throw new InvalidOperationException(InsecureKeyMessage);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedKey);
        }
        return req;
    }

    private static async Task<string> ReadProviderErrorAsync(HttpResponseMessage response, string? apiKey, CancellationToken cancellationToken)
    {
        var detail = $"HTTP {(int)response.StatusCode}";
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var bytes = new byte[8192];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(bytes.AsMemory(0, count));
            var error = json.RootElement;
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("error", out var nested)) error = nested;
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)) error = message;
            if (error.ValueKind == JsonValueKind.String) detail += $": {error.GetString()}";
        }
        catch (JsonException) { }
        catch (IOException) { }
        detail = RedactKey(detail, apiKey).Replace('\r', ' ').Replace('\n', ' ');
        return detail[..Math.Min(detail.Length, 1000)];
    }

    internal static IReadOnlyList<string> BuildCandidateModelEndpoints(string resolvedUrl)
    {
        var clean = resolvedUrl.TrimEnd('/');
        if (IsOpenCodeGoUrl(clean))
            return ["https://opencode.ai/inference/go/v1/models"];
        var endpoints = new List<string>();

        void AddUnique(string candidate)
        {
            if (!endpoints.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                endpoints.Add(candidate);
        }

        if (clean.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean[..^"/chat/completions".Length].TrimEnd('/');
        }
        else if (clean.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            AddUnique(clean);
            return endpoints;
        }

        if (clean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith("/openai", StringComparison.OrdinalIgnoreCase))
        {
            AddUnique($"{clean}/models");
        }
        else
        {
            AddUnique($"{clean}/v1/models");
            AddUnique($"{clean}/models");
            AddUnique($"{clean}/api/tags");
        }

        return endpoints;
    }

    internal static string BuildChatCompletionsEndpoint(string resolvedUrl)
    {
        var clean = resolvedUrl.TrimEnd('/');
        if (IsOpenCodeGoUrl(clean))
            return $"{OpenCodeGoBaseUrl}/chat/completions";
        if (clean.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase))
        {
            return clean;
        }
        if (clean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith("/openai", StringComparison.OrdinalIgnoreCase))
        {
            return $"{clean}/chat/completions";
        }
        return $"{clean}/v1/chat/completions";
    }

    private static bool IsOpenCodeGoUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        uri.Scheme == "https" && uri.Authority.Equals("opencode.ai", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.TrimEnd('/') is "/zen/go/v1" or "/zen/go/v1/chat/completions" or
            "/inference/go/v1" or "/inference/go/openai/v1" or "/inference/go/openai/v1/chat/completions";

    private static List<string> MergeModels(
        IEnumerable<string> discovered,
        IEnumerable<string> suggested,
        string? explicitModel)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in discovered)
        {
            var trimmed = item?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                merged.Add(trimmed);
        }
        foreach (var item in suggested)
        {
            var trimmed = item?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                merged.Add(trimmed);
        }
        if (!string.IsNullOrWhiteSpace(explicitModel))
        {
            var trimmed = explicitModel.Trim();
            if (seen.Add(trimmed))
                merged.Insert(0, trimmed);
        }
        return merged;
    }

    private void NotifyStateChanged(bool publishToBroker = true)
    {
        OnPropertyChanged(nameof(Providers));
        OnPropertyChanged(nameof(ActiveProviderId));
        OnPropertyChanged(nameof(ActiveProvider));
        OnPropertyChanged(nameof(IsExternalProviderActive));
        if (publishToBroker) _broker.Publish(StateSyncTopics.Providers, new StateSyncEvent { Topic = StateSyncTopics.Providers, Kind = StateSyncEventKind.ProvidersUpdated, SenderInstanceId = _instanceId, ScopePath = FilePath });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class PersistedState
    {
        public Guid? ActiveProviderId { get; set; }
        public List<TranslationProviderProfile> Providers { get; set; } = [];
    }

    /// <summary>Why the providers file must not simply be overwritten.</summary>
    private enum FileProblem
    {
        None,

        /// <summary>It could not be read: what it holds is merged in before the next save.</summary>
        Unreadable,

        /// <summary>It is not a providers file: a copy is set aside before the next save.</summary>
        Damaged,
    }

    /// <summary><paramref name="state"/> is <c>null</c> when there is nothing to load, or nothing that can be read.</summary>
    private FileProblem ReadState(out PersistedState? state)
    {
        state = null;
        switch (ProviderFiles.Read(FilePath, out var content))
        {
            case ProviderFileState.Missing: return FileProblem.None;
            case ProviderFileState.Unreadable: return FileProblem.Unreadable;
        }
        try
        {
            state = JsonSerializer.Deserialize<PersistedState>(ProviderFiles.Decode(content), JsonOptions);
            return FileProblem.None;
        }
        catch (JsonException)
        {
            return FileProblem.Damaged;
        }
    }

    private void LoadFromDisk()
    {
        lock (_lock)
        {
            _fileProblem = ReadState(out var state);
            if (state is null) return;
            _providers = LoadProvidersLocked(state, out var keysMoved);
            _activeProviderId = state.ActiveProviderId is { } id && _providers.Any(p => p.Id == id)
                ? id
                : null;
            if (keysMoved) SaveToDiskLocked();
        }
    }

    /// <summary>
    /// The providers of a file with their keys. A plain-text key in the file is newer than the encrypted one: every version
    /// that knows the encrypted store leaves the field empty. It is moved there, and stays in the file until that worked.
    /// </summary>
    /// <param name="keysMoved">The file still holds a plain-text key that is now stored encrypted, so it must be rewritten.</param>
    private List<TranslationProviderProfile> LoadProvidersLocked(PersistedState state, out bool keysMoved)
    {
        keysMoved = false;
        var loaded = new List<TranslationProviderProfile>();
        // A null in the file means the default value.
        foreach (var saved in (state.Providers ?? []).OfType<TranslationProviderProfile>())
        {
            var provider = saved with
            {
                Name = saved.Name ?? "",
                PresetId = saved.PresetId ?? "custom",
                BaseUrl = saved.BaseUrl ?? "",
                ApiKey = (saved.ApiKey ?? "").Trim(),
                Model = saved.Model ?? "",
                DiscoveredModels = saved.DiscoveredModels ?? [],
            };
            if (provider.ApiKey.Length > 0)
            {
                provider = EncryptPlaintextKey(provider);
                keysMoved |= provider.KeyStatus == ApiKeyStatus.Stored;
            }
            else if (_providers.FirstOrDefault(p => p.Id == saved.Id) is { KeyStatus: ApiKeyStatus.NotSaved } current)
            {
                provider = provider with { ApiKey = current.ApiKey, KeyStatus = current.KeyStatus };
            }
            else
            {
                provider = ReadKey(provider);
            }
            loaded.Add(provider);
        }
        return loaded;
    }

    private TranslationProviderProfile ReadKey(TranslationProviderProfile provider) =>
        _keys.TryRead(provider.Id, out var key)
            ? provider with { ApiKey = key.Trim(), KeyStatus = ApiKeyStatus.Stored }
            : provider with { ApiKey = "", KeyStatus = ApiKeyStatus.Unreadable };

    /// <summary>Stores a key the user entered, or deletes the stored one when <paramref name="key"/> is empty.</summary>
    private TranslationProviderProfile StoreEnteredKey(TranslationProviderProfile provider, string key)
    {
        var stored = key.Length > 0 ? _keys.Set(provider.Id, key, replaceUnreadable: true) : _keys.Remove(provider.Id);
        return provider with { ApiKey = key, KeyStatus = stored ? ApiKeyStatus.Stored : ApiKeyStatus.NotSaved };
    }

    /// <summary>Moves the plain-text key of an earlier version into the encrypted store, which is left alone if unreadable.</summary>
    private TranslationProviderProfile EncryptPlaintextKey(TranslationProviderProfile provider) => provider with
    {
        KeyStatus = _keys.Set(provider.Id, provider.ApiKey, replaceUnreadable: false)
            ? ApiKeyStatus.Stored
            : ApiKeyStatus.PlaintextOnDisk,
    };

    private void SaveToDiskLocked()
    {
        if (!PrepareSaveLocked()) return;
        for (var i = 0; i < _providers.Count; i++)
        {
            var provider = _providers[i];
            _providers[i] = provider.KeyStatus switch
            {
                ApiKeyStatus.Unreadable => ReadKey(provider),
                ApiKeyStatus.NotSaved => StoreEnteredKey(provider, provider.ApiKey),
                ApiKeyStatus.PlaintextOnDisk => EncryptPlaintextKey(provider),
                _ => provider,
            };
        }
        var state = new PersistedState
        {
            ActiveProviderId = _activeProviderId,
            Providers = [.. _providers.Select(p => p.KeyStatus == ApiKeyStatus.PlaintextOnDisk ? p : p with { ApiKey = "" })],
        };
        // If the write fails, the state is kept in memory for the current session.
        ProviderFiles.Write(FilePath, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, JsonOptions)));
    }

    /// <summary>
    /// Makes sure that a save loses nothing of a file that could not be loaded; <c>false</c> when it must not be replaced.
    /// </summary>
    private bool PrepareSaveLocked()
    {
        if (_fileProblem == FileProblem.Unreadable)
        {
            _fileProblem = ReadState(out var onDisk);
            if (_fileProblem == FileProblem.Unreadable) return false;
            if (onDisk is not null)
            {
                var saved = LoadProvidersLocked(onDisk, out _);
                var known = _providers.Select(p => saved.FirstOrDefault(s => s.Id == p.Id) is { } s
                    ? p with { ApiKey = s.ApiKey, KeyStatus = s.KeyStatus }
                    : p);
                _providers = [.. saved.Where(s => _providers.All(p => p.Id != s.Id)), .. known];
                if (_activeProviderId is null && _providers.Any(p => p.Id == onDisk.ActiveProviderId))
                    _activeProviderId = onDisk.ActiveProviderId;
            }
        }
        if (_fileProblem == FileProblem.Damaged)
        {
            if (!ProviderFiles.SetAside(FilePath)) return false;
            _fileProblem = FileProblem.None;
        }
        return true;
    }

    private void OnBrokerEvent(StateSyncEvent evt)
    {
        if (string.Equals(evt.SenderInstanceId, _instanceId, StringComparison.Ordinal) ||
            !string.Equals(evt.ScopePath, FilePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        LoadFromDisk();
        SyncToEngineState();
        NotifyStateChanged(publishToBroker: false);
    }
}
