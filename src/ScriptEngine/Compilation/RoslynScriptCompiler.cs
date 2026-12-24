using System.Diagnostics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using ScriptEngine.Debugging;
using ScriptEngine.Language;

namespace ScriptEngine.Compilation;

/// <summary>只负责 Roslyn 编译和入口契约验证；编译阶段不会加载脚本程序集。</summary>
internal sealed class RoslynScriptCompiler
{
    /// <summary>脚本程序集名称的开头，后面是修订标识。</summary>
    public const string AssemblyNamePrefix = "DynamicCSharpProgram_";

    private readonly BoundedCache<RoslynScriptCompilationResult> _completedCache;
    private readonly RoslynScriptAnalysisProvider _analysisProvider;
    private long _count;
    private long _failedCount;
    private long _cacheHits;
    private long _ticks;

    public RoslynScriptCompiler(RoslynScriptAnalysisProvider analysisProvider, int cacheCapacity)
    {
        _analysisProvider = analysisProvider ?? throw new ArgumentNullException(nameof(analysisProvider));
        _completedCache = new BoundedCache<RoslynScriptCompilationResult>(cacheCapacity);
    }

    /// <summary>异步编译脚本项目；给出调试目标时生成供调试器使用的产物。</summary>
    public async Task<RoslynScriptCompilationResult> CompileProjectAsync(
        IReadOnlyList<RoslynScriptSourceFile> files,
        ScriptEnvironmentSnapshot environment,
        ScriptDebugTarget? debug,
        bool optimize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var revision = environment.ComputeProjectRevision(files);
        if (debug is not null)
            revision = ScriptEnvironmentSnapshot.ComputeHash(
                revision + "\nSourceDirectory=" + debug.Session.GetSourceDirectory(debug.ScriptId)
                + string.Concat(debug.Breakpoints.Select(item => $"\nBreakpoint={item.Id}:{item.FileName}:{item.Line}")));
        if (optimize) revision = ScriptEnvironmentSnapshot.ComputeHash(revision + "\nOptimize");
        if (_completedCache.Get(revision) is { } cached)
        {
            Interlocked.Increment(ref _cacheHits);
            return cached;
        }

        var result = await Task.Run(
            () =>
            {
                var watch = Stopwatch.StartNew();
                var compiled = CompileCore(files, environment, revision, debug, optimize, cancellationToken);
                Interlocked.Add(ref _ticks, watch.Elapsed.Ticks);
                Interlocked.Increment(ref _count);
                if (!compiled.Success) Interlocked.Increment(ref _failedCount);
                return compiled;
            },
            cancellationToken).ConfigureAwait(false);
        return _completedCache.GetOrAdd(revision, () => result, out _);
    }

    /// <summary>服务创建以来的编译次数、耗时和缓存占用。</summary>
    public RoslynScriptCompilationStatistics GetStatistics() => new(
        Interlocked.Read(ref _count),
        Interlocked.Read(ref _failedCount),
        TimeSpan.FromTicks(Interlocked.Read(ref _ticks)),
        Interlocked.Read(ref _cacheHits),
        _completedCache.Count,
        _completedCache.Capacity);

    /// <summary>移除已经不再被任何脚本版本使用的编译缓存。</summary>
    /// <param name="revision">待移除的脚本修订。</param>
    public void RemoveCachedRevision(string revision)
    {
        _completedCache.Remove(revision);
        _analysisProvider.Remove(revision);
    }

