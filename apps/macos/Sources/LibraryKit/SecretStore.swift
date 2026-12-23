import CryptoKit
import Foundation

/// Small secrets the app must not write as plain text into its files: translation provider API keys and the remembered-login
/// key of a local profile. Values are opaque bytes stored under an account name.
public protocol SecretStore: Sendable {
    func data(for account: String) -> Data?
    /// Like `data(for:)`, but tells "nothing stored" from "could not be read".
    /// A caller that is about to overwrite or delete something must not take the second for the
    /// first. The default has no way to tell and reports a missing value as `.absent`.
    func read(_ account: String) -> SecretRead
    /// Stores `data`, replacing any previous value. Returns `false` when the store refused it.
    @discardableResult func set(_ data: Data, for account: String) -> Bool
    func remove(_ account: String)
}

/// What reading a secret found.
public enum SecretRead: Sendable, Equatable {
    case found(Data)
    /// The store answered: there is no such secret.
    case absent
    /// The store could not be read, so nothing is known about the secret.
    case unavailable
}

extension SecretStore {
    public func read(_ account: String) -> SecretRead {
        data(for: account).map(SecretRead.found) ?? .absent
    }

    public func string(for account: String) -> String? {
        data(for: account).map { String(decoding: $0, as: UTF8.self) }
    }

    @discardableResult public func set(_ string: String, for account: String) -> Bool {
        set(Data(string.utf8), for: account)
    }
}

/// Keeps credentials only until the process exits.
public final class InMemorySecretStore: SecretStore, @unchecked Sendable {
    private let lock = NSLock()
    private var values: [String: Data] = [:]

    public init(_ values: [String: Data] = [:]) {
        self.values = values
    }

    public func data(for account: String) -> Data? {
        lock.withLock { values[account] }
    }

    @discardableResult public func set(_ data: Data, for account: String) -> Bool {
        lock.withLock { values[account] = data }
        return true
    }

    public func remove(_ account: String) {
        _ = lock.withLock { values.removeValue(forKey: account) }
    }

    /// Accounts currently stored, for tests.
    public var accounts: Set<String> {
        lock.withLock { Set(values.keys) }
    }
}

/// The store the app uses: secrets encrypted with AES-256-GCM in small JSON files next to the other app data. There is
/// deliberately no Keychain: a build without a Developer ID signature would get a Keychain prompt after every update.
///
/// The file format is the one of the Rust version, so keys saved by it are found:
/// `translation-provider-keys.json` and `profile-remember-keys.json` hold
/// `{"keys":{"<entry>":"<base64 nonce‖tag‖ciphertext>"},"version":1}` with the entry name as authenticated data, and
/// `translation-provider-keys.key` holds the 32-byte data key (mode 0600, excluded from backups).
///
/// A file that cannot be read, a data key that cannot be used and an entry that will not decrypt are all
/// `.unavailable`, never `.absent`: nothing is overwritten or deleted on a guess. A damaged file, or entries whose data
/// key is gone, are copied aside before they are replaced. Every write is atomic, mode 0600, and made under a
/// cross-process lock. All calls do file I/O: keep reads off the main actor.
public final class EncryptedSecretStore: SecretStore, Sendable {
    public static let keyFileName = "translation-provider-keys.key"
    public static let providerFileName = "translation-provider-keys.json"
    public static let rememberFileName = "profile-remember-keys.json"

    private static let namespaces = [
        (prefix: "translation-provider.", file: providerFileName),
        (prefix: "profile-remember.", file: rememberFileName),
    ]
    private static let formatVersion = 1
    private static let keyLength = 32
    private static let nonceLength = 12
    private static let tagLength = 16
    private static let lockTimeout: TimeInterval = 5

    private let folder: URL

    /// `folder` is the app data folder; nothing is created until a secret is stored.
    public init(folder: URL = AppDataDirectory.url()) {
        self.folder = folder
    }

