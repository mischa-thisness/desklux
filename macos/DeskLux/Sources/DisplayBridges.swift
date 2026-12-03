import Darwin
import Foundation

struct MacDisplaysSnapshot: Codable, Sendable {
    var betterDisplayReachable: Bool
    var latencyMs: Int
    var error: String?
    var retinaPresent: Bool
    var retinaNits: Double?
    var retinaBrightness01: Double?
    var swiftPresentOnMac: Bool
    var swiftBrightness01: Double?
    var swiftHdrOnMac: Bool

    static let empty = MacDisplaysSnapshot(
        betterDisplayReachable: false,
        latencyMs: 0,
        error: nil,
        retinaPresent: false,
        retinaNits: nil,
        retinaBrightness01: nil,
        swiftPresentOnMac: false,
        swiftBrightness01: nil,
        swiftHdrOnMac: false
    )
}

/// Ultra-fast local BetterDisplay Pro HTTP server client (http://127.0.0.1:55777, <5ms).
/// Uses a direct Darwin POSIX loopback TCP socket instead of URLSession so frequent brightness
/// polling bypasses libnetwork/NECP and emits zero `nw_path_necp_check_for_updates` unified log spam.
final class BetterDisplayClient: Sendable {
    private static let hostPort: UInt16 = 55777
    private let ioQueue = DispatchQueue(label: "us.thisness.desklux.betterdisplay", qos: .userInitiated, attributes: .concurrent)

    init() {}

    private func request(_ pathAndQuery: String) async -> (ok: Bool, body: String) {
        await withCheckedContinuation { cont in
            ioQueue.async {
                cont.resume(returning: Self.loopbackHTTPGet(pathAndQuery: pathAndQuery))
            }
        }
    }

    private static func loopbackHTTPGet(pathAndQuery: String) -> (ok: Bool, body: String) {
        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return (false, "socket error") }
        defer { Darwin.close(fd) }

