using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using M30TestApp.Core;
using M30TestApp.Core.Common;
using M30TestApp.Core.Config;
using M30TestApp.Core.Data;
using M30TestApp.Core.Devices;
using M30TestApp.Wpf.Mvvm;
using M30TestApp.Wpf.Themes;
using M30TestApp.Wpf.Views;

namespace M30TestApp.Wpf.ViewModels;

// 配置中心主 ViewModel。物理拆分为多个 partial 文件（同目录）：
//   ConfigViewModel.Slots.cs  —— 工位布局
//   ConfigViewModel.Plan.cs   —— 方案/压力温度点/探漏
// 小型行 VM 见 ConfigSupportViewModels.cs。
public sealed partial class ConfigViewModel : ViewModelBase
{
    private readonly TestSession _session;
    private readonly CommandDictionary _commands;
    private IniFile _settingIni;

    private const string SwitchUnitSection = "SwitchUnitCards";
    private const string ValveSection = "ValveSettings";
    private const string TempSensorSection = "TempSensorSettings";
    private const string DelaySection = "DelaySettings";

    public ObservableCollection<string> ComPorts { get; } = new();
    public ObservableCollection<string> BaudRates { get; } = new() { "9600", "19200", "38400", "57600", "115200" };
    public ObservableCollection<string> DataBits { get; } = new() { "7", "8" };
    public ObservableCollection<string> ParityBits { get; } = new() { "None", "Odd", "Even" };
    public ObservableCollection<string> StopBits { get; } = new() { "1", "1.5", "2" };
    public ObservableCollection<string> GpibAddresses { get; } = new(Enumerable.Range(0, 31).Select(i => i.ToString()));
    public ObservableCollection<string> Ports { get; } = new(Enumerable.Range(0, 8).Select(i => i.ToString()));
    public ObservableCollection<string> DmmModels { get; } = new() { "Keysight-DAQ970A", "Keysight-DAQ973A", "Keysight-34970A" };
    public ObservableCollection<string> CardChannels { get; } = new(Enumerable.Range(301, 16).Select(i => i.ToString()));
    public ObservableCollection<string> ValveChannels { get; } = new(Enumerable.Range(101, 9).Select(i => i.ToString()));
    public ObservableCollection<string> TempChannels { get; } = new(Enumerable.Range(201, 4).Select(i => i.ToString()));
    public ObservableCollection<string> PressureModels { get; } = new();

    private string _daqPort = "COM3";
    public string DaqPort { get => _daqPort; set => SetField(ref _daqPort, value); }
    public string DaqBaud { get; set; } = "9600";
    public string DaqDataBits { get; set; } = "8";
    public string DaqParity { get; set; } = "None";
    public string DaqStopBits { get; set; } = "1";
    private string _ovenPort = "COM6";
    public string OvenPort { get => _ovenPort; set => SetField(ref _ovenPort, value); }
    public string OvenBaud { get; set; } = "19200";
    public string OvenDataBits { get; set; } = "8";
    public string OvenParity { get; set; } = "None";
    public string OvenStopBits { get; set; } = "1";
    public string PressureGpibAddress { get; set; } = "10";
    public string PressureGpibPort { get; set; } = "2";
    private string _pressureModelName = "FLUKE-7250";
    public string PressureModelName
    {
        get => _pressureModelName;
        set
        {
            if (SetField(ref _pressureModelName, value))
                LoadPressureCommandSettings();
        }
    }
    public string TempGpibAddress { get; set; } = "9";
    public string TempGpibPort { get; set; } = "0";
    public string DmmModelName { get; set; } = "Keysight-DAQ973A";

    public ObservableCollection<SettingPairVm> SwitchUnitCards { get; } = new();
    public ObservableCollection<SettingPairVm> ValveSettings { get; } = new();
    public ObservableCollection<SettingPairVm> TempSensorSettings { get; } = new();
    public ObservableCollection<SettingPairVm> DelaySettings { get; } = new();
    public ObservableCollection<PressureCommandSettingVm> PressureCommandSettings { get; } = new();

    // ── 设备 ────────────────────────────────────────────────────────────
    public ObservableCollection<DeviceProfile> Devices { get; } = new();

    /// <summary>
    /// 设备配置编辑器（可编辑）。配置页「设备」页与偏好设置「设备」页**共用同一个实例**
    /// （由 <c>MainViewModel</c> 创建后注入），两页看到的表格永远是同一份数据。
    /// </summary>
    public M30TestApp.Wpf.Mvvm.DeviceConfigSet DeviceConfig { get; }


    // ������ ��ָ�� ��������������������������������������������������������������������������������������������������������������������������
    public ObservableCollection<ModelCommandsVm> ModelCommands { get; } = new();
    public ObservableCollection<string> CommandDeviceKinds { get; } = new();
    public ObservableCollection<ModelCommandsVm> CommandModels { get; } = new();

    private string _selectedCommandDeviceKind = "";
    public string SelectedCommandDeviceKind
    {
        get => _selectedCommandDeviceKind;
        set
        {
            if (!SetField(ref _selectedCommandDeviceKind, value)) return;
            RefreshCommandModels();
        }
    }

    private ModelCommandsVm? _selectedModelCommand;
    public ModelCommandsVm? SelectedModelCommand
    {
        get => _selectedModelCommand;
        set => SetField(ref _selectedModelCommand, value);
    }

    // ── 测试流程 ────────────────────────────────────────────────────────
    public ObservableCollection<TaskStepVm> TaskSteps { get; } = new();

    /// <summary>Catalog of all action keys recognised by <see cref="Core.TaskScript.TaskRunner"/>.</summary>
    public ObservableCollection<string> AvailableActions { get; } = new()
    {
        "Initial:Pressure", "Initial:Temp", "Initial:Board", "Initial:DMM", "Initial:CommuTest",
        "DAQ:ClearData", "DAQ:TestType,测试", "DAQ:Down",
        "TP:SetPressurePoint,1,TEST", "TP:SetPressurePoint,2,TEST", "TP:SetPressurePoint,3,TEST",
        "TP:SetTempPoint,1,TEST", "TP:Vent", "TP:ReturnRoomTemp", "TP:StopTemp",
        "Read:R", "Read:UT", "Read:Usign", "Read:Usource", "Read:Isource", "Read:DMMSample",
        "Save:TestData", "Cal:Test",
    };

    // ── 指标 ────────────────────────────────────────────────────────────
    public ObservableCollection<MetricSwitch> Metrics { get; } = new()
    {
        new() { Code = "Offset",   Name = "零位输出",     Description = "零压输出 / 量程起始点偏差" },
        new() { Code = "Span",     Name = "满量程输出",   Description = "末压输出 - 零压输出" },
        new() { Code = "NL",       Name = "非线性",       Description = "实际曲线与理想直线的偏差" },
        new() { Code = "PH",       Name = "压力迟滞",     Description = "升降同压力点输出差" },
        new() { Code = "TCO",      Name = "TCO",          Description = "零位温度系数" },
        new() { Code = "TCS",      Name = "TCS",          Description = "灵敏度温度系数" },
        new() { Code = "TCR",      Name = "TCR",          Description = "电阻温度系数" },
        new() { Code = "THO",      Name = "温度迟滞",     Description = "升降同温度点输出差" },
        new() { Code = "THS",      Name = "THS",          Description = "灵敏度温度迟滞" },
        new() { Code = "TCT",      Name = "TCT",          Description = "温度传感器温度系数" },
    };

    // ������ ��汾��Ϣ ������������������������������������������������������������������������������������������������������������������
    public string AppVersion
    {
        get
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version;
            return v is null ? "1.2.20" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }
    public string Changelog { get; }

    // ������ ��ϵͳ���� ������������������������������������������������������������������������������������������������������������������
    public string BaseDir => AppPaths.BaseDir;
    public string LogDir => AppPaths.LogDir;
    public string DataDir => AppPaths.DataDir;
    public string TestConfigDir => AppPaths.TestConfigDir;
    public ObservableCollection<string> Themes { get; } = new() { "深色", "浅色" };