    private var keyFile: URL { folder.appending(path: Self.keyFileName, directoryHint: .notDirectory) }

    public func data(for account: String) -> Data? {
        if case .found(let data) = read(account) { return data }
        return nil
    }

    public func read(_ account: String) -> SecretRead {
        guard let target = resolve(account) else { return .absent }
        let entries: [String: Any]
        switch readSidecar(target.file) {
        case .missing: return .absent
        case .unreadable, .damaged, .unsupported: return .unavailable
        case .loaded(let loaded): entries = loaded
        }
        guard let value = entries[target.entry] else { return .absent }
        guard let text = value as? String, case .found(let key) = loadKey(),
            let plain = Self.unseal(text, entry: target.entry, key: key)
        else { return .unavailable }
        return .found(plain)
    }

    @discardableResult public func set(_ data: Data, for account: String) -> Bool {
        guard let target = resolve(account), let lock = lockSidecar(target.file) else { return false }
        let (file, entry) = target
        defer { lock.release() }
        var entries: [String: Any]
        switch readSidecar(file) {
        case .missing: entries = [:]
        case .unreadable, .unsupported: return false
        case .damaged:
            guard preserve(file) else { return false }
            entries = [:]
        case .loaded(let loaded): entries = loaded
        }
        let key: SymmetricKey
        switch loadKey() {
        case .found(let existing): key = existing
        case .unusable: return false
        case .missing:
            // The old entries can no longer be decrypted: they are kept aside and a new key starts a new file.
            if !entries.isEmpty {
                guard preserve(file) else { return false }
                entries = [:]
            }
            guard let created = createKey() else { return false }
            key = created
        }
        guard let text = Self.seal(data, entry: entry, key: key) else { return false }
        entries[entry] = text
        return writeSidecar(entries, to: file)
    }

    public func remove(_ account: String) {
        // Looked at before the lock too, so removing what was never stored creates no files.
        guard let target = resolve(account), case .loaded = readSidecar(target.file),
            let lock = lockSidecar(target.file)
        else { return }
        let (file, entry) = target
        defer { lock.release() }
        guard case .loaded(var entries) = readSidecar(file), entries.removeValue(forKey: entry) != nil else { return }
        _ = writeSidecar(entries, to: file)
    }

