import EngineKit
import Foundation

/// The video's own tracks: which audio track plays and is transcribed, its text subtitles read into the list, and its
/// image subtitles shown over the picture.
///
/// Lines read from the video are not the user's work until they change them (`VideoSession.isEmbeddedPristine`), and a
/// read never puts anything over lines the user made: it stops when the session stops being what it was.
extension SubtitleViewModel {
    // MARK: - Listing

    /// Another video is on screen (or none): lists its tracks and, when it has no lines, chooses a subtitle track.
    func showTracks(of video: URL?) {
        // Another window showing the same video changes nothing.
        if let video, video == media.video, media.tracks != nil { return }
        media.tracksTask?.cancel()
        media.tracksTask = nil
        stopPictures()
        media.tracks = nil
        media.notice = nil
        media.video = video
        // Lines of a read that stopped half-way (and were kept because the user changed them) are not all of the track.
        if let video, foreground.video == video, foreground.embeddedTrack != nil, !foreground.embeddedComplete,
           media.read == nil {
            media.notice = Self.partialReadNotice
        }
        guard let video, let engine = catalog.engine else { return }
        media.tracksTask = Task { [weak self] in
            // A file whose streams can't be listed plays as before, without a track menu.
            guard let tracks = try? await engine.tracks(of: video) else { return }
            guard let self, !Task.isCancelled, media.video == video else { return }
            media.tracks = tracks
            media.knownAudio[Self.sessionKey(video)] = tracks.audio
            chooseSubtitlesAutomatically()
        }
    }

    // MARK: - Audio

    func audioChoice(for video: URL) -> AudioChoice? { media.audioChoices[Self.sessionKey(video)] }

    /// The `--audio-track` a transcription of `video` passes: the chosen track, else the one the player plays when the
    /// file has several. Left to the engine only when that isn't known: its own pick (FFmpeg's "best" stream) need not
    /// be the one that is heard.
    func transcriptionAudioTrack(for video: URL) -> Int? {
        if let choice = audioChoice(for: video) { return choice.stream }
        guard let audio = media.knownAudio[Self.sessionKey(video)], audio.count > 1,
              let position = playingAudioPosition(of: video)
        else { return nil }
        return audio[position].index
    }

    /// The position, among the engine's audio tracks, of the one the player plays. A player that sees another number of
    /// tracks can't be paired by position, so the track is then unknown.
    func playingAudioPosition(of video: URL) -> Int? {
        let key = Self.sessionKey(video)
        guard let audio = media.knownAudio[key], let playing = media.playingAudio[key],
              playing.count == nil || playing.count == audio.count, audio.indices.contains(playing.position)
        else { return nil }
        return playing.position
    }

    /// The player reports which of `video`'s audio tracks (by position) it plays.
    func playerPlaysAudio(position: Int, count: Int? = nil, of video: URL) {
        media.playingAudio[Self.sessionKey(video)] = (position, count)
    }

    /// The user picked an audio track of the video on screen; returns what the player has to switch to.
    @discardableResult
    func chooseAudio(stream: Int) -> AudioChoice? {
        guard let video, let audio = media.tracks?.audio,
              let position = audio.firstIndex(where: { $0.index == stream })
        else { return nil }
        let choice = AudioChoice(stream: stream, position: position, count: audio.count)
        media.notice = nil
        media.audioChoices[Self.sessionKey(video)] = choice
        return choice
    }

    /// The same, picked in the player's own menu, which only knows positions.
    func playerChoseAudio(position: Int, count: Int) {
        guard let audio = media.tracks?.audio, audio.count == count, audio.indices.contains(position) else { return }
        chooseAudio(stream: audio[position].index)
    }

    /// The player could not switch and kept `previous`.
    func audioTrackFailed(_ details: String, keeping previous: AudioChoice?) {
        guard let video else { return }
        media.audioChoices[Self.sessionKey(video)] = previous
        media.notice = LocalizedMessage("audio-track-failed:\(details)") { L("Ses parçası açılamadı: %@", details) }
    }

    // MARK: - Choosing subtitles

    /// The player's own menu picked a subtitle: the `position`-th of `count` text tracks, paired only when the counts
    /// agree.
    func playerChoseSubtitle(position: Int, count: Int) {
        let text = media.tracks?.subtitles.filter(\.isText) ?? []
        guard text.count == count, text.indices.contains(position) else { return }
        chooseSubtitleTrack(text[position].index)
    }

