using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ScriptEngine.Wpf;

/// <summary>编辑器右上角的查找 / 替换条：边输入边标出全部匹配，不遮住代码以外的窗口。</summary>
internal sealed class ScriptFindBar : Border
{
    private readonly RoslynScriptEditorControl _editor;
    private readonly TextBox _find = new() { Width = 200 };
    private readonly TextBox _replace = new() { Width = 200 };
    private readonly ToggleButton _matchCase = Toggle("Aa", "区分大小写");
    private readonly ToggleButton _wholeWord = Toggle("ab|", "全字匹配");
    private readonly TextBlock _count = new() { MinWidth = 56, Margin = new Thickness(8, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _previous;
    private readonly Button _next;
    private readonly Button _close;
    private readonly Button _replaceOne;
    private readonly Button _replaceAll;
    private readonly FrameworkElement _replaceRow;

    public ScriptFindBar(RoslynScriptEditorControl editor)
    {
        _editor = editor;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 6, 22, 0);
        Padding = new Thickness(6);
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(3);
        Visibility = Visibility.Collapsed;
        _previous = Command("↑", "上一个（Shift+Enter）", () => Move(forward: false));
        _next = Command("↓", "下一个（Enter）", () => Move(forward: true));
        _close = Command("✕", "关闭（Esc）", Close);
        _replaceOne = Command("替换", null, ReplaceOne);
        _replaceAll = Command("全部替换", null, ReplaceAll);
        _replaceRow = Row(new Thickness(0, 4, 0, 0), _replace, _replaceOne, _replaceAll);
        var rows = new StackPanel();
        rows.Children.Add(Row(default, _find, _matchCase, _wholeWord, _count, _previous, _next, _close));
        rows.Children.Add(_replaceRow);
        Child = rows;
        _find.TextChanged += (_, _) => Search(reveal: true);
        _matchCase.Click += (_, _) => Search(reveal: true);
        _wholeWord.Click += (_, _) => Search(reveal: true);
        PreviewKeyDown += OnKeyDown;
    }

    public string SearchText => _find.Text;

    public bool MatchCase => _matchCase.IsChecked == true;

    public bool WholeWord => _wholeWord.IsChecked == true;

    /// <summary>打开；选中的单行文字作为查找内容。</summary>
    public void Open(bool showReplace)
    {
        _replaceRow.Visibility = showReplace ? Visibility.Visible : Visibility.Collapsed;
        Visibility = Visibility.Visible;
        var selected = _editor.SelectedText;
        if (selected.Length > 0 && selected.IndexOf('\n') < 0) _find.Text = selected;
        Search(reveal: false);
        _find.Focus();
        _find.SelectAll();
    }

    public void Close()
    {
        if (Visibility != Visibility.Visible) return;
        Visibility = Visibility.Collapsed;
        _editor.ShowMatches(Array.Empty<RoslynScriptTextSpan>());
        _editor.Focus();
    }

    /// <summary>重新标出全部匹配；文字改动后也调用。</summary>
    public void Search(bool reveal)
    {
        if (Visibility != Visibility.Visible) return;
        var matches = _editor.FindAll(_find.Text, MatchCase, WholeWord);
        _editor.ShowMatches(matches);
        if (reveal && matches.Count > 0)
        {
            var next = matches.FirstOrDefault(item => item.Start >= _editor.SelectionStart) ?? matches[0];
            _editor.Select(next.Start, next.Length);
        }
        UpdateCount(matches);
    }

    public void Move(bool forward)
    {
        _editor.FindNext(_find.Text, MatchCase, WholeWord, forward: forward);
        UpdateCount(_editor.FindAll(_find.Text, MatchCase, WholeWord));
    }

    public void ApplyPalette(ScriptEditorPalette palette)
    {
        Background = palette.PopupAltBackground;
        BorderBrush = palette.PopupBorder;
        _count.Foreground = palette.Muted;
        _find.Style = _replace.Style = ScriptEditorStyles.TextInput(palette);
        _matchCase.Style = _wholeWord.Style = ScriptEditorStyles.FlatButton(palette, typeof(ToggleButton));
        foreach (var button in new[] { _previous, _next, _close, _replaceOne, _replaceAll }) button.Style = ScriptEditorStyles.FlatButton(palette);
    }

    private void UpdateCount(IReadOnlyList<RoslynScriptTextSpan> matches)
    {
        var current = 0;
        for (var index = 0; index < matches.Count; index++)
            if (matches[index].Start == _editor.SelectionStart && _editor.SelectionLength > 0) current = index + 1;
        _count.Text = _find.Text.Length == 0 ? string.Empty
            : matches.Count == 0 ? "无匹配"
            : current > 0 ? $"{current} / {matches.Count}" : $"共 {matches.Count} 处";
        _previous.IsEnabled = _next.IsEnabled = _replaceOne.IsEnabled = _replaceAll.IsEnabled = matches.Count > 0;
    }

    private void ReplaceOne()
    {
        var comparison = MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (_find.Text.Length > 0 && string.Equals(_editor.SelectedText, _find.Text, comparison))
            _editor.Replace(_editor.SelectionStart, _editor.SelectionLength, _replace.Text);
        Move(forward: true);
    }

    private void ReplaceAll()
    {
        var count = _editor.ReplaceAll(_find.Text, _replace.Text, MatchCase, WholeWord);
        Search(reveal: false);
        _count.Text = $"已替换 {count} 处";
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.Enter && _replace.IsKeyboardFocusWithin) ReplaceOne();
        else if (e.Key == Key.Enter && _find.IsKeyboardFocusWithin) Move((Keyboard.Modifiers & ModifierKeys.Shift) == 0);
        else if (e.Key == Key.F3) Move((Keyboard.Modifiers & ModifierKeys.Shift) == 0);
        else if (e.Key == Key.H && Keyboard.Modifiers == ModifierKeys.Control) _replaceRow.Visibility = Visibility.Visible;
        else return;
        e.Handled = true;
    }

    private static StackPanel Row(Thickness margin, params UIElement[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = margin };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    private static ToggleButton Toggle(string text, string toolTip) =>
        new() { Content = text, ToolTip = toolTip, Focusable = false, Margin = new Thickness(4, 0, 0, 0) };

    private static Button Command(string text, string? toolTip, Action action)
    {
        var button = new Button { Content = text, ToolTip = toolTip, Focusable = false, Margin = new Thickness(2, 0, 0, 0) };
        button.Click += (_, _) => action();
        return button;
    }
}
