import Foundation

/// Locates the helpers that ship inside DeskLux.app (macos/install.sh and build.sh put them there):
/// the bundle copy is preferred, the hand-copied ~/.local/bin location of older installs is the
/// fallback. A git checkout at a fixed path is never searched.
enum DeskLuxHelpers {
    static var legacyBinDirectory: URL {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".local/bin")
    }

    /// Contents/Resources/<relativePath> of the running bundle, or nil when not running from a bundle.
    static func bundledResource(_ relativePath: String) -> String? {
        guard Bundle.main.bundleURL.pathExtension == "app", let res = Bundle.main.resourceURL else { return nil }
        return res.appendingPathComponent(relativePath).path
    }

    /// Contents/Helpers/<name> of the running bundle, or nil when not running from a bundle.
    static func bundledHelper(_ name: String) -> String? {
        guard Bundle.main.bundleURL.pathExtension == "app" else { return nil }
        return Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/\(name)").path
    }

    /// First executable of the bundled path and ~/.local/bin/<legacyName>; the bundled path
    /// (or the legacy one outside a bundle) when neither exists, for error messages.
    static func resolve(bundled: String?, legacyName: String) -> String {
        let legacy = legacyBinDirectory.appendingPathComponent(legacyName).path
        for candidate in [bundled, legacy].compactMap({ $0 }) where FileManager.default.isExecutableFile(atPath: candidate) {
            return candidate
        }
        return bundled ?? legacy
    }
}

struct DeskStatusReport: Codable, Sendable {
    var localHost: String
    var peerHost: String
    var targetNits: Double
    var lockToSwiftMax: Bool
    var followLaptopKeys: Bool
    var syncPeer: Bool
    var primarySource: String
    var swiftOwner: String
    var mac: MacDisplaysSnapshot
    var legion: LegionPeerSnapshot
}

struct ApplyResult: Codable, Sendable {
    var targetNits: Double
    var retinaOk: Bool
    var retinaTargetNits: Double
    var swiftOwner: String
    var swiftOk: Bool
    var swiftDetail: String
    var legionOk: Bool
    var legionSkipped: Bool
    var legionLatencyMs: Int
    var legionDetail: String
    var macLatencyMs: Int
    var totalMs: Int
}

struct DisplaysOffResult: Codable, Sendable {
    var ok: Bool
    var keepAwake: Bool
    var muteSonos: Bool
    var dryRun: Bool
    var includePeer: Bool
    var scope: String
    var detail: String
    var rawJson: String
    var totalMs: Int
}

/// Orchestrates synchronized nits-calibrated brightness across:
///  1. External Reference OLED ("Swift") — local BetterDisplay HTTP (:55777) on macOS OR Peer Mesh -> DeskLuxWin.exe
///  2. MacBook Pro Liquid Retina XDR ("Retina") — local BetterDisplay HTTP (:55777, <20ms)
///  3. Windows Laptop OLED ("Legion") — Tailscale Peer Mesh (:8443) -> DeskLuxWin.exe
final class DeskLuxCoordinator: Sendable {
    let betterDisplay = BetterDisplayClient()
    let legionBridge = PeerLegionBridge()

    func getStatus(config: DeskLuxConfig, queryPeer: Bool = true) async -> DeskStatusReport {
        legionBridge.reloadCredentials(config: config)
        let localHost = config.resolveLocalHostName()
        let peerHost = legionBridge.currentPeerName

        async let macTask = betterDisplay.getState(config: config)
        async let legTask: LegionPeerSnapshot = queryPeer
            ? legionBridge.getStatus(respectCooldown: false)
            : .skipped("local-only")

        let (mac, leg) = await (macTask, legTask)

        let swiftOwner: String
        if mac.swiftPresentOnMac {
            swiftOwner = localHost
        } else if leg.online && leg.payload?.local?.swift != nil {
            swiftOwner = peerHost
        } else {
            swiftOwner = "none"
        }

        return DeskStatusReport(
            localHost: localHost,
            peerHost: peerHost,
            targetNits: config.targetNits,
            lockToSwiftMax: config.lockToSwiftMax,
            followLaptopKeys: config.followLaptopKeys,
            syncPeer: config.syncPeer,
            primarySource: config.primarySource,
            swiftOwner: swiftOwner,
            mac: mac,
            legion: leg
        )
    }

