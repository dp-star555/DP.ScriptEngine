using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Security.Cryptography;

namespace ScriptEngine.Tests;

/// <summary>调试开关是进程级状态，本组用例不与其他用例并行。</summary>
[CollectionDefinition(nameof(DebuggingCollection), DisableParallelization = true)]
public sealed class DebuggingCollection;

[Collection(nameof(DebuggingCollection))]
public sealed class RoslynScriptDebuggingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ScriptEngineDebugTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        RoslynScriptDebugging.Disable();
        if (File.Exists(_root)) File.Delete(_root);
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Disabled_CompilesReleaseInMemoryAndWritesNothing()
    {
        using var service = new RoslynScriptService();

        var assembly = await RunAsync(service, "script", Program("GetType().Assembly"));

        Assert.False(IsDebugBuild(assembly));
        Assert.Equal(string.Empty, assembly.Location);
        Assert.False(RoslynScriptDebugging.IsDebugging);
        Assert.Throws<InvalidOperationException>(() => RoslynScriptDebugging.WriteSource("script", "x"));
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task Enabled_SymbolsPointToSourceFileWithMatchingChecksumAndEmbeddedSource()
    {
        RoslynScriptDebugging.Enable(_root);
        using var service = new RoslynScriptService();
        var source = Program("GetType().Assembly", "// 中文注释 🚀");
        var path = RoslynScriptDebugging.WriteSource("流程A:节点1", source);

        var assembly = await RunAsync(service, "流程A:节点1", source);

        Assert.True(IsDebugBuild(assembly));
        Assert.StartsWith(_root, assembly.Location, StringComparison.Ordinal);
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
    public async Task Toggle_AppliesToExistingServicesAndUnchangedScripts()
    {
        using var first = new RoslynScriptService();
        using var second = new RoslynScriptService();
        var source = Program("GetType().Assembly");
        Assert.False(IsDebugBuild(await RunAsync(first, "script", source)));

        RoslynScriptDebugging.Enable(_root);
        Assert.True(IsDebugBuild(await RunAsync(first, "script", source)));
        Assert.True(IsDebugBuild(await RunAsync(second, "other", source)));

        RoslynScriptDebugging.Disable();
        Assert.False(IsDebugBuild(await RunAsync(first, "script", source)));
    }

    [Fact]
    public async Task SourceFile_FollowsTheRevisionThatRuns()
    {
        RoslynScriptDebugging.Enable(_root);
        using var service = new RoslynScriptService();
        var sources = new[] { Program("1"), Program("2"), Program("1") };
        var path = RoslynScriptDebugging.WriteSource("script", sources[0]);
        foreach (var source in sources)
        {
            await RunAsync<int>(service, "script", source);
            Assert.Equal(source, File.ReadAllText(path));
        }
        // 执行前预写了未保存的编辑内容，再执行旧版本时文件要还原成正在执行的版本。
        RoslynScriptDebugging.WriteSource("script", sources[1]);
        await RunAsync<int>(service, "script", sources[0]);
        Assert.Equal(sources[0], File.ReadAllText(path));
    }

    [Fact]
    public async Task Project_WritesEveryFileIncludingFolders()
    {
        RoslynScriptDebugging.Enable(_root);
        using var service = new RoslynScriptService();
        var project = new RoslynScriptProject
        {
            SourceFiles = new[]
            {
                new RoslynScriptSourceFile("Program.cs", Program("Helper.Fail()")),
                new RoslynScriptSourceFile("Lib/Helper.cs", "public static class Helper\n{\n    public static object Fail() =>\n        throw new System.InvalidOperationException();\n}")
            }
        };
        var helper = RoslynScriptDebugging.WriteSource("project", project).Single(path => path.EndsWith("Helper.cs", StringComparison.Ordinal));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteProjectAsync("project", project));

        Assert.True(File.Exists(helper));
        Assert.Contains(helper + ":line 4", exception.StackTrace);
    }

    [Fact]
    public void SourcePaths_AreStableDistinctAndInsideRoot()
    {
        RoslynScriptDebugging.Enable(_root);
        var ids = new[] { "a/b", "a:b", "a_b", "..", "../../x", "CON", new string('长', 300), " " + "x", "A_B" };

        var paths = ids.Select(id => RoslynScriptDebugging.WriteSource(id, id)).ToArray();

        Assert.Equal(ids.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(paths, path => Assert.StartsWith(_root + Path.DirectorySeparatorChar, Path.GetFullPath(path), StringComparison.Ordinal));
        Assert.Equal(paths, ids.Select(id => RoslynScriptDebugging.WriteSource(id, id)));
    }

    [Fact]
    public async Task UnwritableDirectory_StillRunsWithWarning()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_root)!);
        File.WriteAllText(_root, "occupied");
        RoslynScriptDebugging.Enable(_root);
        using var service = new RoslynScriptService();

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
        RoslynScriptDebugging.Enable(_root);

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
        var toggling = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                RoslynScriptDebugging.Enable(_root);
                await Task.Delay(5);
                RoslynScriptDebugging.Disable();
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
    public void Enable_RemovesModulesOfExitedProcesses()
    {
        var stale = Path.Combine(_root, ".modules", int.MaxValue.ToString());
        using var process = Process.GetCurrentProcess();
        var own = Path.Combine(_root, ".modules", process.Id.ToString());
        Directory.CreateDirectory(stale);
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(stale, "old.dll"), string.Empty);

        RoslynScriptDebugging.Enable(_root);

        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(own));
    }

    [Fact]
    public async Task Worker_FollowsHostSwitchAndDoesNotTimeOut()
    {
        RoslynScriptDebugging.Enable(_root);
        using var pool = new RoslynScriptWorkerPool(new RoslynScriptWorkerOptions
        {
            WorkerPath = RoslynScriptServiceTests.FindWorkerPath(),
            Timeout = TimeSpan.FromMilliseconds(500)
        }, 1);

        var debug = await pool.ExecuteAsync(Program("GetType().Assembly.Location", "System.Threading.Thread.Sleep(1500);"));
        RoslynScriptDebugging.Disable();
        var release = await pool.ExecuteAsync(Program("GetType().Assembly.Location"));

        Assert.True(debug.Success, debug.WorkerError);
        Assert.StartsWith(_root, debug.ReturnValueText);
        Assert.True(release.Success, release.WorkerError);
        Assert.Equal(string.Empty, release.ReturnValueText);
    }

    [Fact]
    public async Task Start_AttachedDebuggerOpensTheRequestedFile()
    {
        RoslynScriptDebugging.Enable(_root);
        var project = new RoslynScriptProject
        {
            SourceFiles = new[] { new RoslynScriptSourceFile("Helper.cs", "class Helper { }"), new RoslynScriptSourceFile("Program.cs", Program("1")) }
        };
        string? opened = null;

        var started = await RoslynScriptDebugging.StartAsync(
            new RoslynScriptDebugSource("start", project), "program.cs", () => true, path => opened = path);

        Assert.True(started);
        Assert.True(RoslynScriptDebugging.IsEnabled);
        Assert.Equal("Program.cs", Path.GetFileName(opened));
        Assert.Equal(Program("1"), File.ReadAllText(opened!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_CancelledOrFailedAttachRestoresTheSwitch(bool wasEnabled)
    {
        if (wasEnabled) RoslynScriptDebugging.Enable(_root);
        var source = new RoslynScriptDebugSource("cancelled", Program("1"));

        Assert.False(await RoslynScriptDebugging.StartAsync(source, null, () => false, _ => Assert.Fail("不应打开文件")));
        Assert.Equal(wasEnabled, RoslynScriptDebugging.IsEnabled);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => RoslynScriptDebugging.StartAsync(source, null, () => throw new InvalidOperationException(), _ => { }));
        Assert.Equal(wasEnabled, RoslynScriptDebugging.IsEnabled);
    }

    [Fact]
    public void EnabledChanged_FiresOnlyWhenTheSwitchActuallyChanges()
    {
        var count = 0;
        EventHandler handler = (_, _) => count++;
        RoslynScriptDebugging.EnabledChanged += handler;
        try
        {
            RoslynScriptDebugging.Disable();
            RoslynScriptDebugging.Enable(_root);
            RoslynScriptDebugging.Enable(_root);
            RoslynScriptDebugging.Disable();
            RoslynScriptDebugging.Disable();
        }
        finally
        {
            RoslynScriptDebugging.EnabledChanged -= handler;
        }

        Assert.Equal(2, count);
    }

    private static string Program(string expression, string statement = "") => $$"""
using ScriptEngine;

public sealed class DebugProgram : ICSharpProgram
{
    public async ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)
    {
{{statement}}
        return {{expression}};
    }
}
""";

    private static Task<Assembly> RunAsync(RoslynScriptService service, string id, string source) =>
        RunAsync<Assembly>(service, id, source);

    private static async Task<T> RunAsync<T>(RoslynScriptService service, string id, string source) =>
        Assert.IsAssignableFrom<T>((await service.ExecuteAsync(id, source)).ReturnValue);

    private static bool IsDebugBuild(Assembly assembly) =>
        assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled == true;
}
