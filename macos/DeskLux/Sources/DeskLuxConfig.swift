import Foundation

/// Any JSON value. Carries config keys this build does not know through a load/save cycle.
enum JSONValue: Codable, Sendable, Equatable {
    case null
    case bool(Bool)
    case int(Int64)
    case double(Double)
    case string(String)
    case array([JSONValue])
    case object([String: JSONValue])

    init(from decoder: Decoder) throws {
        let c = try decoder.singleValueContainer()
        if c.decodeNil() {
            self = .null
        } else if let v = try? c.decode(Bool.self) {
            self = .bool(v)
        } else if let v = try? c.decode(Int64.self) {
            self = .int(v)
        } else if let v = try? c.decode(Double.self) {
            self = .double(v)
        } else if let v = try? c.decode(String.self) {
            self = .string(v)
        } else if let v = try? c.decode([JSONValue].self) {
            self = .array(v)
        } else {
            self = .object(try c.decode([String: JSONValue].self))
        }
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.singleValueContainer()
        switch self {
        case .null: try c.encodeNil()
        case .bool(let v): try c.encode(v)
        case .int(let v): try c.encode(v)
        case .double(let v): try c.encode(v)
        case .string(let v): try c.encode(v)
        case .array(let v): try c.encode(v)
        case .object(let v): try c.encode(v)
        }
    }
}

/// Coding key for names that are only known at run time.
struct ConfigExtraKey: CodingKey {
    var stringValue: String
    var intValue: Int? { nil }

    init(_ name: String) { self.stringValue = name }
    init?(stringValue: String) { self.stringValue = stringValue }
    init?(intValue: Int) { return nil }
}

/// Reads and writes the keys of a config object that its typed CodingKeys do not cover.
enum ConfigExtras {
    static func decode(from decoder: Decoder, known: [String], dropping: [String] = []) -> [String: JSONValue] {
        guard let c = try? decoder.container(keyedBy: ConfigExtraKey.self) else { return [:] }
        var out: [String: JSONValue] = [:]
        for key in c.allKeys {
            let name = key.stringValue
            if known.contains(name) || dropping.contains(name) { continue }
            if let value = try? c.decode(JSONValue.self, forKey: key) {
                out[name] = value
            }
        }
        return out
    }

    static func encode(_ extras: [String: JSONValue], to encoder: Encoder) throws {
        if extras.isEmpty { return }
        var c = encoder.container(keyedBy: ConfigExtraKey.self)
        for (name, value) in extras {
            try c.encode(value, forKey: ConfigExtraKey(name))
        }
    }
}

struct SwiftDisplayConfig: Codable, Sendable {
    var label: String
    var edidPrefix: String
    var friendlyMatch: String
    var macName: String
    var maxSdrNits: Double
    var minHdrSdrWhiteNits: Double
    var maxHdrSdrWhiteNits: Double
    var hdrNitsScale: Double
    var hdrNitsOffset: Double
    var sdrCurve: [[Double]]
    /// Keys this build does not know; kept so a load/save cycle never drops another version's settings.
    var extras: [String: JSONValue] = [:]

    enum CodingKeys: String, CodingKey, CaseIterable {
        case label, edidPrefix, friendlyMatch, macName, maxSdrNits
        case minHdrSdrWhiteNits, maxHdrSdrWhiteNits, hdrNitsScale, hdrNitsOffset, sdrCurve
    }

    static let defaultSdrCurve: [[Double]] = [
        [25, 0], [60, 14], [100, 30], [140, 46], [180, 64], [220, 82], [265, 100]
    ]

    init(
        label: String = "ASUS PG32UCDP (Swift)",
        edidPrefix: String = "AUS32F4",
        friendlyMatch: String = "PG32UCDP",
        macName: String = "Swift",
        maxSdrNits: Double = 265,
        minHdrSdrWhiteNits: Double = 80,
        maxHdrSdrWhiteNits: Double = 480,
        hdrNitsScale: Double = 1.0,
        hdrNitsOffset: Double = 0.0,
        sdrCurve: [[Double]] = SwiftDisplayConfig.defaultSdrCurve
    ) {
        self.label = label
        self.edidPrefix = edidPrefix
        self.friendlyMatch = friendlyMatch
        self.macName = macName
        self.maxSdrNits = maxSdrNits
        self.minHdrSdrWhiteNits = minHdrSdrWhiteNits
        self.maxHdrSdrWhiteNits = maxHdrSdrWhiteNits
        self.hdrNitsScale = hdrNitsScale
        self.hdrNitsOffset = hdrNitsOffset
        self.sdrCurve = sdrCurve
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.label = try c.decodeIfPresent(String.self, forKey: .label) ?? "ASUS PG32UCDP (Swift)"
        self.edidPrefix = try c.decodeIfPresent(String.self, forKey: .edidPrefix) ?? "AUS32F4"
        self.friendlyMatch = try c.decodeIfPresent(String.self, forKey: .friendlyMatch) ?? "PG32UCDP"
        self.macName = try c.decodeIfPresent(String.self, forKey: .macName) ?? "Swift"
        self.maxSdrNits = try c.decodeIfPresent(Double.self, forKey: .maxSdrNits) ?? 265
        self.minHdrSdrWhiteNits = try c.decodeIfPresent(Double.self, forKey: .minHdrSdrWhiteNits) ?? 80
        self.maxHdrSdrWhiteNits = try c.decodeIfPresent(Double.self, forKey: .maxHdrSdrWhiteNits) ?? 480
        self.hdrNitsScale = try c.decodeIfPresent(Double.self, forKey: .hdrNitsScale) ?? 1.0
        self.hdrNitsOffset = try c.decodeIfPresent(Double.self, forKey: .hdrNitsOffset) ?? 0.0
        let decodedCurve = try c.decodeIfPresent([[Double]].self, forKey: .sdrCurve) ?? Self.defaultSdrCurve
        self.sdrCurve = decodedCurve.count >= 2 ? decodedCurve : Self.defaultSdrCurve
        self.extras = ConfigExtras.decode(from: decoder, known: CodingKeys.allCases.map { $0.rawValue })
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(label, forKey: .label)
        try c.encode(edidPrefix, forKey: .edidPrefix)
        try c.encode(friendlyMatch, forKey: .friendlyMatch)
        try c.encode(macName, forKey: .macName)
        try c.encode(maxSdrNits, forKey: .maxSdrNits)
        try c.encode(minHdrSdrWhiteNits, forKey: .minHdrSdrWhiteNits)
        try c.encode(maxHdrSdrWhiteNits, forKey: .maxHdrSdrWhiteNits)
        try c.encode(hdrNitsScale, forKey: .hdrNitsScale)
        try c.encode(hdrNitsOffset, forKey: .hdrNitsOffset)
        try c.encode(sdrCurve, forKey: .sdrCurve)
        try ConfigExtras.encode(extras, to: encoder)
    }
}

struct LegionDisplayConfig: Codable, Sendable {
    var label: String
    var edidPrefix: String
    var maxNits: Double
    var minNits: Double
    var trimOffset: Int
    var keepSdrWhiteAtBaseline: Bool
    var wmiCurve: [[Double]]
    /// Keys this build does not know; kept so a load/save cycle never drops another version's settings.
    var extras: [String: JSONValue] = [:]

    enum CodingKeys: String, CodingKey, CaseIterable {
        case label, edidPrefix, maxNits, minNits, trimOffset, keepSdrWhiteAtBaseline, wmiCurve
    }

    static let defaultWmiCurve: [[Double]] = [
        [15, 5], [40, 18], [80, 32], [100, 41], [120, 44], [160, 54],
        [200, 62], [240, 70], [264, 75], [320, 83], [400, 92], [500, 100]
    ]

