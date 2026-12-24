using SubtitleAdder.EngineKit;
using static SubtitleAdder.Core.Strings;

namespace SubtitleAdder.Core;

/// <summary>What an entry of the player's track menu asks for.</summary>
public abstract record TrackChoice
{
    /// <summary>Play (and transcribe) the audio stream with this container index.</summary>
    public sealed record Audio(int Index) : TrackChoice;

    /// <summary>Read this subtitle stream into the line list (text) or show it over the video (pictures).</summary>
    public sealed record Subtitle(int Index) : TrackChoice;

    /// <summary>No subtitle of the video itself; remembered for the video while the app runs.</summary>
    public sealed record SubtitleOff : TrackChoice;
}

/// <summary>
/// The audio track the user chose: its position among the file's <paramref name="Count"/> audio streams (how the player
/// finds it in its own track list) and its container stream index (what the engine takes).
/// </summary>
public readonly record struct AudioChoice(int Position, int Index, int Count);

/// <summary>One entry of the track menu.</summary>
/// <param name="Active">The audio track that plays, the text track whose lines are in the list, or the picture track shown.</param>
/// <param name="Hint">A short note after the label (reading progress, why it can't be chosen); empty for none.</param>
public sealed record TrackItem(TrackChoice Choice, string Label, bool Active, bool Enabled, string Hint = "");

/// <summary>What the menu needs to know besides the streams themselves.</summary>
public sealed record TrackMenuState
{
    /// <summary>The audio stream that plays.</summary>
    public int? ActiveAudio { get; init; }

    /// <summary>The picture track shown over the video.</summary>
    public int? ShownPicture { get; init; }

    /// <summary>The text track whose lines are in the list, and whether nobody changed them.</summary>
    public int? Loaded { get; init; }
    public bool LoadedPristine { get; init; }

    /// <summary>The track being read and how far (0…1).</summary>
    public int? Reading { get; init; }
    public double ReadingFraction { get; init; }

    /// <summary>A job or a batch run works on the video's lines: no text track can be read into them, and nothing clears them.</summary>
    public bool LinesLocked { get; init; }

    /// <summary>Only the first part of the <see cref="Loaded"/> track is in the list.</summary>
    public bool PartlyLoaded { get; init; }
}

/// <summary>
/// The player's audio and subtitle track menu: every audio stream when there is more than one, then "Off" and every
/// subtitle stream of the file.
/// </summary>
public sealed record TrackMenu(IReadOnlyList<TrackItem> Audio, IReadOnlyList<TrackItem> Subtitles)
{
    public static TrackMenu Empty { get; } = new([], []);

    /// <summary>Whether the player offers the menu at all: there is something to choose.</summary>
    public static bool HasChoices(MediaTracks tracks) => tracks.Audio.Count > 1 || tracks.Subtitles.Count > 0;

    public static TrackMenu Build(MediaTracks tracks, TrackMenuState state)
    {
        var audio = tracks.Audio.Count < 2
            ? []
            : tracks.Audio
                .Select((track, i) => new TrackItem(
                    new TrackChoice.Audio(track.Index), TrackLabels.Audio(track, i + 1), track.Index == state.ActiveAudio, Enabled: true))
                .ToList();
        var subtitles = tracks.Subtitles.Select((track, i) => Item(track, i + 1)).ToList();
        if (tracks.Subtitles.Any(t => t.Kind is SubtitleTrackKind.Text or SubtitleTrackKind.Picture))
        {
            // Checked while none of the video's own tracks is on (an imported or generated subtitle included). It clears
            // lines only while they are exactly the track's and no job works on them, so it is off limits once the user
            // changed them or translates them.
            subtitles.Insert(0, new TrackItem(
                new TrackChoice.SubtitleOff(),
                L("Kapalı"),
                Active: state.ShownPicture is null && state.Loaded is null && state.Reading is null,
                Enabled: state.ShownPicture is not null || state.Loaded is null || (state.LoadedPristine && !state.LinesLocked)));
        }
        return new TrackMenu(audio, subtitles);

        TrackItem Item(SubtitleTrackInfo track, int position)
        {
            var reading = state.Reading == track.Index;
            var hint = track.Kind == SubtitleTrackKind.Unsupported
                ? L("Desteklenmiyor")
                : reading ? TrackLabels.Reading(state.ReadingFraction)
                : state.PartlyLoaded && state.Loaded == track.Index ? L("yalnızca bir kısmı yüklendi") : "";
            var active = track.Kind == SubtitleTrackKind.Picture
                ? state.ShownPicture == track.Index
                : state.ShownPicture is null && state.Loaded == track.Index;
            var enabled = track.Kind switch
            {
                SubtitleTrackKind.Text => !reading && !state.LinesLocked,
                SubtitleTrackKind.Picture => true,
                _ => false,
            };
            return new TrackItem(new TrackChoice.Subtitle(track.Index), TrackLabels.Subtitle(track, position), active, enabled, hint);
        }
    }

