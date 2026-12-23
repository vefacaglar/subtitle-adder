using System.Text.Json;
using System.Text.Json.Serialization;

namespace SubtitleAdder.EngineKit;

/// <summary>Pipeline stages of the <c>stage</c> event. Anything the app does not know maps to <see cref="Unknown"/>.</summary>
public enum EngineStage
{
    ExtractingAudio,
    DownloadingModel,
    LoadingModel,
    Transcribing,
    Diarizing,
    Segmenting,
    Translating,
    ExtractingSubtitles,
    Unknown,
}

public static class EngineStages
{
    /// <summary>Wire name of the stage (e.g. "downloading_model"); "unknown" for <see cref="EngineStage.Unknown"/>.</summary>
    public static string RawValue(this EngineStage stage) => stage switch
    {
        EngineStage.ExtractingAudio => "extracting_audio",
        EngineStage.DownloadingModel => "downloading_model",
        EngineStage.LoadingModel => "loading_model",
        EngineStage.Transcribing => "transcribing",
        EngineStage.Diarizing => "diarizing",
        EngineStage.Segmenting => "segmenting",
        EngineStage.Translating => "translating",
        EngineStage.ExtractingSubtitles => "extracting_subtitles",
        _ => "unknown",
    };

    public static EngineStage Parse(string raw) => raw switch
    {
        "extracting_audio" => EngineStage.ExtractingAudio,
        "downloading_model" => EngineStage.DownloadingModel,
        "loading_model" => EngineStage.LoadingModel,
        "transcribing" => EngineStage.Transcribing,
        "diarizing" => EngineStage.Diarizing,
        "segmenting" => EngineStage.Segmenting,
        "translating" => EngineStage.Translating,
        "extracting_subtitles" => EngineStage.ExtractingSubtitles,
        _ => EngineStage.Unknown,
    };
}

/// <summary>Events the engine writes line by line to stdout in <c>--json</c> mode (see engine/src/subtitle_engine/cli.py).</summary>
public abstract record EngineEvent
{
    private EngineEvent() { }

    public sealed record Stage(EngineStage Kind, double? Fraction) : EngineEvent;

    public sealed record Partial(string Language, IReadOnlyList<Sentence> Sentences) : EngineEvent
    {
        public bool Equals(Partial? other) =>
            other is not null && Language == other.Language && Sentences.SequenceEqual(other.Sentences);

        public override int GetHashCode() => HashCode.Combine(Language, Sentences.Count);
    }

    public sealed record Result(EngineResult Value) : EngineEvent;

    public sealed record Translation(string Language, IReadOnlyList<Sentence> Sentences) : EngineEvent
    {
        public bool Equals(Translation? other) =>
            other is not null && Language == other.Language && Sentences.SequenceEqual(other.Sentences);

        public override int GetHashCode() => HashCode.Combine(Language, Sentences.Count);
    }

    /// <summary>The streams of a media file (<c>tracks</c>).</summary>
    public sealed record Tracks(MediaTracks Value) : EngineEvent;

    /// <summary>Every line read from a text subtitle track so far, not only the new ones (<c>extract-subtitles</c>).</summary>
    public sealed record Subtitles(int Track, bool Complete, IReadOnlyList<Sentence> Sentences) : EngineEvent
    {
        public bool Equals(Subtitles? other) =>
            other is not null && Track == other.Track && Complete == other.Complete && Sentences.SequenceEqual(other.Sentences);

        public override int GetHashCode() => HashCode.Combine(Track, Complete, Sentences.Count);
    }

    /// <summary>The pictures of a picture subtitle track that are new since the event before (<c>extract-subtitles</c>).</summary>
    public sealed record Pictures(int Track, bool Complete, IReadOnlyList<SubtitlePicture> Items) : EngineEvent
    {
        public bool Equals(Pictures? other) =>
            other is not null && Track == other.Track && Complete == other.Complete && Items.SequenceEqual(other.Items);

        public override int GetHashCode() => HashCode.Combine(Track, Complete, Items.Count);
    }

    public sealed record Error(string Message) : EngineEvent;

