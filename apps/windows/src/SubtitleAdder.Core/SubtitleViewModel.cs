using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubtitleAdder.EngineKit;
using static SubtitleAdder.Core.Strings;

namespace SubtitleAdder.Core;

/// <summary>State of the current job, shown in the status bar.</summary>
public abstract record JobStatus
{
    public sealed record Idle : JobStatus;

    public sealed record Working(LocalizedMessage Label, double? Fraction) : JobStatus;

    public sealed record Finished : JobStatus;

    public sealed record Failed(LocalizedMessage Message) : JobStatus;

    public static JobStatus IdleStatus { get; } = new Idle();
    public static JobStatus FinishedStatus { get; } = new Finished();
}

/// <summary>Kind of <see cref="JobStatus"/> for XAML visual states.</summary>
public enum JobStatusKind
{
    Idle,
    Working,
    Finished,
    Failed,
}

public enum JobPurpose
{
    Transcription,
    Translation,
    Diarization,
}

/// <summary>Which text the export uses.</summary>
public enum ExportLanguage
{
    Original,
    Translated,
}

/// <summary>Uncommitted text of the line (or translation) being edited.</summary>
public sealed record TextDraft(Guid Uid, string Text);

/// <summary>"mm:ss.ff" for the line list and timing controls.</summary>
public static class SubtitleTime
{
    public static string Short(double seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"{(int)seconds / 60:00}:{seconds % 60:00.00}");

    /// <summary>Placeholder shown when no line is selected.</summary>
    public const string Placeholder = "––:––.––";
}

/// <summary>
/// The main window's state: settings shown in the toolbar, the job (subtitle generation or translation), the lines
/// and their translations, and the editing commands with undo/redo. Call members on the UI thread; engine events are
/// marshalled through the <see cref="IUiDispatcher"/>. Every property raises <c>PropertyChanged</c>; after a UI
/// language switch <c>PropertyChanged(string.Empty)</c> (all properties) and <see cref="LocalizationChanged"/> are raised.
/// </summary>
public sealed partial class SubtitleViewModel : ObservableObject, IDisposable
{
    public const string DiarizationModelId = "speaker-diarization";
    public const string DefaultModel = "large-v3";
    public const string DefaultTranslationModel = "madlad-3b";
    public static readonly string DefaultTranslationTarget = SubtitleLanguage.English.Code;

    public const string ModelDefaultsKey = "selectedModel";
    public const string LanguageDefaultsKey = "selectedLanguage";
    public const string TranslationModelDefaultsKey = "translationModel";
    public const string TranslationTargetDefaultsKey = "translationTarget";
    public const string DisplayModeDefaultsKey = "subtitleDisplayMode";
    public const string DiarizeDefaultsKey = "diarizeSpeakers";
    public const string SpeakerCountDefaultsKey = "speakerCount";
    public const string OfflineModeDefaultsKey = "offlineMode";
    public const string AutoSaveSubtitleDefaultsKey = "autoSaveSubtitle";
    public const string AutoPlayVideoDefaultsKey = "autoPlayVideo";
    public const string VideoCacheMaxSizeGbDefaultsKey = "videoCacheMaxSizeGb";
    public const int DefaultVideoCacheMaxSizeGb = EncryptedVideoCacheStore.DefaultMaxSizeGb;
    public const int MinVideoCacheMaxSizeGb = EncryptedVideoCacheStore.MinMaxSizeGb;
    public const int MaxVideoCacheMaxSizeGb = EncryptedVideoCacheStore.MaxMaxSizeGb;
    public const int MaxConcurrentTranslations = 1;
    public const string ExternalLlmEnabledDefaultsKey = "externalLlmEnabled";
    public const string ExternalLlmUrlDefaultsKey = "externalLlmUrl";
    public const string ExternalLlmModelDefaultsKey = "externalLlmModel";
    public const string ExternalLlmAsyncDefaultsKey = "externalLlmAsync";

    private readonly ISettingsStore _settings;
    private readonly IUiDispatcher _ui;
    private readonly LanguageState _languageState;
    private readonly EncryptedVideoCacheStore _videoCacheStore;
    private readonly SemaphoreSlim _translationExecutionGate = new(MaxConcurrentTranslations, MaxConcurrentTranslations);

    private string _language;
    private string _model;
    private string _translationTarget;
    private string _translationModel;
    private SubtitleDisplay _displayMode;
    private bool _diarize;
    private int _speakerCount;
    private bool _offlineMode;
    private bool _autoSaveSubtitle;
    private bool _autoPlayVideo;
    private int _videoCacheMaxSizeGb;
    private bool _externalLlmEnabled;
    private string _externalLlmUrl;
    private string _externalLlmModel;
    private bool _externalLlmAsync;
    private bool _isAsyncTranslating;
    private double? _asyncTranslationFraction;
    /// <summary>The job a missing-model failure in offline mode can be retried with ("Çevrimdışı modu kapat ve indir").</summary>
    private Action? _offlineRetry;
    private JobStatus _status = JobStatus.IdleStatus;
    private string? _detectedLanguage;
    private IReadOnlyList<Sentence> _sentences = [];
    private IReadOnlyDictionary<Guid, TranslationEntry> _translations = new Dictionary<Guid, TranslationEntry>();
    private string? _translationLanguage;
    private TextDraft? _translationDraft;
    private Guid? _selection;
    private TextDraft? _draft;
    private LocalizedMessage? _modelNotice;
    private string? _video;
    private string? _loadedSubtitlePath;
    private string? _savedSubtitleName;
    private ExportLanguage _exportLanguage;
    private SubtitleFormat _exportFormat = SubtitleFormat.Srt;

    private CancellationTokenSource? _job;
    private Guid _jobId = Guid.NewGuid();  // only the current job may change the state
    private string? _activeJobVideo;
    private bool _isJobRunning;
    private bool _isRestoringSession;
    private int _openVideoGeneration;
    private readonly Dictionary<string, VideoSessionState> _videoSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly VideoSessionState _nullVideoSession = new();
    private readonly List<QueuedVideoJob> _queuedVideoJobs = [];
    private readonly HashSet<string> _sessionTempFiles = new(StringComparer.OrdinalIgnoreCase);

    internal sealed class VideoSessionState
    {
        public IReadOnlyList<Sentence> Sentences { get; set; } = [];
        public Dictionary<Guid, TranslationEntry> Translations { get; set; } = new();
        public string? DetectedLanguage { get; set; }
        public string? TranslationLanguage { get; set; }
        public string? LoadedSubtitlePath { get; set; }
        public string? SavedSubtitleName { get; set; }

        /// <summary>How often each file next to the video was written: lines saved into one that was written again are not in it any more.</summary>
        public Dictionary<string, int> Saves { get; } = new(StringComparer.OrdinalIgnoreCase);
        public JobStatus Status { get; set; } = JobStatus.IdleStatus;
        public bool IsAsyncTranslating { get; set; }
        public double? AsyncTranslationFraction { get; set; }
        public SubtitleDisplay DisplayMode { get; set; } = SubtitleDisplay.Original;
        public ExportLanguage ExportLanguage { get; set; } = ExportLanguage.Original;

        /// <summary>Set while the lines come from a subtitle track inside the video.</summary>
        public TrackLines? TrackLines { get; set; }

        /// <summary>
        /// The list the running transcription last put into the session, until its result arrives. Still set without a running
        /// one: it stopped on the way, and the lines are only a part.
        /// </summary>
        public IReadOnlyList<Sentence>? StoppedTranscript { get; set; }

        /// <summary>The audio track the user chose in the player, and the one that plays without a choice.</summary>
        public AudioChoice? AudioChoice { get; set; }
        public int? PlayingAudioTrack { get; set; }
    }

    private enum QueuedJobKind
    {
        Generate,
        GenerateAndTranslate,
        Translate,
    }

    private sealed class QueuedVideoJob
    {
        public required string? VideoPath { get; init; }
        public required QueuedJobKind Kind { get; init; }
        public required string SourceLanguage { get; init; }
        public required string TranslationTarget { get; init; }
        public required string Model { get; init; }
        public required string TranslationModel { get; init; }
        public required bool Diarize { get; init; }
        public required int SpeakerCount { get; init; }
        public required bool AutoSave { get; init; }
        public required SubtitleFormat ExportFormat { get; init; }
        public IReadOnlySet<Guid>? SelectedUids { get; init; }
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public SubtitleViewModel(
        ModelCatalog catalog,
        ISettingsStore settings,
        IUiDispatcher? dispatcher = null,
        LanguageState? languageState = null,
        EncryptedVideoCacheStore? videoCacheStore = null)
    {
        Catalog = catalog;
        _settings = settings;
        _ui = dispatcher ?? ImmediateDispatcher.Instance;
        _languageState = languageState ?? LanguageState.Shared;
        _videoCacheStore = videoCacheStore ?? EncryptedVideoCacheStore.Shared;

        var savedLanguage = settings.GetString(LanguageDefaultsKey) ?? "";
        // The old version accepted free text; a code not in the list falls back to automatic.
        _language = SubtitleLanguage.FromCode(savedLanguage) is null ? "" : savedLanguage;
        _model = settings.GetString(ModelDefaultsKey) ?? DefaultModel;
        var savedTarget = settings.GetString(TranslationTargetDefaultsKey) ?? "";
        _translationTarget = SubtitleLanguage.FromCode(savedTarget) is { } target && target != SubtitleLanguage.Automatic
            ? target.Code
            : DefaultTranslationTarget;
        _translationModel = settings.GetString(TranslationModelDefaultsKey) ?? DefaultTranslationModel;
        _displayMode = SubtitleDisplays.Parse(settings.GetString(DisplayModeDefaultsKey)) ?? SubtitleDisplay.Original;
        _diarize = settings.GetBool(DiarizeDefaultsKey) ?? true;
        var savedCount = settings.GetInt(SpeakerCountDefaultsKey) ?? 0;
        _speakerCount = savedCount >= 2 ? savedCount : 0;
        _offlineMode = settings.GetBool(OfflineModeDefaultsKey) ?? true;
        OfflineState.Shared.Enabled = _offlineMode;
        _autoSaveSubtitle = settings.GetBool(AutoSaveSubtitleDefaultsKey) ?? true;
        _autoPlayVideo = settings.GetBool(AutoPlayVideoDefaultsKey) ?? true;
        var savedCacheGb = settings.GetInt(VideoCacheMaxSizeGbDefaultsKey) ?? DefaultVideoCacheMaxSizeGb;
        _videoCacheMaxSizeGb = Math.Clamp(savedCacheGb, MinVideoCacheMaxSizeGb, MaxVideoCacheMaxSizeGb);
        _videoCacheStore.MaxCacheSizeGb = _videoCacheMaxSizeGb;
        _externalLlmEnabled = settings.GetBool(ExternalLlmEnabledDefaultsKey) ?? false;
        _externalLlmUrl = settings.GetString(ExternalLlmUrlDefaultsKey) ?? "";
        _externalLlmModel = settings.GetString(ExternalLlmModelDefaultsKey) ?? "";
        _externalLlmAsync = settings.GetBool(ExternalLlmAsyncDefaultsKey) ?? false;
        ExternalLlmState.Shared.Enabled = _externalLlmEnabled;
        ExternalLlmState.Shared.Url = _externalLlmUrl;
        ExternalLlmState.Shared.Model = _externalLlmModel;

        GenerateCommand = new RelayCommand(Generate, () => Video is not null && !IsWorking);
        GenerateAndTranslateCommand = new RelayCommand(GenerateAndTranslate, () => CanGenerateAndTranslate);
        StartPlaylistCommand = new RelayCommand(StartPlaylist, () => CanStartPlaylist);
        CancelCommand = new RelayCommand(Cancel, () => IsWorking);
        TranslateCommand = new RelayCommand(() => TranslateLines(), () => Sentences.Count > 0 && !IsWorking && !IsTrackFillingLines);
        TranslateSelectedCommand = new RelayCommand(() => TranslateLines(selectedOnly: true), () => CanTranslateSelected);
        UndoCommand = new RelayCommand(Undo, () => CanUndo);
        RedoCommand = new RelayCommand(Redo, () => CanRedo);
        MergeSelectedCommand = new RelayCommand(MergeSelectedWithNext, () => CanMergeSelected);
        DeleteSelectedCommand = new RelayCommand(DeleteSelected, () => Selection is not null);

        UndoStack.Changed += (_, _) => RaiseUndoState();
        Catalog.PropertyChanged += OnCatalogChanged;
        _languageState.LanguageChanged += OnLanguageChanged;

        ReconcileModelSelection();
        ReconcileTranslationTarget();
        ReconcileTranslationModelSelection();
    }

