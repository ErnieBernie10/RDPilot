using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using RDPilot.Client.Views;
using Xunit;

namespace RDPilot.Client.Tests;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "xUnit test names use underscores for readability.")]
public sealed class SessionTabsPanelTests
{
    [Theory]
    [InlineData(500, new double[] { 200, 200 }, double.PositiveInfinity)]
    [InlineData(400, new double[] { 200, 200 }, double.PositiveInfinity)]
    [InlineData(350, new double[] { 200, 200 }, 175)]
    [InlineData(500, new double[] { 140, 240, 240 }, 180)]
    [InlineData(500, new double[] { 200, 200, 200 }, 166)]
    [InlineData(250, new double[] { 200, 200, 200 }, SessionTabsPanel.MinTabWidth)]
    [InlineData(0, new double[] { 200 }, SessionTabsPanel.MinTabWidth)]
    [InlineData(100, new double[0], double.PositiveInfinity)]
    public void FitCap_ShrinksWidestTabsFirstDownToTheMinimum(double available, double[] widths, double expected)
    {
        Assert.Equal(expected, SessionTabsPanel.FitCap(widths, available));
    }

    [Theory]
    [InlineData(3, 600)]
    [InlineData(5, 1000)]
    [InlineData(8, 1000)]
    [InlineData(20, 2000)]
    public void Tabs_StayOnOneRowAndOverflowOnlyAtTheMinimumWidth(int count, double expectedWidth)
    {
        AvaloniaTestEnvironment.EnsureInitialized();
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            var panel = new SessionTabsPanel { ViewportWidth = 1000 };
            panel.Children.AddRange(Enumerable.Range(0, count).Select(_ => new Border
            {
                Child = new Border { Width = 200, Height = 32 }
            }));

            panel.Measure(Size.Infinity);
            panel.Arrange(new Rect(panel.DesiredSize));

            Assert.Equal(new Size(expectedWidth, 32), panel.DesiredSize);
            Assert.All(panel.Children, tab => Assert.Equal(0, tab.Bounds.Y));
            Assert.Equal(expectedWidth, panel.Children[^1].Bounds.Right);
        });
    }
}
