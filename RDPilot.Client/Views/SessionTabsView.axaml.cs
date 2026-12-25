using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentIcons.Common;
using RDPilot.Client.ViewModels;

namespace RDPilot.Client.Views;

public partial class SessionTabsView : UserControl
{
    public event EventHandler? FullscreenToggleRequested;

    /// <summary>Raised when the "..." menu or its update panel opens (true) or closes (false).</summary>
    public event EventHandler<bool>? MenuOpenChanged;

    public SessionTabsView()
    {
        InitializeComponent();
    }

    private async void OnTabCloseClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { CommandParameter: RdpSessionViewModel session } || DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var shouldClose = !session.CanDisconnect || await ConfirmCloseSessionAsync(session);
        if (shouldClose && vm.CloseSessionCommand.CanExecute(session))
        {
            await vm.CloseSessionCommand.ExecuteAsync(session);
        }
    }

    internal void SetFullscreen(bool fullscreen)
    {
        ToolTip.SetTip(FullscreenToggleButton, fullscreen ? "Exit fullscreen" : "Enter fullscreen");
        FullscreenIcon.Icon = fullscreen ? Icon.FullScreenMinimize : Icon.FullScreenMaximize;
        // Fullscreen hides both bars anyway, so toggling them there would seem to do nothing.
        NavigationRailItem.IsVisible = !fullscreen;
        StatusBarItem.IsVisible = !fullscreen;
        LayoutSeparator.IsVisible = !fullscreen;
    }

    // The tab row only scrolls sideways, which a plain mouse wheel does not do by itself.
    private void OnTabsWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroller || e.Delta.Y == 0) return;

        scroller.Offset = scroller.Offset.WithX(scroller.Offset.X - e.Delta.Y * SessionTabsPanel.MinTabWidth);
        e.Handled = true;
    }

    private void OnMenuOpened(object? sender, EventArgs e) => MenuOpenChanged?.Invoke(this, true);

    private void OnMenuClosed(object? sender, EventArgs e) => MenuOpenChanged?.Invoke(this, false);

    private void OnUpdateClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        var flyout = new Flyout
        {
            Content = new UpdatePanelView { DataContext = vm.Updates },
            Placement = PlacementMode.BottomEdgeAlignedRight
        };
        flyout.Opened += OnMenuOpened;
        flyout.Closed += OnMenuClosed;
        // The menu is still closing here and would take the new flyout with it.
        Dispatcher.UIThread.Post(() => flyout.ShowAt(MoreButton));
    }

    private void OnFullscreenToggleClicked(object? sender, RoutedEventArgs e)
    {
        FullscreenToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void OnSettingsClicked(object? sender, RoutedEventArgs e) => await SettingsWindow.EditAsync(this);

    private Task<bool> ConfirmCloseSessionAsync(RdpSessionViewModel session)
    {
        return TopLevel.GetTopLevel(this) is Window owner
            ? ConfirmDialog.ShowAsync(owner,
                $"Disconnect from {session.Title}?",
                "Closing this tab ends the remote session. Unsaved work on the remote computer stays open there.",
                "Disconnect and close",
                destructive: false)
            : Task.FromResult(false);
    }
}
