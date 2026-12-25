using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using M30TestApp.Core.Config;
using M30TestApp.Wpf.Mvvm;

namespace M30TestApp.Wpf.ViewModels;

// ConfigViewModel 的工位布局部分（partial）。
// 字段存储与绑定通知保留在本类；板卡映射公式、批量生成入参、Setting.ini 读写
// 统一委托 Core.Config.SlotLayoutSnapshot（与 RunSetupViewModel 共用同一实现）。
public sealed partial class ConfigViewModel : ViewModelBase
{
    // ── 工位 ────────────────────────────────────────────────────────────
    public const int SlotMax = SlotLayoutHelper.SlotMax;
    public ObservableCollection<SlotEntry> Slots { get; } = new();
    public int PreviewCount => Slots.Count;

    // ── 973 台数自动判读 ────────────────────────────────────────────────
    // 每台 973 管 18 个工位：1-18 → 1 台，19-36 → 2 台，37-54 → 3 台。
    // 工位页直接写清楚，配错时红字提示，避免「54 个工位却只启用了 1 台 973」。

    /// <summary>本工位表实际需要的 973 台数（按最大工位号推导）。</summary>
    public int RequiredDmmUnits
    {
        get
        {
            var maxSlotNo = 0;
            foreach (var s in Slots)
            {
                var n = SlotDacAddress.ParseSlotIndex(s.Slot);
                if (n > maxSlotNo) maxSlotNo = n;
            }
            return maxSlotNo == 0 ? 0 : DmmAutoSlotMap.UnitIndexForSlot(maxSlotNo) + 1;
        }
    }

    /// <summary>当前设备配置里实际启用的 973 台数。</summary>
    public int ConfiguredDmmUnits => _session.Dmms.Count;

    /// <summary>
    /// 是否允许做「973 台数不足」判断（由 MainViewModel 按当前测试类型同步）。
    /// 只有当前选中的是「自动测试」页、且采集方式为万用表采集时才判断；
    /// 长期稳定性（一台 973 带三张卡管 60 工位）、快速 / 爆破 / 手动调试都不该按
    /// 「每台 18 工位」去算台数，否则会误报红字（老板 2026-12-25 反馈）。
    /// </summary>
    public bool DmmUnitHintAllowed { get; set; } = true;

    /// <summary>配置台数不足（工位数超出已启用 973 的覆盖范围）。</summary>
    public bool DmmUnitShortage => DmmUnitHintAllowed && RequiredDmmUnits > ConfiguredDmmUnits;

    /// <summary>
    /// 工位页顶部的 973 台数说明。
    /// 只在「万用表采集（DAQ973A）」且当前是自动测试时显示 —— 电路板采集 / 长期稳定性
    /// 用不到 3 台 973，显示「需要 3 台 973」会误导现场去配一堆用不上的仪器。
    /// </summary>
    public string DmmUnitHint
    {
        get
        {
            if (!DmmUnitHintAllowed || !IsDmmAutoTestMode) return "";

            var per = Math.Max(1, DmmAutoSlotMap.SlotsPerUnit);
            if (Slots.Count == 0) return $"每台 DAQ973A 管 {per} 个工位";

            var need = RequiredDmmUnits;
            var have = ConfiguredDmmUnits;
            var units = UsedUnitNames();
            var text = $"{Slots.Count} 个工位（用到 {units}）需要启用 {need} 台 DAQ973A（每台 {per} 个），当前已启用 {have} 台";
            return DmmUnitShortage
                ? text + $" —— 不足，请到「配置 → 设备」勾选并填地址"
                : text;
        }
    }

    /// <summary>切到工位页时调一次：采集方式可能在系统设置里刚改过，提示要跟着变。</summary>
    public void RefreshDmmUnitHint() => NotifyDmmUnitInfo();

    /// <summary>当前工位表实际用到的 973 台号文本，如「973-2」。只测 19-25 时只有一台。</summary>
    private string UsedUnitNames()
    {
        var units = new SortedSet<int>();
        foreach (var s in Slots)
        {
            var n = SlotDacAddress.ParseSlotIndex(s.Slot);
            if (n > 0) units.Add(DmmAutoSlotMap.UnitIndexForSlot(n));
        }
        return units.Count == 0 ? "-" : string.Join("、", units.Select(u => $"973-{u + 1}"));
    }

    private string _slotEditStatus = "";
    /// <summary>工位表就地编辑/批量粘贴后的操作反馈（显示在工位页标题栏）。</summary>
    public string StatusMessage
    {
        get => _slotEditStatus;
        set => SetField(ref _slotEditStatus, value);
    }

    /// <summary>工位表里每个工位对应的 973 台号文本，如 "973-1"。供列显示/校验用。</summary>
    public static string DmmUnitLabelForSlot(string slotName)
    {
        var n = SlotDacAddress.ParseSlotIndex(slotName);
        if (n <= 0) return "-";
        return $"973-{DmmAutoSlotMap.UnitIndexForSlot(n) + 1}";
    }

