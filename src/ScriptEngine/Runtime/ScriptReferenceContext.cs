#if !NETFRAMEWORK
using System.Reflection;
using System.Runtime.Loader;
using ScriptEngine.Compilation;

namespace ScriptEngine.Runtime;

/// <summary>
/// 为脚本加载的一个 DLL。内容和依赖都相同时所有脚本共用一份，静态变量里的设备连接不会重复；
/// 内容变了就另外加载一份，旧的在最后一个使用它的脚本版本卸载后释放。
/// </summary>
internal sealed class ScriptReferenceContext : AssemblyLoadContext
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, ScriptReferenceContext> Contexts = new(StringComparer.Ordinal);
    private static readonly List<(WeakReference User, Assembly Dependency)> Retained = new();
    private readonly string _key;
    private readonly RuntimeReference _reference;
    private readonly Dictionary<string, ScriptReferenceContext> _dependencies = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _loading = new();
    private ScriptReferenceContext? _fromMemory;
    private int _users;

    private ScriptReferenceContext(string key, RuntimeReference reference)
        : base("Script:" + reference.Name, isCollectible: true)
    {
        _key = key;
        _reference = reference;
    }

    /// <summary>取得一个脚本版本用到的全部 DLL，按程序集名称索引；用完必须调用 <see cref="Release"/>。</summary>
    public static IReadOnlyDictionary<string, ScriptReferenceContext> Acquire(IReadOnlyDictionary<string, RuntimeReference> references)
    {
        var result = new Dictionary<string, ScriptReferenceContext>(StringComparer.OrdinalIgnoreCase);
        lock (Gate)
        {
            var created = new List<ScriptReferenceContext>();
            foreach (var reference in references.Values)
            {
                var key = CreateKey(reference, references);
                if (!Contexts.TryGetValue(key, out var context))
                {
                    Contexts[key] = context = new ScriptReferenceContext(key, reference);
                    created.Add(context);
                }
                context._users++;
                result[reference.Name] = context;
            }
            foreach (var context in created)
                foreach (var name in context._reference.Dependencies)
                    if (result.TryGetValue(name, out var dependency)) context._dependencies[name] = dependency;
        }
        return result;
    }

    /// <summary>归还 <see cref="Acquire"/> 取得的 DLL，没有脚本使用的开始卸载。</summary>
    public static void Release(IEnumerable<ScriptReferenceContext> contexts)
    {
        var unused = new List<ScriptReferenceContext>();
        lock (Gate)
        {
            foreach (var context in contexts)
            {
                if (--context._users > 0) continue;
                Contexts.Remove(context._key);
                unused.Add(context);
            }
        }
        // 先全部登记再卸载：依赖要比用到它的 DLL 晚一步回收。
        foreach (var context in unused) context.RetainDependencies();
        foreach (var context in unused)
        {
            context._fromMemory?.Unload();
            context.Unload();
        }
    }

    /// <summary>解析脚本或脚本引用的 DLL 需要的程序集：主程序有的用主程序的，否则用为脚本加载的。</summary>
    public static Assembly? Resolve(AssemblyName name, IReadOnlyDictionary<string, ScriptReferenceContext> references)
    {
        if (name.Name is null) return null;
        if (HostAssemblies.Find(name.Name) is { } shared) return shared;
        // 主程序目录里有但还没加载的，交给默认上下文加载，之后主程序用到时仍是同一份。
        if (ScriptEnvironmentSnapshot.FindPlatformAssembly(name.Name) is not null) return null;
        return references.TryGetValue(name.Name, out var context) ? context.GetAssembly() : null;
    }

    protected override Assembly? Load(AssemblyName assemblyName) => Resolve(assemblyName, _dependencies);

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        // 从内存加载的 DLL 没有所在目录，本机 DLL 仍到原来的目录里找。
        var path = Path.Combine(Path.GetDirectoryName(_reference.Path)!, unmanagedDllName);
        if (!File.Exists(path)) path += ".dll";
        return File.Exists(path) ? LoadUnmanagedDllFromPath(path) : 0;
    }

    /// <summary>依赖变了，用到它的 DLL 也要重新加载，所以标识包含全部直接和间接依赖的内容。</summary>
    private static string CreateKey(RuntimeReference reference, IReadOnlyDictionary<string, RuntimeReference> references)
    {
        var closure = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<RuntimeReference>();
        pending.Push(reference);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (closure.ContainsKey(current.Name)) continue;
            closure[current.Name] = current.Hash;
            foreach (var name in current.Dependencies)
                if (references.TryGetValue(name, out var dependency)) pending.Push(dependency);
        }
        return reference.Name + "|" + string.Join("|", closure.Select(item => item.Key + ":" + item.Value));
    }

    // 不能把 Assembly 存在字段里：它和加载上下文互相引用，存下来就永远卸载不掉。
    private Assembly GetAssembly()
    {
        lock (_loading)
        {
            if ((_fromMemory ?? this).Assemblies.FirstOrDefault() is { } loaded && IsCurrent(loaded)) return loaded;
            // 按路径加载保留 Assembly.Location 和本机 DLL 的查找目录。
            var assembly = LoadFromAssemblyPath(_reference.Path);
            if (IsCurrent(assembly)) return assembly;

            // 同一路径的旧文件还在使用时，运行时按路径返回旧的一份；换一个上下文从内容加载新的。
            _fromMemory?.Unload();
            _fromMemory = new ScriptReferenceContext(_key, _reference);
            foreach (var item in _dependencies) _fromMemory._dependencies.Add(item.Key, item.Value);
            using var stream = new MemoryStream(File.ReadAllBytes(_reference.Path), writable: false);
            assembly = _fromMemory.LoadFromStream(stream);
            return IsCurrent(assembly)
                ? assembly
                : throw new FileLoadException($"加载时 {_reference.Path} 被替换，请重新运行脚本。", _reference.Path);
        }
    }

    private Assembly? LoadedAssembly => (_fromMemory ?? this).Assemblies.FirstOrDefault();

    /// <summary>
    /// 保留依赖的 DLL，直到用到它的 DLL 回收完。.NET 8 在同一次垃圾回收里卸载
    /// “脚本 → DLL → 依赖的 DLL”这样的一串时，运行时会以 0x80131506 终止整个进程；.NET 10 没有这个问题。
    /// </summary>
    private void RetainDependencies()
    {
        if (LoadedAssembly is not { } user) return;
        lock (Retained)
        {
            var isSweeping = Retained.Count > 0;
            foreach (var context in _dependencies.Values)
                if (context.LoadedAssembly is { } dependency) Retained.Add((new WeakReference(user, trackResurrection: true), dependency));
            if (!isSweeping && Retained.Count > 0) _ = new RetainedSweeper();
        }
    }

    /// <summary>每次垃圾回收后检查一遍，放掉不再需要保留的依赖；全部放掉后停止。</summary>
    private sealed class RetainedSweeper
    {
        ~RetainedSweeper()
        {
            lock (Retained)
            {
                Retained.RemoveAll(item => !item.User.IsAlive);
                if (Retained.Count > 0) GC.ReRegisterForFinalize(this);
            }
        }
    }

    private bool IsCurrent(Assembly assembly) => assembly.ManifestModule.ModuleVersionId == _reference.ModuleVersionId;
}
#endif
