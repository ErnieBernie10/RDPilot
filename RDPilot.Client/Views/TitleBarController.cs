using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace RDPilot.Client.Views;

/// <summary>
/// Puts the session tabs in the window title bar where the platform allows it. Whether it did is
/// read back from <see cref="Window.IsExtendedIntoWindowDecorations"/>: X11 and Wayland compositors
/// that draw the title bar themselves ignore the hint, and the tabs then stay in their own row.
/// </summary>
internal sealed class TitleBarController : IDisposable
{
    // Tab row (40) plus the content inset above it (2).
    private const double TitleBarHeight = 42;

    private const double DragThreshold = 4;

    // Windows treats a TitleBar element as a real caption (drag, double-click, system menu). On
    // Wayland Avalonia turns every press on one into a move, so a double-click never arrives.
    private static readonly bool HasNativeCaption = OperatingSystem.IsWindows();

    private readonly Window _window;
    private readonly Grid _rootLayout;
    private readonly Border _toolbar;
    private readonly SessionTabsView _tabs;
    private readonly ControlTheme _noDecorations;
    private bool _inTitleBar;
    private PointerPressedEventArgs? _pendingDrag;

    internal TitleBarController(Window window, Grid rootLayout, Border toolbar, SessionTabsView tabs, ControlTheme noDecorations)
    {
        _window = window;
        _rootLayout = rootLayout;
        _toolbar = toolbar;
        _tabs = tabs;
        _noDecorations = noDecorations;

        _window.PropertyChanged += OnWindowPropertyChanged;
        if (!HasNativeCaption)
        {
            _toolbar.PointerPressed += OnToolbarPointerPressed;
            _toolbar.PointerMoved += OnToolbarPointerMoved;
            _toolbar.PointerReleased += OnToolbarPointerReleased;
        }

        // macOS puts its window buttons on the left, over the rail; keep its native title bar.
        if (!OperatingSystem.IsMacOS())
        {
            WindowDrawnDecorations.SetTitleBarDecorations(_window,
                TitleBarDecorations.MinimizeButton | TitleBarDecorations.MaximizeButton | TitleBarDecorations.CloseButton);
            _window.ExtendClientAreaTitleBarHeightHint = TitleBarHeight;
            _window.ExtendClientAreaToDecorationsHint = true;
        }

        Update();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.IsExtendedIntoWindowDecorationsProperty
            || e.Property == Window.WindowDecorationMarginProperty
            || e.Property == Window.WindowStateProperty)
        {
            Update();
        }
    }

    private void Update()
    {
        var extended = _window.IsExtendedIntoWindowDecorations;
        var fullscreen = _window.WindowState == WindowState.FullScreen;
        var inTitleBar = extended && !fullscreen;
        _inTitleBar = inTitleBar;

        // Avalonia reveals its own title bar at the top edge in fullscreen, on top of our toolbar.
        _window.WindowDecorationsTheme = extended && fullscreen ? _noDecorations : null;

        // Only the top side includes the title bar; the frame and shadow drawn on Wayland are uniform.
        var margin = _window.WindowDecorationMargin;
        var hasDrawnFrame = inTitleBar && margin.Left > 0;
        _rootLayout.Margin = hasDrawnFrame
            ? new Thickness(margin.Left, margin.Left, margin.Right, margin.Bottom)
            : default;
        if (hasDrawnFrame) _window.Background = Brushes.Transparent;
        else _window.ClearValue(Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty);

        WindowDecorationProperties.SetElementRole(_toolbar,
            inTitleBar && HasNativeCaption ? WindowDecorationsElementRole.TitleBar : WindowDecorationsElementRole.None);
        _tabs.Classes.Set("InTitleBar", inTitleBar);
    }

    private void OnToolbarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pendingDrag = null;
        if (!_inTitleBar || !e.GetCurrentPoint(_toolbar).Properties.IsLeftButtonPressed || IsOnControl(e.Source as Visual))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            if (_window.CanMaximize)
            {
                _window.WindowState = _window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }
        }
        else
        {
            _pendingDrag = e;
        }

        e.Handled = true;
    }

    private void OnToolbarPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pendingDrag is not { } press) return;

        var distance = e.GetPosition(_toolbar) - press.GetPosition(_toolbar);
        if (Math.Abs(distance.X) < DragThreshold && Math.Abs(distance.Y) < DragThreshold) return;

        _pendingDrag = null;
        _window.BeginMoveDrag(press);
    }

    private void OnToolbarPointerReleased(object? sender, PointerReleasedEventArgs e) => _pendingDrag = null;

    /// <summary>Tabs and buttons are marked with the User role; everything else is title bar.</summary>
    private bool IsOnControl(Visual? visual)
    {
        for (; visual != null && visual != _toolbar; visual = visual.GetVisualParent())
        {
            if (WindowDecorationProperties.GetElementRole(visual) == WindowDecorationsElementRole.User) return true;
        }

        return false;
    }

    public void Dispose()
    {
        _window.PropertyChanged -= OnWindowPropertyChanged;
        _toolbar.PointerPressed -= OnToolbarPointerPressed;
        _toolbar.PointerMoved -= OnToolbarPointerMoved;
        _toolbar.PointerReleased -= OnToolbarPointerReleased;
    }
}
