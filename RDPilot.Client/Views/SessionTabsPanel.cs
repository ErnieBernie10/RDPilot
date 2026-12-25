using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;

namespace RDPilot.Client.Views;

/// <summary>
/// Single row of session tabs. When they no longer fit <see cref="ViewportWidth"/> the widest tabs
/// shrink first; once all are at the minimum the row overflows and the scroll viewer around it scrolls.
/// </summary>
public sealed class SessionTabsPanel : StackPanel
{
    internal const double MinTabWidth = 100;
    private const double MinNaturalWidth = 140;

    public static readonly StyledProperty<double> ViewportWidthProperty =
        AvaloniaProperty.Register<SessionTabsPanel, double>(nameof(ViewportWidth), double.PositiveInfinity);

    static SessionTabsPanel()
    {
        AffectsMeasure<SessionTabsPanel>(ViewportWidthProperty);
    }

    private double[] _widths = [];

    public SessionTabsPanel()
    {
        Orientation = Avalonia.Layout.Orientation.Horizontal;
    }

    /// <summary>Width visible to the user; the measure constraint is infinite inside a scroll viewer.</summary>
    public double ViewportWidth
    {
        get => GetValue(ViewportWidthProperty);
        set => SetValue(ViewportWidthProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = availableSize.Height;
        _widths = new double[Children.Count];
        for (var i = 0; i < _widths.Length; i++)
        {
            Children[i].Measure(new Size(double.PositiveInfinity, height));
            _widths[i] = Math.Max(Children[i].DesiredSize.Width, MinNaturalWidth);
        }

        var cap = FitCap(_widths, ViewportWidth);
        var desiredHeight = 0.0;
        for (var i = 0; i < _widths.Length; i++)
        {
            _widths[i] = Math.Min(_widths[i], cap);
            Children[i].Measure(new Size(_widths[i], height));
            desiredHeight = Math.Max(desiredHeight, Children[i].DesiredSize.Height);
        }

        return new Size(_widths.Sum(), desiredHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        for (var i = 0; i < Children.Count && i < _widths.Length; i++)
        {
            Children[i].Arrange(new Rect(x, 0, _widths[i], finalSize.Height));
            x += _widths[i];
        }

        return new Size(Math.Max(x, finalSize.Width), finalSize.Height);
    }

    /// <summary>Largest per-tab width at which the row fits, never below <see cref="MinTabWidth"/>.</summary>
    internal static double FitCap(double[] widths, double available)
    {
        if (widths.Sum() <= available) return double.PositiveInfinity;

        var remaining = available;
        var sorted = widths.Order().ToArray();
        for (var i = 0; i < sorted.Length; i++)
        {
            var share = remaining / (sorted.Length - i);
            // Whole units, so rounding to pixels cannot push the last tab past the edge.
            if (sorted[i] > share) return Math.Max(Math.Floor(share), MinTabWidth);
            remaining -= sorted[i];
        }

        return double.PositiveInfinity;
    }
}
