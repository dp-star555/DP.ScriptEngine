using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScriptEngine.Wpf;

/// <summary>编辑器顶部的工具栏：左边是宿主的命令，然后是编辑命令，右边是宿主的其他内容。</summary>
internal sealed class ScriptToolbar : Border
{
    private static readonly Geometry UndoIcon = Icon("M5,3 L2,6 L5,9 M2,6 H10 A4,4 0 0 1 10,14 H6");
    private static readonly Geometry RedoIcon = Icon("M11,3 L14,6 L11,9 M14,6 H6 A4,4 0 0 0 6,14 H10");
    private static readonly Geometry CommentIcon = Icon("M6.5,3 L3,13 M12.5,3 L9,13");
    private static readonly Geometry FormatIcon = Icon("M2,3 H14 M6,6.3 H14 M6,9.7 H14 M2,13 H14");
    private static readonly Geometry FindIcon = Icon("M11,6.8 A4.4,4.4 0 1 1 2.2,6.8 A4.4,4.4 0 1 1 11,6.8 M9.8,10 L14,14.2");
    private static readonly Geometry UsingIcon = Icon("M6,2 C4,2 4.2,3.5 4.2,5 C4.2,7 3.6,8 2,8 C3.6,8 4.2,9 4.2,11 C4.2,12.5 4,14 6,14 M10,2 C12,2 11.8,3.5 11.8,5 C11.8,7 12.4,8 14,8 C12.4,8 11.8,9 11.8,11 C11.8,12.5 12,14 10,14");
    private static readonly Geometry ReferenceIcon = Icon("M8,1.8 L13.8,4.8 V11.2 L8,14.2 L2.2,11.2 V4.8 Z M2.2,4.8 L8,7.8 L13.8,4.8 M8,7.8 V14.2");

    // 布局取整会让算出来的宽度差几个像素，留出余量避免在临界宽度上来回切换。
    private const double RoundingMargin = 8;

    private readonly Func<RoslynScriptEditorControl?> _editor;
    private readonly ScriptToolbarButton _undo;
    private readonly ScriptToolbarButton _redo;
    private readonly ScriptToolbarButton _references;
    private readonly ScriptToolbarButton[] _commands;
    private readonly ContentControl _start = new() { Focusable = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly ContentControl _end = new() { Focusable = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _startSeparator = Separator();
    private readonly Border[] _separators;
    private bool _compact;
    private double _textWidth;

    /// <param name="editor">命令作用的编辑器；多文件时是当前文件的。</param>
    /// <param name="editReferences">打开 DLL 引用管理。</param>
    public ScriptToolbar(Func<RoslynScriptEditorControl?> editor, Action editReferences)
    {
        _editor = editor;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(4, 3, 4, 3);
        _undo = Command("撤销", UndoIcon, "撤销（Ctrl+Z）", item => item.Undo());
        _redo = Command("重做", RedoIcon, "重做（Ctrl+Y）", item => item.Redo());
        _references = new ScriptToolbarButton("DLL 引用", ReferenceIcon, "管理脚本引用的 DLL", editReferences) { Visibility = Visibility.Collapsed };
        _commands = new[]
        {
            Command("注释", CommentIcon, "注释或取消注释选中的行（Ctrl+/）", item => item.ToggleLineComment()),
            Command("格式化", FormatIcon, "整理缩进和空格（Ctrl+Shift+F）", item => item.FormatDocument()),
            Command("查找", FindIcon, "查找（Ctrl+F），替换（Ctrl+H）", item => item.ShowFindReplace()),
            Command("using", UsingIcon, "管理 using 命名空间", item => item.EditUsings()),
            _references
        };
        // 撤销和重做的图标人人都认识，不占文字的位置。
        _undo.IsCompact = _redo.IsCompact = true;
        var second = Separator();
        var third = Separator();
        _separators = new[] { _startSeparator, second, third };
        var items = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var item in new UIElement[] { _start, _startSeparator, _undo, _redo, second, _commands[0], _commands[1], _commands[2], third, _commands[3], _references })
            items.Children.Add(item);
        var layout = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(_end, Dock.Right);
        layout.Children.Add(_end);
        layout.Children.Add(items);
        Child = layout;
        Start = null;
        Refresh();
    }

    /// <summary>左边宿主自己的内容。</summary>
    public object? Start
    {
        get => _start.Content;
        set
        {
            _start.Content = value;
            _startSeparator.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
            InvalidateMeasure();
        }
    }

    /// <summary>右边宿主自己的内容。</summary>
    public object? End
    {
        get => _end.Content;
        set
        {
            _end.Content = value;
            InvalidateMeasure();
        }
    }

    public bool ShowReferences
    {
        get => _references.Visibility == Visibility.Visible;
        set
        {
            _references.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            // 按钮多少变了，重新按完整文字判断放不放得下。
            SetCompact(false);
            InvalidateMeasure();
        }
    }

    /// <summary>按当前编辑器更新撤销和重做能不能用。</summary>
    public void Refresh()
    {
        var editor = _editor();
        _undo.IsEnabled = editor?.CanUndo == true;
        _redo.IsEnabled = editor?.CanRedo == true;
    }

    public void ApplyPalette(ScriptEditorPalette palette)
    {
        Background = palette.PopupAltBackground;
        BorderBrush = palette.PopupBorder;
        foreach (var separator in _separators) separator.Background = palette.PopupBorder;
        TextBlock.SetForeground(this, palette.ForegroundBrush);
        // 宿主放进来的普通按钮也用同一种外观，不受宿主主题里按钮尺寸和边框的影响。
        Resources[typeof(ScriptToolbarButton)] = ScriptEditorStyles.FlatButton(palette, typeof(ScriptToolbarButton));
        Resources[typeof(Button)] = ScriptEditorStyles.FlatButton(palette);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        // 只在需要切换时才改按钮：在测量过程中每次都改会让布局一直重来。
        var width = base.MeasureOverride(new Size(double.PositiveInfinity, constraint.Height)).Width;
        if (!_compact && width > constraint.Width)
        {
            _textWidth = _commands.Where(button => button.Visibility == Visibility.Visible).Sum(button => button.TextWidth);
            SetCompact(true);
        }
        else if (_compact && width + _textWidth + RoundingMargin <= constraint.Width)
        {
            SetCompact(false);
        }
        return base.MeasureOverride(constraint);
    }

    private void SetCompact(bool compact)
    {
        _compact = compact;
        foreach (var button in _commands)
        {
            button.IsCompact = compact;
            // 在测量过程中改的，中间各层不会自己重新测量，逐层标记后紧接着的测量才会用上新的宽度。
            for (var item = button.Content as DependencyObject; item is not null && item != this; item = VisualTreeHelper.GetParent(item))
                (item as UIElement)?.InvalidateMeasure();
        }
    }

    private ScriptToolbarButton Command(string text, Geometry icon, string toolTip, Action<RoslynScriptEditorControl> action) =>
        new(text, icon, toolTip, () =>
        {
            if (_editor() is { } editor) action(editor);
        });

    private static Border Separator() => new() { Width = 1, Height = 16, Margin = new Thickness(5, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };

    private static Geometry Icon(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }
}
