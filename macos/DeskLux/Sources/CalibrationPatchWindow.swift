import AppKit
import SwiftUI

private enum PatchDisplayRole {
    case retina
    case swift
    case windowed
}

private struct CalibrationPatchCanvasView: View {
    @ObservedObject var model: DeskLuxViewModel
    let displayTitle: String
    let role: PatchDisplayRole
    let screenName: String
    let showDock: Bool
    let isFullScreen: Bool
    let isRemotePassive: Bool
    let onSelectPattern: (CalibrationPattern) -> Void
    let onNextScreen: () -> Void
    let onToggleFullScreen: () -> Void
    let onClose: () -> Void

    private let gold = Color(red: 1.0, green: 0.72, blue: 0.30)
    private let cyan = Color(red: 0.38, green: 0.80, blue: 1.0)
    private let green = Color(red: 0.30, green: 0.87, blue: 0.48)
    private let violet = Color(red: 0.65, green: 0.55, blue: 0.98)

    private var liveSubtitle: String {
        switch role {
        case .retina:
            return "\(model.retinaReadout) · \(model.retinaBadge)"
        case .swift:
            return "\(model.swiftReadout) · \(model.swiftBadge)"
        case .windowed:
            return "Screen: \(screenName) · Target \(Int(model.targetNits.rounded())) nits · Keys 1–4 · −/+ · F · Esc"
        }
    }

    var body: some View {
        ZStack {
            patternBody

            // Top overlay bar: identity badge (left) + controls (right)
            VStack {
                HStack(alignment: .top) {
                    // Display identity + live readout
                    HStack(spacing: 10) {
                        Image(systemName: "sun.max.fill")
                            .font(.system(size: 15, weight: .semibold))
                            .foregroundColor(gold)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(displayTitle)
                                .font(.system(size: 13, weight: .bold))
                                .foregroundColor(.white)
                            Text(liveSubtitle)
                                .font(.system(size: 11.5, design: .monospaced))
                                .foregroundColor(Color(red: 0.75, green: 0.80, blue: 0.86))
                                .lineLimit(1)
                                .truncationMode(.tail)
                        }
                    }
                    .padding(.horizontal, 14)
                    .padding(.vertical, 9)
                    .background(Color(red: 0.07, green: 0.086, blue: 0.118).opacity(0.88))
                    .overlay(
                        RoundedRectangle(cornerRadius: 12, style: .continuous)
                            .strokeBorder(Color.white.opacity(0.24), lineWidth: 1)
                    )
                    .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))

                    Spacer()

                    // Window / Full-screen / Next-Screen / Exit pills
                    HStack(spacing: 8) {
                        if !isRemotePassive {
                            if !isFullScreen && NSScreen.screens.count > 1 {
                                overlayPillButton(title: "Next Screen", icon: "display.2", action: onNextScreen)
                            }
                            overlayPillButton(
                                title: isFullScreen ? "Windowed (F)" : "Full-Screen All (F)",
                                icon: isFullScreen ? "arrow.down.right.and.arrow.up.left" : "arrow.up.left.and.arrow.down.right",
                                action: onToggleFullScreen
                            )
                        }
                        overlayPillButton(title: "Exit (Esc)", icon: "xmark", action: onClose)
                    }
                }
                .padding(.top, isFullScreen ? 42 : 16)
                .padding(.horizontal, 18)

                Spacer()

