using System.Windows;
using System.Windows.Input;

namespace LumaCraft.Studio.Views;

/// <summary>新建用户工作流时要求输入名称；取消返回 null。</summary>
public partial class WorkflowNameDialog : Window
{
    public WorkflowNameDialog(string? initialName)
    {
        InitializeComponent();
        NameBox.Text = initialName?.Trim() ?? string.Empty;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    /// <summary>用户输入的名称；点击保存后有效。</summary>
    public string WorkflowName { get; private set; } = string.Empty;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            ShowError("请输入工作流名称。");
            return;
        }

        if (name.Length > 120)
        {
            ShowError("名称过长（上限 120 字）。");
            return;
        }

        WorkflowName = name;
        DialogResult = true;
    }

    private void NameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Save_Click(sender, e);
            e.Handled = true;
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        NameBox.Focus();
    }
}