    func applyTargetNits(
        _ requestedNits: Double,
        config: inout DeskLuxConfig,
        includePeer: Bool = true,
        onlyDisplay: String? = nil,
        saveConfig: Bool = true
    ) async -> ApplyResult {
        let t0 = Date()
        legionBridge.reloadCredentials(config: config)
        let localHost = config.resolveLocalHostName()
        let peerHost = legionBridge.currentPeerName

        let targetNits = config.clampTargetNits(requestedNits)
        let normOnly = onlyDisplay?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let doRetina = normOnly == nil || normOnly == "retina"
        let doSwift = normOnly == nil || normOnly == "swift"
        let doLegion = normOnly == nil || normOnly == "legion"

        let macState = await betterDisplay.getState(config: config)
        let swiftOnMac = macState.swiftPresentOnMac

        let retinaTarget = config.nitsToRetinaNits(targetNits)
        let swiftMac01: Double? = (doSwift && swiftOnMac)
            ? Double(config.nitsToSwiftSdrPercent(targetNits)) / 100.0
            : nil

        let shouldCallLegion = includePeer && config.syncPeer && (doLegion || (doSwift && !swiftOnMac))
        let legionOnlyArg: String? = {
            if normOnly == "legion" { return "legion" }
            if normOnly == "swift" && !swiftOnMac { return "swift" }
            if normOnly == nil && swiftOnMac { return "legion" }
            return nil
        }()

        let cfgSnapshot = config
        async let macWork: (ok: Bool, retinaOk: Bool, swiftOk: Bool, latencyMs: Int, detail: String)? = {
            let rArg: Double? = doRetina ? retinaTarget : nil
            guard rArg != nil || swiftMac01 != nil else { return nil }
            return await self.betterDisplay.setBrightness(config: cfgSnapshot, retinaNits: rArg, swiftBrightness01: swiftMac01)
        }()

        async let legWork: (ok: Bool, latencyMs: Int, detail: String)? = {
            guard shouldCallLegion else { return nil }
            return await self.legionBridge.setNits(targetNits, onlyDisplay: legionOnlyArg, respectCooldown: false)
        }()

        let macRes = await macWork
        let legRes = await legWork

        let swiftOwner: String
        let swiftOk: Bool
        let swiftDetail: String
        if !doSwift {
            swiftOwner = swiftOnMac ? localHost : peerHost
            swiftOk = true
            swiftDetail = "skipped"
        } else if swiftOnMac {
            swiftOwner = localHost
            swiftOk = macRes?.swiftOk ?? false
            swiftDetail = "\(localHost) BetterDisplay: \(Int(((swiftMac01 ?? 0) * 100.0).rounded()))%"
        } else if let lr = legRes, lr.ok {
            swiftOwner = peerHost
            swiftOk = true
            swiftDetail = "\(peerHost): \(lr.detail)"
        } else {
            swiftOwner = shouldCallLegion ? peerHost : "none"
            swiftOk = false
            swiftDetail = legRes?.detail ?? "peer skipped"
        }

        if saveConfig && normOnly == nil {
            config.targetNits = targetNits
            config.save()
        }

        let totalMs = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))
        return ApplyResult(
            targetNits: targetNits,
            retinaOk: macRes?.retinaOk ?? !doRetina,
            retinaTargetNits: retinaTarget,
            swiftOwner: swiftOwner,
            swiftOk: swiftOk,
            swiftDetail: swiftDetail,
            legionOk: legRes?.ok ?? !doLegion,
            legionSkipped: !shouldCallLegion,
            legionLatencyMs: legRes?.latencyMs ?? 0,
            legionDetail: legRes?.detail ?? (includePeer ? "peer sync disabled" : "local-only"),
            macLatencyMs: macRes?.latencyMs ?? 0,
            totalMs: totalMs
        )
    }

    func saveCalibrationPoint(
        config incomingConfig: DeskLuxConfig,
        referenceNits: Double,
        legionWmi: Int?,
        retinaMeasuredNits: Double?,
        swiftSdrPercent: Int?,
        pushToLegion: Bool
    ) async -> (ok: Bool, message: String, updatedConfig: DeskLuxConfig) {
        var cfg = incomingConfig
        legionBridge.reloadCredentials(config: cfg)
        let peerHost = legionBridge.currentPeerName
        var notes: [String] = []
        let refNits = min(max(referenceNits.rounded(), 15.0), 500.0)

        if let wmi = legionWmi {
            let cleanWmi = min(max(wmi - cfg.displays.legion.trimOffset, 0), 100)
            DeskLuxConfig.upsertCurvePoint(&cfg.displays.legion.wmiCurve, nits: refNits, rawValue: Double(cleanWmi))
            notes.append("Legion[\(Int(refNits))n→\(cleanWmi)%]")
        }

        if let swPct = swiftSdrPercent {
            let cleanPct = min(max(swPct, 0), 100)
            DeskLuxConfig.upsertCurvePoint(&cfg.displays.swift.sdrCurve, nits: refNits, rawValue: Double(cleanPct))
            notes.append("Swift[\(Int(refNits))n→\(cleanPct)%]")
        }

        if let retActual = retinaMeasuredNits, refNits >= 40.0 {
            let newScale = min(max(((retActual / refNits) * 1000.0).rounded() / 1000.0, 0.60), 1.60)
            cfg.displays.retina.nitsScale = newScale
            cfg.displays.retina.nitsOffset = 0.0
            notes.append(String(format: "Retina[%.3fx]", newScale))
        }

        cfg.targetNits = refNits
        cfg.save()

        if pushToLegion {
            let (ok, detail) = await legionBridge.pushConfigToLegion(cfg)
            notes.append(ok ? "synced→\(peerHost)" : "peer sync skipped (\(detail))")
        }

        return (true, notes.joined(separator: " · "), cfg)
    }

    func turnOffAllDisplaysKeepAwake(
        config: DeskLuxConfig,
        includePeer: Bool = true,
        delayMs: Int = 220,
        dryRun: Bool = false
    ) async -> DisplaysOffResult {
        await turnOffDisplays(
            config: config,
            scope: includePeer ? "all" : "local",
            keepAwake: true,
            muteSonos: false,
            delayMs: delayMs,
            dryRun: dryRun
        )
    }

    func turnOffDisplays(
        config: DeskLuxConfig,
        scope: String = "all",
        keepAwake: Bool = true,
        muteSonos: Bool = false,
        delayMs: Int = 220,
        dryRun: Bool = false
    ) async -> DisplaysOffResult {
        let t0 = Date()
        legionBridge.reloadCredentials(config: config)
        let localHost = config.resolveLocalHostName()
        let peerHost = legionBridge.currentPeerName
        let normScope = ["all", "local", "peer"].contains(scope.lowercased()) ? scope.lowercased() : "all"
        let includeLocal = normScope != "peer"
        let syncRemote = (normScope == "peer" || (normScope == "all" && config.syncPeer))
        let scriptPath = Self.resolveDeskOffScriptPath()

        let args = Self.deskOffArgs(
            includeLocal: includeLocal, includePeer: syncRemote, keepAwake: keepAwake,
            muteSonos: muteSonos, delayMs: delayMs, dryRun: dryRun
        )

        let (ok, out, err) = await runSubprocess(executable: scriptPath, arguments: args, timeoutSeconds: 12.0)
        let ms = max(1, Int(Date().timeIntervalSince(t0) * 1000.0))
        let scopeDesc: String
        switch normScope {
        case "local": scopeDesc = "\(localHost) only"
        case "peer": scopeDesc = "\(peerHost) only"
        default: scopeDesc = syncRemote ? "\(localHost) + \(peerHost)" : "\(localHost) only"
        }

        let summary: String
        if ok {
            summary = dryRun
                ? "Dry-run OK (\(scopeDesc)\(keepAwake ? " · keep-awake" : ""))"
                : (syncRemote && includeLocal
                    ? (keepAwake ? "All mesh displays off · machines awake" : "Desk off complete")
                    : (keepAwake ? "\(scopeDesc) displays off · awake" : "\(scopeDesc) displays off"))
        } else {
            summary = err.isEmpty ? "desk-off failed" : err
        }
        return DisplaysOffResult(
            ok: ok,
            keepAwake: keepAwake,
            muteSonos: muteSonos,
            dryRun: dryRun,
            includePeer: syncRemote,
            scope: normScope,
            detail: summary,
            rawJson: out,
            totalMs: ms
        )
    }

    func wakeAllDisplays(config: DeskLuxConfig, includePeer: Bool = true, scope: String = "all") async -> (ok: Bool, detail: String, rawJson: String) {
        let normScope = ["all", "local", "peer"].contains(scope.lowercased()) ? scope.lowercased() : "all"
        let includeLocal = normScope != "peer"
        let syncRemote = (normScope == "peer" || (includePeer && config.syncPeer)) && normScope != "local"
        let scriptPath = Self.resolveDeskOffScriptPath()
        let args = Self.deskWakeArgs(includeLocal: includeLocal, includePeer: syncRemote)
        let (ok, out, err) = await runSubprocess(executable: scriptPath, arguments: args, timeoutSeconds: 8.0)
        let detail = ok ? (syncRemote && includeLocal ? "Mesh displays woken" : "Displays woken") : (err.isEmpty ? "wake failed" : err)
        return (ok, detail, out)
    }

    func getDisplayPowerStatus() async -> (ok: Bool, rawJson: String) {
        let bin = Self.resolveDisplayOffKbdPath()
        guard FileManager.default.isExecutableFile(atPath: bin) else {
            return (false, "{\"keep_awake_guard_running\":false,\"helper_installed\":false}")
        }
        let (ok, out, _) = await runSubprocess(executable: bin, arguments: ["--status"], timeoutSeconds: 3.0)
        return (ok, out.isEmpty ? "{\"keep_awake_guard_running\":false}" : out)
    }

    /// Arguments for macos/cli/desk-off. The expected lists live in spec/contracts/desk-off-argv.json,
    /// which pytest parses with desk-off's own argparse parser.
    static func deskOffArgs(
        includeLocal: Bool, includePeer: Bool, keepAwake: Bool, muteSonos: Bool, delayMs: Int, dryRun: Bool
    ) -> [String] {
        var args = ["--delay", String(min(max(delayMs, 0), 30000)), "--json"]
        if keepAwake { args.append("--keep-awake") }
        if !muteSonos { args.append("--no-mute") }
        if !includePeer { args.append("--no-legion") }
        if !includeLocal { args.append("--no-mac") }
        if dryRun { args.append("--dry-run") }
        return args
    }

    /// Arguments for `desk-off --wake`; see `deskOffArgs`.
    static func deskWakeArgs(includeLocal: Bool, includePeer: Bool) -> [String] {
        var args = ["--wake", "--json"]
        if !includePeer { args.append("--no-legion") }
        if !includeLocal { args.append("--no-mac") }
        return args
    }

    /// desk-off ships inside the running app bundle (Contents/Resources/bin, see macos/install.sh);
    /// the hand-copied ~/.local/bin location of older installs is the fallback.
    static func resolveDeskOffScriptPath() -> String {
        DeskLuxHelpers.resolve(bundled: DeskLuxHelpers.bundledResource("bin/desk-off"), legacyName: "desk-off")
    }

    /// display-off-kbd ships signed inside the running app bundle (Contents/Helpers, built by
    /// `build.sh --with-display-off`); the hand-copied ~/.local/bin location is the fallback.
    static func resolveDisplayOffKbdPath() -> String {
        DeskLuxHelpers.resolve(bundled: DeskLuxHelpers.bundledHelper("display-off-kbd"), legacyName: "display-off-kbd")
    }

    /// Runs a subprocess while draining stdout/stderr concurrently (avoiding pipe deadlocks) with a hard timeout.
    private func runSubprocess(
        executable: String,
        arguments: [String],
        timeoutSeconds: TimeInterval = 12.0
    ) async -> (ok: Bool, stdout: String, stderr: String) {
        await withCheckedContinuation { cont in
            DispatchQueue.global(qos: .userInitiated).async {
                let proc = Process()
                proc.executableURL = URL(fileURLWithPath: executable)
                proc.arguments = arguments
                let outPipe = Pipe()
                let errPipe = Pipe()
                proc.standardOutput = outPipe
                proc.standardError = errPipe

                let exitSema = DispatchSemaphore(value: 0)
                proc.terminationHandler = { _ in exitSema.signal() }

                do {
                    try proc.run()
                } catch {
                    proc.terminationHandler = nil
                    cont.resume(returning: (false, "", error.localizedDescription))
                    return
                }

                let readGroup = DispatchGroup()
                let dataLock = NSLock()
                var outData = Data()
                var errData = Data()

                readGroup.enter()
                DispatchQueue.global(qos: .userInitiated).async {
                    let d = outPipe.fileHandleForReading.readDataToEndOfFile()
                    dataLock.withLock { outData = d }
                    readGroup.leave()
                }
                readGroup.enter()
                DispatchQueue.global(qos: .userInitiated).async {
                    let d = errPipe.fileHandleForReading.readDataToEndOfFile()
                    dataLock.withLock { errData = d }
                    readGroup.leave()
                }

                let timedOut = exitSema.wait(timeout: .now() + timeoutSeconds) == .timedOut
                if timedOut {
                    proc.terminate()
                    _ = exitSema.wait(timeout: .now() + 1.0)
                }

                _ = readGroup.wait(timeout: .now() + 1.5)
                let (oBytes, eBytes) = dataLock.withLock { (outData, errData) }
                let outStr = String(data: oBytes, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                let errStr = String(data: eBytes, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                if timedOut {
                    cont.resume(returning: (false, outStr, errStr.isEmpty ? "subprocess timed out" : errStr))
                } else {
                    cont.resume(returning: (proc.terminationStatus == 0, outStr, errStr))
                }
            }
        }
    }
}

// MARK: - Distributed Notification Names & Headless CLI

enum DeskLuxNotifications {
    static let command = Notification.Name("us.thisness.desklux.command")
    static let refresh = Notification.Name("us.thisness.desklux.refresh")
    /// `object` of a `refresh` notification after a change that only touched this machine (a
    /// `--local` verb, which is what the peer sends): the app re-reads local displays and does
    /// not query the peer back. Any other object (or none) means a full refresh.
    static let refreshLocalOnlyObject = "local"
    static let osd = Notification.Name("us.thisness.desklux.osd")
    static let willApply = Notification.Name("us.thisness.desklux.willApply")
    static let patch = Notification.Name("us.thisness.desklux.patch")
}

private struct CliCalibrateJSON: Encodable {
    let ok: Bool
    let referenceNits: Double
    let message: String
}

enum DeskLuxCLI {
    private static let cliVerbs: Set<String> = [
        "status", "set", "step", "preset", "sync", "calibrate", "calibrate-ui", "patch",
        "sync-config", "push-config", "displays-off", "off", "sleep-displays",
        "displays-wake", "wake", "mcp-config", "help", "-h", "--help",
        "--toggle", "--show", "--calibrate", "--status", "--displays-off", "--mcp-config", "--print-default-config",
        "--nits", "--step", "--preset"
    ]

    /// Returns an exit code if arguments indicate a CLI invocation, or nil to launch the GUI app.
    static func tryRunIfCLI(args: [String]) -> Int32? {
        let userArgs = Array(args.dropFirst())
        guard let first = userArgs.first else { return nil }
        if first == "--background" { return nil }
        if !cliVerbs.contains(first.lowercased()) && !first.hasPrefix("--") {
            return nil
        }

        let low = first.lowercased()
        if low == "mcp-config" || low == "--mcp-config" {
            let client = userArgs.count > 1 ? userArgs[1] : "http"
            print(DeskLuxAgentServer.formatMcpClientConfig(client: client))
            return 0
        }

        if low == "--print-default-config" {
            // Pure output: does not read or create config.json.
            print(DeskLuxConfig().toJSONString() ?? "{}")
            return 0
        }

        if low == "--toggle" || low == "--show" || low == "--calibrate" || low == "calibrate-ui" {
            // UI-only commands for the running app. Display power is not sent this way (any
            // process can post a distributed notification); `--displays-off` runs below.
            let action: String
            switch low {
            case "--calibrate", "calibrate-ui": action = "calibrate"
            case "--show": action = "show"
            default: action = "toggle"
            }
            DistributedNotificationCenter.default().postNotificationName(
                DeskLuxNotifications.command,
                object: action,
                userInfo: nil,
                deliverImmediately: true
            )
            if low == "calibrate-ui" {
                print("OK: Calibration Studio toggled across displays")
            }
            return 0
        }

        if low == "patch" {
            let mode = (userArgs.count > 1 ? userArgs[1] : "split").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            let valid: Set<String> = ["split", "white", "gray", "ui", "off"]
            guard valid.contains(mode) else {
                fputs("Invalid patch mode '\(mode)'. Use: split, white, gray, ui, off\n", stderr)
                return 2
            }
            DistributedNotificationCenter.default().postNotificationName(
                DeskLuxNotifications.patch,
                object: mode,
                userInfo: nil,
                deliverImmediately: true
            )
            print("OK: Patch -> \(mode)")
            return 0
        }

        if low == "help" || low == "-h" || low == "--help" {
            printHelp()
            return 0
        }

        final class ExitBox: @unchecked Sendable { var code: Int32 = 0 }
        let box = ExitBox()
        let sema = DispatchSemaphore(value: 0)
        Task.detached {
            box.code = await runAsync(args: userArgs)
            sema.signal()
        }
        sema.wait()
        return box.code
    }

    private static func flagValue(in args: [String], flag: String) -> String? {
        let lowFlag = flag.lowercased()
        for idx in 0..<(args.count - 1) where args[idx].lowercased() == lowFlag {
            return args[idx + 1]
        }
        let prefix = lowFlag + "="
        for a in args where a.lowercased().hasPrefix(prefix) {
            return String(a.dropFirst(prefix.count))
        }
        return nil
    }

    private static func stripNitsSuffix(_ raw: String) -> String {
        var s = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        let low = s.lowercased()
        if low.hasSuffix("nits") {
            s = String(s.dropLast(4))
        } else if low.hasSuffix("nit") {
            s = String(s.dropLast(3))
        } else if low.hasSuffix("n"), s.count > 1 {
            s = String(s.dropLast(1))
        } else if s.hasSuffix("%") {
            s = String(s.dropLast(1))
        }
        return s.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Options that take a value (`--delay 300` or `--delay=300`).
    static let valueFlags: Set<String> = [
        "--display", "--nits", "--step", "--preset",
        "--legion", "--retina", "--swift-sdr", "--delay"
    ]

    /// Every switch the CLI understands. Anything else starting with `--` is rejected with exit
    /// code 2, so a misspelt or unsupported flag fails instead of silently running with a wider
    /// scope (for example an ignored peer-only flag blanking local displays).
    static let knownFlags: Set<String> = [
        "--json", "--local", "--local-only", "--peer-only", "--osd", "--dry-run",
        "--status", "--toggle", "--show", "--calibrate", "--displays-off", "--help",
        "--mcp-config", "--print-default-config", "--background"
    ]

    /// Returns the first `--option` the CLI does not understand, or nil.
    static func findUnknownFlag(_ args: [String]) -> String? {
        var i = 0
        while i < args.count {
            let a = args[i]
            i += 1
            guard a.hasPrefix("--") else { continue }
            let name = (a.split(separator: "=", maxSplits: 1).first.map(String.init) ?? a).lowercased()
            if valueFlags.contains(name) {
                if !a.contains("=") { i += 1 }
                continue
            }
            if !knownFlags.contains(name) { return name }
        }
        return nil
    }

    private static func runAsync(args: [String]) async -> Int32 {
        let asJSON = args.contains("--json")
        let localOnly = args.contains("--local") || args.contains("--local-only")
        let peerOnly = args.contains("--peer-only")
        let showOsd = args.contains("--osd")

        if let unknown = findUnknownFlag(args) {
            fputs("Unknown option '\(unknown)'. Run 'DeskLux --help' for usage.\n", stderr)
            return 2
        }
        if peerOnly && localOnly {
            fputs("--peer-only and --local cannot be combined.\n", stderr)
            return 2
        }

        let onlyDisplay = flagValue(in: args, flag: "--display")
        let nitsFlag = flagValue(in: args, flag: "--nits")
        let stepFlag = flagValue(in: args, flag: "--step")
        let presetFlag = flagValue(in: args, flag: "--preset")
        let legionFlag = flagValue(in: args, flag: "--legion")
        let retinaFlag = flagValue(in: args, flag: "--retina")
        let swiftSdrFlag = flagValue(in: args, flag: "--swift-sdr")
        let delayMs: Int = {
            if let dStr = flagValue(in: args, flag: "--delay"), let parsed = Int(dStr) {
                return min(max(parsed, 0), 30000)
            }
            return 220
        }()

        var positional: [String] = []
        var i = 0
        while i < args.count {
            let a = args[i]
            let low = a.lowercased()
            if valueFlags.contains(low), i + 1 < args.count {
                i += 2
                continue
            }
            if a.hasPrefix("--") || low == "-h" {
                i += 1
                continue
            }
            positional.append(a)
            i += 1
        }

        let cmd: String = {
            if let first = positional.first?.lowercased() { return first }
            if nitsFlag != nil { return "set" }
            if stepFlag != nil { return "step" }
            if presetFlag != nil { return "preset" }
            if args.contains("--displays-off") { return "displays-off" }
            if args.contains("--status") { return "status" }
            return "help"
        }()

        let powerVerbs: Set<String> = ["displays-off", "off", "sleep-displays", "displays-wake", "wake"]
        if peerOnly && !powerVerbs.contains(cmd) {
            fputs("--peer-only is only supported by displays-off and displays-wake.\n", stderr)
            return 2
        }

        let coord = DeskLuxCoordinator()
        var cfg = DeskLuxConfig.load()

        switch cmd {
        case "status":
            let st = await coord.getStatus(config: cfg, queryPeer: !localOnly)
            if asJSON {
                printJSON(st)
            } else {
                print(String(format: "DeskLux Target: %.0f nits (SwiftMaxLock=%@, FollowKeys=%@, SyncPeer=%@, SwiftOwner=%@)",
                             st.targetNits,
                             st.lockToSwiftMax ? "true" : "false",
                             st.followLaptopKeys ? "true" : "false",
                             st.syncPeer ? "true" : "false",
                             st.swiftOwner))
                if st.mac.retinaPresent {
                    let rn = st.mac.retinaNits.map { String(format: "%.1f", $0) } ?? "?"
                    let rb = (st.mac.retinaBrightness01 ?? 0) * 100.0
                    print(String(format: "  Retina [%@ · BetterDisplay · %dms]: %@ nits (slider=%.1f%%)", st.localHost, st.mac.latencyMs, rn, rb))
                } else {
                    print("  Retina [\(st.localHost) · BetterDisplay unreachable: \(st.mac.error ?? "unknown")]")
                }
                if st.mac.swiftPresentOnMac {
                    let sb = (st.mac.swiftBrightness01 ?? 0) * 100.0
                    print(String(format: "  Swift  [%@ · BetterDisplay]: %.0f%% (HDR=%@)", st.localHost, sb, st.mac.swiftHdrOnMac ? "on" : "off"))
                } else if let sw = st.legion.payload?.local?.swift {
                    print(String(format: "  Swift  [%@ · %@]: ~%.0f nits (SDRWhite=%d)",
                                 st.peerHost, sw.controlMode ?? "unknown", sw.estimatedNits ?? 0, sw.sdrWhiteLevel ?? 0))
                } else {
                    print("  Swift  [not detected]")
                }
                if st.legion.online, let lg = st.legion.payload?.local?.legion {
                    print(String(format: "  Legion [%@ · %@ · %dms]: ~%.0f nits (WMI=%d%%)",
                                 st.peerHost, lg.controlMode ?? "WMI", st.legion.latencyMs, lg.estimatedNits ?? 0, lg.wmiBrightness ?? 0))
                } else if st.legion.skipped {
                    print("  Legion [skipped: \(st.legion.error ?? "local-only")]")
                } else {
                    print("  Legion [\(st.peerHost) · offline: \(st.legion.error ?? "unreachable")]")
                }
            }
            return 0

        case "set":
            guard let raw = (nitsFlag ?? (positional.count >= 2 ? positional[1] : nil))?.trimmingCharacters(in: .whitespaces),
                  !raw.isEmpty else {
                fputs("Usage: DeskLux set <nits|preset|+delta|-delta> [--local] [--display swift|retina|legion] [--osd] [--json]\n", stderr)
                return 2
            }
            let numPart = stripNitsSuffix(raw)
            let target: Double
            var osdTitle = "Desk Brightness"
            if let presetVal = cfg.presetValue(named: raw) {
                target = cfg.clampTargetNits(presetVal)
                osdTitle = "Preset: \(raw.capitalized)"
            } else if (numPart.hasPrefix("+") || numPart.hasPrefix("-")), let delta = Double(numPart) {
                target = cfg.clampTargetNits(cfg.targetNits + delta)
            } else if let num = Double(numPart) {
                target = cfg.clampTargetNits(num)
            } else {
                fputs("Invalid nits/preset value: \(raw)\n", stderr)
                return 2
            }

            notifyWillApply()
            let res = await coord.applyTargetNits(target, config: &cfg, includePeer: !localOnly, onlyDisplay: onlyDisplay)
            notifyRunningApp(res: res, maxNits: cfg.effectiveMaxNits, showOsd: showOsd, title: osdTitle, localOnly: localOnly)
            outputApply(res, asJSON: asJSON)
            return 0

        case "step":
            let rawStep = stepFlag ?? (positional.count >= 2 ? positional[1] : "+1")
            guard let delta = Int(rawStep) else {
                fputs("Invalid step integer: \(rawStep)\n", stderr)
                return 2
            }
            let target = cfg.stepNits(current: cfg.targetNits, delta: delta)
            notifyWillApply()
            let res = await coord.applyTargetNits(target, config: &cfg, includePeer: !localOnly, onlyDisplay: onlyDisplay)
            notifyRunningApp(res: res, maxNits: cfg.effectiveMaxNits, showOsd: showOsd, title: "Desk Brightness", localOnly: localOnly)
            outputApply(res, asJSON: asJSON)
            return 0

        case "preset":
            let name = presetFlag ?? (positional.count >= 2 ? positional[1] : "")
            guard let nits = cfg.presetValue(named: name) else {
                fputs("Unknown preset '\(name)'. Available: \(cfg.allPresets().keys.sorted().joined(separator: ", "))\n", stderr)
                return 2
            }
            notifyWillApply()
            let res = await coord.applyTargetNits(nits, config: &cfg, includePeer: !localOnly, onlyDisplay: onlyDisplay)
            notifyRunningApp(res: res, maxNits: cfg.effectiveMaxNits, showOsd: showOsd, title: "Preset: \(name.capitalized)", localOnly: localOnly)
            outputApply(res, asJSON: asJSON)
            return 0

        case "sync":
            let mac = await coord.betterDisplay.getState(config: cfg)
            guard let rn = mac.retinaNits else {
                fputs("Unable to read Retina nits from BetterDisplay.\n", stderr)
                return 1
            }
            let target = cfg.clampTargetNits(cfg.retinaNitsToTargetNits(rn))
            notifyWillApply()
            let res = await coord.applyTargetNits(target, config: &cfg, includePeer: !localOnly)
            notifyRunningApp(res: res, maxNits: cfg.effectiveMaxNits, showOsd: showOsd, title: "Matched to Mac XDR", localOnly: localOnly)
            outputApply(res, asJSON: asJSON)
            return 0

        case "calibrate":
            let st = await coord.getStatus(config: cfg, queryPeer: !localOnly)
            let refNits: Double = {
                if let nStr = nitsFlag, let parsed = Double(nStr) { return parsed }
                if let swEst = st.legion.payload?.local?.swift?.estimatedNits { return swEst }
                return cfg.targetNits
            }()
            let legVal: Int? = {
                if let lStr = legionFlag, let parsed = Int(lStr) { return parsed }
                return st.legion.payload?.local?.legion?.wmiBrightness
            }()
            let retVal: Double? = {
                if let rStr = retinaFlag, let parsed = Double(rStr) { return parsed }
                return st.mac.retinaNits
            }()
            let swVal: Int? = swiftSdrFlag.flatMap { Int($0) }

            let (ok, msg, _) = await coord.saveCalibrationPoint(
                config: cfg,
                referenceNits: refNits,
                legionWmi: legVal,
                retinaMeasuredNits: retVal,
                swiftSdrPercent: swVal,
                pushToLegion: !localOnly
            )
            DistributedNotificationCenter.default().postNotificationName(
                DeskLuxNotifications.refresh,
                object: localOnly ? DeskLuxNotifications.refreshLocalOnlyObject : nil,
                userInfo: nil,
                deliverImmediately: true
            )
            if asJSON {
                printJSON(CliCalibrateJSON(ok: ok, referenceNits: refNits, message: msg))
            } else {
                print(ok ? "Calibrated: \(msg)" : "Calibration failed: \(msg)")
            }
            return ok ? 0 : 1

        case "sync-config", "push-config":
            let (ok, detail) = await coord.legionBridge.pushConfigToLegion(cfg)
            print(ok ? "OK: \(detail)" : "Error: \(detail)")
            return ok ? 0 : 1

        case "displays-off", "off", "sleep-displays":
            let dryRun = args.contains("--dry-run")
            let res: DisplaysOffResult
            if peerOnly {
                res = await coord.turnOffDisplays(
                    config: cfg, scope: "peer", keepAwake: true, muteSonos: false, delayMs: delayMs, dryRun: dryRun
                )
            } else {
                res = await coord.turnOffAllDisplaysKeepAwake(
                    config: cfg,
                    includePeer: !localOnly,
                    delayMs: delayMs,
                    dryRun: dryRun
                )
            }
            if asJSON {
                printJSON(res)
            } else {
                print("\(res.detail) (\(res.totalMs)ms)")
            }
            return res.ok ? 0 : 1

        case "displays-wake", "wake":
            let (ok, detail, raw) = await coord.wakeAllDisplays(
                config: cfg,
                includePeer: !localOnly,
                scope: peerOnly ? "peer" : (localOnly ? "local" : "all")
            )
            if asJSON {
                print(raw.isEmpty ? "{\"ok\":\(ok ? "true" : "false")}" : raw)
            } else {
                print(detail)
            }
            return ok ? 0 : 1

        default:
            printHelp()
            return 1
        }
    }

    private static func notifyWillApply() {
        DistributedNotificationCenter.default().postNotificationName(
            DeskLuxNotifications.willApply,
            object: nil,
            userInfo: nil,
            deliverImmediately: true
        )
    }

    private static func notifyRunningApp(res: ApplyResult, maxNits: Double, showOsd: Bool, title: String = "Desk Brightness", localOnly: Bool = false) {
        DistributedNotificationCenter.default().postNotificationName(
            DeskLuxNotifications.refresh,
            object: localOnly ? DeskLuxNotifications.refreshLocalOnlyObject : nil,
            userInfo: nil,
            deliverImmediately: true
        )
        if showOsd {
            postOsd(res: res, maxNits: maxNits, title: title)
        }
    }

    /// Asks the running menu-bar app to show its brightness OSD pill for `res`. Used by the CLI's
    /// --osd flag and by the agent API's show_osd argument.
    static func postOsd(res: ApplyResult, maxNits: Double, title: String = "Desk Brightness") {
        let detail = String(format: "Retina %.0fn · Swift[%@] · Peer %@",
                            res.retinaTargetNits, res.swiftOwner, res.legionSkipped ? "off" : (res.legionOk ? "ok" : "offline"))
        let safeTitle = title.replacingOccurrences(of: "|", with: " ")
        let payload = "\(Int(res.targetNits.rounded()))|\(Int(maxNits.rounded()))|\(detail)|\(safeTitle)"
        DistributedNotificationCenter.default().postNotificationName(
            DeskLuxNotifications.osd,
            object: payload,
            userInfo: nil,
            deliverImmediately: true
        )
    }

    private static func outputApply(_ res: ApplyResult, asJSON: Bool) {
        if asJSON {
            printJSON(res)
        } else {
            let legTxt = res.legionSkipped
                ? "skipped (\(res.legionDetail))"
                : (res.legionOk ? "ok (\(res.legionLatencyMs)ms)" : "err: \(res.legionDetail)")
            print(String(format: "Desk %.0f nits (%dms) | Retina=%.0fn (%dms) | Swift[%@]=%@ | Peer=%@",
                         res.targetNits, res.totalMs, res.retinaTargetNits, res.macLatencyMs,
                         res.swiftOwner, res.swiftDetail, legTxt))
        }
    }

    private static func printJSON<T: Encodable>(_ value: T) {
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        if let data = try? enc.encode(value), let str = String(data: data, encoding: .utf8) {
            print(str)
        }
    }

    private static func printHelp() {
        print("""
        DeskLux (macOS) — 3-Display Nits-Calibrated Brightness & AI-Native MCP Controller
        (External OLED "Swift" + MacBook Pro XDR "Retina" + Windows Peer OLED "Legion")

        Usage:
          DeskLux --toggle | --show | --calibrate | --displays-off
          DeskLux mcp-config [http|stdio|claude|vscode]
          DeskLux --print-default-config
          DeskLux status [--local] [--json]
          DeskLux set <nits|preset|+delta|-delta> [--local] [--display swift|retina|legion] [--osd] [--json]
          DeskLux step <+1|-1> [--local] [--display swift|retina|legion] [--osd] [--json]
          DeskLux preset <night|dim|desk|match|bright|max|night_oled|evening|studio|daylight|darkroom> [--local] [--display swift|retina|legion] [--osd] [--json]
          DeskLux sync [--local] [--osd] [--json]
          DeskLux calibrate [--nits <ref>] [--legion <0-100>] [--retina <nits>] [--swift-sdr <0-100>] [--local] [--json]
          DeskLux calibrate-ui
          DeskLux patch <split|white|gray|ui|off>
          DeskLux displays-off [--local|--peer-only] [--delay <ms>] [--dry-run] [--json]   Turn off displays, keep machines awake
          DeskLux displays-wake [--local|--peer-only] [--json]                              Wake displays & release keep-awake
          DeskLux sync-config | push-config

        Hotkeys:
          ⌃⌥⌘D       Toggle DeskLux Popover (Carbon global hotkey)
          ⌃⌥⌘− / =   Step Desk Brightness Down / Up (via Hammerspoon + live config sync)
          ⌃⌥⌘L       Match All Displays to Current Retina Nits (via Hammerspoon)
        """)
    }
}
