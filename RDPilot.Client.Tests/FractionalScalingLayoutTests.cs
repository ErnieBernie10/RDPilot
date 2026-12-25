using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using RDPilot.Client.Models;
using RDPilot.Client.Services;
using RDPilot.Client.ViewModels;
using RDPilot.Client.Views;
using Xunit;

namespace RDPilot.Client.Tests;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "xUnit test names use underscores for readability.")]
public sealed class FractionalScalingLayoutTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public void Dropdowns_StayInsideTheViewAtFractionalScaling(double scaling)
    {
        AvaloniaTestEnvironment.EnsureInitialized();
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            using var updates = new AppUpdateViewModel(AppUpdateEnvironment.Disabled, () => 0);
            var window = new SettingsWindow { DataContext = new SettingsViewModel(new AppSettings(), updates) };
            try
            {
                window.Show();
                window.SetRenderScaling(scaling);
                window.UpdateLayout();

                var view = window.GetVisualDescendants().OfType<QualitySettingsView>().Single();
                var dropdowns = view.GetVisualDescendants().OfType<ComboBox>().ToList();
                Assert.Equal(9, dropdowns.Count);
                Assert.All(dropdowns, dropdown =>
                {
                    // Anything past the edge is clipped, which hides the right border.
                    var right = dropdown.TranslatePoint(new Point(dropdown.Bounds.Width, 0), view)!.Value.X;
                    Assert.True(right <= view.Bounds.Width + 0.001, $"{right} > {view.Bounds.Width}");
                });
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public void PortField_StaysInsideTheConnectionEditorAtFractionalScaling(double scaling)
    {
        AvaloniaTestEnvironment.EnsureInitialized();
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            var window = new ConnectionEditorWindow { DataContext = new ConnectionEditorViewModel() };
            try
            {
                window.Show();
                window.SetRenderScaling(scaling);
                window.UpdateLayout();

                var port = window.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => Avalonia.Automation.AutomationProperties.GetName(box) == "Port");
                var row = port.FindAncestorOfType<Grid>()!;
                var right = port.TranslatePoint(new Point(port.Bounds.Width, 0), row)!.Value.X;
                Assert.True(right <= row.Bounds.Width + 0.001, $"{right} > {row.Bounds.Width}");
            }
            finally
            {
                window.Close();
            }
        });
    }
}