        var noSigPipe: Int32 = 1
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))

        var tv = timeval(tv_sec: 1, tv_usec: 100_000)
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = hostPort.bigEndian
        addr.sin_addr = in_addr(s_addr: UInt32(0x7F000001).bigEndian) // 127.0.0.1

        let connRes = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                Darwin.connect(fd, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard connRes == 0 else { return (false, "BetterDisplay unreachable") }

        let reqStr = "GET /\(pathAndQuery) HTTP/1.1\r\nHost: 127.0.0.1:\(hostPort)\r\nConnection: close\r\n\r\n"
        let sentOK = reqStr.withCString { cstr -> Bool in
            let total = strlen(cstr)
            var offset = 0
            while offset < total {
                let n = Darwin.send(fd, cstr.advanced(by: offset), total - offset, 0)
                if n <= 0 { return false }
                offset += n
            }
            return true
        }
        guard sentOK else { return (false, "send failed") }

        var rawData = Data()
        var buf = [UInt8](repeating: 0, count: 4096)
        while true {
            let n = Darwin.recv(fd, &buf, buf.count, 0)
            if n > 0 {
                rawData.append(buf, count: n)
                if rawData.count > 65536 { break }
            } else {
                break
            }
        }

        guard let text = String(data: rawData, encoding: .utf8), !text.isEmpty else {
            return (false, "empty response")
        }

        let headerText: String
        let bodyText: String
        if let sep = text.range(of: "\r\n\r\n") {
            headerText = String(text[..<sep.lowerBound])
            bodyText = String(text[sep.upperBound...]).trimmingCharacters(in: .whitespacesAndNewlines)
        } else if let sep = text.range(of: "\n\n") {
            headerText = String(text[..<sep.lowerBound])
            bodyText = String(text[sep.upperBound...]).trimmingCharacters(in: .whitespacesAndNewlines)
        } else {
            return (false, "malformed HTTP response")
        }

        let statusLine = headerText.split(whereSeparator: \.isNewline).first.map(String.init) ?? ""
        let parts = statusLine.split(separator: " ")
        let code = (parts.count >= 2 ? Int(parts[1]) : nil) ?? 0
        if code != 200 || bodyText.isEmpty || bodyText.localizedCaseInsensitiveContains("failed") {
            return (false, bodyText.isEmpty ? "HTTP \(code)" : bodyText)
        }
        return (true, bodyText)
    }

    private func encodeName(_ name: String) -> String {
        name.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? name
    }

    func getState(config: DeskLuxConfig) async -> MacDisplaysSnapshot {
        let t0 = Date()
        let rName = encodeName(config.displays.retina.macName)
        let sName = encodeName(config.displays.swift.macName)

        async let rnReq = request("get?name=\(rName)&brightnessNits")
        async let rbReq = request("get?name=\(rName)&brightness")
        async let sbReq = request("get?name=\(sName)&brightness")
        async let shReq = request("get?name=\(sName)&hdr")

        let (rn, rb, sb, sh) = await (rnReq, rbReq, sbReq, shReq)
        let ms = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))

        let retinaNits = rn.ok ? Double(rn.body).map { ($0 * 10.0).rounded() / 10.0 } : nil
        let retina01 = rb.ok ? Double(rb.body).map { ($0 * 10000.0).rounded() / 10000.0 } : nil
        let swift01 = sb.ok ? Double(sb.body).map { ($0 * 10000.0).rounded() / 10000.0 } : nil
        let swiftHdr = sh.ok && ["on", "1", "true"].contains(sh.body.lowercased())

        let reachable = rn.ok || rb.ok || sb.ok || rn.body.localizedCaseInsensitiveContains("failed")
        return MacDisplaysSnapshot(
            betterDisplayReachable: reachable,
            latencyMs: ms,
            error: reachable ? nil : rn.body,
            retinaPresent: retinaNits != nil || retina01 != nil,
            retinaNits: retinaNits,
            retinaBrightness01: retina01,
            swiftPresentOnMac: swift01 != nil,
            swiftBrightness01: swift01,
            swiftHdrOnMac: swiftHdr
        )
    }

    func getRetinaNitsOnly(config: DeskLuxConfig) async -> Double? {
        let rName = encodeName(config.displays.retina.macName)
        let rn = await request("get?name=\(rName)&brightnessNits")
        guard rn.ok, let val = Double(rn.body) else { return nil }
        return (val * 10.0).rounded() / 10.0
    }

    func setBrightness(
        config: DeskLuxConfig,
        retinaNits: Double?,
        swiftBrightness01: Double?
    ) async -> (ok: Bool, retinaOk: Bool, swiftOk: Bool, latencyMs: Int, detail: String) {
        let t0 = Date()
        let rName = encodeName(config.displays.retina.macName)
        let sName = encodeName(config.displays.swift.macName)

        var details: [String] = []
        var retinaOk = true
        var swiftOk = true

        async let rTask: (ok: Bool, body: String)? = {
            guard let rn = retinaNits else { return nil }
            let clamped = min(max(rn, config.displays.retina.minNits), config.displays.retina.maxNits)
            let val = String(format: "%.1f", clamped)
            return await self.request("set?name=\(rName)&brightnessNits=\(val)")
        }()

        async let sTask: (ok: Bool, body: String)? = {
            guard let sb = swiftBrightness01 else { return nil }
            let clamped = min(max(sb, 0.0), 1.0)
            let val = String(format: "%.3f", clamped)
            return await self.request("set?name=\(sName)&brightness=\(val)")
        }()

        if let rRes = await rTask {
            if rRes.ok {
                details.append("Retina \(Int((retinaNits ?? 0).rounded()))n")
            } else {
                retinaOk = false
                details.append("Retina err: \(rRes.body)")
            }
        }

        if let sRes = await sTask {
            if sRes.ok {
                details.append("Swift \(Int(((swiftBrightness01 ?? 0) * 100.0).rounded()))%")
            } else {
                swiftOk = false
                details.append("Swift err: \(sRes.body)")
            }
        }

        let ms = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))
        return (retinaOk && swiftOk, retinaOk, swiftOk, ms, details.isEmpty ? "no-op" : details.joined(separator: " · "))
    }
}

// MARK: - Windows Peer Mesh Bridge

struct LegionMonitorInfo: Codable, Sendable {
    var role: String?
    var friendlyName: String?
    var hdrSupported: Bool?
    var hdrEnabled: Bool?
    var sdrWhiteLevel: Int?
    var sdrWhiteNits: Double?
    var ddcBrightness: Int?
    var wmiBrightness: Int?
    var controlMode: String?
    var estimatedNits: Double?
}

