using System.Reflection;
using System.Runtime.ExceptionServices;
#if !NETFRAMEWORK
using System.Runtime.Loader;
#endif
using ScriptEngine.Compilation;
using ScriptEngine.Debugging;

namespace ScriptEngine.Runtime;

/// <summary>
/// 按稳定脚本标识保存当前热版本；脚本修订变化时原子替换，旧版本在活动执行归零后卸载。
/// </summary>
internal sealed class ScriptRuntimeRegistry : IDisposable
{
    private readonly BoundedCache<ScriptRuntimeSlot> _slots;
    private bool _disposed;

    public ScriptRuntimeRegistry(int capacity) => _slots = new BoundedCache<ScriptRuntimeSlot>(capacity);

    /// <summary>脚本版本完成卸载时发生，供编译缓存同步移除旧产物。</summary>
    public event Action<string>? RevisionUnloaded;

    /// <summary>获取指定脚本和修订的运行租约；给出模块路径时从磁盘加载，供调试器查找符号。</summary>
    public ScriptExecutionLease Acquire(string scriptId, RoslynScriptCompilationArtifact artifact, string? modulePath = null)
    {
        if (string.IsNullOrWhiteSpace(scriptId)) throw new ArgumentException("脚本标识不能为空。", nameof(scriptId));
        while (true)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ScriptRuntimeRegistry));
            var slot = _slots.GetOrAdd(scriptId, () => new ScriptRuntimeSlot(scriptId, OnRevisionUnloaded), out var removed);
            foreach (var item in removed) item.RetireAll();
            // 取到后又被别的线程移除的运行槽不能再用，否则载入的版本不会卸载。
            if (slot.Acquire(artifact, modulePath) is { } lease) return lease;
        }
    }

    /// <summary>记录脚本最近一次运行的错误；运行成功时传 null 清除。</summary>
    public void SetLastError(string scriptId, ScriptRuntimeError? error)
    {
        if (_slots.Get(scriptId) is { } slot) slot.LastError = error;
    }

    /// <summary>脚本最近一次运行的错误；没有出错或脚本已移除时为 null。</summary>
    public ScriptRuntimeError? GetLastError(string scriptId) =>
        _slots.Get(scriptId)?.LastError;

    /// <summary>移除一个脚本的当前热版本；活动执行完成后再实际卸载。</summary>
    public void Remove(string scriptId)
    {
        if (_slots.Remove(scriptId) is { } slot) slot.RetireAll();
    }

    /// <summary>释放全部脚本运行槽。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var slot in _slots.Clear()) slot.RetireAll(force: true);
    }

    private void OnRevisionUnloaded(string revision) => RevisionUnloaded?.Invoke(revision);
}

/// <summary>单个逻辑脚本的当前版本和等待卸载版本。</summary>
internal sealed class ScriptRuntimeSlot
{
    private readonly object _gate = new();
    private readonly string _scriptId;
    private readonly Action<string> _revisionUnloaded;
    private readonly List<LoadedScriptRevision> _retired = new();
    private LoadedScriptRevision? _current;
    private bool _closed;
    private volatile ScriptRuntimeError? _lastError;

    public ScriptRuntimeSlot(string scriptId, Action<string> revisionUnloaded)
    {
        _scriptId = scriptId;
        _revisionUnloaded = revisionUnloaded;
    }

    /// <summary>最近一次运行的错误，与运行槽同生命周期。</summary>
    public ScriptRuntimeError? LastError
    {
        get => _lastError;
        set => _lastError = value;
    }

    /// <summary>取得运行租约；运行槽已经移除时返回 null。</summary>
    public ScriptExecutionLease? Acquire(RoslynScriptCompilationArtifact artifact, string? modulePath)
    {
        List<LoadedScriptRevision>? unload = null;
        LoadedScriptRevision selected;
        lock (_gate)
        {
            if (_closed) return null;
            if (_current is not null && string.Equals(_current.Revision, artifact.Revision, StringComparison.Ordinal))
            {
                selected = _current;
            }
            else
            {
                // 先完整加载候选版本，加载失败时不会破坏仍可运行的当前版本。
                var candidate = LoadedScriptRevision.Load(artifact, modulePath);
                var previous = _current;
                _current = candidate;
                selected = candidate;
                if (previous is not null)
                {
                    previous.Retired = true;
                    _retired.Add(previous);
                }
                unload = CollectUnloadableLocked();
            }
            selected.ActiveRuns++;
        }
        Unload(unload);
        return new ScriptExecutionLease(selected, Release);
    }

