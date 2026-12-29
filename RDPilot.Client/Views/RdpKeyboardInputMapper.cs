using Avalonia.Input;

namespace RDPilot.Client.Views;

internal static class RdpKeyboardInputMapper
{
    private const ushort KeyboardFlagsRelease = 0x8000;
    private const ushort KeyboardFlagsExtended = 0x0100;

    /// <summary>Marks a scancode in this table as an extended (0xE0-prefixed) key.</summary>
    public const ushort ExtendedScancodeBit = 0x100;

    public static bool TryMapKey(PhysicalKey physicalKey, Key key, out ushort scancode)
    {
        if (physicalKey != PhysicalKey.None)
        {
            return TryMapPhysicalKey(physicalKey, out scancode);
        }

        return TryMapKey(key, out scancode);
    }

    public static bool TryMapPhysicalKey(PhysicalKey physicalKey, out ushort scancode)
    {
        scancode = physicalKey switch
        {
            PhysicalKey.Escape => 0x01,
            PhysicalKey.Digit1 => 0x02,
            PhysicalKey.Digit2 => 0x03,
            PhysicalKey.Digit3 => 0x04,
            PhysicalKey.Digit4 => 0x05,
            PhysicalKey.Digit5 => 0x06,
            PhysicalKey.Digit6 => 0x07,
            PhysicalKey.Digit7 => 0x08,
            PhysicalKey.Digit8 => 0x09,
            PhysicalKey.Digit9 => 0x0A,
            PhysicalKey.Digit0 => 0x0B,
            PhysicalKey.Minus => 0x0C,
            PhysicalKey.Equal => 0x0D,
            PhysicalKey.Backspace => 0x0E,
            PhysicalKey.Tab => 0x0F,
            PhysicalKey.Q => 0x10,
            PhysicalKey.W => 0x11,
            PhysicalKey.E => 0x12,
            PhysicalKey.R => 0x13,
            PhysicalKey.T => 0x14,
            PhysicalKey.Y => 0x15,
            PhysicalKey.U => 0x16,
            PhysicalKey.I => 0x17,
            PhysicalKey.O => 0x18,
            PhysicalKey.P => 0x19,
            PhysicalKey.BracketLeft => 0x1A,
            PhysicalKey.BracketRight => 0x1B,
            PhysicalKey.Enter => 0x1C,
            PhysicalKey.ControlLeft => 0x1D,
            PhysicalKey.A => 0x1E,
            PhysicalKey.S => 0x1F,
            PhysicalKey.D => 0x20,
            PhysicalKey.F => 0x21,
            PhysicalKey.G => 0x22,
            PhysicalKey.H => 0x23,
            PhysicalKey.J => 0x24,
            PhysicalKey.K => 0x25,
            PhysicalKey.L => 0x26,
            PhysicalKey.Semicolon => 0x27,
            PhysicalKey.Quote => 0x28,
            PhysicalKey.Backquote => 0x29,
            PhysicalKey.ShiftLeft => 0x2A,
            PhysicalKey.Backslash => 0x2B,
            PhysicalKey.Z => 0x2C,
            PhysicalKey.X => 0x2D,
            PhysicalKey.C => 0x2E,
            PhysicalKey.V => 0x2F,
            PhysicalKey.B => 0x30,
            PhysicalKey.N => 0x31,
            PhysicalKey.M => 0x32,
            PhysicalKey.Comma => 0x33,
            PhysicalKey.Period => 0x34,
            PhysicalKey.Slash => 0x35,
            PhysicalKey.ShiftRight => 0x36,
            PhysicalKey.NumPadMultiply => 0x37,
            PhysicalKey.AltLeft => 0x38,
            PhysicalKey.Space => 0x39,
            PhysicalKey.CapsLock => 0x3A,
            PhysicalKey.F1 => 0x3B,
            PhysicalKey.F2 => 0x3C,
            PhysicalKey.F3 => 0x3D,
            PhysicalKey.F4 => 0x3E,
            PhysicalKey.F5 => 0x3F,
            PhysicalKey.F6 => 0x40,
            PhysicalKey.F7 => 0x41,
            PhysicalKey.F8 => 0x42,
            PhysicalKey.F9 => 0x43,
            PhysicalKey.F10 => 0x44,
            PhysicalKey.NumLock => 0x45,
            PhysicalKey.ScrollLock => 0x46,
            PhysicalKey.NumPad7 => 0x47,
            PhysicalKey.NumPad8 => 0x48,
            PhysicalKey.NumPad9 => 0x49,
            PhysicalKey.NumPadSubtract => 0x4A,
            PhysicalKey.NumPad4 => 0x4B,
            PhysicalKey.NumPad5 => 0x4C,
            PhysicalKey.NumPad6 => 0x4D,
            PhysicalKey.NumPadAdd => 0x4E,
            PhysicalKey.NumPad1 => 0x4F,
            PhysicalKey.NumPad2 => 0x50,
            PhysicalKey.NumPad3 => 0x51,
            PhysicalKey.NumPad0 => 0x52,
            PhysicalKey.NumPadDecimal => 0x53,
            PhysicalKey.IntlBackslash => 0x56,
            PhysicalKey.F11 => 0x57,
            PhysicalKey.F12 => 0x58,
            PhysicalKey.F13 => 0x64,
            PhysicalKey.F14 => 0x65,
            PhysicalKey.F15 => 0x66,
            PhysicalKey.F16 => 0x67,
            PhysicalKey.F17 => 0x68,
            PhysicalKey.F18 => 0x69,
            PhysicalKey.F19 => 0x6A,
            PhysicalKey.F20 => 0x6B,
            PhysicalKey.F21 => 0x6C,
            PhysicalKey.F22 => 0x6D,
            PhysicalKey.F23 => 0x6E,
            PhysicalKey.F24 => 0x6F,
            PhysicalKey.IntlRo => 0x73,
            PhysicalKey.IntlYen => 0x7D,
            PhysicalKey.NumPadComma => 0x7E,
            PhysicalKey.NumPadEnter => 0x11C,
            PhysicalKey.ControlRight => 0x11D,
            PhysicalKey.NumPadDivide => 0x135,
            PhysicalKey.PrintScreen => 0x137,
            PhysicalKey.AltRight => 0x138,
            PhysicalKey.Home => 0x147,
            PhysicalKey.ArrowUp => 0x148,
            PhysicalKey.PageUp => 0x149,
            PhysicalKey.ArrowLeft => 0x14B,
            PhysicalKey.ArrowRight => 0x14D,
            PhysicalKey.End => 0x14F,
            PhysicalKey.ArrowDown => 0x150,
            PhysicalKey.PageDown => 0x151,
            PhysicalKey.Insert => 0x152,
            PhysicalKey.Delete => 0x153,
            PhysicalKey.ContextMenu => 0x15D,
            _ => 0
        };

        return scancode != 0;
    }