    func chooseSubtitleTrack(_ stream: Int) {
        guard let video, let info = media.tracks?.subtitles.first(where: { $0.index == stream }) else { return }
        media.subtitlesOff.remove(Self.sessionKey(video))
        media.notice = nil
        let session = foreground
        if info.isPicture {
            guard media.pictureTrack != stream else { return }
            commitDraft()
            stopEmbeddedRead()
            dropEmbeddedLines(of: session)
            showPictures(track: stream, of: video)
        } else {
            stopPictures()
            let loaded = session.embeddedTrack == stream && session.embeddedComplete && session.isEmbeddedPristine
            if !loaded { readSubtitles(track: stream, of: video, automatic: false) }
        }
    }

    /// "Kapalı": none of the video's own subtitles, now and when it is opened again during this run.
    func turnSubtitlesOff() {
        guard let video else { return }
        commitDraft()
        media.subtitlesOff.insert(Self.sessionKey(video))
        media.notice = nil
        stopPictures()
        stopEmbeddedRead()
        dropEmbeddedLines(of: foreground)
    }

    /// The track loaded for the user when a video opens with no lines: the first text track in the UI language (a
    /// non-forced one first), else the default text track; with neither, the same rule over the image tracks.
    nonisolated static func automaticTrack(
        _ tracks: [MediaTracks.Subtitle], uiLanguage: String
    ) -> MediaTracks.Subtitle? {
        func pick(_ kind: [MediaTracks.Subtitle]) -> MediaTracks.Subtitle? {
            let own = kind.filter { $0.language.flatMap(TrackLanguage.code) == uiLanguage }
            return own.first { !$0.forced } ?? own.first ?? kind.first { $0.isDefault }
        }
        return pick(tracks.filter(\.isText)) ?? pick(tracks.filter(\.isPicture))
    }

    private func chooseSubtitlesAutomatically() {
        let session = foreground
        guard let video = session.video, media.video == video, let tracks = media.tracks,
              !media.subtitlesOff.contains(Self.sessionKey(video)), media.read == nil,
              session.sentences.isEmpty, session.translations.isEmpty, !session.hasUnsavedEdits,
              session.loadedSubtitle == nil, session.embeddedTrack == nil, session.status == .idle, session.job == nil,
              session.batchItemID == nil, !isWaitingInPlaylist(video), pendingOpen == nil,
              // A subtitle file next to the video wins.
              SubtitleParser.findSidecar(for: video) == nil,
              let track = Self.automaticTrack(tracks.subtitles, uiLanguage: LanguageState.shared.language.rawValue)
        else { return }
        if track.isPicture {
            showPictures(track: track.index, of: video)
        } else {
            readSubtitles(track: track.index, of: video, automatic: true)
        }
    }

    // MARK: - Reading a text track

    /// The list is being filled from the video and is not complete yet: translating, saving and exporting wait.
    func isFillingFromVideo(_ session: VideoSession) -> Bool {
        guard let read = media.read, read.progressive, read.session === session else { return false }
        return session.isEmbeddedPristine || (session.sentences.isEmpty && !session.hasUnsavedEdits)
    }

    /// The progress line of a track being read for the video on screen.
    var subtitleReadText: String? {
        guard let read = media.read, read.session === foreground else { return nil }
        return read.fraction.map { L("Okunuyor… %lld%%", Self.percent($0)) } ?? L("Altyazı okunuyor…")
    }

    private func isWaitingInPlaylist(_ video: URL) -> Bool {
        guard isPlaylistRunning else { return false }
        let key = Self.sessionKey(video)
        return playlist.contains {
            ($0.state == .pending || $0.state == .working) && Self.sessionKey($0.videoURL) == key
        }
    }

    /// Whether a read may fill `session` as it goes: nothing the user made is in it and nothing runs on it.
    private func takesSnapshots(_ session: VideoSession) -> Bool {
        let empty = session.sentences.isEmpty && session.translations.isEmpty && !session.hasUnsavedEdits
            && session.loadedSubtitle == nil
        return (empty || session.isEmbeddedPristine) && session.job == nil && !session.isWorking
            && session.batchItemID == nil && !(session.video.map(isWaitingInPlaylist) ?? false)
    }