struct LegionLocalSnapshot: Codable, Sendable {
    var swift: LegionMonitorInfo?
    var legion: LegionMonitorInfo?
}

struct LegionStatusPayload: Codable, Sendable {
    var targetNits: Double?
    var lockToSwiftMax: Bool?
    var followLaptopKeys: Bool?
    var syncPeer: Bool?
    var swiftOwner: String?
    var local: LegionLocalSnapshot?
}

struct LegionPeerSnapshot: Codable, Sendable {
    var online: Bool
    var skipped: Bool
    var latencyMs: Int
    var error: String?
    var payload: LegionStatusPayload?

    static func skipped(_ reason: String) -> LegionPeerSnapshot {
        LegionPeerSnapshot(online: false, skipped: true, latencyMs: 0, error: reason, payload: nil)
    }

    static func offline(_ reason: String, latencyMs: Int = 0) -> LegionPeerSnapshot {
        LegionPeerSnapshot(online: false, skipped: false, latencyMs: latencyMs, error: reason, payload: nil)
    }
}

private struct PeerExecRequest: Encodable {
    let command: String
    let shell: String
    let timeout: Int
}

private struct PeerExecResponse: Decodable {
    let ok: Bool?
    let stdout: String?
    let stderr: String?
    let returncode: Int?
}

/// Binds the peer-mesh bearer token to origins the agent API cannot change.
/// The token authorises remote command execution on the other workstation, while peer URLs in
/// config.json can be edited through the MCP/REST API. The token is therefore only attached to
/// https origins listed in DESKLUX_PEER_URL, DESKLUX_MESH_TRUSTED_ORIGINS, the mesh's own
/// peers.json, or desklux-trusted-origins.txt next to the token file. Never logs the token.
enum MeshTokenGuard {
    static let trustedOriginsFileName = "desklux-trusted-origins.txt"
    static let untrustedHint =
        "The mesh token is only sent to https origins listed in ~/.config/antigravity-mesh/peers.json, " +
        "~/.config/antigravity-mesh/desklux-trusted-origins.txt (one origin per line), " +
        "DESKLUX_PEER_URL or DESKLUX_MESH_TRUSTED_ORIGINS. Add this peer's origin there by hand to enable sync."
    static let untrustedDetail = "Peer URL origin is not trusted for the mesh token (see SECURITY.md)"

