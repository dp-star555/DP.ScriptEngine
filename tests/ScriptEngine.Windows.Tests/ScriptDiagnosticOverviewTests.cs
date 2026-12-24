using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;
using ScriptEngine.Wpf;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace ScriptEngine.Windows.Tests;

/// <summary>右侧的错误标记与代码里的波浪线对应。</summary>
public sealed class ScriptDiagnosticOverviewTests
{
    [Theory]
    [InlineData(12, 0)]
    [InlineData(12, 6)]
    [InlineData(20, -4)]
    public void ShortSource_MarksAlignWithTheirLines(int lineCount, int zoom) => Run(lineCount, editor =>
    {
        editor.Zoom = zoom;
        editor.ShowAnalyzedDiagnostics(new[] { Error(editor, 1), Error(editor, lineCount / 2), Error(editor, lineCount) });
        Pump();

        var (view, overview) = Parts(editor);
        Assert.Equal(Visibility.Collapsed, Owner(view).ComputedVerticalScrollBarVisibility);
        foreach (var diagnostic in editor.CurrentDiagnostics) Assert.Equal(LineCenter(view, overview, diagnostic.Line), overview.GetMarkCenter(diagnostic), 1);
    });

    [Fact]
    public void Marks_FollowEditing() => Run(14, editor =>
    {
        editor.ShowAnalyzedDiagnostics(new[] { Error(editor, 12) });
        Pump();
        var (view, overview) = Parts(editor);
        var before = overview.GetMarkCenter(editor.CurrentDiagnostics[0]);

        editor.Replace(0, 0, "\n\n");
        Pump();
        var error = Assert.Single(editor.CurrentDiagnostics);
        Assert.Equal(14, error.Line);
        Assert.Equal(before + 2 * view.DefaultLineHeight, overview.GetMarkCenter(error), 1);
        Assert.Equal(LineCenter(view, overview, 14), overview.GetMarkCenter(error), 1);

        // 出错的文字删掉后，波浪线和标记一起消失。
        editor.Replace(error.Start, error.Length, string.Empty);
        Assert.Equal(0, overview.Count);
    });

    [Fact]
    public void Marks_FollowFoldingAndClickingOneOpensItsPosition() => Run(1, editor =>
    {
        editor.ScriptText = "class A\n{\n    void B()\n    {\n        b();\n        b();\n    }\n}\nclass Wrong\n{\n}";
        editor.ShowAnalyzedDiagnostics(new[] { Error(editor, 5), Error(editor, 9) });
        Pump();
        var (view, overview) = Parts(editor);
        var before = overview.GetMarkCenter(editor.CurrentDiagnostics[1]);

        var folding = view.GetService(typeof(FoldingManager)) as FoldingManager ?? throw new InvalidOperationException("没有折叠管理器。");
        folding.AllFoldings.OrderBy(section => section.StartOffset).First().IsFolded = true;
        Pump();

        Assert.True(overview.GetMarkCenter(editor.CurrentDiagnostics[1]) < before - 3 * view.DefaultLineHeight);
        Assert.Equal(LineCenter(view, overview, 9), overview.GetMarkCenter(editor.CurrentDiagnostics[1]), 1);

        Assert.Equal(LineCenter(view, overview, 1), overview.GetMarkCenter(editor.CurrentDiagnostics[0]), 1);

        // 点标记附近，跳到最近的一处并展开折叠。
        overview.RequestNearest(overview.GetMarkCenter(editor.CurrentDiagnostics[1]) + 30);
        Assert.Equal(editor.CurrentDiagnostics[1].Start, editor.CaretOffset);
        overview.RequestNearest(0);
        Assert.Equal(editor.CurrentDiagnostics[0].Start, editor.CaretOffset);
        Assert.All(folding.AllFoldings, section => Assert.False(section.IsFolded));
    });

    [Theory]
    [InlineData(200)]
    [InlineData(3000)]
    public void LongSource_MarkIsBesideTheScrollThumbWhenItsLineIsShown(int lineCount) => Run(lineCount, editor =>
    {
        var lines = new[] { 1, lineCount / 3, lineCount / 2, lineCount - 20, lineCount };
        editor.ShowAnalyzedDiagnostics(lines.Select(line => Error(editor, line)).ToArray());
        Pump();

        var (view, overview) = Parts(editor);
        var track = Assert.IsType<ScrollBar>(Owner(view).Template.FindName("PART_VerticalScrollBar", Owner(view))).Track;
        foreach (var diagnostic in editor.CurrentDiagnostics)
        {
            editor.GoToLine(diagnostic.Line);
            Pump();
            var center = overview.GetMarkCenter(diagnostic);
            var shown = LineCenter(view, overview, diagnostic.Line);
            var top = track.TranslatePoint(default, overview).Y;
            // 这一行在画面里的位置按滑块的比例换算后就是标记的位置。
            var expected = top + (view.VerticalOffset + shown - view.TranslatePoint(default, overview).Y) * track.ActualHeight / Owner(view).ExtentHeight;
            Assert.Equal(expected, center, 1);
            var thumbTop = track.Thumb.TranslatePoint(default, overview).Y;
            Assert.InRange(center, thumbTop - 2, thumbTop + track.Thumb.ActualHeight + 2);
        }
    });

    private static RoslynScriptDiagnostic Error(RoslynScriptEditorControl editor, int line)
    {
        var start = editor.ScriptText.Split('\n').Take(line - 1).Sum(text => text.Length + 1);
        return new RoslynScriptDiagnostic("CS0103", DiagnosticSeverity.Error, "错误", start, 5, line, 1, "Program.cs", RoslynScriptDiagnosticOrigin.UserSource);
    }

    private static double LineCenter(TextView view, Visual overview, int line) =>
        view.TranslatePoint(new Point(0, view.GetVisualTopByDocumentLine(line) - view.VerticalOffset + view.DefaultLineHeight / 2), (UIElement)overview).Y;

    private static ScrollViewer Owner(TextView view) => ((IScrollInfo)view).ScrollOwner;

    private static (TextView View, ScriptDiagnosticOverviewBar Overview) Parts(DependencyObject editor) =>
        (Descendants(editor).OfType<TextEditor>().Single().TextArea.TextView, Descendants(editor).OfType<ScriptDiagnosticOverviewBar>().Single());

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

    private static void Run(int lineCount, Action<RoslynScriptEditorControl> test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var source = string.Join("\n", Enumerable.Range(1, lineCount).Select(line => $"value{line};"));
                using var editor = new RoslynScriptEditorControl { LiveDiagnosticsEnabled = false, ScriptText = source };
                var window = new Window { Width = 600, Height = 640, Content = editor, ShowInTaskbar = false };
                window.Show();
                Pump();
                test(editor);
                window.Close();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
