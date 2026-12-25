using System.Windows.Controls;

namespace M30TestApp.Wpf.Views;

/// <summary>973 任意通道直测面板（三路通道，每路 101-320 单独设定，电压 / 电阻都能测），由 PanelWindow 承载。</summary>
public partial class DmmProbePanel : UserControl
{
    public DmmProbePanel() => InitializeComponent();
}
