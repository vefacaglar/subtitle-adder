import Foundation

/// The audio and subtitle streams of a media file, as `tracks` lists them: both in container order.
public struct MediaTracks: Sendable, Equatable, Decodable {
    public struct Audio: Sendable, Equatable, Decodable {
        /// The container's stream index, not the position in the list.
        public var index: Int
        /// ISO 639-1 code, or the container's tag lowercased.
        public var language: String?
        public var title: String?
        public var codec: String?
        public var channels: Int?
        /// The default disposition.
        public var isDefault: Bool

        private enum CodingKeys: String, CodingKey {
            case index, language, title, codec, channels
            case isDefault = "default"
        }

        public init(
            index: Int, language: String? = nil, title: String? = nil, codec: String? = nil, channels: Int? = nil,
            isDefault: Bool = false
        ) {
            self.index = index
            self.language = language
            self.title = title
            self.codec = codec
            self.channels = channels
            self.isDefault = isDefault
        }
    }

    public struct Subtitle: Sendable, Equatable, Decodable {
        public var index: Int
        public var language: String?
        public var title: String?
        public var codec: String?
        /// "text" or "picture"; see `isText` and `isPicture`.
        public var kind: String
        public var isDefault: Bool
        public var forced: Bool

        public var isText: Bool { kind == "text" }
        public var isPicture: Bool { kind == "picture" }

        private enum CodingKeys: String, CodingKey {
            case index, language, title, codec, kind, forced
            case isDefault = "default"
        }

        public init(
            index: Int, language: String? = nil, title: String? = nil, codec: String? = nil, kind: String = "text",
            isDefault: Bool = false, forced: Bool = false
        ) {
            self.index = index
            self.language = language
            self.title = title
            self.codec = codec
            self.kind = kind
            self.isDefault = isDefault
            self.forced = forced
        }
    }

    public var audio: [Audio]
    public var subtitles: [Subtitle]

    public init(audio: [Audio] = [], subtitles: [Subtitle] = []) {
        self.audio = audio
        self.subtitles = subtitles
    }
}

/// One picture of an image subtitle track, placed on the canvas of its `PictureBatch`.
public struct SubtitlePicture: Sendable, Equatable, Decodable {
    public var start: Double
    public var end: Double
    public var x: Double
    public var y: Double
    public var width: Double
    public var height: Double
    /// Path of the transparent PNG.
    public var file: String

    public init(start: Double, end: Double, x: Double, y: Double, width: Double, height: Double, file: String) {
        self.start = start
        self.end = end
        self.x = x
        self.y = y
        self.width = width
        self.height = height
        self.file = file
    }
}

/// A `pictures` event: the pictures new since the previous one, in start order.
public struct PictureBatch: Sendable, Equatable, Decodable {
    public var track: Int
    public var complete: Bool
    /// The canvas the pictures' positions refer to.
    public var width: Double
    public var height: Double
    public var pictures: [SubtitlePicture]
}
