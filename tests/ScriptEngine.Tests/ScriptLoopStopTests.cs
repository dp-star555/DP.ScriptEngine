using System.Diagnostics;

namespace ScriptEngine.Tests;

/// <summary>不检查取消令牌的循环在取消后也要停下来，正常脚本不受影响。</summary>
public sealed class ScriptLoopStopTests
{
    [Theory]
    [InlineData("var n = 0;\nwhile (true) n++; // 死循环\n")]
    [InlineData("while (true) { } // 死循环\n")]
    [InlineData("while (true); // 死循环\n")]
    [InlineData("for (;;); // 死循环\n")]
    [InlineData("var n = 0;\ndo { n++; } while (n >= 0 || n < 0); // 死循环\n")]
    [InlineData("var n = 0;\nforeach (var item in Enumerable.Repeat(1, int.MaxValue)) n += item; // 死循环\n")]
    [InlineData("await Task.Factory.StartNew(() =>\n{\n    while (true) { } // 死循环\n});\n")]
    [InlineData("Local();\nvoid Local()\n{\n    while (true) Thread.SpinWait(1); // 死循环\n}\n")]
    [InlineData("while (true)\n    try { Thread.Sleep(1); } // 死循环\n    catch (Exception) { }\n")]
    public async Task EndlessLoop_StopsAfterCancellationAndReportsLine(string body)
    {
        using var service = CreateService(TimeSpan.FromMilliseconds(100));
        var source = Program(body + "return 0;");
        await service.CompileProgramAsync(source);
        using var cancellation = new CancellationTokenSource();

        var run = service.ExecuteAsync("loop", source, cancellation, null, cancellation.Token);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))));
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => run);

        Assert.Contains(Flatten(exception), item => item is ScriptLoopStoppedException);
        var error = service.GetLastRuntimeError("loop", source);
        var loop = Array.FindIndex(source.Split('\n'), line => line.Contains("// 死循环")) + 1;
        Assert.NotNull(error);
        Assert.InRange(error!.Line, loop - 1, loop);
        AssertNothingPending();
    }

    [Fact]
    public async Task LoopThatWatchesTheToken_EndsByItself()
    {
        using var service = CreateService(TimeSpan.FromSeconds(30));
        var source = Program("while (!cancellationToken.IsCancellationRequested) Thread.Sleep(1);\nreturn 7;");
        await service.CompileProgramAsync(source);
        using var cancellation = new CancellationTokenSource();

        var result = await service.ExecuteAsync("polite", source, cancellation, null, cancellation.Token);

        Assert.Equal(7, result.ReturnValue);
        AssertNothingPending();
    }

    [Fact]
    public async Task CleanupLoopInFinally_AlwaysCompletes()
    {
        using var service = CreateService(TimeSpan.Zero);
        var done = new int[1];
        const string body = "var host = (object[])context.HostContext!; var done = (int[])host[0]; ((CancellationTokenSource)host[1]).CancelAfter(50);\ntry { while (true) { } }\nfinally { for (var i = 0; i < 1000; i++) done[0]++; }";
        await service.CompileProgramAsync(Program(body));
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAsync<ScriptLoopStoppedException>(() => service.ExecuteAsync("cleanup", Program(body), new object[] { done, cancellation }, null, cancellation.Token));

        Assert.Equal(1000, done[0]);
    }

    [Fact]
    public async Task OnlyTheCanceledScript_IsStopped()
    {
        using var service = CreateService(TimeSpan.FromMilliseconds(20));
        await service.CompileProgramAsync(Program("while (true) { }"));
        using var canceled = new CancellationTokenSource();
        using var running = new CancellationTokenSource();
        var flag = new bool[1];
        var other = Task.Run(() => service.ExecuteAsync("other", Program("var flag = (bool[])context.HostContext!;\nwhile (!Volatile.Read(ref flag[0])) { }\nreturn 1;"), flag, null, running.Token));

        await Assert.ThrowsAsync<ScriptLoopStoppedException>(() =>
            Task.Run(() => service.ExecuteAsync("stuck", Program("while (true) { }"), canceled, null, canceled.Token)));
        Assert.False(other.IsCompleted);
        Volatile.Write(ref flag[0], true);

        Assert.Equal(1, (await other).ReturnValue);
    }

    [Fact]
    public async Task ConcurrentCancellations_LeaveNothingPending()
    {
        using var service = CreateService(TimeSpan.FromMilliseconds(5));
        var source = Program("var n = 0;\nwhile (true) n++;");
        await service.CompileProgramAsync(source);

        // 每个循环占满一个线程，用独立线程避免线程池被占满后连定时取消都排不上。
        var cancellations = Enumerable.Range(0, 40).Select(_ => new CancellationTokenSource()).ToArray();
        var runs = cancellations.Select(cancellation => Task.Factory.StartNew(
            () => service.ExecuteAsync("loop", source, null, null, cancellation.Token).GetAwaiter().GetResult(), TaskCreationOptions.LongRunning)).ToArray();
        await Task.Delay(200);
        foreach (var cancellation in cancellations) cancellation.Cancel();
        foreach (var run in runs) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        AssertNothingPending();
    }

    [Fact]
    public async Task InfiniteDelay_DisablesTheStop()
    {
        using var service = CreateService(Timeout.InfiniteTimeSpan);
        const string body = "var watch = System.Diagnostics.Stopwatch.StartNew();\nwhile (watch.ElapsedMilliseconds < 300) { }\nreturn 3;";
        await service.CompileProgramAsync(Program(body));
        using var cancellation = new CancellationTokenSource();

        Assert.Equal(3, (await service.ExecuteAsync("off", Program(body), cancellation, null, cancellation.Token)).ReturnValue);
    }

    [Theory]
    [InlineData("for (var i = 0; i < 3; i++) sum += i + missing;", "missing")]
    [InlineData("foreach (var i in new[] { 1 }) sum += Missing(i); sum += other;", "Missing", "other")]
    [InlineData("while (sum < 3) { sum++; } sum += tail;", "tail")]
    public async Task Diagnostics_PointAtUserColumns(string statement, params string[] names)
    {
        using var service = new RoslynScriptService();
        var source = Program("var sum = 0;\n" + statement + "\nreturn sum;");

        var compiled = (await service.CompileProgramAsync(source)).Diagnostics;

        Assert.Equal(names, compiled.Where(item => item.Id == "CS0103").Select(item => source.Substring(item.Start, item.Length)));
        Assert.All(compiled.Where(item => item.Id == "CS0103"),
            item => Assert.Equal(source.LastIndexOf('\n', item.Start), item.Start - item.Column));
    }

    [Fact]
    public async Task EmptyLoopBody_StillWarns()
    {
        using var service = new RoslynScriptService();
        var source = Program("for (var i = 0; i < 3; i++);\n{ }\nreturn 0;");

        Assert.Contains((await service.CompileProgramAsync(source)).Diagnostics, item => item.Id == "CS0642");
    }

    [Fact]
    public async Task GuardedLoops_KeepTheirMeaning()
    {
        using var service = new RoslynScriptService();
        const string body = """
var log = new List<string>();
for (int i = 0, j = 9; i < j; i++, j--) if (i == 1) continue; else if (i == 3) break; else log.Add($"{i}{j}");
foreach (var (key, value) in new[] { ("a", 1) }) log.Add(key + value);
var n = 0;
do n++; while (n < 3);
log.Add(n.ToString());
outer:
while (true) { foreach (var x in new[] { 1, 2 }) { if (n++ < 5) goto outer; break; } break; }
log.Add(n.ToString());
return string.Join(",", log);
""";

        var result = await service.ExecuteAsync("meaning", Program(body));

        Assert.Equal("09,27,a1,3,6", result.ReturnValue);
    }

