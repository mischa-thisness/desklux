import Combine
import Foundation

enum CalibrationPattern: String, CaseIterable, Identifiable {
    case split
    case white
    case gray
    case ui

    var id: String { rawValue }

    var shortLabel: String {
        switch self {
        case .split: return "1 Split Ramp"
        case .white: return "2 Full White"
        case .gray:  return "3 50% Gray"
        case .ui:    return "4 Light/Dark"
        }
    }
}

@MainActor
final class DeskLuxViewModel: ObservableObject {
    let coordinator = DeskLuxCoordinator()
    private(set) var config: DeskLuxConfig
    private var configWatcher: ConfigDirectoryWatcher?

    // Debounce & background tasks for silky-smooth slider dragging and key following
    private var masterLocalTask: Task<Void, Never>?
    private var masterPeerTask: Task<Void, Never>?
    private var masterImmediateTask: Task<Void, Never>?
    private var swiftTask: Task<Void, Never>?
    private var retinaTask: Task<Void, Never>?
    private var legionTask: Task<Void, Never>?
    private var retinaFollowTask: Task<Void, Never>?
    private var retinaFollowDebounceTask: Task<Void, Never>?

    private var suppressCallbacks = false
    private var suppressRetinaFollowUntil: Date = .distantPast
    private var lastObservedRetinaNits: Double?

    // Master Controls
    @Published var targetNits: Double = 240
    @Published var masterMaxNits: Double = 500
    @Published var syncPeer: Bool = true
    @Published var followLaptopKeys: Bool = true
    @Published var lockToSwiftMax: Bool = false
    @Published var activeTab: Int = 0

    // Swift (external OLED — dynamic owner: local Mac or Windows peer)
    @Published var swiftValue: Double = 240
    @Published var swiftMin: Double = 80
    @Published var swiftMax: Double = 480
    @Published var swiftIsHdr: Bool = true
    @Published var swiftOwner: String = "none"
    @Published var swiftReadout: String = "240 nits"
    @Published var swiftBadge: String = "Connecting…"

    // Retina (MacBook Pro XDR — local BetterDisplay :55777)
    @Published var retinaNits: Double = 289
    @Published var retinaOnline: Bool = true
    @Published var retinaReadout: String = "289 nits"
    @Published var retinaBadge: String = "Mac · BetterDisplay"
    @Published var retinaScale: Double = 1.205
    @Published var retinaOffset: Double = 0.0

    // Legion (Windows OLED — remote Peer Mesh :8443 -> DeskLuxWin.exe)
    @Published var legionWmi: Double = 70
    @Published var legionOnline: Bool = false
    @Published var legionLatencyMs: Int = 0
    @Published var legionReadout: String = "70%"
    @Published var legionBadge: String = "Connecting…"
    @Published var legionTrimOffset: Int = 0

    // Status & Calibration Studio state
    @Published var isRefreshing: Bool = false
    private var refreshQueriesPeer = false
    private var fullRefreshPending = false
    private var fullRefreshPendingShowStatus = false
    @Published var statusMessage: String = "Ready · ⌃⌥⌘D popover · ⌃⌥⌘− / = step · ⌃⌥⌘L match"
    @Published var curveSummary: String = ""
    @Published var calibrationPattern: CalibrationPattern = .split
    @Published var calibrationFullScreen: Bool = false

    // Callbacks into AppDelegate / Controllers
    var onMenuBarNeedsUpdate: (() -> Void)?
    var onOsdRequested: ((Double, Double, String, String) -> Void)?
    var onToggleCalibrationStudio: (() -> Void)?
    var onBeforeDisplaysOff: (() -> Void)?

    init() {
        self.config = DeskLuxConfig.load()
        self.coordinator.legionBridge.reloadCredentials(config: self.config)
        self.swiftOwner = self.coordinator.legionBridge.currentPeerName
        self.retinaBadge = "\(self.config.resolveLocalHostName()) · BetterDisplay"
        applyConfigToLocalFields(config)
        refreshCurveSummary()
        if config.loadError != nil {
            configErrorShown = true
            statusMessage = Self.configUnreadableStatus
        }

        self.configWatcher = ConfigDirectoryWatcher { [weak self] in
            Task { @MainActor in
                await self?.handleExternalConfigChange()
            }
        }

        if followLaptopKeys {
            startRetinaKeyWatcher()
        }
    }

