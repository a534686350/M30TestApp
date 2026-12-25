using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using M30TestApp.Core;
using M30TestApp.Core.Common;
using M30TestApp.Core.Config;
using M30TestApp.Core.Data;
using M30TestApp.Core.Devices;
using M30TestApp.Wpf.Mvvm;
using M30TestApp.Wpf.Views;

namespace M30TestApp.Wpf.ViewModels;

public class BatchSampleResult
{
    public string Time { get; set; } = "";
    public string Slot { get; set; } = "";
    public string UsigValue { get; set; } = "";
    public string UtValue { get; set; } = "";
    public string UsourceValue { get; set; } = "";
    public string IsourceValue { get; set; } = "";
}

public class FrequencySampleResult
{
    public long Index { get; set; }
    public string Time { get; set; } = "";
    public string ElapsedMs { get; set; } = "";
    public string VoltageMv { get; set; } = "";
}

/// <summary>
/// Manual debug page (recreated to match the original ASLab layout):
///  - 设备控制 + 通道 + UT继电器 + 串口设置 cards
///  - 6 路读取数据
///  - 阀门 1..8 + 排气阀
///  - 两个大底栏: 数据I/O (TX/RX 原始报文)  +  历史记录 (操作日志)
/// </summary>
public sealed class ManualViewModel : ViewModelBase, IDisposable
{
    private readonly TestSession _session;
    private readonly DeviceStatusVm? _ovenStatus;
    private readonly DeviceStatusVm? _dacStatus;
    private CancellationTokenSource? _batchCts;
    private CancellationTokenSource? _frequencyCts;
    private const int MaxDataIoLines = 2000;
    private const int MaxHistoryLines = 500;
    private const int MaxFrequencyRows = 2000;
    private readonly object _frequencyGate = new();
    private readonly Queue<FrequencySampleResult> _pendingFrequencyRows = new();
    private readonly List<FrequencySampleResult> _frequencyAllResults = new();
    private bool _frequencyFlushPending;
    private long _lastFrequencyFlushMs;
    private static readonly object SettingCacheLock = new();
    private static IniFile? _settingCache;
    private static DateTime _settingCacheStamp;

    // ─── COM / serial profile (display-only for SIM) ────────────────────────
    public ObservableCollection<string> ComPorts { get; } = new();

    public RelayCommand RefreshComPortsCommand { get; }

    private void RefreshComPorts()
    {
        var current = System.IO.Ports.SerialPort.GetPortNames()
            .Distinct()
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ComPorts.Clear();
        foreach (var p in current) ComPorts.Add(p);
        if (current.Length == 0) ComPorts.Add("(无可用串口)");
        if (string.IsNullOrWhiteSpace(CardCom)) CardCom = ComPorts[0];
        if (string.IsNullOrWhiteSpace(OvenCom)) OvenCom = ComPorts.Count > 1 ? ComPorts[1] : ComPorts[0];
        OnPropertyChanged(nameof(CardCom));
        OnPropertyChanged(nameof(OvenCom));
    }
    public ObservableCollection<string> BaudRates { get; } =
        new(new[] { "9600", "19200", "38400", "57600", "115200" });
    public ObservableCollection<string> ParityList { get; } =
        new(new[] { "None", "Odd", "Even" });
    public ObservableCollection<string> StopBits { get; } =
        new(new[] { "1", "1.5", "2" });
    public ObservableCollection<string> DataBits { get; } =
        new(new[] { "7", "8" });

    private string _cardCom = "COM3";
    public string CardCom { get => _cardCom; set => SetField(ref _cardCom, value); }
    public string CardBaud { get; set; } = "9600";
    public string CardParity { get; set; } = "None";
    public string CardStop { get; set; } = "1";
    public string CardData { get; set; } = "8";
    private bool _isCardSerialOpen;
    public bool IsCardSerialOpen
    {
        get => _isCardSerialOpen;
        set
        {
            if (!SetField(ref _isCardSerialOpen, value)) return;
            OnPropertyChanged(nameof(CardSerialButtonText));
            OnPropertyChanged(nameof(CardSerialStatusText));
        }
    }
    public string CardSerialButtonText => IsCardSerialOpen ? "关闭串口" : "打开串口";
    public string CardSerialStatusText => IsCardSerialOpen ? $"已连接 {CardCom}" : "未连接";

    private string _ovenCom = "COM5";
    public string OvenCom { get => _ovenCom; set => SetField(ref _ovenCom, value); }
    public string OvenBaud { get; set; } = "19200";
    public string OvenParity { get; set; } = "None";
    public string OvenStop { get; set; } = "1";
    public string OvenData { get; set; } = "8";
    /// <summary>
    /// 烘箱连接状态，直接取设备层 <see cref="TestSession.Oven"/>。
    ///
    /// 以前这里自己再开一个 <c>SerialPort</c>，于是同一个 COM 口有两个所有者：
    /// 在手动调试页开过烘箱串口之后，长期稳定性 / 自动测试再来 Open 就是
    /// 「对 COM5 的访问被拒绝」→ 连接失败 → 跳过温度设置和保温。
    /// 现在串口只有一个所有者（设备层），手动页和所有测试流程共用同一个实例。
    /// </summary>
    public bool IsOvenSerialOpen => _session.Oven is { State: ConnectionState.Connected };
    public string OvenSerialButtonText => IsOvenSerialOpen ? "关闭串口" : "打开串口";
    public string OvenSerialStatusText => IsOvenSerialOpen ? $"已连接 {OvenCom}" : "未连接";

    /// <summary>烘箱连接状态变化后刷新界面上三个派生文案。</summary>
    private void RefreshOvenState()
    {
        OnPropertyChanged(nameof(IsOvenSerialOpen));
        OnPropertyChanged(nameof(OvenSerialButtonText));
        OnPropertyChanged(nameof(OvenSerialStatusText));
    }

    // ─── 通道选择 ───────────────────────────────────────────────────────────
    public ObservableCollection<string> CardAddrs { get; } =
        new(Enumerable.Range(1, 16).Select(i => i.ToString()));
    public ObservableCollection<string> ChannelAddrs { get; } =
        new(Enumerable.Range(1, 16).Select(i => i.ToString()));

    private string _cardAddr = "1";
    public string CardAddr
    {
        get => _cardAddr;
        set
        {
            if (SetField(ref _cardAddr, value))
                OnPropertyChanged(nameof(UtPowerText));
        }
    }
    private string _channelAddr = "1";
    public string ChannelAddr { get => _channelAddr; set => SetField(ref _channelAddr, value); }

    // ─── 压控 ──────────────────────────────────────────────────────────────
    public ObservableCollection<string> PressurePorts { get; } =
        new(Enumerable.Range(0, 32).Select(i => i.ToString(CultureInfo.InvariantCulture)));
    public ObservableCollection<string> PressureAddrs { get; } =
        new(Enumerable.Range(0, 32).Select(i => i.ToString(CultureInfo.InvariantCulture)));
    public ObservableCollection<string> PressureModels { get; } = new();
    public ObservableCollection<string> PressureUnits { get; } =
        new(new[] { "kPa", "MPa", "bar", "psi" });
    public ObservableCollection<string> MeasureModes { get; } =
        new(new[] { "Absolute", "Gauge" });

    private string _pressurePort = "1";
    public string PressurePort { get => _pressurePort; set => SetField(ref _pressurePort, value); }
    private string _pressureAddr = "10";
    public string PressureAddr { get => _pressureAddr; set => SetField(ref _pressureAddr, value); }
    private string _pressureModel = "FLUKE-7250";
    public string PressureModel { get => _pressureModel; set => SetField(ref _pressureModel, value); }
    private string _pressureUnit = "kPa";
    public string PressureUnit { get => _pressureUnit; set => SetField(ref _pressureUnit, value); }
    private string _measureMode = "Gauge";
    public string MeasureMode { get => _measureMode; set => SetField(ref _measureMode, value); }

    private float _targetPressure = 100f;
    public float TargetPressure { get => _targetPressure; set => SetField(ref _targetPressure, value); }

    private float _precision = 0.05f;
    public float Precision { get => _precision; set => SetField(ref _precision, value); }

    private string _readPressureText = "";
    public string ReadPressureText { get => _readPressureText; set => SetField(ref _readPressureText, value); }
    private string _readRangeText = "";
    public string ReadRangeText { get => _readRangeText; set => SetField(ref _readRangeText, value); }
    private string _readModelText = "";
    public string ReadModelText { get => _readModelText; set => SetField(ref _readModelText, value); }
    private string _readStatusText = "";
    public string ReadStatusText { get => _readStatusText; set => SetField(ref _readStatusText, value); }
    private string _manualScpi = "";
    public string ManualScpi { get => _manualScpi; set => SetField(ref _manualScpi, value); }
    private string _manualScpiReply = "";
    public string ManualScpiReply { get => _manualScpiReply; set => SetField(ref _manualScpiReply, value); }

    // ─── 烘箱 ──────────────────────────────────────────────────────────────
    private float _targetTemp = 25f;
    public float TargetTemp { get => _targetTemp; set => SetField(ref _targetTemp, value); }

    private string _readOvenText = "";
    public string ReadOvenText { get => _readOvenText; set => SetField(ref _readOvenText, value); }
    private string _readCurrentText = "";

    /// <summary>「采集电流」结果，格式 Usource/Isource（uA）。</summary>
    public string ReadCurrentText { get => _readCurrentText; set => SetField(ref _readCurrentText, value); }

