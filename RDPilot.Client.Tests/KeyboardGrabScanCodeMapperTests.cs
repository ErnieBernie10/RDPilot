using System.Diagnostics.CodeAnalysis;
using RDPilot.Client.Services;
using Xunit;

namespace RDPilot.Client.Tests;

[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "xUnit test names use underscores for readability.")]
public sealed class KeyboardGrabScanCodeMapperTests
{
    private const uint VirtualKeyTab = 0x09;
    private const uint VirtualKeyLeftWindows = 0x5B;
    private const uint VirtualKeySnapshot = 0x2C;
    private const uint VirtualKeyPause = 0x13;
    private const uint VirtualKeyRightShift = 0xA1;
    private const uint VirtualKeyLeftControl = 0xA2;

    private const uint FlagExtended = 0x01;
    private const uint FlagUp = 0x80;

    [Fact]
    public void TryMapHookEvent_PlainKeyDown_UsesHardwareScanCode()
    {
        Assert.True(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyTab, 0x0F, 0, out var scancode, out var extended, out var isUp));

        Assert.Equal((ushort)0x0F, scancode);
        Assert.False(extended);
        Assert.False(isUp);
    }

    [Fact]
    public void TryMapHookEvent_WindowsKeyRelease_IsExtendedAndUp()
    {
        Assert.True(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyLeftWindows, 0x5B, FlagExtended | FlagUp, out var scancode, out var extended, out var isUp));

        Assert.Equal((ushort)0x5B, scancode);
        Assert.True(extended);
        Assert.True(isUp);
    }

    [Fact]
    public void TryMapHookEvent_PrintScreen_NormalizesToExtended37()
    {
        Assert.True(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeySnapshot, 0x54, 0, out var scancode, out var extended, out _));

        Assert.Equal((ushort)0x37, scancode);
        Assert.True(extended);
    }

    [Fact]
    public void TryMapHookEvent_Pause_DropsExtendedBecauseExtended1IsUnsupported()
    {
        Assert.True(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyPause, 0x45, FlagExtended, out var scancode, out var extended, out _));

        Assert.Equal((ushort)0x45, scancode);
        Assert.False(extended);
    }

    [Fact]
    public void TryMapHookEvent_RightShift_DropsExtendedFlag()
    {
        Assert.True(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyRightShift, 0x36, FlagExtended, out var scancode, out var extended, out var isUp));

        Assert.Equal((ushort)0x36, scancode);
        Assert.False(extended);
        Assert.False(isUp);

        Assert.True(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyRightShift, 0x36, FlagExtended | FlagUp, out scancode, out extended, out isUp));

        Assert.Equal((ushort)0x36, scancode);
        Assert.False(extended);
        Assert.True(isUp);
    }

    [Fact]
    public void TryMapHookEvent_ZeroScanCode_IsRejected()
    {
        Assert.False(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyTab, 0, 0, out var scancode, out _, out _));

        Assert.Equal((ushort)0, scancode);
    }

    [Fact]
    public void TryMapHookEvent_ScanCodeAboveByteRange_IsMasked()
    {
        Assert.True(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyTab, 0x1F0F, 0, out var scancode, out _, out _));

        Assert.Equal((ushort)0x0F, scancode);
    }

    [Fact]
    public void TryMapHookEvent_SyntheticAltGrLeftControl_IsRejected()
    {
        Assert.True(KeyboardGrabScanCodeMapper.IsSyntheticAltGrLeftControl(0x21D));
        Assert.False(KeyboardGrabScanCodeMapper.IsSyntheticAltGrLeftControl(0x1D));

        Assert.False(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyLeftControl, 0x21D, 0, out var scancode, out var extended, out var isUp));
        Assert.Equal((ushort)0, scancode);
        Assert.False(extended);
        Assert.False(isUp);

        Assert.False(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyLeftControl, 0x21D, FlagUp, out scancode, out extended, out isUp));
        Assert.Equal((ushort)0, scancode);
        Assert.False(extended);
        Assert.True(isUp);

        // Real physical Left Control (0x1D) still maps normally.
        Assert.True(KeyboardGrabScanCodeMapper.TryMapHookEvent(
            VirtualKeyLeftControl, 0x1D, 0, out scancode, out extended, out isUp));
        Assert.Equal((ushort)0x1D, scancode);
        Assert.False(extended);
        Assert.False(isUp);
    }

    [Fact]
    public void WindowsAltGrDetector_MatchesPairedExtendedRightAltAtSameTimestamp()
    {
        var extendedLParam = new System.IntPtr(WindowsAltGrDetector.ExtendedKeyBit | (0x38 << 16));
        var leftAltLParam = new System.IntPtr(0x38 << 16);

        Assert.True(WindowsAltGrDetector.IsPairedRightAltMessage(
            WindowsAltGrDetector.WmKeyDown, WindowsAltGrDetector.VkMenu, extendedLParam, 1000, 1000, isRelease: false));
        Assert.True(WindowsAltGrDetector.IsPairedRightAltMessage(
            WindowsAltGrDetector.WmSysKeyDown, WindowsAltGrDetector.VkMenu, extendedLParam, 1000, 1000, isRelease: false));
        Assert.True(WindowsAltGrDetector.IsPairedRightAltMessage(
            WindowsAltGrDetector.WmKeyUp, WindowsAltGrDetector.VkMenu, extendedLParam, 1000, 1000, isRelease: true));
        Assert.True(WindowsAltGrDetector.IsPairedRightAltMessage(
            WindowsAltGrDetector.WmSysKeyUp, WindowsAltGrDetector.VkMenu, extendedLParam, 1000, 1000, isRelease: true));

        // Mismatched direction, timestamp, non-extended Alt, or different VK must not match.
        Assert.False(WindowsAltGrDetector.IsPairedRightAltMessage(
            WindowsAltGrDetector.WmKeyUp, WindowsAltGrDetector.VkMenu, extendedLParam, 1000, 1000, isRelease: false));
        Assert.False(WindowsAltGrDetector.IsPairedRightAltMessage(
            WindowsAltGrDetector.WmKeyDown, WindowsAltGrDetector.VkMenu, extendedLParam, 1001, 1000, isRelease: false));
        Assert.False(WindowsAltGrDetector.IsPairedRightAltMessage(
            WindowsAltGrDetector.WmKeyDown, WindowsAltGrDetector.VkMenu, leftAltLParam, 1000, 1000, isRelease: false));
        Assert.False(WindowsAltGrDetector.IsPairedRightAltMessage(
            WindowsAltGrDetector.WmKeyDown, new System.IntPtr(0x51), extendedLParam, 1000, 1000, isRelease: false));
    }
}