    init(
        label: String = "Legion Pro 7 OLED",
        edidPrefix: String = "SDC420B",
        maxNits: Double = 500,
        minNits: Double = 15,
        trimOffset: Int = 0,
        keepSdrWhiteAtBaseline: Bool = true,
        wmiCurve: [[Double]] = LegionDisplayConfig.defaultWmiCurve
    ) {
        self.label = label
        self.edidPrefix = edidPrefix
        self.maxNits = maxNits
        self.minNits = minNits
        self.trimOffset = trimOffset
        self.keepSdrWhiteAtBaseline = keepSdrWhiteAtBaseline
        self.wmiCurve = wmiCurve
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.label = try c.decodeIfPresent(String.self, forKey: .label) ?? "Legion Pro 7 OLED"
        self.edidPrefix = try c.decodeIfPresent(String.self, forKey: .edidPrefix) ?? "SDC420B"
        self.maxNits = try c.decodeIfPresent(Double.self, forKey: .maxNits) ?? 500
        self.minNits = try c.decodeIfPresent(Double.self, forKey: .minNits) ?? 15
        // Accept a fractional trim (written by hand or by another tool) instead of failing the whole file.
        if let whole = try? c.decodeIfPresent(Int.self, forKey: .trimOffset) {
            self.trimOffset = whole
        } else if let fractional = try c.decodeIfPresent(Double.self, forKey: .trimOffset), fractional.isFinite {
            self.trimOffset = Int(min(max(fractional.rounded(), -100.0), 100.0))
        } else {
            self.trimOffset = 0
        }
        self.keepSdrWhiteAtBaseline = try c.decodeIfPresent(Bool.self, forKey: .keepSdrWhiteAtBaseline) ?? true
        let decodedCurve = try c.decodeIfPresent([[Double]].self, forKey: .wmiCurve) ?? Self.defaultWmiCurve
        self.wmiCurve = decodedCurve.count >= 2 ? decodedCurve : Self.defaultWmiCurve
        self.extras = ConfigExtras.decode(from: decoder, known: CodingKeys.allCases.map { $0.rawValue })
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(label, forKey: .label)
        try c.encode(edidPrefix, forKey: .edidPrefix)
        try c.encode(maxNits, forKey: .maxNits)
        try c.encode(minNits, forKey: .minNits)
        try c.encode(trimOffset, forKey: .trimOffset)
        try c.encode(keepSdrWhiteAtBaseline, forKey: .keepSdrWhiteAtBaseline)
        try c.encode(wmiCurve, forKey: .wmiCurve)
        try ConfigExtras.encode(extras, to: encoder)
    }
}

struct RetinaDisplayConfig: Codable, Sendable {
    var label: String
    var macName: String
    var maxNits: Double
    var minNits: Double
    var nitsScale: Double
    var nitsOffset: Double
    /// Keys this build does not know; kept so a load/save cycle never drops another version's settings.
    var extras: [String: JSONValue] = [:]

    enum CodingKeys: String, CodingKey, CaseIterable {
        case label, macName, maxNits, minNits, nitsScale, nitsOffset
    }

    init(
        label: String = "MacBook Pro XDR (Retina)",
        macName: String = "Retina",
        maxNits: Double = 500,
        minNits: Double = 15,
        nitsScale: Double = 1.205,
        nitsOffset: Double = 0.0
    ) {
        self.label = label
        self.macName = macName
        self.maxNits = maxNits
        self.minNits = minNits
        self.nitsScale = nitsScale
        self.nitsOffset = nitsOffset
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.label = try c.decodeIfPresent(String.self, forKey: .label) ?? "MacBook Pro XDR (Retina)"
        self.macName = try c.decodeIfPresent(String.self, forKey: .macName) ?? "Retina"
        self.maxNits = try c.decodeIfPresent(Double.self, forKey: .maxNits) ?? 500
        self.minNits = try c.decodeIfPresent(Double.self, forKey: .minNits) ?? 15
        self.nitsScale = try c.decodeIfPresent(Double.self, forKey: .nitsScale) ?? 1.205
        self.nitsOffset = try c.decodeIfPresent(Double.self, forKey: .nitsOffset) ?? 0.0
        self.extras = ConfigExtras.decode(from: decoder, known: CodingKeys.allCases.map { $0.rawValue })
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(label, forKey: .label)
        try c.encode(macName, forKey: .macName)
        try c.encode(maxNits, forKey: .maxNits)
        try c.encode(minNits, forKey: .minNits)
        try c.encode(nitsScale, forKey: .nitsScale)
        try c.encode(nitsOffset, forKey: .nitsOffset)
        try ConfigExtras.encode(extras, to: encoder)
    }
}

struct DisplaysConfig: Codable, Sendable {
    var swift: SwiftDisplayConfig
    var legion: LegionDisplayConfig
    var retina: RetinaDisplayConfig
    /// Keys this build does not know; kept so a load/save cycle never drops another version's settings.
    var extras: [String: JSONValue] = [:]

    enum CodingKeys: String, CodingKey, CaseIterable {
        case swift, legion, retina
    }

    init(
        swift: SwiftDisplayConfig = SwiftDisplayConfig(),
        legion: LegionDisplayConfig = LegionDisplayConfig(),
        retina: RetinaDisplayConfig = RetinaDisplayConfig()
    ) {
        self.swift = swift
        self.legion = legion
        self.retina = retina
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.swift = try c.decodeIfPresent(SwiftDisplayConfig.self, forKey: .swift) ?? SwiftDisplayConfig()
        self.legion = try c.decodeIfPresent(LegionDisplayConfig.self, forKey: .legion) ?? LegionDisplayConfig()
        self.retina = try c.decodeIfPresent(RetinaDisplayConfig.self, forKey: .retina) ?? RetinaDisplayConfig()
        self.extras = ConfigExtras.decode(from: decoder, known: CodingKeys.allCases.map { $0.rawValue })
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(swift, forKey: .swift)
        try c.encode(legion, forKey: .legion)
        try c.encode(retina, forKey: .retina)
        try ConfigExtras.encode(extras, to: encoder)
    }
}

/// One entry of agentTokens: a named API token and the scopes it grants (read, brightness, power, admin).
struct AgentTokenConfig: Codable, Sendable {
    var label: String
    var token: String
    var scopes: [String]
    /// Keys this build does not know; kept so a load/save cycle never drops another version's settings.
    var extras: [String: JSONValue] = [:]

    enum CodingKeys: String, CodingKey, CaseIterable {
        case label, token, scopes
    }

    init(label: String = "", token: String = "", scopes: [String] = []) {
        self.label = label
        self.token = token
        self.scopes = scopes
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.label = try c.decodeIfPresent(String.self, forKey: .label) ?? ""
        self.token = try c.decodeIfPresent(String.self, forKey: .token) ?? ""
        self.scopes = try c.decodeIfPresent([String].self, forKey: .scopes) ?? []
        self.extras = ConfigExtras.decode(from: decoder, known: CodingKeys.allCases.map { $0.rawValue })
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(label, forKey: .label)
        try c.encode(token, forKey: .token)
        try c.encode(scopes, forKey: .scopes)
        try ConfigExtras.encode(extras, to: encoder)
    }
}

struct PeerEntryConfig: Codable, Sendable {
    var name: String
    var os: String
    var url: String
    var tailscaleIp: String
    var enabled: Bool
    /// Keys this build does not know; kept so a load/save cycle never drops another version's settings.
    var extras: [String: JSONValue] = [:]

    enum CodingKeys: String, CodingKey, CaseIterable {
        case name, os, url, tailscaleIp, enabled
    }

    init(name: String = "", os: String = "", url: String = "", tailscaleIp: String = "", enabled: Bool = true) {
        self.name = name
        self.os = os
        self.url = url
        self.tailscaleIp = tailscaleIp
        self.enabled = enabled
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.name = try c.decodeIfPresent(String.self, forKey: .name) ?? ""
        self.os = try c.decodeIfPresent(String.self, forKey: .os) ?? ""
        self.url = try c.decodeIfPresent(String.self, forKey: .url) ?? ""
        self.tailscaleIp = try c.decodeIfPresent(String.self, forKey: .tailscaleIp) ?? ""
        self.enabled = try c.decodeIfPresent(Bool.self, forKey: .enabled) ?? true
        self.extras = ConfigExtras.decode(from: decoder, known: CodingKeys.allCases.map { $0.rawValue })
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(name, forKey: .name)
        try c.encode(os, forKey: .os)
        try c.encode(url, forKey: .url)
        try c.encode(tailscaleIp, forKey: .tailscaleIp)
        try c.encode(enabled, forKey: .enabled)
        try ConfigExtras.encode(extras, to: encoder)
    }
}

