using Avalonia.Controls;
using Avalonia.Interactivity;

namespace RDPilot.Client.Views;

public partial class NavigationRailView : UserControl
{
    public NavigationRailView()
    {
        InitializeComponent();
    }

    private async void OnSettingsClicked(object? sender, RoutedEventArgs e) => await SettingsWindow.EditAsync(this);
}