    private string _closedUtPowerCard = "";
    public string UtPowerText => string.Equals(_closedUtPowerCard, CardAddr, StringComparison.OrdinalIgnoreCase)
        ? $"UT：板卡{CardAddr}关闭 ({GetSelectedUtPowerChannel()})"
        : $"UT：默认开启 ({GetSelectedUtPowerChannel()})";

    // ─── 读取数据 ───────────────────────────────────────────────────────────
    private string _readUsig   = ""; public string ReadUsig   { get => _readUsig;   set => SetField(ref _readUsig,   value); }
    private string _readUT     = ""; public string ReadUT     { get => _readUT;     set => SetField(ref _readUT,     value); }
    private string _readT      = ""; public string ReadT      { get => _readT;      set => SetField(ref _readT,      value); }
    private string _read40uA   = ""; public string Read40uA   { get => _read40uA;   set => SetField(ref _read40uA,   value); }

    // ─── 阀门 ──────────────────────────────────────────────────────────────
    public ObservableCollection<ValveVm> Valves { get; } = new();

    // ─── 多点采集 ───────────────────────────────────────────────────────────
    public ObservableCollection<string> SlotNames { get; } = new();
    public ObservableCollection<string> MeasureKinds { get; } = new()
    {
        "Usig", "UT", "Usource", "Isource", "DMM_mV", "DMM_R"
    };

    private string _selectedSlot = "1";
    public string SelectedSlot
    {
        get => _selectedSlot;
        set
        {
            if (SetField(ref _selectedSlot, value))
                ApplySelectedSlotMapping();
        }
    }
    private string _selectedMeasure = "Usig";
    public string SelectedMeasure { get => _selectedMeasure; set => SetField(ref _selectedMeasure, value); }
    private string _manualLabel = "MANUAL";
    public string ManualLabel { get => _manualLabel; set => SetField(ref _manualLabel, value); }
    private string _batchStartSlot = "1";
    public string BatchStartSlot { get => _batchStartSlot; set => SetField(ref _batchStartSlot, value); }
    private string _batchEndSlot = "24";
    public string BatchEndSlot { get => _batchEndSlot; set => SetField(ref _batchEndSlot, value); }

    private string _frequencyRateText = "";
    public string FrequencyRateText { get => _frequencyRateText; set => SetField(ref _frequencyRateText, value); }

    private string _frequencyStopSecondsText = "";
    public string FrequencyStopSecondsText { get => _frequencyStopSecondsText; set => SetField(ref _frequencyStopSecondsText, value); }