struct ScheduleEntryConfig: Codable, Sendable {
    var time: String
    var nits: Double
    var preset: String?
    var label: String?
    /// Keys this build does not know; kept so a load/save cycle never drops another version's settings.
    var extras: [String: JSONValue] = [:]

    enum CodingKeys: String, CodingKey, CaseIterable {
        case time, nits, preset, label
    }

    init(time: String = "08:00", nits: Double = 240, preset: String? = nil, label: String? = nil) {
        self.time = time
        self.nits = nits
        self.preset = preset
        self.label = label
    }

    /// Tolerant decode: an entry without `time` or `nits` gets the defaults instead of failing the whole config.
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.time = try c.decodeIfPresent(String.self, forKey: .time) ?? "08:00"
        self.nits = try c.decodeIfPresent(Double.self, forKey: .nits) ?? 240
        self.preset = try c.decodeIfPresent(String.self, forKey: .preset)
        self.label = try c.decodeIfPresent(String.self, forKey: .label)
        self.extras = ConfigExtras.decode(from: decoder, known: CodingKeys.allCases.map { $0.rawValue })
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(time, forKey: .time)
        try c.encode(nits, forKey: .nits)
        try c.encodeIfPresent(preset, forKey: .preset)
        try c.encodeIfPresent(label, forKey: .label)
        try ConfigExtras.encode(extras, to: encoder)
    }
}

struct ScheduleConfig: Codable, Sendable {
    var enabled: Bool
    var mode: String
    var entries: [ScheduleEntryConfig]
    /// Keys this build does not know; kept so a load/save cycle never drops another version's settings.
    var extras: [String: JSONValue] = [:]

    enum CodingKeys: String, CodingKey, CaseIterable {
        case enabled, mode, entries
    }

    static let defaultEntries: [ScheduleEntryConfig] = [
        ScheduleEntryConfig(time: "07:30", nits: 240, preset: "match", label: "Morning"),
        ScheduleEntryConfig(time: "18:30", nits: 140, preset: "evening", label: "Evening"),
        ScheduleEntryConfig(time: "21:30", nits: 90, preset: "night_oled", label: "Night OLED")
    ]

    init(enabled: Bool = false, mode: String = "time_of_day", entries: [ScheduleEntryConfig] = ScheduleConfig.defaultEntries) {
        self.enabled = enabled
        self.mode = mode
        self.entries = entries
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.enabled = try c.decodeIfPresent(Bool.self, forKey: .enabled) ?? false
        self.mode = try c.decodeIfPresent(String.self, forKey: .mode) ?? "time_of_day"
        self.entries = try c.decodeIfPresent([ScheduleEntryConfig].self, forKey: .entries) ?? Self.defaultEntries
        self.extras = ConfigExtras.decode(from: decoder, known: CodingKeys.allCases.map { $0.rawValue })
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(enabled, forKey: .enabled)
        try c.encode(mode, forKey: .mode)
        try c.encode(entries, forKey: .entries)
        try ConfigExtras.encode(extras, to: encoder)
    }
}

/// Result of the most recent attempt to read config.json in this process.
struct ConfigLoadStatus: Sendable {
    let valid: Bool
    let error: String?
    let corruptCopyPath: String?
}

/// Process-wide bookkeeping for config.json integrity (last good contents, last error, refused saves).
private final class ConfigFileState: @unchecked Sendable {
    static let shared = ConfigFileState()

    let saveLock = NSLock()
    private let lock = NSLock()
    private var lastGoodData: Data?
    private var status = ConfigLoadStatus(valid: true, error: nil, corruptCopyPath: nil)
    private var failedSignature: String?
    private var refusedSaves = 0

    var currentStatus: ConfigLoadStatus {
        lock.lock(); defer { lock.unlock() }
        return status
    }

    var lastGood: Data? {
        lock.lock(); defer { lock.unlock() }
        return lastGoodData
    }

    var knownBadSignature: String? {
        lock.lock(); defer { lock.unlock() }
        return failedSignature
    }

    var refusedSaveCount: Int {
        lock.lock(); defer { lock.unlock() }
        return refusedSaves
    }

    func recordSuccess(_ data: Data?) {
        lock.lock(); defer { lock.unlock() }
        if let data { lastGoodData = data }
        status = ConfigLoadStatus(valid: true, error: nil, corruptCopyPath: nil)
        failedSignature = nil
    }

    func recordFailure(_ newStatus: ConfigLoadStatus, signature: String?) {
        lock.lock(); defer { lock.unlock() }
        status = newStatus
        failedSignature = signature
    }

    func noteRefusedSave() {
        lock.lock(); defer { lock.unlock() }
        refusedSaves += 1
    }
}

struct DeskLuxConfig: Codable, Sendable {
    /// Set when this value stands in for a config.json that could not be read.
    /// It is never encoded, and a value carrying it is never saved.
    var loadError: String? = nil

    /// Schema version this build reads and writes (see "version" in config/config.schema.json).
    static let currentSchemaVersion = 1

    /// Keys this build does not know; kept so a load/save cycle never drops another version's settings.
    var extras: [String: JSONValue] = [:]

    /// True when the file was written by a newer DeskLux; its extra keys are kept but not understood.
    var isNewerSchema: Bool { version > Self.currentSchemaVersion }

    /// Migration hook: upgrades a freshly decoded config to `currentSchemaVersion`.
    /// Add one step per schema change (and the matching step in the C# and Python loaders).
    /// A newer version is left untouched so its number and unknown keys survive the next save.
    mutating func migrate() {
        if version < 1 { version = 1 }
        // if version == 1 { ...convert renamed or re-typed keys via extras...; version = 2 }
    }

    var version: Int
    var targetNits: Double
    var lockToSwiftMax: Bool
    var followLaptopKeys: Bool
    var syncPeer: Bool
    var primarySource: String
    var localName: String
    var peerName: String
    var peerUrl: String
    var peers: [PeerEntryConfig]
    var sonosIp: String
    var sonosInterface: String
    var schedule: ScheduleConfig

    // AI Agent / Embedded MCP Guardrails
    var agentMcpEnabled: Bool
    var agentMcpPort: Int
    var agentRemoteToken: String
    var agentRequireAuth: Bool
    var agentAllowRemote: Bool
    var agentBindAddress: String
    var agentMinNits: Double
    var agentMaxNits: Double
    var agentAllowDisplayPower: Bool
    var agentAllowLock: Bool
    /// Lets agents use force=true and larger curve changes. Never settable through the agent API.
    var agentAllowForce: Bool
    /// Peer changes, config push and lock wait for a click in the menu bar app (deny after 30 s).
    var agentConfirmSensitive: Bool
    /// Show peer URLs, tailnet names and LAN/tailnet IPs in agent output (default: redacted, see NetworkRedaction).
    var agentShowNetworkDetails: Bool
    /// Extra named API tokens with limited scopes (read, brightness, power, admin).
    var agentTokens: [AgentTokenConfig]

    var nitsSteps: [Double]
    var presets: [String: Double]
    var displays: DisplaysConfig

    static let defaultSteps: [Double] = [40, 60, 80, 100, 120, 145, 175, 205, 240, 265, 310, 370, 440, 500]
    static let defaultPresets: [String: Double] = [
        "night": 90, "dim": 140, "desk": 200, "match": 240, "bright": 265, "max": 450
    ]
    static let builtInLightingPresets: [String: Double] = [
        "darkroom": 40, "night_oled": 90, "evening": 140, "studio": 200,
        "match": 240, "daylight": 265, "max": 450
    ]

    struct PresetItem: Identifiable, Sendable {
        let key: String
        let label: String
        var id: String { key }
    }

    static let orderedPresetKeys: [PresetItem] = [
        PresetItem(key: "night", label: "Night"),
        PresetItem(key: "dim", label: "Dim"),
        PresetItem(key: "desk", label: "Desk"),
        PresetItem(key: "match", label: "Match"),
        PresetItem(key: "bright", label: "Bright"),
        PresetItem(key: "max", label: "Max")
    ]

