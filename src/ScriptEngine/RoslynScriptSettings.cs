namespace ScriptEngine;

/// <summary>对进程内所有脚本生效的设置，宿主在自己的设置页里修改；改动从下一次执行开始生效，保存由宿主负责。</summary>
public static class RoslynScriptSettings
{
    private static volatile bool _optimizeCode;
    private static volatile bool _breakpointsEnabled = true;

    /// <summary>
    /// 是否优化编译。优化后循环计算更快，但脚本出错时不再给出行号，因为优化后的行号不准。默认关闭。
    /// 有断点的脚本不优化，否则单步和看变量都不可靠。
    /// </summary>
    public static bool OptimizeCode
    {
        get => _optimizeCode;
        set
        {
            if (_optimizeCode == value) return;
            _optimizeCode = value;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>是否启用断点。关闭后断点保留但不会停下，也不影响执行速度和超时。默认启用。</summary>
    public static bool BreakpointsEnabled
    {
        get => _breakpointsEnabled;
        set
        {
            if (_breakpointsEnabled == value) return;
            _breakpointsEnabled = value;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>设置改变后发生，在修改设置的线程上触发。</summary>
    public static event EventHandler? Changed;
}
