using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ScriptEngine.Wpf;

/// <summary>
/// 脚本编辑器工具栏上的按钮。宿主把自己的命令（编译、运行、停止等）做成它放进
/// <see cref="RoslynScriptEditorControl.ToolbarStart"/>，外观就和自带的按钮一致；点击时光标留在代码里。
/// </summary>
public sealed class ScriptToolbarButton : Button
{
    /// <summary><see cref="IconBrush"/> 的依赖属性。</summary>
    public static readonly DependencyProperty IconBrushProperty = DependencyProperty.Register(
        nameof(IconBrush), typeof(Brush), typeof(ScriptToolbarButton), new PropertyMetadata(null, (target, _) => ((ScriptToolbarButton)target).UpdateIcon()));

    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Path? _icon;

    /// <summary>创建按钮。</summary>
    /// <param name="text">显示的文字；工具栏放不下时只显示图标，文字出现在提示里。</param>
    /// <param name="icon">16 × 16 范围内的线条图标；没有图标时始终显示文字。</param>
    /// <param name="toolTip">鼠标停留时的说明。</param>
    /// <param name="click">点击后执行的操作。</param>
    public ScriptToolbarButton(string text, Geometry? icon = null, string? toolTip = null, Action? click = null)
    {
        _text.Text = text ?? throw new ArgumentNullException(nameof(text));
        Focusable = false;
        ToolTip = toolTip ?? text;
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (icon is not null)
        {
            _icon = new Path
            {
                Data = icon,
                Width = 16,
                Height = 16,
                StrokeThickness = 1.3,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center
            };
            UpdateIcon();
            _text.Margin = new Thickness(6, 0, 0, 0);
            content.Children.Add(_icon);
        }
        content.Children.Add(_text);
        Content = content;
        if (click is not null) Click += (_, _) => click();
    }

    /// <summary>显示的文字。</summary>
    public string Text
    {
        get => _text.Text;
        set => _text.Text = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>图标颜色；为 null 时与文字相同。用来突出主要操作，可以绑定宿主的主题资源。</summary>
    public Brush? IconBrush
    {
        get => (Brush?)GetValue(IconBrushProperty);
        set => SetValue(IconBrushProperty, value);
    }

    /// <summary>文字占的宽度，只显示图标时能省出来的部分；测量之后才有值。</summary>
    internal double TextWidth => _icon is null ? 0 : _text.DesiredSize.Width;

    /// <summary>只显示图标。</summary>
    internal bool IsCompact
    {
        set => _text.Visibility = value && _icon is not null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateIcon() =>
        _icon?.SetBinding(Shape.StrokeProperty, new Binding(IconBrush is null ? nameof(Foreground) : nameof(IconBrush)) { Source = this });
}
