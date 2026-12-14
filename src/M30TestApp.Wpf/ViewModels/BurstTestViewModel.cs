using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using M30TestApp.Core;
using M30TestApp.Core.Common;
using M30TestApp.Core.Config;
using M30TestApp.Core.Devices;
using M30TestApp.Wpf.Mvvm;

namespace M30TestApp.Wpf.ViewModels;

/// <summary>一条爆破采样记录（压力 + 输出 + 时间戳）。</summary>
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
    public IReadOnlyList<Point> Pressure { get; init; } = Array.Empty<Point>();
    public IReadOnlyList<Point> Output { get; init; } = Array.Empty<Point>();
    public double TimeMax { get; init; }
    public double PressureMax { get; init; }
    public double OutputMax { get; init; }
    public int Count { get; init; }
}

/// <summary>
/// 正面爆破测试（2026-12-14 新增）。
///
/// 用途：样件装在夹具上，压力一路往上加，输出（973 采到的电压 mV）跟着涨；
/// 样件被压爆的一瞬间，压力与输出会同时掉回 0 —— 要抓的就是这个拐点。
///
/// 和自动测试的区别：
///   · 不跑温度点 / 不跑压力点，只按「采样频率」连续读压力控制器 + 973 万用表；
///   · 采样频率由现场填（实际能跑多快取决于压力控制器与 973 的往返时间，界面显示实测值）；
///   · 不做自动判定合格，只记录最大压力 / 最大输出 / 爆破点，数据存 CSV。
///
/// 线程模型：采样循环跑在 UI 线程（设备读全是 async，await 期间不阻塞界面），
/// 与 QuickTestViewModel 一致 —— 这样属性更新和 ObservableCollection 都不用跨线程封送。
/// </summary>
public sealed class BurstTestViewModel : ViewModelBase, IDisposable
{
    private const int DisplayRows = 400;      // 表格最多留这么多行，全量数据另存
    private const int MaxChartPoints = 900;   // 曲线最多画这么多点，超出按步长抽稀

    private readonly TestSession _session;
    private readonly List<BurstSampleVm> _all = new();
    private CancellationTokenSource? _cts;

    private double _peakPressure;
    private double _peakPressureOutput;
    private double _maxOutput;
    private bool _hasPressure;
    private bool _hasOutput;
    private double _burstPressure;
    private double _burstOutput;
    private double _burstTime = double.NaN;
    private bool _burstDetected;
    private DateTime _startedAt;
    private int _index;
    private string? _lastSavedFile;

    public ObservableCollection<BurstSampleVm> Samples { get; } = new();
    public ObservableCollection<string> UnitOptions { get; } = new();
    public ObservableCollection<string> ChannelOptions { get; } = new();
    public ObservableCollection<string> PressureUnits { get; } = new() { "kPa", "MPa" };

    // ─── 参数 ───────────────────────────────────────────────────────────────
    private string _serialNo = "";
    /// <summary>测试编号（文件名 + CSV 表头都用它）。</summary>
    public string SerialNo { get => _serialNo; set => SetField(ref _serialNo, value); }

    private string _sampleHzText = "2";
    /// <summary>目标采样频率（Hz）。实际能不能跑到看设备往返时间，界面显示实测值。</summary>
    public string SampleHzText { get => _sampleHzText; set => SetField(ref _sampleHzText, value); }

    private string _dropPercentText = "30";
    /// <summary>爆破判定：压力从峰值回落超过这个百分比就记为爆破点。</summary>
    public string DropPercentText { get => _dropPercentText; set => SetField(ref _dropPercentText, value); }

    private int _selectedUnitIndex;
    public int SelectedUnitIndex
    {
        get => _selectedUnitIndex;
        set
        {
            // ComboBox 清空 ItemsSource 时会回写 -1，别让它留下来
            if (!SetField(ref _selectedUnitIndex, Math.Max(0, value))) return;
            OnPropertyChanged(nameof(SelectedUnitText));
        }
    }

