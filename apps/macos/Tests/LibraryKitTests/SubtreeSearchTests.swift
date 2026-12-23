import Foundation
import Synchronization
import Testing
@testable import LibraryKit

private final class Found: Sendable {
    private let items = Mutex<[String]>([])
    func add(_ files: [IndexedMediaFile]) {
        let names = files.map(\.fileName)
        items.withLock { $0 += names }
    }
    var names: Set<String> { Set(items.withLock { $0 }) }
}

@Suite struct SubtreeSearchTests {
    private func makeTree() throws -> TestFolder {
        let folder = TestFolder()
        for path in ["clip top.mp4", "a/clip one.mp4", "a/b/clip two.mp4", "a/b/c/clip three.mp4", "Holiday/x.mp4"] {
            let url = folder.url.appending(path: path)
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data([0]).write(to: url)
        }
        return folder
    }

    private func search(_ folder: TestFolder, _ query: String, maxDepth: Int = 16, maxFolders: Int = 5000) async -> Set<String> {
        let found = Found()
        await SubtreeSearch.run(root: folder.url.path, query: query, maxDepth: maxDepth, maxFolders: maxFolders) {
            found.add($0)
        }
        return found.names
    }

    @Test func findsFilesAtAnyDepthButNotTheRootsOwn() async throws {
        let folder = try makeTree()
        #expect(await search(folder, "CLIP") == ["clip one.mp4", "clip two.mp4", "clip three.mp4"])
        // A folder name on the way counts too.
        #expect(await search(folder, "holiday") == ["x.mp4"])
        #expect(await search(folder, "  ").isEmpty)
    }

    @Test func staysWithinItsDepthAndFolderLimits() async throws {
        let folder = try makeTree()
        #expect(await search(folder, "clip", maxDepth: 1) == ["clip one.mp4"])
        // The root is the first folder.
        #expect(await search(folder, "clip", maxFolders: 1).isEmpty)
    }
}