    enum CodingKeys: String, CodingKey, CaseIterable {
        case version, targetNits, lockToSwiftMax, followLaptopKeys, syncPeer
        case primarySource, localName, peerName, peerUrl, peers, sonosIp, sonosInterface, schedule
        case agentMcpEnabled, agentMcpPort, agentRemoteToken, agentRequireAuth, agentAllowRemote, agentBindAddress
        case agentMinNits, agentMaxNits, agentAllowDisplayPower, agentAllowLock, agentAllowForce
        case agentConfirmSensitive, agentShowNetworkDetails, agentTokens
        case nitsSteps, presets, displays
    }

    /// Derived values that older builds wrote into the file; never persisted.
    static let derivedKeys = ["effectiveMaxNits"]

    init(
        version: Int = 1,
        targetNits: Double = 240,
        lockToSwiftMax: Bool = false,
        followLaptopKeys: Bool = true,
        syncPeer: Bool = true,
        primarySource: String = "auto",
        localName: String = "",
        peerName: String = "",
        peerUrl: String = "",
        peers: [PeerEntryConfig] = [],
        sonosIp: String = "",
        sonosInterface: String = "",
        schedule: ScheduleConfig = ScheduleConfig(),
        agentMcpEnabled: Bool = true,
        agentMcpPort: Int = 18432,
        agentRemoteToken: String = "",
        agentRequireAuth: Bool = true,
        agentAllowRemote: Bool = false,
        agentBindAddress: String = "",
        agentMinNits: Double = 15,
        agentMaxNits: Double = 450,
        agentAllowDisplayPower: Bool = true,
        agentAllowLock: Bool = false,
        agentAllowForce: Bool = false,
        agentConfirmSensitive: Bool = true,
        agentShowNetworkDetails: Bool = false,
        agentTokens: [AgentTokenConfig] = [],
        nitsSteps: [Double] = DeskLuxConfig.defaultSteps,
        presets: [String: Double] = DeskLuxConfig.defaultPresets,
        displays: DisplaysConfig = DisplaysConfig()
    ) {
        self.version = version
        self.targetNits = targetNits
        self.lockToSwiftMax = lockToSwiftMax
        self.followLaptopKeys = followLaptopKeys
        self.syncPeer = syncPeer
        self.primarySource = primarySource
        self.localName = localName
        self.peerName = peerName
        self.peerUrl = peerUrl
        self.peers = peers
        self.sonosIp = sonosIp
        self.sonosInterface = sonosInterface
        self.schedule = schedule
        self.agentMcpEnabled = agentMcpEnabled
        self.agentMcpPort = (1024...65535).contains(agentMcpPort) ? agentMcpPort : 18432
        self.agentRemoteToken = agentRemoteToken
        self.agentRequireAuth = agentRequireAuth
        self.agentAllowRemote = agentAllowRemote
        self.agentBindAddress = agentBindAddress
        self.agentMinNits = min(max(agentMinNits, 15.0), 500.0)
        self.agentMaxNits = min(max(agentMaxNits, self.agentMinNits), 500.0)
        self.agentAllowDisplayPower = agentAllowDisplayPower
        self.agentAllowLock = agentAllowLock
        self.agentAllowForce = agentAllowForce
        self.agentConfirmSensitive = agentConfirmSensitive
        self.agentShowNetworkDetails = agentShowNetworkDetails
        self.agentTokens = agentTokens
        self.nitsSteps = nitsSteps.sorted()
        self.presets = presets
        self.displays = displays
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.version = try c.decodeIfPresent(Int.self, forKey: .version) ?? 1
        self.targetNits = try c.decodeIfPresent(Double.self, forKey: .targetNits) ?? 240
        self.lockToSwiftMax = try c.decodeIfPresent(Bool.self, forKey: .lockToSwiftMax) ?? false
        self.followLaptopKeys = try c.decodeIfPresent(Bool.self, forKey: .followLaptopKeys) ?? true
        self.syncPeer = try c.decodeIfPresent(Bool.self, forKey: .syncPeer) ?? true
        self.primarySource = try c.decodeIfPresent(String.self, forKey: .primarySource) ?? "auto"
        self.localName = try c.decodeIfPresent(String.self, forKey: .localName) ?? ""
        self.peerName = try c.decodeIfPresent(String.self, forKey: .peerName) ?? ""
        self.peerUrl = try c.decodeIfPresent(String.self, forKey: .peerUrl) ?? ""
        self.peers = try c.decodeIfPresent([PeerEntryConfig].self, forKey: .peers) ?? []
        self.sonosIp = try c.decodeIfPresent(String.self, forKey: .sonosIp) ?? ""
        self.sonosInterface = try c.decodeIfPresent(String.self, forKey: .sonosInterface) ?? ""
        self.schedule = try c.decodeIfPresent(ScheduleConfig.self, forKey: .schedule) ?? ScheduleConfig()
        // Guardrails that default to true must not fall back to true on an explicit null:
        // decode() throws on null, so the file is treated as unreadable (last good / fail closed),
        // matching the C# and Python loaders.
        self.agentMcpEnabled = try c.contains(.agentMcpEnabled) ? c.decode(Bool.self, forKey: .agentMcpEnabled) : true
        let decodedPort = try c.decodeIfPresent(Int.self, forKey: .agentMcpPort) ?? 18432
        self.agentMcpPort = (1024...65535).contains(decodedPort) ? decodedPort : 18432
        self.agentRemoteToken = try c.decodeIfPresent(String.self, forKey: .agentRemoteToken) ?? ""
        self.agentRequireAuth = try c.contains(.agentRequireAuth) ? c.decode(Bool.self, forKey: .agentRequireAuth) : true
        self.agentAllowRemote = try c.decodeIfPresent(Bool.self, forKey: .agentAllowRemote) ?? false
        self.agentBindAddress = try c.decodeIfPresent(String.self, forKey: .agentBindAddress) ?? ""
        let minN = try c.decodeIfPresent(Double.self, forKey: .agentMinNits) ?? 15.0
        let maxN = try c.decodeIfPresent(Double.self, forKey: .agentMaxNits) ?? 450.0
        self.agentMinNits = min(max(minN, 15.0), 500.0)
        self.agentMaxNits = min(max(maxN, self.agentMinNits), 500.0)
        self.agentAllowDisplayPower = try c.contains(.agentAllowDisplayPower) ? c.decode(Bool.self, forKey: .agentAllowDisplayPower) : true
        self.agentAllowLock = try c.decodeIfPresent(Bool.self, forKey: .agentAllowLock) ?? false
        self.agentAllowForce = try c.decodeIfPresent(Bool.self, forKey: .agentAllowForce) ?? false
        self.agentConfirmSensitive = try c.contains(.agentConfirmSensitive) ? c.decode(Bool.self, forKey: .agentConfirmSensitive) : true
        self.agentShowNetworkDetails = try c.decodeIfPresent(Bool.self, forKey: .agentShowNetworkDetails) ?? false
        self.agentTokens = try c.decodeIfPresent([AgentTokenConfig].self, forKey: .agentTokens) ?? []
        let steps = try c.decodeIfPresent([Double].self, forKey: .nitsSteps) ?? Self.defaultSteps
        self.nitsSteps = (steps.count >= 2 ? steps : Self.defaultSteps).sorted()
        let pr = try c.decodeIfPresent([String: Double].self, forKey: .presets) ?? Self.defaultPresets
        self.presets = pr.isEmpty ? Self.defaultPresets : pr
        self.displays = try c.decodeIfPresent(DisplaysConfig.self, forKey: .displays) ?? DisplaysConfig()
        self.extras = ConfigExtras.decode(
            from: decoder,
            known: CodingKeys.allCases.map { $0.rawValue },
            dropping: Self.derivedKeys
        )
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(version, forKey: .version)
        try c.encode(targetNits, forKey: .targetNits)
        try c.encode(lockToSwiftMax, forKey: .lockToSwiftMax)
        try c.encode(followLaptopKeys, forKey: .followLaptopKeys)
        try c.encode(syncPeer, forKey: .syncPeer)
        try c.encode(primarySource, forKey: .primarySource)
        try c.encode(localName, forKey: .localName)
        try c.encode(peerName, forKey: .peerName)
        try c.encode(peerUrl, forKey: .peerUrl)
        try c.encode(peers, forKey: .peers)
        try c.encode(sonosIp, forKey: .sonosIp)
        try c.encode(sonosInterface, forKey: .sonosInterface)
        try c.encode(schedule, forKey: .schedule)
        try c.encode(agentMcpEnabled, forKey: .agentMcpEnabled)
        try c.encode(agentMcpPort, forKey: .agentMcpPort)
        try c.encode(agentRemoteToken, forKey: .agentRemoteToken)
        try c.encode(agentRequireAuth, forKey: .agentRequireAuth)
        try c.encode(agentAllowRemote, forKey: .agentAllowRemote)
        try c.encode(agentBindAddress, forKey: .agentBindAddress)
        try c.encode(agentMinNits, forKey: .agentMinNits)
        try c.encode(agentMaxNits, forKey: .agentMaxNits)
        try c.encode(agentAllowDisplayPower, forKey: .agentAllowDisplayPower)
        try c.encode(agentAllowLock, forKey: .agentAllowLock)
        try c.encode(agentAllowForce, forKey: .agentAllowForce)
        try c.encode(agentConfirmSensitive, forKey: .agentConfirmSensitive)
        try c.encode(agentShowNetworkDetails, forKey: .agentShowNetworkDetails)
        try c.encode(agentTokens, forKey: .agentTokens)
        try c.encode(nitsSteps.sorted(), forKey: .nitsSteps)
        try c.encode(presets, forKey: .presets)
        try c.encode(displays, forKey: .displays)
        try ConfigExtras.encode(extras, to: encoder)
    }

