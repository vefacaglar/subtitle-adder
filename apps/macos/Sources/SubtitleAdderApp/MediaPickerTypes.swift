import EngineKit
import UniformTypeIdentifiers

extension MediaFileTypes {
    /// What the video pickers let the user choose: the system's audiovisual types plus the type of every extension in
    /// `mediaExtensions`, many of which the system doesn't file under those two (they would be greyed out).
    static let pickerTypes: [UTType] = {
        var seen = Set<UTType>()
        let listed = mediaExtensions.compactMap { UTType(filenameExtension: $0) }
        return ([.movie, .audiovisualContent] + listed).filter { seen.insert($0).inserted }
    }()
}
