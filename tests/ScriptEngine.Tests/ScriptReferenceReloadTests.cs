using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ScriptEngine.Tests;

/// <summary>DLL 换了内容以后，脚本执行的必须是新的一份。</summary>
public sealed class ScriptReferenceReloadTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ScriptReferenceReloadTests", Guid.NewGuid().ToString("N"))).FullName;
    // 每个用例用自己的程序集名称，互不影响。
    private readonly string _name = "Vendor" + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

#if !NETFRAMEWORK
    [Fact]
    public async Task ReplacedDll_RunsTheNewCodeForEveryScript()
    {
        using var service = new RoslynScriptService();
        var first = Build("a", _name, "public static class Axis { public static int Read() => 1; }");
        var second = Build("b", _name, "public static class Axis { public static int Read() => 2; }");

        Assert.Equal(1, await RunAsync(service, "one", "Axis.Read()", first));
        Assert.Equal(2, await RunAsync(service, "one", "Axis.Read()", second));
        Assert.Equal(2, await RunAsync(service, "two", "Axis.Read()", second));
        // 还引用旧文件的脚本继续用旧的，换回去也立即生效。
        Assert.Equal(1, await RunAsync(service, "three", "Axis.Read()", first));
        Assert.Equal(1, await RunAsync(service, "one", "Axis.Read()", first));
    }

    [Fact]
    public async Task DllReplacedAtTheSamePath_RunsTheNewCode()
    {
        using var service = new RoslynScriptService();
        for (var version = 1; version <= 4; version++)
        {
            var path = Path.Combine(_root, "same", _name + ".dll");
            // Windows 上正在使用的 DLL 不能覆盖，但可以改名。
            if (File.Exists(path)) File.Move(path, path + version + ".old");
            Build("same", _name, $"public static class Axis {{ public static int Read() => {version}; }}");
            Assert.Equal(version, await RunAsync(service, "one", "Axis.Read()", path));
        }
    }

    [Fact]
    public async Task ReplacedDependency_ReloadsTheDllThatUsesIt()
    {
        using var service = new RoslynScriptService();
        var paths = new List<string>();
        foreach (var version in new[] { 1, 2 })
        {
            var core = Build("v" + version, _name + "Core", $"public static class Core {{ public static int Value => {version}; }}");
            var facade = Path.Combine(_root, "v" + version, _name + ".dll");
            if (version == 1) Build("v1", _name, "public static class Axis { public static int Read() => Core.Value; }", core);
            else File.Copy(paths[0], facade);
            paths.Add(facade);
        }

        Assert.Equal(1, await RunAsync(service, "one", "Axis.Read()", paths[0]));
        Assert.Equal(2, await RunAsync(service, "one", "Axis.Read()", paths[1]));
    }

    [Fact]
    public async Task SameDll_IsSharedSoStaticConnectionsAreNotDuplicated()
    {
        using var service = new RoslynScriptService();
        using var other = new RoslynScriptService();
        var path = Build("a", _name, "public static class Card { static int _opened; public static int Open() => ++_opened; }");
        var copy = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "copy")).FullName, _name + ".dll");
        File.Copy(path, copy);

        Assert.Equal(1, await RunAsync(service, "one", "Card.Open()", path));
        Assert.Equal(2, await RunAsync(service, "two", "Card.Open()", path));
        // 改了脚本、换了目录、换了引擎实例，仍是同一份连接。
        Assert.Equal(3, await RunAsync(service, "one", "Card.Open() + 0", path));
        Assert.Equal(4, await RunAsync(service, "three", "Card.Open()", copy));
        Assert.Equal(5, await RunAsync(other, "one", "Card.Open()", path));
    }

    [Fact]
    public async Task RunningScript_KeepsItsDllWhileTheNewOneStarts()
    {
        using var service = new RoslynScriptService();
        var first = Build("a", _name, "public static class Axis { public static int Read() => 1; }");
        var second = Build("b", _name, "public static class Axis { public static int Read() => 2; }");
        var gate = new TaskCompletionSource<bool>();
        const string body = "var before = Axis.Read(); await context.GetHostContext<Task<bool>>(); return before * 10 + Axis.Read();";

        var running = service.ExecuteAsync("one", Program(body), gate.Task, Environment(first));
        Assert.Equal(2, await RunAsync(service, "one", "Axis.Read()", second));
        gate.SetResult(true);

        Assert.Equal(11, (await running).ReturnValue);
    }

    [Fact]
    public async Task DllWithDependency_UnloadsWithoutCrashingTheProcess()
    {
        var loaded = new List<WeakReference>();
        for (var round = 0; round < 40; round++)
        {
            var name = _name + round;
            var core = Build("r" + round, name + "Core", "public static class Core { public static int Value => 1; }");
            var path = Build("r" + round, name, "public static class Axis { public static int Read() => Core.Value; }", core);
            await LoadAndCloseAsync(path);
            loaded.Add(Find(name));
            loaded.Add(Find(name + "Core"));
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        for (var attempt = 0; attempt < 40 && loaded.Any(item => item.IsAlive); attempt++)
        {
            await Task.Delay(20);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.DoesNotContain(loaded, item => item.IsAlive);
    }

    private static async Task LoadAndCloseAsync(string path)
    {
        using var service = new RoslynScriptService();
        Assert.Equal(1, await RunAsync(service, "one", "Axis.Read()", path));
    }

    [Fact]
    public async Task UnusedDll_IsUnloaded()
    {
        using var service = new RoslynScriptService();
        var loaded = await LoadAndReplaceAsync(service);
        for (var attempt = 0; attempt < 20 && loaded.IsAlive; attempt++)
        {
            // 等前面执行脚本的调用栈退出，栈帧里还引用着旧程序集。
            await Task.Delay(20);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(loaded.IsAlive, "替换掉的 DLL 没有卸载。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference> LoadAndReplaceAsync(RoslynScriptService service)
    {
        var first = Build("a", _name, "public static class Axis { public static int Read() => 1; }");
        var second = Build("b", _name, "public static class Axis { public static int Read() => 2; }");
        await RunAsync(service, "one", "Axis.Read()", first);
        var loaded = Find(_name);
        await RunAsync(service, "one", "Axis.Read()", second);
        return loaded;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Find(string name) =>
        new(AppDomain.CurrentDomain.GetAssemblies().Single(item => item.GetName().Name == name));
#endif

    [Fact]
    public async Task DllDifferentFromTheOneTheProgramUses_IsRefused()
    {
        using var service = new RoslynScriptService();
        var name = typeof(ScriptReferenceReloadTests).Assembly.GetName().Name!;
        var path = Build("a", name, "public static class Axis { public static int Read() => 1; }");

        var result = await service.ExecuteAsync("one", Program("return 1;"), environment: Environment(path));

        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("SE1001", error.Id);
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(ScriptReferenceReloadTests).Assembly.Location, error.Message, StringComparison.Ordinal);
        Assert.Null(result.ReturnValue);
    }

    [Fact]
    public async Task CopyOfADllTheProgramUses_SharesItsTypes()
    {
        using var service = new RoslynScriptService();
        var source = typeof(HostContract).Assembly.Location;
        var copy = Path.Combine(_root, Path.GetFileName(source));
        File.Copy(source, copy);

        var result = await service.ExecuteAsync(
            "one", Program($"return context.GetHostContext<{typeof(HostContract).FullName}>().Value;"), new HostContract(), Environment(copy));

        Assert.Equal(7, result.ReturnValue);
    }

    [Fact]
    public async Task PluginFolderWithItsOwnCopyOfTheEngine_IsAccepted()
    {
        using var service = new RoslynScriptService();
        var engine = typeof(ICSharpProgram).Assembly.Location;
        var path = Build("plugin", _name, "public static class Axis { public static string Read() => typeof(ScriptEngine.ICSharpProgram).Name; }", engine);
        File.Copy(engine, Path.Combine(_root, "plugin", Path.GetFileName(engine)));

        Assert.Equal("ICSharpProgram", await RunAsync(service, "one", "Axis.Read()", path));
    }

    private static async Task<object?> RunAsync(RoslynScriptService service, string scriptId, string expression, string path)
    {
        var result = await service.ExecuteAsync(scriptId, Program($"return {expression};"), environment: Environment(path));
        Assert.DoesNotContain(result.Diagnostics, item => item.Severity == DiagnosticSeverity.Error);
        return result.ReturnValue;
    }

    private static RoslynScriptEnvironment Environment(string path) => new() { ReferencePaths = new[] { path } };

    private static string Program(string body) => $$"""
using System.Threading;
using System.Threading.Tasks;
using ScriptEngine;

public sealed class Demo : ICSharpProgram
{
    public async ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)
    {
        {{body}}
    }
}
""";

    private string Build(string directory, string name, string source, params string[] references)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, directory)).FullName, name + ".dll");
        var result = CSharpCompilation.Create(
            name,
            new[] { CSharpSyntaxTree.ParseText(source) },
            references.Append(typeof(object).Assembly.Location).Select(item => MetadataReference.CreateFromFile(item)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return path;
    }
}

/// <summary>主程序传给脚本的对象。</summary>
public sealed class HostContract
{
    public int Value => 7;
}