                if showDock {
                    studioDock
                        .padding(.bottom, 22)
                        .padding(.horizontal, 20)
                }
            }
        }
        .preferredColorScheme(.dark)
    }

    @ViewBuilder
    private var patternBody: some View {
        switch model.calibrationPattern {
        case .split:
            GeometryReader { geo in
                VStack(spacing: 0) {
                    // 62% Pure 100% SDR Paper White (exact 62/38 proportion matching Windows)
                    ZStack {
                        Color.white
                        VStack(spacing: 6) {
                            Text("100% SDR PAPER WHITE")
                                .font(.system(size: 21, weight: .semibold))
                                .foregroundColor(Color(white: 0.14).opacity(0.85))
                            Text("Compare perceived white brightness across ASUS PG32UCDP, MacBook Pro XDR, and Legion OLED")
                                .font(.system(size: 13.5))
                                .foregroundColor(Color(white: 0.35).opacity(0.85))
                        }
                    }
                    .frame(height: max(1, geo.size.height * 0.62))

                    // 38% 6-step Luminance Ramp Strip
                    HStack(spacing: 0) {
                        rampSwatch(white: 0.85, label: "85% WHITE", textWhite: 0.14)
                        rampSwatch(white: 0.65, label: "65% LIGHT GRAY", textWhite: 0.10)
                        rampSwatch(white: 0.50, label: "50% MID GRAY", textWhite: 0.98)
                        rampSwatch(white: 0.25, label: "25% DARK GRAY", textWhite: 0.90)
                        rampSwatch(white: 0.10, label: "10% NEAR BLACK", textWhite: 0.80)
                        rampSwatch(white: 0.00, label: "0% OLED BLACK", textWhite: 0.62)
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            }

        case .white:
            ZStack {
                Color.white
                Text("100% FULL-SCREEN WHITE")
                    .font(.system(size: 20, weight: .semibold))
                    .foregroundColor(Color(white: 0.78))
            }

        case .gray:
            ZStack {
                Color(white: 0.50)
                Text("50% FULL-SCREEN NEUTRAL GRAY (LOW-ABL MATCHING)")
                    .font(.system(size: 18, weight: .semibold))
                    .foregroundColor(Color(white: 0.72))
            }

        case .ui:
            HStack(spacing: 0) {
                ZStack {
                    Color(red: 0.98, green: 0.98, blue: 0.98)
                    VStack(alignment: .leading, spacing: 14) {
                        Text("Light Document Surface (#FAFAFA)")
                            .font(.system(size: 22, weight: .bold))
                            .foregroundColor(Color(red: 0.07, green: 0.08, blue: 0.10))
                        Text("The quick brown fox jumps over the lazy dog. 0123456789 — Compare paper comfort, contrast, and white-point warmth across PG32UCDP, MacBook Pro XDR, and Legion OLED.")
                            .font(.system(size: 15))
                            .foregroundColor(Color(red: 0.17, green: 0.19, blue: 0.23))
                            .lineSpacing(4)
                        Text("Pure #FFFFFF card on #FAFAFA canvas — subtle border & shadow visibility test.")
                            .font(.system(size: 13))
                            .foregroundColor(Color(red: 0.29, green: 0.32, blue: 0.38))
                            .padding(16)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .background(Color.white)
                            .overlay(RoundedRectangle(cornerRadius: 10).stroke(Color(red: 0.89, green: 0.90, blue: 0.93), lineWidth: 1))
                            .clipShape(RoundedRectangle(cornerRadius: 10))
                    }
                    .frame(maxWidth: 460)
                    .padding(36)
                }

                ZStack {
                    Color(red: 0.071, green: 0.086, blue: 0.118)
                    VStack(alignment: .leading, spacing: 14) {
                        Text("Dark IDE Surface (#12161E)")
                            .font(.system(size: 22, weight: .bold))
                            .foregroundColor(Color(red: 0.96, green: 0.97, blue: 0.98))
                        Text("The quick brown fox jumps over the lazy dog. 0123456789 — Verify crisp typography readability and shadow separation across OLED and Mini-LED panels.")
                            .font(.system(size: 15))
                            .foregroundColor(Color(red: 0.72, green: 0.76, blue: 0.82))
                            .lineSpacing(4)
                        Text("#1B212C surface card on #12161E canvas — dark-mode luminance parity test.")
                            .font(.system(size: 13))
                            .foregroundColor(Color(red: 0.56, green: 0.63, blue: 0.72))
                            .padding(16)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .background(Color(red: 0.106, green: 0.129, blue: 0.173))
                            .overlay(RoundedRectangle(cornerRadius: 10).stroke(Color(red: 0.17, green: 0.21, blue: 0.27), lineWidth: 1))
                            .clipShape(RoundedRectangle(cornerRadius: 10))
                    }
                    .frame(maxWidth: 460)
                    .padding(36)
                }
            }
        }
    }

    private func rampSwatch(white: Double, label: String, textWhite: Double) -> some View {
        ZStack(alignment: .top) {
            Color(white: white)
            Text(label)
                .font(.system(size: 11.5, weight: .semibold))
                .foregroundColor(Color(white: textWhite))
                .padding(.top, 14)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private func overlayPillButton(title: String, icon: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 6) {
                Image(systemName: icon)
                    .font(.system(size: 11, weight: .semibold))
                Text(title)
                    .font(.system(size: 12, weight: .semibold))
            }
            .foregroundColor(.white)
            .padding(.horizontal, 12)
            .padding(.vertical, 7)
            .background(Color(red: 0.07, green: 0.086, blue: 0.118).opacity(0.88))
            .overlay(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .strokeBorder(Color.white.opacity(0.24), lineWidth: 1)
            )
            .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        }
        .buttonStyle(.plain)
    }

    private var studioDock: some View {
        VStack(spacing: 11) {
            // Row 1: Pattern Selector + Anchor Buttons
            HStack(spacing: 8) {
                Text("PATTERN:")
                    .font(.system(size: 10.5, weight: .bold))
                    .foregroundColor(Color(red: 0.56, green: 0.63, blue: 0.72))
                ForEach(CalibrationPattern.allCases) { pat in
                    let active = model.calibrationPattern == pat
                    Button(pat.shortLabel) {
                        onSelectPattern(pat)
                    }
                    .buttonStyle(.plain)
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundColor(active ? gold : .white)
                    .padding(.horizontal, 10)
                    .padding(.vertical, 5)
                    .background(active ? gold.opacity(0.24) : Color.white.opacity(0.11))
                    .clipShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
                }

                Spacer(minLength: 10)

                Text("ANCHOR:")
                    .font(.system(size: 10.5, weight: .bold))
                    .foregroundColor(Color(red: 0.56, green: 0.63, blue: 0.72))
                ForEach([100, 160, 200, 240, 265], id: \.self) { anchor in
                    let isActive = model.isNearTarget(Double(anchor))
                    let isDefaultMatch = anchor == 240
                    Button("\(anchor)n") {
                        model.setCalibrationAnchor(Double(anchor))
                    }
                    .buttonStyle(.plain)
                    .font(.system(size: 11.5, weight: .semibold, design: .rounded))
                    .foregroundColor((isActive || isDefaultMatch) ? gold : .white)
                    .padding(.horizontal, 9)
                    .padding(.vertical, 5)
                    .background(isActive ? gold.opacity(0.30) : (isDefaultMatch ? gold.opacity(0.16) : Color.white.opacity(0.11)))
                    .overlay(
                        RoundedRectangle(cornerRadius: 7, style: .continuous)
                            .strokeBorder(isActive ? gold.opacity(0.55) : Color.clear, lineWidth: 1)
                    )
                    .clipShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
                }
            }

            // Row 2: Side-by-Side Live Match Sliders with Fine Nudge
            HStack(spacing: 10) {
                dockSliderCard(
                    title: "PG32UCDP (Swift)",
                    readout: model.swiftReadout,
                    accent: cyan,
                    value: Binding(get: { model.swiftValue }, set: { model.onSwiftSliderChanged($0) }),
                    range: model.swiftMin...max(model.swiftMin + 1, model.swiftMax),
                    step: model.swiftIsHdr ? 4 : 2,
                    disabled: model.swiftOwner == "none"
                )
                dockSliderCard(
                    title: "MacBook XDR (Retina)",
                    readout: model.retinaReadout,
                    accent: green,
                    value: Binding(get: { model.retinaNits }, set: { model.onRetinaSliderChanged($0) }),
                    range: model.retinaMinNits...model.retinaMaxNits,
                    step: 5,
                    disabled: !model.retinaOnline
                )
                dockSliderCard(
                    title: "Legion OLED (WMI)",
                    readout: model.legionReadout,
                    accent: violet,
                    value: Binding(get: { model.legionWmi }, set: { model.onLegionSliderChanged($0) }),
                    range: 0...100,
                    step: 1,
                    disabled: !model.legionOnline
                )
            }

            // Row 3: Status + Save Anchor + Done
            HStack(spacing: 10) {
                Text(model.statusMessage)
                    .font(.system(size: 11.5))
                    .foregroundColor(Color(red: 0.72, green: 0.76, blue: 0.82))
                    .lineLimit(1)
                    .truncationMode(.tail)
                Spacer()
                Button {
                    Task { await model.saveCalibrationPoint() }
                } label: {
                    Text("✓ Save Anchor + Sync Legion")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundColor(gold)
                        .padding(.horizontal, 14)
                        .padding(.vertical, 7)
                        .background(gold.opacity(0.22))
                        .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                }
                .buttonStyle(.plain)

                Button("Done (Esc)", action: onClose)
                    .buttonStyle(.plain)
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundColor(.white)
                    .padding(.horizontal, 12)
                    .padding(.vertical, 7)
                    .background(Color.white.opacity(0.14))
                    .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 13)
        .frame(maxWidth: 850)
        .background(Color(red: 0.067, green: 0.082, blue: 0.114).opacity(0.94))
        .overlay(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .strokeBorder(Color.white.opacity(0.25), lineWidth: 1)
        )
        .clipShape(RoundedRectangle(cornerRadius: 16, style: .continuous))
        .shadow(color: .black.opacity(0.60), radius: 24, x: 0, y: 8)
    }

    private func dockSliderCard(
        title: String,
        readout: String,
        accent: Color,
        value: Binding<Double>,
        range: ClosedRange<Double>,
        step: Double,
        disabled: Bool
    ) -> some View {
        VStack(spacing: 6) {
            HStack {
                Text(title)
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundColor(disabled ? Color.white.opacity(0.45) : accent)
                    .lineLimit(1)
                Spacer(minLength: 4)
                Text(readout)
                    .font(.system(size: 11.5, weight: .bold, design: .rounded))
                    .monospacedDigit()
                    .foregroundColor(disabled ? Color.white.opacity(0.45) : .white)
            }
            HStack(spacing: 6) {
                Button("−") {
                    value.wrappedValue = max(range.lowerBound, value.wrappedValue - step)
                }
                .buttonStyle(.plain)
                .disabled(disabled)
                .font(.system(size: 13, weight: .bold))
                .foregroundColor(.white)
                .frame(width: 24, height: 22)
                .background(Color.white.opacity(0.14))
                .clipShape(RoundedRectangle(cornerRadius: 6, style: .continuous))

                LuxSlider(value: value, range: range, accent: disabled ? Color.white.opacity(0.35) : accent)
                    .disabled(disabled)

                Button("+") {
                    value.wrappedValue = min(range.upperBound, value.wrappedValue + step)
                }
                .buttonStyle(.plain)
                .disabled(disabled)
                .font(.system(size: 13, weight: .bold))
                .foregroundColor(.white)
                .frame(width: 24, height: 22)
                .background(Color.white.opacity(0.14))
                .clipShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
            }
        }
        .opacity(disabled ? 0.55 : 1.0)
        .padding(.horizontal, 11)
        .padding(.vertical, 8)
        .background(Color.white.opacity(0.08))
        .clipShape(RoundedRectangle(cornerRadius: 11, style: .continuous))
    }
}

/// Manages either a movable/resizable Calibration Patch window, full-screen patches on every Mac screen,
/// or dock-free remote-controlled patches driven by a Windows peer over Tailscale Peer Mesh.
@MainActor
final class CalibrationStudioController {
    private var windows: [NSWindow] = []
    private var keyMonitor: Any?
    private weak var modelRef: DeskLuxViewModel?
    private var currentScreenIndex: Int = 0
    private var syncedPeerOverlay = false
    private var isRemotePassiveMode = false

    var isOpen: Bool { !windows.isEmpty }

    func toggle(model: DeskLuxViewModel) {
        if isOpen {
            close(syncPeerOff: true)
        } else {
            open(model: model, fullScreen: model.calibrationFullScreen, syncPeer: true)
        }
    }

    /// Driven remotely by `DeskLux patch <split|white|gray|ui|off>` from the Windows peer (no competing dock).
    func applyRemotePatch(mode: String, model: DeskLuxViewModel) {
        let low = mode.lowercased()
        if low == "off" {
            close(syncPeerOff: false)
            return
        }
        let pat = CalibrationPattern(rawValue: low) ?? .split
        model.calibrationPattern = pat
        if isOpen {
            return
        }
        isRemotePassiveMode = true
        openFullScreenWindows(model: model, showDock: false, isRemotePassive: true)
        syncedPeerOverlay = false
    }

    func open(model: DeskLuxViewModel, fullScreen: Bool, syncPeer: Bool = false) {
        closeWindowsOnly()
        isRemotePassiveMode = false
        modelRef = model
        model.calibrationFullScreen = fullScreen

        let screens = NSScreen.screens
        guard !screens.isEmpty else { return }

        if fullScreen {
            openFullScreenWindows(model: model, showDock: true, isRemotePassive: false)
        } else {
            let screen = screens[currentScreenIndex % screens.count]
            let vf = screen.visibleFrame
            let w = min(980.0, vf.width * 0.86)
            let h = min(680.0, vf.height * 0.84)
            let rect = NSRect(
                x: vf.midX - w / 2.0,
                y: vf.midY - h / 2.0,
                width: w,
                height: h
            )

            let win = NSWindow(
                contentRect: rect,
                styleMask: [.titled, .closable, .resizable, .fullSizeContentView],
                backing: .buffered,
                defer: false
            )
            win.title = "DeskLux Calibration Studio"
            win.titleVisibility = .hidden
            win.titlebarAppearsTransparent = true
            win.isMovableByWindowBackground = true
            win.level = .floating
            win.isReleasedWhenClosed = false
            win.minSize = NSSize(width: 780, height: 500)
            win.backgroundColor = .black

            let view = CalibrationPatchCanvasView(
                model: model,
                displayTitle: "DeskLux Calibration Studio (Drag Window)",
                role: .windowed,
                screenName: screen.localizedName,
                showDock: true,
                isFullScreen: false,
                isRemotePassive: false,
                onSelectPattern: { [weak self] pat in self?.selectPattern(pat) },
                onNextScreen: { [weak self] in self?.moveWindowedToNextScreen() },
                onToggleFullScreen: { [weak self] in
                    guard let self, let m = self.modelRef else { return }
                    self.open(model: m, fullScreen: true, syncPeer: false)
                },
                onClose: { [weak self] in self?.close(syncPeerOff: true) }
            )
            win.contentView = NSHostingView(rootView: view)
            win.makeKeyAndOrderFront(nil)
            windows.append(win)
        }

        NSApp.activate(ignoringOtherApps: true)
        installKeyMonitor()

        if syncPeer && model.syncPeer && model.legionOnline {
            syncedPeerOverlay = true
            let mode = model.calibrationPattern.rawValue
            Task { await model.syncLegionCalibrationOverlay(mode: mode) }
        }
    }

    private func openFullScreenWindows(model: DeskLuxViewModel, showDock: Bool, isRemotePassive: Bool) {
        closeWindowsOnly()
        modelRef = model
        let screens = NSScreen.screens
        guard !screens.isEmpty else { return }

        for (idx, screen) in screens.enumerated() {
            let isMain = (screen == NSScreen.main) || (idx == 0 && NSScreen.main == nil)
            let title = screen.localizedName
            let isRetina = title.localizedCaseInsensitiveContains("built-in") || title.localizedCaseInsensitiveContains("retina")
            let role: PatchDisplayRole = isRetina ? .retina : .swift

            let win = NSWindow(
                contentRect: screen.frame,
                styleMask: [.borderless],
                backing: .buffered,
                defer: false,
                screen: screen
            )
            win.setFrame(screen.frame, display: true)
            win.level = .floating
            win.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
            win.isReleasedWhenClosed = false
            win.backgroundColor = .black

            let view = CalibrationPatchCanvasView(
                model: model,
                displayTitle: isRetina ? "MacBook Pro XDR (Retina)" : title,
                role: role,
                screenName: title,
                showDock: showDock && isMain,
                isFullScreen: true,
                isRemotePassive: isRemotePassive,
                onSelectPattern: { [weak self] pat in self?.selectPattern(pat) },
                onNextScreen: { [weak self] in self?.moveWindowedToNextScreen() },
                onToggleFullScreen: { [weak self] in
                    guard let self, let m = self.modelRef else { return }
                    self.open(model: m, fullScreen: false, syncPeer: false)
                },
                onClose: { [weak self] in self?.close(syncPeerOff: !isRemotePassive) }
            )
            win.contentView = NSHostingView(rootView: view)
            if isRemotePassive {
                win.orderFrontRegardless()
            } else {
                win.makeKeyAndOrderFront(nil)
            }
            windows.append(win)
        }
        installKeyMonitor()
    }

    private func selectPattern(_ pat: CalibrationPattern) {
        guard let model = modelRef else { return }
        model.calibrationPattern = pat
        if syncedPeerOverlay && model.syncPeer {
            Task { await model.syncLegionCalibrationOverlay(mode: pat.rawValue) }
        }
    }

    private func moveWindowedToNextScreen() {
        let screens = NSScreen.screens
        guard screens.count > 1, let model = modelRef else { return }
        currentScreenIndex = (currentScreenIndex + 1) % screens.count
        open(model: model, fullScreen: false, syncPeer: false)
    }

    private func installKeyMonitor() {
        removeKeyMonitor()
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self, self.isOpen else { return event }
            switch event.keyCode {
            case 53: // Esc
                self.close(syncPeerOff: self.syncedPeerOverlay)
                return nil
            case 18, 83: // 1 / Numpad 1
                self.selectPattern(.split)
                return nil
            case 19, 84: // 2 / Numpad 2
                self.selectPattern(.white)
                return nil
            case 20, 85: // 3 / Numpad 3
                self.selectPattern(.gray)
                return nil
            case 21, 86: // 4 / Numpad 4
                self.selectPattern(.ui)
                return nil
            case 27, 78: // '-' / Numpad '-'
                self.modelRef?.stepBrightness(delta: -1, showOsd: false)
                return nil
            case 24, 69: // '=' / Numpad '+'
                self.modelRef?.stepBrightness(delta: 1, showOsd: false)
                return nil
            case 3: // F -> toggle full-screen (interactive mode only)
                if !self.isRemotePassiveMode, let m = self.modelRef {
                    self.open(model: m, fullScreen: !m.calibrationFullScreen, syncPeer: false)
                }
                return nil
            default:
                return event
            }
        }
    }

    private func removeKeyMonitor() {
        if let m = keyMonitor {
            NSEvent.removeMonitor(m)
            keyMonitor = nil
        }
    }

    private func closeWindowsOnly() {
        removeKeyMonitor()
        for w in windows {
            w.orderOut(nil)
            w.close()
        }
        windows.removeAll()
    }

    func close(syncPeerOff: Bool = true) {
        let shouldNotifyPeer = syncPeerOff && syncedPeerOverlay
        syncedPeerOverlay = false
        isRemotePassiveMode = false
        closeWindowsOnly()
        if shouldNotifyPeer, let m = modelRef, m.syncPeer {
            Task { await m.syncLegionCalibrationOverlay(mode: "off") }
        }
    }
}
