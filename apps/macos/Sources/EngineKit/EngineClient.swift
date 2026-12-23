import Foundation

/// Command that launches the engine. `uv run` in development, the binary inside the bundle in the packaged app.
public struct EngineCommand: Sendable {
    public var executable: URL
    public var arguments: [String]

    public init(executable: URL, arguments: [String] = []) {
        self.executable = executable
        self.arguments = arguments
    }

    /// Location of the bundled engine: `Contents/Resources/subtitle-engine/subtitle-engine` (PyInstaller onedir),
    /// otherwise `Contents/MacOS/subtitle-engine`. `nil` if not found.
    public static func bundledEngine(in bundle: Bundle = .main) -> URL? {
        if let resources = bundle.resourceURL {
            let onedir = resources.appending(path: "subtitle-engine").appending(path: "subtitle-engine")
            if FileManager.default.isExecutableFile(atPath: onedir.path) { return onedir }
        }
        return bundle.url(forAuxiliaryExecutable: "subtitle-engine")
    }

    /// In order: the `SUBTITLE_ENGINE` environment variable (engine binary), the `subtitle-engine`
    /// in the bundle, and in development the `engine/` project in the repo (`uv run`).
    public static func locate(environment: [String: String] = ProcessInfo.processInfo.environment) -> EngineCommand? {
        // An empty or blank variable counts as unset (a stray `SUBTITLE_ENGINE=` must not shadow the bundled engine).
        if let path = environment["SUBTITLE_ENGINE"]?.trimmingCharacters(in: .whitespacesAndNewlines), !path.isEmpty {
            return EngineCommand(executable: URL(filePath: path))
        }
        if let bundled = bundledEngine() {
            return EngineCommand(executable: bundled)
        }
        let repoEngine = URL(filePath: #filePath)
            .deletingLastPathComponent()  // EngineKit
            .deletingLastPathComponent()  // Sources
            .deletingLastPathComponent()  // apps/macos
            .deletingLastPathComponent()  // apps
            .deletingLastPathComponent()  // repo
            .appending(path: "engine")
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        // Apps launched from Finder get a minimal PATH, so the usual install locations come first; PATH covers the rest (CI, mise, …).
        let pathDirs = (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":").map { "\($0)/uv" }
        let uvCandidates = ["\(home)/.local/bin/uv", "/opt/homebrew/bin/uv", "/usr/local/bin/uv", "\(home)/.cargo/bin/uv"] + pathDirs
        guard FileManager.default.fileExists(atPath: repoEngine.appending(path: "pyproject.toml").path),
              let uv = uvCandidates.first(where: FileManager.default.isExecutableFile(atPath:))
        else { return nil }
        return EngineCommand(
            executable: URL(filePath: uv),
            arguments: ["run", "--quiet", "--project", repoEngine.path, "subtitle-engine"]
        )
    }
}

public enum EngineError: LocalizedError, Equatable {
    case notFound
    case failed(String)

    public var errorDescription: String? {
        switch self {
        case .notFound: engineString("Altyazı motoru bulunamadı (uv kurulu mu, ya da SUBTITLE_ENGINE ayarlı mı?).")
        case .failed(let message): message
        }
    }
}

public struct EngineClient: Sendable {
    public var command: EngineCommand
    /// Language passed to the engine as `SUBTITLE_ENGINE_LANG` (its error messages follow it).
    /// `nil` follows the app's current UI language (`LanguageState.shared`) at each launch.
    public var language: UILanguage?
    /// Offline mode and external LLM passed through the environment.
    /// `nil` follows the app's current settings (`EngineLaunchState.shared`) at each launch.
    public var launchSettings: EngineLaunchSettings?

    public init(command: EngineCommand) {
        self.command = command
    }

    public init(command: EngineCommand, language: UILanguage?) {
        self.command = command
        self.language = language
    }

