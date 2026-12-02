using System.Windows;
using System.Windows.Controls;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 手动模式顶部阶段任务栏骨架（规范 6.13）。
/// 首版只展示“加载”为当前阶段，其余阶段锁定并解释原因；
/// 不伪造完成状态、不创建节点、不宣称缓存已生成。阶段执行器接入后再绑定状态机。
/// </summary>
public partial class StageBar : UserControl
{
    public StageBar()
    {
        InitializeComponent();
    }

    /// <summary>中心区域过窄时隐藏次要动作，只保留可滚动的阶段栏。</summary>
    private void StageBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (StageActions is null)
        {
            return;
        }

        StageActions.Visibility = e.NewSize.Width >= 620 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>当前阶段（0=加载）。骨架固定为加载阶段。</summary>
    public int CurrentStage => 0;

    private void Stage_Click(object sender, RoutedEventArgs e)
    {
        // 当前阶段点击不产生副作用；保留事件入口，供后续阶段状态机接管。
        if (sender is Button { Tag: string tag } && tag == "0")
        {
            StageLoad.Focus();
        }
    }
}