    public string SelectedUnitText => UnitOptions.ElementAtOrDefault(SelectedUnitIndex) ?? "973-1";

    private string _selectedChannel = "101";
    public string SelectedChannel { get => _selectedChannel; set => SetField(ref _selectedChannel, value); }

    private string _pressureUnit = "kPa";
    public string PressureUnit { get => _pressureUnit; set => SetField(ref _pressureUnit, value); }

    // ─── 运行状态 ───────────────────────────────────────────────────────────
    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (!SetField(ref _isRunning, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            // AsyncRelayCommand 走 CommandManager.RequerySuggested，没有 RaiseCanExecuteChanged
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsIdle => !IsRunning;

    private string _status = "就绪：填好编号与采样频率后点「开始采集」";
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
    /// <summary>是否已判定爆破（界面用来把爆破值染红）。</summary>
    public bool BurstFlag { get => _burstFlag; set => SetField(ref _burstFlag, value); }

    private int _sampleCount;
    public int SampleCount { get => _sampleCount; set => SetField(ref _sampleCount, value); }

    private string _elapsedText = "00:00:00";
    public string ElapsedText { get => _elapsedText; set => SetField(ref _elapsedText, value); }

    private string _actualHzText = "--";
    public string ActualHzText { get => _actualHzText; set => SetField(ref _actualHzText, value); }

    private string _logText = "";
    public string LogText { get => _logText; private set => SetField(ref _logText, value); }

    private string _targetPressureText = "";
    /// <summary>加压目标值。采集中也能改 —— 现场就是一边采一边把压力往上顶。</summary>
    public string TargetPressureText { get => _targetPressureText; set => SetField(ref _targetPressureText, value); }

    private string _savedText = "";
    public string SavedText { get => _savedText; set => SetField(ref _savedText, value); }

    public string PlanName => _session.Plan.Name;
    public string SensorName => string.IsNullOrWhiteSpace(_session.Plan.SensorType)
        ? _session.Plan.Name : _session.Plan.SensorType;

    public AsyncRelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand OpenDataDirCommand { get; }
    public RelayCommand ClearCommand { get; }
    /// <summary>加压 / 泄压：采集过程中把压力往上顶，不用切到手动调试页。</summary>
    public AsyncRelayCommand SetPressureCommand { get; }
    public AsyncRelayCommand VentCommand { get; }

    public BurstTestViewModel(TestSession session)
    {
        _session = session;
        _pressureUnit = string.IsNullOrWhiteSpace(session.Plan.PressureUnit) ? "kPa" : session.Plan.PressureUnit;

        StartCommand = new AsyncRelayCommand(StartAsync, () => !IsRunning) { Source = "BurstTest" };
        StopCommand = new RelayCommand(_ => _cts?.Cancel(), _ => IsRunning);
        SaveCommand = new RelayCommand(_ => SaveNow(auto: false), _ => !IsRunning && _all.Count > 0);
        OpenDataDirCommand = new RelayCommand(_ => OpenDataDir());
        ClearCommand = new RelayCommand(_ => ClearAll(), _ => !IsRunning);
        SetPressureCommand = new AsyncRelayCommand(SetPressureAsync) { Source = "BurstTest" };
        VentCommand = new AsyncRelayCommand(VentAsync) { Source = "BurstTest" };

        BuildOptions();
        session.Reconfigured += OnSessionReconfigured;
    }

    private void OnSessionReconfigured(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(PlanName));
        OnPropertyChanged(nameof(SensorName));
        if (!string.IsNullOrWhiteSpace(_session.Plan.PressureUnit))
            PressureUnit = _session.Plan.PressureUnit;
        BuildOptions();
    }

    /// <summary>973 台号 / 电压通道候选。台数取实际识别到的，通道取 [DmmAutoTest] 配置。</summary>
    private void BuildOptions()
    {
        var units = Math.Max(1, _session.Dmms.Count);
        UnitOptions.Clear();
        for (var i = 0; i < units; i++) UnitOptions.Add($"973-{i + 1}");

        var cfg = DmmAutoChannelConfig.Load(_session.Context.Settings);
        ChannelOptions.Clear();
        for (var i = 0; i < Math.Max(1, cfg.SlotsPerUnit); i++)
            ChannelOptions.Add((cfg.VoltageStart + i).ToString(CultureInfo.InvariantCulture));
        if (!ChannelOptions.Contains(SelectedChannel))
            SelectedChannel = ChannelOptions.FirstOrDefault() ?? "101";

        // 重建候选后必须**强制**把选中项推回界面：
        // ItemsSource.Clear() 会把 ComboBox 的 SelectedIndex 置成 -1 并回写 VM，
        // 而 -1 再改回 0 时 SetField 认为没变化、不发通知 —— 台号下拉就空着了
        // （现场截图里「973 台号」是空的，就是这个原因）。
        _selectedUnitIndex = Math.Clamp(_selectedUnitIndex, 0, UnitOptions.Count - 1);
        OnPropertyChanged(nameof(SelectedUnitIndex));
        OnPropertyChanged(nameof(SelectedUnitText));
    }

    // ─── 开始 / 停止 ────────────────────────────────────────────────────────
    private async Task StartAsync()
    {
        if (!TryDouble(SampleHzText, out var hz) || hz <= 0)
        {
            Status = "采样频率无效";
            Log("采样频率无效，请填大于 0 的数字（单位 Hz）");
            return;
        }
        // 设备往返一次就要几十毫秒，50Hz 是软件上限；实际能不能跑到看设备，
        // 界面会显示实测频率（跑不到就自动降频，不会硬撑）。
        hz = Math.Clamp(hz, 0.1, 50);

        if (!TryDouble(DropPercentText, out var dropPercent) || dropPercent <= 0 || dropPercent >= 100)
        {
            Status = "爆破判定压降无效";
            Log("爆破判定压降请填 1-99 之间的百分数");
            return;
        }

        if (_session.Pressure is null)
        {
            Status = "未配置压力控制器";
            Log("未配置压力控制器，无法采集压力");
            return;
        }

        IDmm dmm;
        if (_session.Dmms.Count == 0)
        {
            Status = "未配置 DAQ973A";
            Log("未配置 DAQ973A（万用表），无法采集输出");
            return;
        }
        dmm = _session.Dmms[Math.Clamp(SelectedUnitIndex, 0, _session.Dmms.Count - 1)];

        var channel = string.IsNullOrWhiteSpace(SelectedChannel) ? "101" : SelectedChannel.Trim();

        ClearAll();
        IsRunning = true;
        _startedAt = DateTime.Now;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            Status = "正在连接设备…";
            Log($"方案 {PlanName} · 型号 {SensorName}");
            Log($"目标采样频率 {hz:G4} Hz，973 通道 {channel}（{SelectedUnitText}），压力单位 {PressureUnit}");

            await _session.Pressure.OpenAsync(ct);
            await _session.Pressure.SetMeasureAsync(ct);
            await _session.Pressure.SetPressureTypeAsync(_session.Plan.DefaultPressureType, ct);
            Log($"压力控制器已连接，测量类型 {_session.Plan.DefaultPressureType}");

            if (dmm.State != ConnectionState.Connected)
                await dmm.OpenAsync(ct);
            // 只配置一次量程：每轮都发 CONF:VOLT 会白白多一个往返，采样率上不去。
            await dmm.ConfigureVoltageChannelAsync(channel, ct);
            Log($"973 已就绪，通道 {channel} 电压档");

            Status = "采集中…";
            Log("开始连续采集，点「停止并保存」结束");
            await SampleLoopAsync(dmm, channel, hz, dropPercent, ct);
        }
        catch (OperationCanceledException)
        {
            Log("采集已停止");
        }
        catch (Exception ex)
        {
            Status = "失败：" + ex.Message;
            AppLog.Error("Burst", ex.ToString());
            Log("采集失败：" + ex.Message);
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
            UpdateSummary();
            if (_all.Count > 0)
            {
                Status = "已停止，正在保存…";
                SaveNow(auto: true);
            }
            else
            {
                Status = "已停止（没有采到数据）";
            }
        }
    }