    func readSubtitles(track: Int, of video: URL, automatic: Bool) {
        let session = foreground
        guard session.video == video, let engine = catalog.engine else { return }
        if let read = media.read, read.track == track, read.session === session {
            media.read?.automatic = read.automatic && automatic
            return
        }
        stopEmbeddedRead()
        commitDraft()
        let id = UUID()
        let progressive = takesSnapshots(session)
        media.read = EmbeddedRead(
            id: id, video: video, track: track, session: session, automatic: automatic, progressive: progressive,
            revision: session.revision, jobID: session.jobID
        )
        let outDir = WorkingDirectory.ensureExists()
        media.readTask = Task { [weak self] in
            var whole: [Sentence]?
            var failure: String?
            do {
                for try await event in engine.extractSubtitles(video: video, track: track, outDir: outDir) {
                    guard let self, media.read?.id == id, !Task.isCancelled else { return }
                    switch event {
                    case .stage(_, let fraction):
                        media.read?.fraction = fraction
                    case .subtitles(let stream, let complete, let lines) where stream == track:
                        if complete { whole = lines }
                        if progressive, !applySnapshot(lines, complete: complete) { return }
                    default:
                        break
                    }
                }
            } catch {
                failure = error.localizedDescription
            }
            guard let self, media.read?.id == id, !Task.isCancelled else { return }
            finishRead(whole: whole, failure: failure)
        }
    }

    /// A snapshot of the progressive read. `false` when the session is no longer the read's to fill: the read is over.
    private func applySnapshot(_ lines: [Sentence], complete: Bool) -> Bool {
        guard var read = media.read else { return false }
        let session = read.session
        let busy = session !== foreground || session.job != nil || session.isWorking || session.batchItemID != nil
            || isWaitingInPlaylist(read.video)
        // Text being typed into one of the lines is the user's work before it is committed.
        let typing = session.draft.map { draft in
            session.sentences.contains { $0.uid == draft.uid && $0.text != draft.text }
        } ?? false
        let mayFill = read.applied
            ? session.embeddedTrack == read.track && session.isEmbeddedPristine
            : session.revision == read.revision && takesSnapshots(session)
        guard !busy, mayFill, !typing else {
            media.read = nil
            // Typed text is committed first: it makes the lines the user's.
            if session === foreground {
                commitDraft()
                commitTranslationDraft()
            }
            // Part of a track that nobody changed must not stay as if it were all of it.
            if busy, read.applied, !session.embeddedComplete { dropEmbeddedLines(of: session) }
            if read.applied, session.embeddedTrack == read.track, !session.embeddedComplete {
                media.notice = .key("Videodaki altyazının yalnızca bir kısmı yüklendi: okunurken altyazı değişti. Parçayı yeniden seç.")
            } else if !busy, !read.applied, !read.automatic {
                media.notice = Self.outdatedReadNotice
            }
            return false
        }
        guard !lines.isEmpty else { return true }
        if read.applied {
            session.sentences = session.sentences.mergedWithSnapshot(lines)
            session.embeddedComplete = complete
        } else {
            undoManager?.removeAllActions()
            session.load(embeddedTrack: read.track, lines: lines, complete: complete, language: trackLanguage(read.track))
            read.applied = true
            media.read = read
        }
        return true
    }

    private func finishRead(whole: [Sentence]?, failure: String?) {
        guard let read = media.read else { return }
        media.read = nil
        if let failure {
            if read.applied {
                media.notice = LocalizedMessage("embedded-partial:\(failure)") {
                    L("Videodaki altyazının yalnızca bir kısmı yüklendi: %@", failure)
                }
            } else if !read.automatic {
                media.notice = LocalizedMessage("embedded-failed:\(failure)") {
                    L("Videodaki altyazı okunamadı: %@", failure)
                }
            }
            return
        }
        guard let whole else { return }
        if whole.isEmpty {
            if !read.automatic {
                media.notice = LocalizedMessage("embedded-empty") {
                    L("Videodaki altyazı okunamadı: %@", L("Parçada satır yok"))
                }
            }
        } else if !read.progressive {
            replaceLines(with: whole, after: read)
        }
    }

