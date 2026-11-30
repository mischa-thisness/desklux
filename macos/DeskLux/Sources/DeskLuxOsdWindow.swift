import AppKit
import SwiftUI

@MainActor
private final class OsdPillViewModel: ObservableObject {
    @Published var title: String = "Desk Brightness"
    @Published var nits: Double = 240
    @Published var maxNits: Double = 500
    @Published var detail: String = ""
}

private struct OsdPillView: View {
    @ObservedObject var state: OsdPillViewModel

    private var fillRatio: CGFloat {
        CGFloat(min(max(state.nits / max(80.0, state.maxNits), 0.04), 1.0))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 8) {
                Image(systemName: "sun.max.fill")
                    .font(.system(size: 14, weight: .semibold))
                    .foregroundColor(Color(red: 1.0, green: 0.72, blue: 0.30))
                Text(state.title)
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundColor(Color(red: 0.96, green: 0.97, blue: 0.98))
                    .lineLimit(1)
                    .truncationMode(.tail)
                Spacer(minLength: 8)
                Text("\(Int(state.nits.rounded())) nits")
                    .font(.system(size: 13, weight: .bold, design: .rounded))
                    .monospacedDigit()
                    .foregroundColor(Color(red: 1.0, green: 0.72, blue: 0.30))
            }

            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    Capsule()
                        .fill(Color.white.opacity(0.16))
                    Capsule()
                        .fill(
                            LinearGradient(
                                colors: [
                                    Color(red: 1.0, green: 0.68, blue: 0.24),
                                    Color(red: 1.0, green: 0.80, blue: 0.42)
                                ],
                                startPoint: .leading,
                                endPoint: .trailing
                            )
                        )
                        .frame(width: max(8, geo.size.width * fillRatio))
                }
            }
            .frame(height: 6)

            Text(state.detail)
                .font(.system(size: 11, weight: .medium))
                .foregroundColor(Color(red: 0.67, green: 0.72, blue: 0.78))
                .lineLimit(1)
                .truncationMode(.tail)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
        .frame(width: 306)
        .background(
            ZStack {
                RoundedRectangle(cornerRadius: 16, style: .continuous)
                    .fill(Color(red: 0.075, green: 0.09, blue: 0.125).opacity(0.90))
                RoundedRectangle(cornerRadius: 16, style: .continuous)
                    .strokeBorder(Color.white.opacity(0.20), lineWidth: 1)
            }
        )
        .shadow(color: .black.opacity(0.45), radius: 18, x: 0, y: 8)
        .padding(16)
        .preferredColorScheme(.dark)
    }
}

/// Non-intrusive translucent macOS HUD/OSD pill shown when stepping brightness or applying presets.
@MainActor
final class DeskLuxOsdController {
    private let viewModel = OsdPillViewModel()
    private var hostingView: NSHostingView<OsdPillView>?
    private var panel: NSPanel?
    private var hideWork: DispatchWorkItem?
    private var showGeneration: UInt64 = 0

    func show(nits: Double, maxNits: Double, detail: String, title: String = "Desk Brightness") {
        showGeneration &+= 1
        let gen = showGeneration

        viewModel.title = title
        viewModel.nits = nits
        viewModel.maxNits = maxNits
        viewModel.detail = detail

        let hosting: NSHostingView<OsdPillView>
        let win: NSPanel
        if let existingPanel = panel, let existingHosting = hostingView {
            win = existingPanel
            hosting = existingHosting
        } else {
            hosting = NSHostingView(rootView: OsdPillView(state: viewModel))
            let fitting = hosting.fittingSize
            let p = NSPanel(
                contentRect: NSRect(origin: .zero, size: fitting),
                styleMask: [.borderless, .nonactivatingPanel],
                backing: .buffered,
                defer: false
            )
            p.isOpaque = false
            p.backgroundColor = .clear
            p.hasShadow = false
            p.ignoresMouseEvents = true
            p.level = .statusBar
            p.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenAuxiliary]
            p.contentView = hosting
            panel = p
            hostingView = hosting
            win = p
        }

        let fitting = hosting.fittingSize
        let mouse = NSEvent.mouseLocation
        let screen = NSScreen.screens.first(where: { NSMouseInRect(mouse, $0.frame, false) }) ?? NSScreen.main ?? NSScreen.screens.first
        if let vf = screen?.visibleFrame {
            let x = vf.midX - fitting.width / 2.0
            let y = vf.minY + 46.0
            win.setFrame(NSRect(x: x.rounded(), y: y.rounded(), width: fitting.width, height: fitting.height), display: true)
        }

        hideWork?.cancel()
        if !win.isVisible || win.alphaValue < 0.25 {
            win.alphaValue = 0.0
            win.orderFrontRegardless()
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.12
                win.animator().alphaValue = 1.0
            }
        } else {
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.0
                win.animator().alphaValue = 1.0
            }
            win.alphaValue = 1.0
            win.orderFrontRegardless()
        }

        let work = DispatchWorkItem { [weak self] in
            guard let self, self.showGeneration == gen, let p = self.panel else { return }
            NSAnimationContext.runAnimationGroup({ ctx in
                ctx.duration = 0.22
                p.animator().alphaValue = 0.0
            }, completionHandler: { [weak self] in
                Task { @MainActor in
                    guard let self, self.showGeneration == gen else { return }
                    self.panel?.orderOut(nil)
                }
            })
        }
        hideWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.45, execute: work)
    }

    func hideImmediately() {
        showGeneration &+= 1
        hideWork?.cancel()
        panel?.orderOut(nil)
    }
}