#if !NETFRAMEWORK // .NET Framework 没有 IAsyncEnumerable。
    [Fact]
    public async Task GuardedAsyncLoops_KeepTheirMeaning()
    {
        using var service = new RoslynScriptService();
        const string body = """
var log = new List<string>();
await foreach (var item in Numbers()) log.Add("n" + item);
return string.Join(",", log);
async IAsyncEnumerable<int> Numbers() { for (var k = 0; k < 2; k++) { await Task.Yield(); yield return k; } }
""";

        Assert.Equal("n0,n1", (await service.ExecuteAsync("meaning", Program(body))).ReturnValue);
    }
#endif

    // 计数是进程级的，同时运行的其他用例可能也有正在停止的循环，所以等它归零。
    private static void AssertNothingPending() =>
        Assert.True(SpinWait.SpinUntil(() => ScriptLoopGuard.Pending == 0, TimeSpan.FromSeconds(10)));

    private static RoslynScriptService CreateService(TimeSpan delay) => new(new RoslynScriptServiceOptions { LoopStopDelay = delay });

    private static IEnumerable<Exception> Flatten(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException) yield return current;
    }

    // 宿主上下文是取消源时，脚本开始执行后才计时取消；编译和加载多慢都不会提前取消。
    private static string Program(string body) => $$"""
using ScriptEngine;
public sealed class DemoProgram : ICSharpProgram
{
    public async ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)
    {
        await Task.CompletedTask; (context.HostContext as CancellationTokenSource)?.CancelAfter(50);
{{body}}
    }
}
""";
}
