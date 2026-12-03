using System.Collections.ObjectModel;
using M30TestApp.Core.Config;
using M30TestApp.Wpf.Mvvm;

namespace M30TestApp.Wpf.ViewModels;

// ────────────────────────────────────────────────────────────────────────────
// 配置中心使用的小型行/条目 ViewModel 集合。
// 从 ConfigViewModel.cs 抽出独立维护；XAML 按命名空间解析类型，与所在文件无关。
// ────────────────────────────────────────────────────────────────────────────

/// <summary>指标开关行：Enabled 绑定开关，Min/Max 直接读写绑定的 SpecRange。</summary>
public sealed class MetricSwitch : ViewModelBase
{
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";

    private bool _enabled;
    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }

    private SpecRange? _spec;
    public string Min
    {
        get => _spec?.Min ?? "";
        set
        {
            if (_spec is null || _spec.Min == value) return;
            _spec.Min = value;
            OnPropertyChanged();
        }
    }

    public string Max
    {
        get => _spec?.Max ?? "";
        set
        {
            if (_spec is null || _spec.Max == value) return;
            _spec.Max = value;
            OnPropertyChanged();
        }
    }

    public void BindSpec(SpecRange spec)
    {
        _spec = spec;
        OnPropertyChanged(nameof(Min));
        OnPropertyChanged(nameof(Max));
    }
}

/// <summary>指令模板行（动作名 + SCPI 模板）。</summary>
public sealed class CommandTemplateVm : ViewModelBase
{
    public string Action { get; init; } = "";

    private string _template = "";
    public string Template { get => _template; set => SetField(ref _template, value); }
}

/// <summary>指令页的「设备 · 型号」分组行。</summary>
public sealed class ModelCommandsVm
{
    public string Kind { get; init; } = "";
    public string Model { get; init; } = "";
    public string DisplayName => $"{Kind} · {Model}";
    public ObservableCollection<CommandTemplateVm> Templates { get; } = new();
}

/// <summary>测试流程步骤行。</summary>
public sealed class TaskStepVm : ViewModelBase
{
    private int _index;
    public int Index { get => _index; set => SetField(ref _index, value); }

    public string Text { get; init; } = "";
    public string Module => Text.Split(':') is { Length: >= 1 } parts ? parts[0] : "";
}

/// <summary>通用「名称=值」设置行，可选下拉选项与 ini 落盘定位。</summary>
public sealed class SettingPairVm : ViewModelBase
{
    public SettingPairVm(string name, string value, IEnumerable<string>? options = null, string unit = "", string section = "", string key = "", bool supportsInvert = false)
    {
        Name = name;
        _value = value;
        Unit = unit;
        Section = section;
        Key = string.IsNullOrWhiteSpace(key) ? name : key;
        SupportsInvert = supportsInvert;
        Options = options is null ? new ObservableCollection<string>() : new ObservableCollection<string>(options);
    }

    public string Name { get; }
    public string Unit { get; }
    public string Section { get; }
    public string Key { get; }
    public ObservableCollection<string> Options { get; }
    public bool HasOptions => Options.Count > 0;

    private string _value;
    public string Value { get => _value; set => SetField(ref _value, value); }

    /// <summary>是否显示「反相」开关（只有阀门继电器需要：现场接线不统一）。</summary>
    public bool SupportsInvert { get; }

    private bool _invert;

    /// <summary>
    /// true = 该继电器接线反相：逻辑「开阀」下发 ROUT:CLOSE、逻辑「关阀」下发 ROUT:OPEN。
    /// 保存到 [ValveSettings] {Key}Invert，运行时由 ValveRelay 统一解释。
    /// </summary>
    public bool Invert
    {
        get => _invert;
        set
        {
            if (!SetField(ref _invert, value)) return;
            // 勾/取消「反相」后，阀门状态面板上的实际指令提示要立刻跟着翻。
            OnPropertyChanged(nameof(ValveOpenCommand));
            OnPropertyChanged(nameof(ValveCloseCommand));
            OnPropertyChanged(nameof(ValvePolarityText));
        }
    }

    // ─── 阀门状态（仅 SupportsInvert 的阀门行使用） ─────────────────────────
    // 配置页的阀门状态面板直接绑这组属性：勾完反相点一下开关，
    // 就能看到「逻辑开/关」与「实际下发 ROUT:OPEN/CLOSE」的对应关系是否接反。

    private bool? _valveIsOn;

    /// <summary>实测逻辑阀状态：true 开 / false 关 / null 未读取。</summary>
    public bool? ValveIsOn
    {
        get => _valveIsOn;
        set
        {
            if (!SetField(ref _valveIsOn, value)) return;
            OnPropertyChanged(nameof(ValveStateText));
            OnPropertyChanged(nameof(IsValveOn));
        }
    }

    /// <summary>是否处于「开」（绑定触发器用，bool? 直接给 DataTrigger 不够稳）。</summary>
    public bool IsValveOn => _valveIsOn == true;

    public string ValveStateText => _valveIsOn switch { true => "开", false => "关", _ => "未读" };

    /// <summary>按当前反相设置，逻辑「开阀」实际下发的指令。</summary>
    public string ValveOpenCommand => _invert ? "ROUT:CLOSE" : "ROUT:OPEN";

    /// <summary>按当前反相设置，逻辑「关阀」实际下发的指令。</summary>
    public string ValveCloseCommand => _invert ? "ROUT:OPEN" : "ROUT:CLOSE";

    /// <summary>状态徽标下方的极性提示：改反相立刻变，一眼看出接线是不是反的。</summary>
    public string ValvePolarityText => _invert ? "反相 · 开=CLOSE" : "正常 · 开=OPEN";
}

/// <summary>压力控制器指令编辑行。</summary>
public sealed class PressureCommandSettingVm : ViewModelBase
{
    public PressureCommandSettingVm(string name, string command)
    {
        Name = name;
        _command = command;
    }

    public string Name { get; }
    private string _command;
    public string Command { get => _command; set => SetField(ref _command, value); }
}