    private string _selectedTheme = "深色";
    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (!SetField(ref _selectedTheme, value)) return;
            ThemeHelper.Apply(ThemeHelper.FromDisplayName(value));
            AppPreferences.Set(_settingIni, "Theme", ThemeHelper.FromDisplayName(value));
        }
    }

    private int _logRetainDays = 30;
    public int LogRetainDays { get => _logRetainDays; set => SetField(ref _logRetainDays, value); }

    private bool _autoLoadLastPlan = true;
    public bool AutoLoadLastPlan { get => _autoLoadLastPlan; set => SetField(ref _autoLoadLastPlan, value); }

    private bool _autoExportCsv = true;
    public bool AutoExportCsv { get => _autoExportCsv; set => SetField(ref _autoExportCsv, value); }

    // ── 输出数据格式（系统设置 → 行为）────────────────────────────────────
    // 标准格式 = 每温度点 7 列（R / Usig0 / Usig50 / Usig100 / Usig50↓ / Usig0↓ / Temp）；
    // 带UT格式 = 每温度点 8 列（多一列 UT），指标多一列 TCT。
    // 运行时只有「电路板采集 + 勾选 UT 测试 + 选带UT格式」才用带UT模板，未勾 UT 一律标准格式。
    public const string StandardOutputFormatLabel = "标准格式（不带UT）";
    public const string WithUtOutputFormatLabel = "带UT格式（含UT、TCT）";
    public ObservableCollection<string> OutputFormats { get; } = new()
    {
        StandardOutputFormatLabel,
        WithUtOutputFormatLabel,
    };

    private string _selectedOutputFormat = StandardOutputFormatLabel;
    public string SelectedOutputFormat
    {
        get => _selectedOutputFormat;
        set
        {
            if (!SetField(ref _selectedOutputFormat, value)) return;
            _settingIni.Set("Report", "OutputFormat",
                TemplatePerformanceExporter.OutputFormatKey(SelectedOutputFormatMode));
            OnPropertyChanged(nameof(SelectedOutputFormatHint));
        }
    }

    public ReportOutputFormat SelectedOutputFormatMode =>
        string.Equals(_selectedOutputFormat, WithUtOutputFormatLabel, StringComparison.Ordinal)
            ? ReportOutputFormat.WithUt
            : ReportOutputFormat.Standard;

    public string SelectedOutputFormatHint => SelectedOutputFormatMode == ReportOutputFormat.WithUt
        ? "电路板采集且勾选 UT 时输出带UT模板（含 UT 数据与 TCT）；未勾选 UT 仍输出标准格式。"
        : "所有测试都输出标准格式（每温度点 7 列，不带 UT）。";

    private bool _saveCheckpointOnAbort = false;
    public bool SaveCheckpointOnAbort { get => _saveCheckpointOnAbort; set => SetField(ref _saveCheckpointOnAbort, value); }

    private bool _fallbackSimOnDisconnect;
    public bool FallbackSimOnDisconnect { get => _fallbackSimOnDisconnect; set => SetField(ref _fallbackSimOnDisconnect, value); }

    // ── 测试模块显示开关（默认只显示自动测试，其余在系统设置里开启）──────
    private bool _showLongTermTest;
    public bool ShowLongTermTest
    {
        get => _showLongTermTest;
        set { if (SetField(ref _showLongTermTest, value)) _settingIni.Set("App", "ShowLongTermTest", value ? "1" : "0"); }
    }

    private bool _showQuickTest;
    public bool ShowQuickTest
    {
        get => _showQuickTest;
        set { if (SetField(ref _showQuickTest, value)) _settingIni.Set("App", "ShowQuickTest", value ? "1" : "0"); }
    }

    private bool _showBurstTest;
    public bool ShowBurstTest
    {
        get => _showBurstTest;
        set { if (SetField(ref _showBurstTest, value)) _settingIni.Set("App", "ShowBurstTest", value ? "1" : "0"); }
    }

    private bool _showManualTest;
    public bool ShowManualTest
    {
        get => _showManualTest;
        set { if (SetField(ref _showManualTest, value)) _settingIni.Set("App", "ShowManualTest", value ? "1" : "0"); }
    }

    // ── 阻止 Windows 自动更新 ────────────────────────────────────────────
    //
    // 现场一跑就是几小时甚至几天，被系统更新重启一次整批数据就废了。
    // 勾上 = 注册表关自动更新 + 禁止自动重启 + 停用 wuauserv/UsoSvc（要管理员权限）。

    private bool _blockSystemUpdate;
    public bool BlockSystemUpdate
    {
        get => _blockSystemUpdate;
        set
        {
            if (!SetField(ref _blockSystemUpdate, value)) return;
            ApplyBlockSystemUpdate(value);
        }
    }

    private string _systemUpdateStatus = "";
    public string SystemUpdateStatus { get => _systemUpdateStatus; set => SetField(ref _systemUpdateStatus, value); }

    /// <summary>加载时读一次真实状态，勾选框反映系统现状而不是空口白话。</summary>
    public void RefreshSystemUpdateStatus()
    {
        _blockSystemUpdate = WindowsUpdateGuard.IsBlocked();
        OnPropertyChanged(nameof(BlockSystemUpdate));
        SystemUpdateStatus = _blockSystemUpdate
            ? "已阻止：系统不会自动更新或自动重启。"
            : "未阻止：Windows 可能自动更新并在倒计时结束后重启电脑。";
    }

    private void ApplyBlockSystemUpdate(bool block)
    {
        string message;
        try
        {
            message = block ? WindowsUpdateGuard.Enable() : WindowsUpdateGuard.Disable();
        }
        catch (Exception ex)
        {
            message = "操作失败：" + ex.Message;
        }

        // 非管理员时 setter 已经写进去了，必须按真实状态回滚，否则勾的是假的
        _blockSystemUpdate = WindowsUpdateGuard.IsBlocked();
        OnPropertyChanged(nameof(BlockSystemUpdate));
        SystemUpdateStatus = message;
        AppLog.Info("Settings", "阻止自动更新：" + message);

        if (message.StartsWith("需要管理员权限", StringComparison.Ordinal))
        {
            AppDialog.Show(
                Application.Current?.MainWindow,
                message,
                "阻止系统更新",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    // ── Sub-nav ──────────────────────────────────────────────────────────
    // 节名清单（当前未被 XAML 绑定；实际页签由 ConfigView.xaml 的 TabItem 声明，
    // MainViewModel 通过 SelectedSection 指定进入哪一节）。
    public ObservableCollection<string> Sections { get; } = new()
    {
        "切换卡通道", "气路与参数", "设备", "指令", "测试流程", "版本信息", "系统设置",
    };

    private string _selectedSection = "设备";
    public string SelectedSection { get => _selectedSection; set => SetField(ref _selectedSection, value); }

    /// <summary>
    /// 版本/更新相关命令所在的 VM（由 MainViewModel 注入）。
    /// 「版本信息」子页的检查更新 / 回退按钮绑定到这里，避免把更新逻辑复制一份到 ConfigViewModel。
    /// </summary>
    public SettingsViewModel? Settings { get; set; }

    // ������ Commands ��������������������������������������������������������������������������������������������������������������������
    public RelayCommand SaveCommand { get; }
    public RelayCommand ReloadCommand { get; }
    /// <summary>扫描 GPIB 总线上的 DAQ973A 并自动填入设备地址。</summary>
    public RelayCommand ScanGpibCommand { get; }
    /// <summary>顶部快捷入口：一点跳到配置中心的某一节。</summary>
    public RelayCommand GotoSectionCommand { get; }
    public RelayCommand AddSlotCommand { get; }
    public RelayCommand BatchGenerateSlotsCommand { get; }
    public RelayCommand ImportSlotsCommand { get; }
    public RelayCommand ExportSlotsCommand { get; }
    public RelayCommand NewPlanFolderCommand { get; }
    public RelayCommand BulkEditPressurePointsCommand { get; }
    public RelayCommand BulkEditTempPointsCommand { get; }
    public RelayCommand DeletePressurePointCommand { get; }
    public RelayCommand DeleteTempPointCommand { get; }
    public RelayCommand UsePerformanceFlowCommand { get; }
    public RelayCommand DeletePlanCommand { get; }

    // 型号增删（写入 setting/Command.ini）
    public RelayCommand AddCommandModelCommand { get; }
    public RelayCommand DeleteCommandModelCommand { get; }
    public RelayCommand AddPressureModelCommand { get; }
    public RelayCommand DeletePressureModelCommand { get; }

    // 阀门状态（气路与参数页）：点一下真实开关阀，验证「反相」勾得对不对
    public RelayCommand ToggleValveCommand { get; }
    public AsyncRelayCommand RefreshValveStatesCommand { get; }

    /// <summary>按「工位范围」（如 19-25）重建工位表。</summary>
    public RelayCommand ApplySlotRangeCommand { get; }

    public ConfigViewModel(TestSession session, M30TestApp.Wpf.Mvvm.DeviceConfigSet deviceConfig)
    {
        _session = session;
        _commands = session.Commands;
        DeviceConfig = deviceConfig;
        // Setting.ini 的**唯一内存副本**在会话上（App 启动时加载）。以前这里自己再 Load 一份，
        // 于是偏好设置页与配置页各改各的ini 内存副本，后保存的整份覆盖前一份。现在共用同一份。
        _settingIni = _session.Context.Settings;
        Plan = session.Plan;

        LoadPressureModels(session.Commands);

        DeviceConfig.Load(_settingIni);
        // 启动后台自动扫描 GPIB 上的 DAQ973A：扫到就自动填地址（用户仍可手改/手填）。
        // 放后台线程，不阻塞主界面启动；扫不到（未装 NI-VISA / 设备未开机）静默保留手填地址。
        System.Threading.Tasks.Task.Run(() => DeviceConfig.ScanAndFillDmmAddresses());
        RefreshComPorts();
        LoadDeviceSettings();
        LoadAppSettings();
        BuildParameterSettings();
        LoadPressureCommandSettings();

        foreach (var d in session.Station.Devices.Values) Devices.Add(d);
        LoadSlotLayoutFromIni();
        LoadSerialHistory();
        foreach (var s in session.Slots.Entries) Slots.Add(s);
        // 从 ini 读「上次生成工位表用的批次号」；老配置没有这个键时，再从表里反推。
        _serialBatchNo = (_settingIni.Get("Slots", "SerialBatchNo", "") ?? "").Trim();
        if (_serialBatchNo.Length == 0)
        {
            var detected = DetectAutoSerialBatchNo();
            // 表里有序列号但反推不出一致批次号（现场老数据混着 100110-01-07 /
            // 141001-01-11 / 261020_01#18 好几种前缀）→ 当作旧批次号生成的，
            // 第一次点「生成工位表」就整表重排，不会卡在「一部分改了、一部分没改」。
            _serialBatchNo = detected
                ?? (Slots.Any(s => !string.IsNullOrWhiteSpace(s.SerialNo)) ? "__legacy__" : _batchNo);
        }
        // CSV 是当前真源，优先级高于历史表
        foreach (var s in Slots)
            if (!string.IsNullOrWhiteSpace(s.SerialNo)) _serialHistory[s.Slot] = s.SerialNo;
        if (_serialHistory.Count > 0) SaveSerialHistory();
        if (Slots.Count > 0)
            _slotCount = Math.Clamp(Slots.Count, 1, SlotMax);
        else
            RegenerateSlots();
        OnPropertyChanged(nameof(SlotCount));
        OnPropertyChanged(nameof(PreviewCount));
        foreach (var pp in session.Plan.PressurePoints) PressurePoints.Add(pp);
        foreach (var tp in session.Plan.TempPoints) TempPoints.Add(tp);

        BuildModelCommands(session.Commands);
        BuildTaskSteps(session.Plan.TaskScript);
        SyncMetricsFromPlan();
        Changelog = LoadChangelog();
        RefreshPlanFolders();
        AutoSelectCurrentPlan();

        SaveCommand = new RelayCommand(_ => SaveSettings());
        ReloadCommand = new RelayCommand(_ => ReloadSettings());
        ScanGpibCommand = new RelayCommand(_ =>
        {
            // VISA IO 可能耗时，放后台线程；结果回写必须切回 UI 线程（ObservableCollection 线程亲和）。
            System.Threading.Tasks.Task.Run(() => DeviceConfig.ScanAndFillDmmAddresses());
        });
        GotoSectionCommand = new RelayCommand(p =>
        {
            var section = p as string;
            if (!string.IsNullOrWhiteSpace(section)) SelectedSection = section;
        });
        AddSlotCommand = new RelayCommand(_ => AddSlot());
        BatchGenerateSlotsCommand = new RelayCommand(_ => BatchGenerateSlots());
        ImportSlotsCommand = new RelayCommand(_ => ImportSlots());
        ExportSlotsCommand = new RelayCommand(_ => ExportSlots());
        // 点「生成工位表」直接生效：序列号保护已经在 RegenerateSlotsCore 里做了
        // （只重排自动编号格式的旧值，扫码/手填的真实芯片号保留），
        // 再加一道确认框现场只会以为「点了没反应」。
        RegenerateSlotsCommand = new RelayCommand(_ => RegenerateSlots());
        NewPlanFolderCommand = new RelayCommand(_ => NewPlanFolder());
        BulkEditPressurePointsCommand = new RelayCommand(_ => BulkEditPressurePoints());
        BulkEditTempPointsCommand = new RelayCommand(_ => BulkEditTempPoints());
        DeletePressurePointCommand = new RelayCommand(p =>
        {
            if (p is PressurePoint pp) PressurePoints.Remove(pp);
        });
        DeleteTempPointCommand = new RelayCommand(p =>
        {
            if (p is TempPoint tp) TempPoints.Remove(tp);
        });
        UsePerformanceFlowCommand = new RelayCommand(_ => UsePerformanceFlow());
        DeletePlanCommand = new RelayCommand(_ => DeletePlan());

        AddCommandModelCommand = new RelayCommand(_ => AddCommandModel());
        DeleteCommandModelCommand = new RelayCommand(_ => DeleteCommandModel(), _ => SelectedModelCommand is not null);
        AddPressureModelCommand = new RelayCommand(_ => AddPressureModel());
        DeletePressureModelCommand = new RelayCommand(_ => DeletePressureModel(), _ => !string.IsNullOrWhiteSpace(PressureModelName));

        ToggleValveCommand = new RelayCommand(p => { if (p is SettingPairVm valve) _ = ToggleValveAsync(valve); });
        RefreshValveStatesCommand = new AsyncRelayCommand(RefreshValveStatesAsync) { Source = "刷新阀门状态" };
        ApplySlotRangeCommand = new RelayCommand(_ => ApplyTestSlotRange());

        // 初始化完成，之后工位表任何变化都允许落盘（构造期间的重建不写盘）。
        _slotPersistReady = true;
    }

    /// <summary>
    /// 构造期间为 false：此时 RegenerateSlots 只是把 ini/CSV 的内容铺到界面上，不能反写。
    /// 构造完成后置 true，之后改工位数量/布局就自动保存，避免「界面 54 个、跑测试还是 10 个」。
    /// </summary>
    private bool _slotPersistReady;

    /// <summary>
    /// 工位号 → 序列号 的历史表（内存）。换「工位范围」重建工位表时按工位号回填，
    /// 保证 19-25 ↔ 全部 来回切不会把范围外的序列号清空。
    /// 落盘在 setting\工位序列号历史.csv，重启后照样能恢复。
    /// </summary>
    private readonly Dictionary<string, string> _serialHistory = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 上次生成/加载工位表时用的批次号。用来判断「批次号改过了」——
    /// 改过就整表按新批次号重排序列号。
    /// </summary>
    private string _serialBatchNo = "";

    /// <summary>
    /// 整表序列号是否同一个批次号自动生成 —— 是就返回那个批次号，否则 null。
    ///
    /// 认这些尾巴（老版本留下的格式都算）：
    ///   <c>{批次号}-01</c>、<c>{批次号}#1</c>、<c>{批次号}#1_1</c>
    /// 即：分隔符（最后一个 <c>-</c> 或 <c>#</c>）之后必须是数字，后面只允许再跟数字/下划线。
    /// 只要有一行对不上（真实芯片号 <c>SN12345</c> 之类），就返回 null，绝不动它。
    /// </summary>
    private string? DetectAutoSerialBatchNo()
    {
        string? prefix = null;
        foreach (var s in Slots)
        {
            var serial = s.SerialNo;
            if (string.IsNullOrWhiteSpace(serial)) continue;

            var idx = Math.Max(serial.LastIndexOf('-'), serial.LastIndexOf('#'));
            if (idx <= 0) return null;

            var head = serial[..idx];
            var tail = serial[(idx + 1)..];
            // 尾巴必须是「数字开头、只含数字和下划线」—— 25032014_12#1_1 这种老格式也算
            if (tail.Length == 0 || !char.IsDigit(tail[0])) return null;
            if (!tail.All(c => char.IsDigit(c) || c == '_')) return null;

            if (prefix is null) prefix = head;
            else if (!string.Equals(prefix, head, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return prefix;
    }

    private static string SerialHistoryPath =>
        Path.Combine(AppPaths.SettingDir, "工位序列号历史.csv");

    private void LoadSerialHistory()
    {
        try
        {
            if (!File.Exists(SerialHistoryPath)) return;
            foreach (var line in File.ReadAllLines(SerialHistoryPath))
            {
                var parts = line.Split(',');
                if (parts.Length < 2) continue;
                var slot = parts[0].Trim();
                var serial = parts[1].Trim();
                if (slot.Length == 0 || serial.Length == 0) continue;
                if (string.Equals(slot, "工位", StringComparison.Ordinal)) continue;   // 表头
                _serialHistory[slot] = serial;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Config", $"读取序列号历史失败: {ex.Message}");
        }
    }

    private void SaveSerialHistory()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.SettingDir);
            var lines = new List<string> { "工位,序列号" };
            foreach (var kv in _serialHistory.OrderBy(k => SlotDacAddress.ParseSlotIndex(k.Key)))
                lines.Add($"{kv.Key},{kv.Value}");
            File.WriteAllLines(SerialHistoryPath, lines, new UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Config", $"保存序列号历史失败: {ex.Message}");
        }
    }

    /// <summary>新建方案/型号时用的默认内容（3 个压力点 + 1 个温度点，走完整性能流程）。</summary>
    private static TestPlan CreateDefaultPlan(string name, string folderName)
    {
        var plan = new TestPlan
        {
            Name = name,
            FolderName = folderName,
            SensorType = "M30-NEW",
            PressureUnit = "kPa",
            Precision = 0.05f,
            TaskScript = "Run:PerformanceTest",
        };
        plan.PressurePoints.Add(new PressurePoint("P1", 0));
        plan.PressurePoints.Add(new PressurePoint("P2", 50));
        plan.PressurePoints.Add(new PressurePoint("P3", 100));
        plan.TempPoints.Add(new TempPoint("T1", 25));
        return plan;
    }

    /// <summary>
    /// 新建方案 = 在配置目录下直接建一个方案文件（一个方案 = 一个 ini，不再有「文件夹/型号」两层）。
    /// 2026-12-10 老板定：方案和型号不区分，新建只有「新建方案」。
    /// </summary>
    private void NewPlanFolder()
    {
        var input = TextInputDialog.Prompt("新建方案", "方案名称",
            $"方案_{DateTime.Now:MMdd_HHmm}",
            "一个方案就是一个文件，直接建在配置目录下；建完在「方案」下拉里就能选。");
        if (string.IsNullOrWhiteSpace(input)) return;

        var planName = CleanPathName(input);
        // 任何位置（根目录或老文件夹）已有同名都拦下来，避免下拉里出现两个一样的名字
        if (PlanCatalog.List().Any(e => string.Equals(e.Name, planName, StringComparison.OrdinalIgnoreCase)))
        {
            AppDialog.Show($"方案「{planName}」已存在，换个名字。", "新建方案",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Directory.CreateDirectory(AppPaths.TestConfigDir);
            var plan = CreateDefaultPlan(planName, "");
            var path = Path.Combine(AppPaths.TestConfigDir, planName + ".ini");
            plan.Save(path);

            SetPlan(plan);
            _selectedPlanFolder = "";
            _loadedPlanFolder = "";
            _selectedSensorModelFile = planName;
            _loadedSensorModelFile = planName;
            OnPropertyChanged(nameof(SelectedPlanFolder));
            OnPropertyChanged(nameof(SelectedSensorModelFile));
            RefreshPlanFolders();
            RefreshSensorModelFiles();

            var entry = PlanCatalog.Find(plan);
            if (entry is not null)
            {
                _selectedPlanDisplay = entry.Display;
                OnPropertyChanged(nameof(SelectedPlanDisplay));
            }

            AppLog.Info("Config", $"已创建方案 {planName}，写入 {path}");
        }
        catch (Exception ex)
        {
            AppDialog.Show($"新建方案失败：{ex.Message}", "新建方案",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 删除当前方案文件（型号 ini）。
    /// 2026-12-09 修三处：
    ///   1. 删完先 RefreshSensorModelFiles 再选下一个 —— 以前直接拿旧列表 [0] 去加载，
    ///      删的正好是第一个时加载一个已删除的文件，静默失败，界面还显示已删方案，
    ///      再点保存就把它写回去了（删了又活）。
    ///   2. 判断条件从 PlanFolders.Count（文件夹数）改成 SensorModelFiles.Count（型号数），
    ///      一个文件夹只有一个型号时会误走新建分支。
    ///   3. 文件夹删空后不再自动新建时间戳方案，改成明确提示。
    /// </summary>
    private void DeletePlan()
    {
        var name = Plan.Name;
        if (string.IsNullOrWhiteSpace(name)) return;
        // 方案可能在 TestConfig 根目录，也可能在子文件夹里 —— 用扁平索引定位，
        // 否则子目录方案点删除会报「文件不存在」。
        var path = PlanCatalog.Find(Plan)?.Path
                   ?? Path.Combine(AppPaths.TestConfigDir, name + ".ini");
        if (!File.Exists(path))
        {
            AppDialog.Show($"方案文件不存在：{path}", "删除方案", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var result = AppDialog.Show($"确定要删除方案「{name}」吗？\n此操作不可撤销。", "删除方案",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        try
        {
            var folderName = _selectedPlanFolder;
            File.Delete(path);
            AppLog.Info("Config", $"已删除方案 {name}");

            // 用全量索引挑下一个：不依赖 _selectedPlanFolder —— 根目录方案的 folder 是空串，
            // 按空 folder 拼路径会指到 TestConfig 根目录本身（下面删空文件夹就会误删整个方案库）。
            RefreshPlanFolders();
            RefreshSensorModelFiles();

            var all = PlanCatalog.List();
            if (all.Count > 0)
            {
                var next = all.FirstOrDefault(e => e.Folder == folderName) ?? all[0];
                if (File.Exists(next.Path))
                {
                    var plan = TestPlan.Load(next.Path);
                    SetPlan(plan);
                    _selectedPlanFolder = next.Folder;
                    _loadedPlanFolder = next.Folder;
                    _selectedSensorModelFile = next.Name;
                    _loadedSensorModelFile = next.Name;
                    _selectedPlanDisplay = next.Display;
                    OnPropertyChanged(nameof(SelectedPlanFolder));
                    OnPropertyChanged(nameof(SelectedSensorModelFile));
                    OnPropertyChanged(nameof(SelectedPlanDisplay));
                }
            }

            // 只有「子文件夹」才谈得上删空文件夹：根目录方案没有自己的文件夹可删。
            if (!string.IsNullOrWhiteSpace(folderName))
            {
                var folderPath = Path.Combine(AppPaths.TestConfigDir, folderName);
                var stillHasIni = Directory.Exists(folderPath)
                                  && Directory.GetFiles(folderPath, "*.ini").Length > 0;
                if (Directory.Exists(folderPath) && !stillHasIni)
                {
                    var removeFolder = AppDialog.Show(
                        $"方案「{folderName}」下已经没有型号了。\n要同时删除这个空文件夹吗？",
                        "删除方案", MessageBoxButton.YesNo, MessageBoxImage.Question);

                    if (removeFolder == MessageBoxResult.Yes)
                    {
                        Directory.Delete(folderPath, recursive: true);
                        AppLog.Info("Config", $"已删除空方案文件夹 {folderName}");
                        RefreshPlanFolders();
                        _selectedPlanFolder = "";
                        _loadedPlanFolder = "";
                        OnPropertyChanged(nameof(SelectedPlanFolder));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppDialog.Show($"删除失败：{ex.Message}", "删除方案", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UsePerformanceFlow()
    {
        Plan.TaskScript = "Run:PerformanceTest";
        OnPropertyChanged(nameof(TaskScript));
        BuildTaskSteps(Plan.TaskScript);
        AppLog.Info("Config", "已切换为完整性能测试流程 Run:PerformanceTest");
    }

    private void BulkEditPressurePoints()
    {
        // 2026-12-18：打开时把连续且同配置的压力点自动合并成一个区间行，
        // 不再把 30 个点铺成 30 行让人逐个改。
        var grouped = PressurePoints.Select((p, index) =>
        {
            var idxText = PointBatchParser.IndexFromName(p.Name, "P", index + 1);
            if (!int.TryParse(idxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) || idx <= 0)
                idx = index + 1;
            return (Index: idx,
                    Value: p.Value.ToString(CultureInfo.InvariantCulture),
                    Extra: PointBatchParser.PressureTypeToDisplay(p.PressureType));
        });
        var rows = BuildGroupedRows(grouped);
        if (rows.Count == 0)
            rows.Add(new Views.PointBatchRuleInput("1", "20", "0", PlanDefaultPressureTypeDisplay));

        var hint = "压力录入：每行一个连续编号区间（起始号 ~ 结束号），区间内共用同一配置。例：P1~P3 同为 0 → 起始号 1、结束号 3；P4~P6 同为 100 → 起始号 4、结束号 6。结束号留空表示单个点；压力类型可填表压、绝压、差压，留空用默认。";
        var dlg = new Views.PointBatchEditorWindow("批量录入压力点", "压力值", "压力类型", hint, rows, "P")
        {
            Owner = Application.Current.MainWindow
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var points = Core.Config.PointBatchParser.BuildPressurePoints(
                ToRows(dlg.ResultRules), Plan.DefaultPressureType).ToList();
            PressurePoints.Clear();
            foreach (var p in points) PressurePoints.Add(p);
            AppLog.Info("Config", $"批量录入压力点 {points.Count} 个");
        }
        catch (Exception ex)
        {
            AppDialog.Show(ex.Message, "压力点录入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BulkEditTempPoints()
    {
        // 打开时把连续且同温度/同保温分钟的点自动合并成区间行。
        var grouped = TempPoints.Select((t, index) =>
        {
            var idxText = PointBatchParser.IndexFromName(t.Name, "T", index + 1);
            if (!int.TryParse(idxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) || idx <= 0)
                idx = index + 1;
            return (Index: idx,
                    Value: t.Celsius.ToString(CultureInfo.InvariantCulture),
                    Extra: t.SoakMinutesText);
        });
        var rows = BuildGroupedRows(grouped);
        if (rows.Count == 0)
            rows.Add(new Views.PointBatchRuleInput("1", "20", "25", "120"));

        var hint = "温度录入：每行一个连续编号区间（起始号 ~ 结束号），区间内共用同一温度/保温时间。例：T1~T3 同为 25℃ → 起始号 1、结束号 3；T4~T7 同为 85℃ → 起始号 4、结束号 7。结束号留空表示单个点；保温分钟可留空。";
        var dlg = new Views.PointBatchEditorWindow("批量录入温度点", "温度 (°C)", "保温分钟", hint, rows, "T")
        {
            Owner = Application.Current.MainWindow
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var points = Core.Config.PointBatchParser.BuildTempPoints(ToRows(dlg.ResultRules)).ToList();
            TempPoints.Clear();
            foreach (var p in points) TempPoints.Add(p);
            AppLog.Info("Config", $"批量录入温度点 {points.Count} 个");
        }
        catch (Exception ex)
        {
            AppDialog.Show(ex.Message, "温度点录入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>把点位按「序号连续 + 数值相同 + 附加相同」合并成区间行。</summary>
    private static List<Views.PointBatchRuleInput> BuildGroupedRows(
        IEnumerable<(int Index, string Value, string Extra)> points)
    {
        var rows = new List<Views.PointBatchRuleInput>();
        var ordered = points.OrderBy(p => p.Index).ToList();
        if (ordered.Count == 0) return rows;

        var start = ordered[0].Index;
        var end = start;
        var value = ordered[0].Value;
        var extra = ordered[0].Extra;
        for (var i = 1; i < ordered.Count; i++)
        {
            var cur = ordered[i];
            if (cur.Index == end + 1 &&
                string.Equals(cur.Value, value, StringComparison.Ordinal) &&
                string.Equals(cur.Extra, extra, StringComparison.Ordinal))
            {
                end = cur.Index;
                continue;
            }

            rows.Add(new Views.PointBatchRuleInput(
                start.ToString(CultureInfo.InvariantCulture),
                end.ToString(CultureInfo.InvariantCulture),
                value,
                extra));
            start = end = cur.Index;
            value = cur.Value;
            extra = cur.Extra;
        }
        rows.Add(new Views.PointBatchRuleInput(
            start.ToString(CultureInfo.InvariantCulture),
            end.ToString(CultureInfo.InvariantCulture),
            value,
            extra));
        return rows;
    }

    private static IEnumerable<Core.Config.PointBatchRow> ToRows(
        IEnumerable<Views.PointBatchRuleInput> rules) =>
        rules.Select(r => new Core.Config.PointBatchRow(r.Start, r.End, r.Value, r.Extra));

    private void RefreshPressurePointRows()
    {
        if (PressurePoints.Count == 0) return;
        var rows = PressurePoints.ToList();
        PressurePoints.Clear();
        foreach (var row in rows) PressurePoints.Add(row);
    }

    private void RefreshPlanFolders()
    {
        PlanFolders.Clear();
        if (!Directory.Exists(AppPaths.TestConfigDir)) return;

        foreach (var dir in Directory.GetDirectories(AppPaths.TestConfigDir))
            PlanFolders.Add(Path.GetFileName(dir));

        // 单一「方案」下拉：扁平列出全部 ini（文件夹/型号 + 根目录方案）。
        _planEntries = PlanCatalog.List();
        AllPlans.Clear();
        foreach (var e in _planEntries) AllPlans.Add(e.Display);
    }

    /// <summary>启动时自动选中当前方案所在的文件夹和传感器型号。</summary>
    private void AutoSelectCurrentPlan()
    {
        // 先用扁平索引定位：能覆盖「根目录方案」这种情况 —— 按文件夹逐个找时，
        // 根目录方案的 folder 是空串，找不到就会误落到第一个文件夹，界面显示和实际方案对不上。
        var entry = PlanCatalog.Find(Plan);
        if (entry is not null)
        {
            _loadingPlan = true;
            _selectedPlanFolder = entry.Folder;
            _loadedPlanFolder = entry.Folder;
            _selectedSensorModelFile = entry.Name;
            _loadedSensorModelFile = entry.Name;
            _selectedPlanDisplay = entry.Display;
            RefreshSensorModelFiles();
            OnPropertyChanged(nameof(SelectedPlanFolder));
            OnPropertyChanged(nameof(SelectedSensorModelFile));
            OnPropertyChanged(nameof(SelectedPlanDisplay));
            _loadingPlan = false;
            return;
        }

        if (PlanFolders.Count == 0) return;

        // 索引里没有（方案文件还没落盘）：退回按文件夹猜一个
        var planName = Plan.Name;
        string? matchFolder = null;
        foreach (var folder in PlanFolders)
        {
            var path = Path.Combine(AppPaths.TestConfigDir, folder, planName + ".ini");
            if (File.Exists(path)) { matchFolder = folder; break; }
        }
        matchFolder ??= PlanFolders[0];

        _loadingPlan = true;
        _selectedPlanFolder = matchFolder;
        _loadedPlanFolder = matchFolder;
        OnPropertyChanged(nameof(SelectedPlanFolder));
        RefreshSensorModelFiles();

        // 选中型号
        if (SensorModelFiles.Contains(planName))
            _selectedSensorModelFile = planName;
        else if (SensorModelFiles.Count > 0)
            _selectedSensorModelFile = SensorModelFiles[0];
        _loadedSensorModelFile = _selectedSensorModelFile;
        OnPropertyChanged(nameof(SelectedSensorModelFile));

        // 单一方案下拉显示当前项
        var match = PlanCatalog.Find(Plan);
        _selectedPlanDisplay = match?.Display ?? Plan.Name;
        OnPropertyChanged(nameof(SelectedPlanDisplay));
        _loadingPlan = false;
    }

    private void RefreshSensorModelFiles()
    {
        SensorModelFiles.Clear();
        if (string.IsNullOrWhiteSpace(_selectedPlanFolder)) return;

        var folderPath = Path.Combine(AppPaths.TestConfigDir, _selectedPlanFolder);
        if (Directory.Exists(folderPath))
        {
            foreach (var file in Directory.GetFiles(folderPath, "*.ini"))
                SensorModelFiles.Add(Path.GetFileNameWithoutExtension(file));
        }
    }

    private void LoadPlanByFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(_selectedPlanFolder)) return;
        if (string.Equals(Plan.Name, fileName, StringComparison.OrdinalIgnoreCase)) return;

        var filePath = Path.Combine(AppPaths.TestConfigDir, _selectedPlanFolder, fileName + ".ini");
        if (!File.Exists(filePath)) return;

        var plan = TestPlan.Load(filePath);
        SetPlan(plan);
        _loadedPlanFolder = _selectedPlanFolder;
        _loadedSensorModelFile = fileName;
        AppLog.Info("Config", $"已切换到传感器型号 {fileName}");
    }

    private void SetPlan(TestPlan plan)
    {
        _loadingPlan = true;
        Plan = plan;
        _session.Plan = plan;
        _session.Context.Plan = plan;
        _selectedSensorModelFile = plan.Name;
        OnPropertyChanged(nameof(TaskScript));
        OnPropertyChanged(nameof(PressureUnitOptions));
        OnPropertyChanged(nameof(SelectedSensorModelFile));
        OnPropertyChanged(nameof(PlanDefaultPressureTypeDisplay));
        OnPropertyChanged(nameof(LeakCheckPressuresText));
        OnPropertyChanged(nameof(LeakCheckPrecisionText));
        OnPropertyChanged(nameof(LeakCheckPressuresHint));
        PressurePoints.Clear();
        foreach (var pp in plan.PressurePoints) PressurePoints.Add(pp);
        TempPoints.Clear();
        foreach (var tp in plan.TempPoints) TempPoints.Add(tp);
        SyncMetricsFromPlan();
        _loadingPlan = false;
    }

    /// <summary>
    /// 保存当前方案。返回 false = 被重名保护拦下，调用方应中止本次保存。
    /// 2026-12-09 修：以前改名撞上已存在的文件时，不报错也不提示，直接 Plan.Save 覆盖别人的方案。
    /// </summary>
    private bool SavePlan()
    {
        Plan.PressurePoints.Clear();
        foreach (var pp in PressurePoints) Plan.PressurePoints.Add(pp);
        Plan.TempPoints.Clear();
        foreach (var tp in TempPoints) Plan.TempPoints.Add(tp);
        SaveMetricsToPlan();

        var name = CleanPathName(string.IsNullOrWhiteSpace(Plan.Name) ? "plan" : Plan.Name);
        Plan.Name = name;
        Plan.SensorType = name;

        var folderName = _selectedPlanFolder;   // 空串 = TestConfig 根目录下的方案，保存时仍留在根目录
        Plan.FolderName = folderName;
        var folder = string.IsNullOrWhiteSpace(folderName)
            ? AppPaths.TestConfigDir
            : Path.Combine(AppPaths.TestConfigDir, folderName);
        Directory.CreateDirectory(folder);
        var oldName = string.IsNullOrWhiteSpace(_loadedSensorModelFile) ? name : _loadedSensorModelFile;
        var oldPath = Path.Combine(folder, oldName + ".ini");
        var path = Path.Combine(folder, name + ".ini");
        var renaming = !string.Equals(oldName, name, StringComparison.OrdinalIgnoreCase);

        if (renaming && File.Exists(path))
        {
            AppDialog.Show($"方案文件夹里已经有「{name}」了，换一个名称再保存。", "保存方案",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (renaming && File.Exists(oldPath))
            File.Move(oldPath, path);

        Plan.Save(path);
        RefreshPlanFolders();
        _selectedPlanFolder = folderName;
        _loadedPlanFolder = folderName;
        OnPropertyChanged(nameof(SelectedPlanFolder));
        RefreshSensorModelFiles();
        _selectedSensorModelFile = name;
        _loadedSensorModelFile = name;
        OnPropertyChanged(nameof(SelectedSensorModelFile));

        // 下拉同步到保存后的名字（改名后原来那一项已经不存在了）
        var entry = PlanCatalog.Find(Plan);
        if (entry is not null)
        {
            _selectedPlanDisplay = entry.Display;
            OnPropertyChanged(nameof(SelectedPlanDisplay));
        }

        AppLog.Info("Config", $"已保存方案 {name} 到 {path}");
        return true;
    }

    private void AddSlot()
    {
        if (Slots.Count >= SlotMax) return;
        SlotCount = Slots.Count + 1;
    }

    private static string CleanPathName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? "plan" : clean;
    }

    private void BatchGenerateSlots()
    {
        var dlg = new Views.SlotCountDialog
        {
            Owner = System.Windows.Application.Current.MainWindow,
            Count = Math.Max(Slots.Count, 1)
        };
        if (dlg.ShowDialog() != true) return;
        SlotCount = Math.Clamp(dlg.Count, 1, SlotMax);
    }

    private void ImportSlots()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "CSV 文件|*.csv",
            InitialDirectory = System.IO.Path.GetDirectoryName(AppPaths.SlotCsv)
        };
        if (dlg.ShowDialog() != true) return;
        var table = SlotTable.Load(dlg.FileName);
        Slots.Clear();
        foreach (var s in table.Entries) Slots.Add(s);
        _slotCount = Math.Clamp(Slots.Count, 1, SlotMax);
        OnPropertyChanged(nameof(SlotCount));
        OnPropertyChanged(nameof(PreviewCount));
        AppLog.Info("Config", $"已从 {dlg.FileName} 导入 {Slots.Count} 行工位");
    }

    private void ExportSlots()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV 文件|*.csv",
            InitialDirectory = System.IO.Path.GetDirectoryName(AppPaths.SlotCsv),
            FileName = "工位对应表.csv"
        };
        if (dlg.ShowDialog() != true) return;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(SlotTable.CsvHeader);
        foreach (var s in SlotLayoutHelper.TrimTrailingPlaceholders(Slots.ToList()))
            sb.AppendLine(SlotTable.FormatRow(s));
        File.WriteAllText(dlg.FileName, sb.ToString(), System.Text.Encoding.UTF8);
        AppLog.Info("Config", $"已导出 {Slots.Count} 行工位到 {dlg.FileName}");
    }

    private SlotLayoutOptions BuildSlotLayoutOptions() => CurrentSlotLayout.ToOptions();

    /// <summary>
    /// 写入布局参数并通知板卡映射。
    /// <paramref name="regenerate"/> 为 true 时顺带重建工位表（板卡容量 / 阀位这类
    /// 结构性参数用）；工位数量 / 起始编号 / 批次号这类**输入类**参数传 false ——
    /// 以前它们每敲一个字符就 RegenerateSlots，整张电子表格跟着重绘，
    /// 输入被打断、表格一直闪（老板反馈「输入编号表格自动刷新」）。
    /// 现在改成点「生成工位表」才应用。
    /// </summary>
    private bool SetSlotLayoutField<T>(ref T storage, T value, bool regenerate = true, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        var changed = SetField(ref storage, value, name);
        if (!changed) return false;

        NotifyBoardLayoutChanged();
        if (regenerate)
            RegenerateSlots();
        else
            StatusMessage = "参数已修改，点「生成工位表」应用到表格";
        return true;
    }

    private void NotifyBoardLayoutChanged()
    {
        OnPropertyChanged(nameof(BoardCount));
        OnPropertyChanged(nameof(LastBoard));
        OnPropertyChanged(nameof(LastBoardSlot));
        OnPropertyChanged(nameof(BoardMappingSummary));
    }

    private void ConfirmAndRegenerateSlots()
    {
        var result = AppDialog.Show(
            "刷新将根据当前参数重新生成工位表，已手动修改的序列号会尽量保留。\n\n确定要刷新吗？",
            "确认刷新",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question);
        if (result == System.Windows.MessageBoxResult.Yes)
            RegenerateSlots();
    }

    public void RegenerateSlots() => RegenerateSlotsCore(forceDmmChannels: false);

    /// <summary>按「工位范围」重建时强制走万用表通道推导（19 号 → 973-2 的 101）。</summary>
    public void RegenerateSlotsWithDmmChannels() => RegenerateSlotsCore(forceDmmChannels: true);

    private void RegenerateSlotsCore(bool forceDmmChannels)
    {
        // 批次号改了 → **整表序列号按新批次号重排**（现场：批次 100110-01 改完，
        // 所有工位都要变成 100110-01-01、100110-01-02 …，不能只改一部分）。
        //
        // 以前只重排「以上次批次号开头」的行，现场老数据混着好几种前缀
        // （100110-01-07 / 141001-01-11 / 261020_01#18），结果只刷了一部分 ——
        // 老板 2026-12-11 反馈「并没有全部序列号都刷新」。现在改批次号一律全表重排。
        var batchChanged = !string.IsNullOrEmpty(_serialBatchNo) &&
                           !string.Equals(_serialBatchNo, _batchNo, StringComparison.OrdinalIgnoreCase);

        // 序列号历史（按工位号）：现场同一块板会反复换「工位范围」跑
        // （19-25 → 全部 → 37-45 …），范围外的序列号不该被清掉，
        // 所以每张表生成前都把当前值并进历史，重建时按工位号回填。
        var preserved = SlotLayoutHelper.CollectSerialMap(Slots);
        if (batchChanged)
        {
            preserved.Clear();
            _serialHistory.Clear();
            AppLog.Info("Config", $"批次号 {_serialBatchNo} → {_batchNo}，整表序列号按新批次号重排");
        }

        foreach (var kv in preserved) _serialHistory[kv.Key] = kv.Value;
        var preservedAll = new Dictionary<string, string>(_serialHistory, StringComparer.OrdinalIgnoreCase);

        var preservedPositions = SlotLayoutHelper.CollectPositions(Slots);
        var generated = SlotLayoutHelper.Generate(BuildSlotLayoutOptions());

        // 万用表自动测试：通道/设备必须按工位号推导（工位 19 → 973-2 的 101），
        // 不能从起始通道一路递增 —— 否则工位表显示 119，现场会以为接错设备。
        // 只在「明确是万用表模式」或「用户按工位范围套用」时生效，
        // 电路板模式的 DAC 通道列不受影响。
        if (forceDmmChannels || IsDmmAutoTestMode)
            generated = SlotLayoutHelper.ApplyDmmAutoTestChannels(generated);

        SlotLayoutHelper.ApplyPreservedSerials(generated, preservedAll);
        SlotLayoutHelper.ApplyPreservedPositions(generated, preservedPositions);

        Slots.Clear();
        foreach (var s in generated) Slots.Add(s);
        OnPropertyChanged(nameof(PreviewCount));
        NotifyDmmUnitInfo();   // 973 台数需求随工位数变化

        // 记下这次表里的序列号（含新自动编号的），下次换范围能回填
        foreach (var s in Slots)
            if (!string.IsNullOrWhiteSpace(s.SerialNo)) _serialHistory[s.Slot] = s.SerialNo;
        SaveSerialHistory();
        _serialBatchNo = _batchNo;   // 本次用的批次号，下次判断「批次号变了没有」

        // 重建后立刻落盘并同步到会话 —— 否则现场「工位表显示 54 个，跑测试还是 10 个」。
        // 启动期（_slotPersistReady=false）不写，避免把 ini 原样覆盖一遍。
        if (!_slotPersistReady) return;
        try
        {
            SaveSlotLayoutToIni();
            SaveSlotsToDefaultCsv();
            _settingIni.Save(AppPaths.SettingIni);
            AppLog.Info("Config", $"工位表已保存：{Slots.Count} 个工位（{_slotCount} 设定）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Config", $"工位表自动保存失败: {ex.Message}");
        }
    }

    private void LoadSlotLayoutFromIni()
    {
        (_slotCount, _batchNo, _startIndex, _startBoard, _startBoardSlot,
         _boardSlotCapacity, _startValve, _fixtureSlotCapacity, _fixtureCount,
         _startChannel, _startSerial, _autoNumber) =
            CurrentSlotLayout.PatchedFromIni(_settingIni, SlotMax);
    }

    private void SaveSlotLayoutToIni()
    {
        CurrentSlotLayout.SaveToIni(_settingIni);
        _settingIni.Set("Slots", "LastPlan", Plan.Name);
        _settingIni.Set("Slots", "LastPlanFolder", _selectedPlanFolder);
        // 记住这次生成用的批次号：下次改批次号时靠它判断「要不要全表重排」
        _settingIni.Set("Slots", "SerialBatchNo", _serialBatchNo);
    }

    private void LoadDeviceSettings()
    {
        var dac = _session.Station.Get(DeviceKind.Dac);
        DaqPort = _settingIni.Get("Device.Dac", "Address", dac?.Address ?? DaqPort);
        DaqBaud = _settingIni.Get("Device.Dac", "Baud", (dac?.Baud ?? 9600).ToString());
        DaqDataBits = _settingIni.Get("Device.Dac", "DataBits", (dac?.DataBits ?? 8).ToString());
        DaqParity = NormalizeParity(_settingIni.Get("Device.Dac", "Parity", dac?.Parity ?? "None"));
        DaqStopBits = _settingIni.Get("Device.Dac", "StopBits", dac?.StopBits ?? "1");

        var oven = _session.Station.Get(DeviceKind.Oven);
        OvenPort = _settingIni.Get("Device.Oven", "Address", oven?.Address ?? OvenPort);
        OvenBaud = _settingIni.Get("Device.Oven", "Baud", (oven?.Baud ?? 19200).ToString());
        OvenDataBits = _settingIni.Get("Device.Oven", "DataBits", (oven?.DataBits ?? 8).ToString());
        OvenParity = NormalizeParity(_settingIni.Get("Device.Oven", "Parity", oven?.Parity ?? "None"));
        OvenStopBits = _settingIni.Get("Device.Oven", "StopBits", oven?.StopBits ?? "1");

        var pressure = _session.Station.Get(DeviceKind.Pressure);
        PressureModelName = _settingIni.Get("Device.Pressure", "Model", pressure?.Model ?? PressureModelName);
        var pressureAddressRaw = _settingIni.Get("Device.Pressure", "Address", pressure?.Address ?? "");
        if (IsGpibAddress(pressureAddressRaw))
        {
            (var pressurePort, var pressureAddress) = GpibResource.Parse(pressureAddressRaw);
            PressureGpibPort = pressurePort;
            PressureGpibAddress = pressureAddress;
        }
        else
        {
            // USB 接法（USB0::0x2A8D::…）：本页的「GPIB 端口 + 地址」不适用，留空，
            // 避免显示一个 0/0 让人以为配错了。改 USB 地址请到「设备」页。
            PressureGpibPort = "";
            PressureGpibAddress = "";
        }

        var dmm = _session.Station.Get(DeviceKind.Dmm);
        DmmModelName = _settingIni.Get("Device.Dmm", "Model", dmm?.Model ?? DmmModelName);
        var dmmAddressRaw = _settingIni.Get("Device.Dmm", "Address", dmm?.Address ?? "");
        if (IsGpibAddress(dmmAddressRaw))
        {
            (var tempPort, var tempAddress) = GpibResource.Parse(dmmAddressRaw);
            TempGpibPort = tempPort;
            TempGpibAddress = tempAddress;
        }
        else
        {
            TempGpibPort = "";
            TempGpibAddress = "";
        }
    }

    /// <summary>空地址或 GPIB 地址才算「能用 GPIB 端口+地址拼装表示」。</summary>
    private static bool IsGpibAddress(string? address) =>
        string.IsNullOrWhiteSpace(address)
        || address.StartsWith("GPIB", StringComparison.OrdinalIgnoreCase);

    private void RefreshComPorts()
    {
        var ports = System.IO.Ports.SerialPort.GetPortNames()
            .Distinct()
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ComPorts.Clear();
        foreach (var port in ports) ComPorts.Add(port);
        if (ComPorts.Count == 0) ComPorts.Add("(�޿��ô�??");
        if (!ComPorts.Contains(DaqPort)) DaqPort = ComPorts[0];
        if (!ComPorts.Contains(OvenPort)) OvenPort = ComPorts.Count > 1 ? ComPorts[1] : ComPorts[0];
    }

    private void BuildParameterSettings()
    {
        SwitchUnitCards.Clear();
        ValveSettings.Clear();
        TempSensorSettings.Clear();
        DelaySettings.Clear();
        PressureCommandSettings.Clear();

        for (var i = 1; i <= 16; i++)
            SwitchUnitCards.Add(new SettingPairVm($"卡{i}", LoadSetting(SwitchUnitSection, $"Card{i}", (300 + i).ToString()), CardChannels, section: SwitchUnitSection, key: $"Card{i}"));

        ValveSettings.Add(NewValveSetting("总阀", "MasterValve", "101"));
        for (var i = 1; i <= 8; i++)
            ValveSettings.Add(NewValveSetting($"阀门{i}", $"Valve{i}", (101 + i).ToString()));

        for (var i = 1; i <= 4; i++)
            TempSensorSettings.Add(new SettingPairVm($"温度传感器{i}", LoadSetting(TempSensorSection, $"Sensor{i}", (200 + i).ToString()), TempChannels, section: TempSensorSection, key: $"Sensor{i}"));

        DelaySettings.Add(new SettingPairVm("加压后等待时间", LoadSetting(DelaySection, "PressureAfterMs", "60000"), null, "毫秒(ms)", DelaySection, "PressureAfterMs"));
        DelaySettings.Add(new SettingPairVm("探漏等待时间", LoadSetting(DelaySection, "LeakWaitMs", "500"), null, "毫秒(ms)", DelaySection, "LeakWaitMs"));
        DelaySettings.Add(new SettingPairVm("探漏泄漏率观测时间", LoadSetting(DelaySection, "LeakCheckSec", "60000"), null, "毫秒(ms)", DelaySection, "LeakCheckSec"));
        DelaySettings.Add(new SettingPairVm("泄压等待时间", LoadSetting(DelaySection, "VentWaitMs", "120000"), null, "毫秒(ms)", DelaySection, "VentWaitMs"));
        DelaySettings.Add(new SettingPairVm("Usig采集延迟", LoadSetting(DelaySection, "UsigDelayMs", "300"), null, "毫秒(ms)", DelaySection, "UsigDelayMs"));
        DelaySettings.Add(new SettingPairVm("UT采集延迟", LoadSetting(DelaySection, "UtDelayMs", "300"), null, "毫秒(ms)", DelaySection, "UtDelayMs"));
        DelaySettings.Add(new SettingPairVm("Usource采集延迟", LoadSetting(DelaySection, "UsourceDelayMs", "300"), null, "毫秒(ms)", DelaySection, "UsourceDelayMs"));
        DelaySettings.Add(new SettingPairVm("Isource采集延迟", LoadSetting(DelaySection, "IsourceDelayMs", "300"), null, "毫秒(ms)", DelaySection, "IsourceDelayMs"));
        DelaySettings.Add(new SettingPairVm("继电器阀门等待时间", LoadSetting(DelaySection, "ValveSwitchMs", "500"), null, "毫秒(ms)", DelaySection, "ValveSwitchMs"));
        DelaySettings.Add(new SettingPairVm("压力稳定连续采样次数", LoadSetting(DelaySection, "PressureStableSamples", "5"), null, "次", DelaySection, "PressureStableSamples"));
        DelaySettings.Add(new SettingPairVm("压力稳定采样间隔", LoadSetting(DelaySection, "PressureStableSampleMs", "500"), null, "毫秒(ms)", DelaySection, "PressureStableSampleMs"));
        DelaySettings.Add(new SettingPairVm("压力稳定超时时间", LoadSetting(DelaySection, "PressureStableTimeoutMs", "120000"), null, "毫秒(ms)", DelaySection, "PressureStableTimeoutMs"));
        DelaySettings.Add(new SettingPairVm("压力自动重稳压次数", LoadSetting(DelaySection, "PressureStabilityRetryCount", "3"), null, "次", DelaySection, "PressureStabilityRetryCount"));
        DelaySettings.Add(new SettingPairVm("阀组采集失败重试次数", LoadSetting(DelaySection, "PressureGroupRetryCount", "2"), null, "次", DelaySection, "PressureGroupRetryCount"));
        DelaySettings.Add(new SettingPairVm("采集过程压力监测间隔", LoadSetting(DelaySection, "PressureMonitorIntervalMs", "1000"), null, "毫秒(ms)", DelaySection, "PressureMonitorIntervalMs"));
        DelaySettings.Add(new SettingPairVm("每隔多少工位监测压力", LoadSetting(DelaySection, "PressureMonitorEverySlots", "4"), null, "工位", DelaySection, "PressureMonitorEverySlots"));
        DelaySettings.Add(new SettingPairVm("压力波动允许差值", LoadSetting(DelaySection, "PressureStabilityTolerance", "0.01"), null, "压力单位", DelaySection, "PressureStabilityTolerance"));
        DelaySettings.Add(new SettingPairVm("重稳压前等待时间", LoadSetting(DelaySection, "PressureRecoveryWaitMs", "1000"), null, "毫秒(ms)", DelaySection, "PressureRecoveryWaitMs"));
        DelaySettings.Add(new SettingPairVm("设定温度等待时间", LoadSetting(DelaySection, "SetTempMs", "10000"), null, "毫秒(ms)", DelaySection, "SetTempMs"));
        DelaySettings.Add(new SettingPairVm("保温时间", LoadSetting(DelaySection, "SoakMinutes", "120"), null, "分钟(min)", DelaySection, "SoakMinutes"));
        DelaySettings.Add(new SettingPairVm("零点校验等待时间", LoadSetting(DelaySection, "ZeroCheckMs", "0"), null, "毫秒(ms)", DelaySection, "ZeroCheckMs"));
    }

    private void LoadPressureCommandSettings()
    {
        PressureCommandSettings.Clear();
        if (string.IsNullOrWhiteSpace(PressureModelName)) return;

        foreach (var (label, key) in new[]
        {
            ("Open", "Open"),
            ("Machine Type", "Machine Type"),
            ("UpperLimit", "UpperLimit"),
            ("SetPressure", "SetPressure"),
            ("Vent", "Vent"),
            ("ZeroCheck", "ZeroCheck"),
            ("ReadPressure", "ReadPressure"),
            ("SetMeasure", "SetMeasure"),
            ("SelfTest", "SelfTest"),
            ("ReadStatus", "ReadStatus"),
            ("SetAbs", "SetAbs"),
            ("SetGaug", "SetGaug"),
            ("SetDiff", "SetDiff"),
        })
        {
            var command = _commands.Raw(PressureModelName, key);
            if (string.IsNullOrWhiteSpace(command) && key == "UpperLimit")
                command = _commands.Raw(PressureModelName, "UpperLimt");
            PressureCommandSettings.Add(new($"{label} 发送指令", command));
        }
    }

    /// <summary>内置默认压力指令行。构造流程中会被随后的 LoadPressureCommandSettings 重填覆盖，
    /// 仅在 ReloadSettings（重载参数，不重读模型指令配置）后作为最终展示内容使用。</summary>
    private void LoadDefaultPressureCommands()
    {
        PressureCommandSettings.Clear();
        PressureCommandSettings.Add(new("判断型号", "7250"));
        PressureCommandSettings.Add(new("Open发送指令", "*RST;*IDN?"));
        PressureCommandSettings.Add(new("MachineType发送指令", "*IDN?"));
        PressureCommandSettings.Add(new("UpperLimit发送指令", "CALC:LIM:UPP?"));
        PressureCommandSettings.Add(new("SetPressure发送指令", "*CLS;UNIT {0};PRES {1};TOL {2};OUTP:MC"));
        PressureCommandSettings.Add(new("Vent发送指令", "*CLS;OUTP:MODE VENT"));
        PressureCommandSettings.Add(new("ZeroCheck发送指令", "*CLS;CAL:ZERO:INIT;CAL:ZERO:RUN"));
        PressureCommandSettings.Add(new("ReadPressure发送指令", "*CLS;MEAS?"));
        PressureCommandSettings.Add(new("SetMeasure发送指令", "*CLS;OUTP:MODE MEAS"));
        PressureCommandSettings.Add(new("SelfTest发送指令", "*TST?"));
        PressureCommandSettings.Add(new("ReadStatus发送指令", "*CLS;STAT:OPER:COND?"));
        PressureCommandSettings.Add(new("SetAbs发送指令", "*CLS;SENSE:MODE ABS"));
        PressureCommandSettings.Add(new("SetGaug发送指令", "*CLS;SENSE:MODE GAUG"));
        PressureCommandSettings.Add(new("SetDiff发送指令", "*CLS;SENSE:MODE DIFF"));
    }

    private string LoadSetting(string section, string key, string fallback) =>
        _settingIni.Get(section, key, fallback);

    /// <summary>阀门配置行：通道 + 接线极性（反相）。现场各阀接线不统一，必须逐个可调。</summary>
    private SettingPairVm NewValveSetting(string name, string key, string fallbackAddress) =>
        new(name,
            LoadSetting(ValveSection, key, fallbackAddress),
            ValveChannels,
            section: ValveSection,
            key: key,
            supportsInvert: true)
        {
            Invert = ValveRelay.ReadInvert(_settingIni, key),
        };

    // ─── 阀门状态：配置页直接验证反相效果 ───────────────────────────────────
    // 勾完「反相」不用切到手动调试页：这里点一下阀门徽标就按当前极性真实开关一次继电器，
    // 看现场阀的实际动作是否跟界面显示一致，接反了一眼就能发现。

    private bool _valveBusy;

    /// <summary>按当前反相设置真实开关一个阀门（再点一次反向）。</summary>
    private async Task ToggleValveAsync(SettingPairVm valve)
    {
        if (_valveBusy) return;

        var address = (valve.Value ?? "").Trim();
        if (string.IsNullOrWhiteSpace(address) || address == "-")
        {
            AppDialog.Show("该阀通道地址为空，先在左侧选好通道。", valve.Name,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var relay = new ValveRelay(valve.Key, address, valve.Invert);
        var on = !valve.IsValveOn;   // 未读取或当前关 → 开；当前开 → 关

        _valveBusy = true;
        try
        {
            if (_session.Dmm.State != ConnectionState.Connected)
                await _session.Dmm.OpenAsync();

            if (on) await relay.OpenAsync(_session.Dmm);
            else await relay.CloseAsync(_session.Dmm);

            valve.ValveIsOn = on;
            AppLog.Info("Config", $"{valve.Name}({address}) → {(on ? "开" : "关")} [{relay.CommandFor(on)}]");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Config", $"阀门 {valve.Name}({address}) 操作失败: {ex.Message}");
            AppDialog.Show("阀门操作失败：" + ex.Message, valve.Name,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _valveBusy = false;
        }
    }

    /// <summary>读继电器实际状态，按各阀反相设置换算成逻辑开/关，回填状态面板。</summary>
    private async Task RefreshValveStatesAsync()
    {
        var targets = ValveSettings.Where(v => v.SupportsInvert).ToList();
        try
        {
            if (_session.Dmm.State != ConnectionState.Connected)
                await _session.Dmm.OpenAsync();

            foreach (var valve in targets)
            {
                var address = (valve.Value ?? "").Trim();
                if (string.IsNullOrWhiteSpace(address) || address == "-")
                {
                    valve.ValveIsOn = null;
                    continue;
                }

                var relay = new ValveRelay(valve.Key, address, valve.Invert);
                var relayClosed = await _session.Dmm.QueryRelayStateAsync(address);
                valve.ValveIsOn = relay.ToValveOpen(relayClosed);
            }

            AppLog.Info("Config", $"阀门状态刷新完成（{targets.Count} 路）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Config", $"刷新阀门状态失败: {ex.Message}");
            AppDialog.Show("刷新阀门状态失败：" + ex.Message, "阀门状态",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveSettings()
    {
        SaveDeviceProfiles();
        SaveAppSettings();

        // 指令页编辑的模板写回 setting/Command.ini
        // （压力指令页已并入「指令 → 设备类型：压力控制器」，不再另存一份旧值覆盖）
        foreach (var m in ModelCommands)
            foreach (var t in m.Templates)
                _session.Commands.SetCommand(m.Model, t.Action, t.Template ?? "");
        SaveCommandIni();
        SavePairs(SwitchUnitCards);
        SavePairs(ValveSettings);
        SavePairs(TempSensorSettings);
        SavePairs(DelaySettings);
        // 设备页的编辑（含 DAQ973A 台数与各台地址）必须先落进 ini，再走下面的重建。
        DeviceConfig.Save(_settingIni);
        // 「站点标识」住在 SettingsViewModel 里，但字段在「配置 → 系统设置」页上。
        // 底部「保存」必须一并写进同一份 Setting.ini，否则改完站点点保存会没生效。
        Settings?.PersistStation();
        _settingIni.Save(AppPaths.SettingIni);
        _session.Context.Settings = _settingIni;
        ApplyDeviceProfilesToSession();
        // 方案存不下（改名撞名）就整体中止，避免用户以为都存好了。
        if (!SavePlan()) return;
        SaveSlotLayoutToIni();
        SaveSlotsToDefaultCsv();
        AppPreferences.PruneOldLogs(_settingIni);
        AppLog.Info("Config", $"已保存所有配置到 {AppPaths.SettingIni}");
    }

    /// <summary>
    /// 把设备配置同步进会话并重建设备。逻辑已收口到 <see cref="TestSession.ReloadStation"/>
    /// —— 配置页与偏好设置页保存设备配置都必须走它，否则改了地址会话内不生效。
    /// </summary>
    private void ApplyDeviceProfilesToSession() => _session.ReloadStation(_settingIni);

    private void ReloadSettings()
    {
        _settingIni = File.Exists(AppPaths.SettingIni)
            ? IniFile.Load(AppPaths.SettingIni)
            : new IniFile();
        // 重载后换掉会话持有的那份，偏好设置页保存时才会写到同一份上。
        _session.Context.Settings = _settingIni;
        LoadDeviceSettings();
        LoadAppSettings();
        BuildParameterSettings();
        LoadDefaultPressureCommands();
        AppLog.Info("Config", $"已从 {AppPaths.SettingIni} 重载参数设置");
    }

    private void LoadAppSettings()
    {
        _selectedTheme = ThemeHelper.ToDisplayName(AppPreferences.Theme(_settingIni));
        OnPropertyChanged(nameof(SelectedTheme));
        LogRetainDays = AppPreferences.LogRetainDays(_settingIni);
        AutoLoadLastPlan = AppPreferences.AutoLoadLastPlan(_settingIni);
        AutoExportCsv = AppPreferences.AutoExportCsv(_settingIni);
        _selectedOutputFormat = TemplatePerformanceExporter.ResolveOutputFormat(_settingIni) == ReportOutputFormat.WithUt
            ? WithUtOutputFormatLabel
            : StandardOutputFormatLabel;
        OnPropertyChanged(nameof(SelectedOutputFormat));
        OnPropertyChanged(nameof(SelectedOutputFormatMode));
        OnPropertyChanged(nameof(SelectedOutputFormatHint));
        SaveCheckpointOnAbort = AppPreferences.SaveCheckpointOnAbort(_settingIni);
        FallbackSimOnDisconnect = AppPreferences.FallbackSimOnDisconnect(_settingIni);
        ShowLongTermTest = _settingIni.Get("App", "ShowLongTermTest", "0") == "1";
        ShowQuickTest = _settingIni.Get("App", "ShowQuickTest", "0") == "1";
        ShowBurstTest = _settingIni.Get("App", "ShowBurstTest", "0") == "1";
        ShowManualTest = _settingIni.Get("App", "ShowManualTest", "0") == "1";
        _blockSystemUpdate = AppPreferences.BlockSystemUpdate(_settingIni);
        RefreshSystemUpdateStatus();
    }

    private void SaveAppSettings()
    {
        AppPreferences.Set(_settingIni, "Theme", ThemeHelper.FromDisplayName(SelectedTheme));
        AppPreferences.Set(_settingIni, "LogRetainDays", LogRetainDays.ToString(CultureInfo.InvariantCulture));
        AppPreferences.SetBool(_settingIni, "AutoLoadLastPlan", AutoLoadLastPlan);
        AppPreferences.SetBool(_settingIni, "AutoExportCsv", AutoExportCsv);
        _settingIni.Set("Report", "OutputFormat",
            TemplatePerformanceExporter.OutputFormatKey(SelectedOutputFormatMode));
        AppPreferences.SetBool(_settingIni, "SaveCheckpointOnAbort", SaveCheckpointOnAbort);
        AppPreferences.SetBool(_settingIni, "FallbackSimOnDisconnect", FallbackSimOnDisconnect);
        AppPreferences.SetBool(_settingIni, "ShowLongTermTest", ShowLongTermTest);
        AppPreferences.SetBool(_settingIni, "ShowQuickTest", ShowQuickTest);
        AppPreferences.SetBool(_settingIni, "ShowBurstTest", ShowBurstTest);
        AppPreferences.SetBool(_settingIni, "ShowManualTest", ShowManualTest);
        AppPreferences.SetBool(_settingIni, "BlockSystemUpdate", BlockSystemUpdate);
        AppPreferences.Set(_settingIni, "LastPlan", Plan.Name);
        AppPreferences.Set(_settingIni, "LastPlanFolder", _selectedPlanFolder);
    }

    private void SyncMetricsFromPlan()
    {
        foreach (var m in Metrics)
        {
            m.Enabled = Plan.IsMetricEnabled(m.Code);
            m.BindSpec(Plan.Specs[m.Code]);
        }
    }

    private void SaveMetricsToPlan()
    {
        Plan.EnabledMetrics.Clear();
        foreach (var m in Metrics)
            Plan.EnabledMetrics[m.Code] = m.Enabled;
    }

    /// <summary>
    /// 工位表在界面上被直接编辑（改序列号 / 批量粘贴）后调用：只落盘工位表，不碰其它配置。
    /// 不落盘的话关掉程序就白改了，现场也不会有人记得再点一次保存。
    /// </summary>
    public void PersistSlotsAfterEdit()
    {
        try
        {
            SaveSlotsToDefaultCsv();
            SaveSlotLayoutToIni();
            _settingIni.Save(AppPaths.SettingIni);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Config", $"工位表编辑后保存失败: {ex.Message}");
        }
    }

    private void SaveSlotsToDefaultCsv()
    {
        try
        {
            // 严格按用户设定的工位数量裁剪：防止残留的旧序列号行（真序列号不会被
            // TrimTrailingPlaceholders 识别为占位）让实际运行工位比设定的多。
            var list = SlotLayoutHelper.TrimTrailingPlaceholders(Slots.ToList())
                .Take(Math.Clamp(_slotCount, 1, MaxSlotCountFromStart))
                .ToList();
            var table = new SlotTable(list);
            table.Save(AppPaths.SlotCsv);
            _session.ApplyRunConfig(Plan, table);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Config", $"保存工位表失败: {ex.Message}");
        }
    }

    private void SavePairs(IEnumerable<SettingPairVm> settings)
    {
        foreach (var setting in settings)
        {
            if (string.IsNullOrWhiteSpace(setting.Section) || string.IsNullOrWhiteSpace(setting.Key)) continue;
            _settingIni.Set(setting.Section, setting.Key, setting.Value);
            if (setting.SupportsInvert)
                _settingIni.Set(setting.Section, ValveRelay.InvertKeyFor(setting.Key), setting.Invert.ToString());
        }
    }

    private void SaveDeviceProfiles()
    {
        _settingIni.Set("Device.Dac", "Address", DaqPort);
        _settingIni.Set("Device.Dac", "Baud", DaqBaud);
        _settingIni.Set("Device.Dac", "DataBits", DaqDataBits);
        _settingIni.Set("Device.Dac", "Parity", DaqParity);
        _settingIni.Set("Device.Dac", "StopBits", DaqStopBits);

        _settingIni.Set("Device.Oven", "Address", OvenPort);
        _settingIni.Set("Device.Oven", "Baud", OvenBaud);
        _settingIni.Set("Device.Oven", "DataBits", OvenDataBits);
        _settingIni.Set("Device.Oven", "Parity", OvenParity);
        _settingIni.Set("Device.Oven", "StopBits", OvenStopBits);

        _settingIni.Set("Device.Pressure", "Model", PressureModelName);
        _settingIni.Set("Device.Pressure", "Address",
            KeepNonGpibOrBuild("Device.Pressure", PressureGpibPort, PressureGpibAddress));
        _settingIni.Set("Device.Dmm", "Model", DmmModelName);
        _settingIni.Set("Device.Dmm", "Address",
            KeepNonGpibOrBuild("Device.Dmm", TempGpibPort, TempGpibAddress));
    }

    /// <summary>
    /// 本页（接口设置 / 温度采集）只能拼 GPIB 地址。ini 里已经是 USB 等其它 VISA 资源串时，
    /// 整串保留 —— 否则一次保存就会把 <c>USB0::0x2A8D::…::INSTR</c> 冲成 <c>GPIB0::?::INSTR</c>，
    /// 现场表现为「配好了却连不上」，且很难看出是哪一步改坏的。
    /// </summary>
    private string KeepNonGpibOrBuild(string section, string port, string address)
    {
        var existing = _settingIni.Get(section, "Address", "");
        if (!IsGpibAddress(existing) && !string.IsNullOrWhiteSpace(existing))
            return existing;
        return GpibResource.Build(port, address);
    }

    private static string NormalizeParity(string value) =>
        value.Equals("N", StringComparison.OrdinalIgnoreCase) ? "None" : value;

    private static string BuildGpibAddress(string port, string address) => GpibResource.Build(port, address);

    /// <summary>
    /// 每种设备类型的标准指令动作集（决定编辑器列出哪些行）。
    /// 型号列表本身以 Command.ini 为准，这里只提供「某个类型该有哪些指令」。
    /// </summary>
    private static readonly (string Kind, string[] Actions)[] KindActionMap =
    {
        ("压力控制器", new[] { "Open", "MachineType", "UpperLimit", "SetPressure", "Vent", "SetAbs",
                              "ZeroCheck", "ReadPressure", "SetMeasure", "SelfTest", "ReadStatus", "SetGaug", "SetDiff" }),
        ("烘箱",       new[] { "Open", "Set", "Read", "Stop", "SelfTest" }),
        ("数字万用表", new[] { "Open", "Close", "SetVol", "SetRes", "ReadValue", "SelfTest" }),
        ("采集卡",     new[] { "Open", "Usig", "Usource", "Isource", "UT", "SelfTest" }),
        ("通道/板卡",  new[] { "Open", "Close", "SelfTest" }),
    };

    /// <summary>老 Command.ini 没有 __Kind 键时的型号 → 设备类型推断表。</summary>
    private static readonly Dictionary<string, string> KnownModelKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FLUKE-7250"] = "压力控制器", ["FLUKE-6270"] = "压力控制器", ["FLUKE-6270A"] = "压力控制器",
        ["WIKA-CPC8000"] = "压力控制器", ["WIKA-CPC6050"] = "压力控制器", ["ConST-820"] = "压力控制器",
        ["DRUCK-PACE5000"] = "压力控制器", ["DRUCK-PACE6000"] = "压力控制器", ["SIDAUMC1000"] = "压力控制器",
        ["GWSEBWT1670"] = "烘箱", ["GWNMC2000"] = "烘箱",
        ["Keysight-34970A"] = "数字万用表", ["Keysight 34970A"] = "数字万用表",
        ["Keysight-DAQ970A"] = "数字万用表", ["Keysight-DAQ973A"] = "数字万用表",
        ["Keysight DAQ973A"] = "数字万用表", ["Keysight-34461"] = "数字万用表",
        ["M30-DAC"] = "采集卡", ["采集卡"] = "采集卡",
        ["Board"] = "通道/板卡", ["ADCMT-6146"] = "通道/板卡",
    };

    /// <summary>
    /// 型号列表**以 Command.ini 为唯一数据源**：一个节 = 一个型号，
    /// 类型取 节内 __Kind 键 → 内置推断表 → 是否含压力指令，都判不出则跳过。
    /// 这样「新增 / 删除型号」才能真实生效（此前的固定脚手架写法删了会自己回来）。
    /// </summary>
    private void BuildModelCommands(CommandDictionary commands)
    {
        ModelCommands.Clear();
        CommandDeviceKinds.Clear();
        CommandModels.Clear();
        SelectedModelCommand = null;

        foreach (var model in commands.Models.OrderBy(m => m, StringComparer.OrdinalIgnoreCase))
        {
            var kind = ResolveModelKind(commands, model);
            if (kind.Length == 0) continue;

            var vm = new ModelCommandsVm { Kind = kind, Model = model };
            foreach (var action in ActionsForKind(kind))
            {
                var tpl = commands.Render(model, action) is { Length: > 0 } t ? t : "";
                vm.Templates.Add(new CommandTemplateVm { Action = action, Template = tpl });
            }
            ModelCommands.Add(vm);
        }

        foreach (var kind in ModelCommands.Select(x => x.Kind).Distinct().OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            CommandDeviceKinds.Add(kind);

        SelectedCommandDeviceKind = CommandDeviceKinds.FirstOrDefault() ?? "";
    }

    private static string ResolveModelKind(CommandDictionary commands, string model)
    {
        var declared = commands.KindOf(model);
        if (!string.IsNullOrWhiteSpace(declared)) return declared.Trim();
        if (KnownModelKinds.TryGetValue(model, out var known)) return known;
        if (commands.Has(model, "SetPressure") || commands.Has(model, "ReadPressure")) return "压力控制器";
        return "";
    }

    private static string[] ActionsForKind(string kind)
    {
        foreach (var (k, actions) in KindActionMap)
            if (string.Equals(k, kind, StringComparison.OrdinalIgnoreCase)) return actions;
        return new[] { "Open", "Close", "SelfTest" };
    }

    // ─── 型号增删：直接维护 setting/Command.ini ────────────────────────────

    private void SaveCommandIni()
    {
        try
        {
            _session.Commands.Save(AppPaths.CommandIni);
        }
        catch (Exception ex)
        {
            AppDialog.Show("写入 Command.ini 失败：" + ex.Message, "保存",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void AddCommandModel()
    {
        var kind = SelectedCommandDeviceKind;
        if (string.IsNullOrWhiteSpace(kind))
        {
            AppDialog.Show("请先选择设备类型。", "新增设备型号", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var name = TextInputDialog.Prompt("新增设备型号", $"为「{kind}」新增一个型号，名称：",
            "", "以当前选中型号的指令为模板复制一份，新增后可直接编辑。");
        if (name is null) return;

        if (_session.Commands.HasModel(name))
        {
            AppDialog.Show($"型号「{name}」已存在。", "新增设备型号", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var template = new List<KeyValuePair<string, string>>();
        if (SelectedModelCommand is { } src && src.Templates.Count > 0)
            template.AddRange(src.Templates.Select(t => new KeyValuePair<string, string>(t.Action, t.Template ?? "")));
        else
            template.AddRange(ActionsForKind(kind).Select(a => new KeyValuePair<string, string>(a, "")));

        _session.Commands.AddModel(name, kind, template);
        SaveCommandIni();

        BuildModelCommands(_session.Commands);
        SelectedCommandDeviceKind = kind;
        SelectedModelCommand = CommandModels.FirstOrDefault(x => x.Model.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private void DeleteCommandModel()
    {
        if (SelectedModelCommand is not { } cur)
        {
            AppDialog.Show("请先选择要删除的型号。", "删除设备型号", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (AppDialog.Show(
                $"确定从 Command.ini 删除型号「{cur.Model}」？\n该型号下的全部指令模板会一并删除，且不可撤销。",
                "删除设备型号", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        var kind = SelectedCommandDeviceKind;
        _session.Commands.RemoveModel(cur.Model);
        SaveCommandIni();

        BuildModelCommands(_session.Commands);
        SelectedCommandDeviceKind = kind;
    }

    private void AddPressureModel()
    {
        var name = TextInputDialog.Prompt("新增压力控制器型号", "型号名称：", "",
            "以当前型号的指令为模板复制一份，新增后可直接编辑。");
        if (name is null) return;

        if (_session.Commands.HasModel(name))
        {
            AppDialog.Show($"型号「{name}」已存在。", "新增压力控制器型号", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var template = PressureCommandSettings
            .Select(s => new KeyValuePair<string, string>(s.Name, s.Command))
            .ToList();
        if (template.Count == 0)
            template.AddRange(ActionsForKind("压力控制器").Select(a => new KeyValuePair<string, string>(a, "")));

        _session.Commands.AddModel(name, "压力控制器", template);
        SaveCommandIni();

        LoadPressureModels(_session.Commands);
        PressureModelName = name;
        LoadPressureCommandSettings();
        BuildModelCommands(_session.Commands);
    }

    private void DeletePressureModel()
    {
        var name = PressureModelName;
        if (string.IsNullOrWhiteSpace(name)) return;

        if (AppDialog.Show(
                $"确定从 Command.ini 删除压力控制器型号「{name}」？\n该型号下的全部指令会一并删除，且不可撤销。",
                "删除压力控制器型号", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        _session.Commands.RemoveModel(name);
        SaveCommandIni();

        LoadPressureModels(_session.Commands);
        PressureModelName = PressureModels.FirstOrDefault() ?? "";
        LoadPressureCommandSettings();
        BuildModelCommands(_session.Commands);
    }

    private void RefreshCommandModels()
    {
        CommandModels.Clear();
        foreach (var model in ModelCommands
                     .Where(x => string.Equals(x.Kind, SelectedCommandDeviceKind, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(x => x.Model, StringComparer.OrdinalIgnoreCase))
        {
            CommandModels.Add(model);
        }

        SelectedModelCommand = CommandModels.FirstOrDefault();
    }

    private void LoadPressureModels(CommandDictionary commands)
    {
        PressureModels.Clear();
        foreach (var model in commands.Models
                     .Where(m => commands.Has(m, "SetPressure") || commands.Has(m, "ReadPressure"))
                     .OrderBy(m => m))
        {
            PressureModels.Add(model);
        }

        if (PressureModels.Count == 0)
        {
            PressureModels.Add("FLUKE-7250");
            PressureModels.Add("FLUKE-6270");
            PressureModels.Add("WIKA-CPC8000");
        }
    }

    private void BuildTaskSteps(string script)
    {
        TaskSteps.Clear();
        var parts = (script ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
            TaskSteps.Add(new TaskStepVm { Index = i, Text = parts[i].Trim() });
    }

    private string LoadChangelog()
    {
        // Prefer real CHANGELOG.md if present; otherwise show the V2 dev notes inline.
        var p = Path.Combine(AppPaths.BaseDir, "..", "..", "..", "..", "..", "CHANGELOG.md");
        try { if (File.Exists(p)) return File.ReadAllText(p); } catch { /* fall back */ }

        return """
        # M30TestApp V2 ���
        
        ## 3.0.0.25 - 2026-05-25
        ### ����
        - WPF ������� + ��ɫ���� + ��ർ��
        - 256 ��λ���ޣ�SIM �Զ����� + ??�����⻯
        - �ֶ����� TX/RX ���� + �����Ͳ�??(Usig/UT/Usource/Isource/DMM_mV/DMM_R)
        - �������� 8 ��ģ��ռ??        ### �޸�
        - AsyncRelayCommand �쳣���� ??���� + ��־����������
        - �������� DMM-V ���� Binding ���� ??DataMatrix.SanitizeKey
        
        ## 3.0.0.0 - 2026-05-20
        ### �ع�
        - ??WinForms ASLab ������Ժ��ģ���дΪ MVVM
        - TaskScript ���������Ӳ����????��λ����ѭ��
        - DataMatrix �¼���ȡ??DataGridView ֱ��
        - �豸�ӿ�??+ SIM/HW ����
        """;
    }
}




