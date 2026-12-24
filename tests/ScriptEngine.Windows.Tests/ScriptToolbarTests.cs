using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using ScriptEngine.Wpf;

namespace ScriptEngine.Windows.Tests;

/// <summary>编辑器自带的工具栏和 using 管理。</summary>
public sealed class ScriptToolbarTests
{
    private const string Source = "// 说明\nusing System;\nusing static System.Math;\nusing Text = System.Text;\n\npublic class Demo\n{\n    int a;\n    int b;\n}\n";

    [Fact]
    public void Buttons_WorkOnTheEditorAndKeepTheSelection() => RunInSta(() =>
    {
        using var editor = new RoslynScriptEditorControl { ScriptText = Source };
        editor.ResetHistory();
        var window = Show(editor, 900);
        Assert.False(Find(editor, "撤销").IsEnabled);
        Assert.False(Find(editor, "重做").IsEnabled);

        editor.Select(editor.ScriptText.IndexOf("    int a", StringComparison.Ordinal), "    int a;\n    int b;".Length);
        Click(editor, "注释");
        Assert.Contains("    // int a;\n    // int b;", editor.ScriptText);
        Assert.True(Find(editor, "撤销").IsEnabled);
        Click(editor, "注释");
        Assert.Equal(Source, editor.ScriptText);
        Click(editor, "撤销");
        Click(editor, "撤销");
        Assert.False(Find(editor, "撤销").IsEnabled);
        Assert.True(Find(editor, "重做").IsEnabled);

        editor.Replace(editor.ScriptText.IndexOf("int a;", StringComparison.Ordinal), 0, "   ");
        Click(editor, "格式化");
        Assert.Equal(Source, editor.ScriptText);
        Click(editor, "查找");
        Assert.Equal(Visibility.Visible, editor.FindBar.Visibility);
        window.Close();
    });

    [Fact]
    public void NarrowEditor_ShowsIconsOnly_AndWideShowsTextAgain() => RunInSta(() =>
    {
        using var editor = new RoslynScriptEditorControl { ScriptText = Source, CanEditReferences = true };
        var window = Show(editor, 900);
        var wide = Find(editor, "格式化").ActualWidth;
        window.Width = 330;
        Pump();
        var narrow = Find(editor, "格式化").ActualWidth;
        Assert.True(narrow < wide - 20, $"{narrow} / {wide}");
        // 图标全部放得下，最后一个没有被裁掉。
        var last = Find(editor, "DLL 引用");
        Assert.True(last.TranslatePoint(new Point(last.ActualWidth, 0), editor).X <= editor.ActualWidth);
        // 逐步拉宽，经过临界宽度时布局也要稳定下来。
        for (var width = 330; width <= 900; width += 3)
        {
            window.Width = width;
            Pump();
        }
        Assert.Equal(wide, Find(editor, "格式化").ActualWidth, 1);
        window.Close();

        // 一开始就窄的也一样。
        using var small = new RoslynScriptEditorControl { ScriptText = Source, CanEditReferences = true };
        window = Show(small, 330);
        Assert.Equal(narrow, Find(small, "格式化").ActualWidth, 1);
        last = Find(small, "DLL 引用");
        Assert.True(last.TranslatePoint(new Point(last.ActualWidth, 0), small).X <= small.ActualWidth);
        window.Close();
    });

