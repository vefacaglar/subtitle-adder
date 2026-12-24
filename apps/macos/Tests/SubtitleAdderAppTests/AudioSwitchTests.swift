import EngineKit
import Foundation
import Synchronization
import Testing
@testable import SubtitleAdderApp

/// Switching the audio track of a playback copy: which track the copy is made with, what is reported as heard and what
/// a failed switch falls back to.
@MainActor
@Suite struct AudioSwitchTests {
    private struct Refused: LocalizedError {
        var errorDescription: String? { "refused" }
    }

    /// The `--audio-track` of every copy asked for.
    private final class Asked: Sendable {
        private let tracks = Mutex<[Int?]>([])
        func add(_ track: Int?) { tracks.withLock { $0.append(track) } }
        var all: [Int?] { tracks.withLock { $0 } }
    }

    /// What the player told.
    private final class Told {
        var heard: [Int] = []
        var reasons: [String] = []
        var kept: [AudioChoice?] = []
    }

    private func waitUntil(_ condition: () -> Bool) async throws {
        let deadline = Date().addingTimeInterval(15)
        while !condition(), Date() < deadline { try await Task.sleep(for: .milliseconds(10)) }
    }

    @Test func theCopyFollowsTheChoiceAndAFailedSwitchKeepsWhatIsHeard() async throws {
        let asked = Asked()
        let player = PlayerModel(preparePreview: { _, track in
            asked.add(track)
            // Stream 9 can't be made.
            if track == 9 { throw Refused() }
            return try PlaybackPreview()
        })
        let told = Told()
        player.onPlayingAudio = { _, position, _ in told.heard.append(position) }
        player.onAudioTrackFailed = { reason, choice in
            told.reasons.append(reason)
            told.kept.append(choice)
        }

        // A WMV goes to the playback copy at once.
        player.load(URL(filePath: "/film.wmv"))
        try await waitUntil { !player.isPreparingPreview }
        #expect(player.playsPreview && asked.all == [nil] && told.heard == [0])

        let second = AudioChoice(stream: 2, position: 1, count: 3)
        player.selectAudio(second)
        try await waitUntil { !player.isSwitchingAudio }
        #expect(asked.all == [nil, 2] && told.heard == [0, 1])

        // Another choice that is overtaken before it plays, then one that fails: back to what is heard.
        player.selectAudio(AudioChoice(stream: 3, position: 2, count: 3))
        player.selectAudio(AudioChoice(stream: 9, position: 0, count: 3))
        try await waitUntil { !player.isSwitchingAudio }
        #expect(told.reasons == ["refused"] && told.kept == [second])
        #expect(told.heard == [0, 1])
    }

    /// A WMV on screen through its playback copy.
    private func copyPlayer() async throws -> PlayerModel {
        let player = PlayerModel(preparePreview: { _, _ in try PlaybackPreview() })
        player.load(URL(filePath: "/film.wmv"))
        try await waitUntil { !player.isPreparingPreview }
        return player
    }

    @Test func aSwitchedCopyForgetsTheOldItemsFailure() async throws {
        let player = try await copyPlayer()
        player.selectAudio(AudioChoice(stream: 2, position: 1, count: 2))
        player.reportFailure(Refused())
        try await waitUntil { !player.isSwitchingAudio }
        // The new copy (an empty file here) may fail on its own, but not with the old reason.
        #expect(player.failure != .system("refused"))
        #expect(!player.isPreparingPreview)
    }

    @Test func aPickInTheSystemMenuDropsTheSwitchUnderWay() async throws {
        let player = try await copyPlayer()
        let told = Told()
        player.onPlayingAudio = { _, position, _ in told.heard.append(position) }
        player.selectAudio(AudioChoice(stream: 2, position: 1, count: 3))
        #expect(player.isSwitchingAudio)
        player.nativeAudioPicked(position: 2, count: 3)
        #expect(!player.isSwitchingAudio)
        try await Task.sleep(for: .milliseconds(100))
        #expect(told.heard == [2])
    }
}