    /// The file and entry name of an account; `nil` for an account this store does not keep.
    private func resolve(_ account: String) -> (file: URL, entry: String)? {
        for namespace in Self.namespaces where account.hasPrefix(namespace.prefix) {
            let entry = String(account.dropFirst(namespace.prefix.count)).lowercased()
            if entry.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return nil }
            return (folder.appending(path: namespace.file, directoryHint: .notDirectory), entry)
        }
        return nil
    }

    // MARK: Sealing

    private static func seal(_ plain: Data, entry: String, key: SymmetricKey) -> String? {
        guard let box = try? AES.GCM.seal(plain, using: key, authenticating: Data(entry.utf8)) else { return nil }
        var blob = box.nonce.withUnsafeBytes { Data($0) }
        blob.append(box.tag)
        blob.append(box.ciphertext)
        return blob.base64EncodedString()
    }

    private static func unseal(_ text: String, entry: String, key: SymmetricKey) -> Data? {
        guard let blob = Data(base64Encoded: text.trimmingCharacters(in: .whitespacesAndNewlines)),
            blob.count >= nonceLength + tagLength,
            let nonce = try? AES.GCM.Nonce(data: Data(blob.prefix(nonceLength))),
            let box = try? AES.GCM.SealedBox(
                nonce: nonce, ciphertext: Data(blob.dropFirst(nonceLength + tagLength)),
                tag: Data(blob.dropFirst(nonceLength).prefix(tagLength)))
        else { return nil }
        return try? AES.GCM.open(box, using: key, authenticating: Data(entry.utf8))
    }

    // MARK: Sidecar files

    private enum Sidecar {
        case missing
        case unreadable
        case damaged
        /// Written by a newer version; never rewritten.
        case unsupported
        case loaded([String: Any])
    }

    private func readSidecar(_ file: URL) -> Sidecar {
        let data: Data
        do {
            data = try Data(contentsOf: file)
        } catch {
            var info = stat()
            return stat(file.path, &info) != 0 && errno == ENOENT ? .missing : .unreadable
        }
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return .damaged }
        if let value = root["version"], !(value is NSNull) {
            guard let version = value as? Int, version >= Self.formatVersion else { return .damaged }
            if version > Self.formatVersion { return .unsupported }
        }
        guard let keys = root["keys"], !(keys is NSNull) else { return .loaded([:]) }
        guard let entries = keys as? [String: Any] else { return .damaged }
        return .loaded(entries)
    }

    private func writeSidecar(_ entries: [String: Any], to file: URL) -> Bool {
        let root: [String: Any] = ["keys": entries, "version": Self.formatVersion]
        guard let data = try? JSONSerialization.data(withJSONObject: root, options: [.sortedKeys, .withoutEscapingSlashes])
        else { return false }
        let temp = temporaryFile(for: file)
        guard Self.createPrivateFile(temp, data) else { return false }
        if rename(temp.path, file.path) == 0 { return true }
        unlink(temp.path)
        return false
    }

    private func preserve(_ file: URL) -> Bool {
        (try? ProfileFileIO.preserveDamagedFile(at: file, now: Date())) != nil
    }

    /// The lock also creates the folder.
    private func lockSidecar(_ file: URL) -> ProfileFileLock? {
        try? ProfileFileLock.acquire(at: file.appendingPathExtension("lock"), timeout: Self.lockTimeout)
    }

    private func temporaryFile(for file: URL) -> URL {
        folder.appending(path: ".\(file.lastPathComponent).tmp-\(UUID().uuidString)", directoryHint: .notDirectory)
    }

    /// Creates a new file only the user can read, with `data` on disk when it returns `true`. Fails if it exists.
    private static func createPrivateFile(_ url: URL, _ data: Data) -> Bool {
        let descriptor = open(url.path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard descriptor >= 0 else { return false }
        let handle = FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
        do {
            try handle.write(contentsOf: data)
            try handle.synchronize()
            try handle.close()
            return true
        } catch {
            unlink(url.path)
            return false
        }
    }

    // MARK: Data key

    private enum DataKey {
        case found(SymmetricKey)
        case missing
        /// It is there but cannot be trusted or read; never replaced.
        case unusable
    }

    private func loadKey() -> DataKey {
        let descriptor = open(keyFile.path, O_RDONLY | O_NOFOLLOW | O_CLOEXEC)
        guard descriptor >= 0 else { return errno == ENOENT ? .missing : .unusable }
        let handle = FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
        var info = stat()
        guard fstat(descriptor, &info) == 0, info.st_mode & S_IFMT == S_IFREG, info.st_uid == getuid(),
            info.st_mode & 0o077 == 0, info.st_size == off_t(Self.keyLength),
            let data = try? handle.readToEnd(), data.count == Self.keyLength
        else { return .unusable }
        return .found(SymmetricKey(data: data))
    }

    /// Publishes a new data key only if there is none yet: written aside, then hard-linked into place, so a reader
    /// never sees half a key and two instances end up with the same one.
    private func createKey() -> SymmetricKey? {
        let data = SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
        let temp = temporaryFile(for: keyFile)
        guard Self.createPrivateFile(temp, data) else { return nil }
        defer { unlink(temp.path) }
        if link(temp.path, keyFile.path) != 0 {
            // Another instance won, or the file system has no hard links.
            if errno != EEXIST, !Self.createPrivateFile(keyFile, data) { return nil }
        }
        var published = keyFile
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? published.setResourceValues(values)
        if case .found(let key) = loadKey() { return key }
        return nil
    }
}
