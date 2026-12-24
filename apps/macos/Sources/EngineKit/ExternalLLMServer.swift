import Foundation

/// Helpers for the external LLM server (a LAN server or a cloud provider): address normalization and the connection
/// test. The engine has no test command, so the app probes the server itself over plain HTTP (only on an explicit
/// user action).
public enum ExternalLLMServer {
    /// One HTTP exchange: the response body and status code. A transport error (no route, timeout, TLS) throws; an
    /// HTTP error status does not, because the test treats 401/403 differently from "not found".
    public typealias Fetch = @Sendable (URLRequest) async throws -> (data: Data, status: Int)

    /// Per-request timeout of the connection test.
    public static let timeout: TimeInterval = 8

    /// Sent with every request of the test.
    static let userAgent = "SubtitleAdder/1.0"

    /// OpenCode Go (v2) routes: the model list and the chat endpoint live under different paths.
    static let openCodeGoModelsURL = "https://opencode.ai/inference/go/v1/models"
    static let openCodeGoChatURL = "https://opencode.ai/inference/go/openai/v1/chat/completions"

    /// Identifies this app run to the OpenCode gateway (`x-opencode-session`); the same value on every request.
    public static let openCodeSessionID = UUID().uuidString.lowercased()

    /// Paths (trailing slash trimmed) of the OpenCode Go gateway, current and legacy.
    private static let openCodeGoPaths: Set<String> = [
        "/zen/go/v1", "/zen/go/v1/chat/completions",
        "/inference/go/v1", "/inference/go/openai/v1", "/inference/go/openai/v1/chat/completions",
    ]

    /// Model name for the chat probe when neither the profile nor its preset names one.
    static let fallbackProbeModel = "gpt-4o-mini"

    /// Suffixes pasted by users from client configs; one of them is stripped from the end of the address. A bare
    /// `/v1` is not among them: providers such as Groq (`…/openai/v1`) need it, and the engine handles it itself.
    private static let strippedSuffixes = [
        "/v1/chat/completions", "/chat/completions", "/api/chat", "/api/tags", "/v1/models",
    ]

    /// Trims the address, drops trailing slashes, adds a scheme when there is none and strips one API suffix. `nil`
    /// when nothing usable (no host) is left.
    ///
    /// An address typed without a scheme gets `http://` when its host is on this computer or the local network (see
    /// `isLocalNetworkHost(_:)`; LM Studio, Ollama and friends rarely have TLS) and `https://` otherwise, so that
    /// `api.openai.com/v1` never sends its bearer token in cleartext. A scheme the user typed is kept as it is.
    public static func normalizeBaseURL(_ raw: String) -> String? {
        var url = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        while url.hasSuffix("/") { url.removeLast() }
        // What is left of a bare "http://" once its slashes are gone.
        guard !url.isEmpty, !["http:", "https:"].contains(url.lowercased()) else { return nil }
        let lower = url.lowercased()
        if !lower.hasPrefix("http://") && !lower.hasPrefix("https://") {
            // Judge the host by parsing it as if it were plain HTTP; an unparsable one stays "http://" and fails below.
            let host = URL(string: "http://" + url)?.host()
            url = (host.map(isLocalNetworkHost) ?? true ? "http://" : "https://") + url
        }
        for suffix in strippedSuffixes where url.lowercased().hasSuffix(suffix) {
            url.removeLast(suffix.count)
            while url.hasSuffix("/") { url.removeLast() }
            // "/v1" is implied at the root of a server ("host:1234/v1/models" -> "host:1234"), but a provider whose
            // API lives under a path ("api.groq.com/openai/v1/chat/completions") keeps it: the engine appends
            // "/chat/completions" to "…/openai/v1", while "…/openai" alone would be a different endpoint.
            if suffix.hasPrefix("/v1/"), let path = URL(string: url)?.path, !path.isEmpty {
                url += "/v1"
            }
            break
        }
        // "http://" alone (or an address with a space) has no host to talk to.
        guard let host = URL(string: url)?.host(), !host.isEmpty else { return nil }
        return url
    }

