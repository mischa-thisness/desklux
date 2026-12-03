import CryptoKit
import Darwin
import Foundation

// MARK: - Embedded AI Agent & Model Context Protocol (MCP) Server for macOS DeskLux.app (127.0.0.1:18432)
// Exact 1:1 parity with Windows DeskLuxWin DeskLuxAgentServer.cs:
//   - POST/GET/DELETE /mcp (Streamable HTTP MCP JSON-RPC 2.0: 10 tools, 4 resources, 3 prompts, structuredContent)
//   - GET  /api/v1/{status|displays|calibration|config|diagnostics|events} (REST + live SSE stream)
//   - POST /api/v1/{tool/<name>|brightness|preset|power|calibration|peers|sync|schedule|config}
//   - GET  /openapi.json (OpenAPI 3.1.0 schema)
//   - GET  /.well-known/agent.json (machine-readable agent discovery manifest)
// Uses Darwin POSIX TCP sockets directly to avoid libnetwork/NECP unified log spam.

private final class AsyncResultBox<T>: @unchecked Sendable {
    var value: T?
}

/// Per-source back-off after repeated wrong API tokens (same rules as AuthThrottle in DeskLuxWin and
/// desklux_mcp.py). Only requests that present a token that does not match are counted. After
/// `freeFailures` misses a source is refused for 1, 2, 4 ... up to `maxBlockSeconds` seconds, even with
/// the right token; a successful request clears its record.
final class AuthThrottle: @unchecked Sendable {
    static let freeFailures = 5
    static let maxBlockSeconds = 60.0
    static let forgetAfterSeconds = 900.0
    private static let maxTracked = 4096

    private struct Entry {
        var failures = 0
        var blockedUntil = Date.distantPast
        var lastFailure = Date.distantPast
    }

    private let clock: () -> Date
    private let lock = NSLock()
    private var entries: [String: Entry] = [:]

    init(clock: @escaping () -> Date = { Date() }) {
        self.clock = clock
    }

    /// Whole seconds the source must still wait (0 when it may try).
    func retryAfter(_ source: String) -> Int {
        let now = clock()
        return lock.withLock {
            guard let e = entries[source], e.blockedUntil > now else { return 0 }
            return max(1, Int(e.blockedUntil.timeIntervalSince(now).rounded(.up)))
        }
    }

    func recordFailure(_ source: String) {
        let now = clock()
        lock.withLock {
            var e = entries[source] ?? Entry()
            if now.timeIntervalSince(e.lastFailure) > Self.forgetAfterSeconds { e = Entry() }
            e.failures += 1
            e.lastFailure = now
            let over = e.failures - Self.freeFailures
            if over >= 0 {
                e.blockedUntil = now.addingTimeInterval(min(Self.maxBlockSeconds, pow(2.0, Double(min(over, 16)))))
            }
            entries[source] = e
            if entries.count > Self.maxTracked {
                entries = entries.filter { $0.key == source || $0.value.blockedUntil > now }
            }
        }
    }

    func recordSuccess(_ source: String) {
        lock.withLock { _ = entries.removeValue(forKey: source) }
    }
}

/// Who is calling the agent API: transport (http, rest), client address, token label and scopes.
struct AgentCaller: Sendable {
    let transport: String
    let client: String
    let label: String
    let scopes: Set<String>
}

/// The caller and tool call running on the current task (read by the confirmation prompt).
struct AgentCallContext: Sendable {
    let caller: AgentCaller
    let tool: String
    let action: String
}

/// A sensitive agent action waiting for the user's click in the menu bar app.
struct AgentConfirmRequest: Sendable {
    let reason: String
    let summary: String
    let tool: String
    let action: String
    let transport: String
    let client: String
    let token: String
    let timeoutSeconds: Int

    /// Text shown to the user.
    var message: String {
        "\(summary)\n\nRequested by token '\(token)' from \(client) (\(transport), \(tool) \(action)).\n" +
            "Deny is chosen automatically after \(timeoutSeconds) seconds."
    }
}

/// Scoped agent tokens, the audit trail of mutating tool calls and the confirmation rules. Same rules as
/// AgentAccess in DeskLuxWin and mcp/desklux_mcp.py (see README "Agent access control"):
/// - agentRemoteToken is the owner token ("default", scope admin). agentTokens adds named tokens with scopes
///   read, brightness, power, admin. Every authenticated caller may read; brightness/power/admin add write
///   rights and admin covers all. Entries with a bad or reserved label, a token shorter than
///   `DeskLuxAgentServer.minRemoteTokenLength` or an unknown scope are ignored (fail closed).
/// - Every call that needs more than read is appended to agent-audit.jsonl next to config.json (one JSON
///   object per line, rotated to .1 at `auditLogMaxBytes`) and sent to SSE subscribers as "agent_activity".
/// - With agentConfirmSensitive (default true) a peer change and a config push wait for a click in the menu
///   bar app; no answer within `confirmTimeoutSeconds` means deny.
enum AgentAccess {
    static let scopes = ["read", "brightness", "power", "admin"]
    static let adminScopes: Set<String> = ["admin"]
    static let reservedLabels: Set<String> = ["default", "stdio", "loopback"]
    static let auditLogName = "agent-audit.jsonl"
    static let auditLogVersion = 1
    static let auditLogMaxBytes = 1_048_576
    static let confirmTimeoutSeconds = 30

    // (default action, actions that only read, scope every other action needs) per tool.
    private static let toolScopes: [String: (defaultAction: String, readActions: [String], writeScope: String)] = [
        "desklux_status": ("get", ["*"], "read"),
        "desklux_diagnostics": ("run", ["*"], "read"),
        "desklux_brightness": ("get", ["get"], "brightness"),
        "desklux_preset": ("apply", ["list"], "brightness"),
        "desklux_display_power": ("status", ["status"], "power"),
        "desklux_calibration": ("get", ["get"], "admin"),
        "desklux_peers": ("list", ["list", "ping"], "admin"),
        "desklux_sync": ("trigger_sync", [], "brightness"),
        "desklux_schedule": ("get", ["get"], "brightness"),
        "desklux_config": ("get", ["get"], "admin"),
    ]

    /// (action, required scope) of a tool call. Unknown tools need admin.
    static func classifyToolCall(_ name: String, _ args: [String: Any]) -> (action: String, scope: String) {
        // Read the action exactly as the handlers do (strArg, then lowercased, no trimming): a value such as
        // "list " must not count as a read here and then fall through to a write in the handler.
        let raw: String? = args["action"].flatMap { ($0 as? String) ?? ($0 as? NSNumber)?.stringValue }
        guard let entry = toolScopes[name] else { return (raw ?? "", "admin") }
        let action = (raw ?? entry.defaultAction).lowercased()
        if entry.readActions.contains("*") || entry.readActions.contains(action) { return (action, "read") }
        if name == "desklux_sync" && action == "push_config" { return (action, "admin") }
        return (action, entry.writeScope)
    }

    static func scopeGranted(_ scopes: Set<String>, _ required: String) -> Bool {
        required == "read" || scopes.contains("admin") || scopes.contains(required)
    }

    /// A caller-supplied value (tool name, action) as it may appear in the audit log: printable ASCII only
    /// and at most `limit` characters, so it cannot forge extra lines in the activity view.
    static func auditText(_ value: String, limit: Int = 64) -> String {
        var out = String.UnicodeScalarView()
        for s in value.unicodeScalars where s.value >= 0x20 && s.value <= 0x7E {
            if out.count >= limit { break }
            out.append(s)
        }
        return String(out)
    }

    static func isValidLabel(_ label: String) -> Bool {
        guard (1...64).contains(label.unicodeScalars.count) else { return false }
        return label.unicodeScalars.allSatisfy { s in
            (s >= "A" && s <= "Z") || (s >= "a" && s <= "z") || (s >= "0" && s <= "9") || s == "." || s == "_" || s == "-"
        }
    }

    /// Usable entries of agentTokens; malformed ones are skipped.
    static func namedTokens(_ cfg: DeskLuxConfig) -> [(label: String, token: String, scopes: Set<String>)] {
        var result: [(label: String, token: String, scopes: Set<String>)] = []
        for entry in cfg.agentTokens {
            let label = entry.label.trimmingCharacters(in: .whitespacesAndNewlines)
            let token = entry.token.trimmingCharacters(in: .whitespacesAndNewlines)
            guard isValidLabel(label), !reservedLabels.contains(label.lowercased()) else { continue }
            guard token.count >= DeskLuxAgentServer.minRemoteTokenLength, !entry.scopes.isEmpty else { continue }
            let clean = entry.scopes.map { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }
            guard clean.allSatisfy({ scopes.contains($0) }) else { continue }
            result.append((label, token, Set(clean)))
        }
        return result
    }

    /// (label, scopes) for a presented token: the owner token first, then agentTokens; nil when none
    /// matches. Every candidate is compared in constant time.
    static func matchToken(_ token: String?, cfg: DeskLuxConfig) -> (label: String, scopes: Set<String>)? {
        let presented = token?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        guard !presented.isEmpty else { return nil }
        var found: (label: String, scopes: Set<String>)?
        let owner = cfg.effectiveRemoteToken()
        if !owner.isEmpty && DeskLuxAgentServer.constantTimeEquals(presented, owner) {
            found = ("default", adminScopes)
        }
        for candidate in namedTokens(cfg) {
            if DeskLuxAgentServer.constantTimeEquals(presented, candidate.token) && found == nil {
                found = (candidate.label, candidate.scopes)
            }
        }
        return found
    }

    static var auditLogURL: URL {
        DeskLuxConfig.configDir.appendingPathComponent(auditLogName, isDirectory: false)
    }

    static func auditTimestamp() -> String {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        f.timeZone = TimeZone(identifier: "UTC")
        return f.string(from: Date())
    }

    private static let auditLock = NSLock()

    /// Appends one JSON line (file mode 0600), rotating the log to .1 first when it would pass
    /// `auditLogMaxBytes`. Never throws: an unwritable log must not break the tool call.
    static func appendAuditEntry(_ entry: [String: Any]) {
        guard let json = try? JSONSerialization.data(withJSONObject: entry, options: [.sortedKeys, .withoutEscapingSlashes]) else { return }
        var line = json
        line.append(0x0A)
        let url = auditLogURL
        let fm = FileManager.default
        auditLock.withLock {
            do {
                try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
                let size = ((try? fm.attributesOfItem(atPath: url.path))?[.size] as? NSNumber)?.intValue ?? 0
                if size > 0 && size + line.count > auditLogMaxBytes {
                    let rotated = url.path + ".1"
                    try? fm.removeItem(atPath: rotated)
                    try fm.moveItem(atPath: url.path, toPath: rotated)
                }
                if !fm.fileExists(atPath: url.path) {
                    _ = fm.createFile(atPath: url.path, contents: nil, attributes: [.posixPermissions: 0o600])
                }
                let handle = try FileHandle(forWritingTo: url)
                defer { try? handle.close() }
                _ = try handle.seekToEnd()
                try handle.write(contentsOf: line)
            } catch {
                NSLog("DeskLux: agent audit log not written: \(error.localizedDescription)")
            }
        }
    }

    /// The newest audit entries (oldest first), at most `limit`, from the log and its rotated copy.
    static func readAuditEntries(limit: Int = 20) -> [[String: Any]] {
        guard limit > 0 else { return [] }
        var lines: [Substring] = []
        for path in [auditLogURL.path, auditLogURL.path + ".1"] {
            guard let text = try? String(contentsOfFile: path, encoding: .utf8) else { continue }
            lines.insert(contentsOf: text.split(separator: "\n"), at: 0)
            if lines.count >= limit { break }
        }
        return lines.suffix(limit).compactMap { line in
            (try? JSONSerialization.jsonObject(with: Data(line.utf8))) as? [String: Any]
        }
    }

    /// One audit line per entry for the menu ("time  token@client  tool action  outcome").
    static func formatAuditEntries(_ entries: [[String: Any]]) -> String {
        let parser = ISO8601DateFormatter()
        parser.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        let printer = DateFormatter()
        printer.dateFormat = "yyyy-MM-dd HH:mm:ss"
        var out = ""
        for e in entries {
            func str(_ key: String) -> String { e[key] as? String ?? "" }
            var ts = str("ts")
            if let date = parser.date(from: ts) { ts = printer.string(from: date) }
            let outcome = str("outcome")
            let error = str("error")
            out += "\(ts)  \(str("token"))@\(str("client"))  \(str("tool").replacingOccurrences(of: "desklux_", with: "")) \(str("action"))  \(outcome)"
            if outcome != "ok" && !error.isEmpty { out += " (\(error))" }
            out += "\n"
        }
        return out
    }

    static func confirmationError(_ code: String, reason: String) -> [String: Any] {
        let hint: String
        switch code {
        case "confirmation_denied":
            hint = "The user declined this action in the DeskLux app."
        case "confirmation_timeout":
            hint = "Nobody confirmed this action in the DeskLux app within \(confirmTimeoutSeconds) seconds, so it was refused."
        case "confirmation_busy":
            hint = "Another agent action is waiting for the user's confirmation; try again later."
        default:
            hint = "This action needs a click in the DeskLux app, and no app window is available to ask. " +
                "The user can set agentConfirmSensitive=false in config.json to allow it without confirmation."
        }
        return ["ok": false, "error": code, "confirmation_required": reason, "hint": hint]
    }
}

/// Resumes a confirmation wait exactly once (answer or timeout, whichever comes first).
private final class ConfirmResume: @unchecked Sendable {
    private let lock = NSLock()
    private var continuation: CheckedContinuation<String, Never>?

    init(_ continuation: CheckedContinuation<String, Never>) { self.continuation = continuation }

    func resume(_ outcome: String) {
        let c = lock.withLock { () -> CheckedContinuation<String, Never>? in
            let c = continuation
            continuation = nil
            return c
        }
        c?.resume(returning: outcome)
    }
}

/// Network identifiers in agent-facing output. The MCP client may be a hosted model, so peer URLs,
/// tailnet names and LAN / tailnet IP addresses are replaced with `placeholder` in every tool result,
/// resource, REST response and SSE event unless config.json sets `agentShowNetworkDetails: true`.
/// Loopback stays visible; peer names and localName are labels the user chooses and stay visible.
/// Same rules as `redact_network` in mcp/desklux_mcp.py and NetworkRedaction.cs; vectors in
/// spec/contracts/network-redaction.json.
enum NetworkRedaction {
    static let placeholder = "<redacted>"
    /// Keys whose whole non-loopback value is replaced (this also covers IPv6 tailnet addresses).
    static let addressKeys: Set<String> = ["tailscaleip", "tailscale_ip", "sonosip", "sonos_ip", "agentbindaddress", "bind_address"]

    private static let urlRegex = try? NSRegularExpression(
        pattern: #"\b([a-z][a-z0-9+.\-]*://)([^/?#\s"'<>@]*@)?(\[[^\]/]*\]|[^/:?#\s"'<>\[\]@]+)"#,
        options: [.caseInsensitive])
    private static let tailnetRegex = try? NSRegularExpression(
        pattern: #"(?<![a-z0-9.\-])[a-z0-9\-]+(?:\.[a-z0-9\-]+)*\.ts\.net\b"#,
        options: [.caseInsensitive])
    private static let ipv4Regex = try? NSRegularExpression(
        pattern: #"(?<![0-9.])(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])(?:\.(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])){3}(?!\.?[0-9])"#)

    static func shouldRedact() -> Bool { !DeskLuxConfig.load().agentShowNetworkDetails }

    static func isLocalHost(_ host: String) -> Bool {
        var h = host.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        while h.hasSuffix(".") { h.removeLast() }
        if h.count >= 2, h.hasPrefix("["), h.hasSuffix("]") { h = String(h.dropFirst().dropLast()) }
        return h == "localhost" || h == "::1" || h == "0.0.0.0" || h == "::" || h.hasPrefix("127.")
    }

    private static func replaceMatches(_ regex: NSRegularExpression?, in text: String,
                                       _ transform: (NSTextCheckingResult, NSString) -> String) -> String {
        guard let regex else { return text }
        let ns = text as NSString
        var out = ""
        var last = 0
        for m in regex.matches(in: text, range: NSRange(location: 0, length: ns.length)) {
            out += ns.substring(with: NSRange(location: last, length: m.range.location - last))
            out += transform(m, ns)
            last = m.range.location + m.range.length
        }
        out += ns.substring(from: last)
        return out
    }

    /// Replaces non-loopback URL hosts (and their userinfo), *.ts.net names and IPv4 addresses inside text.
    static func redactText(_ text: String) -> String {
        if text.isEmpty { return text }
        var s = replaceMatches(urlRegex, in: text) { m, ns in
            let host = ns.substring(with: m.range(at: 3))
            return isLocalHost(host) ? ns.substring(with: m.range) : ns.substring(with: m.range(at: 1)) + placeholder
        }
        s = replaceMatches(tailnetRegex, in: s) { _, _ in placeholder }
        s = replaceMatches(ipv4Regex, in: s) { m, ns in
            let ip = ns.substring(with: m.range)
            return isLocalHost(ip) ? ip : placeholder
        }
        return s
    }

    /// Copy of `value` with network identifiers redacted at any depth.
    static func redact(_ value: Any) -> Any {
        if let d = value as? [String: Any] {
            var out: [String: Any] = [:]
            for (k, v) in d {
                if addressKeys.contains(k.lowercased()), let s = v as? String,
                   !s.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty, !isLocalHost(s) {
                    out[k] = placeholder
                } else {
                    out[k] = redact(v)
                }
            }
            return out
        }
        if let a = value as? [Any] { return a.map { redact($0) } }
        if let s = value as? String { return redactText(s) }
        return value
    }
}

/// Asks the user to allow a sensitive agent action; call the completion with true to allow.
typealias AgentConfirmHandler = @Sendable (AgentConfirmRequest, @escaping @Sendable (Bool) -> Void) -> Void

final class DeskLuxAgentServer: @unchecked Sendable {
    static let serverVersion = "1.3.0"
    static let supportedProtocols: Set<String> = [
        "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25", "2026-01-26"
    ]

