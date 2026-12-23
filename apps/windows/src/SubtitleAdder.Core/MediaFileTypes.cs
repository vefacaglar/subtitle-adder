namespace SubtitleAdder.Core;

/// <summary>
/// The video and audio files the app opens: the one list behind the open dialogs, the explorer and media index, the
/// companion video search of a subtitle file, the stream MIME types and the Windows file associations. Extensions are
/// lower-case with the dot; matching ignores case. Same content as the macOS app's <c>MediaFileTypes</c> (keep the two in
/// sync). What Media Foundation can't play goes through the engine's <c>preview</c> (<see cref="PreviewConversion"/>).
/// </summary>
public static class MediaFileTypes
{
    /// <summary>The types the app is fully registered for: the most common ones, first in every search.</summary>
    private static readonly string[] CommonVideo =
    [
        ".mp4", ".mov", ".m4v", ".mkv", ".avi", ".webm", ".wmv", ".mpg", ".mpeg", ".ts", ".mts", ".m2ts", ".3gp", ".flv",
    ];

    private static readonly string[] CommonAudio = [".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wma"];

    private static readonly string[] OtherVideo =
    [
        // MPEG program, elementary and transport streams, camcorder variants
        ".vob", ".m2v", ".m1v", ".mpe", ".mpv", ".mp2v", ".m2t", ".tp", ".trp", ".mod", ".tod",
        // Ogg, Matroska 3D, ASF, AVI flavors, RealMedia, Flash
        ".ogv", ".ogm", ".mk3d", ".asf", ".divx", ".xvid", ".rm", ".rmvb", ".f4v",
        // Professional and broadcast
        ".mxf", ".dv", ".gxf", ".wtv", ".dvr-ms",
        // ISO/QuickTime family
        ".3g2", ".3gp2", ".mj2", ".qt", ".mpg4", ".mp4v",
        // Other containers and raw streams
        ".nut", ".amv", ".y4m", ".ivf", ".h264", ".264", ".h265", ".265", ".hevc", ".nsv", ".bik", ".smk", ".roq", ".swf",
    ];

    private static readonly string[] OtherAudio =
    [
        // Matroska audio, Dolby and DTS raw streams
        ".mka", ".ac3", ".eac3", ".dts", ".dtshd", ".thd", ".truehd", ".mlp",
        // Uncompressed and lossless
        ".aif", ".aiff", ".aifc", ".ape", ".wv", ".tta", ".tak", ".w64", ".caf", ".au", ".snd", ".voc", ".dsf", ".dff",
        // Speech and other lossy codecs
        ".amr", ".awb", ".mp2", ".mp1", ".m4b", ".m4r", ".oga", ".spx", ".mpc", ".ra", ".weba", ".gsm", ".aa3", ".oma",
    ];

    public static IReadOnlyList<string> Video { get; } = [.. CommonVideo, .. OtherVideo];

    /// <summary>Files without a picture.</summary>
    public static IReadOnlyList<string> Audio { get; } = [.. CommonAudio, .. OtherAudio];

    /// <summary>Every accepted type, video first.</summary>
    public static IReadOnlyList<string> All { get; } = [.. Video, .. Audio];

    /// <summary>The types registered with Windows as the app's own (a default is set only where the user has none).</summary>
    public static IReadOnlyList<string> Associated { get; } = [.. CommonVideo, .. CommonAudio];

    /// <summary>The types the app is only offered for under "Open with"; whatever opens them today keeps opening them.</summary>
    public static IReadOnlyList<string> OpenWithOnly { get; } = [.. OtherVideo, .. OtherAudio];

    /// <summary>Order in which the video next to a subtitle file is looked for: the two most common containers first.</summary>
    public static IReadOnlyList<string> CompanionSearchOrder { get; } = [".mp4", ".mkv", .. All.Where(e => e is not (".mp4" or ".mkv"))];

