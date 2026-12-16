import Carbon.HIToolbox

private func skillsHotKeyPressed(_ call: EventHandlerCallRef?, _ event: EventRef?, _ userData: UnsafeMutableRawPointer?) -> OSStatus {
    onMainAsync { SkillsController.shared?.hotkey() }
    return noErr
}

/// Control+Shift+R system-wide through Carbon's RegisterEventHotKey, which needs no Accessibility permission. Control,
/// not Command: Cmd+Shift+R is the browsers' hard reload.
enum SkillsHotKey {
    /// False when the combination could not be registered (another app holds it).
    static func register() -> Bool {
        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        if InstallEventHandler(GetEventDispatcherTarget(), skillsHotKeyPressed, 1, &spec, nil, nil) != noErr { return false }
        var ref: EventHotKeyRef?
        return RegisterEventHotKey(UInt32(kVK_ANSI_R), UInt32(controlKey | shiftKey), EventHotKeyID(signature: 0x5253_4254, id: 1),
                                   GetEventDispatcherTarget(), 0, &ref) == noErr
    }
}
