using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ScriptEngine.Tests;

/// <summary>宿主读取的运行数据必须和实际执行情况一致。</summary>
public sealed class ScriptStatisticsTests : IDisposable
{
    // 执行中的脚本请求停止自己，不依赖时间。
    private const string StopItself = "((CancellationTokenSource)context.HostContext!).Cancel(); ";
    private readonly RoslynScriptService _service = new(new RoslynScriptServiceOptions { LoopStopDelay = TimeSpan.Zero });

    public void Dispose() => _service.Dispose();

    [Fact]
    public async Task EveryOutcome_IsCountedOnce()
    {
        await RunAsync("a", "return 1;");
        await RunAsync("a", "return 1;");
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("a", "throw new System.InvalidOperationException(\"轴 3 超限\");"));
        await RunAsync("a", "return missing;");
        using (var canceled = new CancellationTokenSource())
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync("a", StopItself + "await Task.Delay(-1, cancellationToken); return 1;", canceled.Token, canceled));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync("a", "return 1;", canceled.Token));
        }

        var script = Assert.Single(_service.GetStatistics().Scripts);
        Assert.Equal("a", script.ScriptId);
        Assert.Equal((2, 2, 2, 0), (script.SucceededRuns, script.FailedRuns, script.CanceledRuns, script.ActiveRuns));
    }

    [Fact]
    public async Task LastError_SaysWhatFailedAndWhere_AndStaysAfterSuccess()
    {
        var before = DateTimeOffset.Now;
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("a", "throw new System.InvalidOperationException(\"轴 3 超限\");"));
        await RunAsync("a", "return 1;");

        var script = Get("a");
        Assert.Equal("InvalidOperationException", script.LastError!.Id);
        Assert.Equal("轴 3 超限", script.LastError.Message);
        Assert.Equal(("Program.cs", 5), (script.LastError.SourceName, script.LastError.Line));
        Assert.Equal(RoslynScriptDiagnosticOrigin.Runtime, script.LastError.Origin);
        Assert.InRange(script.LastErrorAt!.Value, before, DateTimeOffset.Now);

        await RunAsync("a", "return missing;");
        Assert.Equal("CS0103", Get("a").LastError!.Id);
    }

    [Fact]
    public async Task EndlessLoop_StoppedByTheEngine_IsAFailure()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAsync<ScriptLoopStoppedException>(() => RunAsync("a", StopItself + "while (true) { }", stop.Token, stop));

        var script = Get("a");
        Assert.Equal((1, 0), (script.FailedRuns, script.CanceledRuns));
        Assert.Equal(5, script.LastError!.Line);
    }

    [Fact]
    public async Task ErrorFromANestedScript_KeepsTheOuterScriptsCountsRight()
    {
        // 内层脚本出错的行号比外层脚本的总行数还大，不能拿它去外层源码里取那一行。
        var inner = Program(new string('\n', 60) + "throw new System.InvalidOperationException(\"内层\");");
        Func<Task> runInner = () => _service.ExecuteAsync("inner", inner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("outer", "await ((Func<Task>)context.HostContext!)(); return 1;", host: runInner));

        Assert.Equal((1, 0), (Get("outer").FailedRuns, Get("outer").ActiveRuns));
        Assert.Equal((5, 65), (Get("outer").LastError!.Line, Get("inner").LastError!.Line));
    }

    [Fact]
    public async Task Duration_CoversOnlyTheScriptCode()
    {
        await RunAsync("a", "await Task.Delay((int)context.HostContext!); return 1;", host: 200);
        await RunAsync("a", "await Task.Delay((int)context.HostContext!); return 1;", host: 0);
        await RunAsync("a", "return missing;");

        var script = Get("a");
        Assert.InRange(script.MaxDuration.TotalMilliseconds, 190, 2000);
        Assert.True(script.LastDuration < script.AverageDuration && script.AverageDuration < script.MaxDuration, script.ToString());
        Assert.True(_service.GetStatistics().Compilation.TotalDuration > TimeSpan.Zero);
    }

    [Fact]
    public async Task ReplacedScript_ShowsTheOldRevisionUntilItsRunEnds()
    {
        var entered = new TaskCompletionSource<bool>();
        var release = new TaskCompletionSource<bool>();
        var old = RunAsync("a", "var gates = (TaskCompletionSource<bool>[])context.HostContext!; gates[0].SetResult(true); await gates[1].Task; return 1;",
            host: new[] { entered, release });
        await entered.Task;
        var updated = await RunAsync("a", "return 2;");

        var running = _service.GetStatistics();
        Assert.Equal(1, running.Scripts[0].ActiveRuns);
        Assert.Equal(2, running.Scripts[0].Revisions.Count);
        Assert.Equal(updated.Revision, running.Scripts[0].Revisions[0]);
        Assert.Equal(2, running.LoadedRevisions);
        Assert.True(running.ScriptAssembliesInMemory >= 2);

        release.SetResult(true);
        await old;
        var finished = _service.GetStatistics();
        Assert.Equal((0, 1), (finished.Scripts[0].ActiveRuns, finished.LoadedRevisions));
    }

    [Fact]
    public async Task Compilation_CountsWorkAndCacheHits()
    {
        for (var i = 0; i < 5; i++) await RunAsync("a", "return 1;");
        await RunAsync("b", "return missing;");

        var compilation = _service.GetStatistics().Compilation;
        Assert.Equal((2, 1, 4), (compilation.Count, compilation.FailedCount, compilation.CacheHits));
        Assert.Equal((2, 512), (compilation.CachedCount, compilation.CacheCapacity));
    }

    [Fact]
    public async Task References_ListTheDllsLoadedForScripts_WithoutTheHostsOwn()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ScriptStatisticsTests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var name = "Vendor" + Guid.NewGuid().ToString("N");
            var path = Path.Combine(root, name + ".dll");
            var emit = CSharpCompilation.Create(name,
                new[] { CSharpSyntaxTree.ParseText("public static class Axis { public static int Read() => 3; }") },
                new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
            Assert.True(emit.Success);
            var environment = new RoslynScriptEnvironment { ReferencePaths = new[] { path, typeof(FactAttribute).Assembly.Location } };
            foreach (var id in new[] { "b", "a" }) await RunAsync(id, "return Axis.Read();", environment: environment);

            var reference = Assert.Single(_service.GetStatistics().References);
            Assert.Equal((name, path), (reference.Name, reference.Path));
            Assert.Equal(new[] { "a", "b" }, reference.ScriptIds);

            _service.RemoveProgram("a");
            Assert.Equal(new[] { "b" }, Assert.Single(_service.GetStatistics().References).ScriptIds);
            _service.RemoveProgram("b");
            Assert.Empty(_service.GetStatistics().References);
            Assert.Empty(_service.GetStatistics().Scripts);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task ScriptsBeyondCapacity_DropTheLeastRecentlyRun_AndReadingDoesNotChangeTheOrder()
    {
        using var service = new RoslynScriptService(new RoslynScriptServiceOptions { RuntimeSlotCapacity = 2 });
        await service.ExecuteAsync("first", Program("return 1;"));
        await service.ExecuteAsync("second", Program("return 1;"));
        service.GetStatistics();
        await service.ExecuteAsync("third", Program("return 1;"));

        var statistics = service.GetStatistics();
        Assert.Equal(new[] { "second", "third" }, statistics.Scripts.Select(item => item.ScriptId));
        Assert.Equal(2, statistics.ScriptCapacity);
    }

    [Fact]
    public async Task ReadingWhileManyThreadsRun_LosesNoCounts()
    {
        const int threads = 8, runs = 200;
        await RunAsync("s0", "if ((int)context.HostContext! % 4 == 0) throw new System.Exception(\"x\"); await Task.Yield(); return 1;", host: 1);
        using var done = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
                Assert.All(_service.GetStatistics().Scripts, item => Assert.InRange(item.ActiveRuns, 0, threads));
        });
        await Task.WhenAll(Enumerable.Range(0, threads).Select(thread => Task.Run(async () =>
        {
            for (var i = 0; i < runs; i++)
            {
                try { await RunAsync("s" + i % 3, "if ((int)context.HostContext! % 4 == 0) throw new System.Exception(\"x\"); await Task.Yield(); return 1;", host: i); }
                catch (Exception exception) when (exception.Message == "x") { }
            }
        })));
        done.Cancel();
        await reader;

        var scripts = _service.GetStatistics().Scripts;
        Assert.Equal(threads * runs * 3 / 4 + 1, scripts.Sum(item => item.SucceededRuns));
        Assert.Equal(threads * runs / 4, scripts.Sum(item => item.FailedRuns));
        Assert.All(scripts, item => Assert.Equal(0, item.ActiveRuns));
    }

    private RoslynScriptRunStatistics Get(string scriptId) => _service.GetStatistics().Scripts.Single(item => item.ScriptId == scriptId);

    private Task<RoslynScriptExecutionResult> RunAsync(
        string scriptId, string body, CancellationToken cancellationToken = default, object? host = null, RoslynScriptEnvironment? environment = null) =>
        _service.ExecuteAsync(scriptId, Program(body), host, environment, cancellationToken);

    private static string Program(string body) => $$"""
        public sealed class Sample : ScriptEngine.ICSharpProgram
        {
            public async ValueTask<object?> ExecuteAsync(ScriptEngine.CSharpProgramContext context, CancellationToken cancellationToken)
            {
        {{body}}
            }
        }
        """;
}
