using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace M30BurstApp;

/// <summary>
/// 主窗口：曲线用 Canvas 每 100ms 按 VM 的归一化快照重画（左轴压力 / 右轴电压），
/// 和主程序正面爆破页同一套画法，不依赖图表库。
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _timer;
    private int _lastRowCount = -1;

    public MainViewModel ViewModel => _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        _vm.RefreshPorts();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) =>
        {
            _vm.RefreshUi();
            Redraw();
            AutoScroll();
        };
        Loaded += (_, _) => { _timer.Start(); Redraw(); };
        Closed += (_, _) => { _timer.Stop(); _vm.Dispose(); };
        ChartCanvas.SizeChanged += (_, _) => Redraw();
    }

    private void AutoScroll()
    {
        if (SampleGrid.Items.Count != _lastRowCount)
        {
            _lastRowCount = SampleGrid.Items.Count;
            if (_lastRowCount > 0) SampleGrid.ScrollIntoView(SampleGrid.Items[_lastRowCount - 1]);
        }
    }

    private void Redraw()
    {
        var width = ChartCanvas.ActualWidth;
        var height = ChartCanvas.ActualHeight;
        if (width < 80 || height < 60) return;

        ChartCanvas.Children.Clear();

        const double padLeft = 58, padRight = 62, padTop = 14, padBottom = 32;
        var plotWidth = width - padLeft - padRight;
        var plotHeight = height - padTop - padBottom;
        if (plotWidth <= 20 || plotHeight <= 20) return;

        var gridBrush = Resource("BorderBrush", Color.FromRgb(0x26, 0x36, 0x4C));
        var mutedBrush = Resource("MutedBrush", Colors.Gray);
        var pressureBrush = Resource("AccentBrush", Color.FromRgb(0x3B, 0x82, 0xF6));
        var outputBrush = Resource("WarnBrush", Color.FromRgb(0xF5, 0x9E, 0x0B));
        var errorBrush = Resource("ErrorBrush", Color.FromRgb(0xF8, 0x71, 0x71));

        var series = _vm.BuildChartSeries();
        var hasData = series.Count > 0;

        const int ticks = 4;
        for (var i = 0; i <= ticks; i++)
        {
            var y = padTop + plotHeight * i / ticks;
            ChartCanvas.Children.Add(new Line
            {
                X1 = padLeft, X2 = padLeft + plotWidth, Y1 = y, Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1,
                Opacity = i == ticks ? 0.9 : 0.35,
            });

            if (!hasData) continue;

            var frac = 1.0 - (double)i / ticks;
            AddText(padLeft - 6, y, (series.PressureMax * frac).ToString("G3", CultureInfo.InvariantCulture),
                mutedBrush, TextAlignment.Right, 10);
            AddText(padLeft + plotWidth + 6, y, (series.OutputMax * frac).ToString("G3", CultureInfo.InvariantCulture),
                mutedBrush, TextAlignment.Left, 10);
        }

        if (!hasData)
        {
            AddText(padLeft + plotWidth / 2, padTop + plotHeight / 2,
                "点「开始采集」后这里显示压力 / 电压曲线",
                mutedBrush, TextAlignment.Center, 12, anchorCenterX: true);
            return;
        }

        for (var i = 0; i <= 2; i++)
        {
            var x = padLeft + plotWidth * i / 2.0;
            AddText(x, padTop + plotHeight + 12,
                (series.TimeMax * i / 2.0).ToString("F1", CultureInfo.InvariantCulture) + "s",
                mutedBrush, i == 0 ? TextAlignment.Left : i == 2 ? TextAlignment.Right : TextAlignment.Center, 10,
                anchorCenterX: true);
        }

        // 先画电压再画压力：压力是主判据，压在上一层不被盖住
        AddSeries(series.Output, outputBrush, padLeft, padTop, plotWidth, plotHeight);
        AddSeries(series.Pressure, pressureBrush, padLeft, padTop, plotWidth, plotHeight);

        var burstRatio = _vm.BurstRatio;
        if (burstRatio >= 0)
        {
            var x = padLeft + plotWidth * burstRatio;
            ChartCanvas.Children.Add(new Line
            {
                X1 = x, X2 = x, Y1 = padTop, Y2 = padTop + plotHeight,
                Stroke = errorBrush, StrokeThickness = 1.2, StrokeDashArray = new DoubleCollection { 4, 3 },
            });
            AddText(x, padTop + 2, "爆破", errorBrush, TextAlignment.Center, 10, anchorCenterX: true);
        }
    }

    private void AddSeries(IReadOnlyList<(double X, double Y)> points, Brush brush,
        double left, double top, double width, double height)
    {
        if (points.Count < 2) return;

        var polyline = new Polyline
        {
            Stroke = brush,
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
            Points = new PointCollection(points.Count),
        };
        foreach (var p in points)
            polyline.Points.Add(new Point(left + width * p.X, top + height * (1 - p.Y)));

        ChartCanvas.Children.Add(polyline);
    }

    private void AddText(double x, double y, string text, Brush brush, TextAlignment align, double fontSize,
        bool anchorCenterX = false)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = brush,
            TextAlignment = align,
            IsHitTestVisible = false,
        };
        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        var left = anchorCenterX ? x - block.DesiredSize.Width / 2
            : align == TextAlignment.Right ? x - block.DesiredSize.Width
            : x;
        Canvas.SetLeft(block, left);
        Canvas.SetTop(block, y - block.DesiredSize.Height / 2);
        ChartCanvas.Children.Add(block);
    }

    private static Brush Resource(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private void LogTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box) box.ScrollToEnd();
    }
}