    static var configDir: URL {
        if let custom = ProcessInfo.processInfo.environment["DESKLUX_CONFIG_PATH"], !custom.isEmpty {
            return URL(fileURLWithPath: custom).deletingLastPathComponent()
        }
        return FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent(".config", isDirectory: true)
            .appendingPathComponent("desk-brightness", isDirectory: true)
    }

    static var configURL: URL {
        if let custom = ProcessInfo.processInfo.environment["DESKLUX_CONFIG_PATH"], !custom.isEmpty {
            return URL(fileURLWithPath: custom)
        }
        return configDir.appendingPathComponent("config.json", isDirectory: false)
    }

    // MARK: - Config file integrity
    //
    // A config.json that exists but cannot be read or parsed is never overwritten.
    // It is copied once to "config.json.corrupt-<timestamp>", the process keeps
    // running on the last config it loaded successfully (or on in-memory defaults
    // when it has none), save() is refused until the file is fixed, and the error
    // is exposed through loadError / lastLoadStatus for the UI and diagnostics.

    private enum ReadState { case missing, ok, ioError, invalid }

    private struct ReadResult {
        let state: ReadState
        let config: DeskLuxConfig?
        let data: Data?
        let message: String
    }

    private static let readAttempts = 3
    private static let readRetrySeconds = 0.06
    private static let maxCorruptCopies = 10

    static var lastLoadStatus: ConfigLoadStatus { ConfigFileState.shared.currentStatus }

    /// Number of save() calls refused in this process because config.json was unreadable.
    static var refusedSaveCount: Int { ConfigFileState.shared.refusedSaveCount }

