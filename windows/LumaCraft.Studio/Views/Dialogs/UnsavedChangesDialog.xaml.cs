using System.Windows;
using System.Windows.Input;

namespace LumaCraft.Studio.Views.Dialogs;

/// <summary>未保存更改对话框的用户选择。</summary>
public enum UnsavedChoice
{
    Save,
    Discard,
    Cancel
}

/// <summary>
/// 规范 10.4 / GAP-UNSAVED-01 的三选一对话框：
/// 保存并继续 / 不保存 / 取消，可选“记住本次选择”。
/// 调用方负责在 Save 分支真正执行保存，并在保存失败时保持原页面不关闭。
/// </summary>
public partial class UnsavedChangesDialog : Window
{
    public UnsavedChangesDialog(
        string title,
        string message,
        string saveText = "保存并继续",
        bool showRemember = true)
    {
        InitializeComponent();
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "未保存的更改" : title;
        MessageText.Text = message;
        SaveButton.Content = saveText;
        RememberCheck.Visibility = showRemember ? Visibility.Visible : Visibility.Collapsed;

        Loaded += (_, _) =>
        {
            // 默认焦点放在“保存并继续”，危险动作不抢默认焦点。
            SaveButton.Focus();
        };
    }

    /// <summary>用户选择；直接关闭窗口视为取消。</summary>
    public UnsavedChoice Choice { get; private set; } = UnsavedChoice.Cancel;

    /// <summary>是否勾选“下次不再询问”。</summary>
    public bool Remember => RememberCheck.IsChecked == true;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Choice = UnsavedChoice.Save;
        DialogResult = true;
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        Choice = UnsavedChoice.Discard;
        DialogResult = false;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Choice = UnsavedChoice.Cancel;
        DialogResult = false;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        Choice = UnsavedChoice.Cancel;
        DialogResult = false;
        e.Handled = true;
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
