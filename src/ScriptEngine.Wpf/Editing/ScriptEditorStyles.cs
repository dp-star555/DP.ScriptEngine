using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ScriptEngine.Wpf;

/// <summary>编辑器自带工具条、查找条和错误列表的控件样式；颜色取自编辑器配色，不受宿主主题里按钮、输入框尺寸的影响。</summary>
internal static class ScriptEditorStyles
{
    /// <summary>无边框按钮，鼠标移上去显示底色；用于开关按钮时选中也显示底色。</summary>
    public static Style FlatButton(ScriptEditorPalette palette, Type? type = null)
    {
        type ??= typeof(Button);
        var template = new ControlTemplate(type) { VisualTree = Frame(new CornerRadius(3)) };
        if (type == typeof(ToggleButton)) template.Triggers.Add(Highlight(ToggleButton.IsCheckedProperty, palette.BraceBackground));
        template.Triggers.Add(Highlight(UIElement.IsMouseOverProperty, palette.BraceBackground));
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45, "Frame"));
        template.Triggers.Add(disabled);
        var style = new Style(type);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 3, 8, 3)));
        style.Setters.Add(new Setter(Control.ForegroundProperty, palette.ForegroundBrush));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        return style;
    }

    public static Style ListItem(ScriptEditorPalette palette, Thickness padding, bool focusable = true)
    {
        var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = Frame(new CornerRadius(0)) };
        template.Triggers.Add(Highlight(UIElement.IsMouseOverProperty, palette.CurrentLine));
        template.Triggers.Add(Highlight(ListBoxItem.IsSelectedProperty, palette.Selection));
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(Control.PaddingProperty, padding));
        style.Setters.Add(new Setter(Control.ForegroundProperty, palette.ForegroundBrush));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(UIElement.FocusableProperty, focusable));
        return style;
    }

    public static Style TextInput(ScriptEditorPalette palette)
    {
        var frame = new FrameworkElementFactory(typeof(Border), "Frame");
        frame.SetValue(Border.BackgroundProperty, palette.BackgroundBrush);
        frame.SetValue(Border.BorderBrushProperty, palette.PopupBorder);
        frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
        var host = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        host.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 2, 4, 2));
        host.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        frame.AppendChild(host);
        var template = new ControlTemplate(typeof(TextBox)) { VisualTree = frame };
        var focused = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
        focused.Setters.Add(new Setter(Border.BorderBrushProperty, palette.Accent, "Frame"));
        template.Triggers.Add(focused);
        var style = new Style(typeof(TextBox));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(Control.ForegroundProperty, palette.ForegroundBrush));
        style.Setters.Add(new Setter(TextBoxBase.CaretBrushProperty, palette.ForegroundBrush));
        return style;
    }

    private static FrameworkElementFactory Frame(CornerRadius radius)
    {
        var frame = new FrameworkElementFactory(typeof(Border), "Frame");
        frame.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        frame.SetValue(Border.CornerRadiusProperty, radius);
        frame.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        frame.AppendChild(content);
        return frame;
    }

    private static Trigger Highlight(DependencyProperty property, Brush brush)
    {
        var trigger = new Trigger { Property = property, Value = true };
        trigger.Setters.Add(new Setter(Border.BackgroundProperty, brush, "Frame"));
        return trigger;
    }
}
