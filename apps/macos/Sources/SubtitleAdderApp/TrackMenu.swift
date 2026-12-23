import EngineKit
import Foundation

/// What a container's language tag (ISO 639-1 or 639-2, `en-US`) says.
enum TrackLanguage {
    private static let codes: [String: String] = [
        "tr": "tr", "tur": "tr", "en": "en", "eng": "en", "de": "de", "deu": "de", "ger": "de",
        "fr": "fr", "fra": "fr", "fre": "fr", "es": "es", "spa": "es", "pt": "pt", "por": "pt",
        "ru": "ru", "rus": "ru", "ja": "ja", "jpn": "ja", "zh": "zh", "zho": "zh", "chi": "zh",
    ]

    private static func base(_ tag: String) -> String {
        let trimmed = tag.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return trimmed.split(whereSeparator: { $0 == "-" || $0 == "_" }).first.map(String.init) ?? ""
    }

    /// The ISO 639-1 code for the languages the app has a name for.
    static func code(_ tag: String) -> String? { codes[base(tag)] }

    /// The app's name of the language, else the tag in capitals; `nil` for a blank or undetermined tag.
    static func name(_ tag: String) -> String? {
        if ["", "und", "zxx", "mis", "mul"].contains(base(tag)) { return nil }
        if let code = code(tag), let language = SubtitleLanguage(rawValue: code) { return language.shortName }
        return tag.trimmingCharacters(in: .whitespacesAndNewlines).uppercased()
    }
}

/// What a chosen menu entry asks for.
enum TrackChoice: Hashable, Sendable {
    case audio(Int)
    case subtitle(Int)
    /// None of the video's own subtitles.
    case subtitlesOff
}

struct TrackItem: Identifiable, Equatable {
    let choice: TrackChoice
    let label: String
    var isActive: Bool
    var isEnabled = true
    var id: TrackChoice { choice }
}

/// The player's audio and subtitle menu (the Rust app's `media_tracks.rs`).
struct TrackMenu: Equatable {
    var audio: [TrackItem] = []
    var subtitles: [TrackItem] = []

    /// There is something to choose: more than one audio track, or a subtitle track in the file.
    var isEmpty: Bool { audio.isEmpty && subtitles.isEmpty }

    /// `activeAudio` is the position of the audio track playing; `reading` the text track being read and its progress;
    /// `loaded` the text track whose lines are in the list, `loadedPristine` whether they are still exactly the
    /// track's; `shownPictures` the image track drawn over the video. The subtitle entries are one choice.
    static func build(
        _ tracks: MediaTracks, activeAudio: Int?, reading: (track: Int, fraction: Double?)?, loaded: Int?,
        loadedPristine: Bool, shownPictures: Int?
    ) -> TrackMenu {
        var menu = TrackMenu()
        if tracks.audio.count > 1 {
            menu.audio = tracks.audio.enumerated().map { position, track in
                TrackItem(
                    choice: .audio(track.index), label: audioLabel(track, position: position + 1),
                    isActive: position == activeAudio
                )
            }
        }
        guard !tracks.subtitles.isEmpty else { return menu }
        menu.subtitles = [TrackItem(
            choice: .subtitlesOff, label: L("Kapalı"),
            isActive: shownPictures == nil && loaded == nil && reading == nil,
            isEnabled: shownPictures != nil || loaded == nil || loadedPristine
        )]
        for (position, track) in tracks.subtitles.enumerated() {
            var label = subtitleLabel(track, position: position + 1)
            var enabled = true
            if let reading, reading.track == track.index, track.isText {
                let percent = SubtitleViewModel.percent(reading.fraction ?? 0)
                label += " — " + L("Okunuyor… %lld%%", percent)
                enabled = false
            }
            let active = track.isPicture
                ? shownPictures == track.index
                : shownPictures == nil && loaded == track.index
            menu.subtitles.append(TrackItem(
                choice: .subtitle(track.index), label: label, isActive: active, isEnabled: enabled
            ))
        }
        return menu
    }

    /// `English — Commentary (AAC, stereo)`; `Track 2 (AC-3, 5.1)` when the stream names neither.
    static func audioLabel(_ track: MediaTracks.Audio, position: Int) -> String {
        label(
            language: track.language, title: track.title, position: position,
            details: [codecTitle(track.codec), channelsText(track.channels)]
        )
    }

    static func subtitleLabel(_ track: MediaTracks.Subtitle, position: Int) -> String {
        label(
            language: track.language, title: track.title, position: position,
            details: [codecTitle(track.codec), track.forced ? L("zorunlu") : ""]
        )
    }

    private static func label(language: String?, title: String?, position: Int, details: [String]) -> String {
        let languageName = language.flatMap(TrackLanguage.name)
        var ownTitle = title?.trimmingCharacters(in: .whitespacesAndNewlines)
        // A title that only repeats the language says nothing more.
        if ownTitle?.isEmpty == true || ownTitle?.lowercased() == languageName?.lowercased() { ownTitle = nil }
        let name: String
        switch (languageName, ownTitle) {
        case (let language?, let title?): name = "\(language) — \(title)"
        case (let language?, nil): name = language
        case (nil, let title?): name = title
        case (nil, nil): name = L("Parça %lld", position)
        }
        let known = details.filter { !$0.isEmpty }
        return known.isEmpty ? name : "\(name) (\(known.joined(separator: ", ")))"
    }

    static func codecTitle(_ codec: String?) -> String {
        // The engine says "unknown" for a stream it has no decoder for.
        guard let codec, !codec.isEmpty, codec.lowercased() != "unknown" else { return "" }
        let name = codec.lowercased()
        let known = [
            "aac": "AAC", "aac_latm": "AAC", "ac3": "AC-3", "eac3": "E-AC-3", "truehd": "TrueHD", "dts": "DTS",
            "flac": "FLAC", "opus": "Opus", "vorbis": "Vorbis", "mp3": "MP3", "mp3float": "MP3", "mp2": "MP2",
            "alac": "ALAC", "subrip": "SRT", "srt": "SRT", "ass": "ASS", "ssa": "SSA", "mov_text": "TX3G",
            "webvtt": "WebVTT", "text": "Text", "hdmv_pgs_subtitle": "PGS", "pgssub": "PGS",
            "dvd_subtitle": "VobSub", "dvdsub": "VobSub", "dvb_subtitle": "DVB", "dvbsub": "DVB", "xsub": "XSUB",
        ]
        if let title = known[name] { return title }
        return name.hasPrefix("pcm_") ? "PCM" : codec.uppercased()
    }

    static func channelsText(_ channels: Int?) -> String {
        switch channels ?? 0 {
        case ..<1: ""
        case 1: L("mono")
        case 2: L("stereo")
        case 6: "5.1"
        case 8: "7.1"
        case let count: L("%lld kanal", count)
        }
    }
}