    private static var meshDir: URL {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".config/antigravity-mesh")
    }

    /// Normalised "https://host:port" of a URL string, or nil when it is not a plain https URL.
    static func httpsOrigin(_ raw: String?) -> String? {
        guard let raw else { return nil }
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, let url = URL(string: trimmed) else { return nil }
        return httpsOrigin(of: url)
    }

    static func httpsOrigin(of url: URL) -> String? {
        guard let comps = URLComponents(url: url, resolvingAgainstBaseURL: false),
              comps.scheme?.lowercased() == "https",
              comps.user == nil, comps.password == nil,
              var host = comps.host?.lowercased() else { return nil }
        while host.hasSuffix(".") { host.removeLast() }
        guard !host.isEmpty else { return nil }
        return "https://\(host):\(comps.port ?? 443)"
    }

    /// Returns nil when the URL is acceptable as a peer URL, otherwise an error code.
    static func validatePeerURL(_ raw: String) -> String? {
        let clean = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard clean.lowercased().hasPrefix("https://") else { return "invalid_url_scheme" }
        guard httpsOrigin(clean) != nil, let comps = URLComponents(string: clean) else { return "invalid_url" }
        if comps.query != nil || comps.fragment != nil { return "invalid_url" }
        let forbidden = CharacterSet.whitespacesAndNewlines.union(.controlCharacters)
        if clean.unicodeScalars.contains(where: { forbidden.contains($0) }) { return "invalid_url" }
        return nil
    }

    static func loadTrustedOrigins() -> Set<String> {
        let env = ProcessInfo.processInfo.environment
        var candidates: [String] = []
        if let peerUrl = env["DESKLUX_PEER_URL"] { candidates.append(peerUrl) }
        if let list = env["DESKLUX_MESH_TRUSTED_ORIGINS"] {
            candidates.append(contentsOf: list.components(separatedBy: CharacterSet(charactersIn: ", \t\r\n")))
        }

        if let data = try? Data(contentsOf: meshDir.appendingPathComponent("peers.json")),
           let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let peersMap = root["peers"] as? [String: Any] {
            for value in peersMap.values {
                if let obj = value as? [String: Any], let u = obj["url"] as? String {
                    candidates.append(u)
                }
            }
        }

        if let text = try? String(contentsOf: meshDir.appendingPathComponent(trustedOriginsFileName), encoding: .utf8) {
            for rawLine in text.components(separatedBy: .newlines) {
                let beforeComment = rawLine.components(separatedBy: "#").first ?? ""
                let line = beforeComment.trimmingCharacters(in: .whitespacesAndNewlines)
                if !line.isEmpty { candidates.append(line) }
            }
        }

        var origins = Set<String>()
        for candidate in candidates {
            if let origin = httpsOrigin(candidate) { origins.insert(origin) }
        }
        return origins
    }

    static func isTrusted(_ raw: String?) -> Bool {
        guard let origin = httpsOrigin(raw) else { return false }
        return loadTrustedOrigins().contains(origin)
    }

    /// Reads the mesh token (environment first, then the token file). Nil when absent.
    static func loadToken() -> String? {
        if let envTok = ProcessInfo.processInfo.environment["DESKLUX_MESH_TOKEN"]?.trimmingCharacters(in: .whitespacesAndNewlines),
           !envTok.isEmpty {
            return envTok
        }
        let raw = (try? String(contentsOf: meshDir.appendingPathComponent("token"), encoding: .utf8))?
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if let raw, !raw.isEmpty { return raw }
        return nil
    }

    /// The mesh token if, and only if, the request URL points at a trusted https origin; otherwise nil.
    static func token(for url: URL) -> String? {
        guard let origin = httpsOrigin(of: url), loadTrustedOrigins().contains(origin) else { return nil }
        return loadToken()
    }
}

/// The only place that builds values for the cmd.exe / PowerShell command lines sent to the Windows
/// peer's mesh /v1/exec endpoint, which runs any shell string for whoever holds the mesh token.
/// cmd.exe has no reliable quoting (%VAR% expands even inside quotes), so cmd arguments must match a
/// strict allowlist and anything else is refused, never escaped; PowerShell values are single-quoted.
/// Mirrors PeerShellCommand.cs and the desk-off / desk-brightness scripts
/// (spec/contracts/peer-shell-quoting.json). Interim hardening until peers talk to each other's
/// DeskLux API instead (see SECURITY.md).
enum PeerShellCommand {
    private static let cmdAllowed = CharacterSet(
        charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-"
    )

    /// Space-joined cmd.exe arguments, or nil when any argument is empty or outside the allowlist.
    static func cmdArgs(_ args: [String]) -> String? {
        for arg in args {
            guard !arg.isEmpty, arg.unicodeScalars.allSatisfy({ cmdAllowed.contains($0) }) else { return nil }
        }
        return args.joined(separator: " ")
    }

    /// PowerShell single-quoted string literal; PowerShell also treats the typographic single quotes as quotes.
    static func powerShellQuote(_ value: String) -> String {
        var out = "'"
        for ch in value {
            if ch == "'" || ch == "\u{2018}" || ch == "\u{2019}" || ch == "\u{201A}" || ch == "\u{201B}" {
                out.append(ch)
            }
            out.append(ch)
        }
        out.append("'")
        return out
    }

    /// Last check before a command leaves the process: non-empty, one line, no control characters.
    static func isAcceptable(_ command: String) -> Bool {
        !command.isEmpty && !command.unicodeScalars.contains { $0.value < 0x20 || $0.value == 0x7F }
    }
}

/// Peer requests never follow redirects, so an authenticated request cannot be bounced to another host.
final class PeerNoRedirectDelegate: NSObject, URLSessionTaskDelegate {
    func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest,
        completionHandler: @escaping (URLRequest?) -> Void
    ) {
        completionHandler(nil)
    }
}

