using System.Globalization;

namespace SubtitleAdder.EngineKit;

/// <summary>The engine's track commands: listing streams, reading subtitles out of a video, one audio track, previews.</summary>
public sealed partial class EngineClient
{
    /// <summary><c>--audio-track N</c>, or nothing for the engine's own choice.</summary>
    internal static IReadOnlyList<string> AudioTrackArguments(int? audioTrack) =>
        audioTrack is { } index ? ["--audio-track", index.ToString(CultureInfo.InvariantCulture)] : [];

    /// <summary>Lists the audio and subtitle streams of <paramref name="media"/> without decoding them.</summary>
    public Task<MediaTracks> TracksAsync(string media, CancellationToken cancellationToken = default) =>
        // On the thread pool: starting the process can take hundreds of milliseconds and the caller is the UI thread.
        Task.Run(async () =>
        {
            var tracks = MediaTracks.Empty;
            await foreach (var engineEvent in Stream(["tracks", media, "--json"], null, cancellationToken).ConfigureAwait(false))
            {
                if (engineEvent is EngineEvent.Tracks listed) tracks = listed.Value;
            }
            return tracks;
        }, cancellationToken);

    /// <summary>
    /// Reads subtitle stream <paramref name="track"/> out of <paramref name="media"/>: stage events, then growing
    /// <see cref="EngineEvent.Subtitles"/> snapshots for a text track or <see cref="EngineEvent.Pictures"/> batches for a
    /// picture track (whose PNG files go below <paramref name="outDir"/>). The last of them is complete.
    /// </summary>
    public IAsyncEnumerable<EngineEvent> ExtractSubtitles(
        string media, int track, string? outDir = null, CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "extract-subtitles", media, "--track", track.ToString(CultureInfo.InvariantCulture), "--json" };
        if (outDir is not null) args.AddRange(["--out-dir", outDir]);
        return Stream(args, null, cancellationToken);
    }

    /// <summary><see cref="ExtractAudio(string, string, CancellationToken)"/> of one audio stream (<c>null</c>: the engine's own choice).</summary>
    public IAsyncEnumerable<EngineEvent> ExtractAudio(
        string video, string outDir, int? audioTrack, CancellationToken cancellationToken = default) =>
        Stream([.. ExtractAudioArguments(video, outDir), .. AudioTrackArguments(audioTrack)], null, cancellationToken);

    /// <summary>
    /// Writes an MP4 copy of <paramref name="media"/> that Media Foundation can play to <paramref name="output"/> (which
    /// must not exist yet), with audio stream <paramref name="audioTrack"/> or the engine's own choice.
    /// </summary>
    public Task MakePreviewAsync(
        string media, string output, int? audioTrack = null, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            List<string> args = ["preview", media, "--output", output, "--json", .. AudioTrackArguments(audioTrack)];
            await foreach (var _ in Stream(args, null, cancellationToken).ConfigureAwait(false))
            {
            }
        }, cancellationToken);
}
