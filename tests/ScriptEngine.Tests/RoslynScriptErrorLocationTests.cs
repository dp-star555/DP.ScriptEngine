using Microsoft.CodeAnalysis;

namespace ScriptEngine.Tests;

/// <summary>脚本运行出错时报出的源码位置。</summary>
public sealed class RoslynScriptErrorLocationTests
{
    [Theory]
    [InlineData("var values = new int[3];\nvar other = new int[9];\nvar sum = other[index];\nsum += values[index]; // 出错\nreturn sum;")]
    [InlineData("var sum = 0;\nfor (var i = 0; i < 3; i++)\n    sum += i;\nsum += 10 / (index - 5); // 出错\nreturn sum;")]
    [InlineData("string? text = index > 0 ? null : \"a\";\nvar sum = index;\nsum += text!.Length; // 出错\nreturn sum;")]
    [InlineData("object boxed = \"a\";\nvar sum = index;\nsum += (int)boxed; // 出错\nreturn sum;")]
    [InlineData("await Task.Yield();\nawait Task.Delay(1, cancellationToken);\nvar sum = int.Parse(\"x\"); // 出错\nreturn sum;")]
    [InlineData("var items = new List<int> { 1, 2 };\nvar all = items.Select(\n    item => item / (index - 5)); // 出错\nreturn all.Sum();")]
    [InlineData("return Deep(3);\nint Deep(int depth)\n{\n    if (depth > 0) return Deep(depth - 1);\n    throw new InvalidOperationException(\"到底\"); // 出错\n}")]
    [InlineData("if (index == 5)\n    throw new InvalidOperationException(); // 出错\nindex++;\nreturn index;")]
    [InlineData("if (index == 5)\n    throw new IndexOutOfRangeException(); // 出错\nindex++;\nreturn index;")]
    [InlineData("if (index == 0)\n    throw new InvalidOperationException();\nindex /= index - 5; // 出错\nreturn index;")]
#if NETFRAMEWORK
    // .NET Framework 重新抛出时会把同一个方法里的位置改成 throw 那一行。
    [InlineData("try { return int.Parse(\"x\"); }\ncatch (FormatException) when (index == 5)\n{\n    throw; // 重新抛出\n}", 4)]
#else
    [InlineData("try { return int.Parse(\"x\"); }\ncatch (FormatException) when (index == 5)\n{\n    throw; // 重新抛出仍指向最初出错的语句\n}", 1)]
#endif
    public async Task Find_ReturnsFailingStatement(string body, int? bodyLine = null)
    {
        using var service = new RoslynScriptService();
        var source = Program(body);

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => service.ExecuteAsync("script", source));

