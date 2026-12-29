using System.Diagnostics.CodeAnalysis;
using Avalonia.Input;
using RDPilot.Client.Views;
using Xunit;

namespace RDPilot.Client.Tests;

[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "xUnit test names use underscores for readability.")]
public sealed class RdpKeyboardInputMapperTests
{
    [Fact]
    public void TryMapKey_MapsCommonAndExtendedKeys()
    {
        Assert.True(RdpKeyboardInputMapper.TryMapKey(Key.A, out var a));
        Assert.Equal((ushort)0x1E, a);

        Assert.True(RdpKeyboardInputMapper.TryMapKey(Key.RightAlt, out var rightAlt));
        Assert.Equal((ushort)0x138, rightAlt);

        Assert.False(RdpKeyboardInputMapper.TryMapKey(Key.None, out var none));
        Assert.Equal((ushort)0, none);
    }

    [Fact]
    public void TryMapKey_PrefersPhysicalKeyOverLayoutTranslatedKey()
    {
        // German QWERTZ: physical Y key (0x15) produces logical Key.Z.
        Assert.True(RdpKeyboardInputMapper.TryMapKey(PhysicalKey.Y, Key.Z, out var zOnQwertz));
        Assert.Equal((ushort)0x15, zOnQwertz);

        // German QWERTZ: physical Z key (0x2C) produces logical Key.Y.
        Assert.True(RdpKeyboardInputMapper.TryMapKey(PhysicalKey.Z, Key.Y, out var yOnQwertz));
        Assert.Equal((ushort)0x2C, yOnQwertz);

        // German QWERTZ: physical '-' key (0x0C) is ß (VK_OEM_4 / Key.OemOpenBrackets).
        Assert.True(RdpKeyboardInputMapper.TryMapKey(PhysicalKey.Minus, Key.OemOpenBrackets, out var sharpS));
        Assert.Equal((ushort)0x0C, sharpS);

        // ISO 102nd key (< / > / |) maps to scancode 0x56.
        Assert.True(RdpKeyboardInputMapper.TryMapKey(PhysicalKey.IntlBackslash, Key.OemBackslash, out var isoKey));
        Assert.Equal((ushort)0x56, isoKey);

        // Right Shift is non-extended 0x36.
        Assert.True(RdpKeyboardInputMapper.TryMapKey(PhysicalKey.ShiftRight, Key.RightShift, out var rshift));
        Assert.Equal((ushort)0x36, rshift);

        // Extended keys keep the extended bit.
        Assert.True(RdpKeyboardInputMapper.TryMapKey(PhysicalKey.NumPadEnter, Key.Enter, out var numEnter));
        Assert.Equal((ushort)0x11C, numEnter);
    }

    [Fact]
    public void TryMapKey_FallsBackToLogicalKeyWhenPhysicalKeyIsNone()
    {
        Assert.True(RdpKeyboardInputMapper.TryMapKey(PhysicalKey.None, Key.A, out var a));
        Assert.Equal((ushort)0x1E, a);

        Assert.True(RdpKeyboardInputMapper.TryMapKey(PhysicalKey.None, Key.OemBackslash, out var isoKey));
        Assert.Equal((ushort)0x56, isoKey);

        Assert.False(RdpKeyboardInputMapper.TryMapKey(PhysicalKey.MetaLeft, Key.LWin, out var meta));
        Assert.Equal((ushort)0, meta);
    }

    [Fact]
    public void BuildKeyFlags_SeparatesExtendedBitAndReleaseBit()
    {
        var flags = RdpKeyboardInputMapper.BuildKeyFlags(0x138, isRelease: false, out var normalized);
        Assert.Equal((ushort)0x0100, flags);
        Assert.Equal((ushort)0x38, normalized);

        flags = RdpKeyboardInputMapper.BuildKeyFlags(0x14D, isRelease: true, out normalized);
        Assert.Equal((ushort)0x8100, flags);
        Assert.Equal((ushort)0x4D, normalized);
    }
}
