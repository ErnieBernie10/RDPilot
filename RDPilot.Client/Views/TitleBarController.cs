using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;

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

    private readonly Window _window;
    private readonly Grid _rootLayout;
    private readonly Border _toolbar;
    private readonly SessionTabsView _tabs;
    private readonly ControlTheme _noDecorations;

    internal TitleBarController(Window window, Grid rootLayout, Border toolbar, SessionTabsView tabs, ControlTheme noDecorations)
    {
        _window = window;
        _rootLayout = rootLayout;
        _toolbar = toolbar;
        _tabs = tabs;
        _noDecorations = noDecorations;

        _window.PropertyChanged += OnWindowPropertyChanged;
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
            inTitleBar ? WindowDecorationsElementRole.TitleBar : WindowDecorationsElementRole.None);
        _tabs.Classes.Set("InTitleBar", inTitleBar);
    }

    public void Dispose() => _window.PropertyChanged -= OnWindowPropertyChanged;
}
