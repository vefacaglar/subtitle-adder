@preconcurrency import AVFoundation
import EngineKit
import Foundation
import Observation

/// Preview player: wraps `AVPlayer`, tracks the ~10 Hz playback time and the current line.
@MainActor
@Observable
final class PlayerModel {
    @ObservationIgnored let player = AVPlayer()
    @ObservationIgnored private var timeObserver: Any?
    @ObservationIgnored private var loadTask: Task<Void, Never>?
    @ObservationIgnored private let preparePreview: (@Sendable (URL, Int?) async throws -> PlaybackPreview)?
    @ObservationIgnored private var preview: PlaybackPreview?
    @ObservationIgnored private var pendingPreviewSource: URL?
    @ObservationIgnored private var pendingPreviewPosition: Double?
    private(set) var isPreparingPreview = false
    /// Identifies the current `load`; callbacks of an earlier item compare it and drop out.
    @ObservationIgnored private(set) var loadGeneration = 0
    @ObservationIgnored private var statusObservation: NSKeyValueObservation?
    @ObservationIgnored private var failureObserver: (any NSObjectProtocol)?
    /// Whether the current load has already reported a failure (even if the user dismissed it), so a later failure of
    /// the same load doesn't bring the notice back.
    @ObservationIgnored private var failureReported = false
    /// What the position shows while a seek is still settling (see `PlaybackTimeline`).
    @ObservationIgnored private var timeline = PlaybackTimeline()
    /// The current load should start playing as soon as its item is ready (Settings > "Video açıldığında otomatik oynat").
    @ObservationIgnored private var autoPlayWhenReady = false

    // MARK: Tracks

    /// Position, among the file's audio tracks, of the one the player itself plays; `nil` while unknown.
    private(set) var audioPosition: Int? {
        didSet { if let audioPosition { reportPlayingAudio(audioPosition, of: audioCount) } }
    }
    /// How many audio tracks the player sees; set before `audioPosition`.
    @ObservationIgnored private var audioCount: Int?
    /// Which audio track (by position) of which file is heard; told as soon as it is known, with the number of tracks
    /// the player sees (`nil` for a playback copy, whose position is the file's own).
    @ObservationIgnored var onPlayingAudio: (@MainActor (URL, Int, Int?) -> Void)?
    /// The choice that is really playing; `nil` for the file's own pick. A failed switch falls back to it.
    @ObservationIgnored private var playingChoice: AudioChoice?
    @ObservationIgnored private var switchTask: Task<Void, Never>?
    /// Identifies the latest switch, so that an overtaken one is dropped.
    @ObservationIgnored private var switchGeneration = 0
    /// The engine's playback copy is on screen; it holds one audio track, the chosen one or the file's first.
    private(set) var playsPreview = false
    /// A new playback copy is being made for another audio track; the old one keeps playing meanwhile.
    private(set) var isSwitchingAudio = false
    /// The app draws the video's subtitles itself, so AVFoundation must not draw them too.
    @ObservationIgnored var suppressesNativeSubtitles = false {
        didSet { deselectNativeSubtitles() }
    }
    /// AVKit's own menu picked an audio track: its position and how many it offers.
    @ObservationIgnored var onNativeAudioSelected: (@MainActor (Int, Int) -> Void)?
    /// AVKit's own menu picked a subtitle: its position and how many it offers.
    @ObservationIgnored var onNativeSubtitleSelected: (@MainActor (Int, Int) -> Void)?
    /// Another audio track could not be played; the previous choice (returned here) is still on.
    @ObservationIgnored var onAudioTrackFailed: (@MainActor (String, AudioChoice?) -> Void)?
    @ObservationIgnored private var audioChoice: AudioChoice?
    @ObservationIgnored private var audibleGroup: AVMediaSelectionGroup?
    @ObservationIgnored private var legibleGroup: AVMediaSelectionGroup?
    @ObservationIgnored private var groupsLoaded = false
    @ObservationIgnored private var selectionObserver: (any NSObjectProtocol)?
    /// The file of the current load, when it can be turned into a playback copy.
    @ObservationIgnored private var loadedSource: URL?

    /// Reports playback to the video platform: started, stopped at a position, jumped, or about to be replaced. Not
    /// observed by any view.
    @ObservationIgnored var onPlaybackEvent: (@MainActor (PlaybackEvent) -> Void)?