    private static func fileSignature(_ url: URL) -> String? {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path) else { return nil }
        let modified = (attrs[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0
        let size = (attrs[.size] as? NSNumber)?.int64Value ?? -1
        return "\(modified):\(size)"
    }

    private static func stripByteOrderMark(_ data: Data) -> Data {
        data.starts(with: [0xEF, 0xBB, 0xBF]) ? Data(data.dropFirst(3)) : data
    }

    private static func readFile(_ url: URL) -> ReadResult {
        var state = ReadState.ioError
        var data: Data?
        var message = ""

        // A file already judged unreadable and unchanged since then is not re-polled with retries.
        let knownBad = ConfigFileState.shared.knownBadSignature
        let attempts = (knownBad != nil && knownBad == fileSignature(url)) ? 1 : readAttempts

        for attempt in 0..<attempts {
            if attempt > 0 { Thread.sleep(forTimeInterval: readRetrySeconds) }
            guard FileManager.default.fileExists(atPath: url.path) else {
                return ReadResult(state: .missing, config: nil, data: nil, message: "")
            }
            let raw: Data
            do {
                raw = try Data(contentsOf: url)
            } catch {
                state = .ioError
                data = nil
                message = "cannot read \(url.lastPathComponent): \(error.localizedDescription)"
                continue
            }
            data = raw
            do {
                var cfg = try JSONDecoder().decode(DeskLuxConfig.self, from: stripByteOrderMark(raw))
                cfg.migrate()
                return ReadResult(state: .ok, config: cfg, data: raw, message: "")
            } catch {
                state = .invalid
                message = "\(url.lastPathComponent) is not a valid DeskLux config: \(describeDecodeError(error))"
            }
        }
        return ReadResult(state: state, config: nil, data: data, message: message)
    }

    private static func describeDecodeError(_ error: Error) -> String {
        func path(_ ctx: DecodingError.Context) -> String {
            let p = ctx.codingPath.map { key in key.intValue.map { "[\($0)]" } ?? key.stringValue }.joined(separator: ".")
            return p.isEmpty ? ctx.debugDescription : "\(p): \(ctx.debugDescription)"
        }
        guard let decodeError = error as? DecodingError else { return error.localizedDescription }
        switch decodeError {
        case .typeMismatch(_, let ctx): return path(ctx)
        case .valueNotFound(_, let ctx): return path(ctx)
        case .keyNotFound(let key, let ctx): return "missing key '\(key.stringValue)' \(path(ctx))"
        case .dataCorrupted(let ctx): return path(ctx)
        @unknown default: return error.localizedDescription
        }
    }

    /// Keeps a copy of an unparsable config as "name.corrupt-timestamp" (once per distinct content).
    private static func quarantineCorruptCopy(_ url: URL, data: Data) -> String? {
        let fm = FileManager.default
        let dir = url.deletingLastPathComponent()
        let prefix = url.lastPathComponent + ".corrupt-"
        let existing = ((try? fm.contentsOfDirectory(atPath: dir.path)) ?? [])
            .filter { $0.hasPrefix(prefix) }
            .sorted()
        for name in existing {
            let prev = dir.appendingPathComponent(name, isDirectory: false)
            if let prevData = try? Data(contentsOf: prev), prevData == data {
                return prev.path
            }
        }

        let fmt = DateFormatter()
        fmt.locale = Locale(identifier: "en_US_POSIX")
        fmt.dateFormat = "yyyyMMdd-HHmmss"
        let stamp = fmt.string(from: Date())
        var dest = dir.appendingPathComponent(prefix + stamp, isDirectory: false)
        var n = 2
        while fm.fileExists(atPath: dest.path) {
            dest = dir.appendingPathComponent("\(prefix)\(stamp)-\(n)", isDirectory: false)
            n += 1
        }
        do {
            try writePrivateFile(data, to: dest)
        } catch {
            return nil
        }
        let excess = existing.count + 1 - maxCorruptCopies
        if excess > 0 {
            for name in existing.prefix(excess) {
                try? fm.removeItem(at: dir.appendingPathComponent(name, isDirectory: false))
            }
        }
        return dest.path
    }

    @discardableResult
    private static func recordFailure(_ url: URL, _ result: ReadResult) -> ConfigLoadStatus {
        var copyPath: String?
        if result.state == .invalid, let data = result.data {
            copyPath = quarantineCorruptCopy(url, data: data)
        }
        let status = ConfigLoadStatus(
            valid: false,
            error: result.message.isEmpty ? "cannot read \(url.lastPathComponent)" : result.message,
            corruptCopyPath: copyPath
        )
        ConfigFileState.shared.recordFailure(status, signature: result.state == .invalid ? fileSignature(url) : nil)
        return status
    }

    static func load() -> DeskLuxConfig {
        let url = configURL
        let result = readFile(url)
        if result.state == .ok, let cfg = result.config {
            tightenPrivateFile(url)
            ConfigFileState.shared.recordSuccess(result.data)
            return cfg
        }
        if result.state == .missing {
            // Defaults are only ever written when no config file exists at all.
            ConfigFileState.shared.recordSuccess(nil)
            let def = DeskLuxConfig()
            def.save()
            return def
        }

        let status = recordFailure(url, result)
        // With no good config ever loaded in this process the user's guardrails are unknown, so none of
        // the permissive defaults apply: agent control stays off until the file is fixed (fail closed).
        var fallback = DeskLuxConfig(
            agentMcpEnabled: false,
            agentAllowRemote: false,
            agentAllowDisplayPower: false,
            agentAllowLock: false,
            agentAllowForce: false
        )
        if let lastGood = ConfigFileState.shared.lastGood,
           let cfg = try? JSONDecoder().decode(DeskLuxConfig.self, from: stripByteOrderMark(lastGood)) {
            fallback = cfg
        }
        fallback.loadError = status.error
        return fallback
    }

    func effectiveMcpPort() -> UInt16 {
        if let env = ProcessInfo.processInfo.environment["DESKLUX_MCP_PORT"],
           let p = Int(env.trimmingCharacters(in: .whitespacesAndNewlines)),
           (1024...65535).contains(p) {
            return UInt16(p)
        }
        return UInt16((1024...65535).contains(agentMcpPort) ? agentMcpPort : 18432)
    }

    func effectiveRemoteToken() -> String {
        if let env = ProcessInfo.processInfo.environment["DESKLUX_MCP_TOKEN"] {
            let trimmed = env.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty { return trimmed }
        }
        return agentRemoteToken.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// True when every caller, loopback included, must present the API token. agentRequireAuth
    /// (default true) can be overridden per process with DESKLUX_REQUIRE_TOKEN=1/0.
    func isTokenAuthRequired() -> Bool {
        let env = (ProcessInfo.processInfo.environment["DESKLUX_REQUIRE_TOKEN"] ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if ["1", "true", "yes", "on"].contains(env) { return true }
        if ["0", "false", "no", "off"].contains(env) { return false }
        return agentRequireAuth
    }

    /// 43-character URL-safe token from 32 random bytes (SystemRandomNumberGenerator is a CSPRNG on Apple platforms).
    static func generateApiToken() -> String {
        var rng = SystemRandomNumberGenerator()
        let bytes = (0..<32).map { _ in UInt8.random(in: UInt8.min...UInt8.max, using: &rng) }
        return Data(bytes).base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
    }

    /// Returns the effective API token, generating and saving one when auth is required and none is set.
    /// Returns "" when none is configured and none could be stored (e.g. config.json is unreadable);
    /// a server that requires auth then refuses every request (fail closed).
    @discardableResult
    static func ensureApiToken() -> String {
        var cfg = load()
        let token = cfg.effectiveRemoteToken()
        if !token.isEmpty || !cfg.isTokenAuthRequired() || cfg.loadError != nil { return token }
        cfg.agentRemoteToken = generateApiToken()
        return cfg.save() ? cfg.agentRemoteToken : ""
    }

    func resolveLocalHostName() -> String {
        if let env = ProcessInfo.processInfo.environment["DESKLUX_LOCAL_NAME"]?.trimmingCharacters(in: .whitespacesAndNewlines),
           !env.isEmpty {
            return env
        }
        if let macEntry = peers.first(where: {
            $0.enabled && !$0.name.isEmpty &&
            ($0.os.lowercased() == "macos" || $0.os.lowercased() == "darwin")
        }) {
            return macEntry.name.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        let ln = localName.trimmingCharacters(in: .whitespacesAndNewlines)
        if !ln.isEmpty { return ln }
        if let meshSelf = Self.readMeshSelfName() { return meshSelf }
        let host = ProcessInfo.processInfo.hostName.split(separator: ".").first.map(String.init) ?? ""
        return host.isEmpty ? "studio-mac" : host.lowercased()
    }

    func resolveWindowsPeerEndpoint() -> (name: String, url: String?) {
        let envUrl = ProcessInfo.processInfo.environment["DESKLUX_PEER_URL"]?.trimmingCharacters(in: CharacterSet(charactersIn: "/ \n\t")) ?? ""
        let envName = ProcessInfo.processInfo.environment["DESKLUX_PEER_NAME"]?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        if !envUrl.isEmpty {
            return (envName.isEmpty ? "win-peer" : envName, envUrl)
        }

        if let winEntry = peers.first(where: {
            $0.enabled && !$0.url.isEmpty && $0.os.lowercased() == "windows"
        }) {
            let n = winEntry.name.trimmingCharacters(in: .whitespacesAndNewlines)
            return (n.isEmpty ? "win-peer" : n, winEntry.url.trimmingCharacters(in: CharacterSet(charactersIn: "/ \n\t")))
        }

        let explicitUrl = peerUrl.trimmingCharacters(in: CharacterSet(charactersIn: "/ \n\t"))
        let explicitName = peerName.trimmingCharacters(in: .whitespacesAndNewlines)
        if !explicitUrl.isEmpty {
            return (explicitName.isEmpty ? "win-peer" : explicitName, explicitUrl)
        }

        let mesh = Self.readMeshPeerByOs("windows", preferredName: explicitName)
        if let u = mesh.url, !u.isEmpty {
            return (mesh.name ?? "win-peer", u)
        }

        return (explicitName.isEmpty ? "win-peer" : explicitName, nil)
    }

    private static func readMeshSelfName() -> String? {
        let peersURL = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent(".config/antigravity-mesh/peers.json")
        guard let data = try? Data(contentsOf: peersURL),
              let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let selfName = root["self"] as? String else { return nil }
        let trimmed = selfName.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty ? nil : trimmed
    }

    private static func readMeshPeerByOs(_ targetOs: String, preferredName: String) -> (name: String?, url: String?) {
        let peersURL = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent(".config/antigravity-mesh/peers.json")
        guard let data = try? Data(contentsOf: peersURL),
              let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let peersMap = root["peers"] as? [String: Any] else { return (nil, nil) }
        let selfName = (root["self"] as? String ?? "").lowercased()

        if !preferredName.isEmpty,
           let pref = peersMap[preferredName] as? [String: Any],
           let u = pref["url"] as? String {
            let clean = u.trimmingCharacters(in: CharacterSet(charactersIn: "/ \n\t"))
            if !clean.isEmpty { return (preferredName, clean) }
        }

        for (k, v) in peersMap.sorted(by: { $0.key < $1.key }) {
            if k.lowercased() == selfName { continue }
            guard let obj = v as? [String: Any] else { continue }
            let osVal = (obj["os"] as? String ?? "").lowercased()
            guard osVal == targetOs.lowercased() else { continue }
            if let u = obj["url"] as? String {
                let clean = u.trimmingCharacters(in: CharacterSet(charactersIn: "/ \n\t"))
                if !clean.isEmpty { return (k, clean) }
            }
        }
        return (nil, nil)
    }

    func toJSONString() -> String? {
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let data = try? enc.encode(self) else { return nil }
        return String(data: data, encoding: .utf8)
    }

    /// Top-level keys a config push copies to the peer (see spec/contracts/peer-config-push.json).
    /// Everything else (agent guardrails, tokens, peers, Sonos, port, follow-keys, targetNits) is
    /// machine-local and never leaves this machine; the peer merges these keys into its own file.
    static let peerPushKeys = ["displays", "presets", "nitsSteps"]

    /// Compact JSON holding only `peerPushKeys`: the payload of a config push.
    func toPeerPushJSONString() -> String? {
        guard let data = try? JSONEncoder().encode(self),
              let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        var subset: [String: Any] = [:]
        for key in Self.peerPushKeys {
            if let value = root[key] { subset[key] = value }
        }
        guard let out = try? JSONSerialization.data(withJSONObject: subset, options: [.sortedKeys]) else { return nil }
        return String(data: out, encoding: .utf8)
    }

    /// Config for API output plus the derived effectiveMaxNits. Every value under a token / secret /
    /// password key, at any depth and in unknown keys too, and the userinfo of any URL are redacted.
    func toSanitizedJSONString() -> String {
        guard let data = try? JSONEncoder().encode(self),
              var root = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return "{}" }
        root = (Self.redactSecrets(root) as? [String: Any]) ?? [:]
        root["effectiveMaxNits"] = effectiveMaxNits
        guard let out = try? JSONSerialization.data(withJSONObject: root, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]),
              let text = String(data: out, encoding: .utf8) else { return "{}" }
        return text
    }

    static let redacted = "***REDACTED***"

    private static func isSecretKey(_ key: String) -> Bool {
        let low = key.lowercased()
        return low.contains("token") || low.contains("secret") || low.contains("password")
    }

    /// scheme://user:pass@host -> scheme://***REDACTED***@host
    static func redactURLUserInfo(_ value: String) -> String {
        guard let schemeEnd = value.range(of: "://"),
              let first = value.unicodeScalars.first, CharacterSet.letters.contains(first) else { return value }
        let scheme = value[value.startIndex..<schemeEnd.lowerBound]
        let schemeChars = CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "+.-"))
        guard scheme.unicodeScalars.allSatisfy({ schemeChars.contains($0) }) else { return value }
        let rest = value[schemeEnd.upperBound...]
        let authorityEnd = rest.firstIndex(where: { $0 == "/" || $0 == "?" || $0 == "#" }) ?? rest.endIndex
        guard let at = rest[rest.startIndex..<authorityEnd].lastIndex(of: "@") else { return value }
        return String(value[value.startIndex..<schemeEnd.upperBound]) + redacted + String(rest[at...])
    }