    /// <summary>Shared model catalog; the toolbar and Settings use the same list.</summary>
    public ModelCatalog Catalog { get; }

    /// <summary>The editing history (the window's undo manager on macOS).</summary>
    public UndoStack UndoStack { get; } = new();

    /// <summary>Raised (on the UI thread) after the UI language changed and every property was re-raised.</summary>
    public event EventHandler? LocalizationChanged;

    // MARK: - Persisted choices

    /// <summary>Speech language code; empty means automatic detection. Persistent.</summary>
    public string Language
    {
        get => _language;
        set
        {
            if (!SetProperty(ref _language, value)) return;
            _settings.SetString(LanguageDefaultsKey, value);
            ModelNotice = null;
            OnPropertyChanged(nameof(AvailableModels));
            OnPropertyChanged(nameof(TranslationSource));
            OnPropertyChanged(nameof(TranslationTargetHelp));
            OnPropertyChanged(nameof(SelectedLanguage));
            ReconcileModelSelection();
            ReconcileTranslationTarget();
        }
    }

    /// <summary>The <see cref="Language"/> as a picker item.</summary>
    public SubtitleLanguage SelectedLanguage
    {
        get => SubtitleLanguage.FromCode(_language) ?? SubtitleLanguage.Automatic;
        set => Language = value?.Code ?? "";
    }

    /// <summary>Transcription model id. Persistent.</summary>
    public string Model
    {
        get => _model;
        set
        {
            if (!SetProperty(ref _model, value)) return;
            _settings.SetString(ModelDefaultsKey, value);
            ModelNotice = null;
            OnPropertyChanged(nameof(ModelName));
        }
    }

    /// <summary>The selected model's localized name (the closed toolbar picker shows only this).</summary>
    public string ModelName => ModelLabel.Name(_model);

    /// <summary>Target language used in the translation request; persistent.</summary>
    public string TranslationTarget
    {
        get => _translationTarget;
        set
        {
            if (!SetProperty(ref _translationTarget, value)) return;
            _settings.SetString(TranslationTargetDefaultsKey, value);
        }
    }

    /// <summary>Translation model (chosen in the toolbar or Settings, persistent).</summary>
    public string TranslationModel
    {
        get => _translationModel;
        set
        {
            if (!SetProperty(ref _translationModel, value)) return;
            _settings.SetString(TranslationModelDefaultsKey, value);
            OnPropertyChanged(nameof(TranslationModelName));
        }
    }

    /// <summary>The selected translation model's localized name (shown in the toolbar picker).</summary>
    public string TranslationModelName
    {
        get
        {
            if (!IsExternalLlmActive) return ModelLabel.Name(_translationModel);
            var activeProviderName = _activeProviderName ?? TranslationProviderManager.Shared.ActiveProvider?.Name?.Trim();
            if (!string.IsNullOrWhiteSpace(activeProviderName))
            {
                var cloudModel = !string.IsNullOrWhiteSpace(_activeProviderModel)
                    ? _activeProviderModel.Trim()
                    : (!string.IsNullOrWhiteSpace(ExternalLlmState.Shared.Model) ? ExternalLlmState.Shared.Model.Trim() : null);
                return !string.IsNullOrWhiteSpace(cloudModel)
                    ? $"{activeProviderName}: {cloudModel}"
                    : activeProviderName;
            }
            var modelText = !string.IsNullOrWhiteSpace(_externalLlmModel) ? _externalLlmModel.Trim() : L("Harici LLM");
            return IsExternalAsyncActive ? L("Harici: %@ (Asenkron)", modelText) : L("Harici: %@", modelText);
        }
    }

    /// <summary>Whether the subtitle over the video shows the original or the translation; persistent.</summary>
    public SubtitleDisplay DisplayMode
    {
        get => _displayMode;
        set
        {
            if (!SetProperty(ref _displayMode, value)) return;
            if (!_isRestoringSession) GetOrCreateSession(_video).DisplayMode = value;
            _settings.SetString(DisplayModeDefaultsKey, value.RawValue());
            if (HasTranslations)
            {
                if (value == SubtitleDisplay.Translation) ExportLanguage = ExportLanguage.Translated;
                else if (value == SubtitleDisplay.Original) ExportLanguage = ExportLanguage.Original;
            }
        }
    }

    /// <summary>Separate speakers while transcribing (<c>--diarize</c>); persistent, on by default.</summary>
    public bool Diarize
    {
        get => _diarize;
        set
        {
            if (!SetProperty(ref _diarize, value)) return;
            _settings.SetBool(DiarizeDefaultsKey, value);
        }
    }

    /// <summary>Known speaker count; 0 means automatic. Persistent.</summary>
    public int SpeakerCount
    {
        get => _speakerCount;
        set
        {
            if (!SetProperty(ref _speakerCount, value)) return;
            _settings.SetInt(SpeakerCountDefaultsKey, value);
        }
    }

    /// <summary>Choices of the speaker count picker: 0 (automatic) and 2…6 (same as macOS).</summary>
    public static IReadOnlyList<int> SpeakerCountChoices { get; } = [0, 2, 3, 4, 5, 6];

    /// <summary>
    /// Strict offline mode: the engine never uses the network, so missing models are not downloaded. Persistent, on by
    /// default; applied to every engine launch through <see cref="OfflineState.Shared"/>.
    /// </summary>
    public bool OfflineMode
    {
        get => _offlineMode;
        set
        {
            if (!SetProperty(ref _offlineMode, value)) return;
            OfflineState.Shared.Enabled = value;
            _settings.SetBool(OfflineModeDefaultsKey, value);
        }
    }

    /// <summary>Automatically saves the translated subtitle to the video's folder when translation completes; persistent, on by default.</summary>
    public bool AutoSaveSubtitle
    {
        get => _autoSaveSubtitle;
        set
        {
            if (!SetProperty(ref _autoSaveSubtitle, value)) return;
            _settings.SetBool(AutoSaveSubtitleDefaultsKey, value);
        }
    }

    /// <summary>Automatically starts playback when a video is opened or double-clicked; persistent, on by default.</summary>
    public bool AutoPlayVideo
    {
        get => _autoPlayVideo;
        set
        {
            if (!SetProperty(ref _autoPlayVideo, value)) return;
            _settings.SetBool(AutoPlayVideoDefaultsKey, value);
        }
    }

    /// <summary>Per-profile AES-256-GCM encrypted SSD video cache store used by <see cref="BufferedVideoStream"/>.</summary>
    public EncryptedVideoCacheStore VideoCacheStore => _videoCacheStore;

    /// <summary>Maximum disk quota in gigabytes for the AES-256-GCM encrypted video cache; persistent, defaults to 20 GB.</summary>
    public int VideoCacheMaxSizeGb
    {
        get => _videoCacheMaxSizeGb;
        set
        {
            var clamped = Math.Clamp(value, MinVideoCacheMaxSizeGb, MaxVideoCacheMaxSizeGb);
            if (!SetProperty(ref _videoCacheMaxSizeGb, clamped)) return;
            _settings.SetInt(VideoCacheMaxSizeGbDefaultsKey, clamped);
            _videoCacheStore.MaxCacheSizeGb = clamped;
            OnPropertyChanged(nameof(VideoCacheUsedBytes));
            OnPropertyChanged(nameof(VideoCacheUsageText));
        }
    }

    /// <summary>Total bytes currently occupied by encrypted <c>.vcache</c> video chunks on disk.</summary>
    public long VideoCacheUsedBytes => _videoCacheStore.GetTotalUsedBytes();

    /// <summary>Localized summary of current encrypted video cache usage vs. configured GB limit.</summary>
    public string VideoCacheUsageText =>
        L("Şifreli önbellek kullanımı: %@ / %lld GB", FormatByteSize(VideoCacheUsedBytes), (long)_videoCacheMaxSizeGb);

    /// <summary>Deletes all encrypted video cache chunks on disk and refreshes usage properties.</summary>
    public void ClearVideoCache()
    {
        _videoCacheStore.ClearAll();
        OnPropertyChanged(nameof(VideoCacheUsedBytes));
        OnPropertyChanged(nameof(VideoCacheUsageText));
    }

    /// <summary>Formats a byte count as human-readable MB or GB.</summary>
    public static string FormatByteSize(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        var mb = bytes / (1024.0 * 1024.0);
        if (mb < 1024.0)
        {
            return mb < 1.0
                ? string.Create(CultureInfo.CurrentUICulture, $"{mb:0.##} MB")
                : string.Create(CultureInfo.CurrentUICulture, $"{mb:0.#} MB");
        }
        var gb = mb / 1024.0;
        return string.Create(CultureInfo.CurrentUICulture, $"{gb:0.##} GB");
    }

    /// <summary>Uses an external LAN OpenAI-compatible LLM server (LM Studio, Ollama, llama-server) on another machine for translation.</summary>
    public bool ExternalLlmEnabled
    {
        get => _externalLlmEnabled;
        set
        {
            if (!SetProperty(ref _externalLlmEnabled, value)) return;
            if (string.IsNullOrWhiteSpace(_activeProviderName))
            {
                ExternalLlmState.Shared.Enabled = value;
            }
            _settings.SetBool(ExternalLlmEnabledDefaultsKey, value);
            OnPropertyChanged(nameof(IsExternalLlmActive));
            OnPropertyChanged(nameof(IsExternalAsyncActive));
            OnPropertyChanged(nameof(TranslationModelName));
        }
    }

