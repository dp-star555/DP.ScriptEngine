using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Shape = System.Windows.Shapes.Shape;

namespace ScriptEngine.Wpf;

/// <summary>编辑器自带的调试按钮：“调试”附加 Visual Studio 并打开脚本源码，“结束调试”恢复正常编译。</summary>
internal sealed class ScriptDebugBar : Border
{
    private readonly Button _start;
    private readonly Button _stop;
    private bool _starting;

    /// <param name="start">开始调试。</param>
    public ScriptDebugBar(Func<Task> start)
    {
        _start = CreateButton("调试", "M0,0 L9,5 L0,10 Z", "附加 Visual Studio 并打开脚本源码，下断点后照常运行脚本");
        _stop = CreateButton("结束调试", "M0,0 L9,0 L9,9 L0,9 Z", "所有脚本恢复正常编译");
        _start.Click += async (_, _) => await StartAsync(start);
        _stop.Click += (_, _) => RoslynScriptDebugging.Disable();
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(4, 3, 4, 3);
        Visibility = Visibility.Collapsed;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_start);
        row.Children.Add(_stop);
        Child = row;
        // 开关是进程级的：只在控件显示期间订阅，避免静态事件一直引用已关闭的编辑器。
        Loaded += (_, _) =>
        {
            RoslynScriptDebugging.EnabledChanged -= OnEnabledChanged;
            RoslynScriptDebugging.EnabledChanged += OnEnabledChanged;
            UpdateButtons();
        };
        Unloaded += (_, _) => RoslynScriptDebugging.EnabledChanged -= OnEnabledChanged;
        UpdateButtons();
    }

    /// <summary>跟随编辑器配色。</summary>
    public void ApplyPalette(ScriptEditorPalette palette)
    {
        Background = palette.PopupAltBackground;
        BorderBrush = palette.PopupBorder;
        foreach (var button in new[] { _start, _stop })
        {
            button.Foreground = palette.ForegroundBrush;
            button.Style = CreateStyle(palette);
        }
    }

    private async Task StartAsync(Func<Task> start)
    {
        if (_starting) return;
        _starting = true;
        UpdateButtons();
        try
        {
            await start();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception
                                           or InvalidOperationException or ArgumentException)
        {
            ScriptEditorDialogs.Error(this, exception.Message, "脚本调试");
        }
        finally
        {
            _starting = false;
            UpdateButtons();
        }
    }

    private void OnEnabledChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) UpdateButtons();
        else Dispatcher.BeginInvoke(new Action(UpdateButtons));
    }

    private void UpdateButtons()
    {
        _start.IsEnabled = !_starting;
        _stop.Visibility = RoslynScriptDebugging.IsEnabled && !_starting ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Button CreateButton(string text, string icon, string toolTip)
    {
        var button = new Button { ToolTip = toolTip, Focusable = false, Margin = new Thickness(0, 0, 4, 0) };
        var shape = new System.Windows.Shapes.Path { Data = Geometry.Parse(icon), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        shape.SetBinding(Shape.FillProperty, new Binding(nameof(Control.Foreground)) { Source = button });
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(shape);
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        button.Content = content;
        return button;
    }

    private static Style CreateStyle(ScriptEditorPalette palette)
    {
        var frame = new FrameworkElementFactory(typeof(Border), "Frame");
        frame.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        frame.SetValue(Border.PaddingProperty, new Thickness(8, 3, 8, 3));
        frame.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        var template = new ControlTemplate(typeof(Button)) { VisualTree = frame };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, palette.BraceBackground, "Frame"));
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45, "Frame"));
        template.Triggers.Add(hover);
        template.Triggers.Add(disabled);
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }
}
