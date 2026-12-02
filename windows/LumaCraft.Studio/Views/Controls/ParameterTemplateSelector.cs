using System.Windows;
using System.Windows.Controls;
using LumaCraft.Studio.Workflow;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>按参数类型选择编辑器模板：文本/数字、布尔、严格下拉三套。</summary>
public sealed class ParameterTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TextTemplate { get; set; }

    public DataTemplate? BoolTemplate { get; set; }

    public DataTemplate? ChoiceTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is ParameterViewModel parameter)
        {
            if (parameter.Kind == ParameterKind.Boolean)
            {
                return BoolTemplate ?? base.SelectTemplate(item, container);
            }

            if (parameter.UseChoiceEditor)
            {
                return ChoiceTemplate ?? base.SelectTemplate(item, container);
            }

            return TextTemplate ?? base.SelectTemplate(item, container);
        }

        return base.SelectTemplate(item, container);
    }
}
