using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using M30TestApp.Core.Common;
using M30TestApp.Wpf.ViewModels;

namespace M30TestApp.Wpf.Views;

/// <summary>
/// 系统配置页后台代码。
/// 工位相关逻辑已随「工位」节合并进 SlotsView；方案编辑已拆到 PlanView。
/// 这里只剩站点标识解锁与打开在线工作台。
/// </summary>
public partial class ConfigView : UserControl
{
    public ConfigView()
    {
        InitializeComponent();
    }

    // ─── 上报设备 ID（站点标识）管理员锁 ────────────────────────────────────
    //
    // 站点标识 = 本机在总控制台上的身份，被随手改掉会让控制台把两台设备当成一台，
    // 所以默认锁住，要改先输管理员密码（默认 123..00）。
    // PasswordBox 出于安全设计不支持绑定，只能在 code-behind 里取值校验。
    private void OnStationUnlockClick(object sender, RoutedEventArgs e) => TryUnlockStation();

    private void OnStationPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter && e.Key != Key.Return) return;
        e.Handled = true;
        TryUnlockStation();
    }

    private void TryUnlockStation()
    {
        if (DataContext is not ConfigViewModel vm || vm.Settings is null) return;

        if (vm.Settings.TryUnlockStation(StationPasswordBox.Password))
        {
            StationPasswordBox.Clear();
            return;
        }

        var owner = Window.GetWindow(this);
        const string message = "管理员密码不正确，站点标识保持锁定。";
        if (owner is not null)
            AppDialog.Show(owner, message, "上报设备 ID", MessageBoxButton.OK, MessageBoxImage.Warning);
        else
            AppDialog.Show(message, "上报设备 ID", MessageBoxButton.OK, MessageBoxImage.Warning);

        StationPasswordBox.SelectAll();
        StationPasswordBox.Focus();
    }

    /// <summary>「打开在线工作台」：在默认浏览器打开总控制台（地址程序内置）。</summary>
    private void OnOpenStationHubClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ConfigViewModel vm || vm.Settings is null) return;

        var url = vm.Settings.StationHubUrl?.Trim();
        if (string.IsNullOrEmpty(url))
        {
            AppLog.Warn("Settings", "控制台地址为空，无法打开在线工作台");
            return;
        }

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "http://" + url;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("Settings", "打开在线工作台失败：" + ex.Message);
        }
    }
}
