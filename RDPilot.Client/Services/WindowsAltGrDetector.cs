using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RDPilot.Client.Services;

/// <summary>
/// Detects the synthetic Left Control message that Windows inserts immediately before Right Alt
/// (AltGr) on international keyboard layouts. Forwarding that fake Left Control alongside Right Alt
/// makes non-Windows servers (such as KRDP/Wayland) see Ctrl+AltGr instead of AltGr.
/// </summary>
internal static class WindowsAltGrDetector
{
    internal const uint WmKeyDown = 0x0100;
    internal const uint WmKeyUp = 0x0101;
    internal const uint WmSysKeyDown = 0x0104;
    internal const uint WmSysKeyUp = 0x0105;

    private const uint PmNoRemove = 0x0000;
    private const uint PmNoYield = 0x0002;
    internal const nint VkMenu = 0x12;
    internal const long ExtendedKeyBit = 0x01000000;

    [SupportedOSPlatform("windows")]
    public static bool IsSyntheticLeftControl(bool isRelease)
    {
        var currentTime = unchecked((uint)GetMessageTime());
        if (!PeekMessage(out var nextMsg, IntPtr.Zero, WmKeyDown, WmSysKeyUp, PmNoRemove | PmNoYield))
        {
            return false;
        }

        return IsPairedRightAltMessage(
            nextMsg.Message,
            nextMsg.WParam,
            nextMsg.LParam,
            nextMsg.Time,
            currentTime,
            isRelease);
    }

    internal static bool IsPairedRightAltMessage(
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        uint messageTime,
        uint currentMessageTime,
        bool isRelease)
    {
        var expectedMessage = isRelease
            ? message is WmKeyUp or WmSysKeyUp
            : message is WmKeyDown or WmSysKeyDown;

        return expectedMessage
            && wParam == VkMenu
            && (lParam.ToInt64() & ExtendedKeyBit) != 0
            && messageTime == currentMessageTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(
        out Msg lpMsg,
        IntPtr hWnd,
        uint wMsgFilterMin,
        uint wMsgFilterMax,
        uint wRemoveMsg);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll")]
    private static extern int GetMessageTime();
}
