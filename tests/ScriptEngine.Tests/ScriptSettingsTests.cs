using System.Diagnostics;
using System.Reflection;

namespace ScriptEngine.Tests;

/// <summary>两个全局设置：编译优化和启用断点；设置是进程级的，不与其他用例并行。</summary>
[Collection(nameof(DebuggingCollection))]
public sealed class ScriptSettingsTests : IDisposable
{
    private readonly string _id = Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        RoslynScriptSettings.OptimizeCode = false;
        RoslynScriptSettings.BreakpointsEnabled = true;
        RoslynScriptDebugging.SetBreakpoints(_id, Array.Empty<RoslynScriptBreakpoint>());
    }

    [Fact]
    public async Task OptimizeCode_AppliesToTheNextRunAndDropsTheErrorLine()
    {
        using var service = new RoslynScriptService();
        var source = Program("return GetType().Assembly;");
        var failing = Program("return int.Parse(\"x\");");
        Assert.False(IsOptimized(await service.ExecuteAsync(_id, source)));

        RoslynScriptSettings.OptimizeCode = true;
        Assert.True(IsOptimized(await service.ExecuteAsync(_id, source)));
        var error = await Assert.ThrowsAsync<FormatException>(() => service.ExecuteAsync("failing", failing));
        Assert.Null(RoslynScriptErrorLocation.Find(error));

        RoslynScriptSettings.OptimizeCode = false;
        Assert.False(IsOptimized(await service.ExecuteAsync(_id, source)));
        error = await Assert.ThrowsAsync<FormatException>(() => service.ExecuteAsync("failing", failing));
        Assert.NotNull(RoslynScriptErrorLocation.Find(error));
    }

    [Fact]
    public async Task OptimizeCode_ReusesTheProgramCompiledInAdvance()
    {
        RoslynScriptSettings.OptimizeCode = true;
        using var service = new RoslynScriptService();
        var source = Program("return 1;");

        await service.CompileProgramAsync(source);
        await service.ExecuteAsync(_id, source);

        Assert.Equal(1, service.GetStatistics().Compilation.Count);
    }

    [Fact]
    public async Task OptimizeCode_StillStopsEndlessLoops()
    {
        RoslynScriptSettings.OptimizeCode = true;
        using var service = new RoslynScriptService(new RoslynScriptServiceOptions { LoopStopDelay = TimeSpan.FromMilliseconds(50) });
        using var cancellation = new CancellationTokenSource();

        var run = Task.Run(() => service.ExecuteAsync(
            _id,
            Program("((CancellationTokenSource)context.HostContext!).CancelAfter(50); var n = 0; while (true) n++;"),
            cancellation,
            null,
            cancellation.Token));

        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))));
        await Assert.ThrowsAsync<ScriptLoopStoppedException>(() => run);
    }

    [Fact]
    public async Task OptimizeCode_AlsoAppliesInTheWorkerProcess()
    {
        var options = new RoslynScriptWorkerOptions { WorkerPath = RoslynScriptServiceTests.FindWorkerPath(), Timeout = TimeSpan.FromSeconds(15) };
        var source = Program("return System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Diagnostics.DebuggableAttribute>(GetType().Assembly)!.IsJITOptimizerDisabled;");
        Assert.Equal("True", (await RoslynScriptWorkerClient.ExecuteAsync(source, options)).ReturnValueText);

        RoslynScriptSettings.OptimizeCode = true;
        Assert.Equal("False", (await RoslynScriptWorkerClient.ExecuteAsync(source, options)).ReturnValueText);
    }

    [Fact]
    public async Task ScriptWithBreakpoints_IsNotOptimized()
    {
        RoslynScriptSettings.OptimizeCode = true;
        using var service = new RoslynScriptService();
        var source = Program("return GetType().Assembly;");
        SetBreakpoint(source);

        Assert.False(IsOptimized(await service.ExecuteAsync(_id, source)));
        // 关掉断点后按正常运行处理。
        RoslynScriptSettings.BreakpointsEnabled = false;
        Assert.True(IsOptimized(await service.ExecuteAsync(_id, source)));
    }

    [Fact]
    public async Task BreakpointsDisabled_RunsThroughAndKeepsThemForLater()
    {
        using var service = new RoslynScriptService();
        var source = Program("return 3;");
        SetBreakpoint(source);
        Assert.True(RoslynScriptDebugging.HasBreakpoints(_id));

        RoslynScriptSettings.BreakpointsEnabled = false;
        Assert.False(RoslynScriptDebugging.HasBreakpoints(_id));
        var result = await service.ExecuteAsync(_id, source);
        Assert.Equal(3, result.ReturnValue);
        Assert.Empty(result.Diagnostics);
        // 没有碰到断点，断点也就没有因为缺少调试器而停用。
        Assert.False(RoslynScriptDebugging.IsSuspended(Assert.Single(RoslynScriptDebugging.GetBreakpoints(_id))));

        RoslynScriptSettings.BreakpointsEnabled = true;
        Assert.True(RoslynScriptDebugging.HasBreakpoints(_id));
        Assert.Contains((await service.ExecuteAsync(_id, source)).Diagnostics, item => item.Id == "SE1003");
    }

    [Fact]
    public async Task DisablingWhileRunning_TakesEffectAtTheNextBreakpoint()
    {
        using var service = new RoslynScriptService();
        var source = Program("((Action)context.HostContext!)();\n        return 4;");
        SetBreakpoint(source, "return 4;");

        var result = await service.ExecuteAsync(_id, source, new Action(() => RoslynScriptSettings.BreakpointsEnabled = false));

        Assert.Equal(4, result.ReturnValue);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task ChangingSettingsWhileRunning_KeepsEveryResultCorrect()
    {
        using var service = new RoslynScriptService();
        using var stop = new CancellationTokenSource();
        var switching = Task.Run(async () =>
        {
            for (var round = 0; !stop.IsCancellationRequested; round++)
            {
                RoslynScriptSettings.OptimizeCode = round % 2 == 0;
                RoslynScriptSettings.BreakpointsEnabled = round % 3 == 0;
                await Task.Delay(2);
            }
        });

        await Task.WhenAll(Enumerable.Range(0, 400).Select(index => Task.Run(async () =>
        {
            var result = await service.ExecuteAsync(_id + index % 4, Program($"return {index % 5};"));
            Assert.Equal(index % 5, result.ReturnValue);
        })));
        stop.Cancel();
        await switching;
    }

    [Fact]
    public void Changed_FiresOnlyWhenAValueChanges()
    {
        var count = 0;
        EventHandler handler = (_, _) => count++;
        RoslynScriptSettings.Changed += handler;
        try
        {
            RoslynScriptSettings.OptimizeCode = false;
            RoslynScriptSettings.BreakpointsEnabled = true;
            Assert.Equal(0, count);
            RoslynScriptSettings.OptimizeCode = true;
            RoslynScriptSettings.BreakpointsEnabled = false;
            Assert.Equal(2, count);
        }
        finally
        {
            RoslynScriptSettings.Changed -= handler;
        }
    }

    private void SetBreakpoint(string source, string text = "return")
    {
        var lines = source.Split('\n');
        var line = Array.FindIndex(lines, item => item.Contains(text));
        RoslynScriptDebugging.SetBreakpoints(_id, new[] { new RoslynScriptBreakpoint(RoslynScriptBreakpoint.DefaultFileName, line + 1, lines[line]) });
    }

    private static bool IsOptimized(RoslynScriptExecutionResult result) =>
        Assert.IsAssignableFrom<Assembly>(result.ReturnValue).GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled != true;

    private static string Program(string body) =>
        "using ScriptEngine;\npublic sealed class Script : ICSharpProgram\n{\n    public async ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)\n    {\n        "
        + body + "\n    }\n}\n";
}
