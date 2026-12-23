using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using ScriptEngine.Compilation;

namespace ScriptEngine.Language;

/// <summary>按类型名查找引用程序集里的命名空间，供补全和“添加 using”使用；每个引用只读一次类型表。</summary>
internal static class ReferencedTypeIndex
{
    // 与引用元数据对象同生命周期：DLL 被替换后元数据对象换新，旧索引随之回收。
    private static readonly ConditionalWeakTable<MetadataReference, ReferencedType[]> Indexes = new();

    /// <summary>公开类型 <paramref name="typeName"/> 所在的命名空间；脚本策略禁止的命名空间不返回。</summary>
    public static IReadOnlyList<string> FindNamespaces(ScriptEnvironmentSnapshot environment, string typeName) =>
        FindByPrefix(environment, typeName)
            .Where(item => string.Equals(item.Name, typeName, StringComparison.Ordinal))
            .Select(item => item.Namespace)
            .Distinct(StringComparer.Ordinal)
            // 常用命名空间短，放在前面；例如 Timer 先给 System.Threading 和 System.Timers。
            .OrderBy(item => item.Count(character => character == '.'))
            .ThenBy(item => item, StringComparer.Ordinal)
            .ToArray();

    /// <summary>名称以 <paramref name="prefix"/> 开头（不分大小写）的公开类型；脚本策略禁止的命名空间不返回。</summary>
    public static IEnumerable<ReferencedType> FindByPrefix(ScriptEnvironmentSnapshot environment, string prefix)
    {
        foreach (var reference in environment.MetadataReferences)
        {
            var types = Indexes.GetValue(reference, CreateIndex);
            for (var index = FirstAtLeast(types, prefix);
                 index < types.Length && types[index].Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                 index++)
            {
                var item = types[index];
                if (!environment.SecurityPolicy.DeniedNamespacePrefixes.Any(denied =>
                        RoslynScriptSecurityPolicyEvaluator.IsPrefix(item.Namespace, denied)))
                    yield return item;
            }
        }
    }

    private static int FirstAtLeast(ReferencedType[] types, string name)
    {
        int low = 0, high = types.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (StringComparer.OrdinalIgnoreCase.Compare(types[middle].Name, name) < 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static ReferencedType[] CreateIndex(MetadataReference reference)
    {
        if (reference is not PortableExecutableReference portable || portable.GetMetadata() is not AssemblyMetadata assembly)
            return Array.Empty<ReferencedType>();
        var types = new List<ReferencedType>();
        foreach (var module in assembly.GetModules())
        {
            var reader = module.GetMetadataReader();
            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public || type.Namespace.IsNil) continue;
                var name = reader.GetString(type.Name);
                var arity = name.IndexOf('`');
                types.Add(new ReferencedType(
                    arity > 0 ? name.Substring(0, arity) : name,
                    reader.GetString(type.Namespace),
                    (type.Attributes & TypeAttributes.Interface) != 0));
            }
        }
        return types.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

/// <summary>引用程序集里的一个公开类型；泛型类型的名称不含参数个数。</summary>
internal readonly record struct ReferencedType(string Name, string Namespace, bool IsInterface);