    private RoslynScriptCompilationResult CompileCore(
        IReadOnlyList<RoslynScriptSourceFile> files,
        ScriptEnvironmentSnapshot environment,
        string revision,
        ScriptDebugTarget? debug,
        bool optimize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (files.All(file => string.IsNullOrWhiteSpace(file.Source)))
        {
            return new RoslynScriptCompilationResult(revision, null, new[]
            {
                new RoslynScriptDiagnostic(
                    "CS0000",
                    DiagnosticSeverity.Error,
                    "C# 源代码不能为空。",
                    0,
                    0,
                    SourceName: files[0].FileName,
                    Origin: RoslynScriptDiagnosticOrigin.UserSource)
            });
        }

        var assemblyName = AssemblyNamePrefix + revision.Substring(0, 16);
        var analysis = _analysisProvider.GetProject(files, environment, cancellationToken);
        var policyDiagnostics = RoslynScriptSecurityPolicyEvaluator.Evaluate(analysis, environment.SecurityPolicy, cancellationToken);
        if (policyDiagnostics.Any(item => item.Severity == DiagnosticSeverity.Error))
            return Failed(GetSourceDiagnostics());

        var entryValidation = FindEntryType(analysis.Compilation, cancellationToken);
        if (entryValidation.Diagnostic is not null)
        {
            var sourceDiagnostics = GetSourceDiagnostics();
            return Failed(sourceDiagnostics.Any(item => item.Severity == DiagnosticSeverity.Error)
                ? sourceDiagnostics
                : sourceDiagnostics.Append(entryValidation.Diagnostic));
        }

        var (compilation, embeddedTexts, hidesWarnings) = debug is null
            ? CreateGuardedCompilation(analysis, cancellationToken)
            : CreateDebugCompilation(analysis, assemblyName, debug, cancellationToken);
        if (optimize) compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(OptimizationLevel.Release));
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = compilation.Emit(
            peStream: pe,
            pdbStream: pdb,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb),
            embeddedTexts: embeddedTexts,
            cancellationToken: cancellationToken);
        // 生成时已经把整个脚本检查了一遍，没有问题就不再重复分析；有问题时到用户源码上取准确的位置。
        var emitDiagnostics = RoslynDiagnosticMapper.Map(emit.Diagnostics);
        var diagnostics = emit.Success && emitDiagnostics.Count == 0 && !hidesWarnings
            ? policyDiagnostics.ToArray()
            : GetSourceDiagnostics();
        if (!emit.Success)
            return Failed(diagnostics.Any(item => item.Severity == DiagnosticSeverity.Error)
                ? diagnostics
                : diagnostics.Concat(emitDiagnostics.Where(item => item.Severity == DiagnosticSeverity.Error)));

        var artifact = new RoslynScriptCompilationArtifact(
            revision,
            revision,
            assemblyName,
            entryValidation.EntryTypeName!,
            pe.ToArray(),
            pdb.ToArray(),
            environment.RuntimeReferences);
        return new RoslynScriptCompilationResult(revision, artifact, diagnostics);

        RoslynScriptDiagnostic[] GetSourceDiagnostics() =>
            analysis.GetDiagnostics(cancellationToken).Concat(policyDiagnostics).ToArray();

        RoslynScriptCompilationResult Failed(IEnumerable<RoslynScriptDiagnostic> items) => new(revision, null, items.ToArray());
    }

    /// <summary>从已通过检查的编译派生执行版本：循环体里加上取消判断，死循环也能停下来。</summary>
    private static (CSharpCompilation Compilation, IReadOnlyList<EmbeddedText>? EmbeddedTexts, bool HidesWarnings) CreateGuardedCompilation(
        RoslynScriptAnalysisSnapshot analysis,
        CancellationToken cancellationToken)
    {
        var compilation = analysis.Compilation;
        var hidesWarnings = false;
        foreach (var document in analysis.Documents)
        {
            if (LoopGuardedSource.Create(document.Tree, cancellationToken) is not { } guarded) continue;
            compilation = compilation.ReplaceSyntaxTree(document.Tree, guarded.Tree);
            hidesWarnings |= guarded.Source.HasEmptyLoop;
        }
        return (compilation, null, hidesWarnings);
    }

    /// <summary>
    /// 从已通过检查的编译派生调试版本：加上断点和循环的取消判断，位置仍对应用户源码；
    /// 用户源码换成磁盘绝对路径并嵌入 PDB，磁盘文件缺失时仍能看到源码。
    /// </summary>
    private static (CSharpCompilation Compilation, IReadOnlyList<EmbeddedText>? EmbeddedTexts, bool HidesWarnings) CreateDebugCompilation(
        RoslynScriptAnalysisSnapshot analysis,
        string assemblyName,
        ScriptDebugTarget debug,
        CancellationToken cancellationToken)
    {
        var compilation = analysis.Compilation;
        var embeddedTexts = new List<EmbeddedText>(analysis.Documents.Count);
        var hidesWarnings = false;
        foreach (var document in analysis.Documents)
        {
            var path = debug.Session.GetSourcePath(debug.ScriptId, document.FileName);
            var text = SourceText.From(document.Tree.GetText(cancellationToken).ToString(), Encoding.UTF8, SourceHashAlgorithm.Sha256);
            var instrumented = DebugInstrumentedSource.Create(document.Tree, path, debug.GetLines(document.FileName), cancellationToken);
            compilation = compilation.ReplaceSyntaxTree(document.Tree, instrumented.Tree);
            hidesWarnings |= instrumented.HasEmptyLoop;
            // 嵌入的是原始源码：PDB 里的校验和因此与磁盘上的副本一致。
            embeddedTexts.Add(EmbeddedText.FromSource(path, text));
        }
        return (compilation.WithAssemblyName(assemblyName), embeddedTexts, hidesWarnings);
    }

    private static EntryValidationResult FindEntryType(CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contract = compilation.GetTypeByMetadataName(typeof(ICSharpProgram).FullName!);
        if (contract is null)
        {
            return EntryValidationResult.Failed(new RoslynScriptDiagnostic(
                "SE0003",
                DiagnosticSeverity.Error,
                $"无法解析脚本入口契约 {typeof(ICSharpProgram).FullName}。",
                0,
                0,
                Origin: RoslynScriptDiagnosticOrigin.Infrastructure));
        }

        var candidates = EnumerateTypes(compilation.Assembly.GlobalNamespace)
            .Where(type => type.TypeKind == TypeKind.Class
                           && !type.IsAbstract
                           && type.AllInterfaces.Any(item => SymbolEqualityComparer.Default.Equals(item, contract)))
            .ToArray();
        // 泛型类没有具体类型参数，无法由引擎创建；作为另一个入口类的基类时不算入口。
        var creatable = candidates.Where(type => !IsGeneric(type)).ToArray();
        if (candidates.Length > 0 && creatable.Length == 0)
        {
            return EntryValidationResult.Failed(new RoslynScriptDiagnostic(
                "SE0004",
                DiagnosticSeverity.Error,
                $"脚本入口 {candidates[0].Name} 不能是泛型类，也不能写在泛型类里面。",
                0,
                0,
                Origin: RoslynScriptDiagnosticOrigin.Infrastructure));
        }
        candidates = creatable;
        if (candidates.Length != 1)
        {
            var message = candidates.Length == 0
                ? $"源代码必须包含一个实现 {nameof(ICSharpProgram)} 的非抽象类型。"
                : $"源代码只能包含一个实现 {nameof(ICSharpProgram)} 的非抽象类型。";
            return EntryValidationResult.Failed(new RoslynScriptDiagnostic(
                "SE0001",
                DiagnosticSeverity.Error,
                message,
                0,
                0,
                Origin: RoslynScriptDiagnosticOrigin.Infrastructure));
        }

        var entry = candidates[0];
        var hasPublicParameterlessConstructor = entry.InstanceConstructors.Any(constructor =>
            constructor.Parameters.Length == 0
            && constructor.DeclaredAccessibility == Accessibility.Public);
        if (!hasPublicParameterlessConstructor)
        {
            return EntryValidationResult.Failed(new RoslynScriptDiagnostic(
                "SE0002",
                DiagnosticSeverity.Error,
                "C# 程序必须具有公共无参数构造函数。",
                0,
                0,
                Origin: RoslynScriptDiagnosticOrigin.Infrastructure));
        }

        return EntryValidationResult.Succeeded(GetReflectionTypeName(entry));
    }

    private static bool IsGeneric(INamedTypeSymbol? type) => type is not null && (type.IsGenericType || IsGeneric(type.ContainingType));

    private static string GetReflectionTypeName(INamedTypeSymbol type)
    {
        if (type.ContainingType is { } outer) return GetReflectionTypeName(outer) + "+" + type.MetadataName;
        // 不用显示名称：命名空间是关键字时显示名称带 @，运行时的名称没有。
        var name = type.MetadataName;
        for (var item = type.ContainingNamespace; item is { IsGlobalNamespace: false }; item = item.ContainingNamespace)
            name = item.MetadataName + "." + name;
        return name;
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateTypes(INamespaceSymbol root)
    {
        foreach (var type in root.GetTypeMembers())
        {
            yield return type;
            foreach (var nested in EnumerateNestedTypes(type)) yield return nested;
        }
        foreach (var child in root.GetNamespaceMembers())
            foreach (var type in EnumerateTypes(child)) yield return type;
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateNestedTypes(INamedTypeSymbol root)
    {
        foreach (var type in root.GetTypeMembers())
        {
            yield return type;
            foreach (var nested in EnumerateNestedTypes(type)) yield return nested;
        }
    }

    private sealed record EntryValidationResult(string? EntryTypeName, RoslynScriptDiagnostic? Diagnostic)
    {
        public static EntryValidationResult Succeeded(string entryTypeName) => new(entryTypeName, null);
        public static EntryValidationResult Failed(RoslynScriptDiagnostic diagnostic) => new(null, diagnostic);
    }
}

/// <summary>创建编译器和语言服务共同使用的 Roslyn Compilation。</summary>
internal static class RoslynCompilationFactory
{
    public static CSharpParseOptions ParseOptions { get; } = new(
        LanguageVersion.Latest,
        kind: SourceCodeKind.Regular,
        documentationMode: DocumentationMode.Parse);

    public static SyntaxTree ParseUserSource(RoslynScriptSourceFile file, SyntaxTree? previousTree = null)
    {
        var source = file.Source ?? string.Empty;
        if (previousTree is null || !string.Equals(previousTree.FilePath, file.FileName, StringComparison.OrdinalIgnoreCase))
            return CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), ParseOptions, file.FileName);

        var previousText = previousTree.GetText();
        if (string.Equals(previousText.ToString(), source, StringComparison.Ordinal)) return previousTree;
        var prefix = 0;
        var sharedLength = Math.Min(previousText.Length, source.Length);
        while (prefix < sharedLength && previousText[prefix] == source[prefix]) prefix++;
        var suffix = 0;
        while (suffix < sharedLength - prefix
               && previousText[previousText.Length - suffix - 1] == source[source.Length - suffix - 1])
            suffix++;
        var changedText = previousText.WithChanges(new TextChange(
            new TextSpan(prefix, previousText.Length - prefix - suffix),
            source.Substring(prefix, source.Length - prefix - suffix)));
        return previousTree.WithChangedText(changedText);
    }

    public static CSharpCompilation Create(
        IReadOnlyList<SyntaxTree> userTrees,
        ScriptEnvironmentSnapshot environment,
        string assemblyName)
    {
        var importsSource = string.Join(
            Environment.NewLine,
            environment.Imports.Select(item => $"global using {item};"));
        var importsTree = CSharpSyntaxTree.ParseText(
            SourceText.From(importsSource, Encoding.UTF8),
            ParseOptions,
            "ScriptEngine.Imports.g.cs");
        var options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            // 优化后的代码报不准出错的语句。脚本以流程逻辑为主，用准确的行号换循环计算的速度；
            // 全局可以用 RoslynScriptSettings.OptimizeCode 打开优化；单个脚本可以自己写 [assembly: Debuggable(false, false)]。
            optimizationLevel: OptimizationLevel.Debug,
            nullableContextOptions: NullableContextOptions.Enable,
            deterministic: true,
            allowUnsafe: false,
            specificDiagnosticOptions: new Dictionary<string, ReportDiagnostic>
            {
                ["CS1998"] = ReportDiagnostic.Suppress
            });
        var compilation = CSharpCompilation.Create(
            assemblyName,
            new[] { importsTree }.Concat(userTrees),
            environment.MetadataReferences,
            options);
        return NetFrameworkCompatibilitySource.AddMissingTypes(compilation, ParseOptions);
    }
}

/// <summary>统一把 Roslyn 诊断映射为可跨 UI 使用的数据。</summary>
internal static class RoslynDiagnosticMapper
{
    public static IReadOnlyList<RoslynScriptDiagnostic> Map(IEnumerable<Diagnostic> diagnostics) => diagnostics
        .Where(item => item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
        .Select(item =>
        {
            var span = item.Location.IsInSource ? item.Location.SourceSpan : default;
            var lineSpan = item.Location.IsInSource ? item.Location.GetLineSpan().StartLinePosition : default;
            var sourceName = item.Location.IsInSource ? item.Location.SourceTree?.FilePath : null;
            var origin = !item.Location.IsInSource
                ? RoslynScriptDiagnosticOrigin.Infrastructure
                : sourceName?.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) == true
                    ? RoslynScriptDiagnosticOrigin.GeneratedSource
                    : RoslynScriptDiagnosticOrigin.UserSource;
            return new RoslynScriptDiagnostic(
                item.Id,
                item.Severity,
                item.GetMessage(),
                span.Start,
                span.Length,
                item.Location.IsInSource ? lineSpan.Line + 1 : 0,
                item.Location.IsInSource ? lineSpan.Character + 1 : 0,
                sourceName,
                origin);
        })
        .ToArray();
}
