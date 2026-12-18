using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Input;
using RDPilot.Client.Views;
using Xunit;

namespace RDPilot.Client.Tests;

[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "xUnit test names use underscores for readability.")]
public sealed class PointerInputSenderTests
{
    private const ushort Move = 0x0800;

    [Theory]
    [InlineData(RDPilot.Client.Models.DesktopDisplayMode.ServerResize, 100, true, 600)]
    [InlineData(RDPilot.Client.Models.DesktopDisplayMode.Direct, 100, false, 600)]
    [InlineData(RDPilot.Client.Models.DesktopDisplayMode.Scale, 50, false, 300)]
    [InlineData(RDPilot.Client.Models.DesktopDisplayMode.Scale, 200, false, 1200)]
    [InlineData(RDPilot.Client.Models.DesktopDisplayMode.Fit, 100, false, 300)]
    public void DisplayModes_ControlResizeAndPresentation(RDPilot.Client.Models.DesktopDisplayMode mode, int percent, bool resize, double expectedWidth)
    {
        using var context = new SessionTestContext(scaling: 1.5,
            connection: new RDPilot.Client.Models.SavedConnection { DisplayMode = mode, DesktopScalePercent = percent });
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            context.ViewModel.Screen = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(900, 600), new Vector(96, 96));
            context.ViewModel.UpdateViewportSize(new Size(300, 300));
            context.ViewModel.UpdateResolution(1200, 900, 1.5);
        });
        Assert.Equal(resize ? 1 : 0, context.Native.ResolutionUpdates.Count);
        Assert.Equal(expectedWidth, context.ViewModel.PresentationWidth);
        if (mode == RDPilot.Client.Models.DesktopDisplayMode.Scale)
        {
            var sender = new PointerInputSender(() => context.ViewModel, () => new Size(expectedWidth, expectedWidth * 2 / 3));
            sender.Release(100 * percent / 100.0, 50 * percent / 100.0, PointerUpdateKind.LeftButtonReleased);
            Assert.Equal(((ushort)0x1000, (ushort)150, (ushort)75), Assert.Single(context.Native.MouseEvents));
        }
    }

    [Theory]
    [InlineData(400, 400, 200, 200, 100, 50)]
    [InlineData(800, 200, 400, 100, 100, 50)]
    [InlineData(100, 50, 50, 25, 100, 50)]
    [InlineData(400, 400, 200, 0, 100, 0)]
    [InlineData(400, 400, 400, 400, 199, 99)]
    public void ScalingEnabled_MapsUniformStretchAndLetterboxMargins(double width, double height, double x, double y, ushort expectedX, ushort expectedY)
    {
        using var context = new SessionTestContext(connection: new RDPilot.Client.Models.SavedConnection { DisplayMode = RDPilot.Client.Models.DesktopDisplayMode.Fit });
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            context.ViewModel.Screen = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
        });
        AvaloniaTestEnvironment.RunPendingDispatcherJobs();
        var sender = new PointerInputSender(() => context.ViewModel, () => new Size(width, height));
        sender.Release(x, y, PointerUpdateKind.LeftButtonReleased);
        Assert.Equal(((ushort)0x1000, expectedX, expectedY), Assert.Single(context.Native.MouseEvents));
    }

    [Fact]
    public void ScalingDown_UsesPhysicalPixelsAt150PercentDpi()
    {
        using var context = new SessionTestContext(scaling: 1.5,
            connection: new RDPilot.Client.Models.SavedConnection { DisplayMode = RDPilot.Client.Models.DesktopDisplayMode.Fit });
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            context.ViewModel.Screen = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(1200, 600), new Vector(96, 96));
            context.ViewModel.UpdateViewportSize(new Size(400, 400));
        });
        var sender = new PointerInputSender(() => context.ViewModel, () => new Size(400, 400));
        sender.Release(200, 200, PointerUpdateKind.LeftButtonReleased);
        Assert.Equal(400, context.ViewModel.PresentationWidth);
        Assert.Equal(400, context.ViewModel.PresentationHeight);
        Assert.Equal(((ushort)0x1000, (ushort)600, (ushort)300), Assert.Single(context.Native.MouseEvents));
    }

    [Fact]
    public void ScalingDisabled_KeepsPixelMappingAndScrollableMinimumSize()
    {
        using var context = new SessionTestContext(scaling: 1.5);
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            context.ViewModel.Screen = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(900, 600), new Vector(96, 96));
            context.ViewModel.UpdateViewportSize(new Size(300, 200));
        });
        AvaloniaTestEnvironment.RunPendingDispatcherJobs();
        Assert.False(context.ViewModel.FitDesktop);
        Assert.Equal(600, context.ViewModel.PresentationWidth);
        Assert.Equal(400, context.ViewModel.PresentationHeight);
        var sender = new PointerInputSender(() => context.ViewModel, () => new Size(300, 200));
        sender.Release(100, 50, PointerUpdateKind.LeftButtonReleased);
        Assert.Equal(((ushort)0x1000, (ushort)150, (ushort)75), Assert.Single(context.Native.MouseEvents));
    }

    [Fact]
    public async Task Move_CoalescesPendingMovesToLatestPosition()
    {
        using var context = new SessionTestContext();
        var sender = new PointerInputSender(() => context.ViewModel, () => new Size(200, 200), minimumInterval: TimeSpan.FromMilliseconds(40));

        sender.Move(10, 20);
        await Task.Delay(5, TestContext.Current.CancellationToken);
        sender.Move(30, 40);
        sender.Move(50, 60);

        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal([(Move, (ushort)10, (ushort)20), (Move, (ushort)50, (ushort)60)], context.Native.MouseEvents);
    }

    [Fact]
    public async Task Move_RespectsMinimumIntervalBetweenMoveSends()
    {
        var sentAt = new List<long>();
        var sender = new PointerInputSender(() => null, () => new Size(200, 200), action =>
        {
            sentAt.Add(Stopwatch.GetTimestamp());
            action();
        }, TimeSpan.FromMilliseconds(40));

        sender.Move(10, 20);
        await Task.Delay(5, TestContext.Current.CancellationToken);
        sender.Move(30, 40);

        await Task.Delay(150, TestContext.Current.CancellationToken);

        Assert.True(sentAt.Count >= 2);
        Assert.True(Stopwatch.GetElapsedTime(sentAt[0], sentAt[1]) >= TimeSpan.FromMilliseconds(30));
    }

    [Fact]
    public void Press_SendsPendingMoveSynchronouslyBeforeTheButton()
    {
        using var context = new SessionTestContext();
        var posted = new Queue<Action>();
        var sender = new PointerInputSender(() => context.ViewModel, () => new Size(200, 200), posted.Enqueue, TimeSpan.FromSeconds(10));

        sender.Move(10, 20);
        sender.Move(30, 40);
        sender.Press(30, 40, new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed));
        while (posted.TryDequeue(out var action)) action();

        Assert.Equal([(Move, (ushort)30, (ushort)40), ((ushort)0xA000, (ushort)30, (ushort)40)], context.Native.MouseEvents);
    }

    [Fact]
    public void Wheel_SendsVerticalThenHorizontalWithSignedDeltas()
    {
        using var context = new SessionTestContext();
        var sender = new PointerInputSender(() => context.ViewModel, () => new Size(200, 200));

        sender.Wheel(1, 2, new Vector(0.5, -1));

        Assert.Equal([((ushort)0x0378, (ushort)1, (ushort)2), ((ushort)0x043C, (ushort)1, (ushort)2)], context.Native.MouseEvents);
    }

    [Fact]
    public void Cancel_DropsThePendingMove()
    {
        using var context = new SessionTestContext();
        var posted = new Queue<Action>();
        var sender = new PointerInputSender(() => context.ViewModel, () => new Size(200, 200), posted.Enqueue);

        sender.Move(10, 20);
        sender.Cancel();
        sender.Release(10, 20, PointerUpdateKind.LeftButtonReleased);
        while (posted.TryDequeue(out var action)) action();

        Assert.Equal([((ushort)0x1000, (ushort)10, (ushort)20)], context.Native.MouseEvents);
    }

    [Fact]
    public void Send_ScalesDipsToDesktopPixelsWithTheTargetRenderScaling()
    {
        using var context = new SessionTestContext(scaling: 1.5);
        var sender = new PointerInputSender(() => context.ViewModel, () => new Size(300, 400));

        sender.Press(10.4, 20.8, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed));

        Assert.Equal(((ushort)0x9000, (ushort)15, (ushort)31), Assert.Single(context.Native.MouseEvents));
    }
}
