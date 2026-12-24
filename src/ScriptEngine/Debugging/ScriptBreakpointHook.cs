using System.ComponentModel;

namespace ScriptEngine;

/// <summary>断点处插入的代码调用的判断；供编译产物调用，脚本不需要使用。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ScriptBreakpointHook
{
    /// <summary>断点还在并且没有停用。</summary>
    public static bool ShouldBreak(long id) => RoslynScriptDebugging.ShouldBreak(id);

    /// <summary>没有附加上调试器，停用断点。</summary>
    public static void Suspend(long id) => RoslynScriptDebugging.Suspend(id);
}