    /// Environment for the engine process: the parent's plus `SUBTITLE_ENGINE_LANG`, `SUBTITLE_ENGINE_OFFLINE`
    /// and, for `translate` (`forTranslation`) with an external LLM, `SUBTITLE_ENGINE_EXTERNAL_LLM_URL` / `_MODEL` /
    /// `_API_KEY`. Those three are removed in every other case, an inherited value included.
    func processEnvironment(
        language: UILanguage,
        settings: EngineLaunchSettings = EngineLaunchState.shared.settings,
        base: [String: String] = ProcessInfo.processInfo.environment,
        forTranslation: Bool = false
    ) -> [String: String] {
        var env = base
        env["SUBTITLE_ENGINE_LANG"] = language.rawValue
        settings.apply(to: &env, forTranslation: forTranslation)
        return env
    }

    /// The explicit launch settings, or the app's current ones (`current`) when none were set.
    func resolvedLaunchSettings(current: EngineLaunchSettings = EngineLaunchState.shared.settings) -> EngineLaunchSettings {
        launchSettings ?? current
    }

    /// The explicit language, or the app's current UI language (`current`) when none was set.
    func resolvedLanguage(current: UILanguage = LanguageState.shared.language) -> UILanguage {
        language ?? current
    }

    /// Writes a line to the diagnostic log, scrubbing the API key this client launches the engine with. Only for
    /// diagnostics: never pass subtitle text or prompts.
    public func logDiagnostic(_ category: String, _ message: String) {
        DiagnosticLog.shared.write(category, message, redacting: [resolvedLaunchSettings().externalLLM?.apiKey ?? ""])
    }

    public struct TranscribeOptions: Sendable {
        public var language: String?
        public var model: String
        public var formats: [SubtitleFormat]
        /// Separate speakers (`--diarize`).
        public var diarize: Bool
        /// Known speaker count (`--speakers`); `nil` means automatic. Only used with `diarize`.
        public var speakers: Int?
        /// Container stream index of the audio track to transcribe (`--audio-track`); `nil` leaves it to the engine.
        public var audioTrack: Int?

        public init(
            language: String? = nil, model: String = "small", formats: [SubtitleFormat] = [.srt],
            diarize: Bool = false, speakers: Int? = nil, audioTrack: Int? = nil
        ) {
            self.audioTrack = audioTrack
            self.diarize = diarize
            self.speakers = speakers
            self.language = language
            self.model = model
            self.formats = formats
        }
    }

    /// Processes the video; emits stage events and finally `.result` or an error. If the stream is cancelled, the engine is stopped.
    public func transcribe(video: URL, outDir: URL, options: TranscribeOptions = .init()) -> AsyncThrowingStream<EngineEvent, Error> {
        let args = Self.transcribeArguments(video: video, outDir: outDir, options: options)
        return stream(args, stdin: nil)
    }

    /// Arguments `transcribe` would pass; exposed for tests.
    static func transcribeArguments(video: URL, outDir: URL, options: TranscribeOptions) -> [String] {
        var args = ["transcribe", video.path, "--out-dir", outDir.path, "--model", options.model, "--json", "--format"]
        args += options.formats.map(\.rawValue)
        if let language = options.language { args += ["--language", language] }
        if options.diarize {
            args.append("--diarize")
            if let speakers = options.speakers { args += ["--speakers", String(speakers)] }
        }
        if let audioTrack = options.audioTrack { args += ["--audio-track", String(audioTrack)] }
        return args
    }

    /// Extracts the 16 kHz mono WAV of a video without transcribing it (`extract-audio --json`): `.stage` events
    /// for `extracting_audio`, then a `.result` whose `audio` is the WAV path (`sentences` and `outputs` are empty,
    /// `language` is `"?"`). If the stream is cancelled, the engine is stopped.
    public func extractAudio(video: URL, outDir: URL, audioTrack: Int? = nil) -> AsyncThrowingStream<EngineEvent, Error> {
        stream(Self.extractAudioArguments(video: video, outDir: outDir, audioTrack: audioTrack), stdin: nil)
    }

    /// Arguments `extractAudio` would pass; exposed for tests.
    static func extractAudioArguments(video: URL, outDir: URL, audioTrack: Int? = nil) -> [String] {
        var args = ["extract-audio", video.path, "--out-dir", outDir.path, "--json"]
        if let audioTrack { args += ["--audio-track", String(audioTrack)] }
        return args
    }

