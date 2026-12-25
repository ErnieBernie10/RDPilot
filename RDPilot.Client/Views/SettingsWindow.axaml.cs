using System.Threading.Tasks;
using Avalonia.Controls;
using RDPilot.Client.Models;
using RDPilot.Client.ViewModels;

namespace RDPilot.Client.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
    }

    /// <summary>Shows the dialog for the window hosting <paramref name="source"/> and saves the result.</summary>
    internal static async Task EditAsync(Control source)
    {
        if (source.DataContext is not MainWindowViewModel vm || GetTopLevel(source) is not Window owner)
        {
            return;
        }

        var window = new SettingsWindow
        {
            DataContext = new SettingsViewModel(vm.CreateSettingsSnapshot(), vm.Updates),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        var result = await window.ShowDialog<AppSettings?>(owner);
        if (result != null)
        {
            await vm.SaveSettingsAsync(result);
        }
    }

    private void OnSaveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            Close(vm.BuildSettings());
            return;
        }

        Close(null);
    }

    private void OnCancelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Close(null);
    }
}
