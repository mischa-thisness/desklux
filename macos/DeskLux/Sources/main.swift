import AppKit
import Darwin
import SwiftUI

@MainActor
final class DeskLuxAppDelegate: NSObject, NSApplicationDelegate, NSPopoverDelegate {
    private var statusItem: NSStatusItem!
    private var popover: NSPopover!
    private var model: DeskLuxViewModel!
    private var agentServer: DeskLuxAgentServer!
    private var hotKeyManager: HotKeyManager!
    private var osdController: DeskLuxOsdController!
    private var calibrationStudio: CalibrationStudioController!

    private var distCmdObserver: NSObjectProtocol?
    private var distRefreshObserver: NSObjectProtocol?
    private var distOsdObserver: NSObjectProtocol?
    private var distWillApplyObserver: NSObjectProtocol?
    private var distPatchObserver: NSObjectProtocol?
    private var screenParamsObserver: NSObjectProtocol?
    private var screenRefreshWork: DispatchWorkItem?
    private var termSource: DispatchSourceSignal?
    private var intSource: DispatchSourceSignal?
    private var popoverKeyMonitor: Any?

    func applicationDidFinishLaunching(_ notification: Notification) {
        // Single-instance check: if another DeskLux.app is already running, toggle its popover & exit cleanly
        if let bundleID = Bundle.main.bundleIdentifier {
            let running = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID)
            if running.count > 1 {
                DistributedNotificationCenter.default().postNotificationName(
                    DeskLuxNotifications.command,
                    object: "toggle",
                    userInfo: nil,
                    deliverImmediately: true
                )
                NSApp.terminate(nil)
                return
            }
        }

        NSApp.setActivationPolicy(.accessory)

        // Create the agent API token before the view model loads config, so its later saves keep it.
        DeskLuxConfig.ensureApiToken()
        model = DeskLuxViewModel()
        agentServer = DeskLuxAgentServer(coordinator: model.coordinator) { [weak self] in
            Task { @MainActor in
                await self?.model.refreshAll(showStatus: false)
            }
        }
        agentServer.confirmHandler = { request, completion in
            DispatchQueue.main.async {
                let allowed = MainActor.assumeIsolated { DeskLuxAppDelegate.askAgentConfirmation(request) }
                completion(allowed)
            }
        }
        agentServer.start()
        osdController = DeskLuxOsdController()
        calibrationStudio = CalibrationStudioController()
        hotKeyManager = HotKeyManager()

        model.onMenuBarNeedsUpdate = { [weak self] in
            self?.updateStatusButton()
            self?.agentServer?.broadcastSseStatus()
        }
        model.onOsdRequested = { [weak self] nits, maxNits, detail, title in
            self?.osdController.show(nits: nits, maxNits: maxNits, detail: detail, title: title)
        }
        model.onToggleCalibrationStudio = { [weak self] in
            guard let self else { return }
            self.popover.performClose(nil)
            self.calibrationStudio.toggle(model: self.model)
        }
        model.onBeforeDisplaysOff = { [weak self] in
            self?.popover.performClose(nil)
        }

        // Menu bar status item: icon-only sun + live luminance bar (tooltip retains full nits readout)
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let btn = statusItem.button {
            btn.imagePosition = .imageOnly
            btn.action = #selector(statusBarClicked(_:))
            btn.target = self
            btn.sendAction(on: [.leftMouseUp, .rightMouseUp])
        }

        let hosting = NSHostingController(rootView: DeskLuxPopoverView(model: model))
        hosting.preferredContentSize = DeskLuxPopoverView.popoverSize
        hosting.view.frame = NSRect(origin: .zero, size: DeskLuxPopoverView.popoverSize)

        popover = NSPopover()
        popover.behavior = .transient
        popover.animates = true
        popover.appearance = NSAppearance(named: .darkAqua)
        popover.contentSize = DeskLuxPopoverView.popoverSize
        popover.contentViewController = hosting
        popover.delegate = self

        updateStatusButton()

        // Carbon global hotkey: ⌃⌥⌘D toggles DeskLux popover (zero Accessibility prompts)
        hotKeyManager.onTogglePopover = { [weak self] in
            self?.togglePopoverFromTrigger()
        }
        hotKeyManager.start()