    /// Whether `host` (a URL host, IPv6 without brackets) names this computer or a machine on the local network:
    /// `localhost`, `.local` / `.lan` / `.home.arpa` names, a bare host name (no dot), loopback, link-local and private
    /// IPv4 ranges (including the 100.64/10 block overlay networks such as Tailscale use) and IPv6 loopback, link-local
    /// and unique-local addresses. Anything else is taken to be on the internet.
    public static func isLocalNetworkHost(_ host: String) -> Bool {
        let host = host.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        if host.isEmpty { return false }
        if host.contains(":") {
            return host == "::1" || host.hasPrefix("fe80:") || host.hasPrefix("fc") || host.hasPrefix("fd")
        }
        let octets = host.split(separator: ".", omittingEmptySubsequences: false)
        if octets.count == 4, octets.allSatisfy({ !$0.isEmpty && $0.allSatisfy(\.isASCII) && $0.allSatisfy(\.isNumber) }) {
            let n = octets.compactMap { Int($0) }
            guard n.count == 4, n.allSatisfy({ (0...255).contains($0) }) else { return false }
            switch (n[0], n[1]) {
            case (10, _), (127, _), (192, 168), (169, 254): return true
            case (172, 16...31), (100, 64...127): return true
            default: return false
            }
        }
        if !host.contains(".") { return true }
        return ["localhost", "local", "lan"].contains { host.hasSuffix("." + $0) } || host.hasSuffix(".home.arpa")
    }

    /// Whether a key must not be sent to `url`: plain `http://` to a host outside the local network (the engine's own
    /// rule, so the app never sends a key the engine would refuse to send).
    public static func isInsecureKeyDestination(_ url: String) -> Bool {
        guard let parsed = URL(string: url), parsed.scheme?.lowercased() == "http", let host = parsed.host() else {
            return false
        }
        return !mayReceiveKeyOverHTTP(host)
    }

    /// The hosts a key may go to over plain `http://`: exactly the engine's `is_local_network_host`. Stricter than
    /// `isLocalNetworkHost`, which also takes `.lan` and `.home.arpa` names, and it reads legacy IPv4 spellings
    /// ("127.1", "2130706433") as the addresses they are.
    static func mayReceiveKeyOverHTTP(_ host: String) -> Bool {
        var name = host.trimmingCharacters(in: .whitespacesAndNewlines.union(CharacterSet(charactersIn: "[]")))
        name = String(name.prefix { $0 != "%" }).lowercased()
        // Name lookup reads these as dots: "example\u{3002}com" is example.com.
        for dot in ["\u{3002}", "\u{FF0E}", "\u{FF61}"] { name = name.replacingOccurrences(of: dot, with: ".") }
        while name.hasSuffix(".") { name.removeLast() }
        if name.isEmpty { return false }
        var v6 = in6_addr()
        if inet_pton(AF_INET6, name, &v6) == 1 {
            let b = withUnsafeBytes(of: v6) { Array($0) }
            if b[0..<10].allSatisfy({ $0 == 0 }), b[10] == 0xFF, b[11] == 0xFF {
                return isLocalIPv4(b[12], b[13])
            }
            let loopback = b[0..<15].allSatisfy { $0 == 0 } && b[15] == 1
            return loopback || b[0] & 0xFE == 0xFC || (b[0] == 0xFE && b[1] & 0xC0 == 0x80)
        }
        var v4 = in_addr()
        if name.allSatisfy({ "0123456789abcdefx.".contains($0) }), inet_aton(name, &v4) != 0 {
            let b = withUnsafeBytes(of: v4.s_addr) { Array($0) }
            return isLocalIPv4(b[0], b[1])
        }
        if name == "localhost" || name.hasSuffix(".localhost") || name.hasSuffix(".local") { return true }
        return !name.contains(".")
    }

    private static func isLocalIPv4(_ first: UInt8, _ second: UInt8) -> Bool {
        switch (first, second) {
        case (10, _), (127, _), (192, 168), (169, 254), (172, 16...31), (100, 64...127): true
        default: false
        }
    }