    var localHostName: String { config.resolveLocalHostName() }
    var peerHostName: String { coordinator.legionBridge.currentPeerName }

    var menuBarTooltip: String {
        let legStr = legionOnline ? "Legion \(Int(legionWmi.rounded()))% (\(legionLatencyMs)ms)" : "Legion offline"
        return "DeskLux — \(Int(targetNits.rounded())) nits | Swift \(swiftReadout) [\(swiftOwner)] · Retina \(retinaReadout) · \(legStr)"
    }

    var legionHeaderPillText: String {
        let peer = peerHostName
        if !syncPeer { return "\(peer) Sync Off" }
        if legionOnline { return "\(peer) · \(legionLatencyMs) ms" }
        return "\(peer) · Offline"
    }

    var pushConfigButtonLabel: String {
        "Push Config → \(peerHostName)"
    }

    var capSwiftLabel: String {
        "Cap Swift \(Int(config.displays.swift.maxSdrNits.rounded()))n"
    }

    var retinaMinNits: Double { config.displays.retina.minNits }
    var retinaMaxNits: Double { config.displays.retina.maxNits }

    func isNearTarget(_ nits: Double) -> Bool {
        abs(targetNits - nits) <= 2.5
    }

    func suppressRetinaFollow(seconds: TimeInterval = 2.0) {
        let until = Date().addingTimeInterval(seconds)
        if until > suppressRetinaFollowUntil {
            suppressRetinaFollowUntil = until
        }
    }

    func shutdown() {
        stopRetinaKeyWatcher()
        masterLocalTask?.cancel()
        masterPeerTask?.cancel()
        masterImmediateTask?.cancel()
        swiftTask?.cancel()
        retinaTask?.cancel()
        legionTask?.cancel()
    }

    // MARK: - Follow Mac Brightness Keys Watcher (Parity with Windows Follow Fn)

    private func startRetinaKeyWatcher() {
        stopRetinaKeyWatcher()
        retinaFollowTask = Task { [weak self] in
            while !Task.isCancelled {
                guard let self else { break }
                guard self.followLaptopKeys else { break }

                let current = await self.coordinator.betterDisplay.getRetinaNitsOnly(config: self.config)
                guard !Task.isCancelled else { break }

                guard let rn = current else {
                    // BetterDisplay unreachable — back off cleanly to 4.5s
                    try? await Task.sleep(nanoseconds: 4_500_000_000)
                    continue
                }

                if Date() < self.suppressRetinaFollowUntil || self.isRefreshing || self.suppressCallbacks {
                    self.lastObservedRetinaNits = rn
                } else if let prev = self.lastObservedRetinaNits {
                    if abs(rn - prev) >= 2.5 {
                        self.lastObservedRetinaNits = rn
                        self.scheduleFollowRetinaChange(retinaNits: rn)
                    }
                } else {
                    self.lastObservedRetinaNits = rn
                }

                try? await Task.sleep(nanoseconds: 450_000_000)
            }
        }
    }

    private func stopRetinaKeyWatcher() {
        retinaFollowTask?.cancel()
        retinaFollowTask = nil
        retinaFollowDebounceTask?.cancel()
        retinaFollowDebounceTask = nil
    }