    /// `.started` has been reported for the current load and not yet answered by a `.paused`.
    @ObservationIgnored private var reportedPlaying = false
    @ObservationIgnored private var timeControlObservation: NSKeyValueObservation?

    private(set) var currentTime: Double = 0
    /// Whether the player is playing (or about to: waiting for the item to be ready). Follows `AVPlayer.timeControlStatus`
    /// and nothing else: only the KVO handler writes it, so it can neither be left `true` on a paused player by a late
    /// periodic tick nor claim playback the player has not started. It trails the player by a main-actor hop, so code that
    /// starts or stops playback and then looks at it has to wait.
    private(set) var isPlaying = false {
        didSet {
            guard isPlaying != oldValue else { return }
            if isPlaying {
                reportedPlaying = true
                onPlaybackEvent?(.started)
            } else if reportedPlaying {
                // A pause that only follows the video being replaced (`load` reported `.leaving`) is not reported again,
                // as it would carry the new video's position.
                reportedPlaying = false
                onPlaybackEvent?(.paused(position))
            }
        }
    }
    private(set) var videoSize = CGSize(width: 16, height: 9)
    /// Stable identity of the line currently playing; updated only when it changes (to avoid needless redraws).
    private(set) var activeID: UUID?
    /// Why the current video can't be played, `nil` while it can (or after the user dismissed the notice). Playback
    /// only; subtitle generation doesn't depend on it (the engine decodes the audio itself). Cleared on every `load`.
    /// Kept as a cause, not as text, so the message follows a UI language switch.
    private(set) var failure: PlaybackFailure?
    private var sentences: [Sentence] = []

    /// Why playback failed. The generic causes are localized when displayed; a system error keeps its own text.
    enum PlaybackFailure: Equatable, Sendable {
        case notPlayable
        case unknown
        case system(String)

        /// Stable identity, independent of the UI language.
        var id: String {
            switch self {
            case .notPlayable: "not-playable"
            case .unknown: "unknown"
            case .system(let text): "system:\(text)"
            }
        }

        /// Readable cause in the current UI language.
        var text: String {
            switch self {
            case .notPlayable: L("Bu biçim oynatılamıyor.")
            case .unknown: L("Bilinmeyen hata")
            case .system(let text): text
            }
        }
    }

    /// "Video oynatılamadı: …" for the status bar; `nil` while playback works.
    var failureMessage: LocalizedMessage? {
        failure.map { cause in
            LocalizedMessage("playback-failed:\(cause.id)") { L("Video oynatılamadı: %@", cause.text) }
        }
    }

    // `isolated` so the main-actor observer token can be removed when a closed window drops its player.
    isolated deinit {
        loadTask?.cancel()
        switchTask?.cancel()
        stopObservingItem()
        player.replaceCurrentItem(with: nil)
    }

    init(preparePreview: (@Sendable (URL, Int?) async throws -> PlaybackPreview)? = nil) {
        self.preparePreview = preparePreview
        // Which tracks play is the file's default or the user's choice, not the system's caption settings.
        player.appliesMediaSelectionCriteriaAutomatically = false
        timeObserver = player.addPeriodicTimeObserver(
            forInterval: CMTime(seconds: 0.1, preferredTimescale: 600),
            queue: .main
        ) { [weak self] time in
            MainActor.assumeIsolated { self?.observe(playerTime: time.seconds) }
        }
        // The single source of `isPlaying`. The handler reads the status when it runs rather than the value it was called
        // with, so however the changes pile up the last one to run leaves the current state.
        timeControlObservation = player.observe(\.timeControlStatus, options: []) { [weak self] _, _ in
            Task { @MainActor in self?.syncPlaybackState() }
        }
    }

    private func syncPlaybackState() {
        let playing = player.timeControlStatus != .paused
        if playing != isPlaying { isPlaying = playing }
    }

