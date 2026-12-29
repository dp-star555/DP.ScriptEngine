using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ScriptEngine.Wpf;
using UserControl = System.Windows.Controls.UserControl;

namespace ScriptEngine.Windows.Tests;

/// <summary>编辑器左侧断点栏：设置、跟随编辑、与进程内的断点保持一致。</summary>
public sealed class ScriptBreakpointMarginTests
{
    private const string Source = "using ScriptEngine;\n\npublic sealed class Demo : ICSharpProgram\n{\n    public ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)\n    {\n        var value = 1;\n\n        value += 2;\n        return new(value);\n    }\n}\n";
    private readonly string _id = Guid.NewGuid().ToString("N");

    [Fact]
    public void Breakpoint_SnapsTogglesAndSurvivesReopening() => RunInSta(() =>
    {
        var editor = new RoslynScriptEditorControl { ScriptText = Source };
        var window = Show(editor);
        Assert.False(Margin(editor).IsVisible);
        Assert.False(editor.ToggleBreakpoint(7));

        editor.ScriptId = _id;
        Pump();
        Assert.True(Margin(editor).IsVisible);
        Assert.True(editor.ToggleBreakpoint(8));
        Assert.Equal(new[] { 9 }, Lines());
        Assert.True(editor.ToggleBreakpoint(7));
        Assert.Equal(new[] { 7, 9 }, Lines());
        Assert.True(editor.ToggleBreakpoint(9));
        Assert.Equal(new[] { 7 }, Lines());
        Assert.False(editor.ToggleBreakpoint(12));
        window.Close();
        editor.Dispose();

        var reopened = new RoslynScriptEditorControl { ScriptId = _id, ScriptText = Source };
        window = Show(reopened);
        Assert.Equal(7, Assert.Single(Margin(reopened).Current()).Line);
        reopened.ClearBreakpoints();
        Assert.False(RoslynScriptDebugging.HasBreakpoints(_id));
        window.Close();
        reopened.Dispose();
    });

    [Fact]
    public void Breakpoint_FollowsEditsAndIsRemovedWithItsLine() => RunInSta(() =>
    {
        var editor = new RoslynScriptEditorControl { ScriptText = Source, ScriptId = _id };
        var window = Show(editor);
        editor.ToggleBreakpoint(9);

        editor.Replace(0, 0, "// 1\n// 2\n");
        Assert.Equal(new[] { 11 }, Lines());
        var start = editor.ScriptText.IndexOf("value += 2", StringComparison.Ordinal);
        editor.Replace(start, 0, "\n");
        Assert.Equal(new[] { 12 }, Lines());
        editor.Replace(editor.ScriptText.IndexOf("+= 2", StringComparison.Ordinal) + 3, 1, "30");
        Assert.Equal("value += 30;", RoslynScriptDebugging.GetBreakpoints(_id).Single().LineText.Trim());

        // 整篇替换（格式化、粘贴）后按文字找回。
        editor.Replace(0, editor.TextLength, "\n\n" + Source.Replace("value += 2", "value += 30"));
        Assert.Equal(new[] { 11 }, Lines());

        start = editor.ScriptText.IndexOf("        value += 30;", StringComparison.Ordinal);
        editor.Replace(start, "        value += 30;\n".Length, string.Empty);
        Assert.False(RoslynScriptDebugging.HasBreakpoints(_id));
        window.Close();
        editor.Dispose();
    });

    [Fact]
    public void DisablingBreakpoints_KeepsThemAndUpdatesOpenEditors() => RunInSta(() =>
    {
        var editor = new RoslynScriptEditorControl { ScriptText = Source, ScriptId = _id };
        var window = Show(editor);
        editor.ToggleBreakpoint(9);
        var enabled = Margin(editor).ToolTip;
        try
        {
            // 设置可能在别的线程上改。
            Task.Run(() => RoslynScriptSettings.BreakpointsEnabled = false).Wait();
            Pump();
            Assert.NotEqual(enabled, Margin(editor).ToolTip);
            Assert.Equal(new[] { 9 }, Lines());
            Assert.False(RoslynScriptDebugging.HasBreakpoints(_id));
            Assert.True(editor.ToggleBreakpoint(7));
            Assert.Equal(new[] { 7, 9 }, Lines());
        }
        finally
        {
            RoslynScriptSettings.BreakpointsEnabled = true;
        }
        Pump();
        Assert.Equal(enabled, Margin(editor).ToolTip);
        Assert.True(RoslynScriptDebugging.HasBreakpoints(_id));
        window.Close();
        editor.Dispose();
    });

    [Fact]
    public void LoadingAnotherText_DoesNotChangeTheStoredBreakpoints() => RunInSta(() =>
    {
        var editor = new RoslynScriptEditorControl { ScriptText = Source, ScriptId = _id };
        var window = Show(editor);
        editor.ToggleBreakpoint(9);
        editor.ScriptText = "return 1;";
        Assert.Empty(Margin(editor).Current());
        Assert.Equal(new[] { 9 }, Lines());
        editor.ScriptText = Source;
        Assert.Equal(9, Assert.Single(Margin(editor).Current()).Line);

        // 另一个线程改断点时编辑器跟着更新。
        Task.Run(() => RoslynScriptDebugging.SetBreakpoints(_id, new[] { new RoslynScriptBreakpoint("Program.cs", 7, "var value = 1;") })).Wait();
        Pump();
        Assert.Equal(7, Assert.Single(Margin(editor).Current()).Line);
        window.Close();
        editor.Dispose();
    });