        var lines = source.Split('\n');
        var expected = bodyLine is { } line ? BodyStartLine + line - 1 : Array.FindIndex(lines, item => item.Contains("// 出错")) + 1;
        var location = RoslynScriptErrorLocation.Find(exception);
        Assert.NotNull(location);
        Assert.Equal("Program.cs", location!.SourceName);
        Assert.Equal(expected, location.Line);
    }

    [Theory]
    [InlineData("public A()\n{\n    int.Parse(\"x\"); // 出错\n}", typeof(FormatException))]
    [InlineData("private readonly int _value = int.Parse(\"x\"); // 出错", typeof(FormatException))]
    [InlineData("private static readonly int Value = int.Parse(\"x\"); // 出错\nstatic A() { }", typeof(TypeInitializationException))]
    [InlineData("public A()\n{\n    while (true) // 出错\n    {\n    }\n}", typeof(ScriptLoopStoppedException))]
    public async Task Find_CoversCreatingTheScriptObject(string member, Type exceptionType)
    {
        using var service = new RoslynScriptService(new RoslynScriptServiceOptions { LoopStopDelay = TimeSpan.FromMilliseconds(50) });
        var source = "using ScriptEngine;\nusing System.Threading;\nusing System.Threading.Tasks;\npublic class A : ICSharpProgram\n{\n" + member
            + "\npublic ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken) => new(1);\n}";
        Assert.True((await service.CompileProgramAsync(source)).Success);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var exception = await Assert.ThrowsAsync(exceptionType, () => service.ExecuteAsync("create", source, cancellationToken: timeout.Token));

        var expected = Array.FindIndex(source.Split('\n'), item => item.Contains("// 出错")) + 1;
        Assert.Equal(expected, RoslynScriptErrorLocation.Find(exception)?.Line);
        Assert.Equal(expected, service.GetLastRuntimeError("create", source)?.Line);
    }

    [Fact]
    public async Task Find_IsStillAccurateAfterManyRuns()
    {
        using var service = new RoslynScriptService();
        var source = Program("var values = new int[3];\nvar sum = values[0];\nsum += values[(int)context.HostContext!];\nsum += values[1];\nreturn sum;");
        for (var run = 0; run < 2000; run++) await service.ExecuteAsync("hot", source, 0);

        var exception = await Assert.ThrowsAsync<IndexOutOfRangeException>(() => service.ExecuteAsync("hot", source, 9));

        Assert.Equal(BodyStartLine + 2, RoslynScriptErrorLocation.Find(exception)?.Line);
    }

    [Fact]
    public async Task Find_ReturnsFileOfMultiFileProject()
    {
        using var service = new RoslynScriptService();
        var project = new RoslynScriptProject
        {
            SourceFiles = new[]
            {
                new RoslynScriptSourceFile("Main.cs", Program("return Tools.Laser.Fire(index);")),
                new RoslynScriptSourceFile("tools/Laser.cs", "namespace Tools;\npublic static class Laser\n{\n    public static int Fire(int power) =>\n        10 / (power - 5);\n}")
            }
        };

        var exception = await Assert.ThrowsAsync<DivideByZeroException>(() => service.ExecuteProjectAsync("project", project));

        var location = RoslynScriptErrorLocation.Find(exception);
        Assert.Equal("tools/Laser.cs", location?.SourceName);
        Assert.Equal(5, location?.Line);
    }

    [Fact]
    public async Task Find_FollowsWrappedExceptions()
    {
        using var service = new RoslynScriptService();
        var exception = await Assert.ThrowsAsync<FormatException>(
            () => service.ExecuteAsync("wrapped", Program("return int.Parse(\"x\");")));

        Assert.Equal(BodyStartLine, RoslynScriptErrorLocation.Find(new InvalidOperationException("宿主包装", exception))?.Line);
        Assert.Equal(BodyStartLine, RoslynScriptErrorLocation.Find(new AggregateException(new Exception("其他"), exception))?.Line);
        Assert.Null(RoslynScriptErrorLocation.Find(new Exception("与脚本无关")));
        Assert.Null(RoslynScriptErrorLocation.Find(null));
    }

    [Fact]
    public async Task Find_ReturnsNothingWhenScriptEnablesOptimization()
    {
        using var service = new RoslynScriptService();
        var source = Program("return int.Parse(\"x\");")
            .Replace("using ScriptEngine;", "using ScriptEngine;\n[assembly: System.Diagnostics.Debuggable(false, false)]");

        var exception = await Assert.ThrowsAsync<FormatException>(() => service.ExecuteAsync("fast", source));

        Assert.Null(RoslynScriptErrorLocation.Find(exception));
    }

    [Fact]
    public async Task LastRuntimeError_FollowsCurrentSourceAndClearsAfterSuccess()
    {
        using var service = new RoslynScriptService();
        const string statement = "return 10 / (int)context.HostContext!;";
        var source = Program(statement);
        Assert.Null(service.GetLastRuntimeError("script", source));

        await Assert.ThrowsAsync<DivideByZeroException>(() => service.ExecuteAsync("script", source, 0));

        var error = service.GetLastRuntimeError("script", source);
        Assert.NotNull(error);
        Assert.Equal(nameof(DivideByZeroException), error!.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal(RoslynScriptDiagnosticOrigin.Runtime, error.Origin);
        Assert.Equal(BodyStartLine, error.Line);
        Assert.Equal(statement, source.Substring(error.Start, error.Length));

        // 其他行改动不影响；出错的行改了就不再标记旧位置。
        Assert.NotNull(service.GetLastRuntimeError("script", source + "\n// 末尾加一行"));
        Assert.Null(service.GetLastRuntimeError("script", source.Replace("10 /", "20 /")));
        Assert.Null(service.GetLastRuntimeError("script", "// 上面加一行\n" + source));
        Assert.Null(service.GetLastRuntimeError("script", string.Empty));
        Assert.Null(service.GetLastRuntimeError("other", source));

        await service.ExecuteAsync("script", source, 5);
        Assert.Null(service.GetLastRuntimeError("script", source));
    }

    [Fact]
    public async Task Cancellation_IsNotReportedAsScriptError()
    {
        using var service = new RoslynScriptService();
        using var cancellation = new CancellationTokenSource(50);
        var source = Program("await Task.Delay(Timeout.Infinite, cancellationToken);\nreturn 0;");

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ExecuteAsync("cancelled", source, null, null, cancellation.Token));

        Assert.Null(RoslynScriptErrorLocation.Find(exception));
        Assert.Null(service.GetLastRuntimeError("cancelled", source));
    }

    [Fact]
    public async Task ScriptsBeyondOldCacheSize_AreNotRecompiled()
    {
        using var service = new RoslynScriptService();
        const int count = 80;
        string Source(int index) => Program($"return typeof(DemoProgram).Assembly; // {index}");
        var first = new object?[count];
        for (var index = 0; index < count; index++)
            first[index] = (await service.ExecuteAsync("script-" + index, Source(index))).ReturnValue;

        for (var index = 0; index < count; index++)
            Assert.Same(first[index], (await service.ExecuteAsync("script-" + index, Source(index))).ReturnValue);
    }

    private const int BodyStartLine = 8;

    private static string Program(string body) => $$"""
using ScriptEngine;
public sealed class DemoProgram : ICSharpProgram
{
    public async ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)
    {
#pragma warning disable CS0219
        var index = 5;
{{body}}
    }
}
""".Replace("\r\n", "\n");
}