    /// The audio and subtitle streams of `media` (`tracks --json`), read without decoding them.
    public func tracks(of media: URL) async throws -> MediaTracks {
        var found: MediaTracks?
        for try await event in stream(["tracks", media.path, "--json"], stdin: nil) {
            if case .tracks(let tracks) = event { found = tracks }
        }
        try Task.checkCancellation()
        guard let found else {
            throw EngineError.failed(engineString("Motor parça listesi yazmadı.", language: language))
        }
        return found
    }

    /// Reads one subtitle stream of `video` (`extract-subtitles`): `.stage` events, then `.subtitles` snapshots for a
    /// text track or `.pictures` batches for an image track (whose PNG files land below `outDir`). If the stream is
    /// cancelled, the engine is stopped.
    public func extractSubtitles(video: URL, track: Int, outDir: URL) -> AsyncThrowingStream<EngineEvent, Error> {
        stream(Self.extractSubtitlesArguments(video: video, track: track, outDir: outDir), stdin: nil)
    }

    /// Arguments `extractSubtitles` would pass; exposed for tests.
    static func extractSubtitlesArguments(video: URL, track: Int, outDir: URL) -> [String] {
        ["extract-subtitles", video.path, "--track", String(track), "--out-dir", outDir.path, "--json"]
    }

    /// Builds a temporary playback copy locally. Cancellation stops the encoder before returning to the caller.
    public func makePreview(of source: URL, at output: URL, audioTrack: Int? = nil) async throws {
        try Task.checkCancellation()
        // Open the selected file in the app, which holds its access grant. The engine reads the inherited,
        // seekable descriptor and doesn't need separate permission to open files on the volume.
        let hasAccess = source.startAccessingSecurityScopedResource()
        defer { if hasAccess { source.stopAccessingSecurityScopedResource() } }
        let inputFile = try FileHandle(forReadingFrom: source)
        defer { try? inputFile.close() }
        var args = ["preview", "-", "--output", output.path, "--json"]
        if let audioTrack { args += ["--audio-track", String(audioTrack)] }
        let run = try start(args, stdin: nil, inputFile: inputFile)
        defer { run.cleanup() }
        try await withTaskCancellationHandler {
            var message: String?
            for await line in run.lines() where !line.isEmpty {
                if case .error(let error) = try? EngineEvent.decode(line) { message = error }
            }
            let status = await run.exitStatus()
            try Task.checkCancellation()
            if let message { throw EngineError.failed(message) }
            guard status == 0 else { throw run.failure(status) }
        } onCancel: {
            run.terminate()
        }
    }

    /// Translates the sentences to the target language with a local translation model (or the external LLM when the
    /// launch settings configure one); emits stage events and `.translation` once per batch (a growing prefix of the
    /// sentences, the last one complete). If the source language is `nil`, the model detects it itself (NLLB does not accept that).
    public func translate(
        _ sentences: [Sentence],
        to language: String,
        from source: String? = nil,
        model: String = "madlad-3b"
    ) -> AsyncThrowingStream<EngineEvent, Error> {
        var args = ["translate", "--to", language, "--model", model, "--json"]
        if let source { args += ["--from", source] }
        let input: Data
        do {
            input = try JSONEncoder().encode(sentences)
        } catch {
            return AsyncThrowingStream { $0.finish(throwing: error) }
        }
        return stream(args, stdin: input, forTranslation: true)
    }

    /// Shared process stream: decodes the JSON events on stdout and throws the error at the end of the stream.
    private func stream(
        _ arguments: [String], stdin input: Data?, forTranslation: Bool = false
    ) -> AsyncThrowingStream<EngineEvent, Error> {
        AsyncThrowingStream { continuation in
            let run: RunningEngine
            do {
                run = try start(arguments, stdin: input, forTranslation: forTranslation)
            } catch {
                continuation.finish(throwing: error)
                return
            }
            let task = Task {
                // On every exit path (error, invalid line, cancel) the process is terminated and the log is deleted.
                defer { run.cleanup() }
                do {
                    var engineError: String?
                    for await line in run.lines() where !line.isEmpty {
                        // Events from a newer engine that this client doesn't know are skipped.
                        guard let event = try EngineEvent.decode(line) else { continue }
                        if case .error(let message) = event {
                            engineError = message
                        } else {
                            continuation.yield(event)
                        }
                    }
                    let status = await run.exitStatus()
                    if let engineError {
                        continuation.finish(throwing: EngineError.failed(engineError))
                    } else if status != 0 {
                        continuation.finish(throwing: run.failure(status))
                    } else {
                        continuation.finish()
                    }
                } catch {
                    continuation.finish(throwing: error)
                }
            }
            // Reading stdout is not cancellation-aware; if the consumer drops it, kill the process directly.
            continuation.onTermination = { _ in
                run.terminate()
                task.cancel()
            }
        }
    }