    /// Replaces the video. With `autoPlay` playback starts once the new item is ready (never for `nil`, and not when
    /// the video turns out to be unplayable).
    func load(_ url: URL?, autoPlay: Bool = false, audio: AudioChoice? = nil) {
        // Where the video being left was, before anything resets.
        if player.currentItem != nil { onPlaybackEvent?(.leaving(position)) }
        reportedPlaying = false
        loadTask?.cancel()
        switchTask?.cancel()
        switchGeneration += 1
        playingChoice = nil
        loadGeneration += 1
        let generation = loadGeneration
        stopObservingItem()
        isPreparingPreview = false
        pendingPreviewPosition = nil
        pendingPreviewSource = url.flatMap { $0.isFileURL && MediaFileTypes.isMedia($0) ? $0 : nil }
        loadedSource = pendingPreviewSource
        audioChoice = audio
        audioPosition = nil
        audioCount = nil
        playsPreview = false
        isSwitchingAudio = false
        suppressesNativeSubtitles = false
        failure = nil
        failureReported = false
        autoPlayWhenReady = autoPlay && url != nil
        player.pause()
        timeline.reset()
        currentTime = 0
        // Don't use the old video's aspect ratio until the new video size arrives.
        videoSize = CGSize(width: 16, height: 9)
        updateActive()
        player.replaceCurrentItem(with: nil)
        preview = nil
        guard let url else { return }
        // AVFoundation cannot open Windows Media video. Start the local preview directly so a WMV
        // does not depend on which error AVFoundation returns for that particular file.
        if url.isFileURL, url.pathExtension.lowercased() == "wmv", let preparePreview {
            startPreview(of: url, using: preparePreview, generation: generation)
            return
        }
        install(url, generation: generation)
    }

    private func install(_ url: URL, generation: Int) {
        audibleGroup = nil
        legibleGroup = nil
        groupsLoaded = false
        let asset = AVURLAsset(url: url)
        let item = AVPlayerItem(asset: asset)
        observe(item, generation: generation)
        player.replaceCurrentItem(with: item)
        loadTask = Task {
            // Not decodable on this Mac (codec/container); the item's own status may stay "unknown" for such files.
            do {
                let playable = try await asset.load(.isPlayable)
                if !playable {
                    itemFailed(nil, generation: generation)
                    return
                }
            } catch {
                if !Task.isCancelled { itemFailed(error, generation: generation) }
                return
            }
            let audible = try? await asset.loadMediaSelectionGroup(for: .audible)
            let legible = try? await asset.loadMediaSelectionGroup(for: .legible)
            guard !Task.isCancelled, generation == loadGeneration else { return }
            audibleGroup = audible
            legibleGroup = legible
            groupsLoaded = true
            deselectNativeSubtitles()
            applyAudioChoice()
            guard let track = try? await asset.loadTracks(withMediaType: .video).first,
                  let (natural, transform) = try? await track.load(.naturalSize, .preferredTransform),
                  !Task.isCancelled, generation == loadGeneration
            else { return }
            let size = natural.applying(transform)
            if abs(size.width) > 1, abs(size.height) > 1 {
                videoSize = CGSize(width: abs(size.width), height: abs(size.height))
            }
        }
    }

    /// The native player rejected the format. Try once using an MP4 in scratch storage, keeping the selected video
    /// as the source for subtitles, history and export.
    private func itemFailed(_ error: (any Error)?, generation: Int) {
        guard generation == loadGeneration, !failureReported, !isPreparingPreview else { return }
        if let source = pendingPreviewSource, let preparePreview, Self.canTryPreview(after: error) {
            pendingPreviewPosition = currentTime
            autoPlayWhenReady = autoPlayWhenReady || isPlaying
            loadTask?.cancel()
            stopObservingItem()
            player.replaceCurrentItem(with: nil)
            loadGeneration += 1  // Ignore callbacks already queued by the original item.
            startPreview(of: source, using: preparePreview, generation: loadGeneration)
        } else {
            reportFailure(error, generation: generation)
        }
    }

    private func startPreview(
        of source: URL, using prepare: @escaping @Sendable (URL, Int?) async throws -> PlaybackPreview, generation: Int
    ) {
        pendingPreviewSource = nil
        isPreparingPreview = true
        playsPreview = true
        let choice = audioChoice
        let audioTrack = choice?.stream
        loadTask = Task { [weak self] in
            do {
                let copy = try await prepare(source, audioTrack)
                guard let self, !Task.isCancelled, generation == loadGeneration else { return }
                isPreparingPreview = false
                preview = copy
                playsCopy(of: choice)
                install(copy.url, generation: generation)
            } catch {
                guard let self, !Task.isCancelled, generation == loadGeneration else { return }
                isPreparingPreview = false
                reportFailure(error, generation: generation)
            }
        }
    }

