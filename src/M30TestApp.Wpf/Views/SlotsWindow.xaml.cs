using System.Windows;
using M30TestApp.Wpf.ViewModels;

namespace M30TestApp.Wpf.Views;

public partial class SlotsWindow : Window
{
    public SlotsWindow(ConfigViewModel viewModel)
    {
        InitializeComponent();
        // 独立编辑窗口直接承载合并后的工位表页（SlotsView），数据仍是同一份 ConfigViewModel。
        SlotsEditor.DataContext = new SlotsViewModel(viewModel);
    }
}