    private let coordinator: DeskLuxCoordinator
    private let onStateChanged: (@Sendable () -> Void)?
    private let sessionId = "deskluxapp-" + UUID().uuidString.prefix(12).lowercased()

    private let stateLock = NSLock()
    private var listenFD: Int32 = -1
    private var running = false
    private var listenError: String?
    static let bindRetrySeconds = 30.0

    /// Why the listener could not be opened (nil while listening). serveLoop retries every
    /// `bindRetrySeconds` and calls onStateChanged when this changes, so the menu bar can show it.
    var bindError: String? { stateLock.withLock { listenError } }
    private(set) var port: UInt16 = 18432
    // SSE client sockets. The list is guarded by stateLock, but every send to and every close of an
    // SSE socket runs on sseQueue, and a socket is closed only by the sseQueue block that takes it out
    // of the list. So each fd has one owner and is closed exactly once, never after its number may
    // have been reused. One timer pings all clients instead of a sleeping thread per client.
    private var sseClients: [Int32] = []
    private let sseQueue = DispatchQueue(label: "us.thisness.desklux.agent.sse", qos: .utility)
    private var sseKeepAlive: DispatchSourceTimer?
    static let maxSseClients = 16
    static let sseKeepAliveSeconds = 20
    // Listener limits (same values in DeskLuxWin and desklux_mcp.py): concurrent requests, time a
    // client gets to send its request, and request header / body sizes. Requests run on a dedicated
    // queue, not the global one, and each holds one of `maxConnections` slots while it runs.
    static let maxConnections = 32
    static let requestReadTimeout = 10.0
    static let maxHeaderBytes = 65536
    static let maxRequestBytes = 262144
    private let connectionSlots = DispatchSemaphore(value: DeskLuxAgentServer.maxConnections)
    private let connectionQueue = DispatchQueue(label: "us.thisness.desklux.agent.connections",
                                                qos: .userInitiated, attributes: .concurrent)
    private var lastSseFingerprint: String = ""
    private let authThrottle = AuthThrottle()
    static let minRemoteTokenLength = 32

    /// Where to listen (IPv4 only on macOS). Remote mode (agentAllowRemote) needs an explicit IPv4
    /// agentBindAddress (e.g. the Tailscale address; "0.0.0.0" only when chosen on purpose) and an API
    /// token of at least `minRemoteTokenLength` characters; otherwise the listener stays on 127.0.0.1
    /// and the reason is returned.
    static func resolveBindAddress(_ cfg: DeskLuxConfig) -> (address: in_addr, problem: String?) {
        let loopback = in_addr(s_addr: UInt32(0x7F000001).bigEndian)
        guard cfg.agentAllowRemote else { return (loopback, nil) }
        let bind = cfg.agentBindAddress.trimmingCharacters(in: .whitespaces)
        guard !bind.isEmpty else { return (loopback, "remote_bind_address_missing") }
        if bind.lowercased() == "localhost" { return (loopback, nil) }
        var addr = in_addr()
        let parsed = inet_pton(AF_INET, bind, &addr) == 1
        if parsed && (UInt32(bigEndian: addr.s_addr) >> 24) == 127 { return (addr, nil) }
        guard cfg.effectiveRemoteToken().count >= minRemoteTokenLength else {
            return (loopback, "remote_token_too_short")
        }
        guard parsed else { return (loopback, "remote_bind_address_invalid") }
        return (addr, nil)
    }

    init(coordinator: DeskLuxCoordinator, onStateChanged: (@Sendable () -> Void)? = nil) {
        self.coordinator = coordinator
        self.onStateChanged = onStateChanged
        self.port = DeskLuxConfig.load().effectiveMcpPort()
    }

    func start() {
        stateLock.lock()
        if running {
            stateLock.unlock()
            return
        }
        running = true
        let timer = DispatchSource.makeTimerSource(queue: sseQueue)
        timer.schedule(deadline: .now() + .seconds(Self.sseKeepAliveSeconds),
                       repeating: .seconds(Self.sseKeepAliveSeconds), leeway: .seconds(2))
        timer.setEventHandler { [weak self] in
            self?.sendToSseClients(Data(": ping\n\n".utf8))
        }
        sseKeepAlive = timer
        stateLock.unlock()
        timer.resume()

        // First start: create the API token that every caller (loopback included) must send.
        DeskLuxConfig.ensureApiToken()

        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            self?.serveLoop()
        }
    }

    func stop() {
        stateLock.lock()
        running = false
        let lfd = listenFD
        listenFD = -1
        let timer = sseKeepAlive
        sseKeepAlive = nil
        stateLock.unlock()

        timer?.cancel()
        if lfd >= 0 {
            Darwin.shutdown(lfd, SHUT_RDWR)
            Darwin.close(lfd)
        }
        // SSE sockets are closed on sseQueue, their only owner.
        sseQueue.async {
            self.dropSseClients(self.stateLock.withLock { self.sseClients })
        }
    }

    // MARK: - Static Helpers

    static func constantTimeEquals(_ a: String, _ b: String) -> Bool {
        let ab = Array(a.utf8)
        let bb = Array(b.utf8)
        guard ab.count == bb.count, !ab.isEmpty else { return false }
        var diff: UInt8 = 0
        for i in 0..<ab.count { diff |= ab[i] ^ bb[i] }
        return diff == 0
    }

    /// The token is required from every caller, loopback included, unless agentRequireAuth is false
    /// (or DESKLUX_REQUIRE_TOKEN=0), which restores unauthenticated loopback access. Non-loopback
    /// callers always need it. `tokenValid` tells whether the caller proved it holds the token.
    static func authorizeRequest(isLoopback: Bool, token: String?, authHeaderPresent: Bool, cfg: DeskLuxConfig) -> (allowed: Bool, tokenValid: Bool) {
        let auth = authorizeCaller(isLoopback: isLoopback, token: token, authHeaderPresent: authHeaderPresent, cfg: cfg)
        return (auth.allowed, auth.tokenValid)
    }

    /// Like `authorizeRequest`, plus who the caller is: the owner token (agentRemoteToken) is "default" with
    /// full rights, a named agentTokens entry brings its label and scopes, and unauthenticated loopback (only
    /// with the auth opt-out) is "loopback" with full rights.
    static func authorizeCaller(isLoopback: Bool, token: String?, authHeaderPresent: Bool, cfg: DeskLuxConfig)
        -> (allowed: Bool, tokenValid: Bool, label: String, scopes: Set<String>) {
        let match = AgentAccess.matchToken(token, cfg: cfg)
        let valid = match != nil
        let label = match?.label ?? ""
        let scopes = match?.scopes ?? []
        if !isLoopback || cfg.isTokenAuthRequired() {
            return (valid, valid, label, scopes)
        }
        // Opt-out: a caller that presents a token while one is configured is still checked strictly.
        if authHeaderPresent && (!cfg.effectiveRemoteToken().isEmpty || !AgentAccess.namedTokens(cfg).isEmpty) {
            return (valid, valid, label, scopes)
        }
        return (true, false, "loopback", AgentAccess.adminScopes)
    }

    /// True for a browser request issued by another site (Sec-Fetch-Site other than none / same-origin).
    static func isBrowserCrossSite(_ secFetchSite: String?) -> Bool {
        guard let site = secFetchSite?.trimmingCharacters(in: .whitespaces).lowercased() else { return false }
        return site != "none" && site != "same-origin"
    }

    /// DNS-rebinding defence: a Host that is a DNS name other than localhost needs the API token.
    /// A rebinding page reaches the server under an attacker-controlled name and cannot send the token,
    /// while IP-literal and localhost Hosts cannot be rebound. Names used on purpose (e.g. behind
    /// `tailscale serve`) keep working because those callers authenticate.
    static func isHostAllowed(_ hostHeader: String?, tokenValid: Bool) -> Bool {
        guard let raw = hostHeader, !tokenValid else { return true }
        var h = raw.trimmingCharacters(in: .whitespaces).lowercased()
        if h.hasPrefix("[") {
            if let end = h.firstIndex(of: "]") {
                h = String(h[h.index(after: h.startIndex)..<end])
            }
        } else if h.filter({ $0 == ":" }).count == 1, let colon = h.firstIndex(of: ":") {
            h = String(h[..<colon])
        }
        while h.hasSuffix(".") { h.removeLast() }
        if h == "localhost" { return true }
        var v4 = in_addr()
        var v6 = in6_addr()
        // inet_pton accepts only dotted-quad IPv4 and standard IPv6 text, never shorthand like "0x7f.1".
        return inet_pton(AF_INET, h, &v4) == 1 || inet_pton(AF_INET6, h, &v6) == 1
    }

    // Server identity proof (GET /api/v1/server-proof?nonce=<hex>), answered without the token:
    // HMAC-SHA256(token, context + nonce + "|" + localIP + "|" + localPort), where localIP/localPort is
    // the address the server accepted that connection on. A stdio proxy checks the proof and that the
    // address is the one it connected to before it sends the token, so a program squatting on the
    // port cannot relay the check to the real server listening elsewhere (another address or port,
    // e.g. a Tailscale-only bind). Same format in DeskLuxWin and desklux_mcp.py.
    static let serverProofRoute = "api/v1/server-proof"
    static let serverProofContext = "desklux-server-proof-v2:"

    static func serverProof(token: String, nonce: String, localIP: String, localPort: Int) -> String {
        let message = "\(serverProofContext)\(nonce)|\(localIP)|\(localPort)"
        let mac = HMAC<SHA256>.authenticationCode(for: Data(message.utf8),
                                                  using: SymmetricKey(data: Data(token.utf8)))
        return mac.map { String(format: "%02x", $0) }.joined()
    }

    static func isValidProofNonce(_ nonce: String) -> Bool {
        (32...128).contains(nonce.utf8.count) && nonce.utf8.allSatisfy { (0x30...0x39).contains($0) || (0x61...0x66).contains($0) }
    }

    static func serverProofResponse(query: String, cfg: DeskLuxConfig, localIP: String?, localPort: Int) -> (status: Int, body: [String: Any]) {
        var nonce = ""
        for part in query.split(separator: "&") where part.hasPrefix("nonce=") {
            nonce = String(part.dropFirst("nonce=".count))
            break
        }
        guard isValidProofNonce(nonce) else {
            return (400, ["ok": false, "error": "invalid_nonce", "detail": "nonce must be 32-128 lowercase hex characters"])
        }
        let token = cfg.effectiveRemoteToken()
        guard !token.isEmpty else { return (503, ["ok": false, "error": "no_api_token"]) }
        guard let localIP else { return (500, ["ok": false, "error": "no_local_endpoint"]) }
        return (200, ["ok": true, "alg": "hmac-sha256", "local_ip": localIP, "local_port": localPort,
                      "proof": serverProof(token: token, nonce: nonce, localIP: localIP, localPort: localPort)])
    }