    /// <summary>
    /// Decodes one stdout line. <c>null</c> for an event type this version does not know, so a newer engine can add events
    /// without breaking the app. Throws <see cref="JsonException"/> on invalid JSON or a known event with a bad payload.
    /// </summary>
    public static EngineEvent? Decode(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("event", out var eventName)
            || eventName.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("event missing");
        }
        var name = eventName.GetString();
        var options = EngineJson.Options;
        switch (name)
        {
            case "stage":
                var stage = root.Deserialize<StagePayload>(options) ?? throw new JsonException("stage payload");
                return new Stage(EngineStages.Parse(stage.Stage ?? throw new JsonException("stage missing")), stage.Fraction);
            case "partial":
                var partial = root.Deserialize<TranslationPayload>(options) ?? throw new JsonException("partial payload");
                return new Partial(
                    partial.Language ?? throw new JsonException("language missing"),
                    partial.Sentences ?? throw new JsonException("sentences missing"));
            case "result":
                return new Result(root.Deserialize<EngineResult>(options) ?? throw new JsonException("result payload"));
            case "translation":
                var translation = root.Deserialize<TranslationPayload>(options) ?? throw new JsonException("translation payload");
                return new Translation(
                    translation.Language ?? throw new JsonException("language missing"),
                    translation.Sentences ?? throw new JsonException("sentences missing"));
            case "tracks":
                var tracks = root.Deserialize<TracksPayload>(options) ?? throw new JsonException("tracks payload");
                return new Tracks(new MediaTracks(
                    tracks.Audio ?? throw new JsonException("audio missing"),
                    tracks.Subtitles ?? throw new JsonException("subtitles missing")));
            case "subtitles":
                var subtitles = root.Deserialize<SubtitlesPayload>(options) ?? throw new JsonException("subtitles payload");
                return new Subtitles(subtitles.Track, subtitles.Complete, subtitles.Sentences ?? throw new JsonException("sentences missing"));
            case "pictures":
                var pictures = root.Deserialize<PicturesPayload>(options) ?? throw new JsonException("pictures payload");
                var items = pictures.Pictures ?? throw new JsonException("pictures missing");
                return new Pictures(pictures.Track, pictures.Complete,
                    [.. items.Select(p => p with { CanvasWidth = pictures.Width, CanvasHeight = pictures.Height })]);
            case "error":
                var error = root.Deserialize<ErrorPayload>(options) ?? throw new JsonException("error payload");
                return new Error(error.Message ?? throw new JsonException("message missing"));
            default:
                return null;
        }
    }

    private sealed record StagePayload(
        [property: JsonPropertyName("stage")] string Stage,
        [property: JsonPropertyName("fraction")] double? Fraction = null);

    private sealed record TranslationPayload(
        [property: JsonPropertyName("language")] string Language,
        [property: JsonPropertyName("sentences")] IReadOnlyList<Sentence> Sentences);

    private sealed record TracksPayload(
        [property: JsonPropertyName("audio")] IReadOnlyList<AudioTrackInfo> Audio,
        [property: JsonPropertyName("subtitles")] IReadOnlyList<SubtitleTrackInfo> Subtitles);

    private sealed record SubtitlesPayload(
        [property: JsonPropertyName("track")] int Track,
        [property: JsonPropertyName("complete")] bool Complete,
        [property: JsonPropertyName("sentences")] IReadOnlyList<Sentence> Sentences);

    private sealed record PicturesPayload(
        [property: JsonPropertyName("track")] int Track,
        [property: JsonPropertyName("complete")] bool Complete,
        [property: JsonPropertyName("width")] double Width,
        [property: JsonPropertyName("height")] double Height,
        [property: JsonPropertyName("pictures")] IReadOnlyList<SubtitlePicture> Pictures);

    private sealed record ErrorPayload([property: JsonPropertyName("message")] string Message);
}

/// <summary>Payload of the <c>result</c> event.</summary>
public sealed record EngineResult
{
    [JsonPropertyName("language")] public required string Language { get; init; }
    [JsonPropertyName("duration")] public required double Duration { get; init; }
    [JsonPropertyName("audio")] public required string Audio { get; init; }
    [JsonPropertyName("outputs")] public required IReadOnlyList<string> Outputs { get; init; }
    [JsonPropertyName("sentences")] public required IReadOnlyList<Sentence> Sentences { get; init; }

    public bool Equals(EngineResult? other) =>
        other is not null && Language == other.Language && Duration.Equals(other.Duration) && Audio == other.Audio
        && Outputs.SequenceEqual(other.Outputs) && Sentences.SequenceEqual(other.Sentences);

    public override int GetHashCode() => HashCode.Combine(Language, Duration, Audio, Sentences.Count);
}