    /// <summary>加压：把目标压力下发给压力控制器。采集中随时可点，采样循环不会被打断。</summary>
    private async Task SetPressureAsync()
    {
        if (_session.Pressure is null)
        {
            Log("未配置压力控制器");
            return;
        }
        if (!TryDouble(TargetPressureText, out var target))
        {
            Log("目标压力输入无效");
            return;
        }

        try
        {
            if (_session.Pressure.State != ConnectionState.Connected)
                await _session.Pressure.OpenAsync();
            await _session.Pressure.SetPressureTypeAsync(_session.Plan.DefaultPressureType);
            var precision = _session.Plan.Precision > 0 ? _session.Plan.Precision : 0.05f;
            await _session.Pressure.SetPressureAsync((float)target, PressureUnit, precision);
            Log($"下发目标压力 {target:G6} {PressureUnit}（精度 {precision:G4}）");
        }
        catch (Exception ex)
        {
            Log("加压失败：" + ex.Message);
            AppLog.Error("Burst", $"加压失败：{ex}");
        }
    }

    private async Task VentAsync()
    {
        if (_session.Pressure is null)
        {
            Log("未配置压力控制器");
            return;
        }
        try
        {
            if (_session.Pressure.State != ConnectionState.Connected)
                await _session.Pressure.OpenAsync();
            await _session.Pressure.VentAsync();
            Log("已泄压");
        }
        catch (Exception ex)
        {
            Log("泄压失败：" + ex.Message);
            AppLog.Error("Burst", $"泄压失败：{ex}");
        }
    }

