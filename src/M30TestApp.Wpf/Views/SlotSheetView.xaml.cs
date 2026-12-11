using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using M30TestApp.Core.Common;
using M30TestApp.Core.Config;

namespace M30TestApp.Wpf.Views;

/// <summary>表格里的一行（字段名与 slots.html 的 COLUMNS key 对应）。</summary>
public sealed class SlotSheetRow
{
    public string slot { get; set; } = "";
    public string serialNo { get; set; } = "";
    public string positionX { get; set; } = "";
    public string positionY { get; set; } = "";
    public string board { get; set; } = "";
    public string boardSlotNo { get; set; } = "";
    public string fixture { get; set; } = "";
    public string fixtureSlotNo { get; set; } = "";
    public string valve { get; set; } = "";
    public string valveAddr { get; set; } = "";
    public string pressureController { get; set; } = "";
    public string dmm { get; set; } = "";
    public string channel { get; set; } = "";
    public string layer { get; set; } = "";
}

/// <summary>
/// 工位表的电子表格控件（WebView2 + x-spreadsheet）。
///
/// 为什么不用 DataGrid：老板要的是"和 Excel 一模一样"——单元格选择、拖动填充柄、
/// 从 Excel 直接粘一片、右键菜单，这些 WPF DataGrid 都做不到。
/// x-spreadsheet 是 MIT 许可，离线打包在 Web\sheet\ 下，不依赖 CDN。
/// </summary>
public partial class SlotSheetView : UserControl
{
    private WebView2? _web;
    private bool _ready;
    private string? _pendingJson;
    private string? _lastJson;          // 最近一次灌入的数据：主题切换重载后用它恢复
    private string _loadedTheme = "";   // 页面当前用的主题，避免重复重载
    private int _navRetry;              // 导航被中断（ConnectionAborted）的连续重试次数
    private bool _initializing;         // 防止切页签时并发初始化，把导航打断

    // ── 兼容表格（WebView2 不可用时）──
    private readonly ObservableCollection<SlotSheetRow> _fallbackRows = new();
    private IReadOnlyList<SlotSheetRow>? _lastRows;   // 切到兼容表时要把它灌进去
    private bool _fallbackActive;
    private bool _fallbackLoading;                     // 程序灌数据期间不触发回写
    private DateTime _fallbackLoadedAt = DateTime.MinValue;   // 灌完数据的时刻（防回灌后立刻回写）
    private DispatcherTimer? _fallbackTimer;

    /// <summary>用户在表格里改完（防抖 350ms 后）回调，参数是整表数据。</summary>
    public event EventHandler<IReadOnlyList<SlotSheetRow>>? RowsChanged;

    public bool IsReady => _ready;

    public SlotSheetView()
    {
        InitializeComponent();
        _web = Web;
        FallbackGrid.ItemsSource = _fallbackRows;
        LastInstance = this;
        Loaded += OnLoaded;
        // 主题运行期切换：WPF 资源换掉了，但 WebView2 里的 canvas 不会自己变，
        // 必须重新加载页面（数据在 _lastJson 里，重载后自动回填）。
        Themes.ThemeHelper.ThemeChanged += ApplyTheme;
    }

    /// <summary>当前程序是不是深色主题（看主题背景色亮度，比读 ini 可靠）。</summary>
    private static bool IsDarkTheme()
    {
        try
        {
            if (Application.Current.TryFindResource("BgBrush") is System.Windows.Media.SolidColorBrush bg
                && bg.Color.R < 80 && bg.Color.G < 80)
                return true;
        }
        catch { /* 取不到按浅色 */ }
        return false;
    }

