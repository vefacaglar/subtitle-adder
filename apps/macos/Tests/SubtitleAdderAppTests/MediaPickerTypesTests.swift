import EngineKit
import Foundation
import Testing
import UniformTypeIdentifiers
@testable import SubtitleAdderApp

@Suite struct MediaPickerTypesTests {
    @Test func thePickersOfferEveryMediaExtensionOnce() {
        let types = MediaFileTypes.pickerTypes
        #expect(types.contains(.movie) && types.contains(.audiovisualContent))
        #expect(Set(types).count == types.count)
        for ext in MediaFileTypes.mediaExtensions {
            let type = UTType(filenameExtension: ext)
            #expect(type.map { types.contains($0) } == true, "\(ext)")
        }
    }

    @Test func openWithListsEveryMediaExtensionWithoutTakingOverTheDefault() throws {
        // apps/macos/Tests/SubtitleAdderAppTests/<this file> is five levels below the repository.
        var root = URL(filePath: #filePath)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        let data = try Data(contentsOf: root.appending(path: "scripts/macos/Info.plist.in"))
        let plist = try #require(try PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any])
        let documents = try #require(plist["CFBundleDocumentTypes"] as? [[String: Any]])
        #expect(documents.allSatisfy { $0["LSHandlerRank"] as? String == "Alternate" })
        let listed = Set(documents.flatMap { $0["CFBundleTypeExtensions"] as? [String] ?? [] })
        #expect(Set(MediaFileTypes.mediaExtensions).subtracting(listed).isEmpty)
    }
}