    /// Whether a key saved for the address `saved` may be sent to `address`: the same host, and not moved from https
    /// to plain http. A change of port, path or model keeps it.
    public static func keyMayFollow(from saved: String, to address: String) -> Bool {
        func parsed(_ text: String) -> (scheme: String, host: String)? {
            guard let normalized = normalizeBaseURL(text), let url = URL(string: normalized),
                  let scheme = url.scheme?.lowercased(), let host = url.host()?.lowercased()
            else { return nil }
            return (scheme, host)
        }
        guard let old = parsed(saved), let new = parsed(address) else {
            return saved.trimmingCharacters(in: .whitespacesAndNewlines) == address.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        return old.host == new.host && !(old.scheme == "https" && new.scheme == "http")
    }

    /// The request a redirect leads to: the key stays only when it goes to the host it was meant for, and never over
    /// plain `http://` to a host outside the local network.
    static func redirected(_ request: URLRequest, from original: URL?) -> URLRequest {
        var request = request
        let sameHost = original?.host()?.lowercased() == request.url?.host()?.lowercased()
        if !sameHost || isInsecureKeyDestination(request.url?.absoluteString ?? "") {
            request.setValue(nil, forHTTPHeaderField: "Authorization")
        }
        return request
    }

    /// Model ids from an Ollama `/api/tags` (`models[].name`) or OpenAI `/v1/models` (`data[].id`) response, in order,
    /// de-duplicated case-insensitively, without embedding-only models (they can't translate).
    public static func parseSuitableModels(_ data: Data) -> [String] {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return [] }
        var result: [String] = []
        var seen = Set<String>()
        for key in ["data", "models"] {
            guard let items = root[key] as? [Any] else { continue }
            for case let item as [String: Any] in items {
                let raw = (item["id"] as? String) ?? (item["name"] as? String)
                guard let id = raw?.trimmingCharacters(in: .whitespacesAndNewlines), !id.isEmpty else { continue }
                let lower = id.lowercased()
                if lower.contains("embed") || lower.contains("minilm") || lower.contains("bge-") { continue }
                if seen.insert(lower).inserted { result.append(id) }
            }
        }
        return result
    }

    /// Model-list URLs to try for a (normalized) address, in order. A trailing `/chat/completions` is dropped; an
    /// address ending in `/models` is the list itself; one ending in `/v1` or `/openai` (OpenAI-style roots, e.g.
    /// Groq and Gemini) has a single candidate; anything else is a bare server (OpenAI, then Ollama's own list).
    static func modelEndpoints(for base: String) -> [String] {
        var clean = trimmingSlashes(base)
        if isOpenCodeGo(clean) { return [openCodeGoModelsURL] }
        if clean.lowercased().hasSuffix("/chat/completions") {
            clean = trimmingSlashes(String(clean.dropLast("/chat/completions".count)))
        } else if clean.lowercased().hasSuffix("/models") {
            return [clean]
        }
        if endsWithAPIRoot(clean) { return [clean + "/models"] }
        return [clean + "/v1/models", clean + "/models", clean + "/api/tags"]
    }

    /// The chat endpoint the probe posts to: the address itself when it already is one, `{base}/chat/completions`
    /// for an address ending in `/v1` or `/openai`, otherwise `{base}/v1/chat/completions` (the engine's own rule).
    static func chatEndpoint(for base: String) -> String {
        let clean = trimmingSlashes(base)
        if isOpenCodeGo(clean) { return openCodeGoChatURL }
        if clean.lowercased().hasSuffix("/chat/completions") { return clean }
        if endsWithAPIRoot(clean) { return clean + "/chat/completions" }
        return clean + "/v1/chat/completions"
    }

    /// Whether `url` is an OpenCode Go address: https, host `opencode.ai` (no port or credentials), no query or
    /// fragment, and one of the known paths. Same rule as the engine's `_is_opencode_go_url` and Windows
    /// `IsOpenCodeGoUrl`; a `/v1` proxy elsewhere is not one.
    public static func isOpenCodeGo(_ url: String) -> Bool {
        guard let c = URLComponents(string: url), c.scheme?.lowercased() == "https",
            c.host?.lowercased() == "opencode.ai", c.port == nil, c.user == nil, c.password == nil,
            (c.query ?? "").isEmpty, (c.fragment ?? "").isEmpty
        else { return false }
        var path = c.path
        while path.hasSuffix("/") { path.removeLast() }
        return openCodeGoPaths.contains(path)
    }

