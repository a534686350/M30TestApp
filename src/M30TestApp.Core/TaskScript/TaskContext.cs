using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using M30TestApp.Core.Config;
using M30TestApp.Core.Data;
using M30TestApp.Core.Devices;
using TestCheckpointState = M30TestApp.Core.Data.TestCheckpoint;

namespace M30TestApp.Core.TaskScript;

/// <summary>
/// Mutable execution context for a TaskRunner pass. Holds device references and
/// the live data matrix being filled.
/// </summary>
public sealed class TaskContext
{
    public IPressureController? Pressure { get; set; }
    public IOven? Oven { get; set; }

    /// <summary>主 DMM，恒等于 <see cref="Dmms"/>[0]；长期稳定性等单台路径沿用此属性。</summary>
    public IDmm? Dmm { get; set; }

    /// <summary>全部 DMM（DAQ973A）。万用表自动测试按工位所属设备分派到不同实例。</summary>
    public IReadOnlyList<IDmm> Dmms { get; set; } = Array.Empty<IDmm>();

    public IDac? Dac { get; set; }
    public IBoard? Board { get; set; }

    /// <summary>取第 <paramref name="index"/> 台 DMM（0-based）；越界或未配置时回退到主 DMM。</summary>
    public IDmm? DmmAt(int index) =>
        index >= 0 && index < Dmms.Count ? Dmms[index] : Dmm;

    public TestPlan Plan { get; set; } = new();
    public SlotTable Slots { get; set; } = new(System.Array.Empty<SlotEntry>());
    public DataMatrix Matrix { get; set; } = new();
    public CommandDictionary Commands { get; set; } = new(new IniFile());
    public IniFile Settings { get; set; } = new();

    /// <summary>Current temperature point name (e.g. "T1").</summary>
    public string CurrentTemp { get; set; } = "";
    /// <summary>Current pressure point name (e.g. "P1").</summary>
    public string CurrentPressure { get; set; } = "";

    /// <summary>
    /// 当前阶段的中文名，给测试页顶部进度带显示：保温中 / 加压中 / 保压中 / 采集中 / 泄压中…
    /// 各动作进入阶段时赋值，界面只读展示。
    /// </summary>
    public string CurrentStage { get; set; } = "";

    /// <summary>保温总时长（分钟）与已保温分钟，供顶部显示"保温 35/120 min"。</summary>
    public int SoakTotalMinutes { get; set; }
    public int SoakElapsedMinutes { get; set; }

    /// <summary>
    /// 业务进度（按采集单元算，不是任务步骤）：温度点数 × 每温度点的采集点（压力点正/反向）。
    /// 任务脚本只有一个 Run:DmmAutoTest 步骤，用步骤数算进度会永远 100%。
    /// </summary>
    public int ProgressDone { get; set; }
    public int ProgressTotal { get; set; }

    /// <summary>
    /// 本轮是否已经落过盘（<c>RunPerformanceTestAction.SaveMatrix</c> 成功后置 true）。
    ///
    /// 界面在正常结束时也要兜底保存一次 —— 但脚本里本来就有保存步骤，不加这个标记
    /// 会在数据目录里多出一份重复报表。取消 / 异常路径不看这个标记（半截数据也要存）。
    /// </summary>
    public bool MatrixSaved { get; set; }

    /// <summary>
    /// 本轮报表的目标文件全路径。第一次保存时定下来，之后每个温度点都覆盖写它 ——
    /// 这样既能「中途断电也有一份到最近温度点为止的数据」，又不会生成一堆重复文件。
    /// 每轮测试开始时清空。
    /// </summary>
    public string? SaveTargetPath { get; set; }
    /// <summary>When true, skip the leak check phase.</summary>
    public bool SkipLeakCheck { get; set; }

    /// <summary>
    /// Legacy compatibility switch. New runs keep gauge 0kPa on normal pressure-control flow.
    /// </summary>
    public bool UseVentForGaugeZeroPressure { get; set; } = false;

    /// <summary>When true, skip UT data collection.</summary>
    public bool SkipUt { get; set; }

    /// <summary>When true, skip USC data collection.</summary>
    public bool SkipUsc { get; set; }

    /// <summary>When true, skip ISC data collection.</summary>
    public bool SkipIsc { get; set; }

    /// <summary>When true, skip USG data collection.</summary>
    public bool SkipUsg { get; set; }

    /// <summary>When true, skip oven temperature data collection.</summary>
    public bool SkipOvenTemp { get; set; }

    /// <summary>万用表自动测试：跳过电压采集（用户本轮选择）。</summary>
    public bool SkipDmmVoltage { get; set; }

    /// <summary>万用表自动测试：跳过电阻采集（用户本轮选择）。</summary>
    public bool SkipDmmResistance { get; set; }

    /// <summary>探漏阶段最终说明，记录通过或人工放行等状态。</summary>
    public string LeakCheckNote { get; set; } = "";

    /// <summary>Long-term stability DMM measure mode (voltage mV or resistance Ω).</summary>
    public Data.LongTermStabilityMeasureMode LongTermMeasureMode { get; set; } =
        Data.LongTermStabilityMeasureMode.Voltage;

    /// <summary>The current ordered column list (TnPm_* keys).</summary>
    public List<string> Columns { get; } = new();

    /// <summary>When set, <see cref="RunPerformanceTestAction"/> resumes from this checkpoint.</summary>
    public TestCheckpointState? ResumeCheckpoint { get; set; }

    /// <summary>Optional soak time override for the resumed temperature point.</summary>
    public int? ResumeSoakMinutesOverride { get; set; }

    /// <summary>
    /// 当前硬件初始化/通讯失败时请求整体切换到 SIM 并重试。
    /// 返回 true 表示已经切换，调用方可重跑初始化；false 表示不允许切换。
    /// </summary>
    public Func<bool>? TryUseSimulation { get; set; }

    public Func<CancellationToken, Task>? PauseWaiter { get; set; }

    /// <summary>
    /// Called when leak check exceeds the limit. Return true to continue the test,
    /// false to stop.
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? ConfirmLeakCheckExceededAsync { get; set; }

    /// <summary>
    /// Called when a pressure group remains unstable after automatic recovery.
    /// Return true to retry the current valve group, false to stop the run.
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? ConfirmPressureInstabilityAsync { get; set; }

    public Task WaitIfPausedAsync(CancellationToken ct) =>
        PauseWaiter?.Invoke(ct) ?? Task.CompletedTask;

    public Task<bool> ConfirmLeakCheckExceededAsyncCore(string message, CancellationToken ct) =>
        ConfirmLeakCheckExceededAsync?.Invoke(message, ct) ?? Task.FromResult(false);

    public Task<bool> ConfirmPressureInstabilityAsyncCore(string message, CancellationToken ct) =>
        ConfirmPressureInstabilityAsync?.Invoke(message, ct) ?? Task.FromResult(false);
}