/// Keep-alive HTTPS client for the Windows Peer Mesh host (:8443/v1/exec -> DeskLuxWin.exe).
/// Resolves peer endpoint dynamically from ~/.config/desk-brightness/config.json &
/// ~/.config/antigravity-mesh/peers.json + token; NEVER logs or prints bearer tokens.
/// The mesh token is only held and sent when the resolved peer URL is a trusted https origin
/// (see MeshTokenGuard); a peer URL set through the agent API alone never receives it.
final class PeerLegionBridge: Sendable {
    /// DeskLuxWin.exe on the Windows peer: the install folder written by windows/install.ps1, else the
    /// publish folder of a checkout at the old default location (deprecated; run install.ps1 there).
    private static let legionExe = #"%LOCALAPPDATA%\Programs\DeskLux\DeskLuxWin.exe"#
    private static let legionExeLegacy = #"%USERPROFILE%\Projects\desklux\windows\DeskLuxWin\publish\DeskLuxWin.exe"#  // hygiene: allow (legacy install path, kept for upgrades)

    /// cmd.exe command line that runs DeskLuxWin.exe with `args` from whichever location exists,
    /// or nil when an argument is outside PeerShellCommand's cmd allowlist.
    static func legionCommand(_ args: [String]) -> String? {
        guard let joined = PeerShellCommand.cmdArgs(args) else { return nil }
        return "if exist \"\(legionExe)\" (\"\(legionExe)\" \(joined)) else (\"\(legionExeLegacy)\" \(joined))"
    }
    private static let validDisplays: Set<String> = ["swift", "retina", "legion"]
    private static let validPatchModes: Set<String> = ["split", "white", "gray", "ui", "off"]

    private let session: URLSession
    private let lock = NSLock()
    private nonisolated(unsafe) var peerName: String = "win-peer"
    private nonisolated(unsafe) var peerURL: String?
    private nonisolated(unsafe) var bearerToken: String?
    private nonisolated(unsafe) var trustedOrigin: String?
    private nonisolated(unsafe) var tokenWithheldFlag: Bool = false
    private nonisolated(unsafe) var offlineCooldownUntil: Date = .distantPast

    init(config: DeskLuxConfig? = nil) {
        let cfg = URLSessionConfiguration.default
        cfg.timeoutIntervalForRequest = 4.5
        cfg.timeoutIntervalForResource = 6.0
        cfg.httpMaximumConnectionsPerHost = 4
        cfg.requestCachePolicy = .reloadIgnoringLocalAndRemoteCacheData
        cfg.urlCache = nil
        self.session = URLSession(configuration: cfg, delegate: PeerNoRedirectDelegate(), delegateQueue: nil)
        reloadCredentials(config: config)
    }

    var currentPeerName: String {
        lock.withLock { peerName }
    }

    var currentPeerURL: String? {
        lock.withLock { peerURL }
    }

    func reloadCredentials(config: DeskLuxConfig? = nil) {
        let effectiveCfg = config ?? DeskLuxConfig.load()
        let resolved = effectiveCfg.resolveWindowsPeerEndpoint()

        // The token is kept in memory only when the resolved peer URL is a trusted https origin.
        let origin = MeshTokenGuard.httpsOrigin(resolved.url)
        var trusted = false
        if let origin { trusted = MeshTokenGuard.loadTrustedOrigins().contains(origin) }
        let loadedToken: String? = trusted ? MeshTokenGuard.loadToken() : nil

        lock.lock()
        peerName = resolved.name.isEmpty ? "win-peer" : resolved.name
        peerURL = resolved.url
        bearerToken = loadedToken
        trustedOrigin = trusted ? origin : nil
        tokenWithheldFlag = resolved.url != nil && !trusted
        lock.unlock()
    }

    var isConfigured: Bool {
        lock.withLock { peerURL != nil && bearerToken != nil }
    }

    /// True when a peer URL is configured but its origin is not trusted for the mesh token.
    var tokenWithheld: Bool {
        lock.withLock { tokenWithheldFlag }
    }

    func clearOfflineCooldown() {
        lock.withLock { offlineCooldownUntil = .distantPast }
    }

    private func isInCooldown() -> Bool {
        lock.withLock { Date() < offlineCooldownUntil }
    }

    private func setCooldown(seconds: TimeInterval) {
        lock.withLock { offlineCooldownUntil = Date().addingTimeInterval(seconds) }
    }

    private static func sanitizeDisplay(_ display: String?) -> String? {
        guard let raw = display?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(),
              validDisplays.contains(raw) else { return nil }
        return raw
    }