    private bool _isFrequencySampling;
    public bool IsFrequencySampling
    {
        get => _isFrequencySampling;
        private set
        {
            if (!SetField(ref _isFrequencySampling, value)) return;
            OnPropertyChanged(nameof(FrequencyButtonText));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    private long _frequencySampleCount;
    public long FrequencySampleCount { get => _frequencySampleCount; private set => SetField(ref _frequencySampleCount, value); }

    private string _frequencyStatus = "未采集";
    public string FrequencyStatus { get => _frequencyStatus; private set => SetField(ref _frequencyStatus, value); }

    private string _frequencyAutoSavePath = "";
    public string FrequencyAutoSavePath { get => _frequencyAutoSavePath; private set => SetField(ref _frequencyAutoSavePath, value); }

    public string FrequencyButtonText => IsFrequencySampling ? "采集中" : "开始1KHz测试";

    // ─── 批量采集项选择 ───────────────────────────────────────────────────────
    private bool _collectUsig = true;
    public bool CollectUsig { get => _collectUsig; set => SetField(ref _collectUsig, value); }

    private bool _collectUt = true;
    public bool CollectUt { get => _collectUt; set => SetField(ref _collectUt, value); }

    private bool _collectUsource = true;
    public bool CollectUsource { get => _collectUsource; set => SetField(ref _collectUsource, value); }

    private bool _collectIsource = true;
    public bool CollectIsource { get => _collectIsource; set => SetField(ref _collectIsource, value); }

    private int _collectionInterval = 300;
    public int CollectionInterval { get => _collectionInterval; set => SetField(ref _collectionInterval, value); }

    // ─── 两个底栏数据 ───────────────────────────────────────────────────────
    /// <summary>"数据I/O" 面板：原始 TX/RX 报文。绑定其 <see cref="UiLogBuffer.Text"/>。</summary>
    public UiLogBuffer DataIo { get; } = new(MaxDataIoLines);
    /// <summary>"历史记录" 面板：操作动作日志。绑定其 <see cref="UiLogBuffer.Text"/>。</summary>
    public UiLogBuffer History { get; } = new(MaxHistoryLines, trimChunk: 100);
    /// <summary>批量采集结果表格。</summary>
    public ObservableCollection<BatchSampleResult> BatchResults { get; } = new();
    /// <summary>1KHz 频率测试结果表格。UI 只保留最近 MaxFrequencyRows 条，完整数据在内存中用于导出。</summary>
    public ObservableCollection<FrequencySampleResult> FrequencyResults { get; } = new();

    // ─── 973 通道直测面板 ────────────────────────────────────────────────
    // 单独验硬件用：电压 VOUT1-18（101-118）、电阻 R1-18（201-218）、电源 1-18 + 总电源（301-318/319,320）。
    // 只读/单路开关，不跑测试流程。
    public ObservableCollection<string> DmmUnitOptions { get; } = new();
    public ObservableCollection<DmmChannelRowVm> DmmVoltageRows { get; } = new();
    public ObservableCollection<DmmChannelRowVm> DmmResistanceRows { get; } = new();
    public ObservableCollection<DmmChannelRowVm> DmmPowerRows { get; } = new();

    // 任意通道直测：复刻「973 通道直测」三列（电压 / 电阻 / 电源），通道号可手填 101-320，三列都能读电压 / 电阻。
    public ObservableCollection<DmmProbeRowVm> ProbeVoltageRows { get; } = new();
    public ObservableCollection<DmmProbeRowVm> ProbeResistanceRows { get; } = new();
    public ObservableCollection<DmmProbeRowVm> ProbePowerRows { get; } = new();

    private int _selectedDmmUnit;
    public int SelectedDmmUnit
    {
        get => _selectedDmmUnit;
        // 集合 Clear 时 ComboBox 会回写 -1，钳到 0 避免下游索引越界。
        set
        {
            if (!SetField(ref _selectedDmmUnit, Math.Max(0, value))) return;
            RebuildDmmRows();
        }
    }

    private string _dmmPanelStatus = "";
    public string DmmPanelStatus
    {
        get => _dmmPanelStatus;
        set => SetField(ref _dmmPanelStatus, value);
    }

    private bool _ioShowTx = true, _ioShowRx = true, _ioShowInfo = false, _ioAutoScroll = true;
    public bool IoShowTx     { get => _ioShowTx;     set => SetField(ref _ioShowTx,     value); }
    public bool IoShowRx     { get => _ioShowRx;     set => SetField(ref _ioShowRx,     value); }
    public bool IoShowInfo   { get => _ioShowInfo;   set => SetField(ref _ioShowInfo,   value); }
    public bool IoAutoScroll { get => _ioAutoScroll; set => SetField(ref _ioAutoScroll, value); }

    private string _statusText = "就绪";
    public string StatusText { get => _statusText; set => SetField(ref _statusText, value); }
    private string _appliedPressureKey = "";

    // ─── 命令 ──────────────────────────────────────────────────────────────
    public AsyncRelayCommand OpenCardSerialCommand { get; }
    public AsyncRelayCommand OpenOvenSerialCommand { get; }

    public AsyncRelayCommand ConnectPressureCommand { get; }
    public AsyncRelayCommand SetPressureCommand { get; }
    public AsyncRelayCommand VentCommand { get; }
    public AsyncRelayCommand ReadRangeCommand { get; }
    public AsyncRelayCommand ZeroCommand { get; }
    public AsyncRelayCommand ReadStatusCommand { get; }
    public AsyncRelayCommand ReadPressureCommand { get; }
    public AsyncRelayCommand ReadModelCommand { get; }
    public AsyncRelayCommand SwitchModeCommand { get; }
    public AsyncRelayCommand SelfTestCommand { get; }
    public AsyncRelayCommand SendScpiCommand { get; }
    public AsyncRelayCommand ReadScpiReplyCommand { get; }

    public AsyncRelayCommand SetTempCommand { get; }
    public AsyncRelayCommand StopOvenCommand { get; }
    public AsyncRelayCommand ReadOvenCommand { get; }
    public AsyncRelayCommand ReadCurrentCommand { get; }

    public AsyncRelayCommand SafeResetCommand { get; }
    public AsyncRelayCommand SwitchUtPowerCommand { get; }
    public AsyncRelayCommand RefreshValveStatesCommand { get; }

    public AsyncRelayCommand ReadUsigCommand { get; }
    public AsyncRelayCommand ReadUtCommand { get; }
    public AsyncRelayCommand ReadTCommand { get; }
    public AsyncRelayCommand Read40uACommand { get; }

    public AsyncRelayCommand SampleSlotCommand { get; }
    public AsyncRelayCommand SampleAllCommand { get; }
    public AsyncRelayCommand BatchSampleCommand { get; }
    public RelayCommand StopBatchSampleCommand { get; }
    public RelayCommand ExportBatchResultsCommand { get; }
    public AsyncRelayCommand StartFrequencySampleCommand { get; }
    public RelayCommand StopFrequencySampleCommand { get; }
    public RelayCommand ExportFrequencyResultsCommand { get; }

    public RelayCommand ClearDataIoCommand { get; }
    public RelayCommand ClearHistoryCommand { get; }

    /// <summary>打开独立窗口显示批量采集（表格可拉大）。</summary>
    public RelayCommand OpenBatchPanelCommand { get; }
    /// <summary>打开独立窗口显示 1KHz 频率采样。</summary>
    public RelayCommand OpenFrequencyPanelCommand { get; }
    /// <summary>打开 973 通道直测面板（电压/电阻/电源）。</summary>
    public RelayCommand OpenDmmPanelCommand { get; }
    public AsyncRelayCommand ReadDmmVoltageCommand { get; }
    public AsyncRelayCommand ReadDmmResistanceCommand { get; }
    public AsyncRelayCommand DmmPowerAllOnCommand { get; }
    public AsyncRelayCommand DmmPowerAllOffCommand { get; }
    /// <summary>单路电源切换（参数为 DmmChannelRowVm）。</summary>
    public RelayCommand ToggleDmmPowerCommand { get; }

    /// <summary>打开 973 任意通道直测面板（三列，通道号可手填 101-320，电压 / 电阻都能测）。</summary>
    public RelayCommand OpenDmmProbePanelCommand { get; }
    /// <summary>按列读电压 / 电阻（参数 "V" 电压列 / "R" 电阻列 / "P" 电源列）。</summary>
    public RelayCommand ProbeReadVoltageCommand { get; }
    public RelayCommand ProbeReadResistanceCommand { get; }
    public AsyncRelayCommand ProbePowerAllOnCommand { get; }
    public AsyncRelayCommand ProbePowerAllOffCommand { get; }
    /// <summary>单路电源切换（参数为 DmmProbeRowVm）。</summary>
    public RelayCommand ProbeTogglePowerCommand { get; }

    /// <summary>主界面批量采集卡片的简要提示。</summary>
    public string BatchSampleHint =>
        $"工位 {BatchStartSlot}-{BatchEndSlot} · 间隔 {CollectionInterval}ms · 已采 {BatchResults.Count} 条";

    public ManualViewModel(TestSession session, DeviceStatusVm? ovenStatus = null, DeviceStatusVm? dacStatus = null)
    {
        _session = session;
        _ovenStatus = ovenStatus;
        _dacStatus = dacStatus;

        LoadPressureOptions();
        LoadPressureProfileFromSession();

        foreach (var s in session.Slots.Entries) SlotNames.Add(s.Slot);
        if (SlotNames.Count > 0) _selectedSlot = SlotNames[0];
        ApplySelectedSlotMapping();

        Valves.Add(new ValveVm(this, 0));
        for (int i = 1; i <= 8; i++)
            Valves.Add(new ValveVm(this, i));

        RefreshComPortsCommand = new RelayCommand(_ => RefreshComPorts());
        RefreshComPorts();

        DeviceBus.Traffic += OnTraffic;
        _session.DevicesRebuilt += OnSessionDevicesRebuilt;

        OpenCardSerialCommand = Wrap("打开采集卡串口", async () =>
        {
            IsCardSerialOpen = !IsCardSerialOpen;
            if (!IsCardSerialOpen)
            {
                await _session.Dac.CloseAsync();
                _dacStatus?.SetOverride(ConnectionState.Disconnected);
                DeviceBus.Info("DAQ-Card", $"{CardCom} closed");
                Hist($"采集卡串口 {CardCom} 已关闭");
                return;
            }
            await _session.Dac.OpenAsync();
            _dacStatus?.SetOverride(ConnectionState.Connected);
            Hist($"采集卡串口 {CardCom} 已打开");
        });
        OpenOvenSerialCommand = Wrap("打开烘箱串口", async () =>
        {
            // 统一走设备层的 _session.Oven：串口只允许一个所有者，否则会和
            // 长期稳定性 / 自动测试抢同一个 COM 口（见 IsOvenSerialOpen 注释）。
            if (IsOvenSerialOpen)
            {
                await _session.Oven.CloseAsync();
                Hist($"烘箱 {OvenCom} 已关闭");
            }
            else
            {
                await _session.Oven.OpenAsync();
                Hist($"烘箱 {OvenCom} 已打开（{_session.Oven.Model}）");
            }
            RefreshOvenState();
        });

        ConnectPressureCommand = Wrap("联接压力控制器", async () =>
        {
            ApplyManualPressureProfileToSession();
            await session.Pressure.OpenAsync();
            ReadModelText = PressureModel;
            Hist($"已连接 {PressureModel} @ 端口{PressurePort} 地址{PressureAddr}");
        });
        SetPressureCommand = Wrap("加压", async () =>
        {
            await EnsurePressureModeAsync();
            await session.Pressure.SetPressureAsync(TargetPressure, PressureUnit, Precision);
            Hist($"加压 → {TargetPressure} {PressureUnit} (精度 {Precision})");
        });
        VentCommand = Wrap("泄压", async () =>
        {
            ApplyManualPressureProfileToSession();
            await session.Pressure.VentAsync();
            Hist("已发起泄压");
        });
        ReadRangeCommand = Wrap("读取量程", async () =>
        {
            ApplyManualPressureProfileToSession();
            var v = await _session.Pressure.ReadUpperLimitAsync();
            ReadRangeText = $"{v} {PressureUnit}";
            Hist($"量程 = {ReadRangeText}");
        });
        ZeroCommand = Wrap("调零", async () =>
        {
            DeviceBus.Tx(PressureModel, "Caldisable=No,Autozero");
            await Task.Delay(20);
            DeviceBus.Rx(PressureModel, "OK");
            Hist("调零完成");
        });
        ReadStatusCommand = Wrap("读取状态", async () =>
        {
            DeviceBus.Tx(PressureModel, "Stable?");
            await Task.Delay(20);
            var ok = new Random().Next(0, 2) == 0;
            DeviceBus.Rx(PressureModel, ok ? "Stable" : "Unstable");
            ReadStatusText = ok ? "稳定" : "波动";
            Hist($"压控状态 = {ReadStatusText}");
        });
        ReadPressureCommand = Wrap("读取压力", async () =>
        {
            ApplyManualPressureProfileToSession();
            var v = await session.Pressure.ReadPressureAsync();
            ReadPressureText = $"{v:F3} {PressureUnit}";
            Hist($"读压 = {ReadPressureText}");
        });
        ReadModelCommand = Wrap("读取型号", async () =>
        {
            DeviceBus.Tx(PressureModel, "*IDN?");
            await Task.Delay(20);
            DeviceBus.Rx(PressureModel, PressureModel);
            ReadModelText = PressureModel;
            Hist($"型号 = {PressureModel}");
        });
        SwitchModeCommand = Wrap("切换测量模式", async () =>
        {
            ApplyManualPressureProfileToSession();
            var next = ParseManualPressureType(MeasureMode) == PressureType.Gauge
                ? PressureType.Absolute
                : PressureType.Gauge;

            if (_session.Pressure.State != ConnectionState.Connected)
                await _session.Pressure.OpenAsync();

            await _session.Pressure.SetPressureTypeAsync(next);
            MeasureMode = next == PressureType.Absolute ? "Absolute" : "Gauge";
            Hist($"切换测量模式 → {next}");
        });
        SelfTestCommand = Wrap("自检", async () =>
        {
            ApplyManualPressureProfileToSession();
            DeviceBus.Info("Manual", "Self-test all devices");
            await session.Pressure.SelfTestAsync();
            await session.Oven.SelfTestAsync();
            await session.Dmm.SelfTestAsync();
            await session.Dac.SelfTestAsync();
            // 通道板已取消（2026-12-11），自检不再包含它
            Hist("自检完成");
        });
        SendScpiCommand = Wrap("发送指令", async () =>
        {
            if (string.IsNullOrWhiteSpace(ManualScpi)) { Hist("指令为空"); return; }
            DeviceBus.Tx(PressureModel, ManualScpi);
            await Task.Delay(20);
            Hist($"已发送: {ManualScpi}");
        });
        ReadScpiReplyCommand = Wrap("读取返回值", async () =>
        {
            await Task.Delay(20);
            var reply = $"REPLY[{DateTime.Now:HH:mm:ss}] OK";
            DeviceBus.Rx(PressureModel, reply);
            ManualScpiReply = reply;
            Hist($"返回: {reply}");
        });

        SetTempCommand = Wrap("设定温度", async () =>
        {
            var ok = await _session.Oven.SetTempAsync(TargetTemp);
            if (!ok)
            {
                AppDialog.Show(
                    "温度设定失败：设备未返回 OK。\n请检查串口连接、型号是否与 Command.ini 段名一致。",
                    "烘箱", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Hist($"设温并启动 → {TargetTemp:F1} °C");
            RefreshOvenState();
        });
        StopOvenCommand = Wrap("停止烘箱", async () =>
        {
            await _session.Oven.StopAsync();
            Hist("停止烘箱");
            RefreshOvenState();
        });
        ReadOvenCommand = Wrap("读取温度", async () =>
        {
            var temp = await _session.Oven.ReadTempAsync();
            ReadOvenText = double.IsNaN(temp) ? "读取失败（设备无应答）" : $"{temp:F2} °C";
            Hist($"温度 = {ReadOvenText}");
        });
        ReadCurrentCommand = Wrap("采集电流", async () =>
        {
            // 按当前选中的「采集卡地址 / 通道地址」读 Usource 与 Isource 两路电流。
            var us = await _session.Dac.ReadUsourceAsync(
                0, 25, 5, CardAddr, ChannelAddr);
            var isv = await _session.Dac.ReadIsourceAsync(
                0, 25, 5, CardAddr, ChannelAddr);
            ReadCurrentText = $"{us:G4}/{isv:G4}";
            Hist($"采集电流 → Usource {us:G4} / Isource {isv:G4} uA（卡{CardAddr} 通{ChannelAddr}）");
        });

        SafeResetCommand = Wrap("安全复位", SafeResetAsync);
        SwitchUtPowerCommand = Wrap("切换UT电源", async () =>
        {
            if (_session.Dmm.State != ConnectionState.Connected)
                await _session.Dmm.OpenAsync();

            var channel = GetSelectedUtPowerChannel();
            var closeSelected = !string.Equals(_closedUtPowerCard, CardAddr, StringComparison.OrdinalIgnoreCase);
            foreach (var ch in GetAllUtPowerChannels())
                await _session.Dmm.OpenRelayAsync(ch);
            if (closeSelected)
                await _session.Dmm.CloseRelayAsync(channel);
            _closedUtPowerCard = closeSelected ? CardAddr : "";
            OnPropertyChanged(nameof(UtPowerText));
            Hist($"切换 UT 电源 → {(closeSelected ? "关闭" : "默认开启")} (采集卡{CardAddr}={channel}，其余板卡默认开启)");
        });

        RefreshValveStatesCommand = Wrap("刷新阀门状态", RefreshValveStatesAsync);

        ReadUsigCommand = Wrap("读 Usig", async () =>
            await ReadDacValueAsync(4, "USignal", v => ReadUsig = $"{v:F9}", "mV"));
        ReadUtCommand = Wrap("读 UT", async () =>
            await ReadDacValueAsync(5, "UT", v => ReadUT = $"{v:F7}", "mV"));
        ReadTCommand = Wrap("读温度变送器", async () =>
        {
            DeviceBus.Tx("M30-DAC", $"READ_T? addr={CardAddr} ch={ChannelAddr}");
            await Task.Delay(20);
            var v = Math.Round(25.0 + (new Random().NextDouble() - 0.5) * 0.5, 3);
            DeviceBus.Rx("M30-DAC", v.ToString("F3"));
            ReadT = $"{v:F3}";
            Hist($"T = {v:F3} mV");
        });
        Read40uACommand = Wrap("读 40uA", async () =>
        {
            DeviceBus.Tx("M30-DAC", $"READ_40UA? addr={CardAddr} ch={ChannelAddr}");
            await Task.Delay(20);
            var v = Math.Round(40.0 + (new Random().NextDouble() - 0.5) * 0.2, 4);
            DeviceBus.Rx("M30-DAC", v.ToString("F4"));
            Read40uA = $"{v:F4}";
            Hist($"40uA = {v:F4} uA");
        });

        SampleSlotCommand = Wrap("采集 (当前工位)",
            () => SampleAsync(new[] { SelectedSlot }));
        SampleAllCommand  = Wrap("采集 (全部工位)",
            () => SampleAsync(SlotNames.ToArray()));
        BatchSampleCommand = Wrap("批量采集", BatchSampleAsync);
        StopBatchSampleCommand = new RelayCommand(_ => StopBatchSample());
        ExportBatchResultsCommand = new RelayCommand(_ => ExportBatchResults());
        StartFrequencySampleCommand = Wrap("1KHz频率测试", StartFrequencySampleAsync, () => !IsFrequencySampling);
        StopFrequencySampleCommand = new RelayCommand(_ => StopFrequencySample(), _ => IsFrequencySampling);
        ExportFrequencyResultsCommand = new RelayCommand(_ => ExportFrequencyResults());

        ClearDataIoCommand  = new RelayCommand(_ => DataIo.Clear());
        ClearHistoryCommand = new RelayCommand(_ => History.Clear());

        // 大表格卡片改成独立窗口：同一个 VM 实例传进去，采集不中断；表格 * 撑满可拉大。
        OpenBatchPanelCommand = new RelayCommand(_ =>
            PanelWindow.ShowPanel("批量采集", new BatchSamplePanel { DataContext = this }, "manual-batch", 1180, 720));
        OpenFrequencyPanelCommand = new RelayCommand(_ =>
            PanelWindow.ShowPanel("1KHz 频率测试", new FrequencyPanel { DataContext = this }, "manual-freq", 980, 680));
        OpenDmmPanelCommand = new RelayCommand(_ =>
        {
            // 每次打开都按当前设备配置重建台选项 —— 现场常见「先开程序、后加 973 并保存」，
            // 只在构造时初始化会一直只显示 973-1。
            InitDmmPanel();
            PanelWindow.ShowPanel("973 通道直测", new DmmTestPanel { DataContext = this }, "manual-dmm", 1240, 720);
        });

        ReadDmmVoltageCommand = Wrap("973 读电压", ReadDmmVoltageAllAsync);
        ReadDmmResistanceCommand = Wrap("973 读电阻", ReadDmmResistanceAllAsync);
        DmmPowerAllOnCommand = Wrap("973 电源全开", () => SetDmmPowerAllAsync(true));
        DmmPowerAllOffCommand = Wrap("973 电源全断", () => SetDmmPowerAllAsync(false));
        // 单路切换带参数，AsyncRelayCommand 只支持无参重载，这里用 RelayCommand 包一层
        // （方法内部已 try-catch，不会丢异常）。
        ToggleDmmPowerCommand = new RelayCommand(p =>
        {
            if (p is DmmChannelRowVm row) _ = ToggleDmmPowerAsync(row);
        });

        // 任意通道直测面板：复刻三列布局，通道号可手填，三列都能读电压 / 电阻。
        InitDmmProbeRows();
        OpenDmmProbePanelCommand = new RelayCommand(_ =>
        {
            InitDmmPanel();   // 先刷新台选项，现场可能刚加过 973
            InitDmmProbeRows();
            PanelWindow.ShowPanel("973 任意通道直测", new DmmProbePanel { DataContext = this }, "manual-dmm-probe", 1240, 720);
        });
        ProbeReadVoltageCommand = new RelayCommand(p =>
        {
            if (p is string col) _ = ReadProbeColumnAsync(col, voltage: true);
        });
        ProbeReadResistanceCommand = new RelayCommand(p =>
        {
            if (p is string col) _ = ReadProbeColumnAsync(col, voltage: false);
        });
        ProbePowerAllOnCommand = Wrap("973 任意通道电源全开", () => SetProbePowerAllAsync(true));
        ProbePowerAllOffCommand = Wrap("973 任意通道电源全断", () => SetProbePowerAllAsync(false));
        ProbeTogglePowerCommand = new RelayCommand(p =>
        {
            if (p is DmmProbeRowVm row) _ = ToggleProbePowerAsync(row);
        });

        InitDmmPanel();

        // 设备配置保存后会 RebuildDevices，973 台数可能变化 → 面板台选项跟着刷新
        // （面板可能正开着，所以在 UI 线程上重建集合）。
        _session.DevicesRebuilt += (_, _) =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess()) InitDmmPanel();
            else dispatcher.BeginInvoke(new Action(InitDmmPanel));
        };
    }

    /// <summary>
    /// Convenience wrapper: creates an AsyncRelayCommand that tags exceptions
    /// with the operation name so the global error dialog shows useful titles.
    /// </summary>
    // ─── 973 通道直测 ────────────────────────────────────────────────────

    /// <summary>按当前配置的台数填台选项，并生成第一台的 18 行。</summary>
    private void InitDmmPanel()
    {
        DmmUnitOptions.Clear();
        var count = Math.Max(1, _session.Dmms.Count);
        for (var i = 0; i < count; i++) DmmUnitOptions.Add($"973-{i + 1}");
        AppLog.Info("Manual", $"973 直测面板：已加载 {_session.Dmms.Count} 台 DAQ973A"
            + (_session.Dmms.Count == 0 ? "（未配置，按 1 台显示占位）" : ""));
        _selectedDmmUnit = Math.Clamp(_selectedDmmUnit, 0, count - 1);
        OnPropertyChanged(nameof(SelectedDmmUnit));
        RebuildDmmRows();
    }

    /// <summary>按当前台重建三组行（通道号来自 DmmAutoChannelConfig，默认 101/201/301）。</summary>
    private void RebuildDmmRows()
    {
        var cfg = DmmAutoSlotMap.Current;
        var perUnit = DmmAutoSlotMap.SlotsPerUnit;

        DmmVoltageRows.Clear();
        DmmResistanceRows.Clear();
        DmmPowerRows.Clear();

        for (var i = 0; i < perUnit; i++)
        {
            DmmVoltageRows.Add(new DmmChannelRowVm
            {
                Index = i + 1,
                Label = $"VOUT{i + 1}",
                Channel = (cfg.VoltageStart + i).ToString(CultureInfo.InvariantCulture),
            });
            DmmResistanceRows.Add(new DmmChannelRowVm
            {
                Index = i + 1,
                Label = $"R{i + 1}",
                Channel = (cfg.ResistanceStart + i).ToString(CultureInfo.InvariantCulture),
            });
            DmmPowerRows.Add(new DmmChannelRowVm
            {
                Index = i + 1,
                Label = $"电源{i + 1}",
                Channel = (cfg.PowerSwitchStart + i).ToString(CultureInfo.InvariantCulture),
            });
        }

        // 总电源（默认 319/320）单列出来
        var masters = DmmAutoSlotMap.MasterPowerChannels();
        for (var i = 0; i < masters.Count; i++)
            DmmPowerRows.Add(new DmmChannelRowVm
            {
                Index = perUnit + i + 1,
                Label = $"总电源{i + 1}",
                Channel = masters[i],
                IsMaster = true,
            });

        var unitCount = _session.Dmms.Count;
        DmmPanelStatus = $"{DmmUnitOptions.ElementAtOrDefault(_selectedDmmUnit) ?? "973-1"}"
            + $"（已识别 {unitCount} 台）："
            + $"电压 {cfg.VoltageStart}-{cfg.VoltageStart + perUnit - 1} / "
            + $"电阻 {cfg.ResistanceStart}-{cfg.ResistanceStart + perUnit - 1} / "
            + $"电源 {cfg.PowerSwitchStart}-{cfg.PowerSwitchStart + perUnit - 1} + 总电源 {string.Join(",", masters)}";
    }

    private IDmm CurrentDmm()
    {
        if (_session.Dmms.Count == 0) throw new InvalidOperationException("未配置 DAQ973A");
        return _session.Dmms[Math.Clamp(_selectedDmmUnit, 0, _session.Dmms.Count - 1)];
    }

    private async Task ReadDmmVoltageAllAsync()
    {
        var dmm = CurrentDmm();
        if (dmm.State != ConnectionState.Connected) await dmm.OpenAsync();
        foreach (var row in DmmVoltageRows)
        {
            try
            {
                var v = await dmm.ReadVoltageAsync(row.Channel) * 1000.0;   // V → mV
                if (Math.Abs(v) >= 1e30) { row.ValueText = "OL"; row.IsError = true; }
                else { row.ValueText = v.ToString("G6", CultureInfo.InvariantCulture); row.IsError = false; }
            }
            catch (Exception ex)
            {
                row.ValueText = "ERR"; row.IsError = true;
                AppLog.Warn("Manual", $"973 电压 {row.Channel} 读取失败: {ex.Message}");
            }
        }
    }

    private async Task ReadDmmResistanceAllAsync()
    {
        var dmm = CurrentDmm();
        if (dmm.State != ConnectionState.Connected) await dmm.OpenAsync();
        foreach (var row in DmmResistanceRows)
        {
            try
            {
                var r = await dmm.ReadResistanceAsync(row.Channel);
                if (Math.Abs(r) >= 1e30) { row.ValueText = "OL"; row.IsError = true; }
                else { row.ValueText = r.ToString("G6", CultureInfo.InvariantCulture); row.IsError = false; }
            }
            catch (Exception ex)
            {
                row.ValueText = "ERR"; row.IsError = true;
                AppLog.Warn("Manual", $"973 电阻 {row.Channel} 读取失败: {ex.Message}");
            }
        }
    }

    private async Task SetDmmPowerAllAsync(bool on)
    {
        var dmm = CurrentDmm();
        if (dmm.State != ConnectionState.Connected) await dmm.OpenAsync();
        // 上电：先工位电源再总电源；断电：先总电源再工位（与自动测试一致，避免带载切换）。
        var rows = on ? DmmPowerRows : DmmPowerRows.Reverse();
        foreach (var row in rows)
        {
            try
            {
                if (on) await dmm.CloseRelayAsync(row.Channel);
                else await dmm.OpenRelayAsync(row.Channel);
                row.IsOn = on;
                row.IsError = false;
            }
            catch (Exception ex)
            {
                row.IsError = true;
                AppLog.Warn("Manual", $"973 电源 {row.Channel} 切换失败: {ex.Message}");
            }
        }
    }

    private async Task ToggleDmmPowerAsync(DmmChannelRowVm row)
    {
        var dmm = CurrentDmm();
        if (dmm.State != ConnectionState.Connected) await dmm.OpenAsync();
        try
        {
            if (row.IsOn) await dmm.OpenRelayAsync(row.Channel);
            else await dmm.CloseRelayAsync(row.Channel);
            row.IsOn = !row.IsOn;
            row.IsError = false;
        }
        catch (Exception ex)
        {
            row.IsError = true;
            AppLog.Warn("Manual", $"973 电源 {row.Channel} 切换失败: {ex.Message}");
        }
    }

    // ─── 973 任意通道直测（复刻三列，通道号手填 101-320，三列都能读电压 / 电阻） ───

    /// <summary>首次初始化三列行（默认接线 101-118 / 201-218 / 301-318 + 总电源 319/320）；已有则保留用户改过的通道号。</summary>
    private void InitDmmProbeRows()
    {
        if (ProbeVoltageRows.Count > 0) return;

        var cfg = DmmAutoSlotMap.Current;
        var perUnit = DmmAutoSlotMap.SlotsPerUnit;

        for (var i = 0; i < perUnit; i++)
        {
            ProbeVoltageRows.Add(new DmmProbeRowVm
            {
                Index = i + 1,
                Label = $"VOUT{i + 1}",
                ChannelText = (cfg.VoltageStart + i).ToString(CultureInfo.InvariantCulture),
            });
            ProbeResistanceRows.Add(new DmmProbeRowVm
            {
                Index = i + 1,
                Label = $"R{i + 1}",
                ChannelText = (cfg.ResistanceStart + i).ToString(CultureInfo.InvariantCulture),
            });
            ProbePowerRows.Add(new DmmProbeRowVm
            {
                Index = i + 1,
                Label = $"电源{i + 1}",
                ChannelText = (cfg.PowerSwitchStart + i).ToString(CultureInfo.InvariantCulture),
                IsPower = true,
                ValueText = "已断开",
            });
        }

        var masters = DmmAutoSlotMap.MasterPowerChannels();
        for (var i = 0; i < masters.Count; i++)
        {
            ProbePowerRows.Add(new DmmProbeRowVm
            {
                Index = perUnit + i + 1,
                Label = $"总电源{i + 1}",
                ChannelText = masters[i],
                IsPower = true,
                IsMaster = true,
                ValueText = "已断开",
            });
        }
    }

    private ObservableCollection<DmmProbeRowVm> ProbeRowsFor(string? col) => col switch
    {
        "R" => ProbeResistanceRows,
        "P" => ProbePowerRows,
        _ => ProbeVoltageRows,
    };

    /// <summary>按列读电压 / 电阻：电压返回 mV，电阻返回 Ω；超量程/开路显示 OL，异常显示 ERR。</summary>
    private async Task ReadProbeColumnAsync(string col, bool voltage)
    {
        var rows = ProbeRowsFor(col);
        IDmm dmm;
        try { dmm = CurrentDmm(); }
        catch (Exception ex)
        {
            foreach (var r in rows) { r.ValueText = "ERR"; r.IsError = true; }
            AppLog.Warn("Manual", $"973 任意通道读取失败: {ex.Message}");
            return;
        }

        try
        {
            if (dmm.State != ConnectionState.Connected) await dmm.OpenAsync();
        }
        catch (Exception ex)
        {
            foreach (var r in rows) { r.ValueText = "ERR"; r.IsError = true; }
            AppLog.Warn("Manual", $"973 连接失败: {ex.Message}");
            return;
        }

        foreach (var row in rows.ToList())
        {
            if (!row.TryGetChannel(out var ch, out var error))
            {
                row.ValueText = error;
                row.IsError = true;
                continue;
            }
            try
            {
                if (voltage)
                {
                    var v = await dmm.ReadVoltageAsync(ch) * 1000.0;   // V → mV
                    if (double.IsNaN(v) || Math.Abs(v) >= 1e30) { row.ValueText = "OL"; row.IsError = true; }
                    else { row.ValueText = v.ToString("G6", CultureInfo.InvariantCulture) + " mV"; row.IsError = false; }
                }
                else
                {
                    var r = await dmm.ReadResistanceAsync(ch);
                    if (double.IsNaN(r) || Math.Abs(r) >= 1e30) { row.ValueText = "OL"; row.IsError = true; }
                    else { row.ValueText = r.ToString("G6", CultureInfo.InvariantCulture) + " Ω"; row.IsError = false; }
                }
            }
            catch (Exception ex)
            {
                row.ValueText = "ERR";
                row.IsError = true;
                AppLog.Warn("Manual", $"973 任意通道 {(voltage ? "电压" : "电阻")} CH{ch} 读取失败: {ex.Message}");
            }
        }
    }

    private async Task SetProbePowerAllAsync(bool on)
    {
        IDmm dmm;
        try { dmm = CurrentDmm(); }
        catch (Exception ex) { AppLog.Warn("Manual", $"973 任意通道电源切换失败: {ex.Message}"); return; }
        try
        {
            if (dmm.State != ConnectionState.Connected) await dmm.OpenAsync();
        }
        catch (Exception ex) { AppLog.Warn("Manual", $"973 连接失败: {ex.Message}"); return; }

        // 上电：先工位电源再总电源；断电：先总电源再工位（与自动测试一致，避免带载切换）。
        var rows = on ? ProbePowerRows : ProbePowerRows.Reverse();
        foreach (var row in rows.ToList())
        {
            if (!row.TryGetChannel(out var ch, out var error))
            {
                row.ValueText = error;
                row.IsError = true;
                continue;
            }
            try
            {
                if (on) await dmm.CloseRelayAsync(ch);
                else await dmm.OpenRelayAsync(ch);
                row.IsOn = on;
                row.ValueText = row.StateText;
                row.IsError = false;
            }
            catch (Exception ex)
            {
                row.IsError = true;
                AppLog.Warn("Manual", $"973 任意通道电源 CH{ch} 切换失败: {ex.Message}");
            }
        }
    }

    private async Task ToggleProbePowerAsync(DmmProbeRowVm row)
    {
        if (!row.TryGetChannel(out var ch, out var error))
        {
            row.ValueText = error;
            row.IsError = true;
            return;
        }
        IDmm dmm;
        try { dmm = CurrentDmm(); }
        catch (Exception ex) { AppLog.Warn("Manual", $"973 任意通道电源切换失败: {ex.Message}"); return; }
        try
        {
            if (dmm.State != ConnectionState.Connected) await dmm.OpenAsync();
            if (row.IsOn) await dmm.OpenRelayAsync(ch);
            else await dmm.CloseRelayAsync(ch);
            row.IsOn = !row.IsOn;
            row.ValueText = row.StateText;
            row.IsError = false;
        }
        catch (Exception ex)
        {
            row.IsError = true;
            AppLog.Warn("Manual", $"973 任意通道电源 CH{ch} 切换失败: {ex.Message}");
        }
    }

    private AsyncRelayCommand Wrap(string source, Func<Task> body) =>
        new(body) { Source = source };

    private AsyncRelayCommand Wrap(string source, Func<Task> body, Func<bool> canExecute) =>
        new(body, canExecute) { Source = source };

    private Task OpenOvenSerialAsync() => _session.Oven.OpenAsync();
    public async Task ToggleValveAsync(int index, bool on)
    {
        // 每个阀的接线极性可以不同（有的 OPEN 是开、有的 CLOSE 是开），
        // 一律交给 ValveRelay 按 [ValveSettings] {Key}Invert 决定实际指令。
        var relay = ValveRelay.ForIndex(LoadSettingIni(), index);

        if (_session.Dmm.State != ConnectionState.Connected)
            await _session.Dmm.OpenAsync();
        if (on)
            await relay.OpenAsync(_session.Dmm);
        else
            await relay.CloseAsync(_session.Dmm);
        await Task.Delay(GetDelaySettingMs("ValveSwitchMs", 500));
        Hist($"{GetValveLabel(index)}({relay.Address}) → {(on ? "开" : "关")} [{relay.CommandFor(on)}]");
    }

    private async Task SafeResetAsync()
    {
        var errors = new List<string>();

        try
        {
            if (_session.Pressure.State == ConnectionState.Connected)
            {
                await _session.Pressure.VentAsync();
                Hist("安全复位：压力已泄放");
            }
        }
        catch (Exception ex) { errors.Add($"泄压：{ex.Message}"); }

        try
        {
            if (_session.Oven.State == ConnectionState.Connected)
            {
                await _session.Oven.StopAsync();
                Hist("安全复位：烘箱已停止");
            }
        }
        catch (Exception ex) { errors.Add($"烘箱：{ex.Message}"); }

        try
        {
            if (_session.Dmm.State != ConnectionState.Connected)
                await _session.Dmm.OpenAsync();
            var ini = LoadSettingIni();
            foreach (var valve in Valves)
                await ValveRelay.ForIndex(ini, valve.Index).CloseAsync(_session.Dmm);
            foreach (var valve in Valves)
                valve.SetState(false);
            Hist("安全复位：阀门已关闭");
        }
        catch (Exception ex) { errors.Add($"阀门：{ex.Message}"); }

        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join("；", errors));
    }

    /// <summary>从DMM读取所有阀门通道(101-109)的实际继电器状态，更新 UI。</summary>
    public async Task RefreshValveStatesAsync()
    {
        var ini = LoadSettingIni();
        var targets = Valves
            .Select(v => (v.Index, Relay: ValveRelay.ForIndex(ini, v.Index)))
            .Where(t => t.Relay.IsValid)
            .ToList();

        try
        {
            Hist("刷新阀门状态...");
            var states = await Task.Run(async () =>
            {
                var result = new List<(int Index, bool IsOn)>();
                foreach (var target in targets)
                {
                    var relayState = await _session.Dmm.QueryRelayStateAsync(target.Relay.Address).ConfigureAwait(false);
                    // 按该阀的接线极性换算成逻辑阀状态（反相阀的读数要取反）
                    result.Add((target.Index, target.Relay.ToValveOpen(relayState)));
                }
                return result;
            }).ConfigureAwait(true);

            foreach (var state in states)
                Valves.First(v => v.Index == state.Index).SetState(state.IsOn);

            Hist($"阀门状态刷新完成 ({states.Count})");
        }
        catch (Exception ex)
        {
            Hist("阀门状态刷新失败：切换设备未连接或地址不通");
            AppLog.Warn("Valve", $"读取阀门状态失败: {ex.Message}");
        }
    }

    private static string GetValveLabel(int index) => index == 0 ? "总阀" : $"阀{index}";

    /// <summary>阀门通道地址（0 = 总阀，1-8 = 阀门1-8）；地址与极性统一由 ValveRelay 解释。</summary>
    private static string GetValveChannel(int index) => ValveRelay.ForIndex(LoadSettingIni(), index).Address;

    private static int GetDelaySettingMs(string key, int fallback)
    {
        var ini = LoadSettingIni();
        return int.TryParse(ini.Get("DelaySettings", key, fallback.ToString(CultureInfo.InvariantCulture)), out var value)
            ? Math.Max(0, value)
            : fallback;
    }

    private static IniFile LoadSettingIni()
    {
        var exists = File.Exists(AppPaths.SettingIni);
        var stamp = exists ? File.GetLastWriteTimeUtc(AppPaths.SettingIni) : DateTime.MinValue;
        lock (SettingCacheLock)
        {
            if (_settingCache is null || stamp != _settingCacheStamp)
            {
                _settingCache = exists ? IniFile.Load(AppPaths.SettingIni) : new IniFile();
                _settingCacheStamp = stamp;
            }
            return _settingCache;
        }
    }

    private string GetSelectedUtPowerChannel()
    {
        if (!int.TryParse(CardAddr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var card) || card < 1 || card > 16)
            card = 1;
        return LoadSettingIni().Get("SwitchUnitCards", $"Card{card}", (300 + card).ToString());
    }

    private static IEnumerable<string> GetAllUtPowerChannels()
    {
        var ini = LoadSettingIni();
        for (var i = 1; i <= 16; i++)
            yield return ini.Get("SwitchUnitCards", $"Card{i}", (300 + i).ToString());
    }


    private void ApplySelectedSlotMapping()
    {
        if (!TryParseSlotNumber(SelectedSlot, out var slotNum))
            return;

        var slot = ResolveSlotForManual(slotNum);
        GetDacAddresses(slot, slotNum, out var card, out var channel);
        if (CardAddrs.Contains(card)) CardAddr = card;
        if (ChannelAddrs.Contains(channel)) ChannelAddr = channel;
    }

    /// <summary>解析工位号：支持 "9" 或 "Slot9"。</summary>
    private static bool TryParseSlotNumber(string text, out int slotNum)
    {
        slotNum = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out slotNum))
            return slotNum is >= 1 and <= 256;
        if (t.StartsWith("Slot", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(t.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out slotNum))
            return slotNum is >= 1 and <= 256;
        return false;
    }