    /// IPv4 address and port the accepted socket `fd` is bound to (the listener is IPv4 only).
    static func localEndpoint(of fd: Int32) -> (ip: String, port: Int)? {
        var local = sockaddr_in()
        var localLen = socklen_t(MemoryLayout<sockaddr_in>.size)
        let rc = withUnsafeMutablePointer(to: &local) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.getsockname(fd, $0, &localLen)
            }
        }
        guard rc == 0, local.sin_family == sa_family_t(AF_INET) else { return nil }
        var addrCopy = local.sin_addr
        var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        guard let text = inet_ntop(AF_INET, &addrCopy, &ipBuf, socklen_t(INET_ADDRSTRLEN)) else { return nil }
        return (String(cString: text), Int(UInt16(bigEndian: local.sin_port)))
    }

    /// Content-Length of a request as (length, 0) or (0, HTTP error status). Repeated headers must agree,
    /// and the value must be plain digits no larger than `maxRequestBytes`.
    static func parseContentLength<S: Sequence>(_ headerLines: S) -> (length: Int, errorStatus: Int) where S.Element == String {
        var value: String?
        for line in headerLines where line.lowercased().hasPrefix("content-length:") {
            let v = line.dropFirst("content-length:".count).trimmingCharacters(in: .whitespaces)
            if let value, value != v { return (0, 400) }
            value = v
        }
        guard let value else { return (0, 0) }
        guard (1...12).contains(value.utf8.count), value.utf8.allSatisfy({ (0x30...0x39).contains($0) }),
              let length = Int(value) else { return (0, 400) }
        return length > maxRequestBytes ? (0, 413) : (length, 0)
    }

    static func formatMcpClientConfig(client: String = "http") -> String {
        let cfg = DeskLuxConfig.load()
        let p = cfg.effectiveMcpPort()
        let c = client.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()

        // HTTP clients must send the API token; one is generated (and saved to config.json) on first use.
        // The stdio runner (desklux_mcp.py) reads it from config.json itself.
        func httpServer(vscode: Bool) -> [String: Any] {
            var server: [String: Any] = ["url": "http://127.0.0.1:\(p)/mcp"]
            if vscode { server["type"] = "http" }
            let token = cfg.isTokenAuthRequired() ? DeskLuxConfig.ensureApiToken() : cfg.effectiveRemoteToken()
            if !token.isEmpty {
                server["headers"] = ["Authorization": "Bearer \(token)"]
            }
            return server
        }

        let obj: [String: Any]
        switch c {
        case "vscode":
            obj = ["servers": ["desklux": httpServer(vscode: true)]]
        case "stdio", "claude", "python":
            obj = [
                "mcpServers": [
                    "desklux": [
                        "command": "python3",
                        "args": ["mcp/desklux_mcp.py"],
                    ]
                ]
            ]
        default:
            obj = ["mcpServers": ["desklux": httpServer(vscode: false)]]
        }
        return encodeJSONString(obj, pretty: true)
    }

    // MARK: - POSIX TCP Loop

    /// Opens the listening socket, or returns why it cannot. SO_REUSEADDR on macOS only allows a quick
    /// restart over TIME_WAIT; it does not let a second socket bind a port that is already listening.
    private func openListener() -> (fd: Int32, port: UInt16, error: String?) {
        let cfg = DeskLuxConfig.load()
        let targetPort = cfg.effectiveMcpPort()
        let (bindAddr, bindProblem) = Self.resolveBindAddress(cfg)
        if let bindProblem {
            NSLog("DeskLux agent server: agentAllowRemote is set but remote mode stays off (%@); listening on 127.0.0.1 only.", bindProblem)
        }
        var addrText = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        var addrCopy = bindAddr
        let shownAddr = inet_ntop(AF_INET, &addrCopy, &addrText, socklen_t(INET_ADDRSTRLEN)).map { String(cString: $0) } ?? "?"

        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return (-1, targetPort, "cannot create a socket (errno \(errno))") }

        var yes: Int32 = 1
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = targetPort.bigEndian
        addr.sin_addr = bindAddr

        let bres = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bres == 0, Darwin.listen(fd, 16) == 0 else {
            let err = errno
            Darwin.close(fd)
            if err == EADDRINUSE {
                return (-1, targetPort, "port \(targetPort) on \(shownAddr) is in use by another program")
            }
            return (-1, targetPort, "cannot listen on \(shownAddr):\(targetPort) (\(String(cString: strerror(err))))")
        }
        return (fd, targetPort, nil)
    }

    private func serveLoop() {
        var reported: String?
        var fd: Int32 = -1
        while fd < 0 {
            guard stateLock.withLock({ running }) else { return }
            let opened = openListener()
            if let error = opened.error {
                stateLock.withLock { listenError = error }
                if error != reported {
                    NSLog("DeskLux agent server: %@; retrying every %.0f s.", error, Self.bindRetrySeconds)
                    reported = error
                    onStateChanged?()
                }
                Thread.sleep(forTimeInterval: Self.bindRetrySeconds)
                continue
            }
            fd = opened.fd
            let stillRunning = stateLock.withLock { () -> Bool in
                guard running else { return false }
                listenFD = opened.fd
                port = opened.port
                listenError = nil
                return true
            }
            guard stillRunning else {
                Darwin.close(opened.fd)
                return
            }
            if reported != nil { onStateChanged?() }
        }

        var acceptFailures = 0
        while stateLock.withLock({ running }) {
            var cli = sockaddr_in()
            var cliLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let cfd = withUnsafeMutablePointer(to: &cli) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.accept(fd, $0, &cliLen)
                }
            }
            if cfd < 0 {
                let err = errno
                if err == EINTR || err == ECONNABORTED { continue }
                // Persistent failures (for example EMFILE when out of descriptors) must not spin a core.
                acceptFailures += 1
                usleep(useconds_t(min(1_000_000, 10_000 << min(acceptFailures, 7))))
                continue
            }
            acceptFailures = 0

            // At most maxConnections requests are handled at once; the rest are told to retry.
            guard connectionSlots.wait(timeout: .now()) == .success else {
                var busyTv = timeval(tv_sec: 1, tv_usec: 0)
                _ = Darwin.setsockopt(cfd, SOL_SOCKET, SO_SNDTIMEO, &busyTv, socklen_t(MemoryLayout<timeval>.size))
                var busyNoSig: Int32 = 1
                _ = Darwin.setsockopt(cfd, SOL_SOCKET, SO_NOSIGPIPE, &busyNoSig, socklen_t(MemoryLayout<Int32>.size))
                sendHTTP(cfd, status: 503, contentType: "application/json",
                         body: Data("{\"ok\":false,\"error\":\"server_busy\"}".utf8),
                         extraHeaders: ["Retry-After": "1"])
                Darwin.close(cfd)
                continue
            }

            var noSig: Int32 = 1
            _ = Darwin.setsockopt(cfd, SOL_SOCKET, SO_NOSIGPIPE, &noSig, socklen_t(MemoryLayout<Int32>.size))
            var tv = timeval(tv_sec: 10, tv_usec: 0)
            _ = Darwin.setsockopt(cfd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
            _ = Darwin.setsockopt(cfd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

            var addrCopy = cli.sin_addr
            var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            let remoteIP = inet_ntop(AF_INET, &addrCopy, &ipBuf, socklen_t(INET_ADDRSTRLEN)).map { String(cString: $0) } ?? ""
            let isLoopback = (remoteIP == "127.0.0.1")

            connectionQueue.async {
                defer { self.connectionSlots.signal() }
                self.handleClient(cfd, isLoopback: isLoopback, remoteIP: remoteIP)
            }
        }
    }

    private func sendAll(_ fd: Int32, _ data: Data) -> Bool {
        data.withUnsafeBytes { raw in
            guard let base = raw.baseAddress else { return false }
            var sent = 0
            while sent < data.count {
                let n = Darwin.send(fd, base.advanced(by: sent), data.count - sent, 0)
                if n <= 0 { return false }
                sent += n
            }
            return true
        }
    }

    private func sendHTTP(
        _ fd: Int32,
        status: Int,
        contentType: String,
        body: Data,
        extraHeaders: [String: String] = [:],
        headOnly: Bool = false
    ) {
        let reason: String
        switch status {
        case 200: reason = "OK"
        case 202: reason = "Accepted"
        case 204: reason = "No Content"
        case 400: reason = "Bad Request"
        case 401: reason = "Unauthorized"
        case 403: reason = "Forbidden"
        case 404: reason = "Not Found"
        case 405: reason = "Method Not Allowed"
        case 408: reason = "Request Timeout"
        case 413: reason = "Content Too Large"
        case 429: reason = "Too Many Requests"
        case 431: reason = "Request Header Fields Too Large"
        case 500: reason = "Internal Server Error"
        case 503: reason = "Service Unavailable"
        default: reason = "OK"
        }
        var hdr = "HTTP/1.1 \(status) \(reason)\r\n"
        if !contentType.isEmpty {
            hdr += "Content-Type: \(contentType); charset=utf-8\r\n"
        }
        hdr += "Cache-Control: no-store\r\n"
        hdr += "X-Content-Type-Options: nosniff\r\n"
        for (k, v) in extraHeaders {
            hdr += "\(k): \(v)\r\n"
        }
        hdr += "Content-Length: \(body.count)\r\nConnection: close\r\n\r\n"
        _ = sendAll(fd, Data(hdr.utf8))
        if !headOnly && !body.isEmpty {
            _ = sendAll(fd, body)
        }
    }

    func broadcastSseStatus(force: Bool = false) {
        let hasClients = stateLock.withLock { !sseClients.isEmpty }
        guard hasClients else { return }
        let cfg = DeskLuxConfig.load()
        let fp = "\(Int(cfg.targetNits.rounded()))|\(cfg.lockToSwiftMax)|\(cfg.syncPeer)|\(cfg.followLaptopKeys)|\(cfg.primarySource)"
        let shouldSend = stateLock.withLock { () -> Bool in
            if !force && fp == lastSseFingerprint { return false }
            lastSseFingerprint = fp
            return true
        }
        guard shouldSend else { return }
        broadcastSseEvent("status", jsonData: buildSseStatusJSON())
    }

    private func broadcastSseEvent(_ eventName: String, jsonData: String) {
        let cleaned = Self.forAgentJSON(jsonData, pretty: false).replacingOccurrences(of: "\r", with: "").replacingOccurrences(of: "\n", with: " ")
        let frame = Data("event: \(eventName)\ndata: \(cleaned)\n\n".utf8)
        // Off the caller's thread (often the main thread): a slow reader must not stall the UI.
        sseQueue.async { [weak self] in
            self?.sendToSseClients(frame)
        }
    }

    /// Runs on sseQueue. Sends one frame to every SSE client and drops the ones that fail.
    private func sendToSseClients(_ frame: Data) {
        dispatchPrecondition(condition: .onQueue(sseQueue))
        let fds = stateLock.withLock { sseClients }
        dropSseClients(fds.filter { !sendAll($0, frame) })
    }

    /// Runs on sseQueue, the only place that closes an SSE socket: removes those of `fds` that are
    /// still listed and closes exactly those, so a socket is never closed twice.
    private func dropSseClients(_ fds: [Int32]) {
        dispatchPrecondition(condition: .onQueue(sseQueue))
        guard !fds.isEmpty else { return }
        let owned = stateLock.withLock { () -> [Int32] in
            let listed = fds.filter { sseClients.contains($0) }
            sseClients.removeAll { listed.contains($0) }
            return listed
        }
        for fd in owned {
            Darwin.shutdown(fd, SHUT_RDWR)
            Darwin.close(fd)
        }
    }

    /// Hands an accepted SSE socket to sseQueue, which from now on owns it. Registration and the
    /// response head are sent in one sseQueue block, so no broadcast frame can precede the head.
    private func registerSseClient(_ fd: Int32, handshake: Data) {
        // A stalled reader must not hold up the other clients for long.
        var tv = timeval(tv_sec: 2, tv_usec: 0)
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        sseQueue.async {
            let accepted = self.stateLock.withLock { () -> Bool in
                guard self.running, self.sseClients.count < Self.maxSseClients else { return false }
                self.sseClients.append(fd)
                return true
            }
            guard accepted else {
                // Never listed, so this block is the socket's only owner.
                self.sendHTTP(fd, status: 503, contentType: "application/json",
                              body: Data("{\"ok\":false,\"error\":\"too_many_sse_clients\"}".utf8))
                Darwin.close(fd)
                return
            }
            if !self.sendAll(fd, handshake) {
                self.dropSseClients([fd])
            }
        }
    }

    private func buildSseStatusJSON() -> String {
        let cfg = DeskLuxConfig.load()
        let payload: [String: Any] = [
            "ts_utc": ISO8601DateFormatter().string(from: Date()),
            "platform": "macos",
            "version": Self.serverVersion,
            "local_host": cfg.resolveLocalHostName(),
            "peer_host": coordinator.legionBridge.currentPeerName,
            "target_nits": cfg.targetNits,
            "effective_max_nits": cfg.effectiveMaxNits,
            "lock_to_swift_max": cfg.lockToSwiftMax,
            "follow_laptop_keys": cfg.followLaptopKeys,
            "sync_peer": cfg.syncPeer,
            "primary_source": cfg.primarySource,
            "agent_safety": [
                "mcp_enabled": cfg.agentMcpEnabled,
                "min_nits": cfg.agentMinNits,
                "max_nits": cfg.agentMaxNits,
                "allow_display_power": cfg.agentAllowDisplayPower,
                "allow_lock": cfg.agentAllowLock,
                "allow_force": cfg.agentAllowForce,
            ],
        ]
        return Self.encodeJSONString(payload, pretty: false)
    }

    private func handleClient(_ fd: Int32, isLoopback: Bool, remoteIP: String) {
        var keepOpenForSSE = false
        defer {
            if !keepOpenForSSE {
                Darwin.close(fd)
            }
        }

        // The whole request must arrive within requestReadTimeout; SO_RCVTIMEO alone would let a
        // client that trickles one byte at a time hold this thread indefinitely.
        let deadline = Date().addingTimeInterval(Self.requestReadTimeout)
        func receive(_ buf: inout [UInt8], limit: Int = Int.max) -> Int? {
            let remaining = deadline.timeIntervalSinceNow
            guard remaining > 0 else { return nil }
            var tv = timeval(tv_sec: Int(remaining), tv_usec: Int32((remaining - remaining.rounded(.down)) * 1_000_000))
            _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
            let n = Darwin.recv(fd, &buf, min(buf.count, limit), 0)
            if n < 0 && (errno == EAGAIN || errno == EWOULDBLOCK) { return nil }
            return n
        }
        func sendError(_ status: Int, _ error: String) {
            sendHTTP(fd, status: status, contentType: "application/json",
                     body: Data("{\"ok\":false,\"error\":\"\(error)\"}".utf8))
        }

        // Headers first; the body is read only after the caller has authenticated on them.
        var raw = Data()
        var buf = [UInt8](repeating: 0, count: 8192)
        var headerEnd: Int?
        while headerEnd == nil {
            guard raw.count < Self.maxHeaderBytes else {
                sendError(431, "headers_too_large")
                return
            }
            guard let n = receive(&buf) else {
                sendError(408, "request_timeout")
                return
            }
            if n <= 0 { return }
            raw.append(buf, count: n)
            if let range = raw.range(of: Data("\r\n\r\n".utf8)) {
                headerEnd = range.lowerBound
            }
        }

        guard let he = headerEnd,
              let headerText = String(data: raw[..<he], encoding: .utf8) else { return }

        let lines = headerText.components(separatedBy: "\r\n")
        guard let reqLine = lines.first else { return }
        let parts = reqLine.split(separator: " ")
        guard parts.count >= 2 else { return }

        let method = String(parts[0]).uppercased()
        let rawPath = String(parts[1])
        let pathOnly = rawPath.split(separator: "?", maxSplits: 1).first.map(String.init) ?? rawPath
        let routeKey = pathOnly.trimmingCharacters(in: CharacterSet(charactersIn: "/")).lowercased()

        var hasOrigin = false
        var authHeaderPresent = false
        var token: String?
        var hostHeader: String?
        var secFetchSite: String?
        for ln in lines.dropFirst() {
            if ln.isEmpty { break }
            let low = ln.lowercased()
            if low.hasPrefix("origin:") {
                hasOrigin = true
            } else if low.hasPrefix("host:") {
                hostHeader = ln.dropFirst("host:".count).trimmingCharacters(in: .whitespaces)
            } else if low.hasPrefix("sec-fetch-site:") {
                secFetchSite = ln.dropFirst("sec-fetch-site:".count).trimmingCharacters(in: .whitespaces)
            } else if low.hasPrefix("authorization:") {
                authHeaderPresent = true
                let val = ln.dropFirst("authorization:".count).trimmingCharacters(in: .whitespaces)
                if val.lowercased().hasPrefix("bearer ") {
                    token = String(val.dropFirst(7)).trimmingCharacters(in: .whitespaces)
                }
            } else if low.hasPrefix("x-desklux-token:") {
                authHeaderPresent = true
                let val = ln.dropFirst("x-desklux-token:".count).trimmingCharacters(in: .whitespaces)
                if !val.isEmpty { token = String(val) }
            }
        }

        if hasOrigin {
            sendHTTP(fd, status: 403, contentType: "application/json",
                     body: Data("{\"ok\":false,\"error\":\"browser_origin_forbidden\"}".utf8),
                     headOnly: method == "HEAD")
            return
        }

        // Cross-site browser GETs (<img>, no-cors fetch) carry no Origin but do carry Sec-Fetch-Site.
        if Self.isBrowserCrossSite(secFetchSite) {
            sendHTTP(fd, status: 403, contentType: "application/json",
                     body: Data("{\"ok\":false,\"error\":\"browser_request_forbidden\"}".utf8),
                     headOnly: method == "HEAD")
            return
        }

        let cfg = DeskLuxConfig.load()

        // Answered without the token: it is how a client checks this server before sending it.
        if routeKey == Self.serverProofRoute && (method == "GET" || method == "HEAD") {
            let query = rawPath.split(separator: "?", maxSplits: 1).dropFirst().first.map(String.init) ?? ""
            let local = Self.localEndpoint(of: fd)
            let proof = Self.serverProofResponse(query: query, cfg: cfg, localIP: local?.ip, localPort: local?.port ?? 0)
            sendHTTP(fd, status: proof.status, contentType: "application/json",
                     body: Data(Self.encodeJSONString(proof.body, pretty: false).utf8),
                     headOnly: method == "HEAD")
            return
        }

        let wait = authThrottle.retryAfter(remoteIP)
        if wait > 0 {
            sendHTTP(fd, status: 429, contentType: "application/json",
                     body: Data("{\"ok\":false,\"error\":\"too_many_auth_failures\",\"retry_after\":\(wait)}".utf8),
                     extraHeaders: ["Retry-After": String(wait)],
                     headOnly: method == "HEAD")
            return
        }
        let auth = Self.authorizeCaller(isLoopback: isLoopback, token: token, authHeaderPresent: authHeaderPresent, cfg: cfg)
        if auth.tokenValid { authThrottle.recordSuccess(remoteIP) }
        guard auth.allowed else {
            if authHeaderPresent { authThrottle.recordFailure(remoteIP) }
            sendHTTP(fd, status: 401, contentType: "application/json",
                     body: Data("{\"ok\":false,\"error\":\"unauthorized\"}".utf8),
                     extraHeaders: ["WWW-Authenticate": "Bearer"],
                     headOnly: method == "HEAD")
            return
        }
        guard Self.isHostAllowed(hostHeader, tokenValid: auth.tokenValid) else {
            sendHTTP(fd, status: 403, contentType: "application/json",
                     body: Data("{\"ok\":false,\"error\":\"host_not_allowed\"}".utf8),
                     headOnly: method == "HEAD")
            return
        }

        // The body is read only now, after the caller authenticated on its headers.
        let (contentLength, lengthError) = Self.parseContentLength(lines.dropFirst())
        if lengthError != 0 {
            sendError(lengthError, lengthError == 413 ? "request_too_large" : "invalid_content_length")
            return
        }
        var reqBody = Data(raw[(he + 4)...].prefix(contentLength))
        while reqBody.count < contentLength {
            guard let n = receive(&buf, limit: contentLength - reqBody.count), n > 0 else { break }
            reqBody.append(buf, count: n)
        }

        if routeKey == "api/v1/events" && method == "GET" {
            guard cfg.agentMcpEnabled else {
                sendHTTP(fd, status: 503, contentType: "application/json",
                         body: Data("{\"ok\":false,\"error\":\"agent_mcp_disabled\"}".utf8))
                return
            }
            let hdr = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-cache, no-transform\r\nConnection: keep-alive\r\nX-Accel-Buffering: no\r\n\r\n"
            let initFrame = "event: status\ndata: \(Self.forAgentJSON(buildSseStatusJSON(), pretty: false))\n\n"
            // From here sseQueue owns the socket (it checks the client cap and closes it when done).
            keepOpenForSSE = true
            registerSseClient(fd, handshake: Data((hdr + initFrame).utf8))
            return
        }

        let body = reqBody
        let caller = AgentCaller(transport: routeKey == "mcp" ? "http" : "rest", client: remoteIP,
                                 label: auth.label, scopes: auth.scopes)
        let resp = runAsyncBlocking {
            await self.handleHTTP(method: method, routeKey: routeKey, body: body, cfg: cfg, caller: caller)
        }
        sendHTTP(fd, status: resp.status, contentType: resp.contentType, body: resp.body,
                 extraHeaders: resp.extraHeaders, headOnly: method == "HEAD")
    }

    private func runAsyncBlocking<T: Sendable>(_ work: @escaping @Sendable () async -> T) -> T {
        let box = AsyncResultBox<T>()
        let sema = DispatchSemaphore(value: 0)
        Task.detached {
            box.value = await work()
            sema.signal()
        }
        sema.wait()
        return box.value!
    }

    // MARK: - HTTP Dispatcher

    private func handleHTTP(
        method: String,
        routeKey: String,
        body: Data,
        cfg: DeskLuxConfig,
        caller: AgentCaller
    ) async -> (status: Int, contentType: String, body: Data, extraHeaders: [String: String]) {
        if routeKey == ".well-known/agent.json" {
            guard method == "GET" || method == "HEAD" else {
                return jsonResp(405, ["ok": false, "error": "method_not_allowed"])
            }
            return jsonResp(200, buildAgentManifest(cfg: cfg))
        }

        if routeKey == "openapi.json" {
            guard method == "GET" || method == "HEAD" else {
                return jsonResp(405, ["ok": false, "error": "method_not_allowed"])
            }
            return jsonResp(200, buildOpenApiSchema())
        }

        if let disabled = Self.agentDisabledPayload(cfg) {
            return jsonResp(503, disabled)
        }

        if routeKey == "mcp" {
            let extra = ["Mcp-Session-Id": sessionId]
            if method == "DELETE" { return (204, "", Data(), extra) }
            if method == "GET" {
                let info: [String: Any] = [
                    "name": "desklux",
                    "version": Self.serverVersion,
                    "platform": "macos",
                    "transport": "streamable-http",
                    "endpoint": "http://127.0.0.1:\(port)/mcp",
                    "events_sse": "http://127.0.0.1:\(port)/api/v1/events",
                    "openapi": "http://127.0.0.1:\(port)/openapi.json",
                    "agent_manifest": "http://127.0.0.1:\(port)/.well-known/agent.json",
                    "agent_min_nits": cfg.agentMinNits,
                    "agent_max_nits": cfg.agentMaxNits,
                ]
                return (200, "application/json", Self.encodeJSON(info, pretty: false), extra)
            }
            guard method == "POST" else {
                return (405, "application/json", Data("{\"ok\":false,\"error\":\"method_not_allowed\"}".utf8), extra)
            }
            return await handleMcpRpcHTTP(body: body, extraHeaders: extra, caller: caller)
        }

        if method == "GET" || method == "HEAD" {
            switch routeKey {
            case "api/v1/status":
                return jsonResp(200, Self.forAgent(await buildUnifiedStatus(refreshLive: true, includePeer: true)))
            case "api/v1/displays":
                return jsonResp(200, Self.forAgent(await buildDisplaysSnapshot(includePeer: true)))
            case "api/v1/calibration":
                return jsonResp(200, Self.forAgent(buildCalibrationSnapshot()))
            case "api/v1/config":
                return jsonResp(200, Self.forAgent(sanitizedConfigDict()))
            case "api/v1/diagnostics":
                let (_, diag) = await executeTool(name: "desklux_diagnostics", args: ["check_peer": true], caller: caller)
                return jsonResp(200, diag)
            default:
                break
            }
        }

        if method == "POST" {
            let mappedTool: String?
            switch routeKey {
            case "api/v1/brightness": mappedTool = "desklux_brightness"
            case "api/v1/preset": mappedTool = "desklux_preset"
            case "api/v1/power": mappedTool = "desklux_display_power"
            case "api/v1/calibration": mappedTool = "desklux_calibration"
            case "api/v1/peers": mappedTool = "desklux_peers"
            case "api/v1/sync": mappedTool = "desklux_sync"
            case "api/v1/schedule": mappedTool = "desklux_schedule"
            case "api/v1/config": mappedTool = "desklux_config"
            case "api/v1/diagnostics": mappedTool = "desklux_diagnostics"
            default:
                mappedTool = routeKey.hasPrefix("api/v1/tool/")
                    ? String(routeKey.dropFirst("api/v1/tool/".count))
                    : nil
            }
            if let toolName = mappedTool {
                var args: [String: Any] = [:]
                if !body.isEmpty {
                    guard let obj = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] else {
                        return jsonResp(400, ["ok": false, "error": "invalid_json"])
                    }
                    args = obj
                }
                let (ok, payload) = await executeTool(name: toolName, args: args, caller: caller)
                return jsonResp(ok ? 200 : 400, payload)
            }
        }

        return jsonResp(404, ["ok": false, "error": "not_found", "path": "/" + routeKey])
    }

    // MARK: - MCP JSON-RPC 2.0

    private func handleMcpRpcHTTP(body: Data, extraHeaders: [String: String], caller: AgentCaller) async -> (Int, String, Data, [String: String]) {
        guard !body.isEmpty,
              let req = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] else {
            return (400, "application/json", rpcErrorData(id: nil, code: -32700, message: "Parse error"), extraHeaders)
        }

        let method = req["method"] as? String ?? ""
        let id = req["id"]
        let params = req["params"] as? [String: Any] ?? [:]

        if id == nil || method.hasPrefix("notifications/") {
            return (202, "", Data(), extraHeaders)
        }

        switch method {
        case "initialize":
            let reqVer = params["protocolVersion"] as? String ?? "2025-11-25"
            let negotiated = Self.supportedProtocols.contains(reqVer) ? reqVer : "2025-11-25"
            let result: [String: Any] = [
                "protocolVersion": negotiated,
                "capabilities": [
                    "tools": ["listChanged": false],
                    "resources": ["subscribe": false, "listChanged": false],
                    "prompts": ["listChanged": false],
                ],
                "serverInfo": [
                    "name": "desklux",
                    "title": "DeskLux 3-Display Nits Brightness & Power Suite",
                    "version": Self.serverVersion,
                ],
                "instructions":
                    "Controls synchronized nits-calibrated brightness, calibration curves, presets, schedules, peer workstation sync, " +
                    "and keep-awake display power across macOS (BetterDisplay loopback TCP) and Windows (Peer Mesh). " +
                    "Call desklux_status first when luminance is unknown, and respect agent_min_nits/agent_max_nits safety guardrails.",
            ]
            return (200, "application/json", rpcResultData(id: id, result: result), extraHeaders)

        case "ping":
            return (200, "application/json", rpcResultData(id: id, result: [:]), extraHeaders)

        case "tools/list":
            return (200, "application/json", rpcResultData(id: id, result: ["tools": Self.toolsSpec]), extraHeaders)

        case "tools/call":
            let toolName = params["name"] as? String ?? ""
            let args = params["arguments"] as? [String: Any] ?? [:]
            let (ok, payload) = await executeTool(name: toolName, args: args, caller: caller)
            let prettyText = Self.encodeJSONString(payload, pretty: true)
            let result: [String: Any] = [
                "content": [["type": "text", "text": prettyText]],
                "structuredContent": payload,
                "isError": !ok,
            ]
            return (200, "application/json", rpcResultData(id: id, result: result), extraHeaders)

        case "resources/list":
            return (200, "application/json", rpcResultData(id: id, result: ["resources": Self.resourcesSpec]), extraHeaders)

        case "resources/read":
            let uri = params["uri"] as? String ?? ""
            if Self.agentDisabledPayload(DeskLuxConfig.load()) != nil {
                return (200, "application/json", rpcErrorData(id: id, code: -32000, message: "agent_mcp_disabled"), extraHeaders)
            }
            guard let text = await readResource(uri: uri) else {
                return (200, "application/json", rpcErrorData(id: id, code: -32602, message: "Unknown resource URI: \(uri)"), extraHeaders)
            }
            let result: [String: Any] = [
                "contents": [["uri": uri, "mimeType": "application/json", "text": text]]
            ]
            return (200, "application/json", rpcResultData(id: id, result: result), extraHeaders)

        case "prompts/list":
            return (200, "application/json", rpcResultData(id: id, result: ["prompts": Self.promptsSpec]), extraHeaders)

        case "prompts/get":
            let pname = params["name"] as? String ?? ""
            let pargs = params["arguments"] as? [String: Any] ?? [:]
            guard let prompt = Self.getPrompt(name: pname, args: pargs) else {
                return (200, "application/json", rpcErrorData(id: id, code: -32602, message: "Unknown prompt: \(pname)"), extraHeaders)
            }
            return (200, "application/json", rpcResultData(id: id, result: prompt), extraHeaders)

        default:
            return (200, "application/json", rpcErrorData(id: id, code: -32601, message: "Method not found: \(method)"), extraHeaders)
        }
    }

    // MARK: - 10 Real Read & Write Tools

    private func notifyMutated() {
        DistributedNotificationCenter.default().postNotificationName(
            DeskLuxNotifications.refresh,
            object: nil,
            userInfo: nil,
            deliverImmediately: true
        )
        onStateChanged?()
        broadcastSseStatus(force: true)
    }

    static let guardrailBoundsHint =
        "Stay within agent_min_nits..agent_max_nits. Only the user can widen these bounds or allow force=true " +
        "(agentAllowForce), by editing config.json; desklux_config cannot change them."

    private func checkNitsSafety(_ nits: Double, cfg: DeskLuxConfig, force: Bool) -> [String: Any]? {
        // force bypasses the bounds only when the user opted in by hand (agentAllowForce in config.json);
        // desklux_config cannot change that key or the bounds themselves.
        if force && cfg.agentAllowForce { return nil }
        if !nits.isFinite || nits < cfg.agentMinNits || nits > cfg.agentMaxNits {
            return [
                "ok": false,
                "error": "nits_out_of_agent_bounds",
                "requested_nits": nits,
                "agent_min_nits": cfg.agentMinNits,
                "agent_max_nits": cfg.agentMaxNits,
                "force_ignored": force,
                "hint": Self.guardrailBoundsHint,
            ]
        }
        return nil
    }

    static let agentCurveMaxDeviation = 25.0
    static let curveChangeHint =
        "Agents may adjust calibration curves in small steps only. Larger changes must be made by the user in the DeskLux app or in config.json."

    /// Error payload when an agent-submitted calibration curve is unsafe, otherwise nil. Raw values must not
    /// decrease as nits increase; unless agentAllowForce is set, every point stays within agentCurveMaxDeviation
    /// raw points of the stored curve and the raw output at agentMaxNits stays within that distance of the
    /// factory curve, so a curve rewrite cannot lift the nits ceiling. Mirrors ValidateAgentCurve in C#.
    static func validateAgentCurve(_ next: [[Double]], stored: [[Double]], factory: [[Double]], maxNits: Double, allowForce: Bool) -> [String: Any]? {
        let pts = next.filter { $0.count >= 2 }.sorted { $0[0] < $1[0] }
        if pts.count > 1 {
            for i in 1..<pts.count where pts[i][1] < pts[i - 1][1] {
                return ["ok": false, "error": "curve_not_monotonic", "nits": pts[i][0], "hint": "Raw values must not decrease as nits increase."]
            }
        }
        if allowForce { return nil }
        for p in pts {
            let reference = DeskLuxConfig.interpolateForward(stored, x: p[0])
            if abs(p[1] - reference) > agentCurveMaxDeviation {
                return [
                    "ok": false,
                    "error": "curve_deviation_too_large",
                    "nits": p[0],
                    "raw": p[1],
                    "stored_raw": (reference * 10).rounded() / 10,
                    "max_deviation": agentCurveMaxDeviation,
                    "hint": curveChangeHint,
                ]
            }
        }
        let ceiling = min(100.0, DeskLuxConfig.interpolateForward(factory, x: maxNits) + agentCurveMaxDeviation)
        let atMax = DeskLuxConfig.interpolateForward(pts, x: maxNits)
        if atMax > ceiling + 1e-9 {
            return [
                "ok": false,
                "error": "curve_exceeds_raw_ceiling",
                "agent_max_nits": maxNits,
                "raw_at_max_nits": (atMax * 10).rounded() / 10,
                "raw_ceiling": (ceiling * 10).rounded() / 10,
                "hint": curveChangeHint,
            ]
        }
        return nil
    }

    private func normalizeTarget(_ raw: String?) -> String? {
        guard let s = raw?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(), !s.isEmpty else { return nil }
        if s == "all" || s == "*" { return nil }
        if ["swift", "pg32ucdp", "asus", "external"].contains(s) { return "swift" }
        if ["retina", "mac", "xdr", "macbook"].contains(s) { return "retina" }
        if ["legion", "windows", "wmi", "peer"].contains(s) { return "legion" }
        return s
    }

    /// Error payload when the agentMcpEnabled kill switch is off, otherwise nil.
    private static func agentDisabledPayload(_ cfg: DeskLuxConfig) -> [String: Any]? {
        if cfg.agentMcpEnabled { return nil }
        if let loadError = cfg.loadError {
            return [
                "ok": false,
                "error": "agent_mcp_disabled",
                "hint": "config.json could not be read, so agent control stays disabled until the file is fixed.",
                "config_error": loadError,
            ]
        }
        return [
            "ok": false,
            "error": "agent_mcp_disabled",
            "hint": "Set agentMcpEnabled=true in ~/.config/desk-brightness/config.json to re-enable MCP/REST control.",
        ]
    }

    /// The caller and tool call running on the current task (for the confirmation prompt).
    @TaskLocal static var currentCall: AgentCallContext? = nil

    private var confirmHandlerStorage: AgentConfirmHandler?
    private var confirmPending = false

    /// Asks the user to approve a sensitive agent action (set by the menu bar app). Nil refuses every such
    /// action while agentConfirmSensitive is on.
    var confirmHandler: AgentConfirmHandler? {
        get { stateLock.withLock { confirmHandlerStorage } }
        set { stateLock.withLock { confirmHandlerStorage = newValue } }
    }

    /// Runs one tool call for `caller`. Kill switch, scope check, audit log and confirmation live here so
    /// /mcp and REST both honour them. Calls that only read are not logged.
    private func executeTool(name: String, args: [String: Any], caller: AgentCaller) async -> (Bool, [String: Any]) {
        let (action, scope) = AgentAccess.classifyToolCall(name, args)
        let result = await executeScoped(name: name, args: args, caller: caller, action: action, scope: scope)
        if scope != "read" {
            audit(caller: caller, name: name, action: action, scope: scope, ok: result.0, payload: result.1)
        }
        return (result.0, Self.forAgent(result.1))
    }

    /// Agent-facing output: peer URLs, tailnet names and LAN/tailnet IPs are redacted (NetworkRedaction)
    /// unless the user set agentShowNetworkDetails: true.
    private static func forAgent(_ payload: [String: Any]) -> [String: Any] {
        guard NetworkRedaction.shouldRedact() else { return payload }
        return NetworkRedaction.redact(payload) as? [String: Any] ?? [:]
    }

    private static func forAgentJSON(_ json: String, pretty: Bool) -> String {
        guard NetworkRedaction.shouldRedact() else { return json }
        guard let data = json.data(using: .utf8),
              let dict = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
            return NetworkRedaction.redactText(json)
        }
        return encodeJSONString(forAgent(dict), pretty: pretty)
    }

    private func audit(caller: AgentCaller, name: String, action: String, scope: String, ok: Bool, payload: [String: Any]) {
        let error = payload["error"] as? String
        let denied = error == "insufficient_scope" || error == "agent_mcp_disabled" || (error?.hasPrefix("confirmation_") ?? false)
        let entry: [String: Any] = [
            "v": AgentAccess.auditLogVersion,
            "ts": AgentAccess.auditTimestamp(),
            "app": "macos",
            "transport": caller.transport,
            "client": caller.client,
            "token": caller.label,
            "tool": AgentAccess.auditText(name),
            "action": AgentAccess.auditText(action),
            "scope": scope,
            "outcome": ok ? "ok" : (denied ? "denied" : "error"),
            "error": ok ? NSNull() : (error.map { AgentAccess.auditText($0) } ?? "failed"),
        ]
        AgentAccess.appendAuditEntry(entry)
        broadcastSseEvent("agent_activity", jsonData: Self.encodeJSONString(entry, pretty: false))
    }

    /// Nil when the sensitive action may proceed, else the error payload. Asks the user through
    /// `confirmHandler` when agentConfirmSensitive is on; no handler, a refusal, another pending request
    /// or no answer within `AgentAccess.confirmTimeoutSeconds` denies.
    private func confirmSensitive(reason: String, summary: String) async -> [String: Any]? {
        guard DeskLuxConfig.load().agentConfirmSensitive else { return nil }
        guard let handler = confirmHandler else {
            return AgentAccess.confirmationError("confirmation_unavailable", reason: reason)
        }
        let call = Self.currentCall
        let timeout = AgentAccess.confirmTimeoutSeconds
        let request = AgentConfirmRequest(
            reason: reason, summary: summary, tool: call?.tool ?? "", action: call?.action ?? "",
            transport: call?.caller.transport ?? "", client: call?.caller.client ?? "",
            token: call?.caller.label ?? "", timeoutSeconds: timeout)
        let claimed = stateLock.withLock { () -> Bool in
            if confirmPending { return false }
            confirmPending = true
            return true
        }
        guard claimed else { return AgentAccess.confirmationError("confirmation_busy", reason: reason) }
        let outcome = await withCheckedContinuation { (continuation: CheckedContinuation<String, Never>) in
            let once = ConfirmResume(continuation)
            DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + .seconds(timeout)) {
                once.resume("timeout")
            }
            handler(request) { allowed in once.resume(allowed ? "allowed" : "denied") }
        }
        stateLock.withLock { confirmPending = false }
        switch outcome {
        case "allowed": return nil
        case "timeout": return AgentAccess.confirmationError("confirmation_timeout", reason: reason)
        default: return AgentAccess.confirmationError("confirmation_denied", reason: reason)
        }
    }

    private func executeScoped(name: String, args: [String: Any], caller: AgentCaller, action: String, scope: String) async -> (Bool, [String: Any]) {
        // Kill switch lives in the shared dispatcher so every transport honours it.
        if let disabled = Self.agentDisabledPayload(DeskLuxConfig.load()) {
            return (false, disabled)
        }
        if !AgentAccess.scopeGranted(caller.scopes, scope) {
            return (false, [
                "ok": false,
                "error": "insufficient_scope",
                "tool": name,
                "action": action,
                "required_scope": scope,
                "token": caller.label,
                "token_scopes": caller.scopes.sorted(),
                "hint": "This API token does not allow this action. The user grants scopes in agentTokens in config.json.",
            ])
        }
        let context = AgentCallContext(caller: caller, tool: name, action: action)
        return await Self.$currentCall.withValue(context) {
            await executeChecked(name: name, args: args)
        }
    }

    private func executeChecked(name: String, args: [String: Any]) async -> (Bool, [String: Any]) {
        if let badField = Self.firstInvalidNumber(args) {
            return (false, [
                "ok": false,
                "error": "invalid_number",
                "field": badField,
                "hint": "Numeric arguments must be finite JSON numbers, not strings.",
            ])
        }

        let refusedBefore = DeskLuxConfig.refusedSaveCount
        let result = await dispatchTool(name: name, args: args)
        if result.0 && DeskLuxConfig.refusedSaveCount != refusedBefore {
            // The tool ran, but config.json is unreadable so its changes could not be persisted.
            let status = DeskLuxConfig.lastLoadStatus
            var payload: [String: Any] = [
                "ok": false,
                "error": "config_unreadable",
                "detail": status.error ?? "config file cannot be read",
                "config_path": DeskLuxConfig.configURL.path,
                "hint": "Fix the JSON in the config file (or restore the .bak / .corrupt-* copy). Settings were not saved.",
            ]
            if let copy = status.corruptCopyPath { payload["corrupt_copy"] = copy }
            return (false, payload)
        }
        return result
    }

    private func dispatchTool(name: String, args: [String: Any]) async -> (Bool, [String: Any]) {
        switch name {
        case "desklux_status":
            let refresh = Self.boolArg(args, "refresh") ?? true
            let includePeer = Self.boolArg(args, "include_peer") ?? true
            return (true, await buildUnifiedStatus(refreshLive: refresh, includePeer: includePeer))
        case "desklux_brightness":
            return await executeBrightness(args)
        case "desklux_preset":
            return await executePreset(args)
        case "desklux_display_power":
            return await executeDisplayPower(args)
        case "desklux_calibration":
            return await executeCalibration(args)
        case "desklux_peers":
            return await executePeers(args)
        case "desklux_sync":
            return await executeSync(args)
        case "desklux_schedule":
            return await executeSchedule(args)
        case "desklux_config":
            return executeConfig(args)
        case "desklux_diagnostics":
            return await executeDiagnostics(args)
        default:
            return (false, ["ok": false, "error": "unknown_tool", "tool": name])
        }
    }

    private func executeBrightness(_ args: [String: Any]) async -> (Bool, [String: Any]) {
        var cfg = DeskLuxConfig.load()
        let action = (Self.strArg(args, "action") ?? "get").lowercased()
        let rawTarget = (Self.strArg(args, "target") ?? "all").lowercased()
        var includePeer = Self.boolArg(args, "include_peer") ?? true
        let force = Self.boolArg(args, "force") ?? false
        let showOsd = Self.boolArg(args, "show_osd") ?? false
        if rawTarget == "local" { includePeer = false }
        let onlyDisplay: String? = (rawTarget == "all" || rawTarget == "local") ? nil : normalizeTarget(rawTarget)

        if action == "get" {
            return (true, await buildUnifiedStatus(refreshLive: true, includePeer: includePeer))
        }

        if action == "match_all" {
            let mac = await coordinator.betterDisplay.getState(config: cfg)
            guard let rn = mac.retinaNits else {
                return (false, ["ok": false, "error": "retina_readout_unavailable"])
            }
            let target = cfg.clampTargetNits(cfg.retinaNitsToTargetNits(rn))
            let res = await coordinator.applyTargetNits(target, config: &cfg, includePeer: includePeer)
            notifyMutated()
            if showOsd { DeskLuxCLI.postOsd(res: res, maxNits: cfg.effectiveMaxNits, title: "Matched to Mac XDR") }
            return (true, ["ok": true, "action": "match_all", "target_nits": res.targetNits, "swift_owner": res.swiftOwner, "total_ms": res.totalMs])
        }

        if action == "set_nits" {
            guard let nits = Self.doubleArg(args, "nits") else {
                return (false, ["ok": false, "error": "missing_nits"])
            }
            if let err = checkNitsSafety(nits, cfg: cfg, force: force) { return (false, err) }
            let res = await coordinator.applyTargetNits(nits, config: &cfg, includePeer: includePeer, onlyDisplay: onlyDisplay, saveConfig: onlyDisplay == nil)
            notifyMutated()
            if showOsd { DeskLuxCLI.postOsd(res: res, maxNits: cfg.effectiveMaxNits) }
            return (true, ["ok": true, "action": "set_nits", "target_nits": res.targetNits, "retina_nits": res.retinaTargetNits, "swift_owner": res.swiftOwner, "total_ms": res.totalMs])
        }

        if action == "set_percent" {
            guard let pct = Self.doubleArg(args, "percent") else {
                return (false, ["ok": false, "error": "missing_percent"])
            }
            let clamped = min(max(pct, 0.0), 100.0)
            let estNits: Double
            if onlyDisplay == "legion" {
                estNits = cfg.legionWmiToNits(Int(clamped.rounded()))
            } else if onlyDisplay == "swift" {
                estNits = cfg.swiftSdrPercentToNits(clamped)
            } else {
                estNits = (15.0 + (clamped / 100.0) * (cfg.effectiveMaxNits - 15.0)).rounded()
            }
            if let err = checkNitsSafety(estNits, cfg: cfg, force: force) { return (false, err) }

            if onlyDisplay == "legion" {
                let r = await coordinator.legionBridge.setLegionWmiDirect(Int(clamped.rounded()), config: cfg)
                notifyMutated()
                return (r.ok, ["ok": r.ok, "action": "set_percent", "target": "legion", "percent": clamped, "detail": r.detail])
            }
            let res = await coordinator.applyTargetNits(estNits, config: &cfg, includePeer: includePeer, onlyDisplay: onlyDisplay, saveConfig: onlyDisplay == nil)
            notifyMutated()
            if showOsd { DeskLuxCLI.postOsd(res: res, maxNits: cfg.effectiveMaxNits) }
            return (true, ["ok": true, "action": "set_percent", "percent": clamped, "target_nits": res.targetNits, "total_ms": res.totalMs])
        }

        if action == "step" {
            let nextNits: Double
            if let nd = Self.doubleArg(args, "nits_delta") {
                nextNits = cfg.clampTargetNits(cfg.targetNits + nd)
            } else {
                let delta = Self.intArg(args, "delta") ?? 1
                nextNits = cfg.stepNits(current: cfg.targetNits, delta: delta)
            }
            if let err = checkNitsSafety(nextNits, cfg: cfg, force: force) { return (false, err) }
            let res = await coordinator.applyTargetNits(nextNits, config: &cfg, includePeer: includePeer, onlyDisplay: onlyDisplay, saveConfig: onlyDisplay == nil)
            notifyMutated()
            if showOsd { DeskLuxCLI.postOsd(res: res, maxNits: cfg.effectiveMaxNits) }
            return (true, ["ok": true, "action": "step", "next_nits": res.targetNits, "total_ms": res.totalMs])
        }

        if action == "ramp" {
            let rawNits: Double? = Self.doubleArg(args, "nits") ?? Self.doubleArg(args, "percent").map {
                (15.0 + (min(max($0, 0), 100) / 100.0) * (cfg.effectiveMaxNits - 15.0)).rounded()
            }
            guard let desired = rawNits else {
                return (false, ["ok": false, "error": "missing_nits_or_percent"])
            }
            let clampedTarget = cfg.clampTargetNits(desired)
            if let err = checkNitsSafety(clampedTarget, cfg: cfg, force: force) { return (false, err) }
            let durationMs = min(max(Self.intArg(args, "duration_ms") ?? 600, 100), 5000)
            let steps = min(max(Self.intArg(args, "steps") ?? 6, 2), 20)
            let startNits = cfg.targetNits
            let stepDelayNs = UInt64(max(20, durationMs / steps)) * 1_000_000

            var lastRes: ApplyResult?
            for i in 1...steps {
                let frac = Double(i) / Double(steps)
                let cur = (startNits + (clampedTarget - startNits) * frac).rounded()
                let isLast = i == steps
                let stepRes = await coordinator.applyTargetNits(cur, config: &cfg, includePeer: includePeer && isLast, onlyDisplay: onlyDisplay, saveConfig: isLast && onlyDisplay == nil)
                if isLast {
                    lastRes = stepRes
                } else {
                    try? await Task.sleep(nanoseconds: stepDelayNs)
                }
            }
            notifyMutated()
            // One OSD for the final value, as the Windows and Python servers do.
            if showOsd, let lastRes { DeskLuxCLI.postOsd(res: lastRes, maxNits: cfg.effectiveMaxNits) }
            return (true, ["ok": true, "action": "ramp", "from_nits": startNits, "to_nits": clampedTarget, "steps": steps, "duration_ms": durationMs])
        }

        return (false, ["ok": false, "error": "invalid_action", "action": action])
    }

    private func executePreset(_ args: [String: Any]) async -> (Bool, [String: Any]) {
        var cfg = DeskLuxConfig.load()
        let action = (Self.strArg(args, "action") ?? "apply").lowercased()
        let preset = (Self.strArg(args, "preset") ?? "").lowercased()
        let includePeer = Self.boolArg(args, "include_peer") ?? true
        let force = Self.boolArg(args, "force") ?? false
        let showOsd = Self.boolArg(args, "show_osd") ?? true

        if action == "list" {
            return (true, ["ok": true, "presets": cfg.allPresets(), "configured_presets": cfg.presets, "current_target_nits": cfg.targetNits])
        }
        if action == "save" {
            guard !preset.isEmpty, let nits = Self.doubleArg(args, "nits") else {
                return (false, ["ok": false, "error": "missing_preset_or_nits"])
            }
            guard Self.isSafeName(preset) else { return (false, Self.invalidName("preset")) }
            let clean = min(max(nits.rounded(), 15.0), 500.0)
            cfg.presets[preset] = clean
            cfg.save()
            notifyMutated()
            return (true, ["ok": true, "action": "save", "preset": preset, "nits": clean, "presets": cfg.allPresets()])
        }
        if action == "delete" {
            guard !preset.isEmpty else { return (false, ["ok": false, "error": "missing_preset_name"]) }
            let removed = cfg.presets.removeValue(forKey: preset) != nil
            if removed { cfg.save(); notifyMutated() }
            return (removed, ["ok": removed, "action": "delete", "preset": preset])
        }

        let targetNits: Double
        if preset == "custom" {
            guard let n = Self.doubleArg(args, "nits") else {
                return (false, ["ok": false, "error": "missing_nits_for_custom_preset"])
            }
            targetNits = min(max(n.rounded(), 15.0), 500.0)
        } else if let found = cfg.presetValue(named: preset) {
            targetNits = found
        } else {
            return (false, ["ok": false, "error": "unknown_preset", "preset": preset, "available": Array(cfg.allPresets().keys.sorted())])
        }

        if let err = checkNitsSafety(targetNits, cfg: cfg, force: force) { return (false, err) }
        if let lockVal = Self.boolArg(args, "lock_to_swift_max") {
            cfg.lockToSwiftMax = lockVal
            cfg.save()
        }
        let res = await coordinator.applyTargetNits(targetNits, config: &cfg, includePeer: includePeer)
        notifyMutated()
        if showOsd { DeskLuxCLI.postOsd(res: res, maxNits: cfg.effectiveMaxNits, title: "Preset: \(preset.capitalized)") }
        return (true, ["ok": true, "action": "apply", "preset": preset, "target_nits": res.targetNits, "total_ms": res.totalMs])
    }

    private func executeDisplayPower(_ args: [String: Any]) async -> (Bool, [String: Any]) {
        let cfg = DeskLuxConfig.load()
        let action = (Self.strArg(args, "action") ?? "status").lowercased()
        let scope = (Self.strArg(args, "scope") ?? "all").lowercased()
        let dryRun = Self.boolArg(args, "dry_run") ?? false
        let lockWs = Self.boolArg(args, "lock") ?? false
        let delayMs = min(max(Self.intArg(args, "delay_ms") ?? 220, 0), 10000)

        if action == "status" {
            let (ok, raw) = await coordinator.getDisplayPowerStatus()
            let parsed = (try? JSONSerialization.jsonObject(with: Data(raw.utf8))) ?? raw
            return (true, [
                "ok": true,
                "helper_ok": ok,
                "local_power": parsed,
                "agent_allow_display_power": cfg.agentAllowDisplayPower,
                "agent_allow_lock": cfg.agentAllowLock,
                "lock_supported": false,
            ])
        }

        // The gates apply to dry runs too, so a dry run never reaches desk-off or the peer past a closed gate.
        if !cfg.agentAllowDisplayPower {
            return (false, ["ok": false, "error": "display_power_disabled_by_config"])
        }
        if lockWs && !cfg.agentAllowLock {
            return (false, ["ok": false, "error": "workstation_lock_disabled_by_config"])
        }
        // desk-off and display-off-kbd cannot lock the macOS session, and the Windows peer is not
        // asked to lock from here. Refuse instead of reporting ok with the session still open; this is
        // checked before the dry-run path so a dry run reports what the real call would do.
        if lockWs && action != "displays_wake" {
            return (false, [
                "ok": false,
                "action": action,
                "scope": scope,
                "error": "lock_unsupported_on_macos",
                "hint": "DeskLux on macOS cannot lock the session. Call again without lock, and use macOS's 'Require password after screen saver begins or display is turned off' setting to lock on display sleep.",
            ])
        }

        if action == "displays_wake" {
            let (ok, detail, raw) = await coordinator.wakeAllDisplays(config: cfg, includePeer: scope != "local", scope: scope)
            notifyMutated()
            return (ok, ["ok": ok, "action": action, "scope": scope, "detail": detail, "raw_json": raw])
        }

        if action == "displays_off_awake" || action == "desk_off" {
            let keepAwake = (action == "displays_off_awake") || (Self.boolArg(args, "keep_awake") ?? false)
            let muteSonos = Self.boolArg(args, "mute_sonos") ?? (action == "desk_off")
            let res = await coordinator.turnOffDisplays(
                config: cfg,
                scope: scope,
                keepAwake: keepAwake,
                muteSonos: muteSonos,
                delayMs: delayMs,
                dryRun: dryRun
            )
            if !dryRun { notifyMutated() }
            return (res.ok, [
                "ok": res.ok,
                "action": action,
                "scope": res.scope,
                "keep_awake": res.keepAwake,
                "mute_sonos": res.muteSonos,
                "dry_run": res.dryRun,
                "detail": res.detail,
                "total_ms": res.totalMs,
            ])
        }

        return (false, ["ok": false, "error": "invalid_action", "action": action])
    }

    private func executeCalibration(_ args: [String: Any]) async -> (Bool, [String: Any]) {
        var cfg = DeskLuxConfig.load()
        let action = (Self.strArg(args, "action") ?? "get").lowercased()
        let display = (Self.strArg(args, "display") ?? "all").lowercased()
        let pushToPeer = Self.boolArg(args, "push_to_peer") ?? false

        if action == "get" { return (true, buildCalibrationSnapshot()) }

        if action == "reset" {
            if pushToPeer {
                let peerName = cfg.resolveWindowsPeerEndpoint().name
                if let refused = await confirmSensitive(reason: "config_push", summary: "Reset calibration and push this Mac's settings to peer '\(peerName)'") {
                    return (false, refused)
                }
                cfg = DeskLuxConfig.load()
            }
            let fresh = DeskLuxConfig()
            if display == "all" || display == "swift" { cfg.displays.swift = fresh.displays.swift }
            if display == "all" || display == "legion" { cfg.displays.legion = fresh.displays.legion }
            if display == "all" || display == "retina" { cfg.displays.retina = fresh.displays.retina }
            cfg.save()
            notifyMutated()
            if pushToPeer {
                _ = await coordinator.legionBridge.pushConfigToLegion(cfg)
            }
            return (true, ["ok": true, "action": "reset", "display": display, "calibration": buildCalibrationSnapshot()])
        }

        if action == "upsert_anchor" {
            let refNits = Self.doubleArg(args, "reference_nits") ?? cfg.targetNits
            if Self.doubleArg(args, "reference_nits") != nil {
                // The anchor is stored as targetNits, which trigger_sync applies later, so it must be within the agent bounds.
                if let err = checkNitsSafety(refNits, cfg: cfg, force: Self.boolArg(args, "force") ?? false) { return (false, err) }
            }
            var legWmi = Self.intArg(args, "legion_wmi")
            var swSdr = Self.intArg(args, "swift_sdr_percent")
            var retNits = Self.doubleArg(args, "retina_measured_nits")
            if let rawVal = Self.doubleArg(args, "raw_value") {
                if display == "legion" && legWmi == nil { legWmi = Int(rawVal.rounded()) }
                if display == "swift" && swSdr == nil { swSdr = Int(rawVal.rounded()) }
                if display == "retina" && retNits == nil { retNits = rawVal }
            }
            // Check the curves the coordinator would store (same rounding, trim and merge rules) before saving anything.
            let factory = DeskLuxConfig()
            let anchorNits = min(max(refNits.rounded(), 15.0), 500.0)
            if let wmi = legWmi {
                var nextCurve = cfg.displays.legion.wmiCurve
                DeskLuxConfig.upsertCurvePoint(&nextCurve, nits: anchorNits, rawValue: Double(min(max(wmi - cfg.displays.legion.trimOffset, 0), 100)))
                if let bad = Self.validateAgentCurve(nextCurve, stored: cfg.displays.legion.wmiCurve, factory: factory.displays.legion.wmiCurve, maxNits: cfg.agentMaxNits, allowForce: cfg.agentAllowForce) {
                    return (false, bad)
                }
            }
            if let pct = swSdr {
                var nextCurve = cfg.displays.swift.sdrCurve
                DeskLuxConfig.upsertCurvePoint(&nextCurve, nits: anchorNits, rawValue: Double(min(max(pct, 0), 100)))
                if let bad = Self.validateAgentCurve(nextCurve, stored: cfg.displays.swift.sdrCurve, factory: factory.displays.swift.sdrCurve, maxNits: cfg.agentMaxNits, allowForce: cfg.agentAllowForce) {
                    return (false, bad)
                }
            }
            // push_to_peer pushes the calibration to the peer, the same as desklux_sync push_config.
            if pushToPeer {
                let peerName = cfg.resolveWindowsPeerEndpoint().name
                if let refused = await confirmSensitive(reason: "config_push", summary: "Save a calibration anchor and push this Mac's settings to peer '\(peerName)'") {
                    return (false, refused)
                }
                cfg = DeskLuxConfig.load()  // the user may have changed settings while the prompt was open
            }
            let (ok, msg, _) = await coordinator.saveCalibrationPoint(
                config: cfg,
                referenceNits: refNits,
                legionWmi: legWmi,
                retinaMeasuredNits: retNits,
                swiftSdrPercent: swSdr,
                pushToLegion: pushToPeer
            )
            notifyMutated()
            return (ok, ["ok": ok, "action": "upsert_anchor", "reference_nits": refNits, "message": msg, "calibration": buildCalibrationSnapshot()])
        }

        if action == "set_curve" {
            guard let arr = args["curve"] as? [[Any]], arr.count >= 2 else {
                return (false, ["ok": false, "error": "invalid_curve"])
            }
            var parsed: [[Double]] = []
            for pair in arr where pair.count >= 2 {
                if let x = Self.toDouble(pair[0]), let y = Self.toDouble(pair[1]) {
                    parsed.append([min(max((x * 10).rounded() / 10, 15.0), 500.0), min(max((y * 10).rounded() / 10, 0.0), 100.0)])
                }
            }
            guard parsed.count >= 2 else { return (false, ["ok": false, "error": "invalid_curve_points"]) }
            parsed.sort { $0[0] < $1[0] }
            guard display == "swift" || display == "legion" else {
                return (false, ["ok": false, "error": "curve_only_supported_for_swift_or_legion"])
            }
            let factory = DeskLuxConfig()
            let storedCurve = display == "swift" ? cfg.displays.swift.sdrCurve : cfg.displays.legion.wmiCurve
            let factoryCurve = display == "swift" ? factory.displays.swift.sdrCurve : factory.displays.legion.wmiCurve
            if let bad = Self.validateAgentCurve(parsed, stored: storedCurve, factory: factoryCurve, maxNits: cfg.agentMaxNits, allowForce: cfg.agentAllowForce) {
                return (false, bad)
            }
            if display == "swift" { cfg.displays.swift.sdrCurve = parsed }
            else { cfg.displays.legion.wmiCurve = parsed }
            cfg.save()
            notifyMutated()
            return (true, ["ok": true, "action": "set_curve", "display": display, "points": parsed.count, "calibration": buildCalibrationSnapshot()])
        }

        if action == "set_trim" {
            if let sc = Self.doubleArg(args, "nits_scale") {
                let clean = min(max((sc * 1000).rounded() / 1000, 0.60), 1.60)
                if display == "swift" { cfg.displays.swift.hdrNitsScale = clean }
                else { cfg.displays.retina.nitsScale = clean }
            }
            if let off = Self.doubleArg(args, "nits_offset") {
                let clean = min(max((off * 10).rounded() / 10, -100.0), 100.0)
                if display == "swift" { cfg.displays.swift.hdrNitsOffset = clean }
                else { cfg.displays.retina.nitsOffset = clean }
            }
            if let tr = Self.intArg(args, "trim_offset") {
                cfg.displays.legion.trimOffset = min(max(tr, -15), 15)
            }
            cfg.save()
            notifyMutated()
            return (true, ["ok": true, "action": "set_trim", "display": display, "calibration": buildCalibrationSnapshot()])
        }

        if action == "push_to_peer" {
            let peerName = cfg.resolveWindowsPeerEndpoint().name
            if let refused = await confirmSensitive(reason: "config_push", summary: "Push this Mac's settings to peer '\(peerName)'") {
                return (false, refused)
            }
            cfg = DeskLuxConfig.load()
            let (ok, detail) = await coordinator.legionBridge.pushConfigToLegion(cfg)
            return (ok, ["ok": ok, "action": "push_to_peer", "detail": detail])
        }

        return (false, ["ok": false, "error": "invalid_action", "action": action])
    }

    private func executePeers(_ args: [String: Any]) async -> (Bool, [String: Any]) {
        var cfg = DeskLuxConfig.load()
        coordinator.legionBridge.reloadCredentials(config: cfg)
        let action = (Self.strArg(args, "action") ?? "list").lowercased()

        if action == "list" {
            let resolved = cfg.resolveWindowsPeerEndpoint()
            let peersList: [[String: Any]] = cfg.peers.map {
                ["name": $0.name, "os": $0.os, "url": $0.url, "tailscaleIp": $0.tailscaleIp, "enabled": $0.enabled]
            }
            return (true, [
                "ok": true,
                "local_host": cfg.resolveLocalHostName(),
                "active_peer": ["name": resolved.name, "url": resolved.url ?? "", "configured": coordinator.legionBridge.isConfigured, "mesh_token_trusted": MeshTokenGuard.isTrusted(resolved.url)],
                "configured_peers": peersList,
            ])
        }

        if action == "ping" {
            // Only configured peers whose origin is trusted outside this API are contacted, and the
            // answer is reachability plus latency: no status lines or error text from the far end.
            let targetName = (Self.strArg(args, "name") ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let resolved = cfg.resolveWindowsPeerEndpoint()
            var peerName = resolved.name
            var peerURL = resolved.url ?? ""
            if !targetName.isEmpty {
                guard let found = cfg.peers.first(where: { $0.name.lowercased() == targetName.lowercased() }) else {
                    return (false, ["ok": false, "error": "peer_not_found", "hint": "Ping accepts the name of a configured peer only."])
                }
                peerName = found.name
                peerURL = found.url
            }
            if peerURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                return (true, ["ok": true, "peer": peerName, "online": false, "rtt_ms": 0, "detail": "peer_not_configured"])
            }
            if !MeshTokenGuard.isTrusted(peerURL) {
                return (true, ["ok": true, "peer": peerName, "online": false, "rtt_ms": 0, "detail": "peer_not_trusted", "hint": MeshTokenGuard.untrustedHint])
            }
            let res = await coordinator.legionBridge.ping(overrideURL: peerURL)
            return (true, ["ok": true, "peer": peerName, "online": res.online, "rtt_ms": res.latencyMs, "detail": res.online ? "online" : "offline"])
        }

        if action == "upsert" {
            let name = (Self.strArg(args, "name") ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let url = (Self.strArg(args, "url") ?? "").trimmingCharacters(in: CharacterSet(charactersIn: "/ \n\t"))
            let os = (Self.strArg(args, "os") ?? "windows").lowercased()
            let tsIp = (Self.strArg(args, "tailscale_ip") ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let enabled = Self.boolArg(args, "enabled") ?? true
            guard !name.isEmpty, !url.isEmpty else {
                return (false, ["ok": false, "error": "missing_name_or_url"])
            }
            guard Self.isSafeName(name) else { return (false, Self.invalidName("name")) }
            guard ["macos", "windows", "linux"].contains(os) else {
                return (false, ["ok": false, "error": "invalid_os", "allowed": ["macos", "windows", "linux"]])
            }
            let ipChars = CharacterSet(charactersIn: "0123456789abcdefABCDEF.:")
            guard tsIp.isEmpty || (tsIp.unicodeScalars.count <= 45 && tsIp.unicodeScalars.allSatisfy { ipChars.contains($0) }) else {
                return (false, ["ok": false, "error": "invalid_tailscale_ip", "hint": "tailscale_ip must be an IP address (or empty)."])
            }
            if let urlError = MeshTokenGuard.validatePeerURL(url) {
                return (false, ["ok": false, "error": urlError, "hint": "Peer URLs must be https://host[:port] without credentials, query or fragment."])
            }
            if let refused = await confirmSensitive(reason: "peer_change", summary: "Set peer '\(name)' to \(url)") {
                return (false, refused)
            }
            cfg = DeskLuxConfig.load() // the user may have taken a while to answer
            if let idx = cfg.peers.firstIndex(where: { $0.name.lowercased() == name.lowercased() }) {
                cfg.peers[idx].os = os
                cfg.peers[idx].url = url
                if !tsIp.isEmpty { cfg.peers[idx].tailscaleIp = tsIp }
                cfg.peers[idx].enabled = enabled
            } else {
                cfg.peers.append(PeerEntryConfig(name: name, os: os, url: url, tailscaleIp: tsIp, enabled: enabled))
            }
            cfg.save()
            coordinator.legionBridge.reloadCredentials(config: cfg)
            notifyMutated()
            let meshTokenTrusted = MeshTokenGuard.isTrusted(url)
            var upsertResult: [String: Any] = ["ok": true, "action": "upsert", "name": name, "os": os, "url": url, "enabled": enabled, "mesh_token_trusted": meshTokenTrusted]
            if !meshTokenTrusted { upsertResult["hint"] = MeshTokenGuard.untrustedHint }
            return (true, upsertResult)
        }

        if action == "remove" {
            let name = (Self.strArg(args, "name") ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            guard !name.isEmpty else { return (false, ["ok": false, "error": "missing_name"]) }
            guard cfg.peers.contains(where: { $0.name.lowercased() == name.lowercased() }) else {
                return (false, ["ok": false, "action": "remove", "name": name, "removed": 0])
            }
            if let refused = await confirmSensitive(reason: "peer_change", summary: "Remove peer '\(name)'") {
                return (false, refused)
            }
            cfg = DeskLuxConfig.load()
            let before = cfg.peers.count
            cfg.peers.removeAll { $0.name.lowercased() == name.lowercased() }
            let removed = before - cfg.peers.count
            if removed > 0 {
                cfg.save()
                coordinator.legionBridge.reloadCredentials(config: cfg)
                notifyMutated()
            }
            return (removed > 0, ["ok": removed > 0, "action": "remove", "name": name, "removed": removed])
        }

        return (false, ["ok": false, "error": "invalid_action", "action": action])
    }

    private func executeSync(_ args: [String: Any]) async -> (Bool, [String: Any]) {
        var cfg = DeskLuxConfig.load()
        let action = (Self.strArg(args, "action") ?? "trigger_sync").lowercased()

        switch action {
        case "enable_auto_sync":
            cfg.syncPeer = true
            cfg.followLaptopKeys = true
            cfg.save()
            notifyMutated()
            return (true, ["ok": true, "action": action, "sync_peer": true, "follow_laptop_keys": true])
        case "disable_auto_sync":
            cfg.syncPeer = false
            cfg.save()
            notifyMutated()
            return (true, ["ok": true, "action": action, "sync_peer": false, "follow_laptop_keys": cfg.followLaptopKeys])
        case "set_primary_source":
            let src = (Self.strArg(args, "source") ?? "auto").lowercased()
            guard ["auto", "local", "swift", "retina", "legion", "peer"].contains(src) else {
                return (false, ["ok": false, "error": "invalid_source", "source": src])
            }
            cfg.primarySource = src
            cfg.save()
            notifyMutated()
            return (true, ["ok": true, "action": action, "primary_source": src])
        case "push_config":
            let peerName = cfg.resolveWindowsPeerEndpoint().name
            if let refused = await confirmSensitive(reason: "config_push", summary: "Push this Mac's settings to peer '\(peerName)'") {
                return (false, refused)
            }
            cfg = DeskLuxConfig.load()
            let (ok, detail) = await coordinator.legionBridge.pushConfigToLegion(cfg)
            return (ok, ["ok": ok, "action": action, "detail": detail])
        case "trigger_sync":
            let targetNits: Double
            if let explicit = Self.doubleArg(args, "nits") {
                if let err = checkNitsSafety(explicit, cfg: cfg, force: Self.boolArg(args, "force") ?? false) {
                    return (false, err)
                }
                targetNits = explicit
            } else {
                let src = (Self.strArg(args, "source") ?? cfg.primarySource).lowercased()
                if (src == "local" || src == "retina"),
                   let rn = await coordinator.betterDisplay.getRetinaNitsOnly(config: cfg) {
                    targetNits = cfg.clampTargetNits(cfg.retinaNitsToTargetNits(rn))
                } else {
                    targetNits = cfg.targetNits
                }
            }
            let res = await coordinator.applyTargetNits(targetNits, config: &cfg, includePeer: true)
            notifyMutated()
            if Self.boolArg(args, "show_osd") ?? false {
                DeskLuxCLI.postOsd(res: res, maxNits: cfg.effectiveMaxNits, title: "Synced All Displays")
            }
            return (true, ["ok": true, "action": action, "target_nits": res.targetNits, "total_ms": res.totalMs])
        default:
            return (false, ["ok": false, "error": "invalid_action", "action": action])
        }
    }

    private func executeSchedule(_ args: [String: Any]) async -> (Bool, [String: Any]) {
        var cfg = DeskLuxConfig.load()
        let action = (Self.strArg(args, "action") ?? "get").lowercased()

        func encodeSchedule(_ s: ScheduleConfig) -> [String: Any] {
            [
                "enabled": s.enabled,
                "mode": s.mode,
                "entries": s.entries.map { e -> [String: Any] in
                    var d: [String: Any] = ["time": e.time, "nits": e.nits]
                    if let p = e.preset { d["preset"] = p }
                    if let l = e.label { d["label"] = l }
                    return d
                },
            ]
        }

        func activeEntry(_ s: ScheduleConfig) -> ScheduleEntryConfig? {
            guard !s.entries.isEmpty else { return nil }
            let sorted = s.entries.sorted { $0.time < $1.time }
            let df = DateFormatter()
            df.dateFormat = "HH:mm"
            let nowHm = df.string(from: Date())
            var best: ScheduleEntryConfig?
            for e in sorted where e.time <= nowHm { best = e }
            return best ?? sorted.last
        }

        switch action {
        case "get":
            var out: [String: Any] = ["ok": true, "schedule": encodeSchedule(cfg.schedule)]
            if let act = activeEntry(cfg.schedule) {
                out["active_entry_now"] = ["time": act.time, "nits": act.nits, "preset": act.preset ?? "", "label": act.label ?? ""]
            }
            return (true, out)
        case "enable":
            cfg.schedule.enabled = true; cfg.save(); notifyMutated()
            return (true, ["ok": true, "action": action, "schedule": encodeSchedule(cfg.schedule)])
        case "disable":
            cfg.schedule.enabled = false; cfg.save(); notifyMutated()
            return (true, ["ok": true, "action": action, "schedule": encodeSchedule(cfg.schedule)])
        case "clear":
            cfg.schedule.enabled = false; cfg.schedule.entries = []; cfg.save(); notifyMutated()
            return (true, ["ok": true, "action": action, "schedule": encodeSchedule(cfg.schedule)])
        case "set":
            if let en = Self.boolArg(args, "enabled") { cfg.schedule.enabled = en }
            if let mode = Self.strArg(args, "mode")?.lowercased(), !mode.isEmpty {
                guard mode == "time_of_day" || mode == "circadian" else {
                    return (false, ["ok": false, "error": "invalid_schedule_mode", "mode": mode])
                }
                cfg.schedule.mode = mode
            }
            if let rawEntries = args["entries"] as? [[String: Any]] {
                var next: [ScheduleEntryConfig] = []
                for obj in rawEntries {
                    let t = (Self.strArg(obj, "time") ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                    let comps = t.split(separator: ":")
                    guard comps.count == 2, let hh = Int(comps[0]), let mm = Int(comps[1]),
                          (0...23).contains(hh), (0...59).contains(mm) else {
                        return (false, ["ok": false, "error": "invalid_time_format", "time": t])
                    }
                    let n = min(max((Self.doubleArg(obj, "nits") ?? 200).rounded(), 15.0), 500.0)
                    for key in ["preset", "label"] {
                        if let raw = obj[key], !(raw is NSNull) {
                            let text = raw as? String
                            if text != "" && !Self.isSafeName(text) {
                                return (false, Self.invalidName("entries[\(next.count)].\(key)"))
                            }
                        }
                    }
                    next.append(ScheduleEntryConfig(
                        time: String(format: "%02d:%02d", hh, mm),
                        nits: n,
                        preset: Self.strArg(obj, "preset"),
                        label: Self.strArg(obj, "label")
                    ))
                }
                next.sort { $0.time < $1.time }
                cfg.schedule.entries = next
            }
            cfg.save(); notifyMutated()
            return (true, ["ok": true, "action": action, "schedule": encodeSchedule(cfg.schedule)])
        case "apply_now":
            guard let act = activeEntry(cfg.schedule) else {
                return (false, ["ok": false, "error": "no_schedule_entries"])
            }
            if let err = checkNitsSafety(act.nits, cfg: cfg, force: Self.boolArg(args, "force") ?? false) {
                return (false, err)
            }
            let res = await coordinator.applyTargetNits(act.nits, config: &cfg, includePeer: true)
            notifyMutated()
            return (true, ["ok": true, "action": action, "applied_time": act.time, "target_nits": res.targetNits])
        default:
            return (false, ["ok": false, "error": "invalid_action", "action": action])
        }
    }

    private func executeConfig(_ args: [String: Any]) -> (Bool, [String: Any]) {
        var cfg = DeskLuxConfig.load()
        let action = (Self.strArg(args, "action") ?? "get").lowercased()
        if action == "get" {
            return (true, ["ok": true, "config_path": DeskLuxConfig.configURL.path, "config": sanitizedConfigDict()])
        }
        guard action == "set" else {
            return (false, ["ok": false, "error": "invalid_action", "action": action])
        }
        let updates = (args["updates"] as? [String: Any]) ?? args
        // Guardrails (every agent* key) are not agent-settable: an agent must not be able to widen
        // its own limits. They change only when the user edits config.json.
        let guarded = updates.keys.filter { $0.lowercased().hasPrefix("agent") }.sorted()
        if !guarded.isEmpty {
            return (false, [
                "ok": false,
                "error": "guardrail_not_agent_settable",
                "keys": guarded,
                "hint": "Agent guardrails (agent_* settings) can only be changed by the user, by editing config.json.",
            ])
        }
        if let v = Self.strArg(updates, "local_name")?.trimmingCharacters(in: .whitespacesAndNewlines), !v.isEmpty, !Self.isSafeName(v) {
            return (false, Self.invalidName("local_name"))
        }
        let primarySources = ["auto", "local", "swift", "retina", "legion", "peer"]
        if let v = Self.strArg(updates, "primary_source"), !v.isEmpty, !primarySources.contains(v.lowercased()) {
            return (false, ["ok": false, "error": "invalid_source", "source": "primary_source", "allowed": primarySources])
        }
        if let v = Self.strArg(updates, "sonos_ip")?.trimmingCharacters(in: .whitespacesAndNewlines), !v.isEmpty, !Self.isAllowedSonosIp(v) {
            return (false, ["ok": false, "error": "invalid_sonos_ip", "hint": "sonos_ip must be an IPv4 address in 10/8, 172.16/12, 192.168/16 or 169.254/16 (or empty to clear)."])
        }
        if let v = Self.strArg(updates, "sonos_interface")?.trimmingCharacters(in: .whitespacesAndNewlines), !v.isEmpty, !Self.isValidSonosInterface(v) {
            return (false, ["ok": false, "error": "invalid_sonos_interface", "hint": "sonos_interface must be an interface name (letters and digits, at most 15) or an IPv4 address."])
        }
        var changed: [String] = []
        if let v = Self.boolArg(updates, "lock_to_swift_max") { cfg.lockToSwiftMax = v; changed.append("lock_to_swift_max") }
        if let v = Self.boolArg(updates, "follow_laptop_keys") { cfg.followLaptopKeys = v; changed.append("follow_laptop_keys") }
        if let v = Self.boolArg(updates, "sync_peer") { cfg.syncPeer = v; changed.append("sync_peer") }
        if let v = Self.strArg(updates, "primary_source"), !v.isEmpty { cfg.primarySource = v.lowercased(); changed.append("primary_source") }
        if let v = Self.strArg(updates, "local_name") { cfg.localName = v.trimmingCharacters(in: .whitespacesAndNewlines); changed.append("local_name") }
        if let v = Self.strArg(updates, "sonos_ip") { cfg.sonosIp = v.trimmingCharacters(in: .whitespacesAndNewlines); changed.append("sonos_ip") }
        if let v = Self.strArg(updates, "sonos_interface") { cfg.sonosInterface = v.trimmingCharacters(in: .whitespacesAndNewlines); changed.append("sonos_interface") }

        cfg.save()
        coordinator.legionBridge.reloadCredentials(config: cfg)
        notifyMutated()
        return (true, ["ok": true, "action": "set", "changed": changed, "config": sanitizedConfigDict()])
    }

    /// Names and labels an agent can store (preset names, schedule labels and presets, peer names,
    /// local_name) are returned in later status output that other agents read, so they are kept to a
    /// short, plain pattern that cannot carry instructions or markup.
    static func isSafeName(_ value: String?) -> Bool {
        guard let value, (1...40).contains(value.unicodeScalars.count) else { return false }
        return value.unicodeScalars.allSatisfy { s in
            ("A"..."Z").contains(s) || ("a"..."z").contains(s) || ("0"..."9").contains(s) || s == " " || s == "_" || s == "." || s == "-"
        }
    }

    static func invalidName(_ field: String) -> [String: Any] {
        ["ok": false, "error": "invalid_name", "field": field,
         "hint": "Names and labels must be 1-40 characters of letters, digits, space, '_', '.' or '-'."]
    }

    /// Sonos targets (desk-off's SOAP mute on port 1400) must be dotted-quad IPv4 literals on a private LAN
    /// or link-local network, so the agent API cannot point that request at loopback services or the internet.
    static func isAllowedSonosIp(_ value: String) -> Bool {
        guard let b = parseDottedQuad(value) else { return false }
        return b[0] == 10
            || (b[0] == 172 && (16...31).contains(b[1]))
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
    }

    /// An interface name (letters and digits, at most 15) or an IPv4 address, as curl --interface takes.
    static func isValidSonosInterface(_ value: String) -> Bool {
        if (1...15).contains(value.count), value.unicodeScalars.allSatisfy({ CharacterSet.alphanumerics.contains($0) && $0.isASCII }) {
            return true
        }
        return parseDottedQuad(value) != nil
    }

    private static func parseDottedQuad(_ value: String) -> [Int]? {
        let parts = value.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 4 else { return nil }
        var out: [Int] = []
        for p in parts {
            guard (1...3).contains(p.count), p.unicodeScalars.allSatisfy({ ("0"..."9").contains($0) }),
                  !(p.count > 1 && p.hasPrefix("0")), let v = Int(p), v <= 255 else { return nil }
            out.append(v)
        }
        return out
    }

    private func executeDiagnostics(_ args: [String: Any]) async -> (Bool, [String: Any]) {
        let cfg = DeskLuxConfig.load()
        coordinator.legionBridge.reloadCredentials(config: cfg)
        let checkPeer = Self.boolArg(args, "check_peer") ?? true
        let mac = await coordinator.betterDisplay.getState(config: cfg)
        let home = FileManager.default.homeDirectoryForCurrentUser
        let displayOffKbdPath = DeskLuxCoordinator.resolveDisplayOffKbdPath()
        let displayOffKbd = FileManager.default.isExecutableFile(atPath: displayOffKbdPath)
        let deskOff = FileManager.default.isExecutableFile(atPath: DeskLuxCoordinator.resolveDeskOffScriptPath())
        let peersJson = FileManager.default.fileExists(atPath: home.appendingPathComponent(".config/antigravity-mesh/peers.json").path)
        let tokenPresent = FileManager.default.fileExists(atPath: home.appendingPathComponent(".config/antigravity-mesh/token").path)

        var peerCheck: [String: Any] = ["skipped": true]
        if checkPeer {
            let p = await coordinator.legionBridge.ping()
            peerCheck = ["peer": coordinator.legionBridge.currentPeerName, "configured": coordinator.legionBridge.isConfigured, "online": p.online, "rtt_ms": p.latencyMs, "detail": p.detail]
        }

        var issues: [String] = []
        if !mac.betterDisplayReachable { issues.append("BetterDisplay local HTTP server (:55777) is unreachable.") }
        if coordinator.legionBridge.tokenWithheld {
            issues.append("Peer URL origin is not trusted for the mesh token, so peer sync is off. " + MeshTokenGuard.untrustedHint)
        } else if !coordinator.legionBridge.isConfigured {
            issues.append("Windows peer mesh endpoint or token not configured (local-only mode).")
        }
        if !displayOffKbd { issues.append("display-off-kbd helper not found at \(displayOffKbdPath); run macos/install.sh.") }
        if !deskOff { issues.append("desk-off helper not found inside DeskLux.app or ~/.local/bin; run macos/install.sh.") }
        if cfg.isNewerSchema {
            issues.append("config.json has schema version \(cfg.version), newer than this program understands (\(DeskLuxConfig.currentSchemaVersion)); unknown settings are kept but ignored. Update DeskLux.")
        }
        let cfgStatus = DeskLuxConfig.lastLoadStatus
        var cfgInfo: [String: Any] = [
            "path": DeskLuxConfig.configURL.path,
            "exists": FileManager.default.fileExists(atPath: DeskLuxConfig.configURL.path),
            "valid": cfgStatus.valid,
        ]
        if !cfgStatus.valid {
            cfgInfo["error"] = cfgStatus.error ?? "config file cannot be read"
            if let copy = cfgStatus.corruptCopyPath { cfgInfo["corrupt_copy"] = copy }
            issues.append("Config file is unreadable (\(cfgStatus.error ?? "unknown error")); running on the last good settings and refusing to save until it is fixed.")
        }
        let (listening, bindErr) = stateLock.withLock { (listenFD >= 0, listenError) }
        if let bindErr {
            issues.append("Agent API is not listening: \(bindErr). Retrying every \(Int(Self.bindRetrySeconds)) s.")
        }

        return (true, [
            "ok": true,
            "platform": "macos",
            "version": Self.serverVersion,
            "local_host": cfg.resolveLocalHostName(),
            "config": cfgInfo,
            "agent_server": ["running": listening, "port": Int(port), "bind_error": bindErr.map { $0 as Any } ?? NSNull(), "mcp_enabled": cfg.agentMcpEnabled, "loopback_only": !cfg.agentAllowRemote],
            "betterdisplay": ["reachable": mac.betterDisplayReachable, "latency_ms": mac.latencyMs, "retina_present": mac.retinaPresent, "swift_present": mac.swiftPresentOnMac],
            "power_helpers": ["display_off_kbd": displayOffKbd, "desk_off": deskOff],
            "peer_mesh": ["peers_json_present": peersJson, "token_present": tokenPresent, "live_check": peerCheck],
            "issues": issues,
        ])
    }

    // MARK: - Snapshots, Resources, Manifest & OpenAPI 3.1

    private func buildUnifiedStatus(refreshLive: Bool, includePeer: Bool) async -> [String: Any] {
        let cfg = DeskLuxConfig.load()
        let report = await coordinator.getStatus(config: cfg, queryPeer: refreshLive && includePeer)
        let (_, powerRaw) = await coordinator.getDisplayPowerStatus()
        let powerObj = (try? JSONSerialization.jsonObject(with: Data(powerRaw.utf8))) ?? powerRaw

        var swiftDict: [String: Any] = ["label": cfg.displays.swift.label, "owner": report.swiftOwner]
        if report.mac.swiftPresentOnMac {
            swiftDict["present"] = true
            swiftDict["control_mode"] = "BetterDisplay"
            swiftDict["hdr_enabled"] = report.mac.swiftHdrOnMac
            if let sb = report.mac.swiftBrightness01 {
                swiftDict["percent"] = ((sb * 100.0) * 10).rounded() / 10
                swiftDict["estimated_nits"] = cfg.swiftSdrPercentToNits(sb * 100.0)
            }
        } else if let sw = report.legion.payload?.local?.swift {
            swiftDict["present"] = true
            swiftDict["control_mode"] = sw.controlMode ?? "unknown"
            swiftDict["hdr_enabled"] = sw.hdrEnabled ?? false
            swiftDict["estimated_nits"] = sw.estimatedNits ?? cfg.targetNits
            swiftDict["sdr_white_level"] = sw.sdrWhiteLevel ?? 0
        } else {
            swiftDict["present"] = false
        }

        return [
            "ok": true,
            "platform": "macos",
            "version": Self.serverVersion,
            "local_host": report.localHost,
            "peer_host": report.peerHost,
            "target_nits": report.targetNits,
            "effective_max_nits": cfg.effectiveMaxNits,
            "lock_to_swift_max": report.lockToSwiftMax,
            "follow_laptop_keys": report.followLaptopKeys,
            "sync_peer": report.syncPeer,
            "primary_source": report.primarySource,
            "config_valid": DeskLuxConfig.lastLoadStatus.valid,
            "config_error": DeskLuxConfig.lastLoadStatus.error.map { $0 as Any } ?? NSNull(),
            "swift_owner": report.swiftOwner,
            "displays": [
                "swift": swiftDict,
                "retina": [
                    "present": report.mac.retinaPresent,
                    "owner": report.localHost,
                    "label": cfg.displays.retina.label,
                    "nits": report.mac.retinaNits as Any,
                    "slider_percent": report.mac.retinaBrightness01.map { (($0 * 100.0) * 10).rounded() / 10 } as Any,
                    "latency_ms": report.mac.latencyMs,
                ],
                "legion": [
                    "present": report.legion.payload?.local?.legion != nil,
                    "owner": report.peerHost,
                    "label": cfg.displays.legion.label,
                    "online": report.legion.online,
                    "wmi_percent": report.legion.payload?.local?.legion?.wmiBrightness as Any,
                    "estimated_nits": report.legion.payload?.local?.legion?.estimatedNits as Any,
                    "latency_ms": report.legion.latencyMs,
                ],
            ],
            "peer": [
                "name": report.peerHost,
                "configured": coordinator.legionBridge.isConfigured,
                "mesh_token_trusted": coordinator.legionBridge.isConfigured && !coordinator.legionBridge.tokenWithheld,
                "online": report.legion.online,
                "rtt_ms": report.legion.latencyMs,
                "error": report.legion.error as Any,
            ],
            "power": powerObj,
            "agent_safety": [
                "mcp_enabled": cfg.agentMcpEnabled,
                "port": Int(port),
                "min_nits": cfg.agentMinNits,
                "max_nits": cfg.agentMaxNits,
                "allow_display_power": cfg.agentAllowDisplayPower,
                "allow_lock": cfg.agentAllowLock,
                "allow_force": cfg.agentAllowForce,
            ],
        ]
    }

    private func buildDisplaysSnapshot(includePeer: Bool) async -> [String: Any] {
        await buildUnifiedStatus(refreshLive: true, includePeer: includePeer)
    }

    private func buildCalibrationSnapshot() -> [String: Any] {
        let cfg = DeskLuxConfig.load()
        return [
            "ok": true,
            "target_nits": cfg.targetNits,
            "effective_max_nits": cfg.effectiveMaxNits,
            "nits_steps": cfg.nitsSteps,
            "swift": [
                "label": cfg.displays.swift.label,
                "max_sdr_nits": cfg.displays.swift.maxSdrNits,
                "hdr_nits_scale": cfg.displays.swift.hdrNitsScale,
                "hdr_nits_offset": cfg.displays.swift.hdrNitsOffset,
                "sdr_curve": cfg.displays.swift.sdrCurve,
            ],
            "legion": [
                "label": cfg.displays.legion.label,
                "min_nits": cfg.displays.legion.minNits,
                "max_nits": cfg.displays.legion.maxNits,
                "trim_offset": cfg.displays.legion.trimOffset,
                "wmi_curve": cfg.displays.legion.wmiCurve,
            ],
            "retina": [
                "label": cfg.displays.retina.label,
                "min_nits": cfg.displays.retina.minNits,
                "max_nits": cfg.displays.retina.maxNits,
                "nits_scale": cfg.displays.retina.nitsScale,
                "nits_offset": cfg.displays.retina.nitsOffset,
            ],
        ]
    }

    private func sanitizedConfigDict() -> [String: Any] {
        let jsonStr = DeskLuxConfig.load().toSanitizedJSONString()
        if let data = jsonStr.data(using: .utf8),
           let dict = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] {
            return dict
        }
        return [:]
    }

    private func readResource(uri: String) async -> String? {
        switch uri {
        case "desklux://status":
            return Self.encodeJSONString(Self.forAgent(await buildUnifiedStatus(refreshLive: true, includePeer: true)), pretty: true)
        case "desklux://displays":
            return Self.encodeJSONString(Self.forAgent(await buildDisplaysSnapshot(includePeer: true)), pretty: true)
        case "desklux://calibration":
            return Self.encodeJSONString(Self.forAgent(buildCalibrationSnapshot()), pretty: true)
        case "desklux://config":
            return Self.forAgentJSON(DeskLuxConfig.load().toSanitizedJSONString(), pretty: true)
        default:
            return nil
        }
    }

    private func buildAgentManifest(cfg: DeskLuxConfig) -> [String: Any] {
        [
            "name": "desklux",
            "title": "DeskLux — 3-Display Nits Brightness Sync & Display-Off Suite",
            "version": Self.serverVersion,
            "platform": "macos",
            "protocol": "mcp-streamable-http",
            "endpoints": [
                "mcp": "http://127.0.0.1:\(port)/mcp",
                "openapi": "http://127.0.0.1:\(port)/openapi.json",
                "status": "http://127.0.0.1:\(port)/api/v1/status",
                "displays": "http://127.0.0.1:\(port)/api/v1/displays",
                "calibration": "http://127.0.0.1:\(port)/api/v1/calibration",
                "config": "http://127.0.0.1:\(port)/api/v1/config",
                "diagnostics": "http://127.0.0.1:\(port)/api/v1/diagnostics",
                "events_sse": "http://127.0.0.1:\(port)/api/v1/events",
                "tool_invoke": "http://127.0.0.1:\(port)/api/v1/tool/{name}",
            ],
            "capabilities": ["tools": 10, "resources": 4, "prompts": 3, "sse": true],
            "security": [
                "loopback_only_default": true,
                "browser_origin_rejected": true,
                "bearer_token_configured": !cfg.effectiveRemoteToken().isEmpty,
                "token_required_on_loopback": cfg.isTokenAuthRequired(),
                "remote_bind_problem": Self.resolveBindAddress(cfg).problem.map { $0 as Any } ?? NSNull(),
                "mcp_enabled": cfg.agentMcpEnabled,
                "agent_min_nits": cfg.agentMinNits,
                "agent_max_nits": cfg.agentMaxNits,
                "agent_allow_display_power": cfg.agentAllowDisplayPower,
                "agent_allow_lock": cfg.agentAllowLock,
            ],
        ]
    }

    private func buildOpenApiSchema() -> [String: Any] {
        [
            "openapi": "3.1.0",
            "info": [
                "title": "DeskLux Local AI Agent & Control API",
                "version": Self.serverVersion,
                "description": "Zero-cloud local HTTP/MCP/REST/SSE interface for nits-calibrated multi-display brightness sync, presets, calibration curves, peer routes, schedules, and keep-awake display power.",
            ],
            "servers": [["url": "http://127.0.0.1:\(port)"]],
            "paths": [
                "/mcp": ["post": ["summary": "Streamable HTTP MCP JSON-RPC 2.0 endpoint"], "get": ["summary": "MCP metadata"], "delete": ["summary": "Close session"]],
                "/.well-known/agent.json": ["get": ["summary": "Machine-readable agent manifest"]],
                "/openapi.json": ["get": ["summary": "OpenAPI 3.1.0 schema"]],
                "/api/v1/status": ["get": ["summary": "Unified live display status"]],
                "/api/v1/displays": ["get": ["summary": "Connected displays snapshot"]],
                "/api/v1/calibration": ["get": ["summary": "Calibration curves"], "post": ["summary": "Update calibration"]],
                "/api/v1/config": ["get": ["summary": "Sanitized configuration"], "post": ["summary": "Update preferences"]],
                "/api/v1/diagnostics": ["get": ["summary": "Hardware and mesh diagnostics"]],
                "/api/v1/events": ["get": ["summary": "Live SSE event stream"]],
                "/api/v1/brightness": ["post": ["summary": "Control display brightness"]],
                "/api/v1/preset": ["post": ["summary": "Apply or manage lighting presets"]],
                "/api/v1/power": ["post": ["summary": "Control display power and wake"]],
                "/api/v1/peers": ["post": ["summary": "Manage peer workstations"]],
                "/api/v1/sync": ["post": ["summary": "Control multi-display sync"]],
                "/api/v1/schedule": ["post": ["summary": "Configure brightness schedules"]],
                "/api/v1/tool/{name}": ["post": ["summary": "Invoke any MCP tool via REST"]],
            ],
        ]
    }

    // MARK: - MCP Specs

    private static func toolDef(
        _ name: String, _ title: String, _ desc: String,
        _ props: [String: Any], required: [String] = [],
        readOnly: Bool = false, destructive: Bool = false, idempotent: Bool = true, openWorld: Bool = false
    ) -> [String: Any] {
        var schema: [String: Any] = ["type": "object", "properties": props]
        if !required.isEmpty { schema["required"] = required }
        return [
            "name": name,
            "title": title,
            "description": desc,
            "inputSchema": schema,
            "annotations": [
                "title": title,
                "readOnlyHint": readOnly,
                "destructiveHint": destructive,
                "idempotentHint": idempotent,
                "openWorldHint": openWorld,
            ],
        ]
    }

    private static let toolsSpec: [[String: Any]] = [
        toolDef("desklux_status", "Get Unified Desk Display Status",
                "Read live brightness (nits & %), BetterDisplay/DDC/WMI link health, power state, peer RTT, sync mode, schedule, and safety guardrails.",
                ["refresh": ["type": "boolean"], "include_peer": ["type": "boolean"]], readOnly: true),
        toolDef("desklux_brightness", "Control Display Brightness (Nits / % / Ramp / Match)",
                "Get, set_nits, set_percent, step, ramp, or match_all luminance across all displays or a specific display, enforcing safety bounds (force=true is honoured only when the user set agentAllowForce in config.json).",
                [
                    "action": ["type": "string", "enum": ["get", "set_nits", "set_percent", "step", "ramp", "match_all"]],
                    "target": ["type": "string"],
                    "nits": ["type": "number"],
                    "percent": ["type": "number"],
                    "delta": ["type": "integer"],
                    "nits_delta": ["type": "number"],
                    "duration_ms": ["type": "integer"],
                    "steps": ["type": "integer"],
                    "include_peer": ["type": "boolean"],
                    "show_osd": ["type": "boolean"],
                    "force": ["type": "boolean"],
                ], required: ["action"], idempotent: false),
        toolDef("desklux_preset", "Apply or Manage Lighting Presets",
                "Apply lighting presets (daylight, studio, evening, night_oled, darkroom, match, bright, max, custom) or list/save/delete custom presets.",
                [
                    "action": ["type": "string", "enum": ["apply", "list", "save", "delete"]],
                    "preset": ["type": "string"],
                    "nits": ["type": "number"],
                    "lock_to_swift_max": ["type": "boolean"],
                    "include_peer": ["type": "boolean"],
                    "show_osd": ["type": "boolean"],
                    "force": ["type": "boolean"],
                ]),
        toolDef("desklux_display_power", "Control Display Power & Keep-Awake Sleep",
                "Inspect guard status, turn off displays while keeping machines awake, run desk_off (optional Sonos mute), or wake displays across local, peer, or all hosts.",
                [
                    "action": ["type": "string", "enum": ["status", "displays_off_awake", "displays_wake", "desk_off"]],
                    "scope": ["type": "string", "enum": ["all", "local", "peer"]],
                    "mute_sonos": ["type": "boolean"],
                    "delay_ms": ["type": "integer"],
                    "dry_run": ["type": "boolean"],
                ], required: ["action"], destructive: true, idempotent: false),
        toolDef("desklux_calibration", "Inspect & Update Nits Calibration Curves",
                "Read, upsert anchor points, replace curves, adjust scale/trim, reset defaults, or push calibration config to peer.",
                [
                    "action": ["type": "string", "enum": ["get", "upsert_anchor", "set_curve", "set_trim", "reset", "push_to_peer"]],
                    "display": ["type": "string", "enum": ["swift", "legion", "retina", "all"]],
                    "reference_nits": ["type": "number"],
                    "raw_value": ["type": "number"],
                    "legion_wmi": ["type": "integer"],
                    "swift_sdr_percent": ["type": "integer"],
                    "retina_measured_nits": ["type": "number"],
                    "curve": ["type": "array"],
                    "nits_scale": ["type": "number"],
                    "nits_offset": ["type": "number"],
                    "trim_offset": ["type": "integer"],
                    "push_to_peer": ["type": "boolean"],
                ], required: ["action"], destructive: true, idempotent: false),
        toolDef("desklux_peers", "Manage Peer Workstations & Mesh Routes",
                "List configured peer workstations, live-ping a configured, trusted peer (RTT), upsert peer routes (https only), or remove a peer. The mesh token is never sent to a peer URL set here unless its origin is trusted outside this API.",
                [
                    "action": ["type": "string", "enum": ["list", "ping", "upsert", "remove"]],
                    "name": ["type": "string"],
                    "os": ["type": "string", "enum": ["macos", "windows", "linux"]],
                    "url": ["type": "string"],
                    "tailscale_ip": ["type": "string"],
                    "enabled": ["type": "boolean"],
                ], required: ["action"], destructive: true, idempotent: false, openWorld: true),
        toolDef("desklux_sync", "Control Multi-Display & Cross-Peer Sync",
                "Trigger immediate synchronization, toggle auto-sync, set primary source, or push config to peer.",
                [
                    "action": ["type": "string", "enum": ["trigger_sync", "enable_auto_sync", "disable_auto_sync", "set_primary_source", "push_config"]],
                    "source": ["type": "string", "enum": ["auto", "local", "swift", "retina", "legion", "peer"]],
                    "nits": ["type": "number"],
                    "show_osd": ["type": "boolean"],
                    "force": ["type": "boolean"],
                ], required: ["action"], destructive: true, idempotent: false),
        toolDef("desklux_schedule", "Inspect & Configure Brightness Schedules",
                "Read, update, enable, disable, clear, or immediately apply circadian/time-of-day brightness schedules.",
                [
                    "action": ["type": "string", "enum": ["get", "set", "enable", "disable", "apply_now", "clear"]],
                    "enabled": ["type": "boolean"],
                    "mode": ["type": "string", "enum": ["time_of_day", "circadian"]],
                    "entries": ["type": "array"],
                    "force": ["type": "boolean"],
                ], required: ["action"]),
        toolDef("desklux_config", "Read or Update Sanitized Configuration & Guardrails",
                "Inspect current configuration (with tokens redacted) or update whitelisted preferences. Agent guardrails (agent_* keys) are read-only here.",
                [
                    "action": ["type": "string", "enum": ["get", "set"]],
                    "updates": ["type": "object"],
                ], required: ["action"], destructive: true, idempotent: false),
        toolDef("desklux_diagnostics", "Run Non-Destructive Display & Mesh Diagnostics",
                "Verify BetterDisplay loopback TCP, peer reachability, power helpers, and config validity.",
                ["check_peer": ["type": "boolean"]], readOnly: true),
    ]

    private static let resourcesSpec: [[String: Any]] = [
        ["uri": "desklux://status", "name": "Live Unified Desk Display Status", "mimeType": "application/json"],
        ["uri": "desklux://displays", "name": "Connected Displays & Capabilities", "mimeType": "application/json"],
        ["uri": "desklux://calibration", "name": "Per-Display Nits Calibration Curves", "mimeType": "application/json"],
        ["uri": "desklux://config", "name": "Sanitized Configuration (Tokens Redacted)", "mimeType": "application/json"],
    ]

    private static let promptsSpec: [[String: Any]] = [
        ["name": "match-desk-lighting", "description": "Inspect all displays and synchronize them to matching calibrated nits.", "arguments": [["name": "target_nits", "required": false]]],
        ["name": "oled-night-mode", "description": "Engage low-glare OLED night mode across all displays.", "arguments": [["name": "nits", "required": false]]],
        ["name": "calibrate-displays", "description": "Guided multi-display anchor calibration and cross-peer curve sync.", "arguments": [["name": "anchor_nits", "required": false]]],
    ]

    /// A prompt argument used as nits: a finite number from 0 to 10000 (JSON number or numeric text), else the default.
    static func promptNitsArg(_ args: [String: Any], _ key: String, _ fallback: String) -> String {
        var value: Double?
        if let n = args[key] as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID() {
            value = n.doubleValue
        } else if let s = (args[key] as? String)?.trimmingCharacters(in: .whitespaces),
                  s.range(of: "^[0-9]{1,5}(\\.[0-9]{1,3})?$", options: .regularExpression) != nil {
            value = Double(s)
        }
        guard let v = value, v.isFinite, v >= 0, v <= 10000 else { return fallback }
        return v == v.rounded() ? String(Int(v)) : String(format: "%.3g", v)
    }

    private static func getPrompt(name: String, args: [String: Any]) -> [String: Any]? {
        switch name {
        case "match-desk-lighting":
            let nits = promptNitsArg(args, "target_nits", "current reference display luminance")
            return [
                "description": "Synchronize all desk displays to matching calibrated nits.",
                "messages": [["role": "user", "content": ["type": "text", "text": "Call desklux_status to inspect all displays, then match every active monitor to \(nits) using desklux_brightness (match_all or set_nits) and confirm peer sync succeeded."]]],
            ]
        case "oled-night-mode":
            let nits = promptNitsArg(args, "nits", "90")
            return [
                "description": "Switch all displays to low-glare OLED night mode.",
                "messages": [["role": "user", "content": ["type": "text", "text": "Call desklux_preset(action='apply', preset='night_oled') or smoothly ramp to \(nits) nits via desklux_brightness(action='ramp', nits=\(nits)), then verify all displays via desklux_status."]]],
            ]
        case "calibrate-displays":
            let anchor = promptNitsArg(args, "anchor_nits", "240")
            return [
                "description": "Calibrate multi-display nits curves at an anchor point and sync to peer.",
                "messages": [["role": "user", "content": ["type": "text", "text": "Read current curves with desklux_calibration(action='get'), jump all displays to \(anchor) nits with desklux_brightness(action='set_nits', nits=\(anchor)), guide visual matching across Swift, Retina, and Legion, then save and sync via desklux_calibration(action='upsert_anchor', push_to_peer=true)."]]],
            ]
        default:
            return nil
        }
    }

    // MARK: - JSON Serialization Helpers

    private func jsonResp(_ status: Int, _ obj: [String: Any]) -> (Int, String, Data, [String: String]) {
        (status, "application/json", Self.encodeJSON(obj, pretty: false), [:])
    }

    private func rpcResultData(id: Any?, result: [String: Any]) -> Data {
        var env: [String: Any] = ["jsonrpc": "2.0", "result": result]
        if let id { env["id"] = id } else { env["id"] = NSNull() }
        return Self.encodeJSON(env, pretty: false)
    }

    private func rpcErrorData(id: Any?, code: Int, message: String) -> Data {
        var env: [String: Any] = ["jsonrpc": "2.0", "error": ["code": code, "message": message]]
        if let id { env["id"] = id } else { env["id"] = NSNull() }
        return Self.encodeJSON(env, pretty: false)
    }

    private static func sanitizeForJSON(_ value: Any) -> Any {
        if let d = value as? [String: Any] {
            var out: [String: Any] = [:]
            for (k, v) in d { out[k] = sanitizeForJSON(v) }
            return out
        }
        if let a = value as? [Any] {
            return a.map { sanitizeForJSON($0) }
        }
        if value is NSNull || value is String || value is Int || value is Double || value is Bool || value is NSNumber {
            return value
        }
        if case Optional<Any>.none = value {
            return NSNull()
        }
        return String(describing: value)
    }

    private static func encodeJSON(_ obj: [String: Any], pretty: Bool) -> Data {
        let clean = sanitizeForJSON(obj)
        let opts: JSONSerialization.WritingOptions = pretty ? [.prettyPrinted, .sortedKeys] : [.sortedKeys]
        return (try? JSONSerialization.data(withJSONObject: clean, options: opts)) ?? Data("{}".utf8)
    }

    private static func encodeJSONString(_ obj: [String: Any], pretty: Bool) -> String {
        String(data: encodeJSON(obj, pretty: pretty), encoding: .utf8) ?? "{}"
    }

    private static func strArg(_ dict: [String: Any], _ key: String) -> String? {
        if let s = dict[key] as? String { return s }
        if let n = dict[key] as? NSNumber { return n.stringValue }
        return nil
    }

    /// Numeric tool arguments; each must be a finite JSON number (checked once in executeTool).
    static let numericArgKeys = [
        "nits", "percent", "delta", "nits_delta", "duration_ms", "steps", "delay_ms",
        "reference_nits", "raw_value", "legion_wmi", "swift_sdr_percent", "retina_measured_nits",
        "nits_scale", "nits_offset", "trim_offset",
    ]

    /// Name of the first numeric argument that is present but not a finite JSON number, otherwise nil.
    static func firstInvalidNumber(_ args: [String: Any]) -> String? {
        for key in numericArgKeys {
            if let v = args[key], !(v is NSNull), toDouble(v) == nil { return key }
        }
        if let entries = args["entries"] as? [Any] {
            for (i, item) in entries.enumerated() {
                if let e = item as? [String: Any], let v = e["nits"], !(v is NSNull), toDouble(v) == nil {
                    return "entries[\(i)].nits"
                }
            }
        }
        if let curve = args["curve"] as? [Any] {
            for (i, item) in curve.enumerated() {
                guard let pair = item as? [Any] else { continue }
                for j in 0..<min(2, pair.count) where toDouble(pair[j]) == nil {
                    return "curve[\(i)][\(j)]"
                }
            }
        }
        return nil
    }

    private static func intArg(_ dict: [String: Any], _ key: String) -> Int? {
        guard let d = toDouble(dict[key]) else { return nil }
        // Clamp before converting: Int(Double) traps for values outside Int's range.
        return Int(min(max(d, -1_000_000_000), 1_000_000_000).rounded())
    }

    /// The value as a Double only when it is a finite JSON number: strings ("nan", "200"), booleans
    /// and non-finite values are refused (Double("nan") and Int(1e300) would otherwise get through or trap).
    private static func toDouble(_ val: Any?) -> Double? {
        guard let n = val as? NSNumber, CFGetTypeID(n as CFTypeRef) != CFBooleanGetTypeID() else { return nil }
        let d = n.doubleValue
        return d.isFinite ? d : nil
    }

    private static func doubleArg(_ dict: [String: Any], _ key: String) -> Double? {
        toDouble(dict[key])
    }

    private static func boolArg(_ dict: [String: Any], _ key: String) -> Bool? {
        if let b = dict[key] as? Bool { return b }
        if let s = dict[key] as? String {
            let low = s.lowercased()
            if low == "true" || low == "1" { return true }
            if low == "false" || low == "0" { return false }
        }
        return nil
    }
}
