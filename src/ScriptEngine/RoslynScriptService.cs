using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ScriptEngine.Compilation;
using ScriptEngine.Debugging;
using ScriptEngine.Language;
using ScriptEngine.Runtime;

namespace ScriptEngine;

/// <summary>
/// 独立 C# 脚本中间件门面，统一提供编译、热版本执行、诊断、补全和分类能力。
/// 编译阶段不会加载程序集；同一脚本修订会保持热加载，修订变化时再替换旧版本。
/// </summary>
public sealed class RoslynScriptService : IDisposable
{
    private readonly RoslynScriptEnvironment _defaultEnvironment = new();
    private readonly RoslynScriptAnalysisProvider _analysisProvider;
    private readonly RoslynScriptCompiler _compiler;
    private readonly RoslynScriptLanguageService _languageService;
    private readonly RoslynScriptEditingService _editingService = new();
    private readonly ScriptRuntimeRegistry _runtimeRegistry;
    private readonly ConditionalWeakTable<RoslynScriptEnvironment, StableEnvironmentSnapshotCache> _stableSnapshots = new();
    private readonly TimeSpan _loopStopDelay;
    private bool _disposed;

    /// <summary>进程内共享的默认脚本服务，适合标准节点处理器复用热点脚本。</summary>
    public static RoslynScriptService Shared { get; } = new();

    /// <summary>初始化脚本服务并关联有界分析缓存与旧修订清理。</summary>
    /// <param name="options">缓存容量配置；为 null 时采用适合桌面编辑器的默认值。</param>
    public RoslynScriptService(RoslynScriptServiceOptions? options = null)
    {
        var effectiveOptions = options ?? new RoslynScriptServiceOptions();
        _analysisProvider = new RoslynScriptAnalysisProvider(effectiveOptions.AnalysisCacheCapacity);
        _compiler = new RoslynScriptCompiler(_analysisProvider, effectiveOptions.CompilationCacheCapacity);
        _languageService = new RoslynScriptLanguageService(_analysisProvider);
        _runtimeRegistry = new ScriptRuntimeRegistry(effectiveOptions.RuntimeSlotCapacity);
        _runtimeRegistry.RevisionUnloaded += _compiler.RemoveCachedRevision;
        _loopStopDelay = effectiveOptions.LoopStopDelay;
    }

    private static readonly Lazy<Task> WarmUpTask = new(() => Task.Run(WarmUpCoreAsync));

    /// <summary>
    /// 在后台提前加载编译器和平台引用，每个进程只做一次。进程里第一次编译或补全要 1 到 2 秒，
    /// 宿主启动后调用一次，之后打开编辑器和第一次运行脚本就不用等。
    /// </summary>
    public static Task WarmUpAsync() => WarmUpTask.Value;

    private static async Task WarmUpCoreAsync()
    {
        const string source = """
            public sealed class WarmUp : ScriptEngine.ICSharpProgram
            {
                public async ValueTask<object?> ExecuteAsync(ScriptEngine.CSharpProgramContext context, CancellationToken cancellationToken)
                {
                    var values = new List<int> { 1 };
                    foreach (var value in values) await Task.Delay(value, cancellationToken);
                    return values.Count;
                }
            }
            """;
        using var service = new RoslynScriptService();
        await service.CompileProgramAsync(source).ConfigureAwait(false);
        service.GetSyntacticHighlightSpans(source);
        service.GetFoldingSpans(source);
        GetFormattingChanges(source);
        await service.GetHighlightSpansAsync(source).ConfigureAwait(false);
        await service.GetDiagnosticsAsync(source).ConfigureAwait(false);
        await service.GetCompletionsAsync(source, source.IndexOf("values.Count", StringComparison.Ordinal) + 3).ConfigureAwait(false);
        await service.GetCompletionsAsync(source, source.IndexOf("values.Count", StringComparison.Ordinal) + 7).ConfigureAwait(false);
    }