    [Fact]
    public void HostContent_IsShownAndReferencesAreOptIn() => RunInSta(() =>
    {
        var clicked = 0;
        var plain = new Button { Content = "保存" };
        var run = new ScriptToolbarButton("运行", Geometry.Parse("M4,3 L12,8 L4,13 Z"), click: () => clicked++);
        var host = new StackPanel { Orientation = Orientation.Horizontal, Children = { run, plain } };
        using var editor = new RoslynScriptEditorControl { ScriptText = Source, ToolbarStart = host, ToolbarEnd = new TextBlock { Text = "已编译" } };
        var window = Show(editor, 900);

        Assert.True(run.IsVisible && plain.IsVisible);
        Assert.True(run.TranslatePoint(default, editor).X < Find(editor, "撤销").TranslatePoint(default, editor).X);
        // 普通按钮也用工具栏的外观。
        Assert.Equal(run.ActualHeight, plain.ActualHeight, 1);
        run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(1, clicked);
        Assert.False(Find(editor, "DLL 引用").IsVisible);
        editor.CanEditReferences = true;
        Pump();
        Assert.True(Find(editor, "DLL 引用").IsVisible);
        editor.ShowToolbar = false;
        Pump();
        Assert.False(run.IsVisible);
        window.Close();
    });

    [Fact]
    public void Usings_ChangeOnlyTheirLines_KeepTheCaretAndUndoOnce() => RunInSta(() =>
    {
        using var editor = new RoslynScriptEditorControl { ScriptText = Source };
        editor.ResetHistory();
        editor.CaretOffset = Source.IndexOf("int b", StringComparison.Ordinal);

        editor.SetUsings(new[] { "System", "static System.Math", "Text = System.Text", "System.Linq" });
        Assert.Equal(Source.Replace("using Text = System.Text;\n", "using Text = System.Text;\nusing System.Linq;\n"), editor.ScriptText);
        Assert.Equal(editor.ScriptText.IndexOf("int b", StringComparison.Ordinal), editor.CaretOffset);
        editor.Undo();
        Assert.Equal(Source, editor.ScriptText);

        editor.ResetHistory();
        editor.SetUsings(RoslynScriptService.GetUsings(Source));
        Assert.False(editor.CanUndo);
    });

    [Fact]
    public void UsingWindow_KeepsStaticAndAliasEntries_AndRejectsInvalidText() => RunInSta(() =>
    {
        var window = new ScriptUsingWindow(new Button(), RoslynScriptService.GetUsings(Source), new[] { "DP.WorkFlow" });
        Assert.Equal(3, window.Entries.Count);
        Assert.True(window.Add("using System.IO;"));
        Assert.True(window.Add(" System.IO "));
        Assert.True(window.Add("static System.Console"));
        foreach (var invalid in new[] { null, "", "  ", "1abc", "System.", "a b", "class A { }", "System; using X" })
            Assert.False(window.Add(invalid), invalid);
        Assert.Equal(5, window.Entries.Count);
        Assert.Contains("System.IO", window.Entries);
        window.Close();
    });

    [Fact]
    public void Project_HasOneToolbarForTheActiveFile() => RunInSta(() =>
    {
        using var project = new RoslynScriptProjectEditorControl
        {
            Project = new RoslynScriptProject { SourceFiles = new[] { new RoslynScriptSourceFile("A.cs", "class A { }"), new RoslynScriptSourceFile("B.cs", "class B { }") } }
        };
        var window = Show(project, 900);
        Assert.False(project.ActiveEditor.ShowToolbar);
        Click(project, "注释");
        Assert.Equal("// class A { }", project.ActiveEditor.ScriptText);
        Assert.True(Find(project, "撤销").IsEnabled);

        project.SelectFile("B.cs");
        Pump();
        Assert.False(Find(project, "撤销").IsEnabled);
        Click(project, "注释");
        Assert.Equal("// class B { }", project.ActiveEditor.ScriptText);
        window.Close();
    });

    private static ScriptToolbarButton Find(DependencyObject root, string text) =>
        Descendants(root).OfType<ScriptToolbar>().SelectMany(Descendants).OfType<ScriptToolbarButton>().Single(item => item.Text == text);

    private static void Click(DependencyObject root, string text)
    {
        Find(root, text).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is UIElement { Visibility: Visibility.Collapsed } and ScriptToolbar) continue;
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }

    private static Window Show(UIElement content, double width)
    {
        var window = new Window { Content = content, Width = width, Height = 400, WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        Pump();
        return window;
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void RunInSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