    private void NotifyDmmUnitInfo()
    {
        OnPropertyChanged(nameof(RequiredDmmUnits));
        OnPropertyChanged(nameof(ConfiguredDmmUnits));
        OnPropertyChanged(nameof(DmmUnitShortage));
        OnPropertyChanged(nameof(DmmUnitHint));
    }

    // ── 万用表模式 + 工位范围 ────────────────────────────────────────────────

    /// <summary>
    /// 本轮是否走万用表自动测试 —— 决定工位表「通道」列写 973 通道（101-118）还是电路板 DAC 通道。
    /// 只认 <c>[Slots] AutoTestMode</c>（运行方案窗口点「应用」时写入）：
    /// 没配过就按原行为走电路板通道，绝不擅自改通道语义（会读错采集卡通道）。
    /// </summary>
    public bool IsDmmAutoTestMode =>
        string.Equals((_settingIni.Get("Slots", "AutoTestMode", "") ?? "").Trim(),
            "Dmm", StringComparison.OrdinalIgnoreCase);

    private string _testSlotRange = "";

    /// <summary>
    /// 「工位范围」快捷输入，例：19-25。点「套用」后等价于把起始编号/工位数量设成这一段，
    /// 通道与 973 台号按工位号自动推导（19 → 973-2 的 101）。
    /// </summary>
    public string TestSlotRange
    {
        get => _testSlotRange;
        set
        {
            if (SetField(ref _testSlotRange, value))
                OnPropertyChanged(nameof(SlotRangeHint));
        }
    }

    /// <summary>工位范围 → 973 台号/通道的实时预览，例：「工位 19-25 → 973-2 电压 101-107 / 电源 301-307」。
    /// 同样只在万用表采集下有意义（电路板走 DAC 通道，不认 973）。</summary>
    public string SlotRangeHint
    {
        get
        {
            if (!IsDmmAutoTestMode) return "";
            var nos = ParseTestSlotRange();
            return nos.Count == 0 ? "" : SlotLayoutHelper.DmmRangeHint(nos);
        }
    }

