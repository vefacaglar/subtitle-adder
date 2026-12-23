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

    private func makeModel(subtitles: String = subtitlesScript) throws -> SubtitleViewModel {
        let engine = try FakeEngine.make(tracks: Self.tracksScript, extractSubtitles: subtitles)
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

    @Test func onlyAnAudioTrackOtherThanTheDefaultIsTranscribed() async throws {
        let vm = try makeModel()
        let video = try makeVideo()
        await show(vm, video)
        #expect(vm.transcriptionAudioTrack(for: video) == nil)
        let second = vm.chooseAudio(stream: 2)
        #expect(second == AudioChoice(stream: 2, position: 1, count: 2, isDefault: false))
        #expect(vm.transcriptionAudioTrack(for: video) == 2)
        vm.chooseAudio(stream: 1)
        #expect(vm.transcriptionAudioTrack(for: video) == nil)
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