    private static func canTryPreview(after error: (any Error)?) -> Bool {
        guard let error else { return true }
        let reason = error as NSError
        guard reason.domain == AVFoundationErrorDomain else { return false }
        return [
            AVError.fileFormatNotRecognized.rawValue, AVError.fileFailedToParse.rawValue,
            AVError.decoderNotFound.rawValue, AVError.operationNotSupportedForAsset.rawValue,
        ].contains(reason.code)
    }

    func cancelPreview() {
        if isPreparingPreview { loadTask?.cancel() }
        if isSwitchingAudio { switchTask?.cancel() }
    }

    // MARK: - Audio tracks

    /// Switches playback to the chosen audio track: natively when AVFoundation sees the same tracks, else through a
    /// playback copy of that track.
    func selectAudio(_ choice: AudioChoice) {
        guard choice != audioChoice else { return }
        audioChoice = choice
        if isPreparingPreview {
            // The copy under way has the old track.
            guard let source = loadedSource, let preparePreview else { return }
            loadTask?.cancel()
            loadGeneration += 1
            startPreview(of: source, using: preparePreview, generation: loadGeneration)
        } else if playsPreview || isSwitchingAudio {
            rebuildPreview()
        } else {
            applyAudioChoice()
        }
    }

    /// Pairs the choice with the player's own tracks by position. Waits (for `itemReady`) while they aren't known.
    private func applyAudioChoice() {
        guard groupsLoaded, !playsPreview, let item = player.currentItem else { return }
        guard let choice = audioChoice else {
            noteHeardTrack(of: item)
            return
        }
        if let audibleGroup, audibleGroup.options.count == choice.count,
           audibleGroup.options.indices.contains(choice.position) {
            // Set first: the selection notification of our own change must not report back.
            playingChoice = choice
            audioCount = choice.count
            audioPosition = choice.position
            item.select(audibleGroup.options[choice.position], in: audibleGroup)
            return
        }
        // Tracks that are not alternatives of one group are switched on and off one by one.
        guard item.status == .readyToPlay, !isSwitchingAudio else { return }
        let tracks = item.tracks.filter { $0.assetTrack?.mediaType == .audio }
        if tracks.count == choice.count {
            for (position, track) in tracks.enumerated() { track.isEnabled = position == choice.position }
            playingChoice = choice
            audioCount = choice.count
            audioPosition = choice.position
        } else {
            rebuildPreview()
        }
    }

    /// The selected option of the audio group, else the first enabled audio track of an item that is ready.
    private func noteHeardTrack(of item: AVPlayerItem) {
        if let audibleGroup, let position = selectedPosition(in: audibleGroup, of: item) {
            audioCount = audibleGroup.options.count
            audioPosition = position
        } else if item.status == .readyToPlay {
            let tracks = item.tracks.filter { $0.assetTrack?.mediaType == .audio }
            if let position = tracks.firstIndex(where: { $0.isEnabled }) {
                audioCount = tracks.count
                audioPosition = position
            }
        }
    }

    /// A playback copy is about to play: it holds the chosen track, else the file's first.
    private func playsCopy(of choice: AudioChoice?) {
        playingChoice = choice
        reportPlayingAudio(choice?.position ?? 0, of: nil)
    }

    private func reportPlayingAudio(_ position: Int, of count: Int?) {
        if let loadedSource { onPlayingAudio?(loadedSource, position, count) }
    }

    /// The switch can't be made: what was playing goes on and is the choice again.
    private func switchFailed(_ reason: String) {
        isSwitchingAudio = false
        audioChoice = playingChoice
        onAudioTrackFailed?(reason, playingChoice)
    }

