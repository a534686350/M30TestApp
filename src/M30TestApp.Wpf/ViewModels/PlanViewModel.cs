using M30TestApp.Wpf.Mvvm;

namespace M30TestApp.Wpf.ViewModels;

/// <summary>
/// 「生产管理 → 方案」页面 VM。和工位页一样只是一层包装：
/// 方案数据与命令都住在 <see cref="ConfigViewModel"/> 里（工位表/测试任务共用同一份），
/// 这里不复制任何数据，避免出现「方案页改了、运行设置还是旧的」。
/// </summary>
public sealed class PlanViewModel : ViewModelBase
{
    public PlanViewModel(ConfigViewModel config) => Config = config;

    /// <summary>真正持有方案数据与命令的 VM（PlanView 内所有绑定都经它）。</summary>
    public ConfigViewModel Config { get; }
}