    public bool Equals(TrackMenu? other) =>
        other is not null && Audio.SequenceEqual(other.Audio) && Subtitles.SequenceEqual(other.Subtitles);

    public override int GetHashCode() => HashCode.Combine(Audio.Count, Subtitles.Count);
}

/// <summary>The texts of the track menu.</summary>
public static class TrackLabels
{
    /// <summary>
    /// "English — Commentary (AAC, stereo)": language, title (unless it only repeats the language), then codec and
    /// channels; "Track 2 (AC-3, 5.1)" when the stream names neither.
    /// </summary>
    public static string Audio(AudioTrackInfo track, int position) =>
        Label(track.Language, track.Title, position, [Codec(track.Codec), Channels(track.Channels)]);

    /// <summary>"Türkçe — SDH (SRT, zorunlu)".</summary>
    public static string Subtitle(SubtitleTrackInfo track, int position) =>
        Label(track.Language, track.Title, position, [Codec(track.Codec), track.Forced ? L("zorunlu") : ""]);

    /// <summary>"Okunuyor… 42%"; also the status text while a track fills the line list.</summary>
    public static string Reading(double fraction) =>
        L("Okunuyor… %lld%%", (long)Math.Floor(Math.Clamp(double.IsFinite(fraction) ? fraction : 0, 0, 1) * 100));

    private static string Label(string? languageTag, string? title, int position, string[] details)
    {
        var language = Language(languageTag);
        title = title?.Trim();
        if (string.IsNullOrEmpty(title) || string.Equals(title, language, StringComparison.OrdinalIgnoreCase)) title = null;
        var name = (language, title) switch
        {
            ({ } l, { } t) => $"{l} — {t}",
            ({ } l, null) => l,
            (null, { } t) => t,
            _ => L("Parça %lld", (long)position),
        };
        var shown = string.Join(", ", details.Where(d => d.Length > 0));
        return shown.Length == 0 ? name : $"{name} ({shown})";
    }

    /// <summary>
    /// The ISO 639-1 code of a container language tag for the languages the app has names for ("tur" → "tr",
    /// "en-US" → "en"); <c>null</c> for any other tag.
    /// </summary>
    public static string? LanguageCode(string? tag) => Base(tag) switch
    {
        "tr" or "tur" => "tr",
        "en" or "eng" => "en",
        "de" or "deu" or "ger" => "de",
        "fr" or "fra" or "fre" => "fr",
        "es" or "spa" => "es",
        "pt" or "por" => "pt",
        "ru" or "rus" => "ru",
        "ja" or "jpn" => "ja",
        "zh" or "zho" or "chi" => "zh",
        _ => null,
    };

    /// <summary>The app's name of the language, else the tag in capitals; <c>null</c> for a blank or undetermined tag.</summary>
    public static string? Language(string? tag) => Base(tag) is "" or "und" or "zxx" or "mis" or "mul"
        ? null
        : SubtitleLanguage.FromCode(LanguageCode(tag))?.ShortName ?? tag!.Trim().ToUpperInvariant();

    private static string Base(string? tag) => (tag ?? "").Trim().Split('-', '_')[0].ToLowerInvariant();

    /// <summary>The usual name of a codec; other FFmpeg names in capitals.</summary>
    public static string Codec(string codec) => codec.ToLowerInvariant() switch
    {
        "" or "unknown" => "",
        "aac" or "aac_latm" => "AAC",
        "ac3" => "AC-3",
        "eac3" => "E-AC-3",
        "truehd" => "TrueHD",
        "dts" => "DTS",
        "flac" => "FLAC",
        "opus" => "Opus",
        "vorbis" => "Vorbis",
        "mp3" or "mp3float" => "MP3",
        "mp2" => "MP2",
        "alac" => "ALAC",
        "subrip" or "srt" => "SRT",
        "ass" => "ASS",
        "ssa" => "SSA",
        "mov_text" => "TX3G",
        "webvtt" => "WebVTT",
        "text" => "Text",
        "hdmv_pgs_subtitle" => "PGS",
        "dvd_subtitle" => "VobSub",
        "dvb_subtitle" => "DVB",
        "xsub" => "XSUB",
        var other when other.StartsWith("pcm_", StringComparison.Ordinal) => "PCM",
        _ => codec.ToUpperInvariant(),
    };