    /// Sends the sentences (possibly edited in the app) to the engine and gets text in the requested format.
    public func render(_ sentences: [Sentence], as format: SubtitleFormat) async throws -> String {
        let input = try JSONEncoder().encode(sentences)
        let run = try start(["render", "--format", format.rawValue], stdin: input)
        defer { run.cleanup() }
        return try await withTaskCancellationHandler {
            let output = await run.output()
            let status = await run.exitStatus()
            try Task.checkCancellation()
            guard status == 0 else { throw run.failure(status) }
            return String(decoding: output, as: UTF8.self)
        } onCancel: {
            run.terminate()
        }
    }

    /// Gets the model catalog and local download status (`models --json`, a single `models` event line).
    public func models() async throws -> [EngineModel] {
        let run = try start(["models", "--json"], stdin: nil)
        defer { run.cleanup() }
        return try await withTaskCancellationHandler {
            var line: String?
            for await text in run.lines() where !text.isEmpty {
                line = text
            }
            let status = await run.exitStatus()
            try Task.checkCancellation()
            let payload = line.flatMap { try? JSONDecoder().decode(ModelsPayload.self, from: Data($0.utf8)) }
            if payload?.event == "error", let message = payload?.message {
                throw EngineError.failed(message)
            }
            guard status == 0 else { throw run.failure(status) }
            guard let payload, payload.event == "models", let models = payload.models else {
                throw EngineError.failed(engineString("Motor model listesi yazmadı.", language: language))
            }
            return models
        } onCancel: {
            run.terminate()
        }
    }

    /// Deletes a downloaded model from the cache and returns the freed MB (`delete-model <id> --json`).
    public func deleteModel(_ id: String) async throws -> Int {
        let run = try start(["delete-model", id, "--json"], stdin: nil)
        defer { run.cleanup() }
        return try await withTaskCancellationHandler {
            var line: String?
            for await text in run.lines() where !text.isEmpty {
                line = text
            }
            let status = await run.exitStatus()
            try Task.checkCancellation()
            let payload = line.flatMap { try? JSONDecoder().decode(DeletePayload.self, from: Data($0.utf8)) }
            if payload?.event == "error", let message = payload?.message {
                throw EngineError.failed(message)
            }
            guard status == 0 else { throw run.failure(status) }
            guard let payload, payload.event == "deleted", payload.id == id, let freed = payload.freedMB else {
                throw EngineError.failed(engineString("Motor silme sonucunu yazmadı.", language: language))
            }
            return freed
        } onCancel: {
            run.terminate()
        }
    }

    /// Long compute runs go below the app's priority so that playback and the interface stay smooth.
    static func runsBelowNormalPriority(_ args: [String]) -> Bool {
        ["transcribe", "translate", "extract-audio"].contains(args.first ?? "")
    }

    /// How much nicer than the app such a run is; its child processes inherit it.
    static let niceIncrement: Int32 = 5

    /// Set right after the spawn; a failure only means the run keeps the normal priority.
    private static func lowerPriority(of pid: Int32) {
        _ = setpriority(PRIO_PROCESS, id_t(pid), getpriority(PRIO_PROCESS, 0) + niceIncrement)
    }