    /// The readable part of an error response: `HTTP <code>`, plus the gateway's explanation when the (first 8 KB of
    /// the) body is a JSON object with `error.message`, a string `error` or a top-level `message`. Whitespace is
    /// collapsed, the API key (when given) is redacted and the result is at most 1000 characters. HTML or any other
    /// non-JSON body gives just the status. Mirrors the engine's `_http_error_detail`.
    public static func httpErrorDetail(status: Int, body: Data, apiKey: String = "") -> String {
        var detail = "HTTP \(status)"
        if let payload = (try? JSONSerialization.jsonObject(with: body.prefix(8192))) as? [String: Any] {
            let error = payload["error"] ?? payload
            let message = (error as? [String: Any])?["message"] ?? error
            if let text = message as? String, !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                detail += ": " + text
            }
        }
        let key = apiKey.trimmingCharacters(in: .whitespacesAndNewlines)
        if !key.isEmpty { detail = detail.replacingOccurrences(of: key, with: "[redacted]") }
        detail = detail.split(whereSeparator: \.isWhitespace).joined(separator: " ")
        return String(detail.prefix(1000))
    }

    private static func endsWithAPIRoot(_ url: String) -> Bool {
        let lower = url.lowercased()
        return lower.hasSuffix("/v1") || lower.hasSuffix("/openai")
    }

    private static func trimmingSlashes(_ url: String) -> String {
        var url = url
        while url.hasSuffix("/") { url.removeLast() }
        return url
    }

    /// A request of the test: JSON in, JSON out, the key as a bearer token only when there is one.
    static func request(_ url: URL, method: String = "GET", apiKey: String, body: Data? = nil) -> URLRequest {
        var request = URLRequest(url: url, timeoutInterval: timeout)
        request.httpMethod = method
        request.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        if isOpenCodeGo(url.absoluteString) || url.absoluteString == openCodeGoModelsURL {
            request.setValue(openCodeSessionID, forHTTPHeaderField: "x-opencode-session")
        }
        let key = apiKey.trimmingCharacters(in: .whitespacesAndNewlines)
        if !key.isEmpty { request.setValue("Bearer \(key)", forHTTPHeaderField: "Authorization") }
        if let body {
            request.httpBody = body
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        }
        return request
    }

    /// The one-token chat request that shows a gateway without a model list is alive.
    static func probeBody(model: String) -> Data {
        let payload: [String: Any] = [
            "model": model,
            "messages": [["role": "user", "content": "hi"]],
            "max_tokens": 1,
            "stream": false,
        ]
        return (try? JSONSerialization.data(withJSONObject: payload, options: [.sortedKeys])) ?? Data()
    }

    /// "API anahtarı geçersiz veya yetkisiz (HTTP 401)." in the UI language (`language` overrides it).
    public static func unauthorizedMessage(status: Int, language: UILanguage? = nil) -> String {
        engineString("API anahtarı geçersiz veya yetkisiz (HTTP %lld).", language: language, status)
    }

    /// Why a key was not sent to a plain `http://` address (the engine's own wording).
    public static func insecureKeyMessage(language: UILanguage? = nil) -> String {
        engineString("API anahtarı şifrelenmemiş bağlantıyla (http) gönderilmez; adresi https:// ile girin.", language: language)
    }

    public enum ConnectionResult: Sendable, Equatable {
        /// The address is blank or can't form a URL.
        case invalidAddress
        /// The server refused the key (HTTP 401 or 403); the probe stopped there.
        case unauthorized(status: Int)
        /// A key would have gone over plain `http://` to a host outside the local network; nothing was sent.
        case insecureKeyTransport
        /// No endpoint answered; `reason` is the last error's description.
        case unreachable(reason: String)
        /// At least one endpoint answered. `models` can be empty (the server is up but lists nothing suitable, or
        /// only answered the chat probe).
        case reachable(host: String, latencyMS: Int, models: [String])
        /// The probe was cancelled (for example the Settings window closed); says nothing about the server.
        case cancelled

        public var models: [String] {
            if case .reachable(_, _, let models) = self { models } else { [] }
        }
    }

    /// Asks the server for its models (`modelEndpoints(for:)`, 8 s each, the key as a bearer token when given) and
    /// stops at the first that lists suitable models; a 401/403 stops at once. When no endpoint answered at all
    /// (gateways that only expose chat), a one-token chat request decides whether the server is reachable.
    /// `model` and the preset's first suggestion name the model of that request. `latencyMS` covers all attempts
    /// and is at least 1. With a key, a plain `http://` address outside the local network is refused before any
    /// request (`insecureKeyTransport`).
    public static func testConnection(
        rawURL: String, apiKey: String = "", model: String = "", presetID: String? = nil,
        fetch: Fetch = urlSessionFetch(), clock: ContinuousClock = ContinuousClock()
    ) async -> ConnectionResult {
        guard let base = normalizeBaseURL(rawURL), let host = URL(string: base)?.host() else {
            return .invalidAddress
        }
        if !apiKey.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty, isInsecureKeyDestination(base) {
            return .insecureKeyTransport
        }
        let started = clock.now
        var models: [String] = []
        var reachable = false
        var unauthorized: Int?
        var lastError: String?

        for endpoint in modelEndpoints(for: base) {
            guard let url = URL(string: endpoint) else { continue }
            do {
                let (body, status) = try await fetch(request(url, apiKey: apiKey))
                if status == 401 || status == 403 {
                    unauthorized = status
                    break
                }
                guard (200..<300).contains(status) else {
                    lastError = httpErrorDetail(status: status, body: body, apiKey: apiKey)
                    continue
                }
                reachable = true
                models = parseSuitableModels(body)
                if !models.isEmpty { break }
            } catch {
                if Task.isCancelled { break }
                lastError = failureReason(error)
            }
        }

        if !reachable, unauthorized == nil, !Task.isCancelled, let url = URL(string: chatEndpoint(for: base)) {
            let named = model.trimmingCharacters(in: .whitespacesAndNewlines)
            let probeModel = named.isEmpty
                ? (TranslationProviderPreset.preset(id: presetID).suggestedModels.first ?? fallbackProbeModel)
                : named
            do {
                let body = probeBody(model: probeModel)
                let (reply, status) = try await fetch(request(url, method: "POST", apiKey: apiKey, body: body))
                if status == 401 || status == 403 {
                    unauthorized = status
                } else if (200..<300).contains(status) {
                    reachable = true
                } else {
                    lastError = httpErrorDetail(status: status, body: reply, apiKey: apiKey)
                }
            } catch {
                if !Task.isCancelled { lastError = failureReason(error) }
            }
        }

        if Task.isCancelled { return .cancelled }
        if let unauthorized { return .unauthorized(status: unauthorized) }
        guard reachable else { return .unreachable(reason: lastError ?? engineString("Zaman aşımı")) }
        let elapsed = clock.now - started
        let ms = Int(elapsed.components.seconds * 1000 + elapsed.components.attoseconds / 1_000_000_000_000_000)
        return .reachable(host: host, latencyMS: max(1, ms), models: models)
    }

    /// What the user is told about a failed request: the system's description, except for a timeout (the commonest
    /// failure when the address is wrong), whose text follows the app's language.
    private static func failureReason(_ error: any Error) -> String {
        (error as? URLError)?.code == .timedOut ? engineString("Zaman aşımı") : error.localizedDescription
    }

    /// The session every default `Fetch` shares: ephemeral (no cache, cookies or credential storage, so a key is never
    /// kept by the session) and created once, because a `URLSession` holds connections and threads until it is
    /// invalidated and the settings window builds a `Fetch` per view model.
    static let sharedSession = URLSession(configuration: .ephemeral)

    /// A `Fetch` over `URLSession`: the shared ephemeral session unless one is given (tests pass a stubbed one, which
    /// the caller owns). A redirect to another host does not take the key with it.
    public static func urlSessionFetch(session: URLSession? = nil) -> Fetch {
        let session = session ?? sharedSession
        return { request in
            let (data, response) = try await session.data(for: request, delegate: RedirectKeyGuard())
            guard let http = response as? HTTPURLResponse else { throw URLError(.badServerResponse) }
            return (data, http.statusCode)
        }
    }
}

/// Takes the key off a redirected request (`ExternalLLMServer.redirected`).
private final class RedirectKeyGuard: NSObject, URLSessionTaskDelegate {
    func urlSession(
        _ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest
    ) async -> URLRequest? {
        ExternalLLMServer.redirected(request, from: task.originalRequest?.url)
    }
}