    /// <summary>同步获取源码诊断；UI 应优先使用 <see cref="GetDiagnosticsAsync"/>。</summary>
    public IReadOnlyList<RoslynScriptDiagnostic> GetDiagnostics(
        string? source,
        RoslynScriptEnvironment? environment = null)
    {
        ThrowIfDisposed();
        try
        {
            return _languageService.GetDiagnostics(
                source,
                CreateSnapshot(environment),
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new[] { CreateEnvironmentDiagnostic(exception) };
        }
    }

    /// <summary>异步获取源码诊断，避免阻塞桌面 UI。</summary>
    public async Task<IReadOnlyList<RoslynScriptDiagnostic>> GetDiagnosticsAsync(
        string? source,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            // 首次环境快照可能需要读取平台和外部程序集元数据，必须与诊断本身一起移出 UI 线程。
            var snapshot = await Task.Run(
                () => CreateSnapshot(environment),
                cancellationToken).ConfigureAwait(false);
            return await _languageService.GetDiagnosticsAsync(source, snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new[] { CreateEnvironmentDiagnostic(exception) };
        }
    }

    /// <summary>异步获取多文件脚本项目的联合诊断。</summary>
    public async Task<IReadOnlyList<RoslynScriptDiagnostic>> GetProjectDiagnosticsAsync(
        RoslynScriptProject project,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (project is null) throw new ArgumentNullException(nameof(project));
        try
        {
            var files = project.GetValidatedFiles();
            var snapshot = await Task.Run(() => CreateSnapshot(environment), cancellationToken).ConfigureAwait(false);
            return await Task.Run(
                () => _languageService.GetProjectDiagnostics(files, snapshot, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new[] { CreateEnvironmentDiagnostic(exception) };
        }
    }

    /// <summary>执行完整 Emit，但不加载程序集；适合编辑器“编译”按钮调用。</summary>
    public IReadOnlyList<RoslynScriptDiagnostic> CompileProgram(
        string source,
        RoslynScriptEnvironment? environment = null) =>
        CompileProgramAsync(source, environment).GetAwaiter().GetResult().Diagnostics;

    /// <summary>异步编译完整 C# 程序，成功时返回可执行产物。</summary>
    public Task<RoslynScriptCompilationResult> CompileProgramAsync(
        string source,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return CompileFilesAsync(SingleFile(source), environment, null, cancellationToken);
    }

    /// <summary>异步编译多文件 C# 脚本项目，成功时返回统一可执行产物。</summary>
    public Task<RoslynScriptCompilationResult> CompileProjectAsync(
        RoslynScriptProject project,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (project is null) throw new ArgumentNullException(nameof(project));
        return CompileFilesAsync(project.GetValidatedFiles(), environment, null, cancellationToken);
    }

    /// <summary>按稳定脚本标识编译并执行多文件项目。</summary>
    public Task<RoslynScriptExecutionResult> ExecuteProjectAsync(
        string scriptId,
        RoslynScriptProject project,
        object? hostContext = null,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scriptId)) throw new ArgumentException("脚本标识不能为空。", nameof(scriptId));
        ThrowIfDisposed();
        if (project is null) throw new ArgumentNullException(nameof(project));
        return ExecuteFilesAsync(scriptId, project.GetValidatedFiles(), hostContext, environment, cancellationToken);
    }

    /// <summary>
    /// 执行匿名脚本。匿名脚本按修订缓存，无法表达“同一逻辑脚本被新版本替换”；
    /// 工作流节点应使用包含稳定脚本标识的重载。
    /// </summary>
    public Task<RoslynScriptExecutionResult> ExecuteAsync(
        string source,
        object? hostContext = null,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default) =>
        ExecuteFilesAsync(null, SingleFile(source), hostContext, environment, cancellationToken);

    /// <summary>按稳定脚本标识执行程序；修订变化时会原子替换旧热版本。</summary>
    public Task<RoslynScriptExecutionResult> ExecuteAsync(
        string scriptId,
        string source,
        object? hostContext = null,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scriptId)) throw new ArgumentException("脚本标识不能为空。", nameof(scriptId));
        return ExecuteFilesAsync(scriptId, SingleFile(source), hostContext, environment, cancellationToken);
    }

    /// <summary>移除指定脚本的当前热版本；活动执行结束后再完成卸载。</summary>
    public void RemoveProgram(string scriptId)
    {
        ThrowIfDisposed();
        _runtimeRegistry.Remove(scriptId);
    }

    /// <summary>异步获取指定光标位置的语义补全项。</summary>
    public async Task<IReadOnlyList<RoslynScriptCompletionItem>> GetCompletionsAsync(
        string source,
        int caretIndex,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var effectiveEnvironment = environment ?? _defaultEnvironment;
        try
        {
            var snapshot = await Task.Run(() => CreateSnapshot(effectiveEnvironment), cancellationToken).ConfigureAwait(false);
            return await _languageService.GetCompletionsAsync(
                source,
                caretIndex,
                snapshot,
                effectiveEnvironment.ContextItems,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"脚本补全分析失败：{exception}");
            return Array.Empty<RoslynScriptCompletionItem>();
        }
    }

    /// <summary>获取当前 Roslyn 分析快照缓存的命中和容量统计。</summary>
    public RoslynScriptCacheStatistics GetCacheStatistics()
    {
        ThrowIfDisposed();
        return _analysisProvider.GetStatistics();
    }

    /// <summary>异步获取光标所在调用的方法签名和活动参数。</summary>
    public async Task<RoslynScriptSignatureHelp?> GetSignatureHelpAsync(
        string source,
        int caretIndex,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            var snapshot = await Task.Run(() => CreateSnapshot(environment), cancellationToken).ConfigureAwait(false);
            return await _languageService.GetSignatureHelpAsync(
                source ?? string.Empty,
                caretIndex,
                snapshot,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"脚本签名分析失败：{exception}");
            return null;
        }
    }

    /// <summary>异步获取指定源码位置的符号签名和 XML 文档摘要。</summary>
    public async Task<RoslynScriptQuickInfo?> GetQuickInfoAsync(
        string source,
        int position,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            var snapshot = await Task.Run(() => CreateSnapshot(environment), cancellationToken).ConfigureAwait(false);
            return await _languageService.GetQuickInfoAsync(
                source ?? string.Empty,
                position,
                snapshot,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"脚本快速信息分析失败：{exception}");
            return null;
        }
    }

    /// <summary>异步查找指定位置的变量、方法或类型在当前文件里的全部出现位置；只有一处时为空。</summary>
    public async Task<IReadOnlyList<RoslynScriptTextSpan>> GetOccurrencesAsync(
        string source,
        int position,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            var snapshot = await Task.Run(() => CreateSnapshot(environment), cancellationToken).ConfigureAwait(false);
            return await _languageService.GetOccurrencesAsync(source ?? string.Empty, position, snapshot, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"脚本同名位置查找失败：{exception}");
            return Array.Empty<RoslynScriptTextSpan>();
        }
    }

    /// <summary>异步定位指定位置符号的源码或元数据定义。</summary>
    public async Task<RoslynScriptDefinitionLocation?> GetDefinitionAsync(
        string source,
        int position,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            var snapshot = await Task.Run(() => CreateSnapshot(environment), cancellationToken).ConfigureAwait(false);
            return await _languageService.GetDefinitionAsync(
                source ?? string.Empty,
                position,
                snapshot,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"脚本定义定位失败：{exception}");
            return null;
        }
    }

    /// <summary>根据 Roslyn 诊断生成无需 Workspaces 依赖的安全文本修复；类型缺少 using 时在环境的全部引用里查找命名空间。</summary>
    public IReadOnlyList<RoslynScriptCodeAction> GetCodeActions(
        string source,
        RoslynScriptDiagnostic diagnostic,
        RoslynScriptEnvironment? environment = null)
    {
        ThrowIfDisposed();
        if (diagnostic is null) throw new ArgumentNullException(nameof(diagnostic));
        return _editingService.GetCodeActions(source ?? string.Empty, diagnostic, FindNamespaces);

        IReadOnlyList<string> FindNamespaces(string typeName)
        {
            try
            {
                return ReferencedTypeIndex.FindNamespaces(CreateSnapshot(environment), typeName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or BadImageFormatException or InvalidOperationException)
            {
                // 引用本身有问题时诊断列表已经给出原因，这里只是没有可用的修复。
                return Array.Empty<string>();
            }
        }
    }

    /// <summary>
    /// 脚本最近一次运行的错误，位置换算到给定源码上，可以直接交给编辑器显示和跳转。
    /// 之后运行成功、脚本被移除，或出错的那一行已经改动时返回 null。
    /// </summary>
    /// <param name="scriptId">执行时使用的脚本标识。</param>
    /// <param name="source">编辑器里的当前源码。</param>
    public RoslynScriptDiagnostic? GetLastRuntimeError(string scriptId, string source)
    {
        ThrowIfDisposed();
        if (scriptId is null) throw new ArgumentNullException(nameof(scriptId));
        return _runtimeRegistry.GetLastError(scriptId)?.ToDiagnostic(source ?? string.Empty);
    }

    /// <summary>将代码修复应用到对应源码快照。</summary>
    public static string ApplyCodeAction(string source, RoslynScriptCodeAction action)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (action is null) throw new ArgumentNullException(nameof(action));
        if (action.Start < 0 || action.Length < 0 || action.Start + action.Length > source.Length)
            throw new ArgumentOutOfRangeException(nameof(action), "代码修复范围超出源码边界。");
        return source.Substring(0, action.Start) + action.Replacement + source.Substring(action.Start + action.Length);
    }

    /// <summary>异步获取多文件项目中活动文件的跨文件语义补全。</summary>
    public async Task<IReadOnlyList<RoslynScriptCompletionItem>> GetProjectCompletionsAsync(
        RoslynScriptProject project,
        string activeFileName,
        int caretIndex,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (project is null) throw new ArgumentNullException(nameof(project));
        var files = project.GetValidatedFiles();
        var effectiveEnvironment = environment ?? _defaultEnvironment;
        try
        {
            var snapshot = await Task.Run(() => CreateSnapshot(effectiveEnvironment), cancellationToken).ConfigureAwait(false);
            return await _languageService.GetProjectCompletionsAsync(
                files,
                activeFileName,
                caretIndex,
                snapshot,
                effectiveEnvironment.ContextItems,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"多文件脚本补全失败：{exception}");
            return Array.Empty<RoslynScriptCompletionItem>();
        }
    }

    /// <summary>异步定位多文件项目中活动文件符号的跨文件定义。</summary>
    public async Task<RoslynScriptDefinitionLocation?> GetProjectDefinitionAsync(
        RoslynScriptProject project,
        string activeFileName,
        int position,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (project is null) throw new ArgumentNullException(nameof(project));
        var files = project.GetValidatedFiles();
        try
        {
            var snapshot = await Task.Run(() => CreateSnapshot(environment), cancellationToken).ConfigureAwait(false);
            return await _languageService.GetProjectDefinitionAsync(
                files,
                activeFileName,
                position,
                snapshot,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"多文件脚本定义定位失败：{exception}");
            return null;
        }
    }

    /// <summary>
    /// 获取不依赖程序集元数据的即时语法高亮。该调用适合在 UI 线程首次显示时执行，
    /// 完整的类型、方法和属性颜色仍由 <see cref="GetHighlightSpansAsync"/> 在后台补充。
    /// </summary>
    public IReadOnlyList<RoslynScriptHighlightSpan> GetSyntacticHighlightSpans(
        string source,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _languageService.GetSyntacticHighlightSpans(source, cancellationToken);
    }

    /// <summary>异步计算源码的完整语义高亮区间。</summary>
    public async Task<IReadOnlyList<RoslynScriptHighlightSpan>> GetHighlightSpansAsync(
        string source,
        RoslynScriptEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            // 首次环境快照可能需要读取平台元数据；连同语义分析一起移出 UI 线程。
            var snapshot = await Task.Run(
                () => CreateSnapshot(environment),
                cancellationToken).ConfigureAwait(false);
            return await _languageService.GetHighlightSpansAsync(
                source,
                snapshot,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"脚本高亮分析失败：{exception}");
            return Array.Empty<RoslynScriptHighlightSpan>();
        }
    }

    /// <summary>同步计算类、成员、语句块和 region 的可折叠行区间。</summary>
    public IReadOnlyList<RoslynScriptFoldingSpan> GetFoldingSpans(
        string? source,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _editingService.GetFoldingSpans(source, cancellationToken);
    }

    /// <summary>计算光标所在行应使用的智能缩进列数。</summary>
    /// <param name="source">包含光标所在行的当前完整源码。</param>
    /// <param name="caretIndex">光标字符索引。</param>
    /// <param name="indentSize">一个缩进层级包含的列数。</param>
    /// <returns>当前行从第零列开始计算的目标缩进列数。</returns>
    public int GetIndentation(string? source, int caretIndex, int indentSize = 4)
    {
        ThrowIfDisposed();
        return _editingService.GetIndentation(source, caretIndex, indentSize);
    }

    /// <summary>按 Visual Studio 默认风格整理缩进和空格需要的修改；不增删换行，有语法错误时为空。</summary>
    /// <param name="source">完整源码。</param>
    /// <param name="indentSize">一级缩进的空格数。</param>
    /// <returns>按位置排列、互不重叠的修改；已经整齐时为空。</returns>
    public static IReadOnlyList<RoslynScriptTextChange> GetFormattingChanges(string? source, int indentSize = 4) =>
        ScriptSourceFormatter.GetChanges(source ?? string.Empty, indentSize);

    /// <summary>读取源码中的 using 项；普通、static、别名和 global using 均会保留语义。</summary>
    public static IReadOnlyList<string> GetUsings(string? source) =>
        CSharpSyntaxTree.ParseText(source ?? string.Empty)
            .GetCompilationUnitRoot()
            .Usings
            .Select(FormatUsingEntry)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>替换源码的 using 区域，不重新格式化用户正文。</summary>
    public static string SetUsings(string? source, IEnumerable<string> namespaces)
    {
        var root = CSharpSyntaxTree.ParseText(source ?? string.Empty).GetCompilationUnitRoot();
        var directives = namespaces
            .Select(item => item?.Trim() ?? string.Empty)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(item => item.StartsWith("global ", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(item => item, StringComparer.Ordinal)
            .Select(ParseUsingEntry)
            .Select(item => item.WithTrailingTrivia(SyntaxFactory.EndOfLine(Environment.NewLine)))
            .ToArray();
        return root.WithUsings(SyntaxFactory.List(directives)).ToFullString();
    }

    /// <summary>点某一行下断点时实际停下的行：空行、花括号等处移到后面第一条语句；这里没有可停的语句时返回 null。</summary>
    /// <param name="source">单个文件的源码。</param>
    /// <param name="line">从 1 开始的行号。</param>
    public static int? GetBreakpointLine(string source, int line) =>
        DebugInstrumentedSource.GetBreakpointLine(CSharpSyntaxTree.ParseText(source ?? string.Empty, RoslynCompilationFactory.ParseOptions), line);

    /// <summary>计算当前补全单词的起始字符位置。</summary>
    public static int GetCompletionStart(string source, int caretIndex)
    {
        var index = Clamp(caretIndex, 0, source.Length);
        while (index > 0 && (char.IsLetterOrDigit(source[index - 1]) || source[index - 1] == '_')) index--;
        return index;
    }

    /// <summary>释放所有当前热脚本版本。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runtimeRegistry.RevisionUnloaded -= _compiler.RemoveCachedRevision;
        _runtimeRegistry.Dispose();
        _analysisProvider.Clear();
    }

    private static IReadOnlyList<RoslynScriptSourceFile> SingleFile(string? source) =>
        new[] { new RoslynScriptSourceFile("Program.cs", source ?? string.Empty) };

    private async Task<RoslynScriptCompilationResult> CompileFilesAsync(
        IReadOnlyList<RoslynScriptSourceFile> files,
        RoslynScriptEnvironment? environment,
        ScriptDebugTarget? debug,
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = CreateSnapshot(environment);
            return await _compiler.CompileProjectAsync(files, snapshot, debug, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new RoslynScriptCompilationResult(
                ComputeSourceHash(files),
                null,
                new[] { CreateEnvironmentDiagnostic(exception) });
        }
    }

    private static string ComputeSourceHash(IReadOnlyList<RoslynScriptSourceFile> files) =>
        ScriptEnvironmentSnapshot.ComputeHash(string.Join("\n", files.Select(file => file.FileName + "\n" + file.Source)));

    /// <summary>编译并执行；脚本标识为空表示匿名脚本，按修订占用运行槽。</summary>
    private async Task<RoslynScriptExecutionResult> ExecuteFilesAsync(
        string? scriptId,
        IReadOnlyList<RoslynScriptSourceFile> files,
        object? hostContext,
        RoslynScriptEnvironment? environment,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        environment ??= _defaultEnvironment;
        var debug = RoslynScriptDebugging.GetTarget(scriptId, files);
        var compilation = await CompileFilesAsync(files, environment, debug, cancellationToken).ConfigureAwait(false);
        if (!compilation.Success || compilation.Artifact is null)
            return new RoslynScriptExecutionResult(null, compilation.Diagnostics, compilation.Revision);

        var published = debug?.Session.Publish(debug.ScriptId, files, compilation.Artifact);
        var diagnostics = published?.Warning is { } warning
            ? compilation.Diagnostics.Append(warning).ToArray()
            : compilation.Diagnostics;
        using var lease = _runtimeRegistry.Acquire(
            scriptId ?? "anonymous:" + compilation.Revision,
            compilation.Artifact,
            published?.ModulePath);
        var program = lease.CreateProgram();
        var context = new CSharpProgramContext(
            hostContext,
            environment.Services,
            environment.Output ?? TextWriter.Null);
        using var loopGuard = ScriptLoopGuard.Enter(cancellationToken, _loopStopDelay);
        try
        {
            var value = await program.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
            if (scriptId is not null) _runtimeRegistry.SetLastError(scriptId, null);
            if (debug is not null && RoslynScriptDebugging.GetSuspendedWarning(debug) is { } suspended)
                diagnostics = diagnostics.Append(suspended).ToArray();
            return new RoslynScriptExecutionResult(value, diagnostics, compilation.Revision);
        }
        catch (Exception exception) when (exception is not OperationCanceledException or ScriptLoopStoppedException
                                             || !cancellationToken.IsCancellationRequested)
        {
            var location = RoslynScriptErrorLocation.Capture(
                exception, program.GetType().Assembly, compilation.Artifact.PdbBytes, files, debug);
            if (scriptId is not null)
                _runtimeRegistry.SetLastError(scriptId, location is null ? null : new ScriptRuntimeError(exception, location, files));
            throw;
        }
    }

    private ScriptEnvironmentSnapshot CreateSnapshot(RoslynScriptEnvironment? environment)
    {
        var effectiveEnvironment = environment ?? _defaultEnvironment;
        if (effectiveEnvironment.ReferencePaths.Count > 0)
        {
            // 外部 DLL 可能在进程运行期间被原位替换，每次检查文件指纹才能及时生成新 Revision。
            return ScriptEnvironmentSnapshot.Create(effectiveEnvironment);
        }

        // 不含可替换外部 DLL 的环境在对象生命周期内视为不可变，复用快照可让热点脚本跳过
        // 平台引用枚举、路径归一化和程序集元数据读取。弱表不会延长临时编辑环境的生命周期。
        return _stableSnapshots.GetValue(
            effectiveEnvironment,
            static _ => new StableEnvironmentSnapshotCache()).GetOrCreate(effectiveEnvironment);
    }

    /// <summary>
    /// 缓存不含外部 DLL 路径的环境快照，同时逐项检查 IReadOnlyList 内容，
    /// 防止调用方把可变 List 赋给 init 属性后修改列表而误用旧快照。
    /// </summary>
    private sealed class StableEnvironmentSnapshotCache
    {
        private readonly object _gate = new();
        private string[]? _imports;
        private System.Reflection.Assembly[]? _references;
        private string[]? _deniedNamespaces;
        private string[]? _deniedSymbols;
        private bool _resolveReferenceDependencies;
        private bool _validateReferenceArchitecture;
        private ScriptEnvironmentSnapshot? _snapshot;

        public ScriptEnvironmentSnapshot GetOrCreate(RoslynScriptEnvironment environment)
        {
            lock (_gate)
            {
                if (_snapshot is not null && Matches(environment)) return _snapshot;
                var snapshot = ScriptEnvironmentSnapshot.Create(environment);
                _imports = environment.Imports.ToArray();
                _references = environment.References.ToArray();
                _deniedNamespaces = environment.SecurityPolicy.DeniedNamespacePrefixes.ToArray();
                _deniedSymbols = environment.SecurityPolicy.DeniedSymbolPrefixes.ToArray();
                _resolveReferenceDependencies = environment.ResolveReferenceDependencies;
                _validateReferenceArchitecture = environment.ValidateReferenceArchitecture;
                _snapshot = snapshot;
                return snapshot;
            }
        }

        private bool Matches(RoslynScriptEnvironment environment)
        {
            if (_imports is null || _references is null || _deniedNamespaces is null || _deniedSymbols is null
                || _imports.Length != environment.Imports.Count
                || _references.Length != environment.References.Count
                || _deniedNamespaces.Length != environment.SecurityPolicy.DeniedNamespacePrefixes.Count
                || _deniedSymbols.Length != environment.SecurityPolicy.DeniedSymbolPrefixes.Count
                || _resolveReferenceDependencies != environment.ResolveReferenceDependencies
                || _validateReferenceArchitecture != environment.ValidateReferenceArchitecture)
                return false;
            for (var index = 0; index < _imports.Length; index++)
                if (!string.Equals(_imports[index], environment.Imports[index], StringComparison.Ordinal))
                    return false;
            for (var index = 0; index < _references.Length; index++)
                if (!ReferenceEquals(_references[index], environment.References[index]))
                    return false;
            for (var index = 0; index < _deniedNamespaces.Length; index++)
                if (!string.Equals(_deniedNamespaces[index], environment.SecurityPolicy.DeniedNamespacePrefixes[index], StringComparison.Ordinal))
                    return false;
            for (var index = 0; index < _deniedSymbols.Length; index++)
                if (!string.Equals(_deniedSymbols[index], environment.SecurityPolicy.DeniedSymbolPrefixes[index], StringComparison.Ordinal))
                    return false;
            return true;
        }
    }

    private static RoslynScriptDiagnostic CreateEnvironmentDiagnostic(Exception exception) => new(
        "SE1001",
        DiagnosticSeverity.Error,
        exception.Message,
        0,
        0,
        Origin: RoslynScriptDiagnosticOrigin.Infrastructure);

    private static string FormatUsingEntry(UsingDirectiveSyntax item)
    {
        var prefix = item.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) ? "global " : string.Empty;
        if (item.Alias is not null) return prefix + item.Alias.Name + " = " + item.Name;
        if (item.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)) return prefix + "static " + item.Name;
        return prefix + item.Name;
    }

    private static UsingDirectiveSyntax ParseUsingEntry(string entry)
    {
        var text = entry.Trim();
        string source;
        if (text.StartsWith("global using ", StringComparison.Ordinal))
            source = text.EndsWith(";", StringComparison.Ordinal) ? text : text + ";";
        else if (text.StartsWith("global ", StringComparison.Ordinal))
            source = "global using " + text.Substring("global ".Length) + ";";
        else if (text.StartsWith("using ", StringComparison.Ordinal))
            source = text.EndsWith(";", StringComparison.Ordinal) ? text : text + ";";
        else
            source = "using " + text.TrimEnd(';') + ";";
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        if (root.Usings.Count != 1 || root.ContainsDiagnostics)
            throw new FormatException($"无效的 using 项：{entry}");
        return root.Usings[0].WithoutTrivia();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RoslynScriptService));
    }

    private static int Clamp(int value, int minimum, int maximum) =>
        value < minimum ? minimum : value > maximum ? maximum : value;
}