    /// Makes a playback copy with the chosen track while the current item goes on playing, then swaps it in at the
    /// same position.
    private func rebuildPreview() {
        guard let source = loadedSource, let preparePreview else {
            switchFailed(L("Video oynatılamıyor"))
            return
        }
        let choice = audioChoice
        switchTask?.cancel()
        switchGeneration += 1
        let generation = switchGeneration
        isSwitchingAudio = true
        // The current item keeps its load generation: should the switch fail, its callbacks still count.
        switchTask = Task { [weak self] in
            do {
                let copy = try await preparePreview(source, choice?.stream)
                guard let self, !Task.isCancelled, generation == switchGeneration else { return }
                isSwitchingAudio = false
                // The old item may have failed meanwhile and started a copy of its own, which this one replaces.
                pendingPreviewPosition = isPreparingPreview ? pendingPreviewPosition ?? currentTime : currentTime
                isPreparingPreview = false
                failure = nil
                failureReported = false
                autoPlayWhenReady = autoPlayWhenReady || player.timeControlStatus != .paused
                loadTask?.cancel()
                stopObservingItem()
                loadGeneration += 1
                preview = copy
                playsPreview = true
                playsCopy(of: choice)
                install(copy.url, generation: loadGeneration)
            } catch {
                guard let self, !Task.isCancelled, generation == switchGeneration else { return }
                switchFailed(error.localizedDescription)
            }
        }
    }

    private func selectedPosition(in group: AVMediaSelectionGroup?, of item: AVPlayerItem) -> Int? {
        guard let group, let option = item.currentMediaSelection.selectedMediaOption(in: group) else { return nil }
        return group.options.firstIndex(of: option)
    }

    private func deselectNativeSubtitles() {
        guard suppressesNativeSubtitles, let legibleGroup, let item = player.currentItem else { return }
        item.select(nil, in: legibleGroup)
    }

    /// The selection changed, by us or through AVKit's own menu; the app follows what was picked there.
    private func mediaSelectionChanged() {
        guard groupsLoaded, let item = player.currentItem else { return }
        if !playsPreview, let audibleGroup, let position = selectedPosition(in: audibleGroup, of: item),
           position != audioPosition {
            nativeAudioPicked(position: position, count: audibleGroup.options.count)
        }
        if suppressesNativeSubtitles, let legibleGroup,
           let position = selectedPosition(in: legibleGroup, of: item) {
            item.select(nil, in: legibleGroup)
            onNativeSubtitleSelected?(position, legibleGroup.options.count)
        }
    }

    /// AVKit's own menu picked an audio track: it is what plays now, so a switch under way is dropped, and a later
    /// choice in the app's menu is applied again.
    func nativeAudioPicked(position: Int, count: Int) {
        switchTask?.cancel()
        switchGeneration += 1
        isSwitchingAudio = false
        audioChoice = nil
        playingChoice = nil
        audioCount = count
        audioPosition = position
        onNativeAudioSelected?(position, count)
    }

    /// Records that playback of the item loaded as `generation` failed; a stale generation is ignored. A missing error
    /// (an asset that is simply not playable) gets a generic reason. The first failure of a load wins.
    func reportFailure(_ error: (any Error)?, generation: Int? = nil) {
        guard generation == nil || generation == loadGeneration, !failureReported else { return }
        failureReported = true
        failure = Self.cause(for: error)
        autoPlayWhenReady = false
        player.pause()
    }

    /// Hides the playback notice for the current video; a later failure of the same load doesn't bring it back.
    func dismissFailure() {
        failure = nil
        failureReported = true
    }

    /// Cause of a playback failure; no error means the asset is simply not playable.
    static func cause(for error: (any Error)?) -> PlaybackFailure {
        guard let error else { return .notPlayable }
        let text = error.localizedDescription.trimmingCharacters(in: .whitespacesAndNewlines)
        return text.isEmpty ? .unknown : .system(text)
    }

