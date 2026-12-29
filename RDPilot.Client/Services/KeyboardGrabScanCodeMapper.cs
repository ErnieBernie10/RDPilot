namespace RDPilot.Client.Services;

/// <summary>
/// Decodes a Windows low-level keyboard hook event into the raw RDP scancode form.
/// Pure logic so it can be tested without a hook or an Avalonia session.
/// </summary>
internal static class KeyboardGrabScanCodeMapper
{
    private const uint LowLevelKeyExtended = 0x01;
    private const uint LowLevelKeyUp = 0x80;

    private const uint VirtualKeyPause = 0x13;
    private const uint VirtualKeySnapshot = 0x2C;
    private const uint VirtualKeyNumLock = 0x90;
    private const uint VirtualKeyRightShift = 0xA1;

    private const uint SyntheticAltGrLeftControlScanCode = 0x21D;

    private const ushort ScanCodeRightShift = 0x36;
    private const ushort ScanCodeSnapshot = 0x37;
    private const ushort ScanCodePause = 0x45;
    private const ushort ScanCodeNumLock = 0x45;

    /// <summary>
    /// Returns true for the synthetic Left Control event (scancode 0x21D) that Windows injects
    /// before Right Alt (AltGr) on international keyboard layouts.
    /// </summary>
    public static bool IsSyntheticAltGrLeftControl(uint scanCode) =>
        scanCode == SyntheticAltGrLeftControlScanCode;

    public static bool TryMapHookEvent(
        uint vkCode,
        uint scanCode,
        uint flags,
        out ushort scancode,
        out bool extended,
        out bool isUp)
    {
        isUp = (flags & LowLevelKeyUp) != 0;
        if (IsSyntheticAltGrLeftControl(scanCode))
        {
            scancode = 0;
            extended = false;
            return false;
        }

        extended = (flags & LowLevelKeyExtended) != 0;
        scancode = (ushort)(scanCode & 0xFF);

        switch (vkCode)
        {
            case VirtualKeySnapshot:
                // PrintScreen reports an unreliable scancode; the wire form is extended 0x37.
                scancode = ScanCodeSnapshot;
                extended = true;
                break;
            case VirtualKeyPause:
                // Pause/Break needs the EXTENDED1 (0xE1) prefix, which the native input queue
                // cannot express. Send the bare scancode; Break is not distinguishable.
                scancode = ScanCodePause;
                extended = false;
                break;
            case VirtualKeyNumLock:
                scancode = ScanCodeNumLock;
                extended = false;
                break;
            case VirtualKeyRightShift:
                // Windows WH_KEYBOARD_LL sets LLKHF_EXTENDED on Right Shift (0x36), but
                // RDP_SCANCODE_RSHIFT is non-extended 0x36 (matches wfreerdp's wf_ll_kbd_proc).
                // Servers such as KRDP drop extended 0x36 because it has no evdev mapping.
                scancode = ScanCodeRightShift;
                extended = false;
                break;
        }

        if (scancode == ScanCodeRightShift)
        {
            extended = false;
        }

        return scancode != 0;
    }
}