    public static bool TryMapKey(Key key, out ushort scancode)
    {
        scancode = key switch
        {
            Key.Escape => 0x01,
            Key.D1 => 0x02,
            Key.D2 => 0x03,
            Key.D3 => 0x04,
            Key.D4 => 0x05,
            Key.D5 => 0x06,
            Key.D6 => 0x07,
            Key.D7 => 0x08,
            Key.D8 => 0x09,
            Key.D9 => 0x0A,
            Key.D0 => 0x0B,
            Key.OemMinus => 0x0C,
            Key.OemPlus => 0x0D,
            Key.Back => 0x0E,
            Key.Tab => 0x0F,
            Key.Q => 0x10,
            Key.W => 0x11,
            Key.E => 0x12,
            Key.R => 0x13,
            Key.T => 0x14,
            Key.Y => 0x15,
            Key.U => 0x16,
            Key.I => 0x17,
            Key.O => 0x18,
            Key.P => 0x19,
            Key.OemOpenBrackets => 0x1A,
            Key.OemCloseBrackets => 0x1B,
            Key.Enter => 0x1C,
            Key.LeftCtrl => 0x1D,
            Key.A => 0x1E,
            Key.S => 0x1F,
            Key.D => 0x20,
            Key.F => 0x21,
            Key.G => 0x22,
            Key.H => 0x23,
            Key.J => 0x24,
            Key.K => 0x25,
            Key.L => 0x26,
            Key.OemSemicolon => 0x27,
            Key.OemQuotes => 0x28,
            Key.OemTilde => 0x29,
            Key.LeftShift => 0x2A,
            Key.OemBackslash => 0x56,
            Key.OemPipe => 0x2B,
            Key.Z => 0x2C,
            Key.X => 0x2D,
            Key.C => 0x2E,
            Key.V => 0x2F,
            Key.B => 0x30,
            Key.N => 0x31,
            Key.M => 0x32,
            Key.OemComma => 0x33,
            Key.OemPeriod => 0x34,
            Key.OemQuestion => 0x35,
            Key.RightShift => 0x36,
            Key.Multiply => 0x37,
            Key.LeftAlt => 0x38,
            Key.Space => 0x39,
            Key.CapsLock => 0x3A,
            Key.F1 => 0x3B,
            Key.F2 => 0x3C,
            Key.F3 => 0x3D,
            Key.F4 => 0x3E,
            Key.F5 => 0x3F,
            Key.F6 => 0x40,
            Key.F7 => 0x41,
            Key.F8 => 0x42,
            Key.F9 => 0x43,
            Key.F10 => 0x44,
            Key.NumLock => 0x45,
            Key.Scroll => 0x46,
            Key.NumPad7 => 0x47,
            Key.NumPad8 => 0x48,
            Key.NumPad9 => 0x49,
            Key.Subtract => 0x4A,
            Key.NumPad4 => 0x4B,
            Key.NumPad5 => 0x4C,
            Key.NumPad6 => 0x4D,
            Key.Add => 0x4E,
            Key.NumPad1 => 0x4F,
            Key.NumPad2 => 0x50,
            Key.NumPad3 => 0x51,
            Key.NumPad0 => 0x52,
            Key.Decimal => 0x53,
            Key.F11 => 0x57,
            Key.F12 => 0x58,
            Key.Home => 0x147,
            Key.Up => 0x148,
            Key.PageUp => 0x149,
            Key.Divide => 0x135,
            Key.Left => 0x14B,
            Key.Right => 0x14D,
            Key.End => 0x14F,
            Key.Down => 0x150,
            Key.PageDown => 0x151,
            Key.Insert => 0x152,
            Key.Delete => 0x153,
            Key.RightCtrl => 0x11D,
            Key.RightAlt => 0x138,
            _ => 0
        };

        return scancode != 0;
    }

    public static ushort BuildKeyFlags(ushort scancode, bool isRelease, out ushort normalizedScancode)
    {
        ushort flags = isRelease ? KeyboardFlagsRelease : (ushort)0;
        normalizedScancode = scancode;
        if ((normalizedScancode & ExtendedScancodeBit) != 0)
        {
            flags |= KeyboardFlagsExtended;
            normalizedScancode &= 0xFF;
        }

        return flags;
    }
}