    /// `forTranslation` is true only for `translate`: it alone gets the external LLM's address, model and API key.
    private func start(
        _ args: [String], stdin input: Data?, forTranslation: Bool = false, inputFile: FileHandle? = nil
    ) throws -> RunningEngine {
        let process = Process()
        process.executableURL = command.executable
        process.arguments = command.arguments + args
        let lang = resolvedLanguage()
        process.environment = processEnvironment(
            language: lang, settings: resolvedLaunchSettings(), forTranslation: forTranslation
        )
        let stdout = Pipe()
        process.standardOutput = stdout
        // stderr goes to a file: so model download progress can't fill the pipe buffer and hang the process.
        let log = WorkingDirectory.newLogURL()
        FileManager.default.createFile(atPath: log.path, contents: nil)
        process.standardError = try FileHandle(forWritingTo: log)
        let stdinPipe = Pipe()
        if let inputFile {
            process.standardInput = inputFile
        } else {
            process.standardInput = input == nil ? FileHandle.nullDevice : stdinPipe
        }
        // Waiting through the termination handler instead of `waitUntilExit`, which could miss the exit of a process
        // that finished while many engines were launching at once.
        let exit = ExitSignal()
        process.terminationHandler = { exit.fire($0.terminationStatus) }
        do {
            try process.run()
            if Self.runsBelowNormalPriority(args) { Self.lowerPriority(of: process.processIdentifier) }
        } catch {
            try? FileManager.default.removeItem(at: log)
            throw EngineError.failed(engineString("Motor başlatılamadı: %@", language: lang, error.localizedDescription))
        }
        if let input {
            // Written off the caller's thread: a large payload can block until the engine reads it, and the
            // caller (often the main actor) must not wait. If the engine exits early, writing fails with
            // EPIPE instead of raising SIGPIPE (set on the pipe itself, so hosts that don't ignore SIGPIPE,
            // such as the test runner, aren't killed); the exit code is reported anyway.
            let writer = stdinPipe.fileHandleForWriting
            _ = fcntl(writer.fileDescriptor, F_SETNOSIGPIPE, 1)
            DispatchQueue.global().async {
                try? writer.write(contentsOf: input)
                try? writer.close()
            }
        }
        // A translation run leaves `[translation] ` trace lines on stderr; they are copied to the diagnostic log
        // (without the API key this run was launched with) before the file is deleted.
        let key = resolvedLaunchSettings().externalLLM?.apiKey ?? ""
        return RunningEngine(
            process: process, stdout: stdout.fileHandleForReading, log: log, language: lang, exit: exit,
            copiesTranslationLog: args.first == "translate", secrets: [key]
        )
    }
}

/// `models --json` output: `models` is filled on success, `error` on failure.
private struct ModelsPayload: Decodable {
    let event: String
    let models: [EngineModel]?
    let message: String?
}

/// `delete-model --json` output: `deleted` is filled on success, `error` on failure.
private struct DeletePayload: Decodable {
    let event: String
    let id: String?
    let freedMB: Int?
    let message: String?

    private enum CodingKeys: String, CodingKey {
        case event, id, message
        case freedMB = "freed_mb"
    }
}

/// The running engine process. If the waiting task is cancelled, the process is terminated.
private struct RunningEngine: @unchecked Sendable {
    let process: Process
    let stdout: FileHandle
    let log: URL
    let language: UILanguage
    let exit: ExitSignal
    /// Whether the `[translation] ` lines of the stderr log go to the diagnostic log when the run is cleaned up.
    var copiesTranslationLog = false
    /// Values scrubbed from those lines (the API key the process was launched with).
    var secrets: [String] = []

    func exitStatus() async -> Int32 {
        await withTaskCancellationHandler {
            await exit.wait()
        } onCancel: {
            process.terminate()
        }
    }

    /// What the engine writes to stdout, line by line, until it closes the pipe. Read on a thread of its own:
    /// `FileHandle.bytes` serializes the reads of every engine running at the same time, so one that has nothing to
    /// say (a model loading, a long translation batch) would hold back the events of all the others.
    func lines() -> AsyncStream<String> {
        AsyncStream { continuation in
            let splitter = LineSplitter()
            readInBackground(
                chunk: { chunk in for line in splitter.feed(chunk) { continuation.yield(line) } },
                finish: {
                    for line in splitter.rest() { continuation.yield(line) }
                    continuation.finish()
                }
            )
        }
    }

    /// Everything the engine writes to stdout until it closes the pipe (read like `lines()`).
    func output() async -> Data {
        let chunks = AsyncStream<Data> { continuation in
            readInBackground(chunk: { continuation.yield($0) }, finish: { continuation.finish() })
        }
        var all = Data()
        for await chunk in chunks { all.append(chunk) }
        return all
    }

