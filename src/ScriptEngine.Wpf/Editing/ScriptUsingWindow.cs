using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.CodeAnalysis.CSharp;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace ScriptEngine.Wpf;

/// <summary>添加和删除脚本开头的 using。</summary>
internal sealed class ScriptUsingWindow : Window
{
    private static readonly string[] CommonNamespaces =
    {
        "System", "System.Collections.Generic", "System.Diagnostics", "System.Globalization", "System.IO",
        "System.Linq", "System.Net.Http", "System.Text", "System.Text.Json", "System.Threading", "System.Threading.Tasks"
    };

    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Extended, ToolTip = "选中后按 Delete 删除" };
    private readonly ComboBox _input = new() { IsEditable = true, IsTextSearchEnabled = true, ToolTip = "命名空间，例如 System.Text；回车添加" };
    private readonly TextBlock _error = new() { Foreground = System.Windows.Media.Brushes.IndianRed, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };

    /// <param name="owner">所属的编辑器。</param>
    /// <param name="entries">脚本现有的 using 项。</param>
    /// <param name="suggestions">除常用命名空间外，宿主建议的命名空间。</param>
    public ScriptUsingWindow(DependencyObject owner, IEnumerable<string> entries, IEnumerable<string> suggestions)
    {
        Title = "using 管理";
        Width = 480;
        Height = 440;
        MinWidth = 360;
        MinHeight = 300;
        ScriptEditorDialogs.Apply(this, owner);
        foreach (var item in CommonNamespaces.Concat(suggestions).Distinct(StringComparer.Ordinal).OrderBy(item => item, StringComparer.Ordinal))
            _input.Items.Add(item);
        foreach (var item in entries) _list.Items.Add(item);

        var add = ScriptEditorDialogs.Button("添加");
        add.Click += (_, _) => AddInput();
        var remove = ScriptEditorDialogs.Button("删除选中");
        remove.Click += (_, _) => RemoveSelected();
        var ok = ScriptEditorDialogs.Button("确定");
        ok.Click += (_, _) => DialogResult = true;
        var cancel = ScriptEditorDialogs.Button("取消", isCancel: true);
        var input = new DockPanel();
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(add, Dock.Right);
        input.Children.Add(remove);
        input.Children.Add(add);
        input.Children.Add(_input);
        DockPanel.SetDock(input, Dock.Top);
        DockPanel.SetDock(_error, Dock.Top);
        _list.Margin = new Thickness(0, 10, 0, 0);
        var body = new DockPanel { Margin = new Thickness(16) };
        body.Children.Add(ScriptEditorDialogs.Footer(ok, cancel));
        body.Children.Add(input);
        body.Children.Add(_error);
        body.Children.Add(_list);
        Content = body;
        _input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            AddInput();
            e.Handled = true;
        };
        _list.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Delete) return;
            RemoveSelected();
            e.Handled = true;
        };
        Loaded += (_, _) => _input.Focus();
    }

    /// <summary>编辑后的 using 项，包括静态导入和别名。</summary>
    public IReadOnlyList<string> Entries => _list.Items.Cast<string>().ToArray();

    /// <summary>添加一项；可以是命名空间、静态导入或别名，写不写 using 和分号都行。写法不对时返回 false。</summary>
    public bool Add(string? text)
    {
        if (Parse(text) is not { } entry)
        {
            _error.Text = "请输入有效的命名空间，例如 System.Text。";
            _error.Visibility = Visibility.Visible;
            return false;
        }
        _error.Visibility = Visibility.Collapsed;
        if (!_list.Items.Contains(entry)) _list.Items.Add(entry);
        _list.SelectedItem = entry;
        _list.ScrollIntoView(entry);
        return true;
    }

    private void AddInput()
    {
        if (Add(_input.Text)) _input.Text = string.Empty;
        _input.Focus();
    }

    private void RemoveSelected()
    {
        foreach (var item in _list.SelectedItems.Cast<object>().ToArray()) _list.Items.Remove(item);
    }

    private static string? Parse(string? text)
    {
        var value = (text ?? string.Empty).Trim().TrimEnd(';').Trim();
        if (value.Length == 0) return null;
        var source = (value.StartsWith("using ", StringComparison.Ordinal) || value.StartsWith("global ", StringComparison.Ordinal) ? value : "using " + value) + ";";
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        return root.Usings.Count == 1 && root.Members.Count == 0 && root.GetDiagnostics().All(item => item.Severity != DiagnosticSeverity.Error)
            ? RoslynScriptService.GetUsings(source)[0]
            : null;
    }
}
