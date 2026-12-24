using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace ScriptEngine.Runtime;

/// <summary>脚本运行时用到的一个 DLL。</summary>
/// <param name="Name">程序集简单名称。</param>
/// <param name="Path">文件绝对路径。</param>
/// <param name="Hash">文件内容哈希。</param>
/// <param name="ModuleVersionId">每次生成都不同的模块标识，用来判断已加载的是不是这一份。</param>
/// <param name="Architecture">处理器架构。</param>
/// <param name="Dependencies">直接依赖的程序集名称。</param>
/// <param name="IsExplicit">用户在引用列表里写明的 DLL；否则是宿主契约或同目录里找到的依赖。</param>
internal sealed record RuntimeReference(
    string Name,
    string Path,
    string Hash,
    Guid ModuleVersionId,
    string Architecture,
    IReadOnlyList<string> Dependencies,
    bool IsExplicit)
{
    /// <summary>读取文件的名称、模块标识和依赖，不加载程序集。</summary>
    public static RuntimeReference Read(string path, string hash)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var peReader = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var metadata = RoslynScriptReferenceInspector.GetAssemblyMetadata(peReader, path);
        return new RuntimeReference(
            metadata.GetString(metadata.GetAssemblyDefinition().Name),
            path,
            hash,
            metadata.GetGuid(metadata.GetModuleDefinition().Mvid),
            RoslynScriptReferenceInspector.GetArchitecture(peReader.PEHeaders),
            RoslynScriptReferenceInspector.GetDependencies(metadata),
            IsExplicit: false);
    }
}