    private SlotEntry? FindSlotByNumber(int slotNum)
    {
        var entries = _session.Slots.Entries;
        var name = $"Slot{slotNum}";
        var byName = entries.FirstOrDefault(s =>
            s.Slot.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            s.Slot.Equals(slotNum.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
        if (byName is not null) return byName;
        if (slotNum >= 1 && slotNum <= entries.Count &&
            entries[slotNum - 1].Slot.Equals(name, StringComparison.OrdinalIgnoreCase))
            return entries[slotNum - 1];
        return null;
    }

    /// <summary>工位表有则用 CSV；否则按布局公式生成（与单次采集未录入工位时一致）。</summary>
    private SlotEntry ResolveSlotForManual(int slotNum) =>
        FindSlotByNumber(slotNum) ?? CreateLayoutSlot(slotNum);

    private static SlotEntry CreateLayoutSlot(int slotNum)
    {
        var board = (slotNum - 1) / 16 + 1;
        var boardSlot = (slotNum - 1) % 16 + 1;
        var fixture = (slotNum - 1) / 8 + 1;
        var fixtureSlot = (slotNum - 1) % 8 + 1;
        return new SlotEntry(
            Slot: $"Slot{slotNum}",
            SerialNo: "-",
            Valve: SlotLayoutHelper.ValveForSlot(slotNum).ToString(CultureInfo.InvariantCulture),
            Board: board.ToString(CultureInfo.InvariantCulture),
            BoardSlotNo: boardSlot.ToString(CultureInfo.InvariantCulture),
            Layer: "1",
            Fixture: fixture.ToString(CultureInfo.InvariantCulture),
            FixtureSlotNo: fixtureSlot.ToString(CultureInfo.InvariantCulture),
            PressureController: "1",
            Dmm: "-",
            Channel: "-",
            ValveAddr: "-");
    }

    private static void GetDacAddresses(SlotEntry slot, int slotNum, out string card, out string channel) =>
        (card, channel) = SlotDacAddress.Get(slot);

    private void LoadPressureOptions()
    {
        PressureModels.Clear();
        foreach (var model in _session.Commands.Models
                     .Where(m => _session.Commands.Has(m, "SetPressure") || _session.Commands.Has(m, "ReadPressure"))
                     .OrderBy(m => m, StringComparer.OrdinalIgnoreCase))
        {
            PressureModels.Add(model);
        }

        foreach (var fallback in new[] { "FLUKE-7250", "FLUKE-6270", "WIKA-CPC8000" })
        {
            if (!PressureModels.Contains(fallback))
                PressureModels.Add(fallback);
        }
    }

    private void LoadPressureProfileFromSession()
    {
        var pressure = _session.Station.Get(DeviceKind.Pressure);
        if (pressure is null) return;

        if (!string.IsNullOrWhiteSpace(pressure.Model))
            PressureModel = pressure.Model;
        var (port, address) = GpibResource.Parse(pressure.Address);
        if (!string.IsNullOrWhiteSpace(port))
            PressurePort = port;
        if (!string.IsNullOrWhiteSpace(address))
            PressureAddr = address;
    }

    private void OnSessionDevicesRebuilt(object? sender, EventArgs e)
    {
        Application.Current.Dispatcher.BeginInvoke(new Action(() =>
        {
            LoadPressureOptions();
            LoadPressureProfileFromSession();
            Hist($"已刷新压力控制器配置：{PressureModel} @ GPIB{PressurePort}::{PressureAddr}::INSTR");
        }));
    }

    private void ApplyManualPressureProfileToSession()
    {
        var result = PressureProfileApplier.Apply(
            _session, _appliedPressureKey, PressureModel, PressurePort, PressureAddr);
        _appliedPressureKey = result.Key;
        if (!result.Applied) return;
        Hist($"压力控制器配置已应用：{result.Model} @ {result.Resource}");
    }

    private static string BuildGpibAddress(string port, string address) => GpibResource.Build(port, address);

    private async Task EnsurePressureModeAsync()
    {
        ApplyManualPressureProfileToSession();
        var pressureType = ParseManualPressureType(MeasureMode);
        if (_session.Pressure.State != ConnectionState.Connected)
            await _session.Pressure.OpenAsync();
        await _session.Pressure.SetPressureTypeAsync(pressureType);
    }

    private static PressureType ParseManualPressureType(string mode) => mode switch
    {
        "Absolute" or "ABS" or "abs" or "绝压" => PressureType.Absolute,
        "Differential" or "DIFF" or "diff" or "差压" => PressureType.Differential,
        _ => PressureType.Gauge,
    };

    private async Task ReadDacValueAsync(byte function, string name, Action<float> assign, string unit)
    {
        if (!byte.TryParse(CardAddr, out var card) || !byte.TryParse(ChannelAddr, out var channel))
        {
            AppDialog.Show("请选择采集卡地址和通道地址", "手动采集", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await _session.Dac.OpenAsync();
        var value = function switch
        {
            2 => await _session.Dac.ReadUsourceAsync(0, 25, 5, card.ToString(CultureInfo.InvariantCulture), channel.ToString(CultureInfo.InvariantCulture)),
            3 => await _session.Dac.ReadIsourceAsync(0, 25, 5, card.ToString(CultureInfo.InvariantCulture), channel.ToString(CultureInfo.InvariantCulture)),
            4 => await _session.Dac.ReadUsigAsync(0, 25, 5, card.ToString(CultureInfo.InvariantCulture), channel.ToString(CultureInfo.InvariantCulture)),
            5 => await _session.Dac.ReadUtAsync(0, 25, 5, card.ToString(CultureInfo.InvariantCulture), channel.ToString(CultureInfo.InvariantCulture)),
            _ => throw new InvalidOperationException("未知采集功能码")
        };

        assign(value);
        // 读数只走日志（2026-12-10 取消界面上的数值输出框），单位必须带上，否则现场看不出量级
        Hist($"{name} = {value:G6} {unit}");
    }

    private static ushort ModbusCrc(byte[] data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        return crc;
    }

    private static string Csv(string value)
    {
        value ??= "";
        return value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    private void StopBatchSample()
    {
        _batchCts?.Cancel();
        Hist("批量采集已停止");
    }

    private void StopFrequencySample()
    {
        _frequencyCts?.Cancel();
        Hist("1KHz频率测试停止请求已发送");
    }

    private void ExportFrequencyResults()
    {
        List<FrequencySampleResult> snapshot;
        lock (_frequencyGate)
            snapshot = _frequencyAllResults.ToList();

        if (snapshot.Count == 0)
        {
            AppDialog.Show("没有可导出的1KHz频率测试数据", "导出", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            DefaultExt = "csv",
            FileName = $"1KHz频率测试_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };

        if (saveDialog.ShowDialog() != true)
            return;

        try
        {
            var csv = new System.Text.StringBuilder();
            csv.AppendLine("Index,Time,ElapsedMs,Voltage_mV");
            foreach (var result in snapshot)
            {
                csv.AppendLine(string.Join(",",
                    result.Index.ToString(CultureInfo.InvariantCulture),
                    Csv(result.Time),
                    Csv(result.ElapsedMs),
                    Csv(result.VoltageMv)));
            }

            File.WriteAllText(saveDialog.FileName, csv.ToString(), System.Text.Encoding.UTF8);
            Hist($"1KHz频率测试数据已导出到：{saveDialog.FileName}");
            AppDialog.Show("导出成功", "导出", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppDialog.Show($"导出失败：{ex.Message}", "导出", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task StartFrequencySampleAsync()
    {
        var targetIntervalMs = ParseFrequencyIntervalMs();
        if (targetIntervalMs < 0)
        {
            AppDialog.Show("采集频率请输入大于0的数字，留空表示不限速", "1KHz频率测试", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var autoStopSeconds = ParseFrequencyAutoStopSeconds();
        if (autoStopSeconds < 0)
        {
            AppDialog.Show("停止时间请输入大于0的数字，留空表示手动停止", "1KHz频率测试", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _frequencyCts = new CancellationTokenSource();
        if (autoStopSeconds > 0)
            _frequencyCts.CancelAfter(TimeSpan.FromSeconds(autoStopSeconds));
        var ct = _frequencyCts.Token;

        lock (_frequencyGate)
        {
            _frequencyAllResults.Clear();
            _pendingFrequencyRows.Clear();
            _frequencyFlushPending = false;
            _lastFrequencyFlushMs = 0;
        }
        FrequencyResults.Clear();
        FrequencySampleCount = 0;
        FrequencyStatus = "初始化万用表...";
        IsFrequencySampling = true;
        var autoSavePath = BuildFrequencyAutoSavePath();
        FrequencyAutoSavePath = autoSavePath;

        try
        {
            if (_session.Dmm.State != ConnectionState.Connected)
                await _session.Dmm.OpenAsync(ct);

            using var autoSave = new StreamWriter(autoSavePath, false, System.Text.Encoding.UTF8)
            {
                AutoFlush = true
            };
            autoSave.WriteLine("Index,Time,ElapsedMs,Voltage_mV");
            var fileGate = new object();

            var sw = Stopwatch.StartNew();
            var index = 0L;
            var dmmSamples = 0L;
            void Record(FrequencySampleResult result)
            {
                lock (_frequencyGate)
                    _frequencyAllResults.Add(result);

                lock (fileGate)
                    autoSave.WriteLine(ToFrequencyCsvLine(result));

                QueueFrequencyRow(result, sw.ElapsedMilliseconds);
            }

            void SetProgress(long count, string status)
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    FrequencySampleCount = count;
                    FrequencyStatus = status;
                }));
            }

            FrequencyStatus = "采集中：READ?";
            var rateText = targetIntervalMs == 0 ? "不限速" : $"目标 {FrequencyRateText.Trim()} 点/秒";
            var stopText = autoStopSeconds == 0 ? "手动停止" : $"{autoStopSeconds:G6} 秒自动停止";
            Hist($"1KHz频率测试开始：仅打开万用表，不加压、不切换通道，只循环发送 READ?，{rateText}，{stopText}，自动保存：{autoSavePath}");

            await Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    var time = DateTime.Now;
                    var elapsed = sw.Elapsed.TotalMilliseconds;
                    var voltageMv = await _session.Dmm.ReadConfiguredValueAsync(string.Empty, ct).ConfigureAwait(false) * 1000.0;
                    var currentIndex = System.Threading.Interlocked.Increment(ref index);

                    var result = new FrequencySampleResult
                    {
                        Index = currentIndex,
                        Time = time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                        ElapsedMs = elapsed.ToString("F3", CultureInfo.InvariantCulture),
                        VoltageMv = voltageMv.ToString("G7", CultureInfo.InvariantCulture)
                    };

                    Record(result);
                    dmmSamples++;

                    if (currentIndex % 25 == 0)
                        SetProgress(currentIndex, $"采集中：{currentIndex} 点，最近电压 {result.VoltageMv} mV");

                    if (targetIntervalMs > 0)
                    {
                        var nextTargetMs = dmmSamples * targetIntervalMs;
                        var waitMs = nextTargetMs - sw.Elapsed.TotalMilliseconds;
                        if (waitMs > 0)
                            await Task.Delay(TimeSpan.FromMilliseconds(waitMs), ct).ConfigureAwait(false);
                    }
                }
            }, CancellationToken.None).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Stop button uses cancellation as the normal exit path.
        }
        finally
        {
            IsFrequencySampling = false;
            _frequencyCts?.Dispose();
            _frequencyCts = null;
            FlushFrequencyRows();
            FrequencyStatus = $"已停止，共 {FrequencySampleCount} 点，已保存";
            Hist($"1KHz频率测试已停止，共 {FrequencySampleCount} 点，数据文件：{FrequencyAutoSavePath}");
        }
    }

    private static string BuildFrequencyAutoSavePath()
    {
        var dir = Path.Combine(AppPaths.DataDir, "1KHz频率测试");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"1KHz_READ_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
    }

    private static string ToFrequencyCsvLine(FrequencySampleResult result) =>
        string.Join(",",
            result.Index.ToString(CultureInfo.InvariantCulture),
            Csv(result.Time),
            Csv(result.ElapsedMs),
            Csv(result.VoltageMv));

    private double ParseFrequencyIntervalMs()
    {
        if (string.IsNullOrWhiteSpace(FrequencyRateText))
            return 0;

        return double.TryParse(FrequencyRateText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var hz) && hz > 0
            ? 1000.0 / hz
            : -1;
    }

    private double ParseFrequencyAutoStopSeconds()
    {
        if (string.IsNullOrWhiteSpace(FrequencyStopSecondsText))
            return 0;

        return double.TryParse(FrequencyStopSecondsText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? seconds
            : -1;
    }

    private void QueueFrequencyRow(FrequencySampleResult result, long elapsedMs)
    {
        var shouldSchedule = false;
        lock (_frequencyGate)
        {
            _pendingFrequencyRows.Enqueue(result);
            if (!_frequencyFlushPending && (result.Index == 1 || elapsedMs - _lastFrequencyFlushMs >= 100))
            {
                _frequencyFlushPending = true;
                _lastFrequencyFlushMs = elapsedMs;
                shouldSchedule = true;
            }
        }

        if (shouldSchedule)
            Application.Current.Dispatcher.BeginInvoke(new Action(FlushFrequencyRows));
    }

    private void FlushFrequencyRows()
    {
        List<FrequencySampleResult> rows;
        lock (_frequencyGate)
        {
            rows = _pendingFrequencyRows.ToList();
            _pendingFrequencyRows.Clear();
            _frequencyFlushPending = false;
        }

        if (rows.Count == 0) return;

        foreach (var row in rows)
            FrequencyResults.Add(row);
        while (FrequencyResults.Count > MaxFrequencyRows)
            FrequencyResults.RemoveAt(0);

        FrequencySampleCount = rows[^1].Index;
    }

    private void ExportBatchResults()
    {
        if (BatchResults.Count == 0)
        {
            AppDialog.Show("没有可导出的数据", "导出", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            DefaultExt = "csv",
            FileName = $"批量采集_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };

        if (saveDialog.ShowDialog() != true)
            return;

        try
        {
            var csv = new System.Text.StringBuilder();
            csv.AppendLine("时间,工位,Usig,UT,Usource,Isource");

            foreach (var result in BatchResults)
            {
                csv.AppendLine($"{result.Time},{result.Slot},{result.UsigValue},{result.UtValue},{result.UsourceValue},{result.IsourceValue}");
            }

            System.IO.File.WriteAllText(saveDialog.FileName, csv.ToString(), System.Text.Encoding.UTF8);
            Hist($"批量采集结果已导出到：{saveDialog.FileName}");
            AppDialog.Show("导出成功", "导出", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppDialog.Show($"导出失败：{ex.Message}", "导出", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task BatchSampleAsync()
    {
        if (!TryParseSlotNumber(BatchStartSlot, out var start) || !TryParseSlotNumber(BatchEndSlot, out var end))
        {
            AppDialog.Show("请输入有效的工位号（如 1 或 Slot1）", "批量采集", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (start < 1 || end > 256 || start > end)
        {
            AppDialog.Show("工位范围无效，请输入1-256之间的有效范围", "批量采集", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Build list of selected measure types
        var selectedMeasures = new List<(string name, DacMeasureKind? kind)>();
        if (CollectUsig) selectedMeasures.Add(("Usig", DacBatchSampler.ParseMeasure("Usig")));
        if (CollectUt) selectedMeasures.Add(("UT", DacBatchSampler.ParseMeasure("UT")));
        if (CollectUsource) selectedMeasures.Add(("Usource", DacBatchSampler.ParseMeasure("Usource")));
        if (CollectIsource) selectedMeasures.Add(("Isource", DacBatchSampler.ParseMeasure("Isource")));

        if (selectedMeasures.Count == 0)
        {
            AppDialog.Show("请至少选择一种采集类型", "批量采集", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _batchCts = new CancellationTokenSource();
        var ct = _batchCts.Token;

        float pressure = 0, temp = 25;
        try { pressure = await _session.Pressure.ReadPressureAsync(ct); } catch { }
        try { temp = await _session.Oven.ReadTempAsync(ct); } catch { }

        BatchResults.Clear();
        var totalOkCount = 0;
        var totalFailCount = 0;
        var slotResults = new Dictionary<string, BatchSampleResult>();

        try
        {
            foreach (var (measure, measureKind) in selectedMeasures)
            {
                if (measureKind is null)
                {
                    Hist($"跳过 {measure}：不支持批量采集");
                    continue;
                }

                var col = $"{ManualLabel}_{measure}";
                var okCount = 0;
                var failCount = 0;

                await DacBatchSampler.SampleAllAsync(
                    _session.Context,
                    measureKind.Value,
                    col,
                    pressure,
                    temp,
                    ct,
                    (slot, v, ok) =>
                    {
                        if (ok) okCount++; else failCount++;

                        var valueStr = ok ? v.ToString("G6") : "失败";

                        Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!slotResults.ContainsKey(slot.Slot))
                            {
                                var newResult = new BatchSampleResult
                                {
                                    Time = DateTime.Now.ToString("HH:mm:ss"),
                                    Slot = slot.Slot
                                };
                                slotResults[slot.Slot] = newResult;
                                BatchResults.Add(newResult);
                            }

                            var result = slotResults[slot.Slot];

                            switch (measure)
                            {
                                case "Usig":
                                    result.UsigValue = valueStr;
                                    break;
                                case "UT":
                                    result.UtValue = valueStr;
                                    break;
                                case "Usource":
                                    result.UsourceValue = valueStr;
                                    break;
                                case "Isource":
                                    result.IsourceValue = valueStr;
                                    break;
                            }
                        }));
                    },
                    start,
                    end,
                    CollectionInterval);

                totalOkCount += okCount;
                totalFailCount += failCount;
                Hist($"批量采集 {measure} 完成：成功 {okCount}，失败 {failCount}（工位 {start}-{end}）");
            }

            // Sort results by slot number
            _ = Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                var sortedResults = BatchResults.OrderBy(r => r.Slot).ToList();
                BatchResults.Clear();
                foreach (var result in sortedResults)
                {
                    BatchResults.Add(result);
                }
            }));

            Hist($"批量采集全部完成：总成功 {totalOkCount}，总失败 {totalFailCount}");
        }
        catch (OperationCanceledException)
        {
            Hist($"批量采集已取消（已完成 {BatchResults.Count} 个工位）");
        }
        finally
        {
            _batchCts?.Dispose();
            _batchCts = null;
        }
    }

    private async Task SampleAsync(string[] slotNames)
    {
        var measureKind = DacBatchSampler.ParseMeasure(SelectedMeasure);
        if (measureKind is null) return;

        var col = $"{ManualLabel}_{SelectedMeasure}";
        float pressure = 0, temp = 25;
        try { pressure = await _session.Pressure.ReadPressureAsync(); } catch { }
        try { temp = await _session.Oven.ReadTempAsync(); } catch { }

        var nums = slotNames
            .Select(s => TryParseSlotNumber(s, out var n) ? n : _session.Slots.Entries.ToList().FindIndex(x => x.Slot == s) + 1)
            .Where(n => n >= 1)
            .ToList();
        if (nums.Count == 0) return;

        await DacBatchSampler.SampleAllAsync(
            _session.Context, measureKind.Value, col, pressure, temp,
            CancellationToken.None, null,
            nums.Min(), nums.Max(),
            CollectionInterval);

        Hist($"采集 {SelectedMeasure} 完成，{slotNames.Length} 工位 → 列 {col}");
    }

    private void OnTraffic(object? sender, BusEvent e)
    {
        var visible =
            (e.Direction == BusDirection.Tx   && IoShowTx)   ||
            (e.Direction == BusDirection.Rx   && IoShowRx)   ||
            (e.Direction == BusDirection.Info && IoShowInfo);
        if (!visible) return;

        // Render as a single line matching the look of ASLab's "数据I/O" panel.
        var line = $"{e.Time:HH:mm:ss.fff}  {e.Arrow}  {e.Device,-14}  {e.Payload}";
        DataIo.Post(line);
    }

    private void Hist(string s)
    {
        StatusText = s;
        AppLog.Info("Manual", s);
        var line = $"{DateTime.Now:HH:mm:ss}  {s}";
        History.Post(line);
    }

    public void Dispose()
    {
        DeviceBus.Traffic -= OnTraffic;
        _session.DevicesRebuilt -= OnSessionDevicesRebuilt;
        _batchCts?.Cancel();
        _batchCts?.Dispose();
        _batchCts = null;
        _frequencyCts?.Cancel();
        _frequencyCts?.Dispose();
        _frequencyCts = null;
    }
}

/// <summary>
/// One of the 8 valve indicators in 阀门控制. Click toggles state and emits TX.
/// </summary>
public sealed class ValveVm : ViewModelBase
{
    private readonly ManualViewModel _parent;
    private bool _updating;
    public int Index { get; }
    public string Label => Index == 0 ? "总阀" : $"阀{Index}";

    private bool _isOn;
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_updating)
            {
                SetField(ref _isOn, value);
                OnPropertyChanged(nameof(StateText));
                return;
            }
            if (!SetField(ref _isOn, value)) return;
            OnPropertyChanged(nameof(StateText));
            _ = ToggleAsync(value);
        }
    }
    public string StateText => _isOn ? "开" : "关";

    public ValveVm(ManualViewModel parent, int index)
    {
        _parent = parent;
        Index = index;
    }

    /// <summary>从外部设置状态（不触发继电器操作）。</summary>
    public void SetState(bool on)
    {
        _updating = true;
        IsOn = on;
        _updating = false;
    }

    private async Task ToggleAsync(bool value)
    {
        try
        {
            await _parent.ToggleValveAsync(Index, value);
        }
        catch (Exception ex)
        {
            AppDialog.Show("阀门操作失败：" + ex.Message, Label, MessageBoxButton.OK, MessageBoxImage.Warning);
            _updating = true;
            IsOn = !value;
            _updating = false;
        }
    }
}
