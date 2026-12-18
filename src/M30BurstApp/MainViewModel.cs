using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace M30BurstApp;

// ─── 命令 ───────────────────────────────────────────────────────────────────

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
    public event EventHandler? CanExecuteChanged;
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private bool _running;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => !_running && (_canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (_running) return;
        _running = true;
        RaiseCanExecuteChanged();
        try
        {
            await _execute();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("AsyncRelayCommand: " + ex);
        }
        finally
        {
            _running = false;
            RaiseCanExecuteChanged();
        }
    }

    public event EventHandler? CanExecuteChanged;
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

// ─── 数据模型 ───────────────────────────────────────────────────────────────

public sealed class BurstSample
{
    public int Index { get; init; }
    public double T { get; init; }
    public double Pressure { get; init; }
    public double Output { get; init; }
    public string Note { get; init; } = "";
}

/// <summary>一条爆破采样记录（压力 + 输出 + 时间戳），给表格绑定用。</summary>
public sealed class BurstSampleVm
{
    public int Index { get; init; }
    public double T { get; init; }
    public double Pressure { get; init; }
    public double Output { get; init; }
    public string Note { get; init; } = "";

    public string IndexText => Index.ToString(CultureInfo.InvariantCulture);
    public string TText => T.ToString("F3", CultureInfo.InvariantCulture);
    public string PressureText => double.IsNaN(Pressure) ? "--" : Pressure.ToString("F3", CultureInfo.InvariantCulture);
    public string OutputText => double.IsNaN(Output) ? "--" : Output.ToString("F3", CultureInfo.InvariantCulture);
}

/// <summary>曲线数据快照（已归一化到 0..1，绘制交给视图层）。</summary>
public sealed class BurstChartSeries
{
    public IReadOnlyList<(double X, double Y)> Pressure { get; init; } = Array.Empty<(double, double)>();
    public IReadOnlyList<(double X, double Y)> Output { get; init; } = Array.Empty<(double, double)>();
    public double TimeMax { get; init; }
    public double PressureMax { get; init; }
    public double OutputMax { get; init; }
    public int Count { get; init; }
}

// ─── 主 ViewModel ───────────────────────────────────────────────────────────

