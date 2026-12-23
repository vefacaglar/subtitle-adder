using System.Text.Json;
using System.Text.Json.Serialization;

namespace SubtitleAdder.EngineKit;

/// <summary>What a subtitle stream holds: lines of text, or pictures that can only be shown.</summary>
[JsonConverter(typeof(SubtitleTrackKindConverter))]
public enum SubtitleTrackKind
{
    Text,
    Picture,

    /// <summary>A kind this version does not know; listed, but it can't be chosen.</summary>
    Unsupported,
}

/// <summary>An audio stream of a media file, as the engine's <c>tracks</c> command lists it.</summary>
public sealed record AudioTrackInfo
{
    /// <summary>The container's stream index (what <c>--audio-track</c> takes), not the position in the list.</summary>
    [JsonPropertyName("index")] public required int Index { get; init; }

    /// <summary>ISO 639-1 code when the container's tag maps to one, else the tag itself; <c>null</c> when it says nothing.</summary>
    [JsonPropertyName("language")] public string? Language { get; init; }

    [JsonPropertyName("title")] public string? Title { get; init; }

    /// <summary>FFmpeg's codec name ("aac", "ac3", …).</summary>
    [JsonPropertyName("codec")] public string Codec { get; init; } = "";

    [JsonPropertyName("channels")] public int Channels { get; init; }
    [JsonPropertyName("default")] public bool Default { get; init; }
}

/// <summary>A subtitle stream inside a media file, as the engine's <c>tracks</c> command lists it.</summary>
public sealed record SubtitleTrackInfo
{
    /// <summary>The container's stream index (what <c>extract-subtitles --track</c> takes).</summary>
    [JsonPropertyName("index")] public required int Index { get; init; }

    /// <inheritdoc cref="AudioTrackInfo.Language"/>
    [JsonPropertyName("language")] public string? Language { get; init; }

    [JsonPropertyName("title")] public string? Title { get; init; }

    /// <summary>FFmpeg's codec name ("subrip", "hdmv_pgs_subtitle", …).</summary>
    [JsonPropertyName("codec")] public string Codec { get; init; } = "";

    [JsonPropertyName("kind")] public SubtitleTrackKind Kind { get; init; } = SubtitleTrackKind.Unsupported;
    [JsonPropertyName("default")] public bool Default { get; init; }
    [JsonPropertyName("forced")] public bool Forced { get; init; }
}

/// <summary>The audio and subtitle streams of a media file, each list in container order.</summary>
public sealed record MediaTracks(IReadOnlyList<AudioTrackInfo> Audio, IReadOnlyList<SubtitleTrackInfo> Subtitles)
{
    public static MediaTracks Empty { get; } = new([], []);

    public bool Equals(MediaTracks? other) =>
        other is not null && Audio.SequenceEqual(other.Audio) && Subtitles.SequenceEqual(other.Subtitles);

    public override int GetHashCode() => HashCode.Combine(Audio.Count, Subtitles.Count);
}

/// <summary>
/// One picture of a picture subtitle track: a transparent PNG file shown from <see cref="Start"/> to <see cref="End"/>
/// (seconds on the player's clock) at a place on a canvas of <see cref="CanvasWidth"/> × <see cref="CanvasHeight"/>.
/// The canvas comes with the event the picture arrived in and may change within a track.
/// </summary>
public sealed record SubtitlePicture
{
    [JsonPropertyName("start")] public required double Start { get; init; }
    [JsonPropertyName("end")] public required double End { get; init; }
    [JsonPropertyName("x")] public required double X { get; init; }
    [JsonPropertyName("y")] public required double Y { get; init; }
    [JsonPropertyName("width")] public required double Width { get; init; }
    [JsonPropertyName("height")] public required double Height { get; init; }
    [JsonPropertyName("file")] public required string File { get; init; }
    [JsonIgnore] public double CanvasWidth { get; init; }
    [JsonIgnore] public double CanvasHeight { get; init; }
}

internal sealed class SubtitleTrackKindConverter : JsonConverter<SubtitleTrackKind>
{
    public override SubtitleTrackKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetString() switch
        {
            "text" => SubtitleTrackKind.Text,
            "picture" => SubtitleTrackKind.Picture,
            _ => SubtitleTrackKind.Unsupported,
        };

    public override void Write(Utf8JsonWriter writer, SubtitleTrackKind value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString().ToLowerInvariant());
}
