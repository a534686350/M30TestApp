using System.Globalization;
using M30TestApp.Wpf.Mvvm;

namespace M30TestApp.Wpf.ViewModels;

/// <summary>
/// 973 任意通道直测面板的一行（复刻「973 通道直测」的三列表格）。
/// 通道号可手填（101-320），每行电压 / 电阻都能测；电源行额外带通断状态。
/// </summary>
public sealed class DmmProbeRowVm : ViewModelBase
{
    /// <summary>面板内序号（1-based）。</summary>
    public required int Index { get; init; }

    /// <summary>显示名：VOUT1 / R1 / 电源1 / 总电源1。</summary>
    public required string Label { get; init; }

    private string _channelText = "";
    /// <summary>
    /// 973 通道号（101-320），界面可手填。
    /// 输入框绑定走 LostFocus（不要 PropertyChanged）：手输「2」「20」「201」的中间态不能被当终值。
    /// </summary>
    public string ChannelText
    {
        get => _channelText;
        set => SetField(ref _channelText, value);
    }

    private string _valueText = "—";
    public string ValueText
    {
        get => _valueText;
        set => SetField(ref _valueText, value);
    }

    private bool _isError;
    public bool IsError
    {
        get => _isError;
        set => SetField(ref _isError, value);
    }

    private bool _isOn;
    /// <summary>电源行专用：该路是否闭合（上电）。</summary>
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (!SetField(ref _isOn, value)) return;
            OnPropertyChanged(nameof(StateText));
        }
    }

    /// <summary>电源状态显示文本。</summary>
    public string StateText => IsOn ? "已上电" : "已断开";

    /// <summary>电源行（显示「切换」按钮）。</summary>
    public bool IsPower { get; init; }

    /// <summary>是否为总电源行（319/320），界面上单独标一下。</summary>
    public bool IsMaster { get; init; }

    /// <summary>解析并校验通道号：必须是 101-320 的整数（973 槽 1/2/3 的通道）。</summary>
    public bool TryGetChannel(out string channel, out string error)
    {
        channel = (ChannelText ?? "").Trim();
        error = "";
        if (!int.TryParse(channel, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ||
            n < 101 || n > 320)
        {
            error = "通道需为 101-320";
            return false;
        }
        channel = n.ToString(CultureInfo.InvariantCulture);
        return true;
    }
}
