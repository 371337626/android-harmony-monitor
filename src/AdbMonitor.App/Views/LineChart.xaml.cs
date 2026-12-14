using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using AdbMonitor.App.ViewModels;
using AdbMonitor.Core.Models;

namespace AdbMonitor.App.Views;

/// <summary>
/// 轻量折线图：网格线 + 多系列实线折线（Kind 决定颜色：cpu=蓝 / memory=青 / temperature=琥珀 / gpu_temperature=紫）+ 阈值虚线。
/// 全部原生绘制，不依赖第三方图表库。
/// </summary>
public partial class LineChart : UserControl
{
    public static readonly DependencyProperty SeriesSourceProperty =
        DependencyProperty.Register(nameof(SeriesSource), typeof(IEnumerable<ChartSeriesVm>),
            typeof(LineChart), new PropertyMetadata(null, OnSeriesChanged));

    public static readonly DependencyProperty ThresholdLinesProperty =
        DependencyProperty.Register(nameof(ThresholdLines), typeof(IEnumerable<ThresholdLine>),
            typeof(LineChart), new PropertyMetadata(null, OnSeriesChanged));

    public LineChart()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Render();
        Loaded += (_, _) => Render();
    }

    public IEnumerable<ChartSeriesVm>? SeriesSource
    {
        get => (IEnumerable<ChartSeriesVm>?)GetValue(SeriesSourceProperty);
        set => SetValue(SeriesSourceProperty, value);
    }

    public IEnumerable<ThresholdLine>? ThresholdLines
    {
        get => (IEnumerable<ThresholdLine>?)GetValue(ThresholdLinesProperty);
        set => SetValue(ThresholdLinesProperty, value);
    }

    private static void OnSeriesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chart = (LineChart)d;
        if (e.OldValue is INotifyCollectionChanged oldColl)
            oldColl.CollectionChanged -= chart.OnCollectionChanged;
        if (e.NewValue is INotifyCollectionChanged newColl)
            newColl.CollectionChanged += chart.OnCollectionChanged;
        chart.Render();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Render();

    private static readonly LevelToBrushConverter LevelToBrush = new();

    private Brush LevelBrush(StatusLevel level)
        => (Brush)LevelToBrush.Convert(level, typeof(Brush), null, CultureInfo.InvariantCulture)!;

    private void Render()
    {
        Plot.Children.Clear();
        EmptyHint.Visibility = Visibility.Collapsed;
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 40 || height < 40) return;

        var series = SeriesSource?.Where(s => s.Points.Count > 0).ToList() ?? new List<ChartSeriesVm>();
        if (series.Count == 0)
        {
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }

        const double padLeft = 34, padRight = 10, padTop = 8, padBottom = 18;
        var plotW = Math.Max(20, width - padLeft - padRight);
        var plotH = Math.Max(20, height - padTop - padBottom);

        // 数值范围
        var values = new List<double>();
        foreach (var s in series)
            values.AddRange(s.Points.Select(p => p.Value));
        var lines = ThresholdLines?.ToList() ?? new List<ThresholdLine>();
        foreach (var l in lines)
        {
            values.Add(l.Value);
            values.Add(l.Value + 1);
        }
        var min = values.Min();
        var max = values.Max();
        if (Math.Abs(max - min) < 1e-9) { max = min + 1; min -= 1; }
        var pad = (max - min) * 0.12;
        min -= pad; max += pad;
        var tMin = series.Min(s => s.Points.Min(p => p.Time));
        var tMax = series.Max(s => s.Points.Max(p => p.Time));

        double X(double t)
        {
            if (Math.Abs(tMax - tMin) < 1e-9) return padLeft;
            return padLeft + (t - tMin) / (tMax - tMin) * plotW;
        }
        double Y(double v) => padTop + (max - v) / (max - min) * plotH;

        Brush Resolve(string kind) => kind switch
        {
            "memory" => (Brush)FindResource("CyanBrush"),
            "temperature" => (Brush)FindResource("AmberBrush"),
            "gpu_temperature" => (Brush)FindResource("VioletBrush"),
            _ => (Brush)FindResource("AccentBrush"),
        };

        // 网格线 + Y 轴标签
        for (int i = 0; i <= 4; i++)
        {
            var y = padTop + plotH * i / 4.0;
            var v = max - (max - min) * i / 4.0;
            Plot.Children.Add(new Line
            {
                X1 = padLeft, Y1 = y, X2 = padLeft + plotW, Y2 = y,
                Stroke = (Brush)FindResource("ChartGridBrush"), StrokeThickness = 1,
            });
            var label = new TextBlock
            {
                Text = v.ToString("0.#", CultureInfo.InvariantCulture),
                FontSize = 11,
                Foreground = (Brush)FindResource("ChartAxisBrush"),
            };
            Canvas.SetLeft(label, 0);
            Canvas.SetTop(label, y - 8);
            Canvas.SetRight(label, 0);
            Plot.Children.Add(label);
        }

        // 阈值虚线：数值相同的线合并成一条；提示文字统一放在图表标题行，图内不再重复
        foreach (var group in lines.GroupBy(l => l.Value))
        {
            Plot.Children.Add(new Line
            {
                X1 = padLeft, Y1 = Y(group.Key), X2 = padLeft + plotW, Y2 = Y(group.Key),
                Stroke = LevelBrush(group.First().Level), StrokeThickness = 1.4,
                StrokeDashArray = new DoubleCollection { 5, 4 },
            });
        }

        // 系列折线
        foreach (var s in series)
        {
            var brush = Resolve(s.Kind);
            var points = s.Points.Select(p => new Point(X(p.Time), Y(p.Value))).ToList();
            if (points.Count < 2)
            {
                var dot = new Ellipse { Width = 5, Height = 5, Fill = brush };
                Canvas.SetLeft(dot, points[0].X - 2.5);
                Canvas.SetTop(dot, points[0].Y - 2.5);
                Plot.Children.Add(dot);
                continue;
            }
            var geom = new PathGeometry();
            var figure = new PathFigure { StartPoint = points[0] };
            figure.Segments.Add(new PolyLineSegment(points.Skip(1).ToList(), true));
            geom.Figures.Add(figure);
            Plot.Children.Add(new Path
            {
                Data = geom,
                Stroke = brush,
                StrokeThickness = 2.5,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeEndLineCap = PenLineCap.Round,
            });
        }

        // X 轴时间标签（首尾）
        void TimeLabel(double t, double x, TextAlignment align)
        {
            var label = new TextBlock
            {
                Text = TimeText(t),
                FontSize = 11,
                Foreground = (Brush)FindResource("ChartAxisBrush"),
                TextAlignment = align,
            };
            if (align == TextAlignment.Right)
            {
                label.Width = 60;
                Canvas.SetLeft(label, x - 60);
            }
            else
            {
                Canvas.SetLeft(label, x);
            }
            Canvas.SetTop(label, padTop + plotH + 2);
            Plot.Children.Add(label);
        }
        TimeLabel(tMin, padLeft, TextAlignment.Left);
        TimeLabel(tMax, padLeft + plotW, TextAlignment.Right);
    }

    private static string TimeText(double ts)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds((long)ts).ToLocalTime().ToString("HH:mm"); }
        catch { return "--"; }
    }
}