    /// <summary>停用运行槽，活动执行结束后卸载全部版本。</summary>
    public void RetireAll(bool force = false)
    {
        List<LoadedScriptRevision> unload;
        lock (_gate)
        {
            _closed = true;
            if (_current is not null)
            {
                _current.Retired = true;
                _retired.Add(_current);
                _current = null;
            }
            unload = force ? _retired.ToList() : CollectUnloadableLocked();
            if (force) _retired.Clear();
        }
        Unload(unload);
    }

    private void Release(LoadedScriptRevision revision)
    {
        List<LoadedScriptRevision>? unload;
        lock (_gate)
        {
            if (revision.ActiveRuns <= 0)
                throw new InvalidOperationException($"脚本 {_scriptId}/{revision.Revision} 的运行租约计数无效。");
            revision.ActiveRuns--;
            unload = CollectUnloadableLocked();
        }
        Unload(unload);
    }

    private List<LoadedScriptRevision> CollectUnloadableLocked()
    {
        var result = _retired.Where(item => item.Retired && item.ActiveRuns == 0).ToList();
        foreach (var item in result) _retired.Remove(item);
        return result;
    }

    private void Unload(IEnumerable<LoadedScriptRevision>? revisions)
    {
        if (revisions is null) return;
        foreach (var revision in revisions)
        {
            revision.Dispose();
            _revisionUnloaded(revision.Revision);
        }
    }
}

/// <summary>一次执行期间持有脚本版本的租约，防止正在运行的旧版本被提前卸载。</summary>
internal sealed class ScriptExecutionLease : IDisposable
{
    private LoadedScriptRevision? _revision;
    private readonly Action<LoadedScriptRevision> _release;

    public ScriptExecutionLease(LoadedScriptRevision revision, Action<LoadedScriptRevision> release)
    {
        _revision = revision;
        _release = release;
    }

    /// <summary>脚本编译产物的程序集。</summary>
    public Assembly Assembly => Revision.Assembly;

    private LoadedScriptRevision Revision => _revision ?? throw new ObjectDisposedException(nameof(ScriptExecutionLease));

    /// <summary>为本次运行创建全新的脚本实例，避免实例字段污染下一次运行。</summary>
    public ICSharpProgram CreateProgram() => Revision.CreateProgram();

    public void Dispose()
    {
        var revision = Interlocked.Exchange(ref _revision, null);
        if (revision is not null) _release(revision);
    }
}

/// <summary>已经加载并完成入口解析的一个脚本修订。</summary>
internal sealed class LoadedScriptRevision : IDisposable
{
    private Type? _programType;
#if NETFRAMEWORK
    private ResolveEventHandler? _assemblyResolver;
#else
    private CollectibleScriptLoadContext? _loadContext;
#endif

    private LoadedScriptRevision(string revision, Type programType
#if NETFRAMEWORK
        , ResolveEventHandler assemblyResolver
#else
        , CollectibleScriptLoadContext loadContext
#endif
        )
    {
        Revision = revision;
        _programType = programType;
#if NETFRAMEWORK
        _assemblyResolver = assemblyResolver;
#else
        _loadContext = loadContext;
#endif
    }

    public string Revision { get; }
    public int ActiveRuns { get; set; }
    public bool Retired { get; set; }