    func ping(overrideURL: String? = nil) async -> (online: Bool, latencyMs: Int, detail: String) {
        let t0 = Date()
        let (_, base, _, _) = snapshotCredentials()
        let targetBase = overrideURL?.trimmingCharacters(in: CharacterSet(charactersIn: "/ \n\t")) ?? base
        // Detail is a fixed code: status lines and error text from another host are not passed on.
        guard let targetBase, !targetBase.isEmpty, let url = URL(string: "\(targetBase)/health") else {
            return (false, 0, "peer_not_configured")
        }
        guard MeshTokenGuard.httpsOrigin(of: url) != nil else {
            return (false, 0, "peer_url_not_https")
        }
        var req = URLRequest(url: url)
        req.httpMethod = "GET"
        req.timeoutInterval = 2.5
        // Authorization is attached only for trusted origins; any other peer gets a plain health probe.
        if let token = MeshTokenGuard.token(for: url) { req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        do {
            let (_, resp) = try await session.data(for: req)
            let ms = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))
            let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
            return ((200..<300).contains(code), ms, (200..<300).contains(code) ? "online" : "http_error")
        } catch {
            let ms = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))
            return (false, ms, "unreachable")
        }
    }

    func getStatus(respectCooldown: Bool = false) async -> LegionPeerSnapshot {
        if respectCooldown && isInCooldown() {
            return .offline("Offline (cooldown)")
        }
        let t0 = Date()
        let res = await execLegionCli(["status", "--local", "--json"], timeoutSec: 5)
        let ms = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))

        guard res.ok else {
            setCooldown(seconds: 4.0)
            return .offline(res.error, latencyMs: ms)
        }
        clearOfflineCooldown()

        guard let data = res.stdout.data(using: .utf8),
              let payload = try? JSONDecoder().decode(LegionStatusPayload.self, from: data) else {
            return LegionPeerSnapshot(
                online: true,
                skipped: false,
                latencyMs: ms,
                error: "Unparseable status JSON",
                payload: nil
            )
        }

        return LegionPeerSnapshot(
            online: true,
            skipped: false,
            latencyMs: ms,
            error: nil,
            payload: payload
        )
    }

    func setNits(
        _ nits: Double,
        onlyDisplay: String? = nil,
        respectCooldown: Bool = false
    ) async -> (ok: Bool, latencyMs: Int, detail: String) {
        let peerLabel = currentPeerName
        if respectCooldown && isInCooldown() {
            return (false, 0, "\(peerLabel) offline")
        }
        // Int(Double) traps on NaN or out-of-range values; never let one reach it.
        guard nits.isFinite else { return (false, 0, "invalid nits value") }
        let t0 = Date()
        let intNits = Int(min(max(nits, 0), 10_000).rounded())
        var setArgs = ["set", String(intNits), "--local", "--json"]
        if let disp = Self.sanitizeDisplay(onlyDisplay) {
            setArgs += ["--display", disp]
        }
        let res = await execLegionCli(setArgs, timeoutSec: 5)
        let ms = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))
        if res.ok {
            clearOfflineCooldown()
            return (true, ms, "synced \(intNits)n")
        } else {
            setCooldown(seconds: 4.0)
            return (false, ms, res.error)
        }
    }

    func setLegionWmiDirect(
        _ wmiPercent: Int,
        config: DeskLuxConfig
    ) async -> (ok: Bool, latencyMs: Int, detail: String) {
        let clamped = min(max(wmiPercent, 0), 100)
        let t0 = Date()
        let rawRes = await execLegionCli(
            ["set", String(clamped), "--display", "legion", "--raw", "--local", "--json"],
            timeoutSec: 5
        )
        let rawMs = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))
        if rawRes.ok {
            clearOfflineCooldown()
            return (true, rawMs, "WMI \(clamped)%")
        }
        if let cmdNits = config.legionWmiToTargetCommandNits(clamped), !config.lockToSwiftMax || Double(cmdNits) <= config.displays.swift.maxSdrNits {
            let r = await setNits(Double(cmdNits), onlyDisplay: "legion", respectCooldown: false)
            if r.ok { return (true, r.latencyMs, "WMI \(clamped)%") }
        }
        let ps = "(Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorBrightnessMethods).WmiSetBrightness(1, \(clamped)); Write-Output 'OK'"
        let res = await execOnLegion(command: ps, shell: "powershell", timeoutSec: 5)
        let ms = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))
        if res.ok && res.stdout.contains("OK") {
            clearOfflineCooldown()
            return (true, ms, "WMI \(clamped)%")
        }
        return (false, ms, res.error)
    }

    func setSwiftDirectOnLegion(
        value: Double,
        isHdr: Bool,
        config: DeskLuxConfig
    ) async -> (ok: Bool, latencyMs: Int, detail: String) {
        let clampedVal: Int
        if isHdr {
            clampedVal = Int(min(max(value.rounded(), config.displays.swift.minHdrSdrWhiteNits), config.displays.swift.maxHdrSdrWhiteNits))
        } else {
            clampedVal = Int(min(max(value.rounded(), 0.0), 100.0))
        }
        let label = isHdr ? "\(clampedVal) nits" : "\(clampedVal)%"
        let t0 = Date()
        let rawRes = await execLegionCli(
            ["set", String(clampedVal), "--display", "swift", "--raw", "--local", "--json"],
            timeoutSec: 5
        )
        let rawMs = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))
        if rawRes.ok {
            clearOfflineCooldown()
            return (true, rawMs, label)
        }
        let nits = isHdr ? Double(clampedVal) : config.swiftSdrPercentToNits(Double(clampedVal))
        let r = await setNits(nits, onlyDisplay: "swift", respectCooldown: false)
        return (r.ok, r.latencyMs, r.ok ? label : r.detail)
    }

    /// PowerShell command for the Windows peer that merges `pushJSON` (from
    /// `DeskLuxConfig.toPeerPushJSONString()`) into its config.json: only `peerPushKeys` are copied,
    /// every other key on the peer stays as it is. An unreadable or non-object config.json, or any
    /// failed step, stops the script before the file is replaced; SYNCED is printed only on success.
    /// Works in Windows PowerShell 5.1 (System.Array type data removed so arrays serialize as arrays)
    /// and in PowerShell 7.
    static func configPushCommand(pushJSON: String) -> String {
        let b64 = Data(pushJSON.utf8).base64EncodedString()
        let keys = DeskLuxConfig.peerPushKeys.map { PeerShellCommand.powerShellQuote($0) }.joined(separator: ", ")
        return """
        $ErrorActionPreference = 'Stop'; $tmp = $null; try { \
        $dir = Join-Path $env:USERPROFILE '.config\\desk-brightness'; \
        New-Item -ItemType Directory -Force -Path $dir | Out-Null; \
        $dst = Join-Path $dir 'config.json'; \
        Remove-TypeData -TypeName System.Array -ErrorAction SilentlyContinue; \
        $inc = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(\(PeerShellCommand.powerShellQuote(b64)))) | ConvertFrom-Json; \
        if (Test-Path -LiteralPath $dst) { $cur = [IO.File]::ReadAllText($dst) | ConvertFrom-Json; \
        if ($cur -isnot [Management.Automation.PSCustomObject]) { throw 'config.json is not a JSON object' } } \
        else { $cur = [pscustomobject]@{} }; \
        foreach ($k in @(\(keys))) { if ($null -ne $inc.PSObject.Properties[$k]) { \
        $cur | Add-Member -NotePropertyName $k -NotePropertyValue $inc.$k -Force } }; \
        $tmp = Join-Path $dir ('config.json.' + $PID + '.tmp'); \
        [IO.File]::WriteAllText($tmp, ($cur | ConvertTo-Json -Depth 64), (New-Object Text.UTF8Encoding $false)); \
        Move-Item -Force -LiteralPath $tmp -Destination $dst; $tmp = $null; \
        Write-Output 'SYNCED' } \
        catch { if ($tmp) { Remove-Item -Force -LiteralPath $tmp -ErrorAction SilentlyContinue }; \
        [Console]::Error.WriteLine($_.Exception.Message); exit 1 }
        """
    }

    /// Pushes this Mac's calibration (`DeskLuxConfig.peerPushKeys`) to the Windows peer, which merges
    /// it into its own config.json. Tokens, agent guardrails and peers are never sent.
    func pushConfigToLegion(_ config: DeskLuxConfig) async -> (ok: Bool, detail: String) {
        // Never push settings that did not come from a readable local file.
        let loadStatus = DeskLuxConfig.lastLoadStatus
        guard loadStatus.valid else {
            return (false, "local config unreadable, not pushed (\(loadStatus.error ?? "unknown error"))")
        }
        let peerLabel = currentPeerName
        guard let pushJSON = config.toPeerPushJSONString() else {
            return (false, "config encode failed")
        }
        let ps = Self.configPushCommand(pushJSON: pushJSON)
        let res = await execOnLegion(command: ps, shell: "powershell", timeoutSec: 6)
        let ok = res.ok && res.stdout.contains("SYNCED")
        if ok { clearOfflineCooldown() }
        return (ok, ok ? "config pushed to \(peerLabel)" : res.error)
    }

    func toggleLegionCalibrationUI() async -> (ok: Bool, detail: String) {
        let res = await execLegionCli(["calibrate-ui"], timeoutSec: 5)
        return (res.ok, res.ok ? "Peer calibration patches toggled" : res.error)
    }

    func setLegionCalibrationOverlay(mode: String) async -> (ok: Bool, detail: String) {
        let clean = mode.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let safeMode = Self.validPatchModes.contains(clean) ? clean : "split"
        let res = await execLegionCli(["patch", safeMode], timeoutSec: 4)
        return (res.ok, res.ok ? "Peer patch → \(safeMode)" : res.error)
    }

    private func snapshotCredentials() -> (String, String?, String?, String?) {
        lock.withLock { (peerName, peerURL, bearerToken, trustedOrigin) }
    }

    /// Runs DeskLuxWin.exe on the peer with allowlisted arguments (see PeerShellCommand).
    private func execLegionCli(_ args: [String], timeoutSec: Int) async -> (ok: Bool, stdout: String, error: String) {
        guard let command = Self.legionCommand(args) else {
            return (false, "", "invalid peer command argument")
        }
        return await execOnLegion(command: command, shell: "cmd", timeoutSec: timeoutSec)
    }

    private func execOnLegion(
        command: String,
        shell: String,
        timeoutSec: Int
    ) async -> (ok: Bool, stdout: String, error: String) {
        guard PeerShellCommand.isAcceptable(command) else {
            return (false, "", "invalid peer command")
        }
        let (_, base, token, trusted) = snapshotCredentials()

        guard let base, let token, let url = URL(string: "\(base)/v1/exec") else {
            return (false, "", tokenWithheld ? MeshTokenGuard.untrustedDetail : "Mesh credentials missing")
        }
        // Last check on the exact URL being requested: the token never leaves for any other origin.
        guard let trusted, MeshTokenGuard.httpsOrigin(of: url) == trusted else {
            return (false, "", MeshTokenGuard.untrustedDetail)
        }

        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.timeoutInterval = Double(min(max(timeoutSec, 2), 5))
        req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        req.setValue("application/json; charset=utf-8", forHTTPHeaderField: "Content-Type")
        req.setValue("application/json", forHTTPHeaderField: "Accept")

        let payload = PeerExecRequest(command: command, shell: shell, timeout: timeoutSec)
        guard let body = try? JSONEncoder().encode(payload) else {
            return (false, "", "JSON encode error")
        }
        req.httpBody = body

        do {
            let (data, resp) = try await session.data(for: req)
            let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
            guard (200..<300).contains(code) else {
                return (false, "", "HTTP \(code)")
            }
            guard let decoded = try? JSONDecoder().decode(PeerExecResponse.self, from: data) else {
                return (false, "", "Invalid peer JSON")
            }
            let ok = decoded.ok ?? false
            let out = (decoded.stdout ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            // The peer's stderr is not passed on: it ends up in tool results that agents read, so a
            // compromised peer could use it to plant instructions. Callers get a fixed code instead.
            return (ok, out, ok ? "" : "peer_exec_failed")
        } catch let urlErr as URLError {
            switch urlErr.code {
            case .timedOut, .cannotConnectToHost, .networkConnectionLost, .notConnectedToInternet, .cannotFindHost:
                return (false, "", "Offline / unreachable")
            default:
                return (false, "", "peer_request_failed")
            }
        } catch {
            return (false, "", "peer_request_failed")
        }
    }
}
