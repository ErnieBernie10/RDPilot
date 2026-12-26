using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RDPilot.Client.Services;
using RDPilot.Client.ViewModels;

namespace RDPilot.Client.Views;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The clipboard sync is disposed when its host window closes; detach stops its timer for reusable views.")]
public partial class RdpViewportView : UserControl
{
    private readonly RdpViewportPresenter _presenter;
    private readonly ClipboardSync _clipboard;
    private MainWindowViewModel? _subscribedViewModel;
    private Window? _hostWindow;

    public RdpViewportView()
    {
        InitializeComponent();
        _presenter = new RdpViewportPresenter(
            () => DataContext as MainWindowViewModel,
            () => ViewportHost.Bounds.Size,
            () => RdpImage.InvalidateVisual(),
            new ViewportResolutionService(),
            new ViewportResolutionUpdateScheduler(action => Dispatcher.UIThread.Post(action)),
            new PointerInputSender(() => (DataContext as MainWindowViewModel)?.SelectedSession,
                () => RdpImage.Bounds.Size, action => Dispatcher.UIThread.Post(action)));
        _clipboard = new ClipboardSync(
            () => TopLevel.GetTopLevel(this)?.Clipboard,
            CreateStorageItemsAsync,
            ConvertBitmapToDib,
            OperatingSystem.IsWindows() ? new WindowsVirtualFileClipboard() : null);

        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += (_, _) => AttachToHostWindow();
        DetachedFromVisualTree += (_, _) => DetachFromHostWindow();
        RdpImage.LostFocus += (_, _) => _presenter.ReleasePressedRdpKeys();
    }

