using System;
using System.Diagnostics;
using System.Windows;
using M30TestApp.Core.Common;

namespace M30TestApp.Wpf.Views;

/// <summary>
/// 「缺少 WebView2 运行时」提示窗。
///
/// 以前只在工位表位置显示一行灰字，现场看不懂也不会去装，就一直用兼容表格。
/// 现在首次遇到（或换了新版本后）直接弹这个窗，把下载地址摆在眼前、点一下就能去装。
/// 装好之后 <c>CoreWebView2Environment.GetAvailableBrowserVersionString()</c> 拿得到版本，
/// 根本不会走到这里，自然也不再提示。
/// </summary>
public partial class WebView2PromptWindow : Window
{
    /// <summary>微软官方的 Evergreen Standalone Installer 下载页（选 x64 那个）。</summary>
    public const string DownloadUrl = "https://developer.microsoft.com/microsoft-edge/webview2/";

    public WebView2PromptWindow()
    {
        InitializeComponent();
        UrlBox.Text = DownloadUrl;
    }

    /// <summary>弹提示；返回 true 表示用户点了「打开下载页」。</summary>
    public static bool Prompt(Window? owner)
    {
        try
        {
            var dlg = new WebView2PromptWindow();
            if (owner is not null && owner.IsLoaded) dlg.Owner = owner;
            dlg.ShowDialog();
            return dlg._opened;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Sheet", $"WebView2 提示窗打开失败：{ex.Message}");
            return false;
        }
    }

    private bool _opened;

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(DownloadUrl) { UseShellExecute = true });
            _opened = true;
            AppLog.Info("Sheet", "已打开 WebView2 运行时下载页");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Sheet", $"打开下载页失败：{ex.Message}");
            AppDialog.Show("没能自动打开浏览器，请手动复制这个地址：\n\n" + DownloadUrl,
                "打开下载页失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Close();
    }

    private void OnLaterClick(object sender, RoutedEventArgs e) => Close();
}
