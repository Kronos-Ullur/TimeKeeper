using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;
using Kronos.App.ViewModels;

namespace Kronos.App.Views;

/// <summary>Camembert minimal dessiné directement : une part par <see cref="PieSlice"/>, proportionnelle à sa part.</summary>
public sealed class PieChart : FrameworkElement
{
    public static readonly DependencyProperty SlicesProperty = DependencyProperty.Register(
        nameof(Slices), typeof(IEnumerable), typeof(PieChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSlicesChanged));

    public IEnumerable? Slices
    {
        get => (IEnumerable?)GetValue(SlicesProperty);
        set => SetValue(SlicesProperty, value);
    }

    private static void OnSlicesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chart = (PieChart)d;
        if (e.OldValue is INotifyCollectionChanged old) old.CollectionChanged -= chart.OnCollectionChanged;
        if (e.NewValue is INotifyCollectionChanged now) now.CollectionChanged += chart.OnCollectionChanged;
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    private static readonly Pen Separator = Freeze(new Pen(Brushes.White, 1.5));
    private static readonly Brush EmptyBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)));

    protected override void OnRender(DrawingContext dc)
    {
        var radius = Math.Min(ActualWidth, ActualHeight) / 2 - 1;
        if (radius <= 0) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);

        var slices = Slices?.OfType<PieSlice>().Where(s => s.Share > 0).ToList() ?? [];
        if (slices.Count == 0)
        {
            dc.DrawEllipse(EmptyBrush, null, center, radius, radius);
            return;
        }
        if (slices.Count == 1)
        {
            dc.DrawEllipse(BrushOf(slices[0]), Separator, center, radius, radius);
            return;
        }

        var total = slices.Sum(s => s.Share);
        var angle = -90.0; // départ à midi, sens horaire
        foreach (var slice in slices)
        {
            var sweep = slice.Share / total * 360;
            dc.DrawGeometry(BrushOf(slice), Separator, Wedge(center, radius, angle, sweep));
            angle += sweep;
        }
    }

    private static StreamGeometry Wedge(Point c, double r, double startDeg, double sweepDeg)
    {
        static Point At(Point c, double r, double deg) =>
            new(c.X + r * Math.Cos(deg * Math.PI / 180), c.Y + r * Math.Sin(deg * Math.PI / 180));

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(c, isFilled: true, isClosed: true);
            ctx.LineTo(At(c, r, startDeg), isStroked: true, isSmoothJoin: false);
            ctx.ArcTo(At(c, r, startDeg + sweepDeg), new Size(r, r), 0, sweepDeg > 180, SweepDirection.Clockwise,
                isStroked: true, isSmoothJoin: false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static Brush BrushOf(PieSlice slice) =>
        Freeze(new SolidColorBrush((Color)ColorConverter.ConvertFromString(slice.Color)));

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
