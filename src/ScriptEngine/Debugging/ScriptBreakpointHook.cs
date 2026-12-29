using System.ComponentModel;

namespace ScriptEngine;

/// <summary>断点处插入的代码调用的判断；供编译产物调用，脚本不需要使用。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ScriptBreakpointHook
{
    /// <summary>断点还在并且没有停用。</summary>
    public static bool ShouldBreak(long id) => RoslynScriptDebugging.ShouldBreak(id);

    /// <summary>没有附加调试器时是否弹出调试器选择窗口；自动测试时关闭，否则每个断点都会等人操作。</summary>
    public static bool CanLaunchDebugger { get; internal set; } = true;

    /// <summary>没有附加上调试器，停用断点。</summary>
    public static void Suspend(long id) => RoslynScriptDebugging.Suspend(id);
}