/// <summary>
/// 正面爆破独立小程序主逻辑：
///   · 压力表 CWY122 走 RS232（自定义协议 / MODBUS-RTU）读压力；
///   · 34461 走 VISA（GPIB / USB）发 CONF:VOLT + READ? 读输出电压；
///   · 后台线程一直连续同时采（两路并行，各自独立线程），UI 每 100ms 拉一次快照；
///   · 停止后自动存 CSV 到 data\正面爆破\。
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private const int DisplayRows = 400;
    private const int MaxChartPoints = 900;

    private readonly object _lock = new();
    private readonly List<BurstSample> _all = new();
    private readonly Queue<(DateTime Time, string Message)> _pendingLogs = new();
    private int _uiCursor;

    private PressureGauge? _gauge;
    private VisaDmm? _dmm;
    private CancellationTokenSource? _cts;

    // 运行时参数快照（开始采集时定死，运行中改界面不影响本轮）
    private double _targetHz = 10;
    private double _dropPercent = 30;
    private string _runUnit = "MPa";
    private bool _runSimulate;

    // 采样统计（_lock 保护）
    private int _index;
    private double _peakPressure;
    private double _peakPressureOutput;
    private double _maxOutput;
    private bool _hasPressure;
    private bool _hasOutput;
    private double _currentPressure = double.NaN;
    private double _currentOutput = double.NaN;
    private double _burstPressure;
    private double _burstOutput;
    private double _burstTime = double.NaN;
    private bool _burstDetected;
    private DateTime _startedAt;
    private string? _lastSavedFile;

    public MainViewModel()
    {
        var cfg = BurstConfig.Load();
        SerialNo = cfg.SerialNo;
        SampleHzText = cfg.SampleHz.ToString("G6", CultureInfo.InvariantCulture);
        DropPercentText = cfg.DropPercent.ToString("G6", CultureInfo.InvariantCulture);
        PressureUnit = string.IsNullOrWhiteSpace(cfg.PressureUnit) ? "MPa" : cfg.PressureUnit;
        Simulate = cfg.Simulate;
        GaugePort = cfg.GaugePort;
        GaugeBaudText = cfg.GaugeBaud.ToString(CultureInfo.InvariantCulture);
        GaugeAddressText = cfg.GaugeAddress.ToString(CultureInfo.InvariantCulture);
        SelectedProtocolIndex = (int)PressureGauge.ParseProtocol(cfg.GaugeProtocol);
        ModbusRegText = cfg.GaugeModbusReg.ToString(CultureInfo.InvariantCulture);
        DmmAddress = cfg.DmmAddress;
        DmmChannelText = cfg.DmmChannel;
        DmmReadCommand = cfg.DmmReadCommand;
        NplcText = cfg.DmmNplc > 0 ? cfg.DmmNplc.ToString("G4", CultureInfo.InvariantCulture) : "";

        StartCommand = new AsyncRelayCommand(StartAsync, () => !IsRunning);
        StopCommand = new RelayCommand(_ => _cts?.Cancel(), _ => IsRunning);
        SaveCommand = new RelayCommand(_ => SaveNow(false), _ => !IsRunning && Count > 0);
        OpenDataDirCommand = new RelayCommand(_ => OpenDataDir());
        RefreshPortsCommand = new RelayCommand(_ => RefreshPorts());
        ScanVisaCommand = new RelayCommand(_ => ScanVisa());
        ClearLogCommand = new RelayCommand(_ => LogText = "", _ => !IsRunning);
        BenchmarkCommand = new AsyncRelayCommand(BenchmarkAsync, () => !IsRunning);
    }

    // ─── 绑定属性 ───────────────────────────────────────────────────────────

    private string _serialNo = "";
    public string SerialNo { get => _serialNo; set => SetField(ref _serialNo, value); }

    private string _sampleHzText = "10";
    public string SampleHzText { get => _sampleHzText; set => SetField(ref _sampleHzText, value); }

    private string _dropPercentText = "30";
    public string DropPercentText { get => _dropPercentText; set => SetField(ref _dropPercentText, value); }

    private string _pressureUnit = "MPa";
    public string PressureUnit
    {
        get => _pressureUnit;
        set
        {
            if (!SetField(ref _pressureUnit, value)) return;
            OnPropertyChanged(nameof(MaxPressureLabel));
        }
    }

    public string MaxPressureLabel => $"最大压力 ({PressureUnit})";

    public ObservableCollection<string> PressureUnits { get; } = new() { "MPa", "kPa", "Pa" };
    public ObservableCollection<string> BaudOptions { get; } = new() { "9600", "19200", "38400", "57600", "115200" };
    public ObservableCollection<string> ProtocolOptions { get; } = new()
    {
        "自动探测", "浮点 :0183", "ASCII :0181", "压力+电流 :0188", "MODBUS 03",
    };
    public ObservableCollection<string> PortOptions { get; } = new();
    public ObservableCollection<string> VisaOptions { get; } = new();
    public ObservableCollection<BurstSampleVm> Samples { get; } = new();

    private string _gaugePort = "COM1";
    public string GaugePort { get => _gaugePort; set => SetField(ref _gaugePort, value); }

    private string _gaugeBaudText = "9600";
    public string GaugeBaudText { get => _gaugeBaudText; set => SetField(ref _gaugeBaudText, value); }

    private string _gaugeAddressText = "1";
    public string GaugeAddressText { get => _gaugeAddressText; set => SetField(ref _gaugeAddressText, value); }

    private int _selectedProtocolIndex;
    public int SelectedProtocolIndex
    {
        get => _selectedProtocolIndex;
        set
        {
            var v = Math.Clamp(value, 0, ProtocolOptions.Count - 1);
            SetField(ref _selectedProtocolIndex, v);
        }
    }

    private string _modbusRegText = "0";
    public string ModbusRegText { get => _modbusRegText; set => SetField(ref _modbusRegText, value); }

    private string _dmmAddress = "GPIB0::22::INSTR";
    public string DmmAddress { get => _dmmAddress; set => SetField(ref _dmmAddress, value); }

    private string _dmmChannelText = "";
    public string DmmChannelText { get => _dmmChannelText; set => SetField(ref _dmmChannelText, value); }

    private string _dmmReadCommand = "READ?";
    public string DmmReadCommand { get => _dmmReadCommand; set => SetField(ref _dmmReadCommand, value); }

    private string _nplcText = "";
    public string NplcText { get => _nplcText; set => SetField(ref _nplcText, value); }

    private bool _simulate;
    public bool Simulate { get => _simulate; set => SetField(ref _simulate, value); }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!SetField(ref _isRunning, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            (StartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            StopCommand?.RaiseCanExecuteChanged();
            SaveCommand?.RaiseCanExecuteChanged();
            ClearLogCommand?.RaiseCanExecuteChanged();
            BenchmarkCommand?.RaiseCanExecuteChanged();
        }
    }

    public bool IsIdle => !IsRunning;

    private string _status = "就绪：填好参数后点「开始采集」";
    public string Status { get => _status; set => SetField(ref _status, value); }

    private string _currentPressureText = "--";
    public string CurrentPressureText { get => _currentPressureText; set => SetField(ref _currentPressureText, value); }

    private string _currentOutputText = "--";
    public string CurrentOutputText { get => _currentOutputText; set => SetField(ref _currentOutputText, value); }

    private string _maxPressureText = "--";
    public string MaxPressureText { get => _maxPressureText; set => SetField(ref _maxPressureText, value); }

    private string _maxOutputText = "--";
    public string MaxOutputText { get => _maxOutputText; set => SetField(ref _maxOutputText, value); }

    private string _burstText = "未触发";
    public string BurstText { get => _burstText; set => SetField(ref _burstText, value); }

    private bool _burstFlag;
    public bool BurstFlag { get => _burstFlag; set => SetField(ref _burstFlag, value); }

    private int _sampleCount;
    public int SampleCount { get => _sampleCount; set => SetField(ref _sampleCount, value); }

    private string _elapsedText = "00:00:00";
    public string ElapsedText { get => _elapsedText; set => SetField(ref _elapsedText, value); }

    private string _actualHzText = "--";
    public string ActualHzText { get => _actualHzText; set => SetField(ref _actualHzText, value); }

    private string _logText = "";
    public string LogText { get => _logText; set => SetField(ref _logText, value); }

    private string _savedText = "";
    public string SavedText { get => _savedText; set => SetField(ref _savedText, value); }

    public AsyncRelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand OpenDataDirCommand { get; }
    public RelayCommand RefreshPortsCommand { get; }
    public RelayCommand ScanVisaCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public AsyncRelayCommand BenchmarkCommand { get; }

    private int Count { get { lock (_lock) return _all.Count; } }

    // ─── 界面辅助动作 ───────────────────────────────────────────────────────

    public void RefreshPorts()
    {
        var keep = GaugePort;
        var ports = new List<string>();
        try { ports.AddRange(SerialPort.GetPortNames().OrderBy(p => p, StringComparer.OrdinalIgnoreCase)); }
        catch { }
        if (!string.IsNullOrWhiteSpace(keep) && !ports.Contains(keep, StringComparer.OrdinalIgnoreCase))
            ports.Insert(0, keep);
        PortOptions.Clear();
        foreach (var p in ports) PortOptions.Add(p);
        GaugePort = keep;
        OnPropertyChanged(nameof(GaugePort));
    }

    private void ScanVisa()
    {
        Task.Run(() =>
        {
            var list = VisaDmm.ScanResources();
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                VisaOptions.Clear();
                foreach (var r in list) VisaOptions.Add(r);
                if (list.Length == 0)
                    Log("VISA 扫描：未发现 GPIB / USB 仪器（确认 NI-VISA 已安装、仪器已上电）");
                else
                    Log("VISA 扫描：" + string.Join("  |  ", list));
            }));
        });
    }

    /// <summary>
    /// 测速：按当前界面参数分别实测压力表（串口）与 34461（VISA）单次读数往返耗时，
    /// 算出平均 / 最快 / 最慢与最大采集频率，结果写日志。不保存数据。
    /// </summary>
    private async Task BenchmarkAsync()
    {
        if (IsRunning) return;
        if (Simulate)
        {
            Log("当前勾选了「模拟数据」，测速需连接真实设备：取消勾选后点「测速」");
            return;
        }

        if (!int.TryParse(GaugeBaudText, out var baud) || baud <= 0) baud = 9600;
        if (!int.TryParse(GaugeAddressText, out var addr) || addr < 1 || addr > 247) addr = 1;
        if (!int.TryParse(ModbusRegText, out var modbusReg) || modbusReg < 0) modbusReg = 0;
        if (!double.TryParse(NplcText, NumberStyles.Float, CultureInfo.InvariantCulture, out var nplc) || nplc < 0) nplc = 0;

        var port = GaugePort;
        var protocol = (GaugeProtocol)Math.Clamp(SelectedProtocolIndex, 0, 4);
        var dmmAddress = DmmAddress;
        var dmmChannel = DmmChannelText;
        var dmmRead = DmmReadCommand;

        Log("开始测速：压力表 + 34461 各连续读 50 次，结果写在日志里…");
        await Task.Run(() => RunBenchmark(port, baud, addr, protocol, modbusReg, dmmAddress, dmmChannel, dmmRead, nplc));
    }

    private void RunBenchmark(string port, int baud, int addr, GaugeProtocol protocol, int modbusReg,
        string dmmAddress, string dmmChannel, string dmmRead, double nplc)
    {
        const int samples = 50;

        // ─── 压力表 CWY122 ───
        try
        {
            using var gauge = new PressureGauge(port, baud, "N", addr, modbusReg);
            gauge.Open();
            gauge.Probe(protocol, m => Log(m));
            for (var i = 0; i < 3; i++) gauge.Read();   // 预热

            var times = new List<double>(samples);
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < samples && sw.Elapsed.TotalSeconds < 10; i++)
            {
                var t0 = sw.Elapsed.TotalMilliseconds;
                gauge.Read();
                times.Add(sw.Elapsed.TotalMilliseconds - t0);
            }

            var avg = times.Average();
            var min = times.Min();
            var max = times.Max();
            Log($"压力表测速：{times.Count} 次，平均 {avg:F1} ms（{1000 / avg:F1} Hz），最快 {min:F1} ms（{1000 / min:F1} Hz），最慢 {max:F1} ms（{1000 / max:F1} Hz）");
            Log($"→ 压力表最大采集频率约 {1000 / avg:F1} Hz（协议 {PressureGauge.ProtocolName(gauge.ActiveProtocol)}，{baud} bps）");
        }
        catch (Exception ex)
        {
            Log("压力表测速失败：" + ex.Message);
        }

        // ─── 34461 ───
        try
        {
            using var dmm = new VisaDmm(dmmAddress, dmmChannel, dmmRead, nplc, 5000);
            dmm.Open();
            dmm.ConfigureVoltage();
            for (var i = 0; i < 3; i++) dmm.ReadVoltage();

            var times = new List<double>(samples);
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < samples && sw.Elapsed.TotalSeconds < 10; i++)
            {
                var t0 = sw.Elapsed.TotalMilliseconds;
                dmm.ReadVoltage();
                times.Add(sw.Elapsed.TotalMilliseconds - t0);
            }

            var avg = times.Average();
            var min = times.Min();
            var max = times.Max();
            Log($"34461 测速：{times.Count} 次，平均 {avg:F1} ms（{1000 / avg:F1} Hz），最快 {min:F1} ms（{1000 / min:F1} Hz），最慢 {max:F1} ms（{1000 / max:F1} Hz）");
            Log($"→ 34461 最大采集频率约 {1000 / avg:F1} Hz（{(string.IsNullOrWhiteSpace(dmmChannel) ? "CONF:VOLT" : $"CONF:VOLT (@{dmmChannel})")} + {dmmRead}）");
        }
        catch (Exception ex)
        {
            Log("34461 测速失败：" + ex.Message);
        }
    }

    // ─── 开始 / 停止 ────────────────────────────────────────────────────────

    private async Task StartAsync()
    {
        if (IsRunning) return;

        if (!TryDouble(SampleHzText, out var hz) || hz < 0 || hz > 500)
        {
            Log("采样频率无效：请填 0（不限速）或大于 0 的数字（Hz）");
            return;
        }
        if (!TryDouble(DropPercentText, out var dropPercent) || dropPercent <= 0 || dropPercent >= 100)
        {
            Log("爆破判定压降无效：请填 1-99 之间的百分数");
            return;
        }
        if (!int.TryParse(GaugeBaudText, out var baud) || baud <= 0) baud = 9600;
        if (!int.TryParse(GaugeAddressText, out var addr) || addr < 1 || addr > 247) addr = 1;
        if (!int.TryParse(ModbusRegText, out var modbusReg) || modbusReg < 0) modbusReg = 0;
        if (!double.TryParse(NplcText, NumberStyles.Float, CultureInfo.InvariantCulture, out var nplc) || nplc < 0) nplc = 0;

        _targetHz = hz;
        _dropPercent = dropPercent;
        _runUnit = string.IsNullOrWhiteSpace(PressureUnit) ? "MPa" : PressureUnit.Trim();
        _runSimulate = Simulate;
        var simulate = _runSimulate;
        var unit = _runUnit;
        var protocol = (GaugeProtocol)Math.Clamp(SelectedProtocolIndex, 0, 4);
        var port = GaugePort;
        var dmmAddress = DmmAddress;
        var dmmChannel = DmmChannelText;
        var dmmRead = DmmReadCommand;

        // 保存当前界面参数，下次启动自动恢复
        new BurstConfig
        {
            SerialNo = SerialNo,
            SampleHz = hz,
            DropPercent = dropPercent,
            PressureUnit = unit,
            Simulate = simulate,
            GaugePort = port,
            GaugeBaud = baud,
            GaugeParity = "N",
            GaugeAddress = addr,
            GaugeProtocol = protocol.ToString(),
            GaugeModbusReg = modbusReg,
            DmmAddress = dmmAddress,
            DmmChannel = dmmChannel,
            DmmReadCommand = dmmRead,
            DmmNplc = nplc,
            DmmTimeoutMs = 5000,
        }.Save();

        ClearAll();
        _startedAt = DateTime.Now;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsRunning = true;

        try
        {
            Log($"开始连接设备（{(simulate ? "模拟模式" : "真实设备")}）…");
            await Task.Run(() => OpenDevices(simulate, port, baud, addr, protocol, modbusReg, dmmAddress, dmmChannel, dmmRead, nplc), ct);

            Status = "采集中…";
            Log(hz > 0
                ? $"开始连续采集：目标 {hz:G4} Hz，压力单位 {unit}，爆破压降 {dropPercent:G3}%"
                : $"开始连续采集：不限速（尽可能快），压力单位 {unit}，爆破压降 {dropPercent:G3}%");

            await Task.Run(() => Loop(ct), ct);
            Log("采集已停止");
        }
        catch (OperationCanceledException)
        {
            Log("采集已停止");
        }
        catch (Exception ex)
        {
            Log("采集失败：" + ex.Message);
            WriteErrorLog(ex.ToString());
        }
        finally
        {
            CloseDevices();
            _cts?.Dispose();
            _cts = null;
            IsRunning = false;
            RefreshUi();

            if (Count > 0)
            {
                SaveNow(true);
            }
            else if (!Status.Contains("失败", StringComparison.Ordinal))
            {
                // 连接/打开失败时保留 RefreshUi 从日志带出的错误信息，别被这句覆盖
                Status = "已停止（没有采到数据）";
            }
        }
    }

    private void OpenDevices(bool simulate, string port, int baud, int addr, GaugeProtocol protocol,
        int modbusReg, string dmmAddress, string dmmChannel, string dmmRead, double nplc)
    {
        if (simulate)
        {
            Log("模拟模式：不打开任何设备，压力 / 电压按爆破曲线生成");
            return;
        }

        // 1) 压力表 CWY122（RS232）
        var gauge = new PressureGauge(port, baud, "N", addr, modbusReg);
        try
        {
            gauge.Open();
            Log($"压力表串口已打开：{gauge.PortName} {baud} 8N1 地址 {addr}");
            gauge.Probe(protocol, m => Log(m));
            _gauge = gauge;
        }
        catch
        {
            gauge.Dispose();
            throw;
        }

        // 2) 34461 万用表（VISA）
        var dmm = new VisaDmm(dmmAddress, dmmChannel, dmmRead, nplc, 5000);
        try
        {
            dmm.Open();
            dmm.ConfigureVoltage();
            Log(string.IsNullOrWhiteSpace(dmm.Idn)
                ? $"34461 已连接：{dmmAddress}，{(string.IsNullOrWhiteSpace(dmmChannel) ? "CONF:VOLT" : $"CONF:VOLT (@{dmmChannel})")}，读数指令 {dmmRead}"
                : $"34461 已连接：{dmm.Idn} @ {dmmAddress}，{(string.IsNullOrWhiteSpace(dmmChannel) ? "CONF:VOLT" : $"CONF:VOLT (@{dmmChannel})")}，读数指令 {dmmRead}");
            _dmm = dmm;
        }
        catch
        {
            dmm.Dispose();
            throw;
        }
    }

    private void CloseDevices()
    {
        try { _gauge?.Dispose(); } catch { }
        try { _dmm?.Dispose(); } catch { }
        _gauge = null;
        _dmm = null;
    }

    /// <summary>后台采集循环：压力表与 34461 各自独立线程并行读，按目标频率节拍。</summary>
    private void Loop(CancellationToken ct)
    {
        var period = _targetHz > 0 ? 1.0 / _targetHz : 0;
        var sw = Stopwatch.StartNew();
        var simSw = Stopwatch.StartNew();
        var pressureErrors = 0;
        var outputErrors = 0;
        var lastSlowLog = 0.0;

        while (!ct.IsCancellationRequested)
        {
            var cycleStart = sw.Elapsed.TotalSeconds;
            double pressure = double.NaN;
            double output = double.NaN;

            if (_runSimulate)
            {
                var st = simSw.Elapsed.TotalSeconds;
                (pressure, output) = SimulateSample(st);
                if (ct.WaitHandle.WaitOne(10)) break;
            }
            else
            {
                var gauge = _gauge!;
                var dmm = _dmm!;

                // 两路并行：串口读压力 / VISA 读 34461，互不等待
                var pTask = Task.Run(() =>
                {
                    try
                    {
                        var v = gauge.Read();
                        var unit = gauge.LastUnit;
                        return (Value: PressureGauge.ConvertPressure(v, unit, _runUnit), Unit: unit, Error: (string?)null);
                    }
                    catch (Exception ex)
                    {
                        return (Value: double.NaN, Unit: "", Error: (string?)ex.Message);
                    }
                }, ct);

                var uTask = Task.Run(() =>
                {
                    try
                    {
                        var v = dmm.ReadVoltage() * 1000.0;   // V → mV
                        return (Value: v, Error: (string?)null);
                    }
                    catch (Exception ex)
                    {
                        return (Value: double.NaN, Error: (string?)ex.Message);
                    }
                }, ct);

                try
                {
                    Task.WhenAll(pTask, uTask).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var pr = pTask.Result;
                var ur = uTask.Result;
                if (pr.Error is null) pressure = pr.Value;
                else if (pressureErrors++ % 20 == 0) Log($"读压力失败：{pr.Error}");

                if (ur.Error is null) output = ur.Value;
                else if (outputErrors++ % 20 == 0) Log($"读输出失败：{ur.Error}");
            }

            var t = sw.Elapsed.TotalSeconds;
            Record(t, pressure, output);

            if (period > 0)
            {
                var spent = sw.Elapsed.TotalSeconds - cycleStart;
                var wait = period - spent;
                if (wait > 0.005)
                {
                    if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(wait))) break;
                }
                else if (wait < -period * 2 && t - lastSlowLog > 5)
                {
                    lastSlowLog = t;
                    Log($"设备往返耗时 {spent * 1000:F0} ms，实际约 {1.0 / Math.Max(spent, 1e-6):F2} Hz（低于设定 {_targetHz:G4} Hz）");
                }
            }
        }
    }

    /// <summary>模拟爆破：2.5 秒前压力线性升到 60，随后跌到 0.15；电压 = 压力 × 50 mV/MPa。</summary>
    private static (double Pressure, double Output) SimulateSample(double t)
    {
        const double burstAt = 2.5;
        const double peak = 60.0;
        double p = t < burstAt ? peak * (t / burstAt) : 0.15 + 0.02 * Math.Sin(t * 9);
        var noise = (Random.Shared.NextDouble() - 0.5) * 0.2;
        p = Math.Max(0, p + noise);
        var mv = Math.Max(0, p * 50.0 + noise * 5.0);
        return (p, mv);
    }

    private void Record(double t, double pressure, double output)
    {
        string? logMessage = null;
        lock (_lock)
        {
            _index++;
            var note = "";

            if (!double.IsNaN(pressure))
            {
                _hasPressure = true;
                _currentPressure = pressure;
                if (pressure > _peakPressure)
                {
                    _peakPressure = pressure;
                    _peakPressureOutput = output;
                }
                else if (!_burstDetected && _index > 5 && _peakPressure > 0 &&
                         pressure < _peakPressure * (1.0 - _dropPercent / 100.0))
                {
                    _burstDetected = true;
                    _burstPressure = _peakPressure;
                    _burstOutput = double.IsNaN(_peakPressureOutput) ? _maxOutput : _peakPressureOutput;
                    _burstTime = t;
                    note = "爆破";
                    logMessage = $"★ 判定爆破：压力由峰值 {_burstPressure:F3} {_runUnit} 跌到 {pressure:F3}（回落超过 {_dropPercent:G3}%），输出 {_burstOutput:F3} mV";
                }
            }

            if (!double.IsNaN(output))
            {
                _hasOutput = true;
                _currentOutput = output;
                if (output > _maxOutput) _maxOutput = output;
            }

            _all.Add(new BurstSample { Index = _index, T = t, Pressure = pressure, Output = output, Note = note });
        }

        if (logMessage is not null) Log(logMessage);
    }

    // ─── UI 刷新（UI 线程每 100ms 调一次） ───────────────────────────────────

    public void RefreshUi()
    {
        List<BurstSample>? fresh;
        int count;
        double peak, maxOut, burstP, burstOut, burstTime, curP, curU, lastT;
        bool hasP, hasU, burstDetected;

        lock (_lock)
        {
            count = _index;
            fresh = count > _uiCursor ? _all.GetRange(_uiCursor, count - _uiCursor) : null;
            _uiCursor = count;
            peak = _peakPressure;
            maxOut = _maxOutput;
            burstP = _burstPressure;
            burstOut = _burstOutput;
            burstTime = _burstTime;
            burstDetected = _burstDetected;
            curP = _currentPressure;
            curU = _currentOutput;
            hasP = _hasPressure;
            hasU = _hasOutput;
            lastT = _all.Count > 0 ? _all[^1].T : 0;
        }

        if (fresh is not null)
        {
            foreach (var s in fresh)
            {
                Samples.Add(new BurstSampleVm
                {
                    Index = s.Index, T = s.T, Pressure = s.Pressure, Output = s.Output, Note = s.Note,
                });
            }
            while (Samples.Count > DisplayRows) Samples.RemoveAt(0);
        }

        SampleCount = count;
        MaxPressureText = hasP ? peak.ToString("F3", CultureInfo.InvariantCulture) : "--";
        MaxOutputText = hasU ? maxOut.ToString("F3", CultureInfo.InvariantCulture) : "--";
        CurrentPressureText = double.IsNaN(curP) ? "--" : curP.ToString("F3", CultureInfo.InvariantCulture);
        CurrentOutputText = double.IsNaN(curU) ? "--" : curU.ToString("F3", CultureInfo.InvariantCulture);
        ElapsedText = TimeSpan.FromSeconds(lastT).ToString(@"hh\:mm\:ss");
        ActualHzText = lastT > 0 ? (count / lastT).ToString("F2", CultureInfo.InvariantCulture) : "--";

        if (burstDetected)
        {
            BurstFlag = true;
            BurstText = $"已爆破 @ {burstTime:F2}s　压力 {burstP:F3} {_runUnit}　输出 {burstOut:F3} mV";
        }
        else
        {
            BurstFlag = false;
            BurstText = "未触发";
        }

        // 日志队列
        List<(DateTime Time, string Message)> logs;
        lock (_lock)
        {
            if (_pendingLogs.Count == 0) logs = new List<(DateTime, string)>();
            else
            {
                logs = new List<(DateTime, string)>(_pendingLogs);
                _pendingLogs.Clear();
            }
        }
        if (logs.Count > 0)
        {
            var lines = (LogText.Length == 0 ? Enumerable.Empty<string>() : LogText.Split(Environment.NewLine))
                .Concat(logs.Select(l => $"{l.Time:HH:mm:ss}  {l.Message}"))
                .TakeLast(300);
            LogText = string.Join(Environment.NewLine, lines);
            Status = logs[^1].Message;
        }
    }

    /// <summary>爆破时刻在时间轴上的位置（0..1）；未爆破返回 -1。</summary>
    public double BurstRatio
    {
        get
        {
            lock (_lock)
            {
                if (double.IsNaN(_burstTime) || _all.Count == 0) return -1;
                var total = Math.Max(_all[^1].T, 1e-6);
                return Math.Clamp(_burstTime / total, 0, 1);
            }
        }
    }

    /// <summary>曲线快照：按最大值归一化到 0..1，超量抽稀。</summary>
    public BurstChartSeries BuildChartSeries()
    {
        lock (_lock)
        {
            if (_all.Count == 0) return new BurstChartSeries();

            var timeMax = Math.Max(_all[^1].T, 1e-6);
            var pressureMax = NiceMax(_peakPressure);
            var outputMax = NiceMax(_maxOutput);
            var step = Math.Max(1, _all.Count / MaxChartPoints);
            var pressure = new List<(double, double)>(_all.Count / step + 2);
            var output = new List<(double, double)>(_all.Count / step + 2);

            for (var i = 0; i < _all.Count; i += step)
            {
                var s = _all[i];
                var x = Math.Clamp(s.T / timeMax, 0, 1);
                if (!double.IsNaN(s.Pressure))
                    pressure.Add((x, Math.Clamp(s.Pressure / pressureMax, 0, 1)));
                if (!double.IsNaN(s.Output))
                    output.Add((x, Math.Clamp(s.Output / outputMax, 0, 1)));
            }

            var last = _all[^1];
            if (!double.IsNaN(last.Pressure))
                pressure.Add((1, Math.Clamp(last.Pressure / pressureMax, 0, 1)));
            if (!double.IsNaN(last.Output))
                output.Add((1, Math.Clamp(last.Output / outputMax, 0, 1)));

            return new BurstChartSeries
            {
                Pressure = pressure,
                Output = output,
                TimeMax = timeMax,
                PressureMax = pressureMax,
                OutputMax = outputMax,
                Count = _all.Count,
            };
        }
    }

    // ─── 保存 ───────────────────────────────────────────────────────────────

    private void SaveNow(bool auto)
    {
        List<BurstSample> snapshot;
        lock (_lock)
        {
            if (_all.Count == 0) return;
            snapshot = new List<BurstSample>(_all);
        }

        try
        {
            var dir = BurstPaths.DataDir;
            Directory.CreateDirectory(dir);
            var serial = string.IsNullOrWhiteSpace(SerialNo) ? "无编号" : SafeFileName(SerialNo);
            var path = Path.Combine(dir, $"{serial} 正面爆破 {DateTime.Now:yyyyMMdd HHmmss}.csv");

            double peak, maxOut, burstP, burstOut, burstTime;
            bool burstDetected;
            lock (_lock)
            {
                peak = _peakPressure;
                maxOut = _maxOutput;
                burstP = _burstPressure;
                burstOut = _burstOutput;
                burstTime = _burstTime;
                burstDetected = _burstDetected;
            }
            var lastT = snapshot[^1].T;

            using (var sw = new StreamWriter(path, false, Encoding.UTF8))
            {
                sw.WriteLine("# 正面爆破测试");
                sw.WriteLine($"# 编号,{Csv(SerialNo)}");
                sw.WriteLine($"# 起始时间,{_startedAt:yyyy-MM-dd HH:mm:ss}");
                sw.WriteLine($"# 结束时间,{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sw.WriteLine($"# 目标采样频率(Hz),{Csv(SampleHzText)}");
                sw.WriteLine($"# 实测采样频率(Hz),{(lastT > 0 ? (snapshot.Count / lastT).ToString("F2", CultureInfo.InvariantCulture) : "")}");
                sw.WriteLine($"# 采样点数,{snapshot.Count}");
                sw.WriteLine($"# 压力单位,{Csv(_runUnit)}");
                sw.WriteLine($"# 压力表,{Csv(GaugePort)} / {Csv(Simulate ? "模拟" : "CWY122 RS232")} / {Csv(ProtocolOptions[Math.Clamp(SelectedProtocolIndex, 0, 4)])}");
                sw.WriteLine($"# 34461,{Csv(Simulate ? "模拟" : DmmAddress)} / 通道 {Csv(DmmChannelText)} / {Csv(DmmReadCommand)}");
                sw.WriteLine($"# 最大压力({_runUnit}),{F(peak)}");
                sw.WriteLine($"# 最大输出(mV),{F(maxOut)}");
                sw.WriteLine($"# 爆破判定压降(%),{Csv(DropPercentText)}");
                sw.WriteLine($"# 爆破压力({_runUnit}),{(burstDetected ? F(burstP) : "")}");
                sw.WriteLine($"# 爆破输出(mV),{(burstDetected ? F(burstOut) : "")}");
                sw.WriteLine($"# 爆破时刻(s),{(burstDetected ? F(burstTime) : "")}");
                sw.WriteLine("#");
                sw.WriteLine($"序号,时间(s),压力({_runUnit}),输出(mV),备注");
                foreach (var s in snapshot)
                {
                    sw.WriteLine(string.Join(",", new[]
                    {
                        s.Index.ToString(CultureInfo.InvariantCulture),
                        F(s.T),
                        double.IsNaN(s.Pressure) ? "" : F(s.Pressure),
                        double.IsNaN(s.Output) ? "" : F(s.Output),
                        Csv(s.Note),
                    }));
                }
            }

            _lastSavedFile = path;
            SavedText = Path.GetFileName(path);
            Log($"{(auto ? "自动" : "手动")}保存：{path}");
        }
        catch (Exception ex)
        {
            Log("保存失败：" + ex.Message);
            WriteErrorLog("保存失败：" + ex);
        }
    }

    private void OpenDataDir()
    {
        try
        {
            var dir = BurstPaths.DataDir;
            if (!string.IsNullOrWhiteSpace(_lastSavedFile))
            {
                var parent = Path.GetDirectoryName(_lastSavedFile);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent)) dir = parent;
            }
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("打开数据目录失败：" + ex.Message);
        }
    }

    // ─── 清理 / 日志 / 工具 ─────────────────────────────────────────────────

    private void ClearAll()
    {
        lock (_lock)
        {
            _all.Clear();
            _index = 0;
            _uiCursor = 0;
            _peakPressure = 0;
            _peakPressureOutput = 0;
            _maxOutput = 0;
            _hasPressure = false;
            _hasOutput = false;
            _currentPressure = double.NaN;
            _currentOutput = double.NaN;
            _burstPressure = 0;
            _burstOutput = 0;
            _burstTime = double.NaN;
            _burstDetected = false;
            _pendingLogs.Clear();
        }
        Samples.Clear();
        SampleCount = 0;
        MaxPressureText = "--";
        MaxOutputText = "--";
        CurrentPressureText = "--";
        CurrentOutputText = "--";
        ElapsedText = "00:00:00";
        ActualHzText = "--";
        BurstFlag = false;
        BurstText = "未触发";
        SavedText = "";
        LogText = "";
    }

    private void Log(string message)
    {
        lock (_lock)
        {
            _pendingLogs.Enqueue((DateTime.Now, message));
        }
        Debug.WriteLine("[BurstApp] " + message);
    }

    private static void WriteErrorLog(string text)
    {
        try
        {
            Directory.CreateDirectory(BurstPaths.LogDir);
            File.AppendAllText(Path.Combine(BurstPaths.LogDir, $"burst-{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:HH:mm:ss.fff}  {text}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }

    private static double NiceMax(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) return 1;
        var pow = Math.Pow(10, Math.Floor(Math.Log10(value)));
        var mant = value / pow;
        var nice = mant <= 1 ? 1.0 : mant <= 2 ? 2.0 : mant <= 2.5 ? 2.5 : mant <= 5 ? 5.0 : 10.0;
        return nice * pow;
    }

    private static string F(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) ? "" : value.ToString("G7", CultureInfo.InvariantCulture);

    private static bool TryDouble(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);

    private static string Csv(string? value)
    {
        value ??= "";
        return value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    private static string SafeFileName(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string((text ?? "").Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "无编号" : safe;
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        CloseDevices();
    }

    // ─── INotifyPropertyChanged ─────────────────────────────────────────────

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
