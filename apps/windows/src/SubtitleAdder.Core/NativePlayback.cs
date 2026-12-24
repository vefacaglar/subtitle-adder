namespace SubtitleAdder.Core;

/// <summary>What is missing when Media Foundation opened a file without being able to play all of it.</summary>
public enum PlaybackGap
{
    None,

    /// <summary>The picture plays without its sound: worth watching while a copy with sound is made.</summary>
    Sound,

    /// <summary>No picture.</summary>
    Picture,
}

/// <summary>
/// When a file plays natively and when it needs the engine's copy (<see cref="PreviewConversion"/>). Media Foundation opens
/// some files it can only play a part of, without reporting a failure.
/// </summary>
public static class NativePlayback
{
    /// <summary>
    /// Media Foundation knows neither RealMedia nor NSV, but takes the sound data in them for an MP3 file and would play noise.
    /// </summary>
    public static bool IsMistakenForAnother(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".rm" or ".rmvb" or ".ra" or ".nsv";

    /// <param name="path">The opened file.</param>
    /// <param name="videoDecodes">Whether the video track that plays has a decoder; <c>null</c> without a video track.</param>
    /// <param name="audioDecodes">The same for the audio track.</param>
    public static PlaybackGap Gap(string path, bool? videoDecodes, bool? audioDecodes)
    {
        if (!MediaFileTypes.IsAudio(path))
        {
            if (videoDecodes == false) return PlaybackGap.Picture;
            // An MP4 with sound only is a proper file; in a rare container a missing picture means it was not understood.
            if (videoDecodes is null && !MediaFileTypes.Associated.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                return PlaybackGap.Picture;
        }
        return audioDecodes == false ? PlaybackGap.Sound : PlaybackGap.None;
    }
}
