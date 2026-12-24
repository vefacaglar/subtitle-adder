import EngineKit
import Foundation
import Observation

/// The user's (or the player's) audio track: what to play and what to transcribe.
struct AudioChoice: Equatable, Sendable {
    /// The container stream index.
    var stream: Int
    /// Position among the file's audio tracks; the player pairs its own tracks by it.
    var position: Int
    /// Number of audio tracks in the file.
    var count: Int
}

/// A text track being read into the list.
struct EmbeddedRead {
    let id: UUID
    let video: URL
    let track: Int
    let session: VideoSession
    var fraction: Double?
    /// Chosen for the user when the video opened: failures are not shown.
    var automatic: Bool
    /// Snapshots go into the list while the track is read (nothing the user made is in it); otherwise the whole track
    /// replaces the list at the end.
    let progressive: Bool
    /// A snapshot of it is in the list.
    var applied = false
    /// The session when the read started.
    let revision: Int
    let jobID: UUID
}

/// A picture with the canvas its position refers to (a track may change its canvas on the way).
struct PlacedPicture: Equatable, Sendable {
    let picture: SubtitlePicture
    let canvas: CGSize
}

/// What the view model knows about the tracks of the videos of this run. Nothing here is persisted.
@MainActor
@Observable
final class MediaTracksState {
    /// The video `tracks` belongs to.
    @ObservationIgnored var video: URL?
    /// The tracks of the video on screen; `nil` until the engine has listed them.
    var tracks: MediaTracks?
    /// Audio tracks the user chose, by video.
    var audioChoices: [URL: AudioChoice] = [:]
    /// The audio tracks of the videos listed in this run.
    @ObservationIgnored var knownAudio: [URL: [MediaTracks.Audio]] = [:]
    /// The audio track (by position) the player played last, by video. `count` is how many tracks the player sees,
    /// `nil` when the position is already in the file's own numbering (a playback copy).
    var playingAudio: [URL: (position: Int, count: Int?)] = [:]
    /// Videos whose own subtitles the user turned off; none is chosen for them again in this run.
    @ObservationIgnored var subtitlesOff: Set<URL> = []
    var read: EmbeddedRead?
    /// The image subtitle track drawn over the video.
    var pictureTrack: Int?
    var pictures: [PlacedPicture] = []
    /// Why a chosen track could not be used; shown in the status bar until dismissed.
    var notice: LocalizedMessage?

    @ObservationIgnored var tracksTask: Task<Void, Never>?
    @ObservationIgnored var readTask: Task<Void, Never>?
    @ObservationIgnored var pictureTask: Task<Void, Never>?
}