    /// <summary>Base URL or IP:Port of the external LAN LLM server (e.g. <c>http://192.168.1.50:1234</c>).</summary>
    public string ExternalLlmUrl
    {
        get => _externalLlmUrl;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _externalLlmUrl, next)) return;
            if (string.IsNullOrWhiteSpace(_activeProviderName))
            {
                ExternalLlmState.Shared.Url = next;
            }
            _settings.SetString(ExternalLlmUrlDefaultsKey, next);
            OnPropertyChanged(nameof(IsExternalLlmActive));
            OnPropertyChanged(nameof(IsExternalAsyncActive));
            OnPropertyChanged(nameof(TranslationModelName));
        }
    }

    /// <summary>Optional model identifier on the external LAN LLM server (auto-discovered via <c>/v1/models</c> if left empty).</summary>
    public string ExternalLlmModel
    {
        get => _externalLlmModel;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _externalLlmModel, next)) return;
            if (string.IsNullOrWhiteSpace(_activeProviderName))
            {
                ExternalLlmState.Shared.Model = next;
            }
            _settings.SetString(ExternalLlmModelDefaultsKey, next);
            OnPropertyChanged(nameof(TranslationModelName));
        }
    }

    /// <summary>
    /// Optional asynchronous translation (ONLY active when <see cref="IsExternalLlmActive"/> is true).
    /// When false, translation strictly runs sequentially after transcription/diarization finishes.
    /// </summary>
    public bool ExternalLlmAsync
    {
        get => _externalLlmAsync;
        set
        {
            if (!SetProperty(ref _externalLlmAsync, value)) return;
            _settings.SetBool(ExternalLlmAsyncDefaultsKey, value);
            OnPropertyChanged(nameof(IsExternalAsyncActive));
            OnPropertyChanged(nameof(TranslationModelName));
        }
    }

    /// <summary>True when either an external cloud provider or the local LAN LLM server is active.</summary>
    public bool IsExternalLlmActive =>
        !string.IsNullOrWhiteSpace(_activeProviderName) ||
        (_externalLlmEnabled && !string.IsNullOrWhiteSpace(_externalLlmUrl));

    /// <summary>True ONLY when external LLM mode is active AND optional asynchronous translation is enabled for the active provider.</summary>
    public bool IsExternalAsyncActive =>
        !string.IsNullOrWhiteSpace(_activeProviderName)
            ? _activeProviderAsync
            : (IsExternalLlmActive && _externalLlmAsync);

    private string? _activeProviderName;
    private string? _activeProviderModel;
    private bool _activeProviderAsync;

    public string? ActiveProviderName
    {
        get => _activeProviderName;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (!SetProperty(ref _activeProviderName, next)) return;
            OnPropertyChanged(nameof(IsExternalLlmActive));
            OnPropertyChanged(nameof(IsExternalAsyncActive));
            OnPropertyChanged(nameof(TranslationModelName));
        }
    }

    public string? ActiveProviderModel
    {
        get => _activeProviderModel;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (!SetProperty(ref _activeProviderModel, next)) return;
            OnPropertyChanged(nameof(TranslationModelName));
        }
    }

    public bool ActiveProviderAsync
    {
        get => _activeProviderAsync;
        set
        {
            if (!SetProperty(ref _activeProviderAsync, value)) return;
            OnPropertyChanged(nameof(IsExternalAsyncActive));
            OnPropertyChanged(nameof(TranslationModelName));
        }
    }

    private IReadOnlyList<string> _externalLlmModels = [];
    private bool _isLoadingExternalModels;
    private static readonly System.Net.Http.HttpClient ExternalModelsHttp = new() { Timeout = TimeSpan.FromSeconds(3.5) };

    /// <summary>Suitable chat/translation LLM models discovered on the remote LAN server (<c>/v1/models</c> or <c>/api/tags</c>).</summary>
    public IReadOnlyList<string> ExternalLlmModels
    {
        get => _externalLlmModels;
        private set => SetProperty(ref _externalLlmModels, value);
    }

    public void SetExternalLlmModels(IReadOnlyList<string> models)
    {
        ExternalLlmModels = models ?? [];
    }

    public bool IsLoadingExternalModels
    {
        get => _isLoadingExternalModels;
        private set => SetProperty(ref _isLoadingExternalModels, value);
    }

    internal static string? NormalizeExternalBaseUrl(string rawUrl)
    {
        var url = (rawUrl ?? "").Trim().TrimEnd('/');
        if (url.Length == 0) return null;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "http://" + url;
        }
        foreach (var suffix in new[] { "/v1/chat/completions", "/chat/completions", "/api/chat", "/api/tags", "/v1/models", "/v1" })
        {
            if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                url = url[..^suffix.Length].TrimEnd('/');
                break;
            }
        }
        return url.Length > 0 ? url : null;
    }

    internal static List<string> ParseSuitableExternalModels(string json)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return result;
            foreach (var arrayProp in new[] { "data", "models" })
            {
                if (!root.TryGetProperty(arrayProp, out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array)
                    continue;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                    string? id = null;
                    if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String)
                        id = idEl.GetString();
                    else if (item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == System.Text.Json.JsonValueKind.String)
                        id = nameEl.GetString();
                    id = id?.Trim();
                    if (string.IsNullOrEmpty(id)) continue;
                    // Filter out embedding-only models that cannot run chat/translation completions.
                    if (id.Contains("embed", StringComparison.OrdinalIgnoreCase) ||
                        id.Contains("minilm", StringComparison.OrdinalIgnoreCase) ||
                        id.Contains("bge-", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (seen.Add(id)) result.Add(id);
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return result;
    }

    /// <summary>Queries the remote LAN LLM server (<c>/v1/models</c> and <c>/api/tags</c>) and populates <see cref="ExternalLlmModels"/>.</summary>
    public async Task RefreshExternalModelsAsync(CancellationToken cancellationToken = default)
    {
        _ = await TestExternalLlmConnectionAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// Pings the configured external LAN LLM server, resolves <c>.local</c> mDNS to IPv4 so child processes never fail with
    /// <c>getaddrinfo</c>, populates <see cref="ExternalLlmModels"/>, and returns a localized status summary.
    /// </summary>
    public async Task<(bool Success, string Message)> TestExternalLlmConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (NormalizeExternalBaseUrl(_externalLlmUrl) is not { } baseUrl)
        {
            ExternalLlmModels = [];
            return (false, L("Lütfen geçerli bir sunucu adresi girin."));
        }
        IsLoadingExternalModels = true;
        try
        {
            var resolvedBaseUrl = baseUrl;
            var resolvedHostLabel = "";
            // Only the LAN provider's own key: the active provider may be a cloud one, whose key is none of this server's business.
            var apiKey = TranslationProviderManager.Shared.LanServerKey(baseUrl);
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            {
                resolvedHostLabel = uri.Host;
                if (await ExternalLlmState.Shared.ResolveLocalHostAsync(uri, apiKey.Length > 0, cancellationToken).ConfigureAwait(true) is { } resolvedIp)
                {
                    resolvedHostLabel = $"{uri.Host} → {resolvedIp}";
                    resolvedBaseUrl = ExternalLlmAddress.WithHost(uri, resolvedIp);
                }
            }
            if (apiKey.Length > 0 && !ExternalLlmAddress.KeyTransportAllowed(resolvedBaseUrl))
            {
                ExternalLlmModels = [];
                return (false, TranslationProviderManager.InsecureKeyMessage);
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var discovered = new List<string>();
            Exception? lastError = null;
            var reachable = false;
            foreach (var endpoint in new[] { $"{resolvedBaseUrl}/api/tags", $"{resolvedBaseUrl}/v1/models", $"{resolvedBaseUrl}/models" })
            {
                try
                {
                    using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, endpoint);
                    if (apiKey.Length > 0)
                    {
                        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                    }
                    using var resp = await ExternalModelsHttp.SendAsync(req, cancellationToken).ConfigureAwait(true);
                    if (!resp.IsSuccessStatusCode) continue;
                    var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true);
                    reachable = true;
                    discovered = ParseSuitableExternalModels(json);
                    if (discovered.Count > 0) break;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    lastError = ex;
                }
            }
            sw.Stop();
            ExternalLlmModels = discovered;
            if (string.IsNullOrWhiteSpace(_externalLlmModel) && discovered.Count > 0)
            {
                ExternalLlmModel = discovered[0];
            }
            if (discovered.Count > 0)
            {
                TranslationProviderManager.Shared.UpdateLanDiscoveredModels(discovered, _externalLlmModel);
            }
            if (!reachable)
            {
                return (false, L("Sunucuya ulaşılamadı: %@", lastError?.Message ?? "timeout"));
            }
            var ms = Math.Max(1, sw.ElapsedMilliseconds);
            return (true, L("Bağlantı başarılı (%@ · %lld ms · %lld uygun model bulundu)",
                resolvedHostLabel, ms, (long)discovered.Count));
        }
        finally
        {
            IsLoadingExternalModels = false;
        }
    }

    /// <summary>Whether "Komple çevir" is enabled (either a video is open or lines are already loaded, and no job is running).</summary>
    public bool CanGenerateAndTranslate => !IsWorking && (_video is not null || _sentences.Count > 0);

    /// <summary>The current failure is a model offline mode kept from downloading; the error bar offers to go online.</summary>
    public bool CanGoOnlineAndRetry => _offlineRetry is not null && _status is JobStatus.Failed;

    /// <summary>Turns offline mode off and runs the blocked job again, which downloads the missing model.</summary>
    public void GoOnlineAndRetry()
    {
        if (!CanGoOnlineAndRetry || _offlineRetry is not { } retry) return;
        _offlineRetry = null;
        OfflineMode = false;
        retry();
    }

    /// <summary>
    /// In offline mode a catalog model that is not on disk can't be downloaded: fails before starting, with a retry that goes
    /// online. This one is for a batch run, which the user starts whatever video is open.
    /// </summary>
    private bool BlockedOffline(IEnumerable<string> modelIds, Action retry)
    {
        _offlineRetry = null;
        if (OfflineFailure(modelIds) is not { } failure) return false;
        // Set before the status, so views reacting to the status change already see the retry.
        _offlineRetry = retry;
        Status = failure;
        OnPropertyChanged(nameof(CanGoOnlineAndRetry));
        return true;
    }

    /// <summary>
    /// The same for a job: the failure is its video's, which may be in the background by the time the job gets here. The retry
    /// works on the opened video, so it is offered only there.
    /// </summary>
    private bool BlockedOffline(string? jobVideo, IEnumerable<string> modelIds, Action retry)
    {
        var opened = IsForegroundVideo(jobVideo);
        if (opened) _offlineRetry = null;
        if (OfflineFailure(modelIds) is not { } failure) return false;
        if (opened) _offlineRetry = retry;
        SetSessionStatus(jobVideo, failure);
        if (opened) OnPropertyChanged(nameof(CanGoOnlineAndRetry));
        return true;
    }

    /// <summary>
    /// The failure when offline mode keeps one of these models from being downloaded, else <c>null</c>. Models the catalog
    /// doesn't know (catalog not loaded yet) are left to the engine, which reports them too.
    /// </summary>
    private JobStatus.Failed? OfflineFailure(IEnumerable<string> modelIds)
    {
        if (!_offlineMode) return null;
        var filteredIds = IsExternalLlmActive
            ? modelIds.Where(id => Catalog.TranslationModels.All(m => m.Id != id))
            : modelIds;
        var missing = filteredIds
            .Where(id => Catalog.Models.FirstOrDefault(m => m.Id == id) is { Downloaded: false })
            .ToList();
        return missing.Count == 0 ? null : new JobStatus.Failed(new LocalizedMessage(
            "offline:" + string.Join(",", missing),
            () => L("%@ indirilmemiş. Çevrimdışı mod açıkken model indirilemez.", string.Join(", ", missing.Select(ModelLabel.Name)))));
    }

    /// <summary>Label of a speaker count choice ("Otomatik" for 0).</summary>
    public static string SpeakerCountTitle(int count) => count == 0 ? L("Otomatik") : count.ToString(CultureInfo.InvariantCulture);

    // MARK: - Job and content state

    public JobStatus Status
    {
        get => _status;
        private set
        {
            var wasWorking = IsWorking;
            var oldKind = StatusKind;
            var oldIndeterminate = IsIndeterminate;
            var wasTranslating = IsTranslationInProgress;
            if (!SetProperty(ref _status, value)) return;
            if (!_isRestoringSession) GetOrCreateSession(_video).Status = value;
            if (value is not JobStatus.Failed) _offlineRetry = null;
            SyncActivePlaylistItemProgress();
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusFraction));
            OnPropertyChanged(nameof(TranslationProgressBadgeText));
            if (wasTranslating != IsTranslationInProgress) OnPropertyChanged(nameof(IsTranslationInProgress));
            if (oldIndeterminate != IsIndeterminate) OnPropertyChanged(nameof(IsIndeterminate));
            if (oldKind != StatusKind)
            {
                OnPropertyChanged(nameof(StatusKind));
                OnPropertyChanged(nameof(CanGoOnlineAndRetry));
            }
            if (wasWorking != IsWorking || oldKind != StatusKind)
            {
                OnPropertyChanged(nameof(IsWorking));
                RaiseCommands();
            }
            NoteLock();
        }
    }

    public bool IsAsyncTranslating
    {
        get => _isAsyncTranslating;
        private set
        {
            var wasWorking = IsWorking;
            var wasTranslating = IsTranslationInProgress;
            if (!SetProperty(ref _isAsyncTranslating, value)) return;
            if (!value) _asyncTranslationFraction = null;
            if (!_isRestoringSession)
            {
                var session = GetOrCreateSession(_video);
                session.IsAsyncTranslating = value;
                if (!value) session.AsyncTranslationFraction = null;
            }
            SyncActivePlaylistItemProgress();
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(AsyncTranslationFraction));
            OnPropertyChanged(nameof(TranslationProgressBadgeText));
            if (wasTranslating != IsTranslationInProgress) OnPropertyChanged(nameof(IsTranslationInProgress));
            if (wasWorking != IsWorking)
            {
                OnPropertyChanged(nameof(IsWorking));
                RaiseCommands();
            }
            NoteLock();
        }
    }

    public double? AsyncTranslationFraction
    {
        get => _asyncTranslationFraction;
        private set
        {
            if (!SetProperty(ref _asyncTranslationFraction, value)) return;
            if (!_isRestoringSession) GetOrCreateSession(_video).AsyncTranslationFraction = value;
            SyncActivePlaylistItemProgress();
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(TranslationProgressBadgeText));
        }
    }

    /// <summary>Whether translation is currently active (either in the background via external LLM or in the foreground).</summary>
    public bool IsTranslationInProgress =>
        _isAsyncTranslating ||
        (_status is JobStatus.Working w &&
         (w.Label.Id == "key:Çeviri hazırlanıyor…" ||
          w.Label.Id.EndsWith($":{JobPurpose.Translation}", StringComparison.Ordinal)));

    /// <summary>Live translation progress badge text (e.g. "Çevriliyor… 45%") shown in the editor and status bar.</summary>
    public string TranslationProgressBadgeText
    {
        get
        {
            if (_status is JobStatus.Working w &&
                (w.Label.Id == "key:Çeviri hazırlanıyor…" ||
                 w.Label.Id.EndsWith($":{JobPurpose.Translation}", StringComparison.Ordinal)))
            {
                return w.Label.Text;
            }
            if (_isAsyncTranslating)
            {
                return LabelText(EngineStage.Translating, _asyncTranslationFraction, JobPurpose.Translation);
            }
            return "";
        }
    }

    public bool IsWorking => _status is JobStatus.Working || _isPlaylistRunning || _isAsyncTranslating;

    public JobStatusKind StatusKind => _status switch
    {
        JobStatus.Working => JobStatusKind.Working,
        _ when _isAsyncTranslating => JobStatusKind.Working,
        JobStatus.Finished => JobStatusKind.Finished,
        JobStatus.Failed => JobStatusKind.Failed,
        _ => JobStatusKind.Idle,
    };

    /// <summary>Progress 0…1 while working, when known.</summary>
    public double? StatusFraction => _status is JobStatus.Working working
        ? working.Fraction
        : (_isAsyncTranslating ? _asyncTranslationFraction : null);

    /// <summary>Working without a known fraction (indeterminate progress ring).</summary>
    public bool IsIndeterminate =>
        (_status is JobStatus.Working { Fraction: null }) ||
        (_status is not JobStatus.Working && _isAsyncTranslating && _asyncTranslationFraction is null);

    /// <summary>The status bar text in the current language.</summary>
    public string StatusText => _status switch
    {
        JobStatus.Working working => _isAsyncTranslating &&
                                     working.Label.Id != "key:Çeviri hazırlanıyor…" &&
                                     !working.Label.Id.EndsWith($":{JobPurpose.Translation}", StringComparison.Ordinal)
            ? $"{working.Label.Text} · {LabelText(EngineStage.Translating, _asyncTranslationFraction, JobPurpose.Translation)}"
            : working.Label.Text,
        _ when _isAsyncTranslating => LabelText(EngineStage.Translating, _asyncTranslationFraction, JobPurpose.Translation),
        JobStatus.Finished => IsTrackFillingLines
            ? $"{FinishedSummary} · {TrackLabels.Reading(_textRead!.Fraction)}"
            : FinishedSummary,
        JobStatus.Failed failed => failed.Message.Text,
        _ when IsTrackFillingLines => TrackLabels.Reading(_textRead!.Fraction),
        _ => Video is null || Sentences.Count > 0
            ? L("Hazır")
            : L("Altyazı çıkarmak için sağ üstteki “Altyazı üret”e bas (Ctrl+Enter)"),
    };

    /// <summary>"N satır · dil: xx" (plus " · çeviri: yy" after a translation and " · kaydedildi: zz" after saving).</summary>
    public string FinishedSummary
    {
        get
        {
            var language = DetectedLanguage ?? (ForegroundTrackLines?.Language is { Length: > 0 } own ? own : "?");
            var summary = L("%lld satır · dil: %@", (long)Sentences.Count, language);
            if (TranslationLanguage is { } translated) summary += L(" · çeviri: %@", translated);
            if (_savedSubtitleName is { } saved) summary += L(" · kaydedildi: %@", saved);
            // A part must never pass for the whole, however long ago its read or its transcription stopped.
            if (ForegroundHoldsHalfTrack) summary += " · " + L("yalnızca bir kısmı yüklendi");
            if (HoldsStoppedTranscript(GetOrCreateSession(_video))) summary += " · " + L("konuşma tanıma yarıda kaldı");
            return summary;
        }
    }

    public string? DetectedLanguage
    {
        get => _detectedLanguage;
        private set
        {
            if (!SetProperty(ref _detectedLanguage, value)) return;
            if (!_isRestoringSession) GetOrCreateSession(_video).DetectedLanguage = value;
            OnPropertyChanged(nameof(TranslationSource));
            OnPropertyChanged(nameof(TranslationTargetHelp));
            OnPropertyChanged(nameof(StatusText));
        }
    }

    /// <summary>The lines. Replaced as a whole on every change (bind and diff by <see cref="Sentence.Uid"/>).</summary>
    public IReadOnlyList<Sentence> Sentences
    {
        get => _sentences;
        internal set
        {
            if (ReferenceEquals(_sentences, value)) return;
            _sentences = value;
            if (!_isRestoringSession) GetOrCreateSession(_video).Sentences = value;
            SetSelectedLines(_selectedUids, _selection);
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSentences));
            OnPropertyChanged(nameof(Speakers));
            OnPropertyChanged(nameof(ShowsSpeakers));
            OnPropertyChanged(nameof(StatusText));
            RaiseSelectionDerived();
            RaiseCommands();
            OnLinesChanged();
        }
    }

    public bool HasSentences => _sentences.Count > 0;

    /// <summary>Speakers in use, in order of first appearance.</summary>
    public IReadOnlyList<int> Speakers => _sentences.Speakers();

    /// <summary>
    /// Speaker controls appear as soon as any line has a speaker (even if diarization found only one),
    /// so more speakers can be added; the dash rule separately needs two.
    /// </summary>
    public bool ShowsSpeakers => Speakers.Count > 0;

    /// <summary>Translations keyed by the line's stable <c>Uid</c>; marked "eski" (stale) when the text is edited.</summary>
    public IReadOnlyDictionary<Guid, TranslationEntry> Translations
    {
        get => _translations;
        private set
        {
            if (ReferenceEquals(_translations, value)) return;
            _translations = value;
            if (!_isRestoringSession) GetOrCreateSession(_video).Translations = new Dictionary<Guid, TranslationEntry>(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasTranslations));
            OnPropertyChanged(nameof(ExportTranslatedTitle));
            OnPropertyChanged(nameof(ExportsTranslation));
            OnPropertyChanged(nameof(ExportFileName));
            if (_translations.Count == 0) ExportLanguage = ExportLanguage.Original;
        }
    }

    public bool HasTranslations => _translations.Count > 0;

    /// <summary>Target language of the last successful translation (for the export label).</summary>
    public string? TranslationLanguage
    {
        get => _translationLanguage;
        private set
        {
            if (!SetProperty(ref _translationLanguage, value)) return;
            if (!_isRestoringSession) GetOrCreateSession(_video).TranslationLanguage = value;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(ExportTranslatedTitle));
            OnPropertyChanged(nameof(ExportFileName));
            if (value is null) ExportLanguage = ExportLanguage.Original;
        }
    }

    /// <summary>Uncommitted text of the translation being edited.</summary>
    public TextDraft? TranslationDraft
    {
        get => _translationDraft;
        private set => SetProperty(ref _translationDraft, value);
    }

    /// <summary><c>Uid</c> of the selected line.</summary>
    public Guid? Selection
    {
        get => _selection;
        set
        {
            SetSelectedLines(value is { } uid ? [uid] : [], value);
        }
    }

    private HashSet<Guid> _selectedUids = [];
    public IReadOnlySet<Guid> SelectedUids => _selectedUids;
    public bool CanTranslateSelected => _selectedUids.Count > 0 && !IsWorking && !IsTrackFillingLines;

    public void SetSelectedLines(IEnumerable<Guid> uids, Guid? active = null)
    {
        var valid = _sentences.Select(s => s.Uid).ToHashSet();
        var selected = uids.Where(valid.Contains).ToHashSet();
        var current = active is { } requested && selected.Contains(requested) ? active
            : _selection is { } previous && selected.Contains(previous) ? _selection
            : _sentences.FirstOrDefault(s => selected.Contains(s.Uid))?.Uid;
        var changed = !_selectedUids.SetEquals(selected);
        _selectedUids = selected;
        SetProperty(ref _selection, current, nameof(Selection));
        if (changed) OnPropertyChanged(nameof(SelectedUids));
        RaiseSelectionDerived();
        RaiseCommands();
    }

    /// <summary>Uncommitted text of the line being edited (used while focused).</summary>
    public TextDraft? Draft
    {
        get => _draft;
        private set => SetProperty(ref _draft, value);
    }

    /// <summary>Short notice when the selected model was changed automatically because it didn't match the language filter.</summary>
    public LocalizedMessage? ModelNotice
    {
        get => _modelNotice;
        private set
        {
            if (!SetProperty(ref _modelNotice, value)) return;
            OnPropertyChanged(nameof(ModelNoticeText));
        }
    }

    public string? ModelNoticeText => _modelNotice?.Text;

    /// <summary>Tooltip of the model notice.</summary>
    public static string ModelNoticeHelp => L("Seçili model bu dil için listede yoktu; en doğru uygun model seçildi.");

    /// <summary>Path of the opened video, or <c>null</c>.</summary>
    public string? Video
    {
        get => _video;
        private set
        {
            if (!SetProperty(ref _video, value)) return;
            OnPropertyChanged(nameof(WindowTitle));
            OnPropertyChanged(nameof(ExportFileName));
            OnPropertyChanged(nameof(VideoSubtitlePath));
            OnPropertyChanged(nameof(StatusText));
            RaiseCommands();
        }
    }

    /// <summary>The video file name, or "Subtitle Adder" with no video.</summary>
    public string WindowTitle => _video is null ? "Subtitle Adder" : Path.GetFileName(_video);

    /// <summary>Catalog filtered by language; the toolbar picker shows this.</summary>
    public IReadOnlyList<EngineModel> AvailableModels => Catalog.ModelsFor(_language);

    /// <summary>
    /// Source language that changes with the language code (automatic if empty); passed to the translate command as
    /// <c>--from</c>. With automatic selection, the language detected by the engine is used. Lines from a subtitle track
    /// inside the video are in the track's language, whatever is spoken.
    /// </summary>
    public string? TranslationSource => ForegroundTrackLines?.Language is { } own
        ? (own.Length > 0 ? own : null)
        : SpokenLanguage;

    private string? SpokenLanguage => _language.Length > 0 ? _language : _detectedLanguage;

    /// <summary>Tooltip of the translation target picker.</summary>
    public string TranslationTargetHelp => TranslationSource is null
        ? L("Çeviri hedef dili. Kaynak dil bilinmiyor; NLLB için önce konuşma dilini seç.")
        : L("Çeviri hedef dili; kaynak dille aynı olan seçilemez.");

    /// <summary>Whether a target language can be picked (the source language can't be a target).</summary>
    public bool IsTranslationTargetEnabled(SubtitleLanguage language) => language.Code != TranslationSource;

    // MARK: - Export

    public SubtitleFormat ExportFormat
    {
        get => _exportFormat;
        set
        {
            if (!SetProperty(ref _exportFormat, value)) return;
            OnPropertyChanged(nameof(ExportFileName));
            OnPropertyChanged(nameof(VideoSubtitlePath));
        }
    }

    /// <summary>Original or translated export; back to original whenever the video or the translation goes away.</summary>
    public ExportLanguage ExportLanguage
    {
        get => _exportLanguage;
        set
        {
            if (!SetProperty(ref _exportLanguage, value)) return;
            if (!_isRestoringSession) GetOrCreateSession(_video).ExportLanguage = value;
            OnPropertyChanged(nameof(ExportsTranslation));
            OnPropertyChanged(nameof(ExportFileName));
            if (HasTranslations)
            {
                if (value == ExportLanguage.Translated && _displayMode == SubtitleDisplay.Original)
                    DisplayMode = SubtitleDisplay.Translation;
                else if (value == ExportLanguage.Original && _displayMode == SubtitleDisplay.Translation)
                    DisplayMode = SubtitleDisplay.Original;
            }
        }
    }

    /// <summary>"Çeviri (es)" once translated, otherwise "Çeviri".</summary>
    public string ExportTranslatedTitle => _translationLanguage is { } language ? L("Çeviri (%@)", language) : L("Çeviri");

    /// <summary>Suggested file name for the export, e.g. "clip.es.srt".</summary>
    public string ExportFileName
    {
        get
        {
            var sourcePath = _video ?? _loadedSubtitlePath;
            var name = sourcePath is null ? "subtitles" : Path.GetFileNameWithoutExtension(sourcePath);
            var suffix = ExportsTranslation ? "." + (_translationLanguage ?? "translated") : "";
            return $"{name}{suffix}.{_exportFormat.RawValue()}";
        }
    }

    /// <summary>Subtitle file path in the video's folder with the video's exact base name, e.g. "C:\videos\clip.srt".</summary>
    public string? VideoSubtitlePath => (_video ?? _loadedSubtitlePath) is { } basePath
        ? Path.ChangeExtension(basePath, _exportFormat.RawValue())
        : null;

    /// <summary>Whether the export uses the translation (chosen and available).</summary>
    public bool ExportsTranslation => _exportLanguage == ExportLanguage.Translated && HasTranslations;

    /// <summary>Whether "Dışa aktar…" is enabled.</summary>
    public bool CanExport => HasSentences && _status is not JobStatus.Working && !IsTrackFillingLines;

    /// <summary>Whether "Altyazıyı kaydet" is enabled (needs a video or subtitle path and exportable lines).</summary>
    public bool CanSaveSubtitle => CanExport && (_video is not null || _loadedSubtitlePath is not null);

    /// <summary>Renders the export with the chosen format and language; <c>null</c> on error (shown in the status).</summary>
    public Task<string?> RenderExportAsync() => RenderAsync(_exportFormat, ExportsTranslation);

    /// <summary>
    /// Renders and writes the subtitle file directly to the video's folder with the video's exact base name
    /// (<see cref="VideoSubtitlePath"/>). Returns the written path, or <c>null</c> if nothing was written, as for no lines.
    /// Captures the target video and sentence snapshot before awaiting so switching videos mid-save never
    /// writes the wrong lines or overwrites the newly opened video's session status.
    /// </summary>
    public Task<string?> SaveSubtitleToVideoFolderAsync() => SaveSubtitleToVideoFolderAsync(translated: false);

    /// <param name="translated">The translation whatever is chosen for the export: what a translation job saves by itself.</param>
    private async Task<string?> SaveSubtitleToVideoFolderAsync(bool translated)
    {
        var targetVideo = _video;
        var targetLoadedSubtitle = _loadedSubtitlePath;
        if (IsTrackFillingLines || VideoSubtitlePath is not { } path) return null;
        FinishEditing();
        if (Catalog.Engine is not { } engine)
        {
            SetSessionStatus(targetVideo, new JobStatus.Failed(LocalizedMessage.Error(EngineException.NotFound())));
            return null;
        }

        var format = _exportFormat;
        var exportTranslated = ExportsTranslation || (translated && HasTranslations);
        var sentencesSnapshot = exportTranslated ? ExportSentences(true) : _sentences.ToList();
        if (sentencesSnapshot.Count == 0) return null;

        string text;
        try
        {
            text = await engine.RenderAsync(sentencesSnapshot, format);
        }
        catch (Exception error)
        {
            SetSessionStatus(targetVideo, new JobStatus.Failed(LocalizedMessage.Error(error)));
            return null;
        }

        if (!await WriteSubtitleFileAsync(path, text)) return null;
        var savedName = Path.GetFileName(path);
        var session = GetOrCreateSession(targetVideo);
        NoteSaved(session, savedName);
        if (session.Status is not JobStatus.Working)
        {
            session.Status = JobStatus.FinishedStatus;
        }
        VideoCardViewModel.InvalidateSidecarCache(targetVideo);
        if (string.Equals(_video, targetVideo, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_loadedSubtitlePath, targetLoadedSubtitle, StringComparison.OrdinalIgnoreCase))
        {
            _savedSubtitleName = savedName;
            if (_status is not JobStatus.Working)
            {
                if (_status is not JobStatus.Finished) Status = JobStatus.FinishedStatus;
                else OnPropertyChanged(nameof(StatusText));
            }
            else
            {
                OnPropertyChanged(nameof(StatusText));
            }
        }
        return path;
    }

    private static void NoteSaved(VideoSessionState session, string name)
    {
        session.SavedSubtitleName = name;
        session.Saves[name] = session.Saves.GetValueOrDefault(name) + 1;
    }

    /// <summary>
    /// Writes a subtitle file next to a video; <c>false</c> for a text with nothing in it, which must not take the place of a
    /// file with something in it. The text goes into a file of its own first, so that a cancel, a full disk or the end of the
    /// app never leaves an empty or cut-off one either.
    /// </summary>
    private static async Task<bool> WriteSubtitleFileAsync(string path, string text, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var written = Path.Combine(Path.GetDirectoryName(path) ?? "", $"{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(written, text, new System.Text.UTF8Encoding(false), token).ConfigureAwait(false);
            try
            {
                File.Move(written, path, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && File.Exists(path))
            {
                // A program that has the old file open can forbid to replace it and still let others write into it.
                WriteInto(path, text);
            }
        }
        finally
        {
            DeleteQuietly(written);
        }
        return true;
    }

    /// <summary>Replaces what is in a file without emptying it first.</summary>
    private static void WriteInto(string path, string text)
    {
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(text);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        // The room first: a full disk then fails while the old text is still there.
        if (file.Length < bytes.Length) file.SetLength(bytes.Length);
        file.Write(bytes);
        file.SetLength(bytes.Length);
    }

    // MARK: - Commands

    public IRelayCommand GenerateCommand { get; }
    public IRelayCommand GenerateAndTranslateCommand { get; }
    public IRelayCommand StartPlaylistCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand TranslateCommand { get; }
    public IRelayCommand TranslateSelectedCommand { get; }
    public IRelayCommand UndoCommand { get; }
    public IRelayCommand RedoCommand { get; }
    public IRelayCommand MergeSelectedCommand { get; }
    public IRelayCommand DeleteSelectedCommand { get; }

    /// <summary>The running job; completes when it has finished applying its last state change (for tests and shutdown).</summary>
    public Task CurrentJob { get; private set; } = Task.CompletedTask;

    // MARK: - Reconcile

    /// <summary>If the selected model isn't in the filtered list, switches to the most accurate (or, on a tie, the faster) model.</summary>
    public void ReconcileModelSelection()
    {
        var available = AvailableModels;
        if (available.Count == 0 || available.Any(m => m.Id == _model)) return;
        var best = MostAccurate(available);
        Model = best.Id;
        if (SubtitleLanguage.FromCode(_language) is { } language)
        {
            var modelId = best.Id;
            ModelNotice = new LocalizedMessage($"notice:{language.Code}:{modelId}",
                () => L("%@ için %@ seçildi.", language.ShortName, ModelLabel.Name(modelId)));
        }
    }

    /// <summary>If the translation model in Settings isn't in the catalog (an old saved value), falls back to the most accurate model.</summary>
    public void ReconcileTranslationModelSelection()
    {
        var available = Catalog.TranslationModels;
        if (available.Count == 0 || available.Any(m => m.Id == _translationModel)) return;
        TranslationModel = MostAccurate(available).Id;
    }

    /// <summary>The target language can't be the same as the source language; if it is, switches to another target.</summary>
    public void ReconcileTranslationTarget()
    {
        // Lines of a subtitle track inside the video have a language of their own: neither loading them nor changing the
        // spoken language while they are there touches the user's target.
        if (ForegroundTrackLines is not null || SpokenLanguage is not { } source || source != _translationTarget) return;
        if (SubtitleLanguage.TranslationTargets.FirstOrDefault(l => l.Code != source) is not { } next) return;
        TranslationTarget = next.Code;
    }

    /// <summary>Highest (accuracy, speed); the first one wins a tie (like Swift's <c>max(by:)</c>).</summary>
    private static EngineModel MostAccurate(IReadOnlyList<EngineModel> models)
    {
        var best = models[0];
        foreach (var model in models.Skip(1))
        {
            if ((model.Accuracy, model.Speed).CompareTo((best.Accuracy, best.Speed)) > 0) best = model;
        }
        return best;
    }

    // MARK: - Video and jobs

    private VideoSessionState GetOrCreateSession(string? videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return _nullVideoSession;
        if (!_videoSessions.TryGetValue(videoPath, out var session))
        {
            session = new VideoSessionState
            {
                DisplayMode = _displayMode,
                ExportLanguage = _exportLanguage,
            };
            _videoSessions[videoPath] = session;
        }
        return session;
    }

    private bool IsForegroundVideo(string? videoPath) =>
        string.Equals(_video, videoPath, StringComparison.OrdinalIgnoreCase);

    private void SaveCurrentVideoSession()
    {
        if (_isRestoringSession) return;
        var session = GetOrCreateSession(_video);
        session.Sentences = _sentences;
        session.Translations = new Dictionary<Guid, TranslationEntry>(_translations);
        session.DetectedLanguage = _detectedLanguage;
        session.TranslationLanguage = _translationLanguage;
        session.LoadedSubtitlePath = _loadedSubtitlePath;
        session.SavedSubtitleName = _savedSubtitleName;
        session.Status = _status;
        session.IsAsyncTranslating = _isAsyncTranslating;
        session.AsyncTranslationFraction = _asyncTranslationFraction;
        session.DisplayMode = _displayMode;
        session.ExportLanguage = _exportLanguage;
    }

    private string FormatSessionFinishedSummary(VideoSessionState session)
    {
        var summary = L("%lld satır · dil: %@", (long)session.Sentences.Count, session.DetectedLanguage ?? "?");
        if (session.TranslationLanguage is { } language) summary += L(" · çeviri: %@", language);
        if (session.SavedSubtitleName is { } saved) summary += L(" · kaydedildi: %@", saved);
        if (HoldsHalfTrack(session)) summary += " · " + L("yalnızca bir kısmı yüklendi");
        if (HoldsStoppedTranscript(session)) summary += " · " + L("konuşma tanıma yarıda kaldı");
        return summary;
    }

    private void SetSessionStatus(string? videoPath, JobStatus status, PlaylistItemState? playlistStateOverride = null)
    {
        var session = GetOrCreateSession(videoPath);
        session.Status = status;
        if (IsForegroundVideo(videoPath))
        {
            Status = status;
        }
        else if (_isPlaylistRunning && _activePlaylistItemId is { } activeId && status is JobStatus.Working activeWorking)
        {
            UpdatePlaylistItem(activeId, PlaylistItemState.Working, activeWorking.Label, activeWorking.Fraction);
        }
        if (!_isPlaylistRunning && !string.IsNullOrWhiteSpace(videoPath))
        {
            var srcLang = session.DetectedLanguage ?? _language;
            switch (status)
            {
                case JobStatus.Working working:
                    var pState = playlistStateOverride
                        ?? (working.Label.Id == "key:Sırada" ? PlaylistItemState.Pending : PlaylistItemState.Working);
                    EnsureOrUpdateVideoPlaylistItem(videoPath, srcLang, pState, working.Label, working.Fraction);
                    break;
                case JobStatus.Finished when !session.IsAsyncTranslating:
                    var doneMsg = session.SavedSubtitleName is { } saved
                        ? new LocalizedMessage($"saved:{saved}", () => L("Kaydedildi: %@", saved))
                        : new LocalizedMessage($"done:{videoPath}:{session.Sentences.Count}:{session.TranslationLanguage}", () => FormatSessionFinishedSummary(session));
                    EnsureOrUpdateVideoPlaylistItem(videoPath, srcLang, PlaylistItemState.Completed, doneMsg, 1.0);
                    break;
                case JobStatus.Failed failed:
                    EnsureOrUpdateVideoPlaylistItem(videoPath, srcLang, PlaylistItemState.Failed, failed.Message, null);
                    break;
            }
        }
    }

    /// <summary>
    /// Puts the lines a transcription has so far, or in the end (<paramref name="complete"/>), into its session. Edits made to
    /// the lines before can't be undone any more: that would bring back the shorter list they were made to.
    /// </summary>
    private void SetTranscript(string? videoPath, IReadOnlyList<Sentence> sentences, bool complete)
    {
        var session = GetOrCreateSession(videoPath);
        session.Sentences = sentences;
        session.StoppedTranscript = complete ? null : sentences;
        if (IsForegroundVideo(videoPath))
        {
            Sentences = sentences;
            UndoStack.DropEdits();
        }
    }

    private void SetSessionDetectedLanguage(string? videoPath, string? detectedLanguage)
    {
        var session = GetOrCreateSession(videoPath);
        session.DetectedLanguage = detectedLanguage;
        if (IsForegroundVideo(videoPath))
        {
            DetectedLanguage = detectedLanguage;
            // A batch run works with the target it was started with; the toolbar's is for the videos after it.
            if (!_isPlaylistRunning) ReconcileTranslationTarget();
        }
    }

    private void SetSessionAsyncTranslating(string? videoPath, bool isAsync, double? fraction)
    {
        var session = GetOrCreateSession(videoPath);
        session.IsAsyncTranslating = isAsync;
        session.AsyncTranslationFraction = isAsync ? fraction : null;
        if (IsForegroundVideo(videoPath))
        {
            AsyncTranslationFraction = isAsync ? fraction : null;
            IsAsyncTranslating = isAsync;
        }
    }

    private void EnqueueVideoJob(
        string? videoPath,
        QueuedJobKind kind,
        string sourceLanguage,
        string translationTarget,
        string model,
        string translationModel,
        bool diarize,
        int speakerCount,
        bool autoSave,
        SubtitleFormat exportFormat,
        IReadOnlySet<Guid>? selectedUids = null)
    {
        var queued = new QueuedVideoJob
        {
            VideoPath = videoPath,
            Kind = kind,
            SourceLanguage = sourceLanguage,
            TranslationTarget = translationTarget,
            Model = model,
            TranslationModel = translationModel,
            Diarize = diarize,
            SpeakerCount = speakerCount,
            AutoSave = autoSave,
            ExportFormat = exportFormat,
            SelectedUids = selectedUids,
        };

        var existingIdx = _queuedVideoJobs.FindIndex(q => string.Equals(q.VideoPath, videoPath, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            _queuedVideoJobs[existingIdx].Completion.TrySetResult(false);
            _queuedVideoJobs[existingIdx] = queued;
        }
        else
        {
            _queuedVideoJobs.Add(queued);
        }

        SetSessionStatus(videoPath, new JobStatus.Working(LocalizedMessage.Key("Sırada"), null), PlaylistItemState.Pending);
        CurrentJob = queued.Completion.Task;
    }

    /// <summary>
    /// Takes a video's job out of the queue, and the video is free again; <c>false</c> if none waits. Its row in the list is left
    /// to the caller.
    /// </summary>
    private bool DropQueuedJob(string? video)
    {
        var index = _queuedVideoJobs.FindIndex(job => IsSamePath(job.VideoPath, video));
        if (index < 0) return false;
        var dropped = _queuedVideoJobs[index];
        _queuedVideoJobs.RemoveAt(index);
        dropped.Completion.TrySetResult(false);
        if (GetOrCreateSession(video).Status is JobStatus.Working) SetSessionStatus(video, JobStatus.IdleStatus);
        NoteLock();
        return true;
    }

    /// <summary>The job of a video was stopped, or had nothing to do: the video is not busy any more, and its row goes.</summary>
    private void LetGo(string? video)
    {
        SetSessionAsyncTranslating(video, false, null);
        if (GetOrCreateSession(video).Status is JobStatus.Working) SetSessionStatus(video, JobStatus.IdleStatus);
        if (video is not null) RemovePendingPlaylistItemForVideo(video);
    }

    private void ExecuteQueuedVideoJob(QueuedVideoJob queued)
    {
        var session = GetOrCreateSession(queued.VideoPath);
        switch (queued.Kind)
        {
            case QueuedJobKind.Generate:
                GenerateCoreForVideo(
                    queued.VideoPath,
                    chainTranslate: false,
                    sourceLanguageOverride: queued.SourceLanguage,
                    targetLanguageOverride: queued.TranslationTarget,
                    modelOverride: queued.Model,
                    translationModelOverride: queued.TranslationModel,
                    diarizeOverride: queued.Diarize,
                    speakerCountOverride: queued.SpeakerCount,
                    autoSaveOverride: queued.AutoSave,
                    exportFormatOverride: queued.ExportFormat,
                    externalCompletion: queued.Completion,
                    bypassQueueCheck: true);
                break;
            case QueuedJobKind.GenerateAndTranslate:
                if (queued.VideoPath is null && session.Sentences.Count > 0)
                {
                    TranslateCoreForVideo(
                        queued.VideoPath,
                        reuseExistingTranslations: false,
                        selectedUids: null,
                        sourceLanguageOverride: queued.SourceLanguage,
                        targetLanguageOverride: queued.TranslationTarget,
                        translationModelOverride: queued.TranslationModel,
                        autoSaveOverride: queued.AutoSave,
                        exportFormatOverride: queued.ExportFormat,
                        externalCompletion: queued.Completion,
                        bypassQueueCheck: true);
                }
                else
                {
                    GenerateCoreForVideo(
                        queued.VideoPath,
                        chainTranslate: true,
                        sourceLanguageOverride: queued.SourceLanguage,
                        targetLanguageOverride: queued.TranslationTarget,
                        modelOverride: queued.Model,
                        translationModelOverride: queued.TranslationModel,
                        diarizeOverride: queued.Diarize,
                        speakerCountOverride: queued.SpeakerCount,
                        autoSaveOverride: queued.AutoSave,
                        exportFormatOverride: queued.ExportFormat,
                        externalCompletion: queued.Completion,
                        bypassQueueCheck: true);
                }
                break;
            case QueuedJobKind.Translate:
                TranslateCoreForVideo(
                    queued.VideoPath,
                    reuseExistingTranslations: false,
                    selectedUids: queued.SelectedUids,
                    sourceLanguageOverride: queued.SourceLanguage,
                    targetLanguageOverride: queued.TranslationTarget,
                    translationModelOverride: queued.TranslationModel,
                    autoSaveOverride: queued.AutoSave,
                    exportFormatOverride: queued.ExportFormat,
                    externalCompletion: queued.Completion,
                    bypassQueueCheck: true);
                break;
        }
    }

    private void AdvanceJobQueueOrFinish()
    {
        if (!_isPlaylistRunning && _queuedVideoJobs.Count > 0)
        {
            var nextQueued = _queuedVideoJobs[0];
            _queuedVideoJobs.RemoveAt(0);
            ExecuteQueuedVideoJob(nextQueued);
            return;
        }

        _isJobRunning = false;
        _activeJobVideo = null;
        Catalog.ActiveModels = new HashSet<string>();
        RaiseCommands();
        NoteLock();
    }

    /// <summary>
    /// Switches the active player/editor video while preserving any in-progress or completed transcription/translation
    /// session for the previous video in the background. When returning to a previously opened video, restores its
    /// live or completed sentences, translations, and job progress right where it left off.
    /// </summary>
    public void OpenVideo(string? path)
    {
        if (path == _video) return;
        FinishEditing();
        LeaveTracks();
        // Half a track that a job kept from being dropped when the video was left, and that nothing came of.
        DropHalfTrack(path);
        SwitchToVideo(path);
        NoteLock();
        EnterTracks();
    }

    private void SwitchToVideo(string? path)
    {
        var openGen = Interlocked.Increment(ref _openVideoGeneration);
        SaveCurrentVideoSession();

        _isRestoringSession = true;
        try
        {
            TranslationDraft = null;
            Selection = null;
            Draft = null;
            UndoStack.Clear();
            Video = path;

            if (path is not null &&
                _videoSessions.TryGetValue(path, out var existingSession) &&
                (existingSession.Sentences.Count > 0 ||
                 existingSession.Translations.Count > 0 ||
                 existingSession.Status is not JobStatus.Idle ||
                 existingSession.IsAsyncTranslating ||
                 existingSession.LoadedSubtitlePath is not null))
            {
                _loadedSubtitlePath = existingSession.LoadedSubtitlePath;
                _savedSubtitleName = existingSession.SavedSubtitleName;
                DetectedLanguage = existingSession.DetectedLanguage;
                Sentences = existingSession.Sentences;
                Translations = new Dictionary<Guid, TranslationEntry>(existingSession.Translations);
                TranslationLanguage = existingSession.TranslationLanguage;
                DisplayMode = existingSession.DisplayMode;
                ExportLanguage = existingSession.ExportLanguage;
                AsyncTranslationFraction = existingSession.AsyncTranslationFraction;
                IsAsyncTranslating = existingSession.IsAsyncTranslating;
                Status = existingSession.Status;
                OnPropertyChanged(nameof(ExportFileName));
                OnPropertyChanged(nameof(VideoSubtitlePath));
                RaiseCommands();
                // Lines read from the video that nobody changed give way to a subtitle file that appeared since, unless a
                // job works on them.
                if (IsUntouchedTrack(existingSession) && !AreLinesLockedIn(path)) LookUpSidecar(path, openGen);
                return;
            }

            _loadedSubtitlePath = null;
            _savedSubtitleName = null;
            DetectedLanguage = null;
            Sentences = [];
            Translations = new Dictionary<Guid, TranslationEntry>();
            TranslationLanguage = null;
            AsyncTranslationFraction = null;
            IsAsyncTranslating = false;
            Status = JobStatus.IdleStatus;
            ExportLanguage = ExportLanguage.Original;
        }
        finally
        {
            _isRestoringSession = false;
        }

        SaveCurrentVideoSession();

        if (path is not null) LookUpSidecar(path, openGen);
    }

    /// <summary>Loads the subtitle file next to the opened video, if there is one and the video has no lines of its own yet.</summary>
    private void LookUpSidecar(string path, int openGen)
    {
        if (_ui is ImmediateDispatcher)
        {
            if (SubtitleParser.FindSidecarSubtitle(path) is { } sidecar)
            {
                TryLoadSubtitleFile(sidecar);
            }
            return;
        }

        var targetVideo = path;
        _sidecarPending = true;
        var search = Task.Run(async () =>
        {
            string? sidecar = null;
            IReadOnlyList<Sentence>? parsed = null;
            try
            {
                sidecar = SubtitleParser.FindSidecarSubtitle(targetVideo);
                if (sidecar is not null)
                {
                    parsed = SubtitleParser.ParseFile(sidecar);
                }
            }
            catch
            {
                return;
            }
            if (sidecar is null || parsed is not { Count: > 0 }) return;
            await _ui.InvokeAsync(() =>
            {
                ClearUntouchedTrack(targetVideo);
                var session = GetOrCreateSession(targetVideo);
                if (session.Sentences.Count > 0 || session.Status is not JobStatus.Idle) return;
                if (IsForegroundVideo(targetVideo)) CancelTextRead();
                PutLines(targetVideo, LinesState.OfFile(sidecar, parsed), K("Altyazı Dosyasını Yükle"));
                if (IsForegroundVideo(targetVideo)) DisplayMode = SubtitleDisplay.Original;
            }).ConfigureAwait(false);
        });
        _ = search.ContinueWith(
            _ => _ui.InvokeAsync(() =>
            {
                if (openGen == Volatile.Read(ref _openVideoGeneration)) SidecarSearchEnded();
            }),
            TaskScheduler.Default);
    }

    /// <summary>Loads an existing subtitle file (<c>.srt</c>, <c>.vtt</c>, <c>.ass</c>, <c>.json</c>) directly without audio extraction.</summary>
    public bool TryLoadSubtitleFile(string path)
    {
        try
        {
            var parsed = SubtitleParser.ParseFile(path);
            if (parsed.Count == 0)
            {
                Status = new JobStatus.Failed(LocalizedMessage.Key("Altyazı dosyasında geçerli satır bulunamadı."));
                return false;
            }
            // The file takes the place of what a job makes: a running one stops, and one that waits would wipe the file's lines.
            var stopped = _isJobRunning && IsSamePath(_activeJobVideo, _video);
            if (stopped) StopJob();
            var dropped = DropQueuedJob(_video);
            CancelTextRead();
            FinishEditing();
            PutLines(_video, LinesState.OfFile(path, parsed), K("Altyazı Dosyasını Yükle"));
            DisplayMode = SubtitleDisplay.Original;
            if (stopped || dropped) SetSessionStatus(_video, JobStatus.FinishedStatus);   // for its row in the list
            if (stopped) AdvanceJobQueueOrFinish();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status = new JobStatus.Failed(LocalizedMessage.Error(error));
            return false;
        }
    }

    public void Generate() => GenerateCore(chainTranslate: false);

    /// <summary>
    /// End-to-end flow ("Komple çevir"): when a video is open, always runs speech recognition from scratch and
    /// chains into translation (overwriting any existing lines/sidecar .srt); if only a standalone subtitle file
    /// is loaded with no video, translates those lines.
    /// </summary>
    public void GenerateAndTranslate()
    {
        if (_video is null && _sentences.Count > 0)
        {
            Translate();
            return;
        }
        GenerateCore(chainTranslate: true);
    }

    private void GenerateCore(bool chainTranslate) =>
        GenerateCoreForVideo(_video, chainTranslate);

    /// <summary>Starts a transcription and returns its task; <c>null</c> when none was started (it can't be, or it waits in the queue).</summary>
    private Task? GenerateCoreForVideo(
        string? jobVideo,
        bool chainTranslate,
        string? sourceLanguageOverride = null,
        string? targetLanguageOverride = null,
        string? modelOverride = null,
        string? translationModelOverride = null,
        bool? diarizeOverride = null,
        int? speakerCountOverride = null,
        bool? autoSaveOverride = null,
        SubtitleFormat? exportFormatOverride = null,
        TaskCompletionSource<bool>? externalCompletion = null,
        bool bypassQueueCheck = false)
    {
        if (jobVideo is not { } video)
        {
            if (externalCompletion is not null)
            {
                externalCompletion.TrySetResult(false);
                AdvanceJobQueueOrFinish();
            }
            return null;
        }

        var session = GetOrCreateSession(video);
        if (Catalog.Engine is not { } engine)
        {
            SetSessionStatus(video, new JobStatus.Failed(LocalizedMessage.Error(EngineException.NotFound())));
            if (externalCompletion is not null)
            {
                externalCompletion.TrySetResult(false);
                AdvanceJobQueueOrFinish();
            }
            return null;
        }

        var rawLanguage = sourceLanguageOverride ?? _language;
        var runningModel = modelOverride ?? _model;
        var translationModel = translationModelOverride ?? _translationModel;
        var targetLanguage = targetLanguageOverride ?? _translationTarget;
        var diarize = diarizeOverride ?? _diarize;
        var speakerCount = speakerCountOverride ?? _speakerCount;
        var autoSave = autoSaveOverride ?? _autoSaveSubtitle;
        var exportFormat = exportFormatOverride ?? _exportFormat;

        var neededList = new List<string> { runningModel };
        if (diarize) neededList.Add(DiarizationModelId);
        if (chainTranslate) neededList.Add(translationModel);
        if (BlockedOffline(video, neededList, chainTranslate ? GenerateAndTranslate : Generate))
        {
            if (externalCompletion is not null)
            {
                externalCompletion.TrySetResult(false);
                AdvanceJobQueueOrFinish();
            }
            return null;
        }

        if (IsForegroundVideo(video))
        {
            CancelTextRead();
            FinishEditing();
        }
        ClearLines(video, K("Altyazı Üret"));
        session.IsAsyncTranslating = false;
        session.AsyncTranslationFraction = null;
        if (IsForegroundVideo(video)) ModelNotice = null;

        if (!bypassQueueCheck && !_isPlaylistRunning && _isJobRunning && !string.Equals(_activeJobVideo, video, StringComparison.OrdinalIgnoreCase))
        {
            EnqueueVideoJob(
                video,
                chainTranslate ? QueuedJobKind.GenerateAndTranslate : QueuedJobKind.Generate,
                rawLanguage,
                targetLanguage,
                runningModel,
                translationModel,
                diarize,
                speakerCount,
                autoSave,
                exportFormat);
            return null;
        }

        SetSessionStatus(video, new JobStatus.Working(LocalizedMessage.Key("Başlıyor…"), null), PlaylistItemState.Working);
        var outDir = Path.Combine(Path.GetTempPath(), "SubtitleAdder");
        var options = new TranscribeOptions
        {
            Language = rawLanguage.Length == 0 ? null : rawLanguage,
            Model = runningModel,
            Diarize = diarize,
            Speakers = speakerCount >= 2 ? speakerCount : null,
            AudioTrack = EngineAudioTrack(video),
        };
        // With diarization, `downloading_model` can run twice back to back; the tracker tells which model it is.
        var tracker = new DownloadPhaseTracker(
            transcriptionDownloaded: Catalog.Models.FirstOrDefault(m => m.Id == runningModel)?.Downloaded ?? true,
            diarize: diarize,
            diarizationDownloaded: Catalog.DiarizationModels.FirstOrDefault()?.Downloaded ?? true);
        var running = new HashSet<string> { runningModel };
        if (diarize) running.Add(DiarizationModelId);
        var asyncPreTranslate = (chainTranslate || _isPlaylistRunning) && IsExternalAsyncActive;
        var queuedAsyncUids = new HashSet<Guid>();
        var asyncTranslationTask = Task.CompletedTask;
        var transcriptionComplete = false;
        CancellationToken currentJobToken = CancellationToken.None;
        void StartPartialTranslation()
        {
            if (!asyncPreTranslate || !asyncTranslationTask.IsCompleted || currentJobToken.IsCancellationRequested) return;
            var stableCount = transcriptionComplete ? session.Sentences.Count : Math.Max(0, session.Sentences.Count - 2);
            var readyCount = session.Sentences.Take(stableCount)
                .Count(s => !queuedAsyncUids.Contains(s.Uid) && !string.IsNullOrWhiteSpace(s.Text));
            if (readyCount < (transcriptionComplete ? 1 : MinAsyncBatchSentences)) return;
            SetSessionAsyncTranslating(video, true, session.AsyncTranslationFraction);
            asyncTranslationTask = PumpPartialTranslationsExternallyAsync(
                engine, video, rawLanguage, targetLanguage, translationModel, queuedAsyncUids, () => transcriptionComplete, currentJobToken);
        }
        StartJob(video, running, token =>
        {
            currentJobToken = token;
            return engine.Transcribe(video, outDir, options, token);
        }, engineEvent =>
        {
            switch (engineEvent)
            {
                case EngineEvent.Stage stage:
                    var download = tracker.Update(stage.Kind, stage.Fraction);
                    var purpose = download == DownloadPhaseTracker.Kind.Diarization ? JobPurpose.Diarization : JobPurpose.Transcription;
                    SetSessionStatus(video, new JobStatus.Working(Label(stage.Kind, stage.Fraction, purpose), stage.Fraction), PlaylistItemState.Working);
                    if (stage.Kind is EngineStage.Diarizing or EngineStage.Segmenting)
                    {
                        // ASR is finished: even a short final batch can translate while speaker analysis runs.
                        transcriptionComplete = true;
                        StartPartialTranslation();
                    }
                    break;
                case EngineEvent.Partial partial:
                    SetTranscript(video, MergeSentencesPreservingUid(session.Sentences, partial.Sentences), complete: false);
                    if (partial.Language is { Length: > 0 } lang && lang != "?")
                    {
                        SetSessionDetectedLanguage(video, lang);
                    }
                    if (asyncPreTranslate && session.Sentences.Count > 1)
                    {
                        if (session.Translations.Count > 0)
                        {
                            SetSessionAsyncTranslating(video, true, Math.Clamp((double)session.Translations.Count / session.Sentences.Count, 0.0, 0.99));
                        }
                        StartPartialTranslation();
                    }
                    break;
                case EngineEvent.Result result:
                    SetTranscript(video, MergeSentencesPreservingUid(session.Sentences, result.Value.Sentences), complete: true);
                    SetSessionDetectedLanguage(video, result.Value.Language);
                    if (session.IsAsyncTranslating && session.Sentences.Count > 0 && session.Translations.Count > 0)
                    {
                        SetSessionAsyncTranslating(video, true, Math.Clamp((double)session.Translations.Count / session.Sentences.Count, 0.0, 0.99));
                    }
                    // Keep extracted WAV and temp files untouched during conversion; delete them only on app exit/startup.
                    if (result.Value.Audio is { Length: > 0 } audioPath) _sessionTempFiles.Add(audioPath);
                    if (result.Value.Outputs is { } outputs)
                    {
                        foreach (var output in outputs)
                        {
                            if (output.Length > 0) _sessionTempFiles.Add(output);
                        }
                    }
                    break;
                case EngineEvent.Error error:
                    SetSessionAsyncTranslating(video, false, null);
                    return new JobStatus.Failed(LocalizedMessage.Verbatim(error.Message));
            }
            return null;
        }, (chainTranslate || asyncPreTranslate) ? async () =>
        {
            if (!asyncTranslationTask.IsCompleted)
            {
                await _ui.InvokeAsync(() =>
                {
                    if (!currentJobToken.IsCancellationRequested)
                    {
                        SetSessionStatus(
                            video,
                            new JobStatus.Working(
                                Label(EngineStage.Translating, session.AsyncTranslationFraction, JobPurpose.Translation),
                                session.AsyncTranslationFraction),
                            PlaylistItemState.Working);
                    }
                }).ConfigureAwait(false);
            }
            try
            {
                await asyncTranslationTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Any remaining untranslated lines will be handled by the final translation pass.
            }
            if (!chainTranslate)
            {
                await _ui.InvokeAsync(() =>
                {
                    SetSessionAsyncTranslating(video, false, null);
                    if (!currentJobToken.IsCancellationRequested && session.Status is not JobStatus.Failed)
                    {
                        SetSessionStatus(video, JobStatus.FinishedStatus);
                    }
                }).ConfigureAwait(false);
                return;
            }
            // Only what was really started is waited for: without a translation CurrentJob is still this very job.
            Task? nextJob = null;
            await _ui.InvokeAsync(() =>
            {
                SetSessionAsyncTranslating(video, false, null);
                if (session.Sentences.Count > 0)
                {
                    var effSource = rawLanguage.Length > 0 ? rawLanguage : session.DetectedLanguage;
                    var effTarget = targetLanguage;
                    if (effSource is not null && effSource == effTarget &&
                        SubtitleLanguage.TranslationTargets.FirstOrDefault(l => l.Code != effSource) is { } alt)
                    {
                        effTarget = alt.Code;
                    }
                    nextJob = TranslateCoreForVideo(
                        video,
                        reuseExistingTranslations: asyncPreTranslate,
                        selectedUids: null,
                        sourceLanguageOverride: rawLanguage,
                        targetLanguageOverride: effTarget,
                        translationModelOverride: translationModel,
                        autoSaveOverride: autoSave,
                        exportFormatOverride: exportFormat,
                        externalCompletion: externalCompletion,
                        bypassQueueCheck: true);
                }
                else if (session.Status is not JobStatus.Failed)
                {
                    SetSessionStatus(video, JobStatus.FinishedStatus);
                }
            }).ConfigureAwait(false);
            if (nextJob is not null) await nextJob.ConfigureAwait(false);
        } : null, finishBeforeOnSuccess: !(chainTranslate || asyncPreTranslate), externalCompletion: externalCompletion);
        return CurrentJob;
    }

    /// <summary>Stops the running subtitle or translation job (and any batch playlist); the state goes back to idle.</summary>
    public void Cancel()
    {
        if (!_isPlaylistRunning && _video is not null && !IsSamePath(_activeJobVideo, _video) && DropQueuedJob(_video))
        {
            RemovePendingPlaylistItemForVideo(_video);
            return;
        }

        foreach (var video in _queuedVideoJobs.Select(job => job.VideoPath).ToList())
        {
            DropQueuedJob(video);
            LetGo(video);
        }
        var (single, activeVideo) = (_isJobRunning && !_isPlaylistRunning, _activeJobVideo);
        _playlistCts?.Cancel();
        StopJob();
        if (single)
        {
            LetGo(activeVideo);
        }
        else if (activeVideo is not null)
        {
            // The run itself puts the video's row back.
            SetSessionAsyncTranslating(activeVideo, false, null);
            GetOrCreateSession(activeVideo).Status = JobStatus.IdleStatus;
        }
        Catalog.ActiveModels = new HashSet<string>();
        Status = JobStatus.IdleStatus;
    }

    /// <summary>Renders the original or translated lines in the engine; <c>null</c> on error (shown in the status) or without an engine.</summary>
    public async Task<string?> RenderAsync(SubtitleFormat format, bool translated = false)
    {
        if (Catalog.Engine is not { } engine) return null;
        try
        {
            var list = translated ? ExportSentences(true) : Sentences;
            return await engine.RenderAsync(list, format);
        }
        catch (Exception error)
        {
            Status = new JobStatus.Failed(LocalizedMessage.Error(error));
            return null;
        }
    }

    public static LocalizedMessage Label(EngineStage stage, double? fraction, JobPurpose purpose)
    {
        var fractionText = fraction?.ToString("R", CultureInfo.InvariantCulture) ?? "-";
        return new LocalizedMessage($"stage:{stage}:{fractionText}:{purpose}", () => LabelText(stage, fraction, purpose));
    }

    internal static string LabelText(EngineStage stage, double? fraction, JobPurpose purpose)
    {
        static long Percent(double value) => (long)Math.Round(Math.Clamp(value, 0, 1) * 100, MidpointRounding.AwayFromZero);
        switch (stage)
        {
            case EngineStage.ExtractingAudio:
                return fraction is { } a ? L("Ses ayrılıyor… %lld%%", Percent(a)) : L("Ses ayrılıyor…");
            case EngineStage.DownloadingModel:
                var prefix = purpose switch
                {
                    JobPurpose.Translation => L("Çeviri modeli indiriliyor…"),
                    JobPurpose.Diarization => L("Konuşmacı ayırma modeli indiriliyor…"),
                    _ => L("Model indiriliyor…"),
                };
                return fraction is { } f ? $"{prefix} {L("%lld%%", Percent(f))}" : prefix;
            case EngineStage.LoadingModel:
                return purpose == JobPurpose.Translation ? L("Çeviri modeli yükleniyor…") : L("Model yükleniyor…");
            case EngineStage.Transcribing:
                return fraction is { } tr ? L("Konuşma metne çevriliyor… %lld%%", Percent(tr)) : L("Konuşma metne çevriliyor…");
            case EngineStage.Diarizing:
                return fraction is { } d ? L("Konuşmacılar ayrılıyor… %lld%%", Percent(d)) : L("Konuşmacılar ayrılıyor…");
            case EngineStage.Segmenting:
                return L("Cümleler çıkarılıyor…");
            case EngineStage.Translating:
                return fraction is { } t ? L("Çevriliyor… %lld%%", Percent(t)) : L("Çevriliyor…");
            default:
                return L("Çalışıyor…");
        }
    }

    internal static IReadOnlyList<Sentence> MergeSentencesPreservingUid(
        IReadOnlyList<Sentence> existing, IReadOnlyList<Sentence> incoming)
    {
        if (existing.Count == 0) return [.. incoming];
        var uidBySpan = new Dictionary<(long StartMs, long EndMs, string Text), Queue<Guid>>(existing.Count);
        foreach (var s in existing)
        {
            var key = ((long)Math.Round(s.Start * 1000), (long)Math.Round(s.End * 1000), s.Text);
            if (!uidBySpan.TryGetValue(key, out var queue))
            {
                queue = new Queue<Guid>();
                uidBySpan[key] = queue;
            }
            queue.Enqueue(s.Uid);
        }

        var usedUids = new HashSet<Guid>();
        var merged = new Sentence?[incoming.Count];

        // Pass 1: Reserve exact (StartMs, EndMs, Text) matches first so speaker-split lines never steal
        // a subsequent sentence's Uid when line IDs shift after diarization.
        for (var i = 0; i < incoming.Count; i++)
        {
            var s = incoming[i];
            var spanKey = ((long)Math.Round(s.Start * 1000), (long)Math.Round(s.End * 1000), s.Text);
            if (uidBySpan.TryGetValue(spanKey, out var queue))
            {
                while (queue.Count > 0)
                {
                    var candidate = queue.Dequeue();
                    if (usedUids.Add(candidate))
                    {
                        merged[i] = s with { Uid = candidate };
                        break;
                    }
                }
            }
        }

        // Pass 2: Match remaining sentences if an unused existing sentence has the same text near the same timestamp.
        for (var i = 0; i < incoming.Count; i++)
        {
            if (merged[i] is not null) continue;
            var s = incoming[i];
            Sentence? nearMatch = null;
            foreach (var old in existing)
            {
                if (!usedUids.Contains(old.Uid) &&
                    old.Text == s.Text &&
                    Math.Abs(old.Start - s.Start) <= 1.5)
                {
                    nearMatch = old;
                    break;
                }
            }
            if (nearMatch is not null && usedUids.Add(nearMatch.Uid))
            {
                merged[i] = s with { Uid = nearMatch.Uid };
            }
            else
            {
                merged[i] = s;
            }
        }

        return merged!;
    }

    /// <summary>
    /// Runs an engine stream as the current job. <paramref name="apply"/> runs on the UI thread for each event, only
    /// while this job is still current; it returns a failure status for an engine error event (then the job doesn't
    /// finish as successful). When the stream ends the status becomes finished and the catalog is reloaded (so a
    /// downloaded model shows as "hazır"); however it ends, the running models become deletable again.
    /// </summary>
    private void StartJob(
        string? jobVideo,
        IReadOnlySet<string> running,
        Func<CancellationToken, IAsyncEnumerable<EngineEvent>> stream,
        Func<EngineEvent, JobStatus?> apply,
        Func<Task>? onSuccessAsync = null,
        bool finishBeforeOnSuccess = true,
        TaskCompletionSource<bool>? externalCompletion = null)
    {
        var (displaces, displaced) = (_isJobRunning && !IsSamePath(_activeJobVideo, jobVideo), _activeJobVideo);
        StopJob();
        if (displaces && GetOrCreateSession(displaced) is { Status: JobStatus.Working } or { IsAsyncTranslating: true }) LetGo(displaced);
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _job = cancellation;
        var id = Guid.NewGuid();
        _jobId = id;
        _activeJobVideo = jobVideo;
        _isJobRunning = true;
        NoteLock();
        Catalog.ActiveModels = running;
        DiagnosticLog.Write("Job", $"StartJob jobId={id} models=[{string.Join(",", running)}]");
        bool IsCurrent() => _jobId == id && !token.IsCancellationRequested;
        // Created here (the engine only starts when it is enumerated) so the request is recorded synchronously.
        var events = stream(token);

        var task = Task.Run(async () =>
        {
            try
            {
                JobStatus? failure = null;
                await foreach (var engineEvent in events.WithCancellation(token).ConfigureAwait(false))
                {
                    var current = false;
                    await _ui.InvokeAsync(() =>
                    {
                        if (!(current = IsCurrent())) return;
                        if (apply(engineEvent) is { } failed)
                        {
                            failure = failed;
                            SetSessionStatus(jobVideo, failed);
                        }
                    }).ConfigureAwait(false);
                    if (!current) return;
                }
                var finished = false;
                await _ui.InvokeAsync(() =>
                {
                    if (!(finished = IsCurrent())) return;
                    if (failure is null && (finishBeforeOnSuccess || onSuccessAsync is null))
                    {
                        SetSessionStatus(jobVideo, JobStatus.FinishedStatus);
                    }
                }).ConfigureAwait(false);
                if (finished)
                {
                    await _ui.InvokeAsync(() => Catalog.LoadAsync()).ConfigureAwait(false);
                    // Loading the catalog takes a moment in which the job can be stopped or replaced by another: then it
                    // neither goes on with the translation nor saves what the other one has so far.
                    await _ui.InvokeAsync(() => finished = IsCurrent()).ConfigureAwait(false);
                    if (finished && failure is null && onSuccessAsync is not null)
                    {
                        await onSuccessAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                DiagnosticLog.Write("Job", $"Canceled jobId={id}");
                await _ui.InvokeAsync(() =>
                {
                    if (_jobId == id)
                    {
                        SetSessionAsyncTranslating(jobVideo, false, null);
                        SetSessionStatus(jobVideo, JobStatus.IdleStatus);
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                DiagnosticLog.Write("Job", $"Failed jobId={id} error='{error.Message}'");
                await _ui.InvokeAsync(() =>
                {
                    if (_jobId == id)
                    {
                        SetSessionAsyncTranslating(jobVideo, false, null);
                        SetSessionStatus(jobVideo, new JobStatus.Failed(LocalizedMessage.Error(error)));
                    }
                }).ConfigureAwait(false);
            }
            finally
            {
                DiagnosticLog.Write("Job", $"Finished jobId={id}");
                // What the job does on the side, translating the lines that are there, ends with it: also when it failed.
                await cancellation.CancelAsync().ConfigureAwait(false);
                await _ui.InvokeAsync(() =>
                {
                    if (_jobId == id)
                    {
                        SetSessionAsyncTranslating(jobVideo, false, null);
                        AdvanceJobQueueOrFinish();
                    }
                    // Whoever waits for a job from the queue waits no longer, also when it was stopped or replaced.
                    externalCompletion?.TrySetResult(true);
                }).ConfigureAwait(false);
                cancellation.Dispose();
            }
        });

        CurrentJob = externalCompletion is not null ? externalCompletion.Task : task;
    }

    /// <summary>Cancels the running job (if any) and makes sure none of its late events change the state.</summary>
    private void StopJob()
    {
        // Retire the id before cancelling: the cancelled job's handlers may run on another thread
        // right away and must already see that they are stale.
        var job = _job;
        _job = null;
        _jobId = Guid.NewGuid();
        _isJobRunning = false;
        _activeJobVideo = null;
        IsAsyncTranslating = false;
        NoteLock();
        try
        {
            job?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The job already finished.
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (path.Length > 0) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A leftover temp file is harmless.
        }
    }

    // MARK: - Change notification

    private void OnCatalogChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ModelCatalog.Models)) return;
        _ui.Post(() =>
        {
            OnPropertyChanged(nameof(AvailableModels));
            ReconcileModelSelection();
            ReconcileTranslationModelSelection();
        });
    }

    private void OnLanguageChanged(object? sender, UILanguage language) => _ui.Post(RefreshLocalization);

    /// <summary>Re-raises every property (all localized texts) of the view model and the catalog.</summary>
    public void RefreshLocalization()
    {
        OnPropertyChanged(string.Empty);
        Catalog.RefreshLocalization();
        RaiseUndoState();
        LocalizationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseSelectionDerived()
    {
        OnPropertyChanged(nameof(SelectedSentence));
        OnPropertyChanged(nameof(CanMergeSelected));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedStartText));
        OnPropertyChanged(nameof(SelectedEndText));
        OnPropertyChanged(nameof(CanTranslateSelected));
    }

    private void RaiseCommands()
    {
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanSaveSubtitle));
        OnPropertyChanged(nameof(CanGenerateAndTranslate));
        OnPropertyChanged(nameof(CanStartPlaylist));
        GenerateCommand?.NotifyCanExecuteChanged();
        GenerateAndTranslateCommand?.NotifyCanExecuteChanged();
        StartPlaylistCommand?.NotifyCanExecuteChanged();
        CancelCommand?.NotifyCanExecuteChanged();
        TranslateCommand?.NotifyCanExecuteChanged();
        TranslateSelectedCommand?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanTranslateSelected));
        MergeSelectedCommand?.NotifyCanExecuteChanged();
        DeleteSelectedCommand?.NotifyCanExecuteChanged();
    }

    private void RaiseUndoState()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(UndoTitle));
        OnPropertyChanged(nameof(RedoTitle));
        UndoCommand?.NotifyCanExecuteChanged();
        RedoCommand?.NotifyCanExecuteChanged();
    }

    /// <summary>How long the end of the app waits for its engines to be gone, and then for its folders to be deleted.</summary>
    private static readonly TimeSpan ExitPatience = TimeSpan.FromSeconds(3);

    private const string AppProcess = "SubtitleAdder";
    private const string EngineProcess = "subtitle-engine";

    /// <summary>Whether another process with this name runs (another instance of the app, or an engine); replaced by tests.</summary>
    internal static Func<string, bool> IsOtherRunning { get; set; } = name =>
        (name == AppProcess && StateSyncBroker.Shared.HasOtherActiveInstances) || FindOtherProcess(name);

    public void Dispose()
    {
        _playlistCts?.Cancel();
        StopJob();
        LeaveTracks();
        // The engines were killed just now. Until they are gone they keep files open and look like those of another instance,
        // for whose sake the cleanup would leave everything recent. (With another instance they can't be told from its own.)
        if (!IsOtherRunning(AppProcess))
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (IsOtherRunning(EngineProcess) && waited.Elapsed < ExitPatience) Thread.Sleep(25);
        }
        ScratchFolder.DeleteAll(ExitPatience);
        foreach (var path in _sessionTempFiles) DeleteQuietly(path);
        _sessionTempFiles.Clear();
        CleanupTempDirectory();
        Catalog.PropertyChanged -= OnCatalogChanged;
        _languageState.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>
    /// Empties the app's temp folder, at launch and on exit. The scratch folders of a running app, this one or another
    /// instance, always stay; of the other files recent ones stay while another instance (or an engine) runs.
    /// </summary>
    public static void CleanupTempDirectory()
    {
        try
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "SubtitleAdder");
            if (!Directory.Exists(tempDir)) return;

            var anotherInstanceRunning = IsOtherRunning(AppProcess) || IsOtherRunning(EngineProcess);
            var nowUtc = DateTime.UtcNow;

            // A folder can go while it is listed: this app deletes its own in the background.
            static List<string> FilesIn(string folder, SearchOption depth)
            {
                try
                {
                    return [.. Directory.EnumerateFiles(folder, "*", depth)];
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return [];
                }
            }

            var files = FilesIn(tempDir, SearchOption.TopDirectoryOnly).Concat(Directory.GetDirectories(tempDir)
                .Where(folder => !ScratchFolder.IsInUse(folder))
                .SelectMany(folder => FilesIn(folder, SearchOption.AllDirectories)));
            foreach (var file in files)
            {
                try
                {
                    if ((StateSyncBroker.TotalActiveInProcessBrokers > 0 || anotherInstanceRunning) && file.Contains("broker-", StringComparison.OrdinalIgnoreCase)) continue;
                    if (anotherInstanceRunning)
                    {
                        // Do not delete recently created/modified temp files (.wav, .srt, .tmp) that may belong to another active instance.
                        var age = nowUtc - File.GetLastWriteTimeUtc(file);
                        if (age < TimeSpan.FromHours(2)) continue;
                    }
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // Skip files currently locked by another running instance or child engine process.
                }
            }

            if (!anotherInstanceRunning)
            {
                try
                {
                    // Deepest first, so that a folder of empty folders goes too.
                    foreach (var folder in Directory.EnumerateDirectories(tempDir)
                                 .Where(folder => !ScratchFolder.IsInUse(folder))
                                 .SelectMany(folder => Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).Append(folder))
                                 .OrderByDescending(d => d.Length).ToList())
                    {
                        // A folder just made is about to be used.
                        if (nowUtc - Directory.GetCreationTimeUtc(folder) < TimeSpan.FromMinutes(1)) continue;
                        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder, recursive: false);
                    }
                    if (!Directory.EnumerateFileSystemEntries(tempDir).Any())
                    {
                        Directory.Delete(tempDir, recursive: false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Ignore locked files if another instance or child process is active.
        }
    }

    private static bool FindOtherProcess(string name)
    {
        try
        {
            var others = System.Diagnostics.Process.GetProcessesByName(name);
            var found = others.Any(process => process.Id != Environment.ProcessId);
            foreach (var process in others) process.Dispose();
            return found;
        }
        catch
        {
            // Ignore process enumeration restrictions.
            return false;
        }
    }
}
