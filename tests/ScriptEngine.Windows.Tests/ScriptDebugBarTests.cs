using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ScriptEngine.Wpf;
using Button = System.Windows.Controls.Button;
using UserControl = System.Windows.Controls.UserControl;

namespace ScriptEngine.Windows.Tests;

public sealed class ScriptDebugBarTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ScriptDebugBarTests", Guid.NewGuid().ToString("N"));

    public void Dispose() => RoslynScriptDebugging.Disable();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Buttons_FollowDebugSourceAndTheProcessWideSwitch(bool projectMode) => RunInSta(() =>
    {
        UserControl editor = projectMode ? new RoslynScriptProjectEditorControl() : new RoslynScriptEditorControl();
        var window = Show(editor);
        Assert.Empty(VisibleButtons(editor));

        Func<RoslynScriptDebugSource> source = () => new RoslynScriptDebugSource("bar", "return 1;");
        if (editor is RoslynScriptProjectEditorControl project) project.DebugSource = source;
        else ((RoslynScriptEditorControl)editor).DebugSource = source;
        Pump();
        Assert.Equal(new[] { "调试" }, VisibleButtons(editor));

        // 别处（另一个编辑器、后台线程）打开调试时，本编辑器也要给出“结束调试”。
        Task.Run(() => RoslynScriptDebugging.Enable(_root)).Wait();
        Pump();
        Assert.Equal(new[] { "调试", "结束调试" }, VisibleButtons(editor));

        Find(editor, "结束调试").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        Assert.False(RoslynScriptDebugging.IsEnabled);
        Assert.Equal(new[] { "调试" }, VisibleButtons(editor));
        window.Close();
        ((IDisposable)editor).Dispose();
    });

    [Fact]
    public void ClosedEditor_IsNotKeptAliveByTheStaticSwitchEvent() => RunInSta(() =>
    {
        var editors = Enumerable.Range(0, 5).Select(_ => OpenAndClose()).ToArray();
        for (var attempt = 0; attempt < 10 && editors.Any(item => item.IsAlive); attempt++)
        {
            Pump();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.True(editors.Count(item => item.IsAlive) <= 1, "关闭的编辑器仍被引用。");
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenAndClose()
    {
        var editor = new RoslynScriptEditorControl { DebugSource = () => new RoslynScriptDebugSource("bar", "return 1;") };
        var window = Show(editor);
        window.Close();
        window.Content = null;
        Pump();
        editor.Dispose();
        return new WeakReference(editor);
    }

    private static Window Show(UserControl editor)
    {
        var window = new Window { Width = 500, Height = 300, Content = editor, ShowInTaskbar = false };
        window.Show();
        Pump();
        return window;
    }

    private static string[] VisibleButtons(DependencyObject root) =>
        Buttons(root).Where(button => button.IsVisible).Select(Text).ToArray();

    private static Button Find(DependencyObject root, string text) => Buttons(root).Single(button => button.IsVisible && Text(button) == text);

    private static IEnumerable<Button> Buttons(DependencyObject root) =>
        Descendants(root).OfType<Button>().Where(button => Text(button) is "调试" or "结束调试");

    private static string Text(Button button) =>
        (button.Content as StackPanel)?.Children.OfType<TextBlock>().SingleOrDefault()?.Text ?? string.Empty;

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
