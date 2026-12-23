import CryptoKit
import Foundation
import Testing
@testable import LibraryKit

@Suite struct SecretStoreTests {
    @Test func inMemoryStoreRoundTripsAndRemoves() {
        let store = InMemorySecretStore()
        #expect(store.string(for: "a") == nil)
        #expect(store.set("sk-123", for: "a"))
        #expect(store.set("sk-456", for: "a"))
        #expect(store.string(for: "a") == "sk-456")
        store.remove("a")
        #expect(store.data(for: "a") == nil)
        #expect(store.accounts.isEmpty)
    }

    @Test func inMemoryStoreReadsFoundOrAbsent() {
        let store = InMemorySecretStore()
        #expect(store.read("a") == .absent)
        store.set("k", for: "a")
        #expect(store.read("a") == .found(Data("k".utf8)))
    }

    @Test func dataFileLivesUnderTheGivenFolder() throws {
        let folder = FileManager.default.temporaryDirectory.appending(path: "LibraryKitTests-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = AppDataDirectory.file("media-index.json", in: folder)
        #expect(file.lastPathComponent == "media-index.json")
        #expect(file.deletingLastPathComponent().standardizedFileURL == folder.standardizedFileURL)
        var isDirectory: ObjCBool = false
        #expect(FileManager.default.fileExists(atPath: folder.path, isDirectory: &isDirectory) && isDirectory.boolValue)
    }

    @Test func defaultDataFolderIsInApplicationSupport() {
        #expect(AppDataDirectory.url().path.hasSuffix("Application Support/SubtitleAdder"))
    }

    // MARK: - Encrypted store

    private let providerAccount = "translation-provider.0F0E0D0C-1111-2222-3333-444455556666"

    private func mode(_ url: URL) throws -> Int {
        try #require(FileManager.default.attributesOfItem(atPath: url.path)[.posixPermissions] as? NSNumber).intValue
    }

    @Test func secretsSurviveANewStoreAndAreNeverOnDiskAsText() throws {
        let folder = TestFolder()
        let store = EncryptedSecretStore(folder: folder.url)
        #expect(store.read(providerAccount) == .absent)
        #expect(store.set("sk-very-secret", for: providerAccount))
        #expect(store.set("key-bytes", for: "profile-remember.Emre"))

        let again = EncryptedSecretStore(folder: folder.url)
        #expect(again.string(for: providerAccount) == "sk-very-secret")
        // Entry names are lower case, so the account is found however it is spelled.
        #expect(again.string(for: "profile-remember.emre") == "key-bytes")

        let sidecar = folder.url.appending(path: EncryptedSecretStore.providerFileName)
        let text = String(decoding: try Data(contentsOf: sidecar), as: UTF8.self)
        #expect(!text.contains("sk-very-secret"))
        #expect(text.hasPrefix(#"{"keys":{"0f0e0d0c-1111-2222-3333-444455556666":""#))
        #expect(text.hasSuffix(#""version":1}"#))
        #expect(try mode(sidecar) == 0o600)
        let keyFile = folder.url.appending(path: EncryptedSecretStore.keyFileName)
        #expect(try mode(keyFile) == 0o600)
        #expect(try Data(contentsOf: keyFile).count == 32)

        again.remove(providerAccount)
        #expect(store.read(providerAccount) == .absent)
        #expect(store.string(for: "profile-remember.emre") == "key-bytes")
        #expect(!store.set("x", for: "something-else"))
    }

    /// Written the way the Rust version writes: AES-256-GCM, nonce then tag then ciphertext, entry name as AAD.
    @Test func readsAFileWrittenInTheSharedFormat() throws {
        let folder = TestFolder()
        let keyBytes = Data((0..<32).map { UInt8($0) })
        let keyFile = folder.url.appending(path: EncryptedSecretStore.keyFileName)
        #expect(FileManager.default.createFile(atPath: keyFile.path, contents: keyBytes, attributes: [.posixPermissions: 0o600]))
        let entry = "0f0e0d0c-1111-2222-3333-444455556666"
        let box = try AES.GCM.seal(Data("sk-old".utf8), using: SymmetricKey(data: keyBytes), authenticating: Data(entry.utf8))
        let blob = box.nonce.withUnsafeBytes { Data($0) } + box.tag + box.ciphertext
        try Data(#"{"keys":{"\#(entry)":"\#(blob.base64EncodedString())"},"version":1}"#.utf8)
            .write(to: folder.url.appending(path: EncryptedSecretStore.providerFileName))
        #expect(EncryptedSecretStore(folder: folder.url).read(providerAccount) == .found(Data("sk-old".utf8)))
    }

    @Test func whatCannotBeReadIsUnavailableAndNotOverwritten() throws {
        let folder = TestFolder()
        let store = EncryptedSecretStore(folder: folder.url)
        #expect(store.set("sk-1", for: providerAccount))
        let sidecar = folder.url.appending(path: EncryptedSecretStore.providerFileName)
        let keyFile = folder.url.appending(path: EncryptedSecretStore.keyFileName)
        let before = try Data(contentsOf: sidecar)

        // A key file others can read is not trusted, and not replaced.
        chmod(keyFile.path, 0o644)
        #expect(store.read(providerAccount) == .unavailable)
        #expect(!store.set("sk-2", for: providerAccount))
        #expect(try Data(contentsOf: sidecar) == before)
        chmod(keyFile.path, 0o600)

        // A newer format is left alone.
        let newer = Data(#"{"keys":{},"version":2}"#.utf8)
        try newer.write(to: sidecar)
        #expect(store.read(providerAccount) == .unavailable)
        #expect(!store.set("sk-2", for: providerAccount))
        store.remove(providerAccount)
        #expect(try Data(contentsOf: sidecar) == newer)
    }

    @Test(.enabled(if: getuid() != 0, "root reads every file"))
    func anUnreadableFileIsNotAMissingOne() throws {
        let folder = TestFolder()
        let store = EncryptedSecretStore(folder: folder.url)
        #expect(store.set("sk-1", for: providerAccount))
        let sidecar = folder.url.appending(path: EncryptedSecretStore.providerFileName)
        chmod(sidecar.path, 0o000)
        defer { chmod(sidecar.path, 0o600) }
        #expect(store.read(providerAccount) == .unavailable)
        #expect(!store.set("sk-2", for: providerAccount))
    }

    @Test func aDamagedFileIsKeptAsideBeforeItIsReplaced() throws {
        let folder = TestFolder()
        let store = EncryptedSecretStore(folder: folder.url)
        let sidecar = folder.url.appending(path: EncryptedSecretStore.providerFileName)
        try Data("not json".utf8).write(to: sidecar)
        #expect(store.read(providerAccount) == .unavailable)
        #expect(store.set("sk-1", for: providerAccount))
        #expect(store.string(for: providerAccount) == "sk-1")
        let names = try FileManager.default.contentsOfDirectory(atPath: folder.url.path)
        #expect(names.contains { $0.hasPrefix("translation-provider-keys.corrupt-") })
    }
}
