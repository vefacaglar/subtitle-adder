import Foundation
import Testing
@testable import LibraryKit

/// A keychain that does not answer until the test lets it (a prompt on an ad-hoc signed build).
private final class GatedSecrets: SecretStore, @unchecked Sendable {
    private let inner = InMemorySecretStore()
    private let condition = NSCondition()
    private var isClosed = false
    private var isAsked = false

    func close() {
        condition.lock()
        defer { condition.unlock() }
        isClosed = true
    }

    func open() {
        condition.lock()
        defer { condition.unlock() }
        isClosed = false
        condition.broadcast()
    }

    /// Whether somebody is waiting (or has waited) for an answer since the gate closed.
    var wasAskedWhileClosed: Bool {
        condition.lock()
        defer { condition.unlock() }
        return isAsked
    }

    func data(for account: String) -> Data? {
        waitUntilOpen()
        return inner.data(for: account)
    }

    @discardableResult func set(_ data: Data, for account: String) -> Bool { inner.set(data, for: account) }
    func remove(_ account: String) { inner.remove(account) }

    private func waitUntilOpen() {
        condition.lock()
        defer { condition.unlock() }
        if isClosed { isAsked = true }
        let deadline = Date().addingTimeInterval(30)  // a test that failed before opening must not hang the run
        while isClosed, condition.wait(until: deadline) {}
    }
}

@Suite final class ProfileRestoreTests {
    let folder = TestFolder()

    @Test func refreshWaitsForARestoreAnotherThreadHasUnderWay() async throws {
        let secrets = GatedSecrets()
        let first = folder.makeStore(secrets: secrets)
        try first.register(username: "emre", password: "pw")

        // A new launch: one thread's plain read starts the restore and waits on the keychain.
        secrets.close()
        let second = folder.makeStore(secrets: secrets)
        let reader = onOwnThread { second.currentUsername }
        for _ in 0..<2000 where !secrets.wasAskedWhileClosed { try await Task.sleep(for: .milliseconds(5)) }
        try #require(secrets.wasAskedWhileClosed)
        // A plain read meanwhile does not wait: it sees nobody yet.
        #expect(second.isLoggedIn == false)
        // `refresh()` does: when it returns the restore is over. The answer comes while it waits.
        DispatchQueue.global().asyncAfter(deadline: .now() + 0.2) { secrets.open() }
        await onOwnThread { second.refresh() }.value
        #expect(second.isLoggedIn)
        #expect(await reader.value == "emre")
    }
}
