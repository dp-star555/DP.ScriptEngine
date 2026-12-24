using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace ScriptEngine.Wpf.Demo;

/// <summary>脚本编辑器控件的示例宿主：左边选案例，点行号左侧下断点，点“运行”后在断点处打开调试器。</summary>
internal sealed class DemoWindow : Window
{
    private readonly RoslynScriptService _service = new(new RoslynScriptServiceOptions { LoopStopDelay = TimeSpan.FromSeconds(2) });
    private readonly DemoMachine _machine = new();
    private readonly RoslynScriptEditorControl _editor = new() { Background = Brushes.White, Foreground = Brushes.Black };
    private readonly ListBox _cases = new() { Width = 150, ItemsSource = DemoCase.All, DisplayMemberPath = nameof(DemoCase.Title), Margin = new Thickness(0, 0, 8, 0) };
    private readonly ScriptToolbarButton _run = new("运行", Geometry.Parse("M4.5,2.5 L13,8 L4.5,13.5 Z"), "运行（F5）") { IconBrush = Brushes.SeaGreen };
    private readonly ScriptToolbarButton _stop = new("停止", Geometry.Parse("M3.5,3.5 H12.5 V12.5 H3.5 Z")) { IsEnabled = false };
    private readonly TextBox _output = new() { IsReadOnly = true, Height = 110, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private CancellationTokenSource? _cancellation;
    private DemoCase _case = DemoCase.All[0];
    private RoslynScriptEnvironment _environment = new();

    public DemoWindow()
    {
        Title = "ScriptEngine WPF 示例";
        Width = 1080;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _editor.ScriptService = _service;
        _run.Click += async (_, _) => await RunAsync();
        _stop.Click += (_, _) =>
        {
            _cancellation?.Cancel();
            _stop.IsEnabled = false;
            Report("正在停止…\n");
        };
        _cases.SelectionChanged += (_, _) => Open((DemoCase)_cases.SelectedItem);
        PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.F5) return;
            e.Handled = true;
            await RunAsync();
        };

        // 编辑命令由编辑器自带，宿主只加运行和停止。
        var commands = new StackPanel { Orientation = Orientation.Horizontal };
        commands.Children.Add(_run);
        commands.Children.Add(_stop);
        _editor.ToolbarStart = commands;
        _editor.ToolbarEnd = CreateSettings();
        _editor.CanEditReferences = true;
        _editor.ReferencePathsChanged += (_, _) =>
        {
            _environment = _editor.ScriptEnvironment;
            _case.ReferencePaths = _environment.ReferencePaths;
        };
        var layout = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(_cases, Dock.Left);
        DockPanel.SetDock(_output, Dock.Bottom);
        _output.Margin = new Thickness(0, 8, 0, 0);
        layout.Children.Add(_cases);
        layout.Children.Add(_output);
        layout.Children.Add(_editor);
        Content = layout;
        _cases.SelectedIndex = 0;
        Closed += (_, _) =>
        {
            _cancellation?.Cancel();
            _editor.Dispose();
            _service.Dispose();
        };
    }

    /// <summary>两个全局设置；正式宿主放在自己的设置页里并负责保存。</summary>
    private static StackPanel CreateSettings()
    {
        var breakpoints = new CheckBox { Content = "启用断点", IsChecked = RoslynScriptSettings.BreakpointsEnabled };
        breakpoints.Click += (_, _) => RoslynScriptSettings.BreakpointsEnabled = breakpoints.IsChecked == true;
        var optimize = new CheckBox { Content = "编译优化", IsChecked = RoslynScriptSettings.OptimizeCode, ToolTip = "计算更快，但出错时没有行号" };
        optimize.Click += (_, _) => RoslynScriptSettings.OptimizeCode = optimize.IsChecked == true;
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var item in new[] { breakpoints, optimize })
        {
            item.VerticalAlignment = VerticalAlignment.Center;
            item.Margin = new Thickness(0, 0, 12, 0);
            item.Focusable = false;
            panel.Children.Add(item);
        }
        return panel;
    }

    private void Open(DemoCase next)
    {
        if (_editor.ScriptText.Length > 0) _case.Source = _editor.ScriptText;
        _case = next;
        _editor.ScriptEnvironment = _environment = new RoslynScriptEnvironment
        {
            // 宿主类型要让脚本看得见，把它所在的程序集加进引用。
            References = new[] { typeof(DemoMachine).Assembly },
            ReferencePaths = next.ReferencePaths,
            Output = new OutputWriter(_output)
        };
        _editor.ScriptText = next.Source;
        _editor.ScriptId = next.Title;
        _editor.ResetHistory();
        _output.Clear();
    }

    private async Task RunAsync()
    {
        if (_cancellation is not null) return;
        var (scriptId, source, environment) = (_case.Title, _editor.ScriptText, _environment);
        using var cancellation = _cancellation = new CancellationTokenSource();
        SetRunning(true);
        _output.Clear();
        var watch = Stopwatch.StartNew();
        try
        {
            // 放到后台线程执行：停在断点上或死循环时界面不受影响。
            var result = await Task.Run(async () => await _service.ExecuteAsync(scriptId, source, _machine, environment, cancellation.Token));
            _editor.ShowDiagnostics(result.Diagnostics);
            Report(result.Diagnostics.Any(item => item.Severity == DiagnosticSeverity.Error)
                ? "编译没有通过，错误见编辑器下方的列表。"
                : $"返回值：{result.ReturnValue}，用时 {watch.ElapsedMilliseconds} ms");
        }
        catch (Exception exception)
        {
            var error = _service.GetLastRuntimeError(scriptId, source);
            Report(exception is OperationCanceledException && error is null ? $"已停止，用时 {watch.ElapsedMilliseconds} ms" : exception.Message);
            if (error is not null)
            {
                _editor.ShowDiagnostics(new[] { error });
                _editor.GoToLine(error.Line);
            }
        }
        finally
        {
            _cancellation = null;
            SetRunning(false);
        }
    }

    private void Report(string text)
    {
        _output.AppendText(text);
        _output.ScrollToEnd();
    }

    private void SetRunning(bool running)
    {
        _run.IsEnabled = _cases.IsEnabled = !running;
        _stop.IsEnabled = running;
    }

    /// <summary>把脚本写到 <c>context.Output</c> 的文字实时显示出来。</summary>
    private sealed class OutputWriter : TextWriter
    {
        private readonly TextBox _target;

        public OutputWriter(TextBox target) => _target = target;

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => Write(value.ToString());

        public override void Write(string? value) => _target.Dispatcher.BeginInvoke(new Action(() =>
        {
            _target.AppendText(value ?? string.Empty);
            _target.ScrollToEnd();
        }));

        public override void WriteLine(string? value) => Write(value + NewLine);
    }
}