    /// Watches the item for a failed status and for failing to play to the end.
    private func observe(_ item: AVPlayerItem, generation: Int) {
        statusObservation = item.observe(\.status, options: [.new]) { [weak self] item, _ in
            switch item.status {
            case .failed:
                let error = item.error
                Task { @MainActor in self?.itemFailed(error, generation: generation) }
            case .readyToPlay:
                Task { @MainActor in self?.itemReady(generation: generation) }
            default:
                break
            }
        }
        failureObserver = NotificationCenter.default.addObserver(
            forName: AVPlayerItem.failedToPlayToEndTimeNotification, object: item, queue: .main
        ) { [weak self] note in
            let error = note.userInfo?[AVPlayerItemFailedToPlayToEndTimeErrorKey] as? any Error
            MainActor.assumeIsolated { self?.itemFailed(error, generation: generation) }
        }
        selectionObserver = NotificationCenter.default.addObserver(
            forName: AVPlayerItem.mediaSelectionDidChangeNotification, object: item, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.mediaSelectionChanged() }
        }
    }

    private func stopObservingItem() {
        statusObservation = nil
        if let failureObserver { NotificationCenter.default.removeObserver(failureObserver) }
        failureObserver = nil
        if let selectionObserver { NotificationCenter.default.removeObserver(selectionObserver) }
        selectionObserver = nil
    }

    func setSentences(_ sentences: [Sentence]) {
        self.sentences = sentences
        updateActive()
    }

    /// The item of load `generation` can play: starts it when that load asked for auto-play. A stale generation (the
    /// video was replaced meanwhile), a failed load and a load that already started are ignored.
    func itemReady(generation: Int) {
        guard generation == loadGeneration, failure == nil else { return }
        applyAudioChoice()
        // Without an audio group the track heard is only known now.
        if !playsPreview, audioChoice == nil, let item = player.currentItem { noteHeardTrack(of: item) }
        if let position = pendingPreviewPosition {
            pendingPreviewPosition = nil
            if position > 0 { seek(to: position) }
        }
        if autoPlayWhenReady { play() }
    }

    /// Moves to `seconds` (kept inside the video). The new position shows at once and holds while the player catches up.
    func seek(to seconds: Double) {
        if isPreparingPreview {
            pendingPreviewPosition = max(0, seconds)
            return
        }
        let target = timeline.seek(to: seconds)
        currentTime = target
        updateActive()
        player.seek(to: CMTime(seconds: target, preferredTimescale: 600), toleranceBefore: .zero, toleranceAfter: .zero)
        if player.currentItem != nil { onPlaybackEvent?(.seeked(position)) }
    }

    /// Moves by `seconds` from the shown position, which is the requested one while a seek settles, so held arrow keys
    /// keep adding up instead of restarting from the stale player time. Does nothing without a video.
    func seek(by seconds: Double) {
        guard player.currentItem != nil else { return }
        seek(to: currentTime + seconds)
    }

    func play() {
        if isPreparingPreview {
            autoPlayWhenReady = true
            return
        }
        guard player.currentItem != nil else { return }
        autoPlayWhenReady = false
        player.play()
    }

    /// Pauses, and also cancels an auto-play that is still waiting for the item.
    func pause() {
        autoPlayWhenReady = false
        player.pause()
    }

    func togglePlayback() {
        if isPreparingPreview {
            autoPlayWhenReady.toggle()
            return
        }
        guard player.currentItem != nil else { return }
        if player.timeControlStatus == .paused {
            if let duration = player.currentItem?.duration.seconds, duration.isFinite, currentTime >= duration - 0.05 {
                seek(to: 0)
            }
            play()
        } else {
            pause()
        }
    }

    /// The length of the loaded item in seconds; 0 while unknown (or for a stream without an end).
    var duration: Double {
        let seconds = player.currentItem?.duration.seconds ?? 0
        return seconds.isFinite && seconds > 0 ? seconds : 0
    }

    /// Where playback is now, as the platform records it.
    var position: PlaybackPosition { PlaybackPosition(seconds: currentTime, duration: duration) }

    // MARK: - Volume

    /// Volume of the player (0...1). It lives on the `AVPlayer`, so AVKit's own volume control follows every change
    /// and the choice lasts for the session, across videos.
    var volume: Double { Double(player.volume) }
    var isMuted: Bool { player.isMuted }

    /// Moves the volume by `step` (0.05 is 5 %), counted from silence while muted, and unmutes when it ends above 0.
    func adjustVolume(by step: Double) {
        let base = player.isMuted ? 0 : Double(player.volume)
        // Whole percents, so repeated 5 % steps don't drift.
        let next = (min(max(base + step, 0), 1) * 100).rounded() / 100
        player.volume = Float(next)
        if next > 0, player.isMuted { player.isMuted = false }
    }

    func toggleMute() {
        player.isMuted.toggle()
    }

    // MARK: - Time

    /// The periodic observer's time. `now` is injectable for tests.
    func observe(playerTime seconds: Double, now: ContinuousClock.Instant = .now) {
        let duration = player.currentItem?.duration.seconds ?? 0
        timeline.observe(position: seconds, duration: duration, now: now)
        if currentTime != timeline.position { currentTime = timeline.position }
        updateActive()
    }

    private func updateActive() {
        let id = sentences.activeIndex(at: currentTime).map { sentences[$0].uid }
        if id != activeID { activeID = id }
    }
}