    private func scheduleFollowRetinaChange(retinaNits measuredRetinaNits: Double) {
        retinaFollowDebounceTask?.cancel()
        retinaFollowDebounceTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 160_000_000)
            guard !Task.isCancelled, let self, self.followLaptopKeys else { return }
            guard Date() >= self.suppressRetinaFollowUntil else { return }
            await self.handleExternalRetinaKeyChange(measuredRetinaNits)
        }
    }

    private func handleExternalRetinaKeyChange(_ measuredRetinaNits: Double) async {
        let mappedTarget = config.clampTargetNits(config.retinaNitsToTargetNits(measuredRetinaNits))
        suppressRetinaFollow(seconds: 1.5)

        suppressCallbacks = true
        targetNits = mappedTarget
        previewIndividualSliders(for: mappedTarget)
        retinaNits = measuredRetinaNits.rounded()
        retinaReadout = "\(Int(measuredRetinaNits.rounded())) nits"
        suppressCallbacks = false

        config.targetNits = mappedTarget
        saveConfigLocally()
        onMenuBarNeedsUpdate?()

        let detail = "Swift \(swiftReadout) · Retina \(retinaReadout) · Legion \(syncPeer ? "\(Int(legionWmi.rounded()))%" : "off")"
        onOsdRequested?(mappedTarget, masterMaxNits, detail, "Followed Mac Keys")

        // Mirror to Swift (if on Mac) & Legion in parallel — do NOT re-write Retina so F1/F2 feels native
        let isSwiftLocal = (swiftOwner == localHostName)
        let cfgSnapshot = config
        let coord = coordinator
        let doSyncPeer = syncPeer
        async let swiftWork: Void = {
            if isSwiftLocal {
                let sw01 = Double(cfgSnapshot.nitsToSwiftSdrPercent(mappedTarget)) / 100.0
                _ = await coord.betterDisplay.setBrightness(
                    config: cfgSnapshot,
                    retinaNits: nil,
                    swiftBrightness01: sw01
                )
            }
        }()
        async let legWork: Void = {
            if doSyncPeer {
                await self.pushMasterToLegion(nits: mappedTarget, respectCooldown: true)
            }
        }()
        _ = await (swiftWork, legWork)
    }

    // MARK: - Refresh

    /// Re-reads display state into the UI. With `queryPeer` false only this Mac's displays are
    /// read and the last known peer readouts are kept; that is the path for a change the peer
    /// itself just pushed here, so it is not asked for its status again.
    func refreshAll(showStatus: Bool = false, queryPeer: Bool = true) async {
        guard !isRefreshing else {
            // A full refresh must not be lost behind a local-only one that is already running.
            if queryPeer && !refreshQueriesPeer {
                fullRefreshPending = true
                fullRefreshPendingShowStatus = fullRefreshPendingShowStatus || showStatus
            }
            return
        }
        await refreshOnce(showStatus: showStatus, queryPeer: queryPeer)
        if fullRefreshPending {
            let pendingShowStatus = fullRefreshPendingShowStatus
            fullRefreshPending = false
            fullRefreshPendingShowStatus = false
            await refreshOnce(showStatus: pendingShowStatus, queryPeer: true)
        }
    }

    private func refreshOnce(showStatus: Bool, queryPeer: Bool) async {
        isRefreshing = true
        refreshQueriesPeer = queryPeer
        defer { isRefreshing = false }

        if showStatus {
            coordinator.legionBridge.reloadCredentials()
            coordinator.legionBridge.clearOfflineCooldown()
        }

        config = DeskLuxConfig.load()
        let report = await coordinator.getStatus(config: config, queryPeer: queryPeer)

        suppressCallbacks = true
        defer { suppressCallbacks = false }

        applyConfigToLocalFields(config)

        // Retina (local BetterDisplay)
        let localHost = report.localHost
        let peerHost = report.peerHost
        retinaOnline = report.mac.retinaPresent
        if let rn = report.mac.retinaNits {
            retinaNits = rn.rounded()
            lastObservedRetinaNits = rn
            retinaReadout = "\(Int(rn.rounded())) nits"
            retinaBadge = "\(localHost) · BetterDisplay (\(report.mac.latencyMs) ms)"
        } else {
            retinaReadout = "Offline"
            retinaBadge = "BetterDisplay :55777 offline"
        }

        // Swift (dynamic owner: local Mac vs Windows peer)
        // Without a peer query the owner is only known when Swift is attached to this Mac.
        if queryPeer || report.mac.swiftPresentOnMac {
            swiftOwner = report.swiftOwner
        }
        if report.mac.swiftPresentOnMac {
            swiftIsHdr = false
            swiftMin = 0
            swiftMax = 100
            let pct = ((report.mac.swiftBrightness01 ?? 0.5) * 100.0).rounded()
            swiftValue = pct
            swiftReadout = "\(Int(pct))%"
            swiftBadge = report.mac.swiftHdrOnMac ? "\(localHost) · BetterDisplay HDR" : "\(localHost) · BetterDisplay"
        } else if !queryPeer {
            // Peer not queried: keep the last known Swift owner, badge and readout.
        } else if let sw = report.legion.payload?.local?.swift {
            let hdr = sw.hdrEnabled ?? true
            swiftIsHdr = hdr
            if hdr {
                swiftMin = config.displays.swift.minHdrSdrWhiteNits
                swiftMax = config.displays.swift.maxHdrSdrWhiteNits
                let val = (sw.sdrWhiteNits ?? sw.estimatedNits ?? targetNits).rounded()
                swiftValue = min(max(val, swiftMin), swiftMax)
                swiftReadout = "\(Int(swiftValue)) nits"
                swiftBadge = "\(peerHost) · HDR SDR-White"
            } else {
                swiftMin = 0
                swiftMax = 100
                let ddc = Double(sw.ddcBrightness ?? config.nitsToSwiftSdrPercent(targetNits))
                swiftValue = ddc
                swiftReadout = "\(Int(ddc))%"
                swiftBadge = "\(peerHost) · SDR DDC/CI"
            }
        } else {
            swiftBadge = report.legion.online ? "Not attached" : "Owner unknown (\(peerHost) offline)"
            swiftReadout = "—"
        }

        // Legion (remote Peer Mesh); a local-only refresh keeps the last known peer state
        if queryPeer {
            legionOnline = report.legion.online
            legionLatencyMs = report.legion.latencyMs
            if report.legion.online, let lg = report.legion.payload?.local?.legion {
                let wmi = Double(lg.wmiBrightness ?? config.nitsToLegionWmi(targetNits))
                legionWmi = wmi
                let est = Int((lg.estimatedNits ?? config.legionWmiToNits(Int(wmi))).rounded())
                legionReadout = "\(Int(wmi))% (~\(est)n)"
                legionBadge = "\(peerHost) · \(lg.controlMode ?? "WMI") (\(report.legion.latencyMs) ms)"
            } else {
                legionBadge = "\(peerHost) · \(report.legion.error ?? "Offline")"
                legionReadout = "Offline"
            }
        }

        if followLaptopKeys && retinaFollowTask == nil {
            startRetinaKeyWatcher()
        } else if !followLaptopKeys && retinaFollowTask != nil {
            stopRetinaKeyWatcher()
        }

        refreshCurveSummary()
        if showStatus {
            statusMessage = "Refreshed · Retina \(retinaReadout) · Swift [\(swiftOwner)] \(swiftReadout) · Legion \(legionOnline ? "\(legionLatencyMs) ms" : "offline")"
        }
        onMenuBarNeedsUpdate?()
    }

    private func handleExternalConfigChange() async {
        suppressRetinaFollow(seconds: 2.0)
        let fresh = DeskLuxConfig.load()
        let oldTarget = targetNits
        config = fresh

        suppressCallbacks = true
        applyConfigToLocalFields(fresh)
        previewIndividualSliders(for: fresh.targetNits)
        suppressCallbacks = false

        if followLaptopKeys && retinaFollowTask == nil {
            startRetinaKeyWatcher()
        } else if !followLaptopKeys && retinaFollowTask != nil {
            stopRetinaKeyWatcher()
        }

        refreshCurveSummary()
        if fresh.loadError != nil {
            configErrorShown = true
            statusMessage = Self.configUnreadableStatus
        } else if configErrorShown {
            configErrorShown = false
            statusMessage = "config.json is readable again · settings reloaded"
        } else if abs(fresh.targetNits - oldTarget) >= 0.5 {
            statusMessage = "Synced externally → \(Int(fresh.targetNits.rounded())) nits"
        }
        onMenuBarNeedsUpdate?()
    }

    private func applyConfigToLocalFields(_ cfg: DeskLuxConfig) {
        targetNits = cfg.clampTargetNits(cfg.targetNits)
        syncPeer = cfg.syncPeer
        followLaptopKeys = cfg.followLaptopKeys
        lockToSwiftMax = cfg.lockToSwiftMax
        masterMaxNits = cfg.effectiveMaxNits
        retinaScale = cfg.displays.retina.nitsScale
        retinaOffset = cfg.displays.retina.nitsOffset
        legionTrimOffset = cfg.displays.legion.trimOffset
    }

    private var configErrorShown = false
    private static let configUnreadableStatus = "config.json unreadable · using last good settings · changes are not saved until it is fixed"

    private func saveConfigLocally() {
        configWatcher?.markSelfWrite()
        if config.save() { return }
        let unreadable = !DeskLuxConfig.lastLoadStatus.valid
        configErrorShown = unreadable
        statusMessage = unreadable ? Self.configUnreadableStatus : "Settings could not be saved to config.json"
    }

    // MARK: - User Interactions (Sliders, Presets, Steps, Toggles)

    func onMasterSliderChanged(_ newValue: Double) {
        let clamped = config.clampTargetNits(newValue)
        if abs(targetNits - clamped) < 0.5 && !suppressCallbacks { return }
        targetNits = clamped
        guard !suppressCallbacks else { return }

        suppressRetinaFollow(seconds: 2.0)
        suppressCallbacks = true
        previewIndividualSliders(for: clamped)
        suppressCallbacks = false
        onMenuBarNeedsUpdate?()

        masterImmediateTask?.cancel()

        // Ultra-fast local BetterDisplay update (~18ms debounce)
        masterLocalTask?.cancel()
        masterLocalTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 18_000_000)
            guard !Task.isCancelled, let self else { return }
            await self.applyMasterLocal(nits: clamped)
        }

        // Coalesced Legion Peer Mesh update (~115ms debounce)
        if syncPeer {
            masterPeerTask?.cancel()
            masterPeerTask = Task { [weak self] in
                try? await Task.sleep(nanoseconds: 115_000_000)
                guard !Task.isCancelled, let self else { return }
                await self.pushMasterToLegion(nits: clamped, respectCooldown: true)
            }
        }
    }

    func applyPreset(_ key: String) {
        guard let nits = config.presetValue(named: key) else { return }
        applyTargetImmediately(nits, showOsd: true, title: "Preset: \(key.capitalized)")
    }

    func stepBrightness(delta: Int, showOsd: Bool = true) {
        let next = config.stepNits(current: targetNits, delta: delta)
        applyTargetImmediately(next, showOsd: showOsd, title: "Desk Brightness")
    }

    func setCalibrationAnchor(_ nits: Double) {
        applyTargetImmediately(nits, showOsd: false, title: "Calibration Anchor")
        statusMessage = "Anchor \(Int(nits.rounded())) nits — match Retina & Legion to Swift visually, then Save."
    }

    func syncFromCurrentRetina() {
        Task {
            let mac = await coordinator.betterDisplay.getState(config: config)
            guard let rn = mac.retinaNits else {
                statusMessage = "BetterDisplay Retina readout unavailable"
                return
            }
            let target = config.clampTargetNits(config.retinaNitsToTargetNits(rn))
            applyTargetImmediately(target, showOsd: true, title: "Matched to Mac XDR")
        }
    }

    func applyTargetImmediately(_ requestedNits: Double, showOsd: Bool, title: String = "Desk Brightness") {
        let clamped = config.clampTargetNits(requestedNits)
        suppressRetinaFollow(seconds: 2.2)

        suppressCallbacks = true
        targetNits = clamped
        previewIndividualSliders(for: clamped)
        suppressCallbacks = false
        onMenuBarNeedsUpdate?()

        masterLocalTask?.cancel()
        masterPeerTask?.cancel()
        masterImmediateTask?.cancel()

        if showOsd {
            let detail = "Swift \(swiftReadout) · Retina \(retinaReadout) · Legion \(syncPeer ? "\(Int(legionWmi.rounded()))%" : "off")"
            onOsdRequested?(clamped, masterMaxNits, detail, title)
        }

        let doPeer = syncPeer
        masterImmediateTask = Task { [weak self] in
            guard let self else { return }
            if doPeer {
                self.coordinator.legionBridge.clearOfflineCooldown()
            }
            async let localWork: Void = self.applyMasterLocal(nits: clamped)
            async let peerWork: Void = {
                guard doPeer else { return }
                await self.pushMasterToLegion(nits: clamped, respectCooldown: false)
            }()
            _ = await (localWork, peerWork)
        }
    }

    func onSwiftSliderChanged(_ newValue: Double) {
        let clamped = min(max(newValue.rounded(), swiftMin), swiftMax)
        swiftValue = clamped
        swiftReadout = swiftIsHdr ? "\(Int(clamped)) nits" : "\(Int(clamped))%"
        guard !suppressCallbacks else { return }

        swiftTask?.cancel()
        swiftTask = Task { [weak self] in
            let isLocal = (self?.swiftOwner == self?.localHostName)
            let delayNs: UInt64 = isLocal ? 20_000_000 : 110_000_000
            try? await Task.sleep(nanoseconds: delayNs)
            guard !Task.isCancelled, let self else { return }
            let localHost = self.localHostName
            let peerHost = self.peerHostName
            if self.swiftOwner == localHost {
                let res = await self.coordinator.betterDisplay.setBrightness(
                    config: self.config,
                    retinaNits: nil,
                    swiftBrightness01: clamped / 100.0
                )
                self.statusMessage = res.swiftOk
                    ? "Swift [\(localHost)] → \(Int(clamped))% (\(res.latencyMs) ms)"
                    : "Swift error: \(res.detail)"
            } else {
                let res = await self.coordinator.legionBridge.setSwiftDirectOnLegion(
                    value: clamped,
                    isHdr: self.swiftIsHdr,
                    config: self.config
                )
                self.legionOnline = res.ok
                if res.latencyMs > 0 { self.legionLatencyMs = res.latencyMs }
                self.statusMessage = res.ok
                    ? "Swift [\(peerHost)] → \(res.detail) (\(res.latencyMs) ms)"
                    : "Swift [\(peerHost)] error: \(res.detail)"
            }
        }
    }

    func onRetinaSliderChanged(_ newValue: Double) {
        let clamped = min(max(newValue.rounded(), config.displays.retina.minNits), config.displays.retina.maxNits)
        retinaNits = clamped
        retinaReadout = "\(Int(clamped)) nits"
        guard !suppressCallbacks else { return }

        suppressRetinaFollow(seconds: 2.0)
        retinaTask?.cancel()
        retinaTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 16_000_000)
            guard !Task.isCancelled, let self else { return }
            let localHost = self.localHostName
            let res = await self.coordinator.betterDisplay.setBrightness(
                config: self.config,
                retinaNits: clamped,
                swiftBrightness01: nil
            )
            self.lastObservedRetinaNits = clamped
            self.retinaOnline = res.retinaOk
            self.retinaBadge = res.retinaOk
                ? "\(localHost) · BetterDisplay (\(res.latencyMs) ms)"
                : "BetterDisplay error"
            self.statusMessage = res.retinaOk
                ? "Retina → \(Int(clamped)) nits (\(res.latencyMs) ms)"
                : "Retina error: \(res.detail)"
        }
    }

    func onLegionSliderChanged(_ newValue: Double) {
        let clamped = min(max(newValue.rounded(), 0), 100)
        legionWmi = clamped
        let est = Int(config.legionWmiToNits(Int(clamped)).rounded())
        legionReadout = "\(Int(clamped))% (~\(est)n)"
        guard !suppressCallbacks else { return }

        legionTask?.cancel()
        legionTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 110_000_000)
            guard !Task.isCancelled, let self else { return }
            let peerHost = self.peerHostName
            let res = await self.coordinator.legionBridge.setLegionWmiDirect(Int(clamped), config: self.config)
            self.legionOnline = res.ok
            if res.latencyMs > 0 { self.legionLatencyMs = res.latencyMs }
            self.legionBadge = res.ok
                ? "\(peerHost) · WMI (\(res.latencyMs) ms)"
                : "\(peerHost) · \(res.detail)"
            self.statusMessage = res.ok
                ? "Legion → \(res.detail) (\(res.latencyMs) ms)"
                : "Legion error: \(res.detail)"
            self.onMenuBarNeedsUpdate?()
        }
    }

    // MARK: - Feature Toggles & Per-Display Trim Controls

    func toggleSyncPeer() {
        syncPeer.toggle()
        config.syncPeer = syncPeer
        saveConfigLocally()
        statusMessage = syncPeer ? "Legion Peer Mesh sync enabled" : "Local-only mode (Legion sync paused)"
        onMenuBarNeedsUpdate?()
    }

    func toggleFollowLaptopKeys() {
        followLaptopKeys.toggle()
        config.followLaptopKeys = followLaptopKeys
        saveConfigLocally()
        if followLaptopKeys {
            lastObservedRetinaNits = retinaNits
            startRetinaKeyWatcher()
        } else {
            stopRetinaKeyWatcher()
        }
        statusMessage = followLaptopKeys ? "Following Mac brightness keys" : "Mac brightness key follow paused"
    }

    func toggleLockToSwiftMax() {
        lockToSwiftMax.toggle()
        config.lockToSwiftMax = lockToSwiftMax
        saveConfigLocally()
        masterMaxNits = config.effectiveMaxNits
        if targetNits > masterMaxNits {
            applyTargetImmediately(masterMaxNits, showOsd: false)
        }
        statusMessage = lockToSwiftMax
            ? "Capped master slider to Swift SDR max (\(Int(config.displays.swift.maxSdrNits)) nits)"
            : "Full luminance range unlocked (15–500 nits)"
    }

    func adjustRetinaScale(by delta: Double) {
        let next = min(max(((retinaScale + delta) * 1000.0).rounded() / 1000.0, 0.60), 1.60)
        retinaScale = next
        config.displays.retina.nitsScale = next
        saveConfigLocally()
        refreshCurveSummary()
        let newRet = config.nitsToRetinaNits(targetNits)
        onRetinaSliderChanged(newRet)
        statusMessage = String(format: "Retina scale → %.3fx (Retina %.0f nits)", next, newRet)
    }

    func adjustLegionTrim(by delta: Int) {
        let next = min(max(legionTrimOffset + delta, -15), 15)
        legionTrimOffset = next
        config.displays.legion.trimOffset = next
        saveConfigLocally()
        refreshCurveSummary()
        let newWmi = Double(config.nitsToLegionWmi(targetNits))
        onLegionSliderChanged(newWmi)
        statusMessage = "Legion WMI trim → \(next >= 0 ? "+\(next)" : "\(next)")% (WMI \(Int(newWmi))%)"
    }

    // MARK: - Calibration Save & Bidirectional Config Sync

    func saveCalibrationPoint() async {
        let refNits = (swiftOwner != "none" && swiftIsHdr) ? swiftValue : targetNits
        let swiftSdrPct: Int? = (swiftOwner != "none" && !swiftIsHdr) ? Int(swiftValue.rounded()) : nil
        let legWmi: Int? = legionOnline ? Int(legionWmi.rounded()) : nil
        let retActual: Double? = retinaOnline ? retinaNits : nil

        configWatcher?.markSelfWrite()
        let (ok, msg, updatedConfig) = await coordinator.saveCalibrationPoint(
            config: config,
            referenceNits: refNits,
            legionWmi: legWmi,
            retinaMeasuredNits: retActual,
            swiftSdrPercent: swiftSdrPct,
            pushToLegion: syncPeer
        )
        config = updatedConfig

        suppressCallbacks = true
        applyConfigToLocalFields(config)
        suppressCallbacks = false
        refreshCurveSummary()
        statusMessage = ok ? "Saved: \(msg)" : "Calibration error: \(msg)"
    }

    func pushConfigToLegion() async {
        guard let json = config.toJSONString() else { return }
        let peer = peerHostName
        statusMessage = "Pushing config.json to \(peer)…"
        let (ok, detail) = await coordinator.legionBridge.pushConfigToLegion(json)
        statusMessage = ok ? "Calibration config pushed to \(peer)." : "Push failed: \(detail)"
    }

    func toggleLegionCalibrationOverlay() async {
        let (ok, detail) = await coordinator.legionBridge.toggleLegionCalibrationUI()
        statusMessage = ok ? detail : "Legion patch toggle failed: \(detail)"
    }

    func syncLegionCalibrationOverlay(mode: String) async {
        guard syncPeer && legionOnline else { return }
        _ = await coordinator.legionBridge.setLegionCalibrationOverlay(mode: mode)
    }

    func turnOffAllDisplaysKeepAwake() {
        onBeforeDisplaysOff?()
        let syncNow = syncPeer
        let cfgSnapshot = config
        statusMessage = syncNow
            ? "Turning off all mesh displays (keeping machines awake)…"
            : "Turning off Mac displays (keeping machine awake)…"
        Task {
            try? await Task.sleep(nanoseconds: 220_000_000)
            let res = await coordinator.turnOffAllDisplaysKeepAwake(
                config: cfgSnapshot,
                includePeer: syncNow,
                delayMs: 180,
                dryRun: false
            )
            statusMessage = res.detail
        }
    }

    func wakeAllDisplays() {
        let syncNow = syncPeer
        let cfgSnapshot = config
        statusMessage = "Waking mesh displays…"
        Task {
            let (_, detail, _) = await coordinator.wakeAllDisplays(config: cfgSnapshot, includePeer: syncNow)
            statusMessage = detail
        }
    }

    // MARK: - Internal Apply Helpers

    private func previewIndividualSliders(for nits: Double) {
        let ret = config.nitsToRetinaNits(nits).rounded()
        retinaNits = ret
        if retinaOnline { retinaReadout = "\(Int(ret)) nits" }

        let wmi = Double(config.nitsToLegionWmi(nits))
        legionWmi = wmi
        if legionOnline {
            legionReadout = "\(Int(wmi))% (~\(Int(nits.rounded()))n)"
        }

        if swiftOwner == localHostName {
            let pct = Double(config.nitsToSwiftSdrPercent(nits))
            swiftValue = pct
            swiftReadout = "\(Int(pct))%"
        } else if swiftOwner == peerHostName {
            if swiftIsHdr {
                let sdrW = config.nitsToSwiftHdrSdrWhite(nits)
                let actual = (Double(sdrW) * 80.0 / 1000.0).rounded()
                swiftValue = min(max(actual, swiftMin), swiftMax)
                swiftReadout = "\(Int(swiftValue)) nits"
            } else {
                let pct = Double(config.nitsToSwiftSdrPercent(nits))
                swiftValue = pct
                swiftReadout = "\(Int(pct))%"
            }
        }
    }

    private func applyMasterLocal(nits: Double) async {
        suppressRetinaFollow(seconds: 2.0)
        let localHost = localHostName
        let retNits = config.nitsToRetinaNits(nits)
        let swift01: Double? = (swiftOwner == localHost)
            ? Double(config.nitsToSwiftSdrPercent(nits)) / 100.0
            : nil

        let res = await coordinator.betterDisplay.setBrightness(
            config: config,
            retinaNits: retNits,
            swiftBrightness01: swift01
        )
        if res.retinaOk {
            lastObservedRetinaNits = retNits
        }
        retinaOnline = res.retinaOk
        if res.retinaOk {
            retinaBadge = "\(localHost) · BetterDisplay (\(res.latencyMs) ms)"
        }
        config.targetNits = nits
        saveConfigLocally()
        if !syncPeer {
            statusMessage = res.ok
                ? "Mac synced → \(Int(nits.rounded())) nits (\(res.latencyMs) ms)"
                : "BetterDisplay error: \(res.detail)"
        }
    }

    private func pushMasterToLegion(nits: Double, respectCooldown: Bool) async {
        guard syncPeer else { return }
        let peerHost = peerHostName
        let onlyDisplay: String? = (swiftOwner == localHostName) ? "legion" : nil
        let res = await coordinator.legionBridge.setNits(
            nits,
            onlyDisplay: onlyDisplay,
            respectCooldown: respectCooldown
        )
        legionOnline = res.ok
        if res.latencyMs > 0 { legionLatencyMs = res.latencyMs }
        legionBadge = res.ok
            ? "\(peerHost) · Synced (\(res.latencyMs) ms)"
            : "\(peerHost) · \(res.detail)"
        if res.ok {
            let wmi = Int(legionWmi.rounded())
            legionReadout = "\(wmi)% (~\(Int(nits.rounded()))n)"
            statusMessage = "Synced \(Int(nits.rounded())) nits across all 3 displays (\(res.latencyMs) ms)"
        } else {
            statusMessage = "Mac synced · \(peerHost) offline (\(res.detail))"
        }
        onMenuBarNeedsUpdate?()
    }

    private func refreshCurveSummary() {
        let pts = config.displays.legion.wmiCurve
            .filter { $0.count >= 2 }
            .sorted { $0[0] < $1[0] }
            .map { "\(Int($0[0].rounded()))n→\(Int($0[1].rounded()))%" }
            .joined(separator: "  ")
        let trimStr = config.displays.legion.trimOffset >= 0
            ? "+\(config.displays.legion.trimOffset)%"
            : "\(config.displays.legion.trimOffset)%"
        curveSummary = String(
            format: "Legion WMI: %@\nRetina scale: %.3fx (offset %.0fn) · Legion trim: %@",
            pts,
            config.displays.retina.nitsScale,
            config.displays.retina.nitsOffset,
            trimStr
        )
    }
}