    /// The whole track over lines the list already had: like opening a subtitle file, and only when the session is
    /// still what it was when the track was chosen.
    private func replaceLines(with lines: [Sentence], after read: EmbeddedRead) {
        let session = read.session
        // Text still being typed is a change like any other: committed, it makes the read outdated.
        if session === foreground {
            commitDraft()
            commitTranslationDraft()
        }
        // A question that is already open is not answered on the user's behalf.
        guard session === foreground, session.revision == read.revision, session.jobID == read.jobID,
              pendingOpen == nil
        else {
            media.notice = Self.outdatedReadNotice
            return
        }
        guard session.batchItemID == nil else {
            openRefusal = Self.batchBusyMessage
            return
        }
        let language = trackLanguage(read.track)
        let replace: @MainActor () -> Void = { [weak self, weak session] in
            guard let self, let session, session === foreground, session.batchItemID == nil else { return }
            stopJob(of: session)
            undoManager?.removeAllActions()
            session.load(embeddedTrack: read.track, lines: lines, complete: true, language: language)
            // A notice about the half-read lines this replaces no longer applies.
            media.notice = nil
        }
        // Lines that are nowhere on disk and can't be had again (an unsaved transcription) are asked about too.
        // With a translation, what was saved is the translation: the lines themselves are not on disk.
        let onDisk = !session.hasUnsavedEdits && session.translations.isEmpty
            && (session.savedSubtitleName != nil || session.loadedSubtitle != nil)
        let losesLines = session.hasUnsavedEdits
            || (!session.sentences.isEmpty && !onDisk && !session.isReconstructible)
        if losesLines || session.isWorking {
            pendingOpen = PendingOpen(stopsJob: session.isWorking, losesEdits: losesLines, perform: replace)
        } else {
            replace()
        }
    }

    static var partialReadNotice: LocalizedMessage {
        .key("Videodaki altyazının yalnızca bir kısmı yüklendi. Parçayı yeniden seç.")
    }

    private static var outdatedReadNotice: LocalizedMessage {
        .key("Videodaki altyazı yüklenmedi: okunurken altyazı değişti. Parçayı yeniden seç.")
    }

    /// The track's language when it is one the app can translate from.
    private func trackLanguage(_ track: Int) -> String? {
        guard let tag = media.tracks?.subtitles.first(where: { $0.index == track })?.language,
              let code = TrackLanguage.code(tag), SubtitleLanguage(rawValue: code) != nil
        else { return nil }
        return code
    }

    /// Stops the read (of `session`, when given). Lines of a half-read track that nobody changed go with it, so the
    /// list never shows part of a track as if it were all of it.
    func stopEmbeddedRead(of session: VideoSession? = nil, replacingLines: Bool = false) {
        guard let read = media.read, session == nil || read.session === session else { return }
        media.readTask?.cancel()
        media.readTask = nil
        media.read = nil
        guard read.applied, !read.session.embeddedComplete else { return }
        dropEmbeddedLines(of: read.session)
        // Lines the user changed stay, and they are only part of the track.
        if !replacingLines, read.session === foreground, read.session.embeddedTrack != nil {
            media.notice = Self.partialReadNotice
        }
    }

    private func dropEmbeddedLines(of session: VideoSession) {
        guard session.isEmbeddedPristine, session.job == nil, !session.isWorking else { return }
        if session === foreground { undoManager?.removeAllActions() }
        session.dropEmbeddedLines()
    }

    // MARK: - Image tracks

    private func showPictures(track: Int, of video: URL) {
        stopPictures()
        guard let engine = catalog.engine else { return }
        media.pictureTrack = track
        let outDir = WorkingDirectory.ensureExists()
        media.pictureTask = Task { [weak self] in
            do {
                for try await event in engine.extractSubtitles(video: video, track: track, outDir: outDir) {
                    guard let self, !Task.isCancelled else { return }
                    if case .pictures(let batch) = event, batch.track == track {
                        let canvas = CGSize(width: batch.width, height: batch.height)
                        media.pictures += batch.pictures.map { PlacedPicture(picture: $0, canvas: canvas) }
                    }
                }
            } catch {
                guard let self, !Task.isCancelled else { return }
                let reason = error.localizedDescription
                stopPictures()
                media.notice = LocalizedMessage("picture-track-failed:\(reason)") {
                    L("Altyazı parçası gösterilemedi: %@", reason)
                }
            }
        }
    }

    func stopPictures() {
        media.pictureTask?.cancel()
        media.pictureTask = nil
        media.pictureTrack = nil
        media.pictures = []
    }
}
