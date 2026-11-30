import Carbon
import Foundation

/// Zero-TCC Carbon global hotkey manager (works without Accessibility permission).
/// Registers ⌃⌥⌘D to toggle the DeskLux popover (zero conflict with Hammerspoon & KeySight).
@MainActor
final class HotKeyManager {
    private static nonisolated(unsafe) weak var sharedInstance: HotKeyManager?
    private static let hkTogglePopover: UInt32 = 1

    private var handlerRef: EventHandlerRef?
    private var hotKeyRefs: [EventHotKeyRef] = []

    var onTogglePopover: (() -> Void)?

    func start() {
        stop()
        Self.sharedInstance = self

        var eventType = EventTypeSpec(
            eventClass: OSType(kEventClassKeyboard),
            eventKind: UInt32(kEventHotKeyPressed)
        )

        InstallEventHandler(
            GetApplicationEventTarget(),
            { _, event, _ -> OSStatus in
                var hkID = EventHotKeyID()
                let status = GetEventParameter(
                    event,
                    EventParamName(kEventParamDirectObject),
                    EventParamType(typeEventHotKeyID),
                    nil,
                    MemoryLayout<EventHotKeyID>.size,
                    nil,
                    &hkID
                )
                if status == noErr {
                    let capturedID = hkID.id
                    DispatchQueue.main.async {
                        MainActor.assumeIsolated {
                            if capturedID == HotKeyManager.hkTogglePopover {
                                HotKeyManager.sharedInstance?.onTogglePopover?()
                            }
                        }
                    }
                }
                return noErr
            },
            1,
            &eventType,
            nil,
            &handlerRef
        )

        // ⌃⌥⌘D (kVK_ANSI_D = 2) — verified unclaimed across Hammerspoon, KeySight, Raycast, Beam, Spaceman
        let hyper3 = UInt32(controlKey | optionKey | cmdKey)
        let hkID = EventHotKeyID(signature: OSType(0x444C5558), id: Self.hkTogglePopover) // 'DLUX'
        var ref: EventHotKeyRef?
        let status = RegisterEventHotKey(2, hyper3, hkID, GetApplicationEventTarget(), 0, &ref)
        if status == noErr, let r = ref {
            hotKeyRefs.append(r)
        }
    }

    func stop() {
        for ref in hotKeyRefs {
            UnregisterEventHotKey(ref)
        }
        hotKeyRefs.removeAll()
        if let h = handlerRef {
            RemoveEventHandler(h)
            handlerRef = nil
        }
    }
}
