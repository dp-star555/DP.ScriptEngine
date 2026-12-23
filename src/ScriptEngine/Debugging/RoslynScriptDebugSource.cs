namespace ScriptEngine;

/// <summary>一段可断点调试的脚本：执行时使用的稳定标识，以及执行时使用的完整源码。</summary>
/// <remarks>
/// 宿主在执行前会加工脚本（补全 using、包上类定义等）时，这里要给加工后的源码，
/// 否则调试器里看到的行号和真正执行的代码对不上。
/// </remarks>
public sealed class RoslynScriptDebugSource
{
    /// <summary>单文件脚本。</summary>
    public RoslynScriptDebugSource(string scriptId, string source)
        : this(scriptId, new RoslynScriptProject { SourceFiles = new[] { new RoslynScriptSourceFile("Program.cs", source ?? string.Empty) } })
    {
    }

    /// <summary>多文件脚本项目。</summary>
    public RoslynScriptDebugSource(string scriptId, RoslynScriptProject project)
    {
        if (string.IsNullOrWhiteSpace(scriptId)) throw new ArgumentException("脚本标识不能为空。", nameof(scriptId));
        ScriptId = scriptId;
        Project = project ?? throw new ArgumentNullException(nameof(project));
    }

    /// <summary>执行该脚本时使用的稳定标识。</summary>
    public string ScriptId { get; }

    /// <summary>执行时使用的源码文件。</summary>
    public RoslynScriptProject Project { get; }
}
