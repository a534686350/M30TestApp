using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using M30TestApp.Wpf.ViewModels;

namespace M30TestApp.Wpf.Views;

/// <summary>
/// 正面爆破测试页。曲线不是图表库，就是一块 Canvas —— 每 120ms 按 VM 给的归一化点重画一遍。
///
/// 为什么不绑 Polyline.Points：Points 的坐标系是像素，而画布尺寸随窗口变，
/// 绑归一化数据再靠 Converter 换算是给自己找麻烦；直接重画既简单又不怕缩放。
/// </summary>
public partial class BurstTestView : UserControl
{
    private readonly DispatcherTimer _redrawTimer;
    private int _lastRowCount = -1;

    public BurstTestView()
    {
        InitializeComponent();

        _redrawTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _redrawTimer.Tick += (_, _) => Redraw();

        Loaded += (_, _) =>
        {
            _redrawTimer.Start();
            Redraw();
        };
        Unloaded += (_, _) => _redrawTimer.Stop();
        ChartCanvas.SizeChanged += (_, _) => Redraw();
    }

    private void Redraw()
    {
        if (DataContext is not BurstTestViewModel vm) return;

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
        var pressureBrush = Resource("AccentBrush", Colors.DodgerBlue);
        var outputBrush = Resource("WarnBrush", Colors.Orange);
        var errorBrush = Resource("ErrorBrush", Colors.IndianRed);

        var series = vm.BuildChartSeries();
        var hasData = series.Count > 0;

        // 网格 + 左右两侧刻度（左=压力、右=输出，各自按本轮最大值缩放）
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

            // 没有数据时不画刻度数字（此时最大值是兜底的 1e-6，画出来全是 0）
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
                "点「开始采集」后这里显示压力 / 输出曲线",
                mutedBrush, TextAlignment.Center, 12, anchorCenterX: true);
            return;
        }

        // 时间轴：0 / 中点 / 总时长。往下压 10px，避开左右轴的 0 刻度
        for (var i = 0; i <= 2; i++)
        {
            var x = padLeft + plotWidth * i / 2.0;
            AddText(x, padTop + plotHeight + 12,
                (series.TimeMax * i / 2.0).ToString("F1", CultureInfo.InvariantCulture) + "s",
                mutedBrush, i == 0 ? TextAlignment.Left : i == 2 ? TextAlignment.Right : TextAlignment.Center, 10,
                anchorCenterX: true);
        }

        AddSeries(series.Pressure, pressureBrush, padLeft, padTop, plotWidth, plotHeight);
        AddSeries(series.Output, outputBrush, padLeft, padTop, plotWidth, plotHeight);

        // 爆破竖线：现场最关心的就是这条线落在哪
        var burstRatio = vm.BurstRatio;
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

        // 自动滚到最新一行：只在条数变化时滚，避免每 120ms 都触发一次布局
        if (SampleGrid.Items.Count != _lastRowCount)
        {
            _lastRowCount = SampleGrid.Items.Count;
            if (_lastRowCount > 0) SampleGrid.ScrollIntoView(SampleGrid.Items[_lastRowCount - 1]);
        }
    }

    private void AddSeries(IReadOnlyList<Point> points, Brush brush,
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

    /// <summary>在 Canvas 上放一段文字。anchorCenterX=true 时按传入 x 居中，否则按对齐方式贴边。</summary>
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

    private void BurstLogTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box) box.ScrollToEnd();
    }
}
