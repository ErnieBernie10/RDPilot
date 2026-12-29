using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Avalonia;
using RDPilot.Client.Models;
using RDPilot.Client.Services;
using RDPilot.Client.ViewModels;
using RDPilot.Client.Views;
using Xunit;

namespace RDPilot.Client.Tests;

/// <summary>
/// Covers how the host's render scaling reaches a session. The remote DPI is locked at connect
/// time, so anything that delays the scale past the first <c>Create</c> call is not a transient
/// glitch - it leaves that session at the wrong DPI for its whole lifetime.
/// </summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "xUnit test names use underscores for readability.")]
public sealed class RdpViewportScalingTests
{
    [Fact]
    public void WindowStateChange_PausesAndResumesWithoutResizing()
    {
        using var context = new SessionTestContext();
        context.ConnectStatus();
        AvaloniaTestEnvironment.RunPendingDispatcherJobs();
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            var (vm, _) = CreateViewModel();
            using (vm)
            {
                vm.SelectedSession = context.ViewModel;
                var view = new RdpViewportView { DataContext = vm };
                var window = new Avalonia.Controls.Window { Width = 640, Height = 480, Content = view };
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    context.Native.OutputStates.Clear();
                    window.WindowState = Avalonia.Controls.WindowState.Minimized;
                    window.WindowState = Avalonia.Controls.WindowState.Normal;
                    Assert.Equal(new[] { false, true }, context.Native.OutputStates);
                }
                finally
                {
                    view.DataContext = null;
                    window.Close();
                }
            }
        });
    }

    [Theory]
    [InlineData(DesktopDisplayMode.Direct, 1, 200, 100)]
    [InlineData(DesktopDisplayMode.Direct, 1.5, 200, 100)]
    [InlineData(DesktopDisplayMode.Scale, 1, 100, 50)]
    [InlineData(DesktopDisplayMode.Fit, 1, 400, 400)]
    public void View_UsesCenteredAspectPreservingLayout(DesktopDisplayMode mode, double dpi, double expectedWidth, double expectedHeight)
    {
        using var context = new SessionTestContext(scaling: dpi,
            connection: new SavedConnection { DisplayMode = mode, DesktopScalePercent = 50 });
        context.ConnectStatus();
        AvaloniaTestEnvironment.RunPendingDispatcherJobs();
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            var (vm, _) = CreateViewModel();
            using (vm)
            {
                context.ViewModel.Screen = new Avalonia.Media.Imaging.WriteableBitmap(
                    new PixelSize((int)(200 * dpi), (int)(100 * dpi)), new Vector(96, 96));
                context.ViewModel.UpdateViewportSize(new Size(400, 400));
                vm.SelectedSession = context.ViewModel;
                var view = new RdpViewportView { DataContext = vm };
                var image = Avalonia.Controls.ControlExtensions.FindControl<Avalonia.Controls.Image>(view, "RdpImage")!;
                view.Measure(new Size(400, 400));
                view.Arrange(new Rect(0, 0, 400, 400));
                context.ViewModel.UpdateResolution(900, 600, dpi);
                context.ViewModel.UpdateViewportSize(new Size(400, 400));
                Assert.Equal(expectedWidth, image.Width);
                Assert.Equal(expectedHeight, image.Height);
                Assert.Equal(Avalonia.Media.Stretch.Uniform, image.Stretch);
                Assert.Equal(Avalonia.Layout.HorizontalAlignment.Center, image.HorizontalAlignment);
                Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, image.VerticalAlignment);
                view.DataContext = null;
            }
        });
    }

    [Fact]
    public void SwitchingToFitTab_UpdatesViewportSizeImmediately()
    {
        using var first = new SessionTestContext(name: "First", connection: new SavedConnection { DisplayMode = DesktopDisplayMode.ServerResize });
        using var fit = new SessionTestContext(name: "Fit", connection: new SavedConnection { DisplayMode = DesktopDisplayMode.Fit });
        first.ConnectStatus();
        fit.ConnectStatus();
        AvaloniaTestEnvironment.RunPendingDispatcherJobs();

        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            var (vm, _) = CreateViewModel();
            using (vm)
            {
                fit.ViewModel.Screen = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
                vm.SelectedSession = first.ViewModel;
                var view = new RdpViewportView { DataContext = vm };
                var window = new Avalonia.Controls.Window { Width = 640, Height = 480, Content = view };
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    var viewportHost = Avalonia.Controls.ControlExtensions.FindControl<Avalonia.Controls.Grid>(view, "ViewportHost")!;
                    Assert.True(viewportHost.Bounds.Width > 0 && viewportHost.Bounds.Height > 0);

                    vm.SelectedSession = fit.ViewModel;

                    Assert.Equal(viewportHost.Bounds.Width, fit.ViewModel.PresentationWidth);
                    Assert.Equal(viewportHost.Bounds.Height, fit.ViewModel.PresentationHeight);
                }
                finally
                {
                    view.DataContext = null;
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public async Task ConnectAfterAnUnmeasurableViewport_StillUsesTheHostRenderScaling()
    {
        // The viewport is collapsed until a session is live, so this is the state every first
        // connect starts from: a real render scaling but nothing to measure.
        var (vm, factory) = CreateViewModel();
        var presenter = CreatePresenter(vm, viewportSize: new Size(0, 0));

        presenter.QueueViewportResolutionUpdate(1.5, isMinimized: false);
        await ConnectAsync(vm);

        Assert.Equal(1.5, factory.RenderScaling);
    }

    [Fact]
    public async Task ConnectWithoutAnyScaleReport_FallsBackToUnscaled()
    {
        var (vm, factory) = CreateViewModel();

        await ConnectAsync(vm);

        Assert.Equal(1.0, factory.RenderScaling);
    }

    [Fact]
    public async Task MinimizedWindow_DoesNotOverwriteTheKnownScale()
    {
        // RenderScaling is unreliable while minimized; the last known good value must survive.
        var (vm, factory) = CreateViewModel();
        var presenter = CreatePresenter(vm, viewportSize: new Size(0, 0));

        presenter.QueueViewportResolutionUpdate(1.5, isMinimized: false);
        presenter.QueueViewportResolutionUpdate(1.0, isMinimized: true);
        await ConnectAsync(vm);

        Assert.Equal(1.5, factory.RenderScaling);
    }

    [Fact]
    public async Task MeasurableViewportBeforeConnect_SetsTheConnectTimeResolution()
    {
        // The measured container stays visible behind the splash, so the first session connects at
        // the real viewport size rather than the 1280x720 default.
        var (vm, factory) = CreateViewModel();
        var scheduled = new List<Action>();
        var presenter = CreatePresenter(vm, new Size(1600, 900), post: scheduled.Add);

        presenter.QueueViewportResolutionUpdate(1.5, isMinimized: false);
        await WaitForScheduledUpdateAsync(scheduled);
        await ConnectAsync(vm);

        Assert.Equal(2400, factory.Width);
        Assert.Equal(1350, factory.Height);
        Assert.Equal(1.5, factory.RenderScaling);
    }

    private static async Task WaitForScheduledUpdateAsync(List<Action> scheduled)
    {
        // The scheduler debounces on a real timer, so poll rather than guess a single delay.
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (scheduled.Count == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.NotEmpty(scheduled);
        foreach (var action in scheduled)
        {
            action();
        }
    }

    private static RdpViewportPresenter CreatePresenter(
        MainWindowViewModel vm,
        Size viewportSize,
        Action<Action>? post = null)
    {
        return new RdpViewportPresenter(
            () => vm,
            () => viewportSize,
            () => { },
            new ViewportResolutionService(),
            new ViewportResolutionUpdateScheduler(
                post,
                quietDelay: TimeSpan.FromMilliseconds(10),
                minimumInterval: TimeSpan.FromMilliseconds(10)),
            new PointerInputSender(() => vm.SelectedSession, () => viewportSize));
    }

    private static (MainWindowViewModel ViewModel, CapturingSessionFactory Factory) CreateViewModel()
    {
        var factory = new CapturingSessionFactory();
        var vm = new MainWindowViewModel(new ConnectionStore(new FakeSecretStore()), factory);
        return (vm, factory);
    }

    private static async Task ConnectAsync(MainWindowViewModel vm)
    {
        var connection = new SavedConnection
        {
            Name = "Scaling Test",
            Host = "scaling-test.example.local",
            Username = "user"
        };

        vm.Connections.Add(connection);
        vm.SelectedConnection = connection;
        await vm.ConnectCommand.ExecuteAsync(null);
    }

    private sealed class CapturingSessionFactory : IRdpSessionFactory
    {
        public double RenderScaling { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }

        public RdpSessionViewModel Create(RdpSessionStartRequest request)
        {
            RenderScaling = request.RenderScaling;
            Width = request.Width;
            Height = request.Height;
            return SessionTestContext.CreateSession(request.Connection, RdpSessionStatus.Connected);
        }
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        public string Description => "Fake";

        public Task<string?> GetSecretAsync(string key) => Task.FromResult<string?>(null);
        public Task SetSecretAsync(string key, string secret) => Task.CompletedTask;
        public Task DeleteSecretAsync(string key) => Task.CompletedTask;
    }
}
