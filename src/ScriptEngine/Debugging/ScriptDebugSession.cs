using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using ScriptEngine.Compilation;

namespace ScriptEngine.Debugging;

/// <summary>
/// 一次“打开脚本调试”对应的磁盘内容：每个脚本一个固定源码目录，每个进程一个调试模块目录。
/// 源码文件设为只读，因为它只是宿主脚本的副本，在 Visual Studio 里修改不会回到宿主。
/// </summary>
internal sealed class ScriptDebugSession
{
    private readonly object _gate = new();
    private readonly Dictionary<string, PublishedScript> _published = new(StringComparer.Ordinal);
    private readonly string _moduleDirectory;

    public ScriptDebugSession(string root)
    {
        Root = root;
        var modules = Path.Combine(root, ".modules");
        using var process = Process.GetCurrentProcess();
        _moduleDirectory = Path.Combine(modules, process.Id.ToString(CultureInfo.InvariantCulture));
        DeleteStaleModules(modules, process.Id);
    }

    /// <summary>调试根目录的绝对路径。</summary>
    public string Root { get; }

    /// <summary>脚本的源码目录：可读前缀加标识哈希，避免清理非法字符后不同脚本重名。</summary>
    public string GetSourceDirectory(string scriptId)
    {
        var name = new string(scriptId.Take(40).Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        return Path.Combine(Root, name + "-" + ScriptEnvironmentSnapshot.ComputeHash(scriptId).Substring(0, 8));
    }

    /// <summary>脚本源码文件的绝对路径；PDB 和磁盘文件都使用它。</summary>
    public string GetSourcePath(string scriptId, string fileName) =>
        Path.Combine(GetSourceDirectory(scriptId), fileName.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>写出源码副本，内容相同的文件不重写。</summary>
    public IReadOnlyList<string> WriteSources(string scriptId, IReadOnlyList<RoslynScriptSourceFile> files)
    {
        lock (_gate)
        {
            _published.Remove(scriptId);
            return WriteSourcesLocked(scriptId, files);
        }
    }

    /// <summary>
    /// 脚本换到新修订时写出源码和调试模块。写盘失败不影响执行：模块改从内存加载，源码仍嵌在 PDB 里，并返回一条警告。
    /// </summary>
    public PublishedScript Publish(
        string scriptId,
        IReadOnlyList<RoslynScriptSourceFile> files,
        RoslynScriptCompilationArtifact artifact)
    {
        lock (_gate)
        {
            if (_published.TryGetValue(scriptId, out var current)
                && string.Equals(current.Revision, artifact.Revision, StringComparison.Ordinal))
                return current;
            PublishedScript published;
            try
            {
                WriteSourcesLocked(scriptId, files);
                published = new PublishedScript(artifact.Revision, WriteModule(artifact), null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                published = new PublishedScript(artifact.Revision, null, new RoslynScriptDiagnostic(
                    "SE1002",
                    DiagnosticSeverity.Warning,
                    "无法写出脚本调试文件：" + exception.Message,
                    0,
                    0,
                    Origin: RoslynScriptDiagnosticOrigin.Infrastructure));
            }
            _published[scriptId] = published;
            return published;
        }
    }

    private IReadOnlyList<string> WriteSourcesLocked(string scriptId, IReadOnlyList<RoslynScriptSourceFile> files)
    {
        var paths = new string[files.Count];
        for (var index = 0; index < files.Count; index++)
        {
            var path = paths[index] = GetSourcePath(scriptId, files[index].FileName);
            // 带 BOM 的 UTF-8 与编译时 SourceText 的校验和一致；不一致时 Visual Studio 会拒绝绑定断点。
            var content = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(files[index].Source)).ToArray();
            if (File.Exists(path))
            {
                if (File.ReadAllBytes(path).SequenceEqual(content)) continue;
                File.SetAttributes(path, FileAttributes.Normal);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            }
            File.WriteAllBytes(path, content);
            File.SetAttributes(path, FileAttributes.ReadOnly);
        }
        return paths;
    }

    private string WriteModule(RoslynScriptCompilationArtifact artifact)
    {
        // 模块从磁盘加载，Visual Studio 按同目录同名 PDB 取符号，在 .NET Framework 和 .NET 上行为一致。
        var path = Path.Combine(_moduleDirectory, artifact.AssemblyName + ".dll");
        if (File.Exists(path)) return path;
        Directory.CreateDirectory(_moduleDirectory);
        File.WriteAllBytes(Path.ChangeExtension(path, ".pdb"), artifact.PdbBytes);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, artifact.AssemblyBytes);
        File.Move(temporary, path);
        return path;
    }

    private static void DeleteStaleModules(string modules, int currentProcessId)
    {
        try
        {
            if (!Directory.Exists(modules)) return;
            foreach (var directory in Directory.GetDirectories(modules))
            {
                if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    || id == currentProcessId || IsRunning(id)) continue;
                try { Directory.Delete(directory, recursive: true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>一个脚本当前修订已写出的调试文件；写盘失败时没有模块路径并带一条警告。</summary>
internal sealed record PublishedScript(string Revision, string? ModulePath, RoslynScriptDiagnostic? Warning);

/// <summary>编译一份可调试产物所需的脚本身份。</summary>
internal sealed record ScriptDebugTarget(ScriptDebugSession Session, string ScriptId);