    private async void OnAddConnectionClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            await ConnectionDialogs.AddAsync(this, vm);
        }
    }

    internal void SetKeyboardGrabActive(bool active)
    {
        _presenter.SetKeyboardGrabActive(active);
    }

    internal void HandleGrabbedKey(ushort scancode, bool extended, bool isUp)
    {
        _presenter.HandleGrabbedKey(scancode, extended, isUp);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.SessionRedrawRequested -= OnSessionRedrawRequested;
            _subscribedViewModel.SelectedSessionChanged -= OnSelectedSessionChanged;
        }

        _subscribedViewModel = DataContext as MainWindowViewModel;
        _clipboard.UseSource(_subscribedViewModel);
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.SessionRedrawRequested += OnSessionRedrawRequested;
            _subscribedViewModel.SelectedSessionChanged += OnSelectedSessionChanged;
            QueueViewportResolutionUpdate();
        }
    }

    private void AttachToHostWindow()
    {
        if (_hostWindow != null)
        {
            return;
        }

        _hostWindow = TopLevel.GetTopLevel(this) as Window;
        if (_hostWindow == null)
        {
            return;
        }

        _hostWindow.SizeChanged += OnHostWindowSizeChanged;
        _hostWindow.PropertyChanged += OnHostWindowPropertyChanged;
        _hostWindow.Closed += OnHostWindowClosed;
        _hostWindow.Deactivated += OnHostWindowDeactivated;
        _hostWindow.Activated += OnHostWindowActivated;
        _hostWindow.LayoutUpdated += OnHostWindowLayoutUpdated;
        _hostWindow.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, true);
        _hostWindow.AddHandler(InputElement.KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel, true);
        _clipboard.Start();
        QueueViewportResolutionUpdate();
    }

    private void DetachFromHostWindow()
    {
        _clipboard.Stop();
        _presenter.ReleasePressedRdpKeys();
        _presenter.ReleaseGrabbedKeys();
        _presenter.CancelViewportResolutionUpdates();

        if (_hostWindow == null)
        {
            return;
        }

        _hostWindow.SizeChanged -= OnHostWindowSizeChanged;
        _hostWindow.PropertyChanged -= OnHostWindowPropertyChanged;
        _hostWindow.Closed -= OnHostWindowClosed;
        _hostWindow.Deactivated -= OnHostWindowDeactivated;
        _hostWindow.Activated -= OnHostWindowActivated;
        _hostWindow.LayoutUpdated -= OnHostWindowLayoutUpdated;
        _hostWindow.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        _hostWindow.RemoveHandler(InputElement.KeyUpEvent, OnKeyUp);
        _hostWindow = null;
    }

    private void OnHostWindowClosed(object? sender, EventArgs e)
    {
        DetachFromHostWindow();
        _clipboard.Dispose();
    }

    // Coming back to the window is the moment a local copy is about to be pasted remotely; read the
    // clipboard now instead of waiting up to a full poll interval, or the paste races the poll.
    private async void OnHostWindowActivated(object? sender, EventArgs e)
    {
        await _clipboard.PollClipboardAsync();
    }

    private void OnSessionRedrawRequested(object? sender, RdpSessionViewModel e)
    {
        _presenter.HandleSessionRedrawRequested();
    }

    private void OnSelectedSessionChanged(object? sender, EventArgs e)
    {
        _presenter.ReleasePressedRdpKeys();
        _presenter.ReleaseGrabbedKeys();
        if (_hostWindow?.WindowState != WindowState.Minimized)
        {
            _subscribedViewModel?.SelectedSession?.UpdateViewportSize(ViewportHost.Bounds.Size);
        }
    }

    private async Task<IStorageItem[]> CreateStorageItemsAsync(string[] filePaths)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        var storageProvider = topLevel?.StorageProvider;
        if (storageProvider == null || filePaths.Length == 0)
        {
            return [];
        }

        var items = new IStorageItem[filePaths.Length];
        try
        {
            for (var i = 0; i < filePaths.Length; i++)
            {
                items[i] = await storageProvider.TryGetFileFromPathAsync(filePaths[i])
                    ?? throw new InvalidOperationException($"Unable to resolve clipboard file path '{filePaths[i]}'.");
            }
            return items;
        }
        catch
        {
            foreach (var item in items) item?.Dispose();
            throw;
        }
    }

    private static byte[]? ConvertBitmapToDib(Bitmap bitmap)
    {
        try
        {
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            var bytes = stream.ToArray();
            if (bytes.Length <= 14)
            {
                return bytes;
            }

            if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            {
                var dib = new byte[bytes.Length - 14];
                Buffer.BlockCopy(bytes, 14, dib, 0, dib.Length);
                return dib;
            }

            return bytes;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CLIPRDR] failed to encode bitmap clipboard data: {ex.Message}");
            return null;
        }
    }

    private void OnHostWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        QueueViewportResolutionUpdate();
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty) QueueViewportResolutionUpdate();
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        _presenter.ReleasePressedRdpKeys();
        _presenter.ReleaseGrabbedKeys();
    }

    private void OnHostWindowLayoutUpdated(object? sender, EventArgs e)
    {
        _presenter.HandleScaleChanged(_hostWindow?.RenderScaling ?? 1.0, _hostWindow?.WindowState == WindowState.Minimized);
    }

    private void OnRdpViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        QueueViewportResolutionUpdate();
    }

    private void QueueViewportResolutionUpdate()
    {
        _presenter.QueueViewportResolutionUpdate(_hostWindow?.RenderScaling ?? 1.0, _hostWindow?.WindowState == WindowState.Minimized);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(RdpImage);
        _presenter.HandlePointerMoved(pos.X, pos.Y);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        RdpImage.Focus();
        var pos = e.GetPosition(RdpImage);
        _presenter.HandlePointerPressed(pos.X, pos.Y, e.GetCurrentPoint(RdpImage).Properties);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var pos = e.GetPosition(RdpImage);
        _presenter.HandlePointerReleased(pos.X, pos.Y, e.GetCurrentPoint(RdpImage).Properties.PointerUpdateKind);
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var pos = e.GetPosition(RdpImage);
        _presenter.HandlePointerWheelChanged(pos.X, pos.Y, e.Delta);
        e.Handled = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsLocallyHandledFullscreenKey(e))
        {
            return;
        }

        e.Handled = _presenter.HandleKeyDown(e.Source, RdpImage, e.Key);
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (IsLocallyHandledFullscreenKey(e))
        {
            return;
        }

        e.Handled = _presenter.HandleKeyUp(e.Source, RdpImage, e.Key);
    }

    private static bool IsLocallyHandledFullscreenKey(KeyEventArgs e)
    {
        return e.Handled && (e.Key == Key.F11 || e.Key == Key.Escape);
    }

}
