using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using ScriptEngine.Compilation;
using ScriptEngine.Debugging;

namespace ScriptEngine.Tests;

/// <summary>断点是进程级状态，本组用例不与其他用例并行。</summary>
[CollectionDefinition(nameof(DebuggingCollection), DisableParallelization = true)]
public sealed class DebuggingCollection : ICollectionFixture<NoDebuggerWindow>;

/// <summary>运行到断点时不弹出系统的调试器选择窗口。</summary>
public sealed class NoDebuggerWindow : IDisposable
{
    public NoDebuggerWindow() => ScriptBreakpointHook.CanLaunchDebugger = false;

    public void Dispose() => ScriptBreakpointHook.CanLaunchDebugger = true;
}

[Collection(nameof(DebuggingCollection))]
public sealed class RoslynScriptDebuggingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ScriptEngineDebugTests", Guid.NewGuid().ToString("N"));
    private readonly HashSet<string> _scripts = new();

    public RoslynScriptDebuggingTests() => RoslynScriptDebugging.UseDirectory(_root);

    public void Dispose()
    {
        foreach (var script in _scripts) RoslynScriptDebugging.SetBreakpoints(script, Array.Empty<RoslynScriptBreakpoint>());
        RoslynScriptDebugging.UseDirectory(null);
        if (File.Exists(_root)) File.Delete(_root);
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task WithoutBreakpoints_CompilesInMemoryAndWritesNothing()
    {
        using var service = new RoslynScriptService();

        var assembly = await RunAsync(service, "script", Program("GetType().Assembly"));

        Assert.False(IsDebugModule(assembly));
        Assert.False(RoslynScriptDebugging.HasBreakpoints("script"));
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task Breakpoint_SymbolsPointToSourceFileWithMatchingChecksumAndEmbeddedSource()
    {
        using var service = new RoslynScriptService();
        const string id = "流程A:节点1";
        var source = Program("GetType().Assembly", "// 中文注释 🚀");
        SetBreakpoint(id, source);

        var assembly = await RunAsync(service, id, source);

        Assert.True(IsDebugModule(assembly));
        Assert.StartsWith(_root, assembly.Location, StringComparison.Ordinal);
        var path = SourcePath(id);
        Assert.Equal(source, File.ReadAllText(path));
        Assert.True((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0);
        using var symbols = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(Path.ChangeExtension(assembly.Location, ".pdb")));
        var reader = symbols.GetMetadataReader();
        var document = reader.Documents.Select(reader.GetDocument).Single(item => reader.GetString(item.Name) == path);
        using var sha = SHA256.Create();
        Assert.Equal(sha.ComputeHash(File.ReadAllBytes(path)), reader.GetBlobBytes(document.Hash));
        var embeddedSource = new Guid("0E8A571B-6926-466E-B4AD-8AB04611F5FE");
        Assert.Contains(reader.CustomDebugInformation.Select(reader.GetCustomDebugInformation), item => reader.GetGuid(item.Kind) == embeddedSource);
    }

    [Fact]
    public async Task Breakpoints_AffectOnlyTheirScriptAndEveryService()
    {
        using var first = new RoslynScriptService();
        using var second = new RoslynScriptService();
        var source = Program("GetType().Assembly");
        Assert.False(IsDebugModule(await RunAsync(first, "script", source)));

        SetBreakpoint("script", source);
        Assert.True(IsDebugModule(await RunAsync(first, "script", source)));
        Assert.True(IsDebugModule(await RunAsync(second, "script", source)));
        Assert.False(IsDebugModule(await RunAsync(first, "other", source)));

        RoslynScriptDebugging.SetBreakpoints("script", Array.Empty<RoslynScriptBreakpoint>());
        Assert.False(IsDebugModule(await RunAsync(first, "script", source)));
    }

    [Theory]
    [InlineData("return Next(1); // 停", 1)]
    [InlineData("var total = 0;\nforeach (var item in new[] { 1, 2 })\n    total += item; // 停\nreturn total;", 3)]
    [InlineData("var total = 1;\nif (total > 5) return 0; // 停\nelse return total;", 1)]
    [InlineData("var total = 0;\nif (total > 5) return 0;\nelse if (total == 0) // 停\n    total++;\nreturn total;", 1)]
    [InlineData("var total = 0;\nswitch (total)\n{\n    case 0:\n        total++; // 停\n        break;\n}\nreturn total;", 1)]
    [InlineData("System.Func<int, int> twice = value =>\n{\n    return value * 2; // 停\n};\nreturn twice(3);", 6)]
    [InlineData("var total = new[] { 1, 2 }\n    .Select(item => item + 1) // 停\n    .Sum();\nreturn total;", 5)]
    [InlineData("await Task.Yield();\nusing var stream = new System.IO.MemoryStream(); // 停\nreturn 4;", 4)]
    public async Task Breakpoint_IsReachedAndKeepsTheResult(string body, int expected)
    {
        using var service = new RoslynScriptService();
        var source = Program("0", body + "\n#pragma warning disable CS0162").Replace("}\n}", "}\n    private static int Next(int value) => value;\n}");
        var line = Array.FindIndex(source.Split('\n'), item => item.Contains("// 停")) + 1;
        SetBreakpoint("reach", source, RoslynScriptService.GetBreakpointLine(source, line)!.Value);

        var result = await service.ExecuteAsync("reach", source);

        // 测试进程没有调试器可用：运行到断点会停用它并给出提示，脚本照常完成。
        Assert.Equal(expected, result.ReturnValue);
        Assert.Contains(result.Diagnostics, item => item.Id == "SE1003");
        Assert.True(RoslynScriptDebugging.IsSuspended(Assert.Single(RoslynScriptDebugging.GetBreakpoints("reach"))));
        Assert.False(RoslynScriptDebugging.HasBreakpoints("reach"));
    }

    [Theory]
    [InlineData(1, null)] // using 行：不在方法里
    [InlineData(5, 7)] // 方法签名
    [InlineData(6, 7)] // 左花括号
    [InlineData(7, 7)]
    [InlineData(8, 9)] // 空行
    [InlineData(9, 9)]
    [InlineData(10, 9)] // 跨行语句的第二行
    [InlineData(11, 12)]
    [InlineData(13, 14)] // 循环体的左花括号
    [InlineData(15, 16)] // 循环体的右花括号
    [InlineData(17, null)] // 方法结尾
    [InlineData(99, null)]
    public void BreakpointLine_MovesToTheNearestStatement(int line, int? expected)
    {
        const string source = """
        using System;
        public sealed class Script
        {

            public int Run()
            {
                var total = 0;

                total += Math.Max(1,
                    2);
                // 说明
                while (total < 3)
                {
                    total++;
                }
                return total;
            }
        }
        """;

        Assert.Equal(expected, RoslynScriptService.GetBreakpointLine(source, line));
    }

    [Fact]
    public async Task Breakpoint_FollowsItsLineWhenTheRunningSourceDiffers()
    {
        using var service = new RoslynScriptService();
        var source = Program("1", "var marked = 5;");
        var line = Array.FindIndex(source.Split('\n'), item => item.Contains("marked")) + 1;
        SetBreakpoint("moved", source, line);

        // 宿主在前面补了内容，行号错开；另一份源码里已经没有这一行。
        var shifted = await service.ExecuteAsync("moved", "// 补充\n// 补充\n" + source);
        Assert.Contains(shifted.Diagnostics, item => item.Id == "SE1003" && item.Message.Contains($"第 {line + 2} 行"));
        Assert.DoesNotContain((await service.ExecuteAsync("moved", Program("1"))).Diagnostics, item => item.Id == "SE1003");
    }

    [Fact]
    public async Task SourceFile_FollowsTheRevisionThatRuns()
    {
        using var service = new RoslynScriptService();
        foreach (var source in new[] { Program("1"), Program("2"), Program("1") })
        {
            SetBreakpoint("script", source);
            await RunAsync<int>(service, "script", source);
            Assert.Equal(source, File.ReadAllText(SourcePath("script")));
        }
    }

    [Fact]
    public async Task Project_WritesEveryFileIncludingFolders()
    {
        using var service = new RoslynScriptService();
        var program = Program("Helper.Fail()");
        var project = new RoslynScriptProject
        {
            SourceFiles = new[]
            {
                new RoslynScriptSourceFile("Program.cs", program),
                new RoslynScriptSourceFile("Lib/Helper.cs", "public static class Helper\n{\n    public static object Fail() =>\n        throw new System.InvalidOperationException();\n}")
            }
        };
        SetBreakpoint("project", program);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteProjectAsync("project", project));

        Assert.Contains(SourcePath("project", "Lib/Helper.cs"), exception.StackTrace);
        Assert.Equal(4, RoslynScriptErrorLocation.Find(exception)!.Line);
    }

    [Fact]
    public void SourcePaths_AreStableDistinctAndInsideRoot()
    {
        var session = new ScriptDebugSession(_root);
        var ids = new[] { "a/b", "a:b", "a_b", "..", "../../x", "CON", new string('长', 300), " " + "x", "A_B" };

        var paths = ids.Select(id => session.GetSourcePath(id, "Program.cs")).ToArray();

        Assert.Equal(ids.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(paths, path => Assert.StartsWith(_root + Path.DirectorySeparatorChar, Path.GetFullPath(path), StringComparison.Ordinal));
        Assert.Equal(paths, ids.Select(id => new ScriptDebugSession(_root).GetSourcePath(id, "Program.cs")));
    }

    [Fact]
    public async Task UnwritableDirectory_StillRunsWithWarning()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_root)!);
        File.WriteAllText(_root, "occupied");
        using var service = new RoslynScriptService();
        SetBreakpoint("script", Program("5"));

        for (var run = 0; run < 2; run++)
        {
            var result = await service.ExecuteAsync("script", Program("5"));
            Assert.Equal(5, result.ReturnValue);
            Assert.Contains(result.Diagnostics, item => item.Id == "SE1002");
        }
    }

    [Fact]
    public async Task Diagnostics_KeepEditorFileNamesAndAreNotDuplicated()
    {
        const string warning = "#warning check";
        using var service = new RoslynScriptService();
        var expected = (await service.ExecuteAsync("script", Program("1", warning))).Diagnostics;
        SetBreakpoint("script", Program("1", warning));

        var actual = (await service.ExecuteAsync("script", Program("1", warning))).Diagnostics;
        var failed = await service.ExecuteAsync("script", Program("missing"));

        Assert.NotEmpty(expected);
        Assert.Equal(expected, actual);
        Assert.Contains(failed.Diagnostics, item => item.Id == "CS0103" && item.SourceName == "Program.cs");
    }

    [Fact]
    public async Task ConcurrentRunsWhileTogglingAndEditing_AllReturnTheirOwnResult()
    {
        using var service = new RoslynScriptService();
        using var stop = new CancellationTokenSource();
        foreach (var index in Enumerable.Range(0, 4)) _scripts.Add("script-" + index);
        var toggling = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                foreach (var index in Enumerable.Range(0, 4)) SetBreakpoint("script-" + index, Program("0"));
                await Task.Delay(5);
                foreach (var index in Enumerable.Range(0, 4)) RoslynScriptDebugging.SetBreakpoints("script-" + index, Array.Empty<RoslynScriptBreakpoint>());
                await Task.Delay(5);
            }
        });

        var runs = Enumerable.Range(0, 400).Select(index => Task.Run(async () =>
        {
            var expected = index % 5;
            var result = await service.ExecuteAsync("script-" + index % 4, Program(expected.ToString()));
            Assert.Equal(expected, result.ReturnValue);
            Assert.DoesNotContain(result.Diagnostics, item => item.Id == "SE1002");
        }));
        await Task.WhenAll(runs);
        stop.Cancel();
        await toggling;
    }

    [Fact]
    public void Session_RemovesModulesOfExitedProcesses()
    {
        var stale = Path.Combine(_root, ".modules", int.MaxValue.ToString());
        using var process = Process.GetCurrentProcess();
        var own = Path.Combine(_root, ".modules", process.Id.ToString());
        Directory.CreateDirectory(stale);
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(stale, "old.dll"), string.Empty);

        _ = new ScriptDebugSession(_root);

        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(own));
    }

    [Fact]
    public void BreakpointsChanged_FiresOnlyWhenTheyActuallyChange()
    {
        var changed = new List<string>();
        EventHandler<string> handler = (_, id) => changed.Add(id);
        RoslynScriptDebugging.BreakpointsChanged += handler;
        try
        {
            var breakpoint = new RoslynScriptBreakpoint("Program.cs", 3, "x();");
            RoslynScriptDebugging.SetBreakpoints("events", Array.Empty<RoslynScriptBreakpoint>());
            RoslynScriptDebugging.SetBreakpoints("events", new[] { breakpoint });
            RoslynScriptDebugging.SetBreakpoints("events", new[] { breakpoint });
            RoslynScriptDebugging.SetBreakpoints("events", new[] { breakpoint with { Line = 4 } });
            RoslynScriptDebugging.SetBreakpoints("events", Array.Empty<RoslynScriptBreakpoint>());
        }
        finally
        {
            RoslynScriptDebugging.BreakpointsChanged -= handler;
        }

        Assert.Equal(3, changed.Count(id => id == "events"));
    }

    [Theory]
    [InlineData("while (true)\n{ // 死循环\n}")]
    [InlineData("while (true) { } // 死循环")]
    [InlineData("while (true); // 死循环")]
    [InlineData("var n = 0;\nwhile (true)\n    n++; // 死循环")]
    [InlineData("var n = 0;\nfor (;;)\n{ // 死循环\n    if (n > 3) n = 0;\n    n++;\n}")]
    [InlineData("await Task.Run(() =>\n{\n    while (true) { } // 死循环\n});")]
    public async Task EndlessLoop_StopsWhileDebugging(string body)
    {
        using var service = new RoslynScriptService(new RoslynScriptServiceOptions { LoopStopDelay = TimeSpan.FromMilliseconds(100) });
        var source = Program("0", body);
        SetBreakpoint("loop", source);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var run = Task.Run(() => service.ExecuteAsync("loop", source, null, null, cancellation.Token));
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))));
        await Assert.ThrowsAsync<ScriptLoopStoppedException>(() => run);

        var loop = Array.FindIndex(source.Split('\n'), line => line.Contains("// 死循环")) + 1;
        var error = service.GetLastRuntimeError("loop", source);
        Assert.NotNull(error);
        Assert.InRange(error!.Line, loop - 1, loop);
    }

    [Fact]
    public async Task SteppingPositions_AreThoseOfTheUserSource()
    {
        using var service = new RoslynScriptService();
        const string body = """
        var sum = 0;
        for (var i = 0; i < 3; i++) { sum += i; sum--; }
        while (sum > 100) sum--;
        do
        {
            sum++;
        } while (sum < 3); foreach (var item in new[] { 1 })
            if (item > 2) sum++; else sum--;
        System.Func<int> read = () =>
        {
            while (sum > 5)
            {
                sum--;
            }
            return sum;
        };
        sum += read();
""";
        var source = Program("GetType().Assembly", body);
        SetBreakpoint("steps", source);
        var assembly = await RunAsync(service, "steps", source);

        var actual = ReadVisiblePoints(File.ReadAllBytes(Path.ChangeExtension(assembly.Location, ".pdb")));

        // 同样的源码不加断点和判断直接编译，单步的位置应当完全一样。
        var expected = ReadVisiblePoints(CompilePlain(source));
        Assert.Equal(expected, actual);
    }

    private static (int Line, int Column, int EndLine, int EndColumn)[] ReadVisiblePoints(byte[] pdb)
    {
        using var symbols = MetadataReaderProvider.FromPortablePdbImage(System.Collections.Immutable.ImmutableArray.Create(pdb));
        var reader = symbols.GetMetadataReader();
        return reader.MethodDebugInformation
            .SelectMany(handle => reader.GetMethodDebugInformation(handle).GetSequencePoints())
            // 引擎在 .NET Framework 里自动补的类型不是用户源码。
            .Where(point => !point.IsHidden && !reader.GetString(reader.GetDocument(point.Document).Name).EndsWith(".g.cs", StringComparison.Ordinal))
            .Select(point => (point.StartLine, point.StartColumn, point.EndLine, point.EndColumn))
            .Distinct()
            .OrderBy(point => point)
            .ToArray();
    }

    private static byte[] CompilePlain(string source)
    {
        var references = ScriptEnvironmentSnapshot.Create(new RoslynScriptEnvironment()).MetadataReferences;
        var usings = string.Concat(RoslynScriptEnvironment.StandardImports.Select(item => $"global using {item};\n"));
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Expected",
            new[]
            {
                Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source, path: "Program.cs", encoding: System.Text.Encoding.UTF8),
                Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(usings, path: "Usings.cs", encoding: System.Text.Encoding.UTF8)
            },
            references,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var result = compilation.Emit(pe, pdb, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return pdb.ToArray();
    }

    /// <summary>在不会执行到的语句上加断点：脚本改用调试产物，但不会停下。</summary>
    private void SetBreakpoint(string id, string source) =>
        SetBreakpoint(id, source, Array.FindIndex(source.Split('\n'), line => line.Contains("unreachable")) + 1);

    private void SetBreakpoint(string id, string source, int line)
    {
        _scripts.Add(id);
        RoslynScriptDebugging.SetBreakpoints(id, new[] { new RoslynScriptBreakpoint("Program.cs", line, source.Split('\n')[line - 1]) });
    }

    private string SourcePath(string id, string fileName = "Program.cs") => new ScriptDebugSession(_root).GetSourcePath(id, fileName);

    private static string Program(string expression, string statement = "") => $$"""
using System.Linq;
using ScriptEngine;

public sealed class DebugProgram : ICSharpProgram
{
    public async ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)
    {
        if (context is null)
            throw new System.InvalidOperationException("unreachable");
{{statement}}
        return {{expression}};
    }
}
""".Replace("\r\n", "\n");

    private static Task<Assembly> RunAsync(RoslynScriptService service, string id, string source) =>
        RunAsync<Assembly>(service, id, source);

    private static async Task<T> RunAsync<T>(RoslynScriptService service, string id, string source) =>
        Assert.IsAssignableFrom<T>((await service.ExecuteAsync(id, source)).ReturnValue);

    private static bool IsDebugModule(Assembly assembly) =>
        assembly.Location.Length > 0;
}
