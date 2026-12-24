namespace ScriptEngine.Wpf.Demo;

/// <summary>一个示例：标题、脚本和它需要的引用。</summary>
internal sealed class DemoCase
{
    private DemoCase(string title, string body, string? referencePath = null, string usings = "")
    {
        Title = title;
        Source = $$"""
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ScriptEngine;
{{usings}}
public sealed class DemoScript : ICSharpProgram
{
    public async ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)
    {
{{string.Join("\n", body.Split('\n').Select(line => line.Length == 0 ? line : "        " + line))}}
    }
}
""";
        ReferencePaths = referencePath is null ? Array.Empty<string>() : new[] { referencePath };
    }

    public string Title { get; }

    /// <summary>脚本源码；切换示例时保留用户的修改。</summary>
    public string Source { get; set; }

    /// <summary>脚本用到的 DLL；相对路径以程序目录为准。</summary>
    public IReadOnlyList<string> ReferencePaths { get; set; }

    public static IReadOnlyList<DemoCase> All { get; } = new[]
    {
        new DemoCase("传入上下文", """
// 宿主执行时传入的对象，脚本和程序用的是同一个实例。
var machine = context.GetHostContext<DemoMachine>();
context.Output.WriteLine($"产品 {machine.ProductId}，当前位置 {machine.PositionX:F1}");

await machine.MoveXAsync(machine.PositionX > 50 ? 0 : 100, cancellationToken);
return $"到位 {machine.PositionX:F1}";
""", usings: "using ScriptEngine.Wpf.Demo;\n"),

        new DemoCase("引用自己的 DLL", """
// DLL 路径写在 RoslynScriptEnvironment.ReferencePaths 里，相对路径以程序目录为准。
var meter = new LaserHeightMeter { Nominal = 12.5 };
var heights = new List<double>();
for (var x = 0; x < 10; x++)
{
    heights.Add(meter.Measure(x * 5, 20));
    await Task.Delay(20, cancellationToken);
}
context.Output.WriteLine($"最高 {heights.Max():F3}，最低 {heights.Min():F3}");
return $"平面度 {heights.Max() - heights.Min():F3} mm";
""", "ScriptEngine.Samples.Laser.dll", "using Samples.Laser;\n"),

        new DemoCase("异常处理", """
var codes = new[] { "12.5", "12.7", "NG" };
var sum = 0.0;
foreach (var code in codes)
{
    // 能预料的错误在脚本里处理，流程继续。
    if (!double.TryParse(code, out var value))
    {
        context.Output.WriteLine($"跳过无效数据 {code}");
        continue;
    }
    sum += value;
}
await Task.Delay(50, cancellationToken);

// 没有处理的错误会让脚本失败：编辑器标出这一行，流程按异常处理。
return codes[(int)sum];
"""),

        new DemoCase("超时和取消", """
// 自己的超时和外面的取消合在一起，哪个先到都会结束等待。
using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
timeout.CancelAfter(TimeSpan.FromSeconds(3));
try
{
    context.Output.WriteLine("等待到位信号，3 秒超时，也可以点“停止”");
    await Task.Delay(Timeout.Infinite, timeout.Token);
    return "到位";
}
catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
{
    throw new TimeoutException("等待到位信号超时");
}
finally
{
    // 超时、取消、出错都会执行，在这里停轴、关输出。
    context.Output.WriteLine("收尾完成");
}
"""),

        new DemoCase("停止死循环", """
await Task.Yield();
var count = 0L;

// 循环里没有检查 cancellationToken。点“停止”后引擎再等 2 秒（宿主设置的 LoopStopDelay），然后强制停下并标出这个循环。
while (true)
{
    count++;
}
"""),

        new DemoCase("大循环提速", """
// 文件开头的 Debuggable 特性让编译器优化代码，纯计算循环快几倍；代价是出错时不能标出行号。
// 删掉那一行再运行，对比用时。
await Task.Yield();
var values = new double[4096];
var sum = 0.0;
for (var round = 0; round < 50_000; round++)
    for (var i = 0; i < values.Length; i++)
    {
        values[i] = values[i] * 0.5 + i;
        sum += values[i];
    }
return sum;
""", usings: "\n[assembly: System.Diagnostics.Debuggable(false, false)]\n")
    };
}
