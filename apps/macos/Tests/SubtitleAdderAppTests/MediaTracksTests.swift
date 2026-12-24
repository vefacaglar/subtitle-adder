import EngineKit
import Foundation
import LibraryKit
import Testing
@testable import SubtitleAdderApp

/// The video's own tracks: the menu, the automatic subtitle choice, lines read from the video not being the user's
/// work, the audio track of a transcription and the explorer's search below the current folder.
@MainActor
@Suite struct MediaTracksViewModelTests {
    /// Two audio tracks (stream 1 is the default) and one default text track (stream 3).
    private static let tracksScript = #"""
    echo '{"event": "tracks", "audio": [{"index": 1, "codec": "aac", "channels": 2, "default": true}, {"index": 2, "codec": "ac3", "channels": 6, "default": false}], "subtitles": [{"index": 3, "codec": "subrip", "kind": "text", "default": true, "forced": false}]}'
    """#

    private static let subtitlesScript = #"""
    echo '{"event": "subtitles", "track": 3, "complete": true, "sentences": [{"id": 1, "start": 0, "end": 1, "text": "From the video", "words": []}]}'
    """#

    private func makeVideo(sidecar: Bool = false) throws -> URL {
        let folder = FileManager.default.temporaryDirectory.appending(path: "tracks-test-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let video = folder.appending(path: "film.mkv")
        try Data().write(to: video)
        if sidecar {
            try "1\n00:00:00,000 --> 00:00:01,000\nFrom the file\n\n"
                .write(to: folder.appending(path: "film.srt"), atomically: true, encoding: .utf8)
        }
        return video
    }

    private func makeModel(subtitles: String = subtitlesScript, tracks: String = tracksScript) throws -> SubtitleViewModel {
        let engine = try FakeEngine.make(tracks: tracks, extractSubtitles: subtitles)
        let vm = SubtitleViewModel(
            catalog: ModelCatalog(engine: engine), defaults: UserDefaults(suiteName: "test-\(UUID().uuidString)")!,
            launchState: EngineLaunchState()
        )
        vm.offlineMode = false
        return vm
    }

    /// Opens the video and waits for the track list and the read it may start.
    private func show(_ vm: SubtitleViewModel, _ video: URL?) async {
        vm.openVideo(video)
        vm.showTracks(of: video)
        await vm.media.tracksTask?.value
        await vm.media.readTask?.value
    }

    @Test func aVideoWithoutLinesLoadsItsTextTrackAsSomethingThatIsNotTheUsersWork() async throws {
        let vm = try makeModel()
        await show(vm, try makeVideo())
        #expect(vm.sentences.map(\.text) == ["From the video"])
        #expect(vm.foreground.isEmbeddedPristine && !vm.hasUnsavedEdits)
        #expect(vm.foreground.isReconstructible && vm.canSaveSubtitle)

        vm.setText("Changed", for: vm.sentences[0].uid)
        #expect(!vm.foreground.isEmbeddedPristine && vm.hasUnsavedEdits && !vm.foreground.isReconstructible)
    }

    @Test func aSidecarFileWinsOverTheVideosTrack() async throws {
        let vm = try makeModel()
        await show(vm, try makeVideo(sidecar: true))
        #expect(vm.sentences.map(\.text) == ["From the file"])
        #expect(vm.foreground.embeddedTrack == nil)
    }

    @Test func offClearsUntouchedLinesAndIsRememberedForTheVideo() async throws {
        let vm = try makeModel()
        let video = try makeVideo()
        await show(vm, video)
        vm.turnSubtitlesOff()
        #expect(vm.sentences.isEmpty && vm.status == .idle)

        await show(vm, nil)
        await show(vm, video)
        #expect(vm.sentences.isEmpty)

        // Choosing the track again loads it.
        vm.chooseSubtitleTrack(3)
        await vm.media.readTask?.value
        #expect(vm.sentences.map(\.text) == ["From the video"])
    }

    @Test func offKeepsLinesTheUserChanged() async throws {
        let vm = try makeModel()
        await show(vm, try makeVideo())
        vm.setText("Mine", for: vm.sentences[0].uid)
        vm.turnSubtitlesOff()
        #expect(vm.sentences.map(\.text) == ["Mine"])
    }

    @Test func aFailedChoiceSaysSoAndLeavesNoLines() async throws {
        let failing = #"""
        echo '{"event": "error", "message": "boom"}'
        exit 1
        """#
        let vm = try makeModel(subtitles: failing)
        await show(vm, try makeVideo())
        // The automatic choice fails without a word.
        #expect(vm.sentences.isEmpty && vm.media.notice == nil)
        vm.chooseSubtitleTrack(3)
        await vm.media.readTask?.value
        #expect(vm.media.notice?.text.contains("boom") == true)
        #expect(vm.sentences.isEmpty)
    }

    @Test func theChosenOrTheHeardAudioTrackIsTranscribed() async throws {
        let vm = try makeModel()
        let video = try makeVideo()
        // Nothing known yet: the engine picks.
        #expect(vm.transcriptionAudioTrack(for: video) == nil)
        await show(vm, video)
        #expect(vm.transcriptionAudioTrack(for: video) == nil)
        // The player plays the first track (a playback copy does): that one, not the engine's "best".
        vm.playerPlaysAudio(position: 0, of: video)
        #expect(vm.transcriptionAudioTrack(for: video) == 1)
        let second = vm.chooseAudio(stream: 2)
        #expect(second == AudioChoice(stream: 2, position: 1, count: 2))
        #expect(vm.transcriptionAudioTrack(for: video) == 2)
        // A chosen track is passed even when it is the default one.
        vm.chooseAudio(stream: 1)
        #expect(vm.transcriptionAudioTrack(for: video) == 1)
    }

    @Test func aPlayerThatSeesOtherTracksIsNotPairedByPosition() async throws {
        let vm = try makeModel()
        let video = try makeVideo()
        await show(vm, video)
        vm.playerPlaysAudio(position: 1, count: 3, of: video)
        #expect(vm.transcriptionAudioTrack(for: video) == nil)
        vm.playerChoseAudio(position: 1, count: 3)
        #expect(vm.audioChoice(for: video) == nil)
        vm.playerPlaysAudio(position: 1, count: 2, of: video)
        #expect(vm.transcriptionAudioTrack(for: video) == 2)
    }

    @Test func pickingTheSpokenLanguageLeavesTrackLinesAndTheTargetAlone() async throws {
        let tracks = #"""
        echo '{"event": "tracks", "audio": [], "subtitles": [{"index": 3, "language": "en", "codec": "subrip", "kind": "text", "default": true, "forced": false}]}'
        """#
        let vm = try makeModel(tracks: tracks)
        vm.translationTarget = "de"
        await show(vm, try makeVideo())
        vm.language = "de"
        #expect(vm.translationSource == "en" && vm.translationTarget == "de")
    }

    /// Emits half a track and then waits for the file `go`.
    private func halfRead(go: URL) -> String {
        #"""
        echo '{"event": "subtitles", "track": 3, "complete": false, "sentences": [{"id": 1, "start": 0, "end": 1, "text": "Half", "words": []}]}'
        """# + "\nwhile [ ! -e '\(go.path)' ]; do sleep 0.02; done"
    }

    @Test func stoppingAHalfReadTrackWithEditedLinesSaysSoAndABatchRunDoesNotTranslateThem() async throws {
        let go = FileManager.default.temporaryDirectory.appending(path: "go-\(UUID().uuidString)")
        defer { try? Data().write(to: go) }
        let vm = try makeModel(subtitles: halfRead(go: go))
        let video = try makeVideo()
        vm.openVideo(video)
        vm.showTracks(of: video)
        await vm.media.tracksTask?.value
        for _ in 0..<600 where vm.sentences.isEmpty { try await Task.sleep(for: .milliseconds(25)) }
        vm.setText("Mine", for: vm.sentences[0].uid)

        vm.offlineMode = false
        vm.diarize = false
        vm.addToPlaylist([video], sourceLanguage: "tr")
        vm.startPlaylist()
        await vm.playlistTask?.value
        #expect(vm.sentences.map(\.text) == ["Mine"] && !vm.hasTranslations)
        #expect(vm.playlist.first?.state == .failed)
        #expect(vm.media.notice == SubtitleViewModel.partialReadNotice)
    }

    @Test func aTranslatedAndSavedTranscriptIsStillAskedAbout() async throws {
        let vm = try makeModel()
        try await showWithUnsavedLines(vm)
        let line = vm.sentences[0]
        vm.translations = [line.uid: TranslationEntry(text: "Saved", sourceText: line.text, language: "en")]
        vm.savedSubtitleName = "film.srt"
        vm.chooseSubtitleTrack(3)
        await vm.media.readTask?.value
        #expect(vm.pendingOpen != nil && vm.sentences.map(\.text) == ["Recognized"])
    }

    @Test func aSingleAudioTrackIsLeftToTheEngine() {
        let vm = SubtitleViewModel(
            catalog: ModelCatalog(engine: nil), defaults: UserDefaults(suiteName: "test-\(UUID().uuidString)")!,
            launchState: EngineLaunchState()
        )
        let video = URL(filePath: "/one.mkv")
        vm.media.knownAudio[SubtitleViewModel.sessionKey(video)] = [.init(index: 1)]
        vm.playerPlaysAudio(position: 0, of: video)
        #expect(vm.transcriptionAudioTrack(for: video) == nil)
    }

    @Test func aTrackNeverChangesTheTranslationTargetOrTheDisplayChoice() async throws {
        let tracks = #"""
        echo '{"event": "tracks", "audio": [], "subtitles": [{"index": 3, "language": "en", "codec": "subrip", "kind": "text", "default": true, "forced": false}]}'
        """#
        let vm = try makeModel(tracks: tracks)
        vm.translationTarget = "en"
        vm.displayMode = .both
        await show(vm, try makeVideo())
        #expect(vm.sentences.count == 1)
        #expect(vm.translationTarget == "en" && vm.displayMode == .both)
        // The container's language is what translation goes by, whatever the spoken language in the toolbar says.
        #expect(vm.linesSourceLanguage == "en" && vm.translationSource == "en")
    }

    /// Lines the list already has, as a finished transcription that was never saved.
    private func showWithUnsavedLines(_ vm: SubtitleViewModel) async throws {
        let video = try makeVideo()
        vm.openVideo(video)
        vm.sentences = [Sentence(id: 1, start: 0, end: 1, text: "Recognized")]
        vm.status = .finished
        await show(vm, video)
        #expect(vm.sentences.map(\.text) == ["Recognized"] && !vm.hasUnsavedEdits)
    }

    @Test func aReadOverAnUnsavedTranscriptionAsksFirst() async throws {
        let vm = try makeModel()
        try await showWithUnsavedLines(vm)
        vm.chooseSubtitleTrack(3)
        await vm.media.readTask?.value
        #expect(vm.pendingOpen != nil && vm.sentences.map(\.text) == ["Recognized"])
        vm.confirmPendingOpen()
        #expect(vm.sentences.map(\.text) == ["From the video"])
    }

    @Test func textTypedWhileATrackIsReadOverLinesKeepsThem() async throws {
        let vm = try makeModel()
        try await showWithUnsavedLines(vm)
        vm.chooseSubtitleTrack(3)
        // The read has not run yet: it starts once this test waits for it.
        vm.updateDraft("Typed", for: vm.sentences[0].uid)
        await vm.media.readTask?.value
        #expect(vm.sentences.map(\.text) == ["Typed"])
        #expect(vm.pendingOpen == nil && vm.media.notice != nil)
    }

    @Test func aReadNeverAnswersAQuestionThatIsAlreadyOpen() async throws {
        let vm = try makeModel()
        try await showWithUnsavedLines(vm)
        vm.chooseSubtitleTrack(3)
        vm.pendingOpen = PendingOpen(stopsJob: false, losesEdits: true, perform: {})
        await vm.media.readTask?.value
        #expect(vm.pendingOpen != nil && vm.media.notice != nil)
        #expect(vm.sentences.map(\.text) == ["Recognized"])
    }

    @Test func aHalfReadTrackThatWasEditedSaysSoWhenItIsShownAgain() async throws {
        let half = #"""
        echo '{"event": "subtitles", "track": 3, "complete": false, "sentences": [{"id": 1, "start": 0, "end": 1, "text": "Half", "words": []}]}'
        echo '{"event": "error", "message": "boom"}'
        exit 1
        """#
        let vm = try makeModel(subtitles: half)
        let video = try makeVideo()
        await show(vm, video)
        #expect(vm.sentences.map(\.text) == ["Half"] && !vm.foreground.embeddedComplete)
        vm.setText("Mine", for: vm.sentences[0].uid)
        await show(vm, nil)
        #expect(vm.media.notice == nil)
        await show(vm, video)
        #expect(vm.sentences.map(\.text) == ["Mine"] && vm.media.notice != nil)
    }

    @Test func aHalfReadTrackIsNeverSavedByItself() async throws {
        let half = #"""
        echo '{"event": "subtitles", "track": 3, "complete": false, "sentences": [{"id": 1, "start": 0, "end": 1, "text": "Half", "words": []}]}'
        echo '{"event": "error", "message": "boom"}'
        exit 1
        """#
        let vm = try makeModel(subtitles: half)
        let video = try makeVideo()
        await show(vm, video)
        vm.setText("Mine", for: vm.sentences[0].uid)
        let line = vm.sentences[0]
        vm.translations = [line.uid: TranslationEntry(text: "Translated", sourceText: line.text, language: "en")]
        vm.media.notice = nil

        vm.autoSaveSubtitle = true
        await vm.autoSaveTranslationIfEnabled()
        let file = video.deletingPathExtension().appendingPathExtension("srt")
        #expect(!FileManager.default.fileExists(atPath: file.path))
        #expect(vm.media.notice == SubtitleViewModel.partialReadNotice)
    }

    @Test func aTranslationThatArrivesLeavesTheChosenTargetAlone() async throws {
        let vm = try makeModel()
        await show(vm, try makeVideo())
        vm.translationTarget = "es"
        let line = vm.sentences[0]
        let result = Sentence(id: line.id, start: line.start, end: line.end, text: "Aus dem Video")
        vm.storeTranslations([(result: result, original: line)], language: "de", merge: true)
        #expect(vm.translations[line.uid]?.language == "de" && vm.translationTarget == "es")
    }

    @Test func aPictureTrackIsReadOnceAndAShownVideoIsNotListedAgain() async throws {
        let log = FileManager.default.temporaryDirectory.appending(path: "pictures-\(UUID().uuidString).log")
        defer { try? FileManager.default.removeItem(at: log) }
        let tracks = "echo tracks >> '\(log.path)'\n" + #"""
        echo '{"event": "tracks", "audio": [], "subtitles": [{"index": 4, "codec": "hdmv_pgs_subtitle", "kind": "picture", "default": true, "forced": false}]}'
        """#
        let pictures = "echo pictures >> '\(log.path)'\n" + #"""
        echo '{"event": "pictures", "track": 4, "complete": true, "width": 1920, "height": 1080, "pictures": [{"start": 1, "end": 2, "x": 10, "y": 20, "width": 30, "height": 40, "file": "/tmp/p.png"}]}'
        """#
        let vm = try makeModel(subtitles: pictures, tracks: tracks)
        let video = try makeVideo()
        await show(vm, video)
        await vm.media.pictureTask?.value
        #expect(vm.media.pictureTrack == 4 && vm.sentences.isEmpty)
        #expect(vm.media.pictures.map(\.canvas) == [CGSize(width: 1920, height: 1080)])

        vm.chooseSubtitleTrack(4)
        vm.showTracks(of: video)
        await vm.media.tracksTask?.value
        await vm.media.pictureTask?.value
        #expect(try String(contentsOf: log, encoding: .utf8).split(separator: "\n") == ["tracks", "pictures"])
        #expect(vm.media.pictures.count == 1)

        vm.turnSubtitlesOff()
        #expect(vm.media.pictureTrack == nil && vm.media.pictures.isEmpty)
    }

    /// A batch run over a video whose own track is in the list.
    private func runBatch(editing draft: String?) async throws -> (lines: [String], transcribed: Bool) {
        let log = FileManager.default.temporaryDirectory.appending(path: "batch-\(UUID().uuidString).log")
        defer { try? FileManager.default.removeItem(at: log) }
        let engine = try FakeEngine.make(
            transcribe: "echo run >> '\(log.path)'\n" + #"""
            echo '{"event": "result", "language": "tr", "duration": 1, "audio": "/nonexistent.wav", "outputs": [], "sentences": [{"id": 1, "start": 0, "end": 1, "text": "Recognized", "words": []}]}'
            """#,
            translate: #"""
            echo '{"event": "translation", "language": "en", "sentences": [{"id": 1, "start": 0, "end": 1, "text": "Line", "words": []}]}'
            """#,
            tracks: Self.tracksScript, extractSubtitles: Self.subtitlesScript
        )
        let vm = SubtitleViewModel(
            catalog: ModelCatalog(engine: engine), defaults: UserDefaults(suiteName: "test-\(UUID().uuidString)")!,
            launchState: EngineLaunchState()
        )
        vm.offlineMode = false
        vm.diarize = false
        vm.translationTarget = "en"
        let video = try makeVideo()
        await show(vm, video)
        #expect(vm.foreground.isEmbeddedPristine)
        if let draft { vm.updateDraft(draft, for: vm.sentences[0].uid) }
        vm.addToPlaylist([video], sourceLanguage: "tr")
        vm.startPlaylist()
        await vm.playlistTask?.value
        return (vm.sentences.map(\.text), FileManager.default.fileExists(atPath: log.path))
    }

    @Test func aBatchRunTranscribesAVideoWhoseLinesAreOnlyItsTrack() async throws {
        let run = try await runBatch(editing: nil)
        #expect(run.lines == ["Recognized"] && run.transcribed)
    }

    @Test func aBatchRunKeepsWhatIsBeingTypedIntoTheVideoOnScreen() async throws {
        let run = try await runBatch(editing: "Mine")
        #expect(run.lines == ["Mine"] && !run.transcribed)
    }

    @Test func theAutomaticTrackPrefersTheInterfaceLanguageThenTheDefaultThenPictures() {
        typealias Track = MediaTracks.Subtitle
        let forced = Track(index: 1, language: "eng", forced: true)
        let full = Track(index: 2, language: "en")
        let other = Track(index: 3, language: "de", isDefault: true)
        let picture = Track(index: 4, language: "en", kind: "picture")
        func pick(_ tracks: [Track], _ language: String) -> Int? {
            SubtitleViewModel.automaticTrack(tracks, uiLanguage: language)?.index
        }
        #expect(pick([picture, forced, full, other], "en") == 2)
        #expect(pick([picture, forced, full, other], "tr") == 3)
        #expect(pick([picture, full], "en") == 2)
        #expect(pick([picture, full], "tr") == nil)
        #expect(pick([picture], "en") == 4)
    }

    @Test func theMenuListsTracksAndMarksWhatIsInUse() {
        let tracks = MediaTracks(
            audio: [.init(index: 1, title: "Main", codec: "aac"), .init(index: 2, title: "Commentary", codec: "ac3")],
            subtitles: [
                .init(index: 3, title: "SDH", codec: "subrip"),
                .init(index: 4, codec: "hdmv_pgs_subtitle", kind: "picture"),
            ]
        )
        let menu = TrackMenu.build(
            tracks, activeAudio: 1, reading: nil, loaded: 3, loadedPristine: false, shownPictures: nil
        )
        #expect(menu.audio.map(\.isActive) == [false, true])
        #expect(menu.audio[1].label == "Commentary (AC-3)")
        #expect(menu.subtitles.map(\.choice) == [.subtitlesOff, .subtitle(3), .subtitle(4)])
        #expect(menu.subtitles.map(\.isActive) == [false, true, false])
        // Lines the user changed can't be turned off.
        #expect(!menu.subtitles[0].isEnabled)

        let single = TrackMenu.build(
            MediaTracks(audio: [.init(index: 0)]), activeAudio: 0, reading: nil, loaded: nil, loadedPristine: false,
            shownPictures: nil
        )
        #expect(single.isEmpty)
    }

    @Test func theExplorerSearchLooksBelowTheFolderWithoutIndexingIt() async throws {
        let base = FileManager.default.temporaryDirectory.appending(path: "deep-search-\(UUID().uuidString)")
        let deep = base.appending(path: "root/a/b/c/d")
        try FileManager.default.createDirectory(at: deep, withIntermediateDirectories: true)
        try Data([0]).write(to: deep.appending(path: "needle.mp4"))
        defer { try? FileManager.default.removeItem(at: base) }
        var services = ExplorerServices.system
        services.quickLocations = { [] }
        services.searchDelay = .milliseconds(10)
        services.watchesVolumes = false
        let index = MediaLibraryIndex(fileURL: base.appending(path: "index.json"))
        let model = FileExplorerModel(
            index: index, defaults: UserDefaults(suiteName: "test-\(UUID().uuidString)")!, services: services
        )
        await model.navigate(to: base.appending(path: "root"), crawl: false)

        model.searchQuery = "needle"
        await model.waitForSearch()
        #expect(model.files.map(\.fileName) == ["needle.mp4"])
        #expect(!model.isSearchingSubfolders)
        #expect(await index.cachedSnapshot(deep) == nil)

        model.searchQuery = ""
        #expect(model.files.isEmpty)
    }
}