    /// <summary>"mono", "stereo", "5.1", "7.1", "3 kanal"; empty when unknown.</summary>
    public static string Channels(int channels) => channels switch
    {
        <= 0 => "",
        1 => L("mono"),
        2 => L("stereo"),
        6 => "5.1",
        8 => "7.1",
        _ => L("%lld kanal", (long)channels),
    };
}

/// <summary>Which of a video's own subtitle tracks is turned on when it opens with no lines.</summary>
public static class AutoTrack
{
    /// <summary>
    /// The first text track in the UI language (a non-forced one before a forced one), otherwise the first text track the
    /// file marks as default; only without either, the same rule over the picture tracks. <c>null</c>: none.
    /// </summary>
    public static SubtitleTrackInfo? Choose(MediaTracks tracks, string uiLanguage) =>
        Pick(tracks, uiLanguage, SubtitleTrackKind.Text) ?? Pick(tracks, uiLanguage, SubtitleTrackKind.Picture);

    private static SubtitleTrackInfo? Pick(MediaTracks tracks, string uiLanguage, SubtitleTrackKind kind)
    {
        var candidates = tracks.Subtitles.Where(t => t.Kind == kind).ToList();
        return candidates.Where(t => TrackLabels.LanguageCode(t.Language) == uiLanguage).MinBy(t => t.Forced)
            ?? candidates.FirstOrDefault(t => t.Default);
    }
}

/// <summary>Messages about a track that could not be used.</summary>
public static class TrackMessages
{
    private static string Details(string? details) => string.IsNullOrWhiteSpace(details) ? L("Bilinmeyen hata") : details.Trim();

    public static LocalizedMessage AudioFailed(string? details) =>
        new($"audio-track-failed:{details}", () => L("Ses parçası açılamadı: %@", Details(details)));

    public static LocalizedMessage PicturesFailed(string? details) =>
        new($"subtitle-track-failed:{details}", () => L("Altyazı parçası gösterilemedi: %@", Details(details)));

    public static LocalizedMessage ReadFailed(string? details) =>
        new($"embedded-subtitle-failed:{details}", () => L("Videodaki altyazı okunamadı: %@", Details(details)));

    /// <summary>The read failed after some of its lines were shown; they stay.</summary>
    public static LocalizedMessage ReadFailedPartWay(string? details) =>
        new($"embedded-subtitle-partial-failed:{details}", () => L("Videodaki altyazının yalnızca bir kısmı yüklendi: %@", Details(details)));

    public static LocalizedMessage NoLines { get; } =
        new("embedded-subtitle-empty", () => L("Videodaki altyazı okunamadı: %@", L("Parçada satır yok")));

    /// <summary>The user changed the subtitles while a track was read that would have replaced them.</summary>
    public static LocalizedMessage Outdated { get; } =
        LocalizedMessage.Key("Videodaki altyazı yüklenmedi: okunurken altyazı değişti. Parçayı yeniden seç.");

    /// <summary>The user changed lines that were still coming in; choosing the track again adds the rest.</summary>
    public static LocalizedMessage StoppedByEdit { get; } =
        LocalizedMessage.Key("Videodaki altyazının yalnızca bir kısmı yüklendi: okunurken altyazı değişti. Parçayı yeniden seç.");

    /// <summary>A translation of lines that are not all of the subtitles is not saved by itself.</summary>
    public static LocalizedMessage PartNotSaved { get; } =
        LocalizedMessage.Key("Çeviri videonun klasörüne kaydedilmedi: satırlar altyazının yalnızca bir kısmı. İstersen kendin kaydedebilirsin.");

    /// <summary>The user edited what a transcription that did not get to the end left behind.</summary>
    public static LocalizedMessage TranscriptionStopped { get; } =
        LocalizedMessage.Key("Satırlar yarıda kalan bir konuşma tanımadan. Hepsi için altyazıyı yeniden üret.");
}
