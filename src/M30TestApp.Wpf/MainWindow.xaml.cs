using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using M30TestApp.Wpf.ViewModels;
using M30TestApp.Wpf.Views;

namespace M30TestApp.Wpf;

/// <summary>
/// 主窗口：工控上位机框架（顶栏 / 工作区 / 右侧图标条 / LED 状态栏）。
/// 交互逻辑仅保留纯视图行为：标题栏时钟、F11 全屏、系统菜单、关于对话框。
/// </summary>
public partial class MainWindow : Window
{
    private readonly DispatcherTimer _clockTimer;
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();

        // 标题栏实时时钟。
        _clockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _clockTimer.Tick += (_, _) => UpdateClock();
        UpdateClock();
        _clockTimer.Start();

        Closed += (_, _) =>
        {
            _clockTimer.Stop();
            if (DataContext is System.IDisposable disposable)
                disposable.Dispose();
        };

        // F11 在“全屏 (Maximized)”与“默认窗口 (Normal)”之间切换。
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F11)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
        };
    }

    /// <summary>
    /// 关闭主窗口二次确认，避免误点 × / 退出菜单。
    /// 程序退出流程（Application.Shutdown）和 --shot-* 截图自检不弹框，避免卡住退出。
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_closeConfirmed)
        {
            base.OnClosing(e);
            return;
        }
        if (Application.Current?.Dispatcher?.HasShutdownStarted == true)
        {
            base.OnClosing(e);
            return;
        }
        foreach (var a in Environment.GetCommandLineArgs())
            if (a.StartsWith("--shot-", StringComparison.OrdinalIgnoreCase))
            {
                base.OnClosing(e);
                return;
            }

        if (DataContext is MainViewModel vm && vm.IsTaskRunning)
        {
            var result = AppDialog.Show(this,
                "测试正在运行！\n\n确定要停止测试并退出程序吗？",
                "确认退出", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            vm.StopSelectedRunCommand.Execute(null);
        }
        else
        {
            var result = AppDialog.Show(this, "确定退出程序吗？", "确认退出",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        _closeConfirmed = true;
        base.OnClosing(e);
    }

    private void UpdateClock() => ClockText.Text = DateTime.Now.ToString("HH:mm:ss");

    private void ToggleFullscreen() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void ToggleFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    /// <summary>左键点顶栏图标，把它身上的 ContextMenu 当作下拉菜单弹出来。</summary>
    private void OpenSystemMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.ContextMenu is null) return;

        element.ContextMenu.PlacementTarget = element;
        element.ContextMenu.Placement = PlacementMode.Bottom;
        element.ContextMenu.IsOpen = true;
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var version = ViewModelAssemblyVersion();
        AppDialog.Show(
            $"M30 压力传感器自动测试系统 V2\n版本 {version}\n\n" +
            "压力 / 温度 / 长期稳定性 自动化测试控制台。\n支持 GPIB 与 RS-232 设备，最多 256 工位。",
            "关于",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private static string ViewModelAssemblyVersion()
    {
        var v = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
        return v is null ? "1.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }
}
