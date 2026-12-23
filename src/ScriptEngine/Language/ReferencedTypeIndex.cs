using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using ScriptEngine.Compilation;

namespace ScriptEngine.Language;

/// <summary>按类型名查找引用程序集里的命名空间，供“添加 using”使用；每个引用只读一次类型表。</summary>
internal static class ReferencedTypeIndex
{
    // 与引用元数据对象同生命周期：DLL 被替换后元数据对象换新，旧索引随之回收。
    private static readonly ConditionalWeakTable<MetadataReference, ILookup<string, string>> Indexes = new();

    /// <summary>公开类型 <paramref name="typeName"/> 所在的命名空间；脚本策略禁止的命名空间不返回。</summary>
    public static IReadOnlyList<string> FindNamespaces(ScriptEnvironmentSnapshot environment, string typeName) =>
        environment.MetadataReferences
            .SelectMany(reference => Indexes.GetValue(reference, CreateIndex)[typeName])
            .Distinct(StringComparer.Ordinal)
            .Where(item => !environment.SecurityPolicy.DeniedNamespacePrefixes.Any(denied =>
                RoslynScriptSecurityPolicyEvaluator.IsPrefix(item, denied)))
            // 常用命名空间短，放在前面；例如 Timer 先给 System.Threading 和 System.Timers。
            .OrderBy(item => item.Count(character => character == '.'))
            .ThenBy(item => item, StringComparer.Ordinal)
            .ToArray();

    private static ILookup<string, string> CreateIndex(MetadataReference reference)
    {
        if (reference is not PortableExecutableReference portable || portable.GetMetadata() is not AssemblyMetadata assembly)
            return Array.Empty<string>().ToLookup(item => item, StringComparer.Ordinal);
        var types = new List<(string Name, string Namespace)>();
        foreach (var module in assembly.GetModules())
        {
            var reader = module.GetMetadataReader();
            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public || type.Namespace.IsNil) continue;
                var name = reader.GetString(type.Name);
                var arity = name.IndexOf('`');
                types.Add((arity > 0 ? name.Substring(0, arity) : name, reader.GetString(type.Namespace)));
            }
        }
        return types.ToLookup(item => item.Name, item => item.Namespace, StringComparer.Ordinal);
    }
}