    /// <summary>
    /// 连续采样循环。每一轮：读压力 → 读输出 → 记账 → 按周期补偿等待。
    /// 设备读慢了就自然降频，实测频率显示在界面上，不强行补采。
    /// </summary>
    private async Task SampleLoopAsync(IDmm dmm, string channel, double hz, double dropPercent, CancellationToken ct)
    {
        var period = 1.0 / hz;
        var sw = Stopwatch.StartNew();
        var lastUiTick = 0.0;
        var pressureErrors = 0;
        var outputErrors = 0;

        // 两台设备都在 GPIB 上时并行读：一次循环的耗时从「压力 + 输出」降到「较慢的那个」，
        // 实际采样率大约翻倍。串口（SharedSerialPort 共用同一个 SerialPort 实例）必须串行，
        // 两个线程同时读写一个串口会把报文搅乱。
        var parallel = IsGpib(_session.Pressure.Address) && IsGpib(dmm.Address);
        Log(parallel
            ? "压力与 973 都在 GPIB 上，采用并行读取（采样率约翻倍）"
            : "压力或 973 走串口，采用串行读取");

        while (!ct.IsCancellationRequested)
        {
            var cycleStart = sw.Elapsed.TotalSeconds;

            double pressure;
            double output;

            if (parallel)
            {
                var pTask = TryReadPressureAsync(ct);
                var uTask = TryReadOutputAsync(dmm, channel, ct);
                await Task.WhenAll(pTask, uTask);
                var (p, pErr) = await pTask;
                var (u, uErr) = await uTask;
                pressure = p;
                output = u;
                if (pErr is not null && pressureErrors++ % 20 == 0) Log($"读压力失败：{pErr}");
                if (uErr is not null && outputErrors++ % 20 == 0) Log($"读输出失败：{uErr}");
            }
            else
            {
                var (p, pErr) = await TryReadPressureAsync(ct);
                if (pErr is not null && pressureErrors++ % 20 == 0) Log($"读压力失败：{pErr}");
                var (u, uErr) = await TryReadOutputAsync(dmm, channel, ct);
                if (uErr is not null && outputErrors++ % 20 == 0) Log($"读输出失败：{uErr}");
                pressure = p;
                output = u;
            }

            var t = sw.Elapsed.TotalSeconds;
            Record(t, pressure, output, dropPercent);

            // 界面文字别每条都刷，5Hz 刷新足够，也省 UI 线程
            if (t - lastUiTick >= 0.2)
            {
                lastUiTick = t;
                ElapsedText = TimeSpan.FromSeconds(t).ToString(@"hh\:mm\:ss");
                ActualHzText = t > 0 ? (SampleCount / t).ToString("F2", CultureInfo.InvariantCulture) : "--";
            }

            var spent = sw.Elapsed.TotalSeconds - cycleStart;
            var wait = period - spent;
            if (wait > 0.005)
                await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            else if (wait < -period * 2)
            {
                // 设备本身跑不到这个频率：提示一次，让现场把频率调低而不是以为程序卡了
                if (SampleCount % 50 == 0)
                    Log($"设备往返耗时 {spent * 1000:F0} ms，实际频率约 {1.0 / Math.Max(spent, 1e-6):F2} Hz（低于设定的 {hz:G4} Hz）");
            }
        }
    }