        // Auto-detect display hot-plug / KVM input switching (PG32UCDP moving between Mac and Windows)
        screenParamsObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                guard let self else { return }
                self.screenRefreshWork?.cancel()
                let work = DispatchWorkItem { [weak self] in
                    Task { @MainActor in
                        await self?.model.refreshAll(showStatus: false)
                    }
                }
                self.screenRefreshWork = work
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.65, execute: work)
            }
        }

        // Distributed notifications for single-instance CLI / Raycast / scripts / peer mesh.
        // Any process in the session (sandboxed apps included) can post these, so they only drive
        // UI: popover, refresh, OSD and calibration patches. Display power is not accepted here;
        // `DeskLux --displays-off` turns the displays off from the CLI process, and agents use the
        // authenticated API, which is the only place the agent guardrails apply.
        let dnc = DistributedNotificationCenter.default()
        distCmdObserver = dnc.addObserver(forName: DeskLuxNotifications.command, object: nil, queue: .main) { [weak self] note in
            let cmd = (note.object as? String)?.lowercased() ?? "toggle"
            Task { @MainActor in
                guard let self else { return }
                switch cmd {
                case "show":
                    self.showPopover()
                case "calibrate":
                    self.popover.performClose(nil)
                    self.calibrationStudio.toggle(model: self.model)
                case "toggle":
                    self.togglePopoverFromTrigger()
                default:
                    // Unknown objects, including the retired displays-off command, are ignored.
                    break
                }
            }
        }
        distWillApplyObserver = dnc.addObserver(forName: DeskLuxNotifications.willApply, object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in
                self?.model.suppressRetinaFollow(seconds: 2.5)
            }
        }
        distRefreshObserver = dnc.addObserver(forName: DeskLuxNotifications.refresh, object: nil, queue: .main) { [weak self] note in
            // A change pushed here by the peer (`--local`) refreshes local displays only.
            let localOnly = (note.object as? String) == DeskLuxNotifications.refreshLocalOnlyObject
            Task { @MainActor in
                self?.model.suppressRetinaFollow(seconds: 1.8)
                await self?.model.refreshAll(showStatus: false, queryPeer: !localOnly)
            }
        }
        distPatchObserver = dnc.addObserver(forName: DeskLuxNotifications.patch, object: nil, queue: .main) { [weak self] note in
            let mode = (note.object as? String)?.lowercased() ?? "split"
            Task { @MainActor in
                guard let self else { return }
                self.popover.performClose(nil)
                self.calibrationStudio.applyRemotePatch(mode: mode, model: self.model)
            }
        }
        distOsdObserver = dnc.addObserver(forName: DeskLuxNotifications.osd, object: nil, queue: .main) { [weak self] note in
            guard let payload = note.object as? String else { return }
            let parts = payload.split(separator: "|", maxSplits: 3).map(String.init)
            guard parts.count >= 2, let nits = Double(parts[0]), let maxNits = Double(parts[1]) else { return }
            let detail = parts.count >= 3 ? parts[2] : "Swift · Retina · Legion"
            let title = parts.count >= 4 ? parts[3] : "Desk Brightness"
            Task { @MainActor in
                self?.osdController.show(nits: nits, maxNits: maxNits, detail: detail, title: title)
            }
        }

        // Clean SIGTERM / SIGINT handling
        signal(SIGTERM, SIG_IGN)
        signal(SIGINT, SIG_IGN)
        let ts = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
        ts.setEventHandler { NSApp.terminate(nil) }
        ts.resume()
        termSource = ts

        let isrc = DispatchSource.makeSignalSource(signal: SIGINT, queue: .main)
        isrc.setEventHandler { NSApp.terminate(nil) }
        isrc.resume()
        intSource = isrc

        // Initial background live query of all 3 displays
        Task {
            await model.refreshAll(showStatus: false)
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        agentServer?.stop()
        hotKeyManager?.stop()
        model?.shutdown()
        calibrationStudio?.close(syncPeerOff: true)
        osdController?.hideImmediately()
        removePopoverKeyMonitor()
        screenRefreshWork?.cancel()
        if let o = screenParamsObserver { NotificationCenter.default.removeObserver(o) }
        let dnc = DistributedNotificationCenter.default()
        if let o = distCmdObserver { dnc.removeObserver(o) }
        if let o = distRefreshObserver { dnc.removeObserver(o) }
        if let o = distOsdObserver { dnc.removeObserver(o) }
        if let o = distWillApplyObserver { dnc.removeObserver(o) }
        if let o = distPatchObserver { dnc.removeObserver(o) }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showPopover()
        return true
    }

    /// Shared 0..32 vector specification matching Windows DeskLuxWin TrayIconRenderer 1:1:
    ///   - 8-ray radiant sun centered at (16.0, 12.6), core radius 4.5, rays 7.1..10.3 (round caps)
    ///   - Bottom live luminance micro-bar at y=27.6 (x=4.2..27.8) proportional to targetNits/maxNits
    ///   - Top-right emerald peer-online dot (#4CDF7A with subtle halo) when peer is active & connected
    private static func renderMenuBarSunIcon(targetNits: Double, maxNits: Double, syncedOnline: Bool) -> NSImage {
        let ptSize = NSSize(width: 18, height: 18)
        let img = NSImage(size: ptSize, flipped: true) { rect in
            guard let ctx = NSGraphicsContext.current?.cgContext else { return false }
            ctx.saveGState()
            let scale = rect.width / 32.0
            ctx.scaleBy(x: scale, y: scale)
            ctx.setAllowsAntialiasing(true)
            ctx.setShouldAntialias(true)

            let span = max(60.0, maxNits - 15.0)
            let ratio = CGFloat(min(max((targetNits - 15.0) / span, 0.05), 1.0))

            let accent = syncedOnline
                ? NSColor(calibratedRed: 1.0, green: 184.0 / 255.0, blue: 77.0 / 255.0, alpha: 1.0)
                : NSColor(calibratedRed: 188.0 / 255.0, green: 198.0 / 255.0, blue: 214.0 / 255.0, alpha: 1.0)

            // 1. 8-ray radiant sun
            let cx: CGFloat = 16.0
            let cy: CGFloat = 12.6
            let coreR: CGFloat = 4.5
            let rayIn: CGFloat = 7.1
            let rayOut: CGFloat = 10.3

            ctx.setStrokeColor(accent.cgColor)
            ctx.setLineWidth(2.35)
            ctx.setLineCap(.round)
            for i in 0..<8 {
                let ang = Double(i) * (.pi / 4.0)
                let c = CGFloat(cos(ang))
                let s = CGFloat(sin(ang))
                ctx.move(to: CGPoint(x: cx + c * rayIn, y: cy + s * rayIn))
                ctx.addLine(to: CGPoint(x: cx + c * rayOut, y: cy + s * rayOut))
            }
            ctx.strokePath()

            ctx.setFillColor(accent.cgColor)
            ctx.fillEllipse(in: CGRect(x: cx - coreR, y: cy - coreR, width: coreR * 2.0, height: coreR * 2.0))

            // 2. Bottom live luminance micro-bar
            let barY: CGFloat = 27.6
            let barX0: CGFloat = 4.2
            let barX1: CGFloat = 27.8
            ctx.setStrokeColor(NSColor.white.withAlphaComponent(0.39).cgColor)
            ctx.setLineWidth(2.7)
            ctx.setLineCap(.round)
            ctx.move(to: CGPoint(x: barX0, y: barY))
            ctx.addLine(to: CGPoint(x: barX1, y: barY))
            ctx.strokePath()

            let fillW = max(1.8, (barX1 - barX0) * ratio)
            ctx.setStrokeColor(accent.cgColor)
            ctx.move(to: CGPoint(x: barX0, y: barY))
            ctx.addLine(to: CGPoint(x: barX0 + fillW, y: barY))
            ctx.strokePath()

            // 3. Top-right emerald peer-online dot
            if syncedOnline {
                ctx.setFillColor(NSColor(calibratedRed: 18.0/255.0, green: 22.0/255.0, blue: 30.0/255.0, alpha: 0.92).cgColor)
                ctx.fillEllipse(in: CGRect(x: 22.4, y: 0.5, width: 8.8, height: 8.8))
                ctx.setFillColor(NSColor(calibratedRed: 76.0/255.0, green: 223.0/255.0, blue: 122.0/255.0, alpha: 1.0).cgColor)
                ctx.fillEllipse(in: CGRect(x: 23.8, y: 1.9, width: 6.0, height: 6.0))
            }

            ctx.restoreGState()
            return true
        }
        img.isTemplate = false
        return img
    }

    private func updateStatusButton() {
        guard let btn = statusItem.button else { return }
        let syncedOnline = model.syncPeer && model.legionOnline
        btn.image = Self.renderMenuBarSunIcon(
            targetNits: model.targetNits,
            maxNits: model.masterMaxNits,
            syncedOnline: syncedOnline
        )
        btn.title = ""
        btn.attributedTitle = NSAttributedString(string: "")
        if let bindError = agentServer?.bindError {
            btn.toolTip = "Agent API off: \(bindError)\n" + model.menuBarTooltip
        } else {
            btn.toolTip = model.menuBarTooltip
        }
    }

    @objc private func statusBarClicked(_ sender: NSStatusBarButton) {
        guard let event = NSApp.currentEvent else {
            togglePopoverFromTrigger()
            return
        }
        if event.type == .rightMouseUp {
            if popover.isShown { popover.performClose(nil) }
            showContextMenu()
        } else {
            togglePopoverFromTrigger()
        }
    }

    private func showContextMenu() {
        let menu = NSMenu()
        menu.addItem(withTitle: "Open DeskLux (⌃⌥⌘D)", action: #selector(menuOpenPopover), keyEquivalent: "")
        menu.addItem(withTitle: "Calibration Studio…", action: #selector(menuToggleCalibration), keyEquivalent: "")
        menu.addItem(.separator())
        menu.addItem(withTitle: "Turn Off All Displays (Keep Awake)", action: #selector(menuDisplaysOffKeepAwake), keyEquivalent: "")
        menu.addItem(withTitle: "Wake All Displays", action: #selector(menuWakeDisplays), keyEquivalent: "")
        menu.addItem(.separator())
        for item in DeskLuxConfig.orderedPresetKeys {
            let nits = Int((model.config.presetValue(named: item.key) ?? 200).rounded())
            let mi = NSMenuItem(
                title: "Preset: \(item.label) (\(nits) nits)",
                action: #selector(menuPresetDynamic(_:)),
                keyEquivalent: ""
            )
            mi.representedObject = item.key
            menu.addItem(mi)
        }
        menu.addItem(.separator())
        menu.addItem(withTitle: "Match All Displays to Mac XDR (⌃⌥⌘L)", action: #selector(menuSyncFromMac), keyEquivalent: "")
        menu.addItem(withTitle: "Sync All 3 Displays Now", action: #selector(menuSyncAllNow), keyEquivalent: "")
        menu.addItem(withTitle: "Refresh All 3 Displays", action: #selector(menuRefresh), keyEquivalent: "")
        menu.addItem(withTitle: model.pushConfigButtonLabel, action: #selector(menuPushConfig), keyEquivalent: "")
        menu.addItem(.separator())
        menu.addItem(withTitle: "Recent Agent Activity…", action: #selector(menuAgentActivity), keyEquivalent: "")
        menu.addItem(.separator())
        menu.addItem(withTitle: "Quit DeskLux", action: #selector(menuQuit), keyEquivalent: "q")

        for item in menu.items {
            item.target = self
        }
        statusItem.menu = menu
        statusItem.button?.performClick(nil)
        statusItem.menu = nil
    }

    private func togglePopoverFromTrigger() {
        if popover.isShown {
            popover.performClose(nil)
        } else {
            showPopover()
        }
    }

    private func showPopover() {
        guard let btn = statusItem.button else { return }
        popover.contentSize = DeskLuxPopoverView.popoverSize
        popover.show(relativeTo: btn.bounds, of: btn, preferredEdge: .minY)
        NSApp.activate(ignoringOtherApps: true)
        installPopoverKeyMonitor()
        Task {
            await model.refreshAll(showStatus: false)
        }
    }

    func popoverDidClose(_ notification: Notification) {
        removePopoverKeyMonitor()
    }

    private func installPopoverKeyMonitor() {
        removePopoverKeyMonitor()
        popoverKeyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self, self.popover.isShown else { return event }
            switch event.keyCode {
            case 53: // Esc
                self.popover.performClose(nil)
                return nil
            case 27, 78: // '-' / Numpad '-'
                self.model.stepBrightness(delta: -1, showOsd: true)
                return nil
            case 24, 69: // '=' / Numpad '+'
                self.model.stepBrightness(delta: 1, showOsd: true)
                return nil
            default:
                return event
            }
        }
    }

    private func removePopoverKeyMonitor() {
        if let m = popoverKeyMonitor {
            NSEvent.removeMonitor(m)
            popoverKeyMonitor = nil
        }
    }

    @objc private func menuOpenPopover() { showPopover() }
    @objc private func menuToggleCalibration() { popover.performClose(nil); calibrationStudio.toggle(model: model) }
    @objc private func menuDisplaysOffKeepAwake() { model.turnOffAllDisplaysKeepAwake() }
    @objc private func menuWakeDisplays() { model.wakeAllDisplays() }
    @objc private func menuPresetDynamic(_ sender: NSMenuItem) {
        if let key = sender.representedObject as? String {
            model.applyPreset(key)
        }
    }
    @objc private func menuSyncFromMac() { model.syncFromCurrentRetina() }
    @objc private func menuSyncAllNow() { model.applyTargetImmediately(model.targetNits, showOsd: true, title: "Synced All Displays") }
    @objc private func menuRefresh() { Task { await model.refreshAll(showStatus: true) } }
    @objc private func menuPushConfig() { Task { await model.pushConfigToLegion() } }
    @objc private func menuQuit() { NSApp.terminate(nil) }

    /// The last 20 mutating agent calls from the audit log (agent-audit.jsonl next to config.json).
    @objc private func menuAgentActivity() {
        let entries = AgentAccess.readAuditEntries(limit: 20)
        let alert = NSAlert()
        alert.messageText = "Recent Agent Activity"
        let listing = entries.isEmpty ? "No agent changes recorded yet.\n" : AgentAccess.formatAuditEntries(entries)
        alert.informativeText = listing + "\nFull log: " + AgentAccess.auditLogURL.path
        alert.addButton(withTitle: "OK")
        NSApp.activate(ignoringOtherApps: true)
        alert.runModal()
    }

    /// Asks the user to allow a sensitive agent action (peer change, config push). Deny is the default
    /// button and is chosen automatically when the countdown ends.
    static func askAgentConfirmation(_ request: AgentConfirmRequest) -> Bool {
        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = "DeskLux: allow agent action?"
        alert.informativeText = "An AI agent wants to do something that needs your approval:\n\n" + request.message
        let countdown = AgentConfirmCountdown(
            button: alert.addButton(withTitle: "Deny"), secondsLeft: max(1, request.timeoutSeconds))
        alert.addButton(withTitle: "Allow")
        let timer = Timer(timeInterval: 1, repeats: true) { t in
            MainActor.assumeIsolated {
                if !countdown.tick() {
                    t.invalidate()
                    NSApp.abortModal()
                }
            }
        }
        RunLoop.main.add(timer, forMode: .modalPanel)
        NSApp.activate(ignoringOtherApps: true)
        let response = alert.runModal()
        timer.invalidate()
        return response == .alertSecondButtonReturn
    }
}

/// Counts down the Deny button of the agent confirmation alert.
@MainActor
private final class AgentConfirmCountdown {
    private let button: NSButton
    private var secondsLeft: Int

    init(button: NSButton, secondsLeft: Int) {
        self.button = button
        self.secondsLeft = secondsLeft
        button.title = "Deny (\(secondsLeft))"
    }

    /// False once the time is up.
    func tick() -> Bool {
        secondsLeft -= 1
        guard secondsLeft > 0 else { return false }
        button.title = "Deny (\(secondsLeft))"
        return true
    }
}

// Headless CLI fast-path (runs without spawning AppKit GUI or menu bar icon)
if let cliExitCode = DeskLuxCLI.tryRunIfCLI(args: CommandLine.arguments) {
    let cfgStatus = DeskLuxConfig.lastLoadStatus
    if !cfgStatus.valid {
        let copyNote = cfgStatus.corruptCopyPath.map { " Copy kept at \($0)." } ?? ""
        var reason = cfgStatus.error ?? "config file cannot be read"
        while reason.hasSuffix(".") { reason.removeLast() }
        fputs("DeskLux warning: \(reason). The file was left untouched and nothing was saved.\(copyNote)\n", stderr)
    }
    exit(cliExitCode)
}

MainActor.assumeIsolated {
    let app = NSApplication.shared
    let delegate = DeskLuxAppDelegate()
    app.delegate = delegate
    app.run()
}
