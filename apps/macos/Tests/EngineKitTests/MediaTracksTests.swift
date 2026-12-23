import Foundation
import Testing
@testable import EngineKit

@Suite struct MediaTracksTests {
    @Test func decodesTheTrackList() throws {
        let line = #"{"event": "tracks", "audio": [{"index": 1, "language": "en", "title": "Director", "codec": "aac", "channels": 6, "default": true}], "subtitles": [{"index": 3, "language": null, "title": null, "codec": "subrip", "kind": "text", "default": false, "forced": true}]}"#
        guard case .tracks(let tracks) = try EngineEvent.decode(line) else { Issue.record("expected tracks"); return }
        #expect(tracks.audio == [.init(index: 1, language: "en", title: "Director", codec: "aac", channels: 6, isDefault: true)])
        #expect(tracks.subtitles == [.init(index: 3, codec: "subrip", kind: "text", forced: true)])
        #expect(tracks.subtitles[0].isText && !tracks.subtitles[0].isPicture)
    }

    @Test func decodesSubtitleSnapshotsPicturesAndTheirStage() throws {
        let snapshot = #"{"event": "subtitles", "track": 3, "complete": false, "sentences": [{"id": 1, "start": 0, "end": 1, "text": "Hi", "speaker": null, "words": []}]}"#
        guard case .subtitles(let track, let complete, let sentences) = try EngineEvent.decode(snapshot) else {
            Issue.record("expected subtitles")
            return
        }
        #expect(track == 3 && !complete && sentences.map(\.text) == ["Hi"])

        let pictures = #"{"event": "pictures", "track": 4, "complete": true, "width": 1920, "height": 1080, "pictures": [{"start": 12.5, "end": 15.1, "x": 600, "y": 900, "width": 720, "height": 110, "file": "/tmp/1.png"}]}"#
        guard case .pictures(let batch) = try EngineEvent.decode(pictures) else { Issue.record("expected pictures"); return }
        #expect(batch.track == 4 && batch.complete && batch.width == 1920 && batch.height == 1080)
        #expect(batch.pictures == [
            SubtitlePicture(start: 12.5, end: 15.1, x: 600, y: 900, width: 720, height: 110, file: "/tmp/1.png")
        ])

        #expect(try EngineEvent.decode(#"{"event": "stage", "stage": "extracting_subtitles", "fraction": 0.5}"#)
            == .stage(.extractingSubtitles, fraction: 0.5))
    }

    @Test func theAudioTrackIsPassedOnlyWhenGiven() {
        let video = URL(filePath: "/v.mkv"), out = URL(filePath: "/out")
        let plain = EngineClient.transcribeArguments(video: video, outDir: out, options: .init())
        #expect(!plain.contains("--audio-track"))
        let chosen = EngineClient.transcribeArguments(video: video, outDir: out, options: .init(audioTrack: 2))
        #expect(Array(chosen.suffix(2)) == ["--audio-track", "2"])
        #expect(!EngineClient.extractAudioArguments(video: video, outDir: out).contains("--audio-track"))
        #expect(Array(EngineClient.extractAudioArguments(video: video, outDir: out, audioTrack: 3).suffix(2))
            == ["--audio-track", "3"])
        let subtitles = EngineClient.extractSubtitlesArguments(video: video, track: 4, outDir: out)
        #expect(subtitles.first == "extract-subtitles" && subtitles.contains("--track") && subtitles.contains("4"))
    }

    @Test func onlyLongRunsGoBelowNormalPriority() {
        for command in ["transcribe", "translate", "extract-audio"] {
            #expect(EngineClient.runsBelowNormalPriority([command]))
        }
        for command in ["preview", "render", "tracks", "models"] {
            #expect(!EngineClient.runsBelowNormalPriority([command]))
        }
    }

    @Test func aTranscriptionProcessIsNicerThanTheApp() async throws {
        let script = FileManager.default.temporaryDirectory.appending(path: "nice-engine-\(UUID().uuidString).sh")
        // The priority is set right after the spawn; the script looks a moment later.
        try #"""
        #!/bin/sh
        sleep 1
        nice=$(ps -o nice= -p $$ | tr -d ' ')
        echo "{\"event\": \"result\", \"language\": \"en\", \"duration\": 1, \"audio\": \"$nice\", \"outputs\": [], \"sentences\": []}"
        """#.write(to: script, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: script.path)
        defer { try? FileManager.default.removeItem(at: script) }
        let client = EngineClient(command: EngineCommand(executable: script), language: .en)
        var reported: String?
        for try await event in client.transcribe(video: URL(filePath: "/v.mp4"), outDir: URL(filePath: "/tmp")) {
            if case .result(let result) = event { reported = result.audio }
        }
        let expected = min(getpriority(PRIO_PROCESS, 0) + EngineClient.niceIncrement, 20)
        #expect(reported == String(expected))
    }
}