    private static readonly HashSet<string> AllSet = new(All, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AudioSet = new(Audio, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the path has a video or audio extension.</summary>
    public static bool IsMedia(string? path) => !string.IsNullOrWhiteSpace(path) && AllSet.Contains(Path.GetExtension(path));

    /// <summary>Whether the path has an audio-only extension (no picture to show).</summary>
    public static bool IsAudio(string? path) => !string.IsNullOrWhiteSpace(path) && AudioSet.Contains(Path.GetExtension(path));

    /// <summary>The MIME type Media Foundation picks its demuxer by.</summary>
    public static string MimeType(string? path) => Path.GetExtension(path)?.ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" or ".mpg4" or ".mp4v" or ".f4v" => "video/mp4",
        ".mkv" or ".mk3d" => "video/x-matroska",
        ".webm" => "video/webm",
        ".mov" or ".qt" => "video/quicktime",
        ".avi" or ".divx" or ".xvid" or ".amv" => "video/x-msvideo",
        ".wmv" => "video/x-ms-wmv",
        ".asf" or ".dvr-ms" => "video/x-ms-asf",
        ".mpg" or ".mpeg" or ".vob" or ".mod" or ".tod" or ".mpe" or ".m1v" or ".m2v" or ".mpv" or ".mp2v" => "video/mpeg",
        ".ts" or ".mts" or ".m2ts" or ".m2t" or ".tp" or ".trp" => "video/mp2t",
        ".3gp" => "video/3gpp",
        ".3g2" or ".3gp2" => "video/3gpp2",
        ".flv" => "video/x-flv",
        ".ogv" or ".ogm" => "video/ogg",
        ".rm" or ".rmvb" => "application/vnd.rn-realmedia",
        ".mxf" => "application/mxf",
        ".dv" => "video/dv",
        ".mj2" => "video/mj2",
        ".h264" or ".264" => "video/h264",
        ".h265" or ".265" or ".hevc" => "video/h265",
        ".swf" => "application/x-shockwave-flash",
        ".wtv" => "video/x-ms-wtv",
        ".gxf" => "application/gxf",
        ".nut" => "video/x-nut",
        ".y4m" => "video/x-yuv4mpeg",
        ".ivf" => "video/x-ivf",
        ".nsv" => "video/x-nsv",
        ".bik" => "video/x-bink",
        ".smk" => "video/x-smacker",
        ".roq" => "video/x-roq",
        ".mp3" or ".mp2" or ".mp1" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".m4a" or ".m4b" or ".m4r" => "audio/mp4",
        ".aac" => "audio/aac",
        ".flac" => "audio/flac",
        ".ogg" or ".opus" or ".oga" or ".spx" => "audio/ogg",
        ".wma" => "audio/x-ms-wma",
        ".mka" => "audio/x-matroska",
        ".weba" => "audio/webm",
        ".ac3" => "audio/ac3",
        ".eac3" => "audio/eac3",
        ".dts" or ".dtshd" => "audio/vnd.dts",
        ".thd" or ".truehd" or ".mlp" => "audio/vnd.dolby.mlp",
        ".aif" or ".aiff" or ".aifc" => "audio/aiff",
        ".ape" => "audio/x-ape",
        ".wv" => "audio/x-wavpack",
        ".tta" => "audio/x-tta",
        ".tak" => "audio/x-tak",
        ".w64" => "audio/x-w64",
        ".caf" => "audio/x-caf",
        ".au" or ".snd" => "audio/basic",
        ".voc" => "audio/x-voc",
        ".dsf" => "audio/x-dsf",
        ".dff" => "audio/x-dff",
        ".amr" => "audio/amr",
        ".awb" => "audio/amr-wb",
        ".mpc" => "audio/x-musepack",
        ".ra" => "audio/x-pn-realaudio",
        ".gsm" => "audio/x-gsm",
        ".aa3" or ".oma" => "audio/x-oma",
        _ => "video/mp4",
    };
}