    /// Recursively redacts a JSONSerialization tree (see toSanitizedJSONString).
    static func redactSecrets(_ node: Any) -> Any {
        if let obj = node as? [String: Any] {
            var out: [String: Any] = [:]
            for (key, value) in obj {
                if key == "agentTokens", let entries = value as? [Any] {
                    // Named tokens keep their labels and scopes; each token value is redacted.
                    out[key] = entries.map { entry -> Any in
                        if entry is [String: Any] { return redactSecrets(entry) }
                        if entry is NSNull { return entry }
                        return redacted
                    }
                } else if isSecretKey(key) {
                    let hasValue: Bool
                    if value is NSNull {
                        hasValue = false
                    } else if let s = value as? String {
                        hasValue = !s.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                    } else if let a = value as? [Any] {
                        hasValue = !a.isEmpty
                    } else if let o = value as? [String: Any] {
                        hasValue = !o.isEmpty
                    } else if let n = value as? NSNumber, CFGetTypeID(n) == CFBooleanGetTypeID() {
                        hasValue = n.boolValue
                    } else {
                        hasValue = true
                    }
                    out[key] = hasValue ? redacted : value
                } else {
                    out[key] = redactSecrets(value)
                }
            }
            return out
        }
        if let arr = node as? [Any] { return arr.map { redactSecrets($0) } }
        if let s = node as? String { return redactURLUserInfo(s) }
        return node
    }

    // config.json holds the API tokens: it and its .bak / .corrupt-* copies are owner-only (0600),
    // created with that mode, and the default config folder is kept at 0700.
    static let privateFileMode: mode_t = 0o600
    static let privateDirMode: mode_t = 0o700

    /// Writes `data` to `url` through a 0600 temp file in the same folder and an atomic rename.
    static func writePrivateFile(_ data: Data, to url: URL) throws {
        let tmpPath = url.deletingLastPathComponent()
            .appendingPathComponent(".\(url.lastPathComponent).\(getpid()).\(UUID().uuidString).tmp", isDirectory: false).path
        let fd = Darwin.open(tmpPath, O_WRONLY | O_CREAT | O_EXCL, privateFileMode)
        guard fd >= 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        var failure: Int32 = 0
        data.withUnsafeBytes { (buf: UnsafeRawBufferPointer) in
            guard let base = buf.baseAddress else { return }
            var offset = 0
            while offset < buf.count {
                let n = Darwin.write(fd, base + offset, buf.count - offset)
                if n < 0 {
                    if errno == EINTR { continue }
                    failure = errno
                    return
                }
                offset += n
            }
        }
        if failure == 0 && fsync(fd) != 0 { failure = errno }
        Darwin.close(fd)
        if failure == 0 && Darwin.rename(tmpPath, url.path) != 0 { failure = errno }
        if failure != 0 {
            unlink(tmpPath)
            throw POSIXError(POSIXErrorCode(rawValue: failure) ?? .EIO)
        }
    }

    /// Upgrade path: a file written by an older build with group/other access becomes 0600.
    static func tightenPrivateFile(_ url: URL) {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
              let mode = (attrs[.posixPermissions] as? NSNumber)?.uint16Value,
              mode & 0o077 != 0 else { return }
        try? FileManager.default.setAttributes([.posixPermissions: NSNumber(value: privateFileMode)], ofItemAtPath: url.path)
    }

    /// Creates the config folder owner-only; the default ~/.config/desk-brightness is tightened to 0700.
    static func ensurePrivateConfigDir(_ dir: URL) throws {
        try FileManager.default.createDirectory(
            at: dir, withIntermediateDirectories: true,
            attributes: [.posixPermissions: NSNumber(value: privateDirMode)]
        )
        let custom = ProcessInfo.processInfo.environment["DESKLUX_CONFIG_PATH"] ?? ""
        guard custom.isEmpty else { return }
        tightenDir(dir)
    }