    /// <summary>解析「19-25」「19-25,30」「19,20,21」这类写法（全角逗号/连字符也认）。</summary>
    internal List<int> ParseTestSlotRange()
    {
        var text = (_testSlotRange ?? "").Trim();
        if (text.Length == 0) return new List<int>();

        var list = new List<int>();
        foreach (var raw in text.Split(new[] { ',', '，', ';', '；', ' ', '、' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var seg = raw.Replace('－', '-').Replace('—', '-').Replace('～', '-').Replace('~', '-').Trim();
            var dash = seg.IndexOf('-');
            if (dash > 0)
            {
                if (int.TryParse(seg[..dash], out var a) && int.TryParse(seg[(dash + 1)..], out var b))
                {
                    if (a > b) (a, b) = (b, a);
                    a = Math.Max(1, a);
                    b = Math.Min(SlotMax, b);
                    for (var n = a; n <= b; n++) list.Add(n);
                }
            }
            else if (int.TryParse(seg, out var one) && one >= 1 && one <= SlotMax)
            {
                list.Add(one);
            }
        }
        return list.Distinct().OrderBy(n => n).ToList();
    }

    /// <summary>按「工位范围」重建工位表：起始编号/工位数量都跟着这段走。</summary>
    public void ApplyTestSlotRange()
    {
        var nos = ParseTestSlotRange();
        if (nos.Count == 0)
        {
            StatusMessage = "工位范围格式不对，例：19-25（也可以 19-25,30）";
            return;
        }

        // 起始工位/数量改成这段的首尾 —— 不连续时中间工位也会带上，
        // 真正只测某几个零散工位请用「工位明细」表逐行改。
        _startIndex = nos.Min();
        _slotCount = nos.Max() - nos.Min() + 1;
        OnPropertyChanged(nameof(StartIndex));
        OnPropertyChanged(nameof(SlotCount));
        SyncDerivedLayoutFromStartIndex();
        // 走「工位范围」= 用户在为万用表自动测试圈定工位，通道按工位号强制推导：
        // 19 号 → 973-2 的 101，而不是接着 973-1 的 119 往下排。
        RegenerateSlotsWithDmmChannels();

        StatusMessage = $"已按范围生成 {nos.Count} 个工位";
    }

    private int _slotCount = 16;
    public int SlotCount
    {
        get => _slotCount;
        // 输入类参数：只记录，不重建表格（重建交给「生成工位表」）
        set => SetSlotLayoutField(ref _slotCount, Math.Clamp(value, 1, MaxSlotCountFromStart), regenerate: false);
    }

    private string _batchNo = $"{DateTime.Now:yyMMdd}_01";

    /// <summary>
    /// 批次号。改完（失焦 / 回车）**自动重建工位表** —— 序列号就是「批次号-序号」，
    /// 现场改批次号就是要表里的序号跟着变（老板 2026-12-11：输入 100110-01，
    /// 表里要变成 100110-01-01、-02 …）。
    /// 工位数量 / 起始编号仍然是手动点「生成工位表」，避免逐字输入时整表乱跳。
    /// </summary>
    public string BatchNo { get => _batchNo; set => SetSlotLayoutField(ref _batchNo, value); }

    private int _startIndex = 1;
    public int StartIndex
    {
        get => _startIndex;
        set
        {
            var next = Math.Clamp(value, 1, SlotMax);
            // 输入类参数：逐字输入时不重建表格，避免整表重绘打断录入
            if (!SetSlotLayoutField(ref _startIndex, next, regenerate: false)) return;
            if (_slotCount > MaxSlotCountFromStart)
            {
                _slotCount = MaxSlotCountFromStart;
                OnPropertyChanged(nameof(SlotCount));
            }
            SyncDerivedLayoutFromStartIndex();
        }
    }

    /// <summary>从起始工位到工位上限还能生成多少个工位。</summary>
    private int MaxSlotCountFromStart =>
        Math.Max(1, SlotMax - Math.Clamp(_startIndex, 1, SlotMax) + 1);

    /// <summary>
    /// 起始阀位 / 起始板卡 / 起始板卡工位由起始工位推导，与批量生成、运行设置、运行时同源：
    /// 阀门每 32 工位一个（起始 129 → 5 号阀），板卡每 BoardSlotCapacity 工位一块
    /// （起始 129、每板 16 工位 → 板卡 9 / 工位 1）。
    /// </summary>
    private void SyncDerivedLayoutFromStartIndex()
    {
        var zeroBased = Math.Max(0, _startIndex - 1);

        var valve = SlotLayoutHelper.ValveForSlot(_startIndex);
        if (_startValve != valve)
        {
            _startValve = valve;
            OnPropertyChanged(nameof(StartValve));
        }

        var capacity = Math.Max(1, _boardSlotCapacity);
        var board = zeroBased / capacity + 1;
        var boardSlot = zeroBased % capacity + 1;
        if (_startBoard != board)
        {
            _startBoard = board;
            OnPropertyChanged(nameof(StartBoard));
        }
        if (_startBoardSlot != boardSlot)
        {
            _startBoardSlot = boardSlot;
            OnPropertyChanged(nameof(StartBoardSlot));
        }
    }

    private int _startBoard = 1;
    public int StartBoard { get => _startBoard; set => SetSlotLayoutField(ref _startBoard, value); }

    private int _startBoardSlot = 1;
    public int StartBoardSlot { get => _startBoardSlot; set => SetSlotLayoutField(ref _startBoardSlot, value); }

    private int _boardSlotCapacity = 16;
    public int BoardSlotCapacity { get => _boardSlotCapacity; set => SetSlotLayoutField(ref _boardSlotCapacity, Math.Max(1, value)); }

    private int _startValve = 1;
    public int StartValve { get => _startValve; set => SetSlotLayoutField(ref _startValve, value); }

    private int _fixtureSlotCapacity = 8;
    public int FixtureSlotCapacity { get => _fixtureSlotCapacity; set => SetSlotLayoutField(ref _fixtureSlotCapacity, Math.Max(1, value)); }

    private int _fixtureCount = 8;
    public int FixtureCount { get => _fixtureCount; set => SetSlotLayoutField(ref _fixtureCount, Math.Max(1, value)); }

    private int _startChannel = 1;
    public int StartChannel { get => _startChannel; set => SetSlotLayoutField(ref _startChannel, value); }

    /// <summary>当前布局参数快照（供公式计算 / 批量生成 / ini 持久化共用）。</summary>
    internal SlotLayoutSnapshot CurrentSlotLayout => new(
        SlotCount: _slotCount,
        BatchNo: _batchNo,
        StartIndex: _startIndex,
        StartBoard: _startBoard,
        StartBoardSlot: _startBoardSlot,
        BoardSlotCapacity: _boardSlotCapacity,
        StartValve: _startValve,
        FixtureSlotCapacity: _fixtureSlotCapacity,
        FixtureCount: _fixtureCount,
        StartChannel: _startChannel,
        StartSerial: _startSerial,
        AutoNumber: _autoNumber);

    public int BoardCount => CurrentSlotLayout.BoardCount;
    public int LastBoard => CurrentSlotLayout.LastBoard;
    public int LastBoardSlot => CurrentSlotLayout.LastBoardSlot;
    public string BoardMappingSummary => CurrentSlotLayout.BoardMappingSummary;

    private int _startSerial = 1;
    public int StartSerial { get => _startSerial; set => SetSlotLayoutField(ref _startSerial, value); }

    private bool _autoNumber = true;
    public bool AutoNumber { get => _autoNumber; set => SetSlotLayoutField(ref _autoNumber, value); }

    /// <summary>扫码录入需要下一行时扩展，不预生成占位 DEMO 行。</summary>
    public void EnsureSlotCount(int count)
    {
        var target = Math.Clamp(count, 1, SlotMax);
        if (target <= Slots.Count) return;
        SlotCount = target;
    }

    public RelayCommand RegenerateSlotsCommand { get; private set; } = null!;
}
