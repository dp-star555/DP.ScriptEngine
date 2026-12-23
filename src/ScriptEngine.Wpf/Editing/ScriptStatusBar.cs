using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Shapes;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace ScriptEngine.Wpf;

/// <summary>编辑器底部的状态条：错误和警告数量（点击展开列表，点一行跳过去）、光标位置。</summary>
internal sealed class ScriptStatusBar : Border
{
    // 错误很多时通常是同一处引起的，列表只列前面这些。
    private const int MaximumRows = 200;
    private readonly ToggleButton _summary = new() { Focusable = false, ToolTip = "展开或收起错误列表，F8 跳到下一处" };
    private readonly TextBlock _errorCount = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _warningCount = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Ellipse _errorDot = Dot();
    private readonly Ellipse _warningDot = Dot();
    private readonly TextBlock _position = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
    private readonly Border _separator = new() { Height = 1 };
    private readonly ListBox _list = new()
    {
        MaxHeight = 140,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(0),
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Visibility = Visibility.Collapsed
    };

    private IReadOnlyList<RoslynScriptDiagnostic> _diagnostics = Array.Empty<RoslynScriptDiagnostic>();
    private ScriptEditorPalette _palette = ScriptEditorPalette.From(null, null);

    public ScriptStatusBar()
    {
        BorderThickness = new Thickness(0, 1, 0, 0);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        var summary = new StackPanel { Orientation = Orientation.Horizontal };
        _errorDot.Margin = new Thickness(0, 0, 5, 0);
        _warningDot.Margin = new Thickness(12, 0, 5, 0);
        summary.Children.Add(_errorDot);
        summary.Children.Add(_errorCount);
        summary.Children.Add(_warningDot);
        summary.Children.Add(_warningCount);
        _summary.Content = summary;
        _summary.Click += (_, _) => UpdateList();
        var bar = new DockPanel { LastChildFill = false, Margin = new Thickness(2) };
        DockPanel.SetDock(_position, Dock.Right);
        bar.Children.Add(_position);
        bar.Children.Add(_summary);
        var layout = new StackPanel();
        layout.Children.Add(_list);
        layout.Children.Add(_separator);
        layout.Children.Add(bar);
        Child = layout;
        _list.PreviewMouseLeftButtonUp += (_, _) => Request();
        _list.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Request();
            e.Handled = true;
        };
        SetDiagnostics(_diagnostics);
    }

    /// <summary>用户在列表里选了一条，请求跳过去。</summary>
    public event EventHandler<RoslynScriptDiagnostic>? DiagnosticRequested;

    /// <summary>错误列表是否展开；没有错误和警告时不占位置。</summary>
    public bool IsListOpen
    {
        get => _summary.IsChecked == true;
        set
        {
            if (IsListOpen == value) return;
            _summary.IsChecked = value;
            UpdateList();
        }
    }

    public bool HasErrors => _diagnostics.Any(item => item.Severity == DiagnosticSeverity.Error);

    public void SetDiagnostics(IReadOnlyList<RoslynScriptDiagnostic> diagnostics)
    {
        _diagnostics = diagnostics;
        var errors = diagnostics.Count(item => item.Severity == DiagnosticSeverity.Error);
        var warnings = diagnostics.Count - errors;
        _errorCount.Text = $"{errors} 个错误";
        _warningCount.Text = $"{warnings} 个警告";
        _warningDot.Visibility = _warningCount.Visibility = warnings > 0 ? Visibility.Visible : Visibility.Collapsed;
        _errorDot.Fill = errors > 0 ? _palette.Error : _palette.PopupBorder;
        _errorCount.Foreground = errors > 0 ? _palette.ForegroundBrush : _palette.Muted;
        UpdateList();
    }

    public void SetPosition(int line, int column) => _position.Text = $"行 {line}  列 {column}";

    public void ApplyPalette(ScriptEditorPalette palette)
    {
        _palette = palette;
        Background = palette.PopupAltBackground;
        BorderBrush = _separator.Background = palette.PopupBorder;
        _list.Background = palette.BackgroundBrush;
        _list.Foreground = palette.ForegroundBrush;
        _list.ItemContainerStyle = ScriptEditorStyles.ListItem(palette, new Thickness(10, 3, 10, 3));
        _summary.Style = ScriptEditorStyles.FlatButton(palette, typeof(ToggleButton));
        _warningDot.Fill = palette.Warning;
        _warningCount.Foreground = palette.ForegroundBrush;
        _position.Foreground = palette.Muted;
        SetDiagnostics(_diagnostics);
    }

    private void UpdateList()
    {
        var open = IsListOpen && _diagnostics.Count > 0;
        _list.Visibility = _separator.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        _list.ItemsSource = open
            ? _diagnostics.OrderByDescending(item => item.Origin == RoslynScriptDiagnosticOrigin.Runtime)
                .ThenByDescending(item => item.Severity).ThenBy(item => item.Line).Take(MaximumRows).Select(CreateRow).ToArray()
            : null;
    }

    private void Request()
    {
        if ((_list.SelectedItem as FrameworkElement)?.Tag is RoslynScriptDiagnostic diagnostic) DiagnosticRequested?.Invoke(this, diagnostic);
    }

    private FrameworkElement CreateRow(RoslynScriptDiagnostic diagnostic)
    {
        var row = new DockPanel { Tag = diagnostic, Background = System.Windows.Media.Brushes.Transparent };
        var dot = Dot();
        dot.Fill = _palette.Severity(diagnostic.Severity);
        dot.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(dot);
        row.Children.Add(new TextBlock
        {
            Text = diagnostic.Line > 0 ? $"第 {diagnostic.Line} 行" : "整个脚本",
            MinWidth = 64,
            Foreground = _palette.Muted,
            VerticalAlignment = VerticalAlignment.Center
        });
        var id = new TextBlock
        {
            Text = diagnostic.Origin == RoslynScriptDiagnosticOrigin.Runtime ? "上次运行出错 · " + diagnostic.Id : diagnostic.Id,
            Foreground = _palette.Muted,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(id, Dock.Right);
        row.Children.Add(id);
        row.Children.Add(new TextBlock { Text = diagnostic.Message, ToolTip = diagnostic.Message, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private static Ellipse Dot() => new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
}
