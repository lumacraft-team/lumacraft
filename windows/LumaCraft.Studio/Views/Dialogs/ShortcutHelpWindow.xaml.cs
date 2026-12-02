using System.Windows;
using System.Windows.Input;

namespace LumaCraft.Studio.Views.Dialogs;

/// <summary>快捷键总表的一行；IsSection=true 时该行是分组标题。</summary>
public sealed record ShortcutRow(string Keys, string Action, bool IsSection = false);

/// <summary>
/// 快捷键总表（规范 9.3 / F1）。只列出当前代码实际支持的快捷键，
/// 未实现的快捷键不写入，避免界面声明与行为不一致。
/// </summary>
public partial class ShortcutHelpWindow : Window
{
    public ShortcutHelpWindow()
    {
        InitializeComponent();
        ShortcutList.ItemsSource = BuildRows();
        Loaded += (_, _) => Focus();
    }

    private static IReadOnlyList<ShortcutRow> BuildRows()
    {
        return new[]
        {
            new ShortcutRow("页面导航", string.Empty, true),
            new ShortcutRow("Ctrl+1 … Ctrl+9", "切换到图库 / 调色 / 对比 / 补帧 / 批量 / CV / 工作流 / GPU / 模型 标签页"),
            new ShortcutRow("F1", "打开本快捷键总表"),

            new ShortcutRow("文件与图库", string.Empty, true),
            new ShortcutRow("Ctrl+O", "打开图片；也可直接输入文件夹路径，自动识别"),
            new ShortcutRow("Enter / 双击", "从图库或接触表进入调色页"),
            new ShortcutRow("C", "选中 2–4 张时进入对比页；调色页循环前后对比模式"),
            new ShortcutRow("方向键 / Space", "图库列表移动选中；Space 由列表默认行为打开预览（增强项）"),

            new ShortcutRow("工作流与批量", string.Empty, true),
            new ShortcutRow("Ctrl+S", "保存当前工作流"),
            new ShortcutRow("F5", "运行当前工作流"),
            new ShortcutRow("Esc", "取消正在运行的工作流"),
            new ShortcutRow("Ctrl+B", "打开批量处理（使用图库选中项）"),
            new ShortcutRow("Ctrl+Shift+B", "扫描文件夹并打开批量处理"),
            new ShortcutRow("Ctrl+M", "打开模型管理"),
            new ShortcutRow("Delete", "画布中删除选中节点（非文本编辑时）"),

            new ShortcutRow("画布缩放与平移", string.Empty, true),
            new ShortcutRow("滚轮 / Ctrl+滚轮", "以光标为锚点缩放画布（5%–400%）"),
            new ShortcutRow("Shift+滚轮", "水平平移画布"),
            new ShortcutRow("Ctrl+= / Ctrl+-", "放大 / 缩小"),
            new ShortcutRow("Ctrl+0", "缩放复位到 100%"),
            new ShortcutRow("F", "适应画布到视口"),

            new ShortcutRow("视图与设置", string.Empty, true),
            new ShortcutRow("Ctrl+L", "显示 / 隐藏底部日志抽屉（默认隐藏）"),
            new ShortcutRow("Ctrl+,", "打开设置"),
            new ShortcutRow("Ctrl+Alt+1 … 4", "布局预设：调色 / 工作流 / 对比 / 极简"),

            new ShortcutRow("对话框", string.Empty, true),
            new ShortcutRow("Enter", "确认默认主操作（如保存设置）"),
            new ShortcutRow("Esc", "取消并关闭当前对话框"),
        };
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标提前释放时忽略
        }
    }
}
