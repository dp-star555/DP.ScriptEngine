using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ScriptEngine.Wpf.Demo;

/// <summary>脚本编辑器控件的最小宿主：写脚本、点“调试”下断点、点“运行”命中断点。</summary>
internal sealed class DemoWindow : Window
{
    private const string ScriptId = "demo";

    private const string Sample = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ScriptEngine;

public sealed class DemoScript : ICSharpProgram
{
    public async ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)
    {
        var values = new List<int>();
        for (var index = 1; index <= 5; index++)
        {
            values.Add(index * index);
            await Task.Delay(10, cancellationToken);
        }
        return "合计 " + values.Sum();
    }
}
""";

    private readonly RoslynScriptService _service = new();
    private readonly RoslynScriptEditorControl _editor = new() { Background = Brushes.White, Foreground = Brushes.Black };
    private readonly Button _run = new() { Content = "运行 (F5)", Padding = new Thickness(16, 4, 16, 4), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox _output = new() { IsReadOnly = true, Height = 140, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    public DemoWindow()
    {
        Title = "ScriptEngine WPF 示例";
        Width = 1000;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _editor.ScriptService = _service;
        _editor.ScriptText = Sample;
        _editor.DebugSource = () => new RoslynScriptDebugSource(ScriptId, _editor.ScriptText);
        _run.Click += async (_, _) => await RunAsync();
        PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.F5) return;
            e.Handled = true;
            await RunAsync();
        };
        var layout = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(_run, Dock.Top);
        DockPanel.SetDock(_output, Dock.Bottom);
        _run.Margin = new Thickness(0, 0, 0, 8);
        _output.Margin = new Thickness(0, 8, 0, 0);
        layout.Children.Add(_run);
        layout.Children.Add(_output);
        layout.Children.Add(_editor);
        Content = layout;
        Closed += (_, _) =>
        {
            _editor.Dispose();
            _service.Dispose();
        };
    }

    private async Task RunAsync()
    {
        if (!_run.IsEnabled) return;
        _run.IsEnabled = false;
        var source = _editor.ScriptText;
        var watch = Stopwatch.StartNew();
        try
        {
            // 放到后台线程执行：停在断点上时界面线程不参与脚本执行。
            var result = await Task.Run(async () => await _service.ExecuteAsync(ScriptId, source));
            _editor.ShowDiagnostics(result.Diagnostics);
            _output.Text = result.Diagnostics.Any(item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                ? string.Join(Environment.NewLine, result.Diagnostics.Select(item => $"第 {item.Line} 行 {item.Id}: {item.Message}"))
                : $"返回值：{result.ReturnValue}，用时 {watch.ElapsedMilliseconds} ms";
        }
        catch (Exception exception)
        {
            if (_service.GetLastRuntimeError(ScriptId, _editor.ScriptText) is { } error)
            {
                _editor.ShowDiagnostics(new[] { error });
                _editor.GoToLine(error.Line);
                _output.Text = $"第 {error.Line} 行 {error.Id}: {error.Message}";
            }
            else
            {
                _output.Text = exception.ToString();
            }
        }
        finally
        {
            _run.IsEnabled = true;
        }
    }
}
