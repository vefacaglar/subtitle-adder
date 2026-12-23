import Foundation

/// A live search of the folders below one folder. It only lists folders: nothing is read from or written to the media
/// index, so what it finds is never remembered.
public enum SubtreeSearch {
    public static let maxDepth = 16
    public static let maxFolders = 5000
    /// More matches than a list is any use for.
    public static let maxMatches = 2000

    /// Walks the folders below `root` breadth-first and reports the media files whose path below `root` contains
    /// `query` (ignoring case and diacritics), in batches. The files of `root` itself are left out: they are its own
    /// listing. Cancelling the task stops at the next folder.
    public static func run(
        root: String, query: String, maxDepth: Int = SubtreeSearch.maxDepth, maxFolders: Int = SubtreeSearch.maxFolders,
        report: @Sendable ([IndexedMediaFile]) async -> Void
    ) async {
        let needle = TextFolding.fold(query.trimmingCharacters(in: .whitespacesAndNewlines))
        guard !needle.isEmpty else { return }
        var queue = [(path: MediaPath.normalized(root), below: "", depth: 0)]
        // Folders by where they really are: a link back into the tree is listed once.
        var visited: Set<String> = []
        var next = 0, listed = 0, found = 0
        var batch: [IndexedMediaFile] = []
        var reported = ContinuousClock.now
        while next < queue.count, listed < maxFolders, found < maxMatches, !Task.isCancelled {
            let (path, below, depth) = queue[next]
            next += 1
            let real = URL(filePath: path, directoryHint: .isDirectory).resolvingSymlinksInPath().path
            guard visited.insert(real).inserted else { continue }
            listed += 1
            guard case .listed(let snapshot) = await MediaFolderScanner.list(directory: path, now: Date()) else { continue }
            if depth > 0 {
                for file in snapshot.mediaFiles where found < maxMatches {
                    if TextFolding.fold(below + "/" + file.fileName).contains(needle) {
                        batch.append(file)
                        found += 1
                    }
                }
            }
            if depth < maxDepth {
                for sub in snapshot.subdirectories {
                    let name = URL(filePath: sub, directoryHint: .isDirectory).lastPathComponent
                    queue.append((sub, below.isEmpty ? name : below + "/" + name, depth + 1))
                }
            }
            if !batch.isEmpty, ContinuousClock.now - reported >= .milliseconds(200) {
                await report(batch)
                batch = []
                reported = .now
            }
        }
        if !batch.isEmpty, !Task.isCancelled { await report(batch) }
    }
}
