using System.Reflection;
using ScriptEngine.Compilation;
#if NETFRAMEWORK
using System.Collections.Concurrent;
#else
using System.Runtime.Loader;
#endif

namespace ScriptEngine.Runtime;

/// <summary>主程序自己的程序集。脚本与主程序交换对象时类型必须是同一份，所以同名时始终用主程序的。</summary>
internal static class HostAssemblies
{
    /// <summary>主程序已加载的同名程序集；为脚本加载的不算。</summary>
    public static Assembly? Find(string name) =>
        AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(item =>
            !item.IsDynamic
            && !IsLoadedForScripts(item)
            && string.Equals(item.GetName().Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>脚本引用的这个程序集实际用的是不是主程序的。</summary>
    public static bool Provides(string name) =>
#if NETFRAMEWORK
        !LoadedForScripts.ContainsKey(name);
#else
        Find(name) is not null || ScriptEnvironmentSnapshot.FindPlatformAssembly(name) is not null;
#endif

#if NETFRAMEWORK
    // .NET Framework 里为脚本加载的 DLL 和主程序的在同一个域里，只能自己记下来。
    private static readonly ConcurrentDictionary<string, string> LoadedForScripts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>主程序没有的 DLL 从脚本引用的位置加载。</summary>
    public static void LoadMissing(IEnumerable<RuntimeReference> references)
    {
        foreach (var reference in references)
        {
            if (Find(reference.Name) is not null) continue;
            Assembly.LoadFrom(reference.Path);
            LoadedForScripts[reference.Name] = reference.Path;
        }
    }
#endif

    /// <summary>
    /// 用户引用的 DLL 与主程序正在使用的不是同一份时报错。同名程序集只能用主程序那一份，
    /// 不报错的话脚本会按新 DLL 编译、却调用旧 DLL。
    /// </summary>
    public static void EnsureSameVersion(IEnumerable<RuntimeReference> references)
    {
        foreach (var reference in references)
        {
            if (!reference.IsExplicit) continue;
            if (Find(reference.Name) is { } loaded)
            {
                if (loaded.ManifestModule.ModuleVersionId != reference.ModuleVersionId) throw Conflict(reference, loaded.Location);
            }
            else if (ScriptEnvironmentSnapshot.FindPlatformAssembly(reference.Name) is { } platform
                     && platform.ModuleVersionId != reference.ModuleVersionId)
            {
                throw Conflict(reference, platform.Path);
            }
        }
    }

    private static InvalidOperationException Conflict(RuntimeReference reference, string? hostPath) => new(
        $"脚本引用的 {reference.Name}.dll 与程序正在使用的不是同一个版本。\n脚本引用：{reference.Path}\n正在使用：{(string.IsNullOrEmpty(hostPath) ? "已加载到内存" : hostPath)}\n"
        + "请改为引用正在使用的文件；要换成新版本，请替换正在使用的文件并重启程序。");

    private static bool IsLoadedForScripts(Assembly assembly) =>
#if NETFRAMEWORK
        // .NET Framework 里同一身份的 DLL 整个进程只有一份，脚本加载过的旧版本也只能重启后替换。
        false;
#else
        AssemblyLoadContext.GetLoadContext(assembly) is ScriptReferenceContext or CollectibleScriptLoadContext;
#endif
}