    [Fact]
    public void Project_KeepsBreakpointsPerFileAndFollowsRenaming() => RunInSta(() =>
    {
        const string helper = "public static class Helper\n{\n    public static int One()\n    {\n        return 1;\n    }\n}\n";
        var editor = new RoslynScriptProjectEditorControl { ScriptId = _id };
        var window = Show(editor);
        editor.Project = new RoslynScriptProject
        {
            SourceFiles = new[] { new RoslynScriptSourceFile("Program.cs", Source), new RoslynScriptSourceFile("Helper.cs", helper) }
        };
        Pump();
        Assert.True(editor.SelectFile("Program.cs"));
        Assert.True(editor.ActiveEditor.ToggleBreakpoint(9));
        Assert.True(editor.SelectFile("Helper.cs"));
        Pump();
        Assert.True(editor.ActiveEditor.ToggleBreakpoint(5));
        Assert.Equal(new[] { "Helper.cs:5", "Program.cs:9" }, Names());

        Assert.True(editor.RenameFile("Helper.cs", "Tools.cs"));
        Assert.Equal(new[] { "Program.cs:9", "Tools.cs:5" }, Names());
        editor.ActiveEditor.Replace(0, 0, "\n");
        Assert.Equal(new[] { "Program.cs:9", "Tools.cs:6" }, Names());
        window.Close();
        editor.Dispose();

        string[] Names() => RoslynScriptDebugging.GetBreakpoints(_id).Select(item => $"{item.FileName}:{item.Line}").OrderBy(item => item, StringComparer.Ordinal).ToArray();
    });

    [Theory]
    [InlineData("added")]
    [InlineData("renamed")]
    [InlineData("edited")]
    [InlineData(null)]
    public void Project_AsksBeforeClosingAFileWithUnsavedChanges(string? change) => RunInSta(() =>
    {
        var editor = new RoslynScriptProjectEditorControl
        {
            Project = new RoslynScriptProject { SourceFiles = new[] { new RoslynScriptSourceFile("Program.cs", Source), new RoslynScriptSourceFile("Old.cs", "class Old { }") } }
        };
        var window = Show(editor);
        var file = change == "added" ? "New.cs" : change == "renamed" ? "Renamed.cs" : "Old.cs";
        if (change == "added") editor.AddFile("New.cs", "class New { }");
        if (change == "renamed") Assert.True(editor.RenameFile("Old.cs", "Renamed.cs"));
        if (change == "edited")
        {
            editor.SelectFile("Old.cs");
            editor.ActiveEditor.Replace(0, 0, "// ");
        }
        var asked = new List<string>();

        Assert.Equal(change is null, editor.TryCloseFile(file, name => { asked.Add(name); return false; }));
        Assert.Equal(change is null ? Array.Empty<string>() : new[] { file }, asked);
        Assert.Equal(change is not null, editor.FileNames.Contains(file));
        if (change is not null) Assert.True(editor.TryCloseFile(file, _ => true));
        window.Close();
        editor.Dispose();
    });

    [Fact]
    public void ClosedEditor_IsNotKeptAliveByTheStaticEvent() => RunInSta(() =>
    {
        var editors = Enumerable.Range(0, 5).Select(_ => OpenAndClose()).ToArray();
        // 正在进行的后台分析结束后才能回收，按时间等而不是按次数。
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(20) && editors.Count(item => item.IsAlive) > 1)
        {
            Thread.Sleep(20);
            Pump();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.True(editors.Count(item => item.IsAlive) <= 1, "关闭的编辑器仍被引用。");
    });

    [Fact]
    public void HiddenEditor_ResumesTheAnalysisWhenShownAgain() => RunInSta(() =>
    {
        using var editor = new RoslynScriptEditorControl { ScriptText = Source.Replace("var value = 1;", "var value = missing;") };
        var window = Show(editor);
        // 还没分析就切走页签，再切回来。
        window.Content = null;
        Pump();
        window.Content = editor;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(30) && editor.CurrentDiagnostics.Count == 0)
        {
            Thread.Sleep(20);
            Pump();
        }
        Assert.Contains(editor.CurrentDiagnostics, item => item.Id == "CS0103");
        window.Close();
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference OpenAndClose()
    {
        // 宿主可能忘了 Dispose：只关窗口也不能泄漏。
        var editor = new RoslynScriptEditorControl { ScriptId = _id, ScriptText = Source };
        var window = Show(editor);
        window.Close();
        window.Content = null;
        Pump();
        return new WeakReference(editor);
    }

    private int[] Lines() => RoslynScriptDebugging.GetBreakpoints(_id).Select(item => item.Line).OrderBy(line => line).ToArray();

    private static ScriptBreakpointMargin Margin(DependencyObject root) => Descendants(root).OfType<ScriptBreakpointMargin>().Single();

    private static Window Show(UserControl editor)
    {
        var window = new Window { Width = 500, Height = 400, Content = editor, ShowInTaskbar = false };
        window.Show();
        Pump();
        return window;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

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