    private static bool IsGpib(string? address) =>
        !string.IsNullOrWhiteSpace(address) &&
        address.IndexOf("GPIB", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>读一次压力，异常吞掉转成错误文本（采样循环不能因为一次读失败就停）。</summary>
    private async Task<(double Value, string? Error)> TryReadPressureAsync(CancellationToken ct)
    {
        try
        {
            var v = await _session.Pressure!.ReadPressureAsync(ct);
            return Math.Abs(v) >= 1e30 ? (double.NaN, null) : (v, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (double.NaN, ex.Message); }
    }

    /// <summary>读一次 973 输出（V → mV），超量程 9.9E+37 记 NaN。</summary>
    private async Task<(double Value, string? Error)> TryReadOutputAsync(IDmm dmm, string channel, CancellationToken ct)
    {
        try
        {
            var v = await dmm.ReadConfiguredValueAsync(channel, ct) * 1000.0;
            return Math.Abs(v) >= 1e30 ? (double.NaN, null) : (v, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (double.NaN, ex.Message); }
    }

    private void Record(double t, double pressure, double output, double dropPercent)
    {
        _index++;
        var note = "";

        if (!double.IsNaN(pressure))
        {
            _hasPressure = true;
            if (pressure > _peakPressure)
            {
                _peakPressure = pressure;
                _peakPressureOutput = output;
                // 最大压力边采边刷，现场不用等停止才看到峰值
                MaxPressureText = pressure.ToString("F3", CultureInfo.InvariantCulture);
            }
            else if (!_burstDetected && _index > 5 && _peakPressure > 0 &&
                     pressure < _peakPressure * (1.0 - dropPercent / 100.0))
            {
                _burstDetected = true;
                _burstPressure = _peakPressure;
                _burstOutput = double.IsNaN(_peakPressureOutput) ? _maxOutput : _peakPressureOutput;
                _burstTime = t;
                note = "爆破";
                BurstFlag = true;
                BurstText = $"已爆破 @ {t:F2}s　压力 {_burstPressure:F3} {PressureUnit}　输出 {_burstOutput:F3} mV";
                Log($"★ 判定爆破：压力由峰值 {_burstPressure:F3} {PressureUnit} 跌到 {pressure:F3}（回落超过 {dropPercent:G3}%），输出 {_burstOutput:F3} mV");
            }
        }

        if (!double.IsNaN(output))
        {
            _hasOutput = true;
            if (output > _maxOutput)
            {
                _maxOutput = output;
                MaxOutputText = output.ToString("F3", CultureInfo.InvariantCulture);
            }
        }

        var sample = new BurstSampleVm { Index = _index, T = t, Pressure = pressure, Output = output, Note = note };
        _all.Add(sample);

        Samples.Add(sample);
        while (Samples.Count > DisplayRows) Samples.RemoveAt(0);

        SampleCount = _index;
        if (!double.IsNaN(pressure)) CurrentPressureText = pressure.ToString("F3", CultureInfo.InvariantCulture);
        if (!double.IsNaN(output)) CurrentOutputText = output.ToString("F3", CultureInfo.InvariantCulture);
    }

    private void UpdateSummary()
    {
        // 用「有没有采到有效值」判断，而不是 >0 —— 压力表压为 0 是正常工况，
        // 按 >0 判会把真实的 0 显示成「--」。
        MaxPressureText = _hasPressure ? _peakPressure.ToString("F3", CultureInfo.InvariantCulture) : "--";
        MaxOutputText = _hasOutput ? _maxOutput.ToString("F3", CultureInfo.InvariantCulture) : "--";
        ElapsedText = _all.Count > 0 ? TimeSpan.FromSeconds(_all[^1].T).ToString(@"hh\:mm\:ss") : "00:00:00";
        if (!_burstDetected) BurstText = "未触发";
    }

    // ─── 保存 ───────────────────────────────────────────────────────────────
    /// <summary>写 CSV。auto=true 是停止后自动保存，auto=false 是手动点「保存」。</summary>
    private void SaveNow(bool auto)
    {
        if (_all.Count == 0) return;
        try
        {
            // 分类目录：自动测试（电路板 / 万用表）、长期测试、正面爆破各一个，
            // 全部落在 data 下，桌面不生成任何文件。
            var dir = Path.Combine(AppPaths.DataDir, "正面爆破");
            Directory.CreateDirectory(dir);
            var serial = string.IsNullOrWhiteSpace(SerialNo) ? "无编号" : SafeFileName(SerialNo);
            var path = Path.Combine(dir, $"{serial} 正面爆破 {DateTime.Now:yyyyMMdd HHmmss}.csv");

            using (var sw = new StreamWriter(path, false, Encoding.UTF8))
            {
                sw.WriteLine("# 正面爆破测试");
                sw.WriteLine($"# 方案,{Csv(PlanName)}");
                sw.WriteLine($"# 型号,{Csv(SensorName)}");
                sw.WriteLine($"# 编号,{Csv(SerialNo)}");
                sw.WriteLine($"# 起始时间,{_startedAt:yyyy-MM-dd HH:mm:ss}");
                sw.WriteLine($"# 结束时间,{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sw.WriteLine($"# 目标采样频率(Hz),{Csv(SampleHzText)}");
                sw.WriteLine($"# 实测采样频率(Hz),{Csv(ActualHzText)}");
                sw.WriteLine($"# 采样点数,{_all.Count}");
                sw.WriteLine($"# 压力单位,{Csv(PressureUnit)}");
                sw.WriteLine($"# 973,{Csv(SelectedUnitText)} / 通道 {Csv(SelectedChannel)}");
                sw.WriteLine($"# 最大压力({PressureUnit}),{F(_peakPressure)}");
                sw.WriteLine($"# 最大输出(mV),{F(_maxOutput)}");
                sw.WriteLine($"# 爆破判定压降(%),{Csv(DropPercentText)}");
                sw.WriteLine($"# 爆破压力({PressureUnit}),{(double.IsNaN(_burstTime) ? "" : F(_burstPressure))}");
                sw.WriteLine($"# 爆破输出(mV),{(double.IsNaN(_burstTime) ? "" : F(_burstOutput))}");
                sw.WriteLine($"# 爆破时刻(s),{(double.IsNaN(_burstTime) ? "" : F(_burstTime))}");
                sw.WriteLine("#");
                sw.WriteLine($"序号,时间(s),压力({PressureUnit}),输出(mV),备注");
                foreach (var s in _all)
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
            Status = auto ? "已停止，数据已保存" : "数据已保存";
            Log($"{(auto ? "自动" : "手动")}保存：{path}");
            SaveCommand?.RaiseCanExecuteChanged();
        }
        catch (Exception ex)
        {
            Status = "保存失败：" + ex.Message;
            AppLog.Error("Burst", $"保存失败：{ex}");
            Log("保存失败：" + ex.Message);
        }
    }

    private void OpenDataDir()
    {
        try
        {
            var dir = Path.Combine(AppPaths.DataDir, "正面爆破");
            if (!string.IsNullOrWhiteSpace(_lastSavedFile))
            {
                var parent = Path.GetDirectoryName(_lastSavedFile);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent)) dir = parent;
            }
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex) { Log("打开数据目录失败：" + ex.Message); }
    }

    private void ClearAll()
    {
        _all.Clear();
        Samples.Clear();
        _index = 0;
        _peakPressure = 0;
        _peakPressureOutput = 0;
        _maxOutput = 0;
        _hasPressure = false;
        _hasOutput = false;
        _burstPressure = 0;
        _burstOutput = 0;
        _burstTime = double.NaN;
        _burstDetected = false;
        BurstFlag = false;
        BurstText = "未触发";
        SampleCount = 0;
        ElapsedText = "00:00:00";
        ActualHzText = "--";
        CurrentPressureText = "--";
        CurrentOutputText = "--";
        MaxPressureText = "--";
        MaxOutputText = "--";
        SavedText = "";
        LogText = "";
    }

    /// <summary>爆破时刻在时间轴上的位置（0..1）；未爆破返回 -1，视图据此决定画不画竖线。</summary>
    public double BurstRatio
    {
        get
        {
            if (double.IsNaN(_burstTime) || _all.Count == 0) return -1;
            var total = Math.Max(_all[^1].T, 1e-6);
            return Math.Clamp(_burstTime / total, 0, 1);
        }
    }

    /// <summary>曲线快照：按最大值归一化到 0..1，超量抽稀，绘制逻辑全在视图层。</summary>
    public BurstChartSeries BuildChartSeries()
    {
        if (_all.Count == 0)
            return new BurstChartSeries();

        var timeMax = Math.Max(_all[^1].T, 1e-6);
        // 轴上限取「好看的整数」（1 / 2 / 2.5 / 5 × 10^n），否则刻度会出现 7.5E-07 这种鬼数字
        var pressureMax = NiceMax(_peakPressure);
        var outputMax = NiceMax(_maxOutput);

        var step = Math.Max(1, _all.Count / MaxChartPoints);
        var pressure = new List<Point>(_all.Count / step + 2);
        var output = new List<Point>(_all.Count / step + 2);

        for (var i = 0; i < _all.Count; i += step)
        {
            var s = _all[i];
            var x = Math.Clamp(s.T / timeMax, 0, 1);
            if (!double.IsNaN(s.Pressure))
                pressure.Add(new Point(x, Math.Clamp(s.Pressure / pressureMax, 0, 1)));
            if (!double.IsNaN(s.Output))
                output.Add(new Point(x, Math.Clamp(s.Output / outputMax, 0, 1)));
        }

        // 最后一个点必须画出来，否则曲线的尾巴会被抽稀丢掉
        var last = _all[^1];
        if (!double.IsNaN(last.Pressure))
            pressure.Add(new Point(1, Math.Clamp(last.Pressure / pressureMax, 0, 1)));
        if (!double.IsNaN(last.Output))
            output.Add(new Point(1, Math.Clamp(last.Output / outputMax, 0, 1)));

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

    private void Log(string message)
    {
        Status = message;
        AppLog.Info("Burst", message);
        var lines = (LogText.Length == 0 ? Enumerable.Empty<string>() : LogText.Split(Environment.NewLine))
            .Concat(new[] { $"{DateTime.Now:HH:mm:ss}  {message}" })
            .TakeLast(300);
        LogText = string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// 把任意最大值抬到「好看的刻度上限」：1 / 2 / 2.5 / 5 / 10 × 10^n。
    /// 直接拿原始最大值当轴上限，刻度会变成 7.5E-07 这种现场看不懂的数字。
    /// </summary>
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
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _session.Reconfigured -= OnSessionReconfigured;
    }
}