    /// <summary>主题切换后重载表格页面，让 canvas 重新按新配色绘制。</summary>
    private void ApplyTheme()
    {
        if (_web?.CoreWebView2 is null || !_ready) return;

        var theme = IsDarkTheme() ? "dark" : "light";
        if (theme == _loadedTheme) return;

        try
        {
            _pendingJson = _lastJson;   // 重载后 ready 时回填
            NavigateSheet();
            AppLog.Info("Sheet", $"表格已按 {theme} 主题重载");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Sheet", $"表格换肤失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 导航到工位表页面。**所有重载都走这里** —— 换主题、失败重试、初始化。
    ///
    /// 注意：**不要在这里调 <c>SetVirtualHostNameToFolderMapping</c>**。那个调用会取消
    /// 当前正在进行的导航 —— 以前每次导航都顺手设一次映射，结果导航自己把自己打断，
    /// NavigationCompleted 永远报 ConnectionAborted，界面就弹「表格页面加载失败」。
    /// 映射只在初始化时设一次（见 InitializeAsync）。
    /// </summary>
    private void NavigateSheet()
    {
        if (_web?.CoreWebView2 is null) return;

        var dark = IsDarkTheme() ? "dark" : "light";
        _loadedTheme = dark;
        _ready = false;

        // 直接走 file:// —— 现场反馈虚拟域名（https://m30.sheet/…）在新版 WebView2 上
        // 导航会被取消（ConnectionAborted），表格页打不开。
        // 表格页只加载同目录的 xspreadsheet.js/css，file:// 完全够用。
        var page = Path.Combine(AppPaths.BaseDir, "Web", "sheet", "slots.html");
        var uri = new Uri(page).AbsoluteUri + $"?theme={dark}&v={DateTime.Now.Ticks}";
        _web.CoreWebView2.Navigate(uri);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_ready)
        {
            // 切页签回来时容器尺寸可能变了，让表格重算一遍
            Refit();
            return;
        }
        await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        // 切页签来回点会重复进 Loaded：并发的第二次 InitializeAsync 会再设一次 Source，
        // 把第一次的导航打断（ConnectionAborted），界面就弹「表格页面加载失败」。
        if (_initializing) return;
        _initializing = true;
        try
        {
            // 运行时检查：现场老机器可能没装 WebView2 Runtime
            var version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            if (string.IsNullOrWhiteSpace(version))
                throw new InvalidOperationException("未检测到 WebView2 运行时");

            var sheetDir = Path.Combine(AppPaths.BaseDir, "Web", "sheet");
            if (!File.Exists(Path.Combine(sheetDir, "slots.html")))
                throw new FileNotFoundException($"表格页面缺失：{sheetDir}");

            // 用户数据目录放 LocalAppData，避免程序装在 Program Files 时无写权限
            var userData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "M30TestApp", "WebView2");
            Directory.CreateDirectory(userData);

            // 关掉 GPU 加速 / 沙箱：工控机、远程桌面、老显卡上 WebView2 的渲染进程
            // 一导航就崩（ProcessFailed = RenderProcessExited, Crashed），
            // 表现就是「表格页面加载失败 ConnectionAborted」，而且时好时坏。
            // 页面是本地离线 html，不需要渲染沙箱。
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--disable-gpu --disable-gpu-compositing --disable-software-rasterizer " +
                    "--no-sandbox --disable-dev-shm-usage"
            };
            var env = await CoreWebView2Environment.CreateAsync(null, userData, options);
            await Web.EnsureCoreWebView2Async(env);

            Web.CoreWebView2.WebMessageReceived += OnWebMessage;
            Web.CoreWebView2.NavigationStarting += (_, args) =>
                AppLog.Info("Sheet", $"导航开始 {args.Uri}");
            Web.CoreWebView2.ProcessFailed += (_, args) =>
                AppLog.Warn("Sheet", $"WebView2 进程异常：{args.ProcessFailedKind}（{args.Reason}）");
            Web.CoreWebView2.NavigationCompleted += async (_, args) =>
            {
                if (args.IsSuccess)
                {
                    _navRetry = 0;
                    // 之前失败过留下「加载失败」面板时，成功了要把页面放回来
                    HintPanel.Visibility = Visibility.Collapsed;
                    if (!_fallbackActive) Web.Visibility = Visibility.Visible;
                    return;
                }

                // 主动重载（换主题 / 切页签重新导航）会把上一次导航打断，
                // 报 ConnectionAborted。这不是真失败，静默重试，别弹「加载失败」。
                if (args.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted && _navRetry < 3)
                {
                    _navRetry++;
                    AppLog.Warn("Sheet", $"表格导航被中断（{args.WebErrorStatus}），第 {_navRetry} 次重试");
                    try
                    {
                        await Task.Delay(300);
                        NavigateSheet();
                    }
                    catch (Exception ex) { AppLog.Warn("Sheet", $"重试导航失败：{ex.Message}"); }
                    return;
                }

                AppLog.Warn("Sheet", $"表格页面加载失败：{args.WebErrorStatus}");
                ShowHint("表格页面加载失败", args.WebErrorStatus.ToString());
            };

            // 先把控件显示出来再导航：WebView2 在 Collapsed 状态下导航会被取消
            // （NavigationCompleted 直接报 ConnectionAborted，界面弹「表格页面加载失败」）
            Web.Visibility = Visibility.Visible;
            NavigateSheet();
            AppLog.Info("Sheet", $"电子表格控件已初始化（WebView2 {version}）");
        }
        catch (Exception ex)
        {
            // 现场老机器（尤其 Win7 升级上来的 / 精简版 Win10）经常没有 WebView2 运行时。
            // 以前这里只挂一块提示，工位表整个用不了 —— 现在退回 WPF DataGrid：
            // 能看、能改、改完照样保存，只是没有 Excel 式整片粘贴和拖动填充。
            AppLog.Warn("Sheet", $"电子表格控件初始化失败，切换兼容表格：{ex.Message}");
            EnableFallback(ex.Message);
        }
        finally
        {
            _initializing = false;
        }
    }

    /// <summary>切到兼容表格（WPF DataGrid）。只在 WebView2 起不来时调用。</summary>
    private void EnableFallback(string reason)
    {
        if (_fallbackActive) return;
        _fallbackActive = true;
        _ready = true;          // 对调用方来说表格可用（LoadSlots 会走 DataGrid 分支）

        Web.Visibility = Visibility.Collapsed;
        HintPanel.Visibility = Visibility.Collapsed;
        FallbackPanel.Visibility = Visibility.Visible;

        FallbackHint.Text =
            "本机没有 Microsoft Edge WebView2 运行时，已自动切换为兼容表格。" +
            "可以直接查看和修改单元格，改完自动保存；" +
            "Excel 式整片粘贴 / 拖动填充暂不可用。装好 WebView2 运行时后重启程序即恢复完整功能。";

        if (_lastRows is not null) LoadFallbackRows(_lastRows);

        AppLog.Warn("Sheet", $"已切换兼容表格（原因：{reason}）");

        // 只在真的缺 WebView2 时提示（页面文件缺失等其它异常不弹，免得误导去装运行时）
        if (reason.Contains("WebView2", StringComparison.OrdinalIgnoreCase))
            PromptWebView2Once();
    }

    /// <summary>「已经提示过哪个版本」的标记文件。不写 Setting.ini ——
    /// 那份是运行期共享的内存副本，View 层去 Save 会把别人没落盘的改动覆盖掉。</summary>
    private static string PromptStampPath =>
        Path.Combine(AppPaths.SettingDir, "webview2-prompted.txt");

    /// <summary>
    /// 缺 WebView2 时弹一次下载提示。**每个程序版本只弹一次**（升级后会再弹一次），
    /// 免得同一台机器每次开机都拦一道；装好运行时后检测直接通过，根本走不到这里。
    /// </summary>
    private static void PromptWebView2Once()
    {
        try
        {
            var version = typeof(SlotSheetView).Assembly.GetName().Version?.ToString() ?? "";

            var stamp = "";
            try
            {
                if (File.Exists(PromptStampPath)) stamp = File.ReadAllText(PromptStampPath).Trim();
            }
            catch { /* 读不到就当没提示过 */ }

            if (version.Length > 0 && string.Equals(stamp, version, StringComparison.OrdinalIgnoreCase))
                return;

            // 延后 1.5 秒：等主窗口出来再弹，别在启动阶段挡在前面看着像卡死
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    var owner = Application.Current?.MainWindow;
                    WebView2PromptWindow.Prompt(owner is { IsLoaded: true } ? owner : null);

                    try
                    {
                        Directory.CreateDirectory(AppPaths.SettingDir);
                        File.WriteAllText(PromptStampPath, version);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("Sheet", $"记录 WebView2 提示状态失败：{ex.Message}");
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Sheet", $"WebView2 提示窗异常：{ex.Message}");
                }
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Sheet", $"WebView2 提示流程失败：{ex.Message}");
        }
    }

    private void LoadFallbackRows(IReadOnlyList<SlotSheetRow> rows)
    {
        _fallbackLoading = true;
        try
        {
            _fallbackRows.Clear();
            foreach (var r in rows) _fallbackRows.Add(r);
        }
        finally
        {
            _fallbackLoading = false;
            _fallbackLoadedAt = DateTime.UtcNow;
        }
    }

    /// <summary>兼容表格里改完一格：防抖 350ms 后整体回传（和 WebView 那条路的节奏一致）。</summary>
    private void OnFallbackCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (_fallbackLoading) return;
        if (e.EditAction != DataGridEditAction.Commit) return;

        _fallbackTimer ??= CreateFallbackTimer();
        _fallbackTimer.Stop();
        _fallbackTimer.Start();
    }

    private DispatcherTimer CreateFallbackTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_fallbackLoading) return;
            // 程序刚灌完数据时 DataGrid 会取消正在编辑的单元格并触发一次 Commit，
            // 那不是用户改的，不能拿它回写（否则刚刷新的数据又被旧值覆盖）。
            if ((DateTime.UtcNow - _fallbackLoadedAt).TotalMilliseconds < 600) return;
            RowsChanged?.Invoke(this, _fallbackRows.ToList());
        };
        return timer;
    }

    private void ShowHint(string title, string text)
    {
        Web.Visibility = Visibility.Collapsed;
        HintPanel.Visibility = Visibility.Visible;
        HintTitle.Text = title;
        HintText.Text = text;
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();

            if (type == "ready")
            {
                _ready = true;
                AppLog.Info("Sheet", "表格页面就绪");
                if (_pendingJson is not null)
                {
                    PushToWeb(_pendingJson);
                    _pendingJson = null;
                }
                return;
            }

            if (type == "error")
            {
                var msg = root.TryGetProperty("payload", out var p) ? p.ToString() : "(无信息)";
                AppLog.Warn("Sheet", $"页面脚本错误：{msg}");
                return;
            }

            if (type == "changed")
            {
                if (!root.TryGetProperty("payload", out var payload)) return;

                var rawJson = payload.GetRawText();
                var rows = JsonSerializer.Deserialize<List<SlotSheetRow>>(
                    rawJson, JsonOpts) ?? new List<SlotSheetRow>();
                RowsChanged?.Invoke(this, rows);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Sheet", $"处理表格消息失败：{ex.Message}");
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>把工位数据灌进表格（不触发回写回调）。</summary>
    public void LoadSlots(IReadOnlyList<SlotEntry> slots)
    {
        var rows = slots.Select(s => new SlotSheetRow
        {            slot = s.Slot,
            serialNo = s.SerialNo,
            positionX = s.PositionX,
            positionY = s.PositionY,
            board = s.Board,
            boardSlotNo = s.BoardSlotNo,
            fixture = s.Fixture,
            fixtureSlotNo = s.FixtureSlotNo,
            valve = s.Valve,
            valveAddr = s.ValveAddr,
            pressureController = s.PressureController,
            dmm = s.Dmm,
            channel = s.Channel,
            layer = s.Layer,
        }).ToList();

        _lastRows = rows;

        // 兼容表格：WebView2 没起来时数据直接进 DataGrid
        if (_fallbackActive)
        {
            LoadFallbackRows(rows);
            return;
        }

        var json = JsonSerializer.Serialize(rows, JsonOpts);
        _lastJson = json;
        if (!_ready)
        {
            _pendingJson = json;   // 页面还没 ready，先存着
            return;
        }
        PushToWeb(json);
    }

    private void PushToWeb(string json)
    {
        if (_web?.CoreWebView2 is null) return;

        // 把 JSON 再序列化一次变成「JS 字符串字面量」，页面里 JSON.parse 还原。
        // 直接拼对象字面量遇到转义/长度问题会静默失败（实测 load 不执行）。
        var literal = JsonSerializer.Serialize(json);
        var script = $"window.sheetBridge && window.sheetBridge.loadJson({literal});";
        _web.CoreWebView2.ExecuteScriptAsync(script).ContinueWith(t =>
        {
            if (t.IsFaulted)
                AppLog.Warn("Sheet", $"推送数据失败：{t.Exception?.GetBaseException().Message}");
        });
    }

    /// <summary>让表格重新贴合容器尺寸（切换页签后调用）。</summary>
    public void Refit()
    {
        try { _web?.CoreWebView2?.ExecuteScriptAsync("window.sheetBridge && window.sheetBridge.refit && window.sheetBridge.refit();"); }
        catch { /* 忽略 */ }
    }

    /// <summary>
    /// 把当前表格画面截成 PNG。普通 RenderTargetBitmap 截不到 WebView2（独立进程渲染），
    /// 自检时必须用 CoreWebView2 自己的 CapturePreviewAsync。
    /// </summary>
    public async Task<bool> CaptureAsync(string path)
    {
        if (_fallbackActive) return false;   // 兼容表格没有 WebView 画面可截
        if (_web?.CoreWebView2 is null) return false;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await using var fs = File.Create(path);
            await _web.CoreWebView2.CapturePreviewAsync(
                CoreWebView2CapturePreviewImageFormat.Png, fs);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Sheet", $"表格截图失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>自检用：模拟改一个单元格，看回写链路是否通。</summary>
    public async Task SetCellForTestAsync(int row, int col, string value)
    {
        if (_web?.CoreWebView2 is null) return;
        var v = System.Text.Json.JsonSerializer.Serialize(value);
        await _web.CoreWebView2.ExecuteScriptAsync(
            $"window.sheetBridge && window.sheetBridge.setCell({row}, {col}, {v});");
    }

    /// <summary>最近一个实例（自检钩子用）。</summary>
    public static SlotSheetView? LastInstance { get; private set; }
}