    private static func tightenDir(_ dir: URL) {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: dir.path),
              let mode = (attrs[.posixPermissions] as? NSNumber)?.uint16Value,
              mode & 0o077 != 0 else { return }
        try? FileManager.default.setAttributes([.posixPermissions: NSNumber(value: privateDirMode)], ofItemAtPath: dir.path)
    }

    /// Atomically writes this config. Returns false, leaving the file untouched, when the write fails,
    /// when this value stands in for an unreadable file (`loadError`), or when the file currently on
    /// disk cannot be read or parsed. The previous readable file is kept as config.json.bak.
    @discardableResult
    func save() -> Bool {
        let state = ConfigFileState.shared
        if loadError != nil {
            state.noteRefusedSave()
            return false
        }
        state.saveLock.lock()
        defer { state.saveLock.unlock() }
        do {
            let url = Self.configURL
            let dir = url.deletingLastPathComponent()
            try Self.ensurePrivateConfigDir(dir)

            let existing = Self.readFile(url)
            if existing.state == .invalid || existing.state == .ioError {
                Self.recordFailure(url, existing)
                state.noteRefusedSave()
                return false
            }
            if existing.state == .ok, let previous = existing.data {
                // One-deep backup of the last readable file before it is replaced.
                try? Self.writePrivateFile(previous, to: url.appendingPathExtension("bak"))
            }

            let enc = JSONEncoder()
            enc.outputFormatting = [.prettyPrinted, .sortedKeys]
            let data = try enc.encode(self)
            try Self.writePrivateFile(data, to: url)
            state.recordSuccess(data)
            return true
        } catch {
            return false
        }
    }

    var effectiveMaxNits: Double {
        lockToSwiftMax ? displays.swift.maxSdrNits : 500.0
    }

    func clampTargetNits(_ nits: Double) -> Double {
        min(max(nits.rounded(), 15.0), effectiveMaxNits)
    }

    func presetValue(named raw: String) -> Double? {
        let low = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        for (k, v) in presets where k.lowercased() == low {
            return v
        }
        if let v = Self.builtInLightingPresets[low] {
            return v
        }
        return nil
    }

    func allPresets() -> [String: Double] {
        var merged = Self.builtInLightingPresets
        for (k, v) in presets { merged[k] = v }
        return merged
    }

    func stepNits(current: Double, delta: Int) -> Double {
        if delta == 0 { return clampTargetNits(current) }
        let lim = effectiveMaxNits + 0.5
        let steps = nitsSteps.filter { $0 <= lim }.sorted()
        guard !steps.isEmpty else { return clampTargetNits(current) }
        if delta > 0 {
            guard let idx = steps.firstIndex(where: { $0 > current + 2.0 }) else {
                return steps[steps.count - 1]
            }
            let targetIdx = min(steps.count - 1, idx + delta - 1)
            return steps[targetIdx]
        } else {
            guard let idx = steps.lastIndex(where: { $0 < current - 2.0 }) else {
                return steps[0]
            }
            let targetIdx = max(0, idx + delta + 1)
            return steps[targetIdx]
        }
    }

    // MARK: - Curve Math (1:1 parity with DeskLuxWin)

    static func interpolateForward(_ curve: [[Double]], x: Double) -> Double {
        let pts = curve.filter { $0.count >= 2 }.sorted { $0[0] < $1[0] }
        guard let first = pts.first, let last = pts.last else { return 50.0 }
        if x <= first[0] { return first[1] }
        if x >= last[0] { return last[1] }
        for i in 0..<(pts.count - 1) {
            let x0 = pts[i][0], y0 = pts[i][1]
            let x1 = pts[i + 1][0], y1 = pts[i + 1][1]
            if x >= x0 && x <= x1 {
                let t = (x1 - x0) > 1e-6 ? (x - x0) / (x1 - x0) : 0.0
                return y0 + t * (y1 - y0)
            }
        }
        return last[1]
    }

    static func interpolateInverse(_ curve: [[Double]], y: Double) -> Double {
        let pts = curve.filter { $0.count >= 2 }.sorted { $0[1] < $1[1] }
        guard let first = pts.first, let last = pts.last else { return 200.0 }
        if y <= first[1] { return first[0] }
        if y >= last[1] { return last[0] }
        for i in 0..<(pts.count - 1) {
            let x0 = pts[i][0], y0 = pts[i][1]
            let x1 = pts[i + 1][0], y1 = pts[i + 1][1]
            if y >= y0 && y <= y1 {
                let t = (y1 - y0) > 1e-6 ? (y - y0) / (y1 - y0) : 0.0
                return x0 + t * (x1 - x0)
            }
        }
        return last[0]
    }

    static func upsertCurvePoint(_ curve: inout [[Double]], nits: Double, rawValue: Double, mergeWindowNits: Double = 10.0) {
        let roundedNits = nits.rounded()
        let roundedRaw = (rawValue * 10.0).rounded() / 10.0
        if let existing = curve.firstIndex(where: { $0.count >= 2 && abs($0[0] - roundedNits) <= mergeWindowNits }) {
            curve[existing] = [roundedNits, roundedRaw]
        } else {
            curve.append([roundedNits, roundedRaw])
        }

        curve.sort { $0[0] < $1[0] }
        if let idx = curve.firstIndex(where: { abs($0[0] - roundedNits) < 0.01 }) {
            if idx > 0 {
                for i in stride(from: idx - 1, through: 0, by: -1) {
                    if curve[i][1] > curve[i + 1][1] { curve[i][1] = curve[i + 1][1] }
                }
            }
            if idx + 1 < curve.count {
                for i in (idx + 1)..<curve.count {
                    if curve[i][1] < curve[i - 1][1] { curve[i][1] = curve[i - 1][1] }
                }
            }
        }
    }

    // MARK: - Swift Mappings

    func nitsToSwiftHdrSdrWhite(_ targetNits: Double) -> Int {
        let s = displays.swift
        let adjusted = (targetNits * s.hdrNitsScale) + s.hdrNitsOffset
        let clamped = min(max(adjusted, s.minHdrSdrWhiteNits), s.maxHdrSdrWhiteNits)
        let raw = Int(((clamped * 1000.0 / 80.0) / 50.0).rounded()) * 50
        return min(max(raw, 1000), 6000)
    }

    func swiftHdrSdrWhiteToNits(_ sdrWhiteLevel: Int) -> Double {
        let s = displays.swift
        let rawNits = Double(sdrWhiteLevel) * 80.0 / 1000.0
        let scale = abs(s.hdrNitsScale) > 1e-4 ? s.hdrNitsScale : 1.0
        return (((rawNits - s.hdrNitsOffset) / scale) * 10.0).rounded() / 10.0
    }

    func nitsToSwiftSdrPercent(_ targetNits: Double) -> Int {
        let clamped = min(max(targetNits, 15.0), displays.swift.maxSdrNits)
        let pct = Int(Self.interpolateForward(displays.swift.sdrCurve, x: clamped).rounded())
        return min(max(pct, 0), 100)
    }

    func swiftSdrPercentToNits(_ percent: Double) -> Double {
        let clamped = min(max(percent, 0.0), 100.0)
        return (Self.interpolateInverse(displays.swift.sdrCurve, y: clamped) * 10.0).rounded() / 10.0
    }

    // MARK: - Legion Mappings

    func nitsToLegionWmi(_ targetNits: Double) -> Int {
        let l = displays.legion
        let clamped = min(max(targetNits, l.minNits), l.maxNits)
        let raw = Self.interpolateForward(l.wmiCurve, x: clamped) + Double(l.trimOffset)
        return min(max(Int(raw.rounded()), 0), 100)
    }

    func legionWmiToNits(_ wmiPercent: Int) -> Double {
        let l = displays.legion
        let adjusted = min(max(Double(wmiPercent - l.trimOffset), 0.0), 100.0)
        return (Self.interpolateInverse(l.wmiCurve, y: adjusted) * 10.0).rounded() / 10.0
    }

    /// Finds an integer nits command value (15..500) that maps via DeskLuxWin's curve to the exact WMI percent.
    func legionWmiToTargetCommandNits(_ wmiPercent: Int) -> Int? {
        let target = min(max(wmiPercent, 0), 100)
        if target < nitsToLegionWmi(15.0) { return nil }
        var bestNits: Int?
        var bestDiff = Int.max
        for n in 15...500 {
            let mapped = nitsToLegionWmi(Double(n))
            let diff = abs(mapped - target)
            if diff == 0 { return n }
            if diff < bestDiff {
                bestDiff = diff
                bestNits = n
            }
        }
        return bestDiff <= 1 ? bestNits : nil
    }

    // MARK: - Retina Mappings

    func nitsToRetinaNits(_ targetNits: Double) -> Double {
        let r = displays.retina
        let val = (targetNits * r.nitsScale) + r.nitsOffset
        let clamped = min(max(val, r.minNits), r.maxNits)
        return (clamped * 10.0).rounded() / 10.0
    }

    func retinaNitsToTargetNits(_ retinaNits: Double) -> Double {
        let r = displays.retina
        let scale = abs(r.nitsScale) > 1e-4 ? r.nitsScale : 1.0
        return (((retinaNits - r.nitsOffset) / scale) * 10.0).rounded() / 10.0
    }
}

/// Watches ~/.config/desk-brightness for atomic config.json updates from Hammerspoon, Raycast, or DeskLuxWin.
final class ConfigDirectoryWatcher {
    private var fd: Int32 = -1
    private var source: DispatchSourceFileSystemObject?
    private var debounceWork: DispatchWorkItem?
    private var ignoreUntil: Date = .distantPast
    private let onChange: @Sendable () -> Void

    init(onChange: @escaping @Sendable () -> Void) {
        self.onChange = onChange
        start()
    }

    func markSelfWrite() {
        ignoreUntil = Date().addingTimeInterval(0.75)
    }

    private func start() {
        let dir = DeskLuxConfig.configDir
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        fd = open(dir.path, O_EVTONLY)
        guard fd >= 0 else { return }

        let src = DispatchSource.makeFileSystemObjectSource(
            fileDescriptor: fd,
            eventMask: [.write, .rename, .extend],
            queue: DispatchQueue.main
        )
        src.setEventHandler { [weak self] in
            guard let self else { return }
            if Date() < self.ignoreUntil { return }
            self.debounceWork?.cancel()
            let work = DispatchWorkItem { [weak self] in
                guard let self, Date() >= self.ignoreUntil else { return }
                self.onChange()
            }
            self.debounceWork = work
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.12, execute: work)
        }
        src.setCancelHandler { [fd = self.fd] in
            if fd >= 0 { close(fd) }
        }
        src.resume()
        source = src
    }

    deinit {
        debounceWork?.cancel()
        source?.cancel()
    }
}