    public static LoadedScriptRevision Load(RoslynScriptCompilationArtifact artifact, string? modulePath)
    {
#if NETFRAMEWORK
        // .NET Framework 的进程内兼容模式无法真正卸载程序集；完整隔离需要独立 Worker。
        // 显式 DLL 在加载脚本前进入 LoadFrom 上下文，确保首次执行可以解析用户引用。
        Assembly? ResolveReference(object? _, ResolveEventArgs eventArgs)
        {
            var requested = new AssemblyName(eventArgs.Name);
            var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(item =>
                !item.IsDynamic && AssemblyName.ReferenceMatchesDefinition(item.GetName(), requested));
            if (loaded is not null) return loaded;
            return requested.Name is not null
                   && artifact.RuntimeReferences.TryGetValue(requested.Name, out var reference)
                   && File.Exists(reference.Path)
                ? Assembly.LoadFrom(reference.Path)
                : null;
        }
        ResolveEventHandler resolver = ResolveReference;
        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            foreach (var reference in artifact.RuntimeReferences.Values)
                if (HostAssemblies.Find(reference.Name) is null) Assembly.LoadFrom(reference.Path);
            var assembly = modulePath is null
                ? Assembly.Load(artifact.AssemblyBytes, artifact.PdbBytes)
                : Assembly.LoadFile(modulePath);
            var programType = ResolveProgramType(assembly, artifact.EntryTypeName);
            return new LoadedScriptRevision(artifact.Revision, programType, resolver);
        }
        catch
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
            throw;
        }
#else
        var context = new CollectibleScriptLoadContext(artifact.RuntimeReferences);
        try
        {
            var assembly = modulePath is null
                ? LoadFromMemory(context, artifact)
                : context.LoadFromAssemblyPath(modulePath);
            var programType = ResolveProgramType(assembly, artifact.EntryTypeName);
            return new LoadedScriptRevision(artifact.Revision, programType, context);
        }
        catch
        {
            context.Release();
            throw;
        }
#endif
    }

#if !NETFRAMEWORK
    private static Assembly LoadFromMemory(CollectibleScriptLoadContext context, RoslynScriptCompilationArtifact artifact)
    {
        using var pe = new MemoryStream(artifact.AssemblyBytes, writable: false);
        using var pdb = new MemoryStream(artifact.PdbBytes, writable: false);
        return context.LoadFromStream(pe, pdb);
    }
#endif

    public Assembly Assembly => ProgramType.Assembly;

    private Type ProgramType => _programType ?? throw new ObjectDisposedException(nameof(LoadedScriptRevision));

    public ICSharpProgram CreateProgram()
    {
        try
        {
            return (ICSharpProgram)Activator.CreateInstance(ProgramType)!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            // 反射把脚本构造函数的异常包了一层；与其他脚本异常一样原样抛出。
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    public void Dispose()
    {
        _programType = null;
#if NETFRAMEWORK
        var resolver = _assemblyResolver;
        _assemblyResolver = null;
        if (resolver is not null) AppDomain.CurrentDomain.AssemblyResolve -= resolver;
#else
        var context = _loadContext;
        _loadContext = null;
        context?.Release();
#endif
    }

    private static Type ResolveProgramType(Assembly assembly, string entryTypeName)
    {
        var type = assembly.GetType(entryTypeName, throwOnError: false, ignoreCase: false)
            ?? throw new InvalidOperationException($"编译产物中找不到脚本入口类型：{entryTypeName}。");
        if (type.IsAbstract || !typeof(ICSharpProgram).IsAssignableFrom(type))
            throw new InvalidOperationException($"脚本入口类型未正确实现 {nameof(ICSharpProgram)}：{entryTypeName}。");
        if (type.GetConstructor(Type.EmptyTypes) is null)
            throw new InvalidOperationException($"脚本入口类型没有公共无参数构造函数：{entryTypeName}。");
        return type;
    }
}

#if !NETFRAMEWORK
/// <summary>现代 .NET 中按脚本修订隔离并支持协作卸载的程序集加载上下文。</summary>
internal sealed class CollectibleScriptLoadContext : AssemblyLoadContext
{
    private readonly IReadOnlyDictionary<string, ScriptReferenceContext> _references;
    private bool _released;

    public CollectibleScriptLoadContext(IReadOnlyDictionary<string, RuntimeReference> references)
        : base(isCollectible: true) => _references = ScriptReferenceContext.Acquire(references);

    /// <summary>开始卸载，并归还引用的 DLL。</summary>
    public void Release()
    {
        if (_released) return;
        _released = true;
        Unload();
        ScriptReferenceContext.Release(_references.Values);
    }

    protected override Assembly? Load(AssemblyName assemblyName) => ScriptReferenceContext.Resolve(assemblyName, _references);
}
#endif