    /// Reads stdout on a thread of its own until the pipe reaches EOF, which is when the thread ends. EOF comes when every
    /// holder of the write end has closed it: the engine, and any child process of it that inherited stdout. Such a child
    /// that outlives the engine would keep this thread (and `lines()`) alive after the engine has exited. The engine's one
    /// child, the local `llama-server` of `translate`, gets its stdout from `/dev/null` and its stderr from a temp file, so
    /// it never holds this pipe, and the engine stops it on SIGTERM before exiting; any future child must redirect stdout
    /// too. Terminating the process does not stop the thread by itself either; only EOF does.
    private func readInBackground(chunk: @escaping @Sendable (Data) -> Void, finish: @escaping @Sendable () -> Void) {
        let handle = stdout
        Thread.detachNewThread {
            // `read(2)` returns as soon as anything is there; `FileHandle.read(upToCount:)` would wait for a full buffer.
            var buffer = [UInt8](repeating: 0, count: 64 * 1024)
            while true {
                let count = read(handle.fileDescriptor, &buffer, buffer.count)
                if count > 0 {
                    chunk(Data(buffer[0..<count]))
                } else if count < 0, errno == EINTR {
                    continue
                } else {
                    break
                }
            }
            finish()
        }
    }

    /// Sends SIGTERM if the process is still running (`uv run` forwards it to the Python child).
    func terminate() {
        if process.isRunning { process.terminate() }
    }

    /// Terminates the process and deletes the temporary log file (after copying its `[translation] ` lines to the
    /// diagnostic log, for translation runs).
    func cleanup() {
        terminate()
        if copiesTranslationLog {
            DiagnosticLog.shared.writeEngineLines(DiagnosticLog.translationLines(inLogAt: log), redacting: secrets)
        }
        try? FileManager.default.removeItem(at: log)
    }

    func failure(_ status: Int32) -> EngineError {
        let tail = (try? String(contentsOf: log, encoding: .utf8))?
            .split(separator: "\n").suffix(5).joined(separator: "\n") ?? ""
        return .failed(engineString("Motor hata koduyla çıktı (%lld). %@", language: language, Int(status), tail))
    }
}

/// Cuts the chunks of a pipe into lines (`\n` or `\r\n`). Only the thread that reads the pipe touches it.
///
/// A single event line can be megabytes (a `partial` or `result` snapshot of a long video) and arrives in 64 KiB chunks,
/// so each chunk is searched only from where the previous one ended: looking through the whole buffer every time would
/// make a line of n chunks cost n² bytes of scanning.
final class LineSplitter: @unchecked Sendable {
    private var buffer = Data()
    /// Bytes at the start of `buffer` already known to contain no newline.
    private var scanned = 0

    func feed(_ chunk: Data) -> [String] {
        buffer.append(chunk)
        var lines: [String] = []
        var lineStart = 0
        var cursor = scanned
        while let newline = buffer[cursor...].firstIndex(of: 0x0A) {
            var line = buffer.subdata(in: lineStart..<newline)
            if line.last == 0x0D { line.removeLast() }
            lines.append(String(decoding: line, as: UTF8.self))
            lineStart = newline + 1
            cursor = lineStart
        }
        if lineStart > 0 { buffer.removeSubrange(0..<lineStart) }
        scanned = buffer.count
        return lines
    }

    /// The last line when the output doesn't end with a newline.
    func rest() -> [String] {
        defer {
            buffer = Data()
            scanned = 0
        }
        return buffer.isEmpty ? [] : [String(decoding: buffer, as: UTF8.self)]
    }
}

/// Delivers a process's exit status to whoever waits for it, whether they ask before or after it exits.
private final class ExitSignal: @unchecked Sendable {
    private let lock = NSLock()
    private var status: Int32?
    private var waiters: [CheckedContinuation<Int32, Never>] = []

    func fire(_ status: Int32) {
        lock.lock()
        self.status = status
        let pending = waiters
        waiters = []
        lock.unlock()
        for waiter in pending { waiter.resume(returning: status) }
    }

    func wait() async -> Int32 {
        await withCheckedContinuation { continuation in
            lock.lock()
            if let status {
                lock.unlock()
                continuation.resume(returning: status)
            } else {
                waiters.append(continuation)
                lock.unlock()
            }
        }
    }
}
