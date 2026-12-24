using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using ScriptEngine.Debugging;

namespace ScriptEngine;

/// <summary>
/// 进程内各脚本的断点。有断点的脚本执行到那一行时停在调试器里：已附加的调试器直接停下，没有附加时由系统弹出调试器选择窗口。
/// 停下后调试器打开的是脚本源码的只读副本，可以继续单步、看变量，或在那里再加断点。没有断点的脚本不受影响。
/// </summary>
/// <remarks>断点只保存在内存里，程序重启后清空。全部断点可以用 <see cref="RoslynScriptSettings.BreakpointsEnabled"/> 一起停用。</remarks>
public static class RoslynScriptDebugging
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IReadOnlyList<RoslynScriptBreakpoint>> Scripts = new(StringComparer.Ordinal);
    // 值表示断点已停用：用户取消了附加调试器，不再反复询问。
    private static readonly ConcurrentDictionary<long, bool> Active = new();
    private static ScriptDebugSession? _session;

    /// <summary>源码副本和调试模块所在的目录；路径固定，调试器里加的断点下次仍然有效。</summary>
    public static string DefaultDirectory { get; } = Path.Combine(Path.GetTempPath(), "DP.ScriptEngine", "debug");

    /// <summary>某个脚本的断点变化后发生，参数是脚本标识；在修改断点的线程或脚本线程上触发。</summary>
    public static event EventHandler<string>? BreakpointsChanged;

    /// <summary>脚本是否有会停下的断点，停用的不算，断点功能关闭时没有。停在断点时时间照常流逝，宿主应据此不给脚本计超时。</summary>
    public static bool HasBreakpoints(string scriptId) =>
        RoslynScriptSettings.BreakpointsEnabled && GetBreakpoints(scriptId).Any(breakpoint => !IsSuspended(breakpoint));

    /// <summary>脚本的全部断点。</summary>
    public static IReadOnlyList<RoslynScriptBreakpoint> GetBreakpoints(string scriptId)
    {
        if (scriptId is null) throw new ArgumentNullException(nameof(scriptId));
        lock (Gate) return Scripts.TryGetValue(scriptId, out var breakpoints) ? breakpoints : Array.Empty<RoslynScriptBreakpoint>();
    }

    /// <summary>替换脚本的全部断点，下一次执行时生效；去掉的断点立即不再停下。</summary>
    public static void SetBreakpoints(string scriptId, IEnumerable<RoslynScriptBreakpoint> breakpoints)
    {
        if (string.IsNullOrWhiteSpace(scriptId)) throw new ArgumentException("脚本标识不能为空。", nameof(scriptId));
        if (breakpoints is null) throw new ArgumentNullException(nameof(breakpoints));
        var next = breakpoints.ToArray();
        lock (Gate)
        {
            Scripts.TryGetValue(scriptId, out var current);
            current ??= Array.Empty<RoslynScriptBreakpoint>();
            if (current.SequenceEqual(next)) return;
            foreach (var removed in current.Where(item => next.All(other => other.Id != item.Id))) Active.TryRemove(removed.Id, out _);
            foreach (var added in next) Active.TryAdd(added.Id, false);
            if (next.Length == 0) Scripts.Remove(scriptId);
            else Scripts[scriptId] = next;
        }
        BreakpointsChanged?.Invoke(null, scriptId);
    }

    /// <summary>断点是否已停用：运行到它时没有附加调试器。去掉再加上即可恢复。</summary>
    public static bool IsSuspended(RoslynScriptBreakpoint breakpoint) =>
        Active.TryGetValue((breakpoint ?? throw new ArgumentNullException(nameof(breakpoint))).Id, out var suspended) && suspended;

    /// <summary>执行一份源码时的调试目标；断点功能关闭、没有断点或断点所在的行都不在源码里时返回 null。</summary>
    internal static ScriptDebugTarget? GetTarget(string? scriptId, IReadOnlyList<RoslynScriptSourceFile> files)
    {
        if (scriptId is null || !RoslynScriptSettings.BreakpointsEnabled) return null;
        var breakpoints = GetBreakpoints(scriptId);
        if (breakpoints.Count == 0) return null;
        var lines = new List<ScriptBreakpointLine>(breakpoints.Count);
        foreach (var breakpoint in breakpoints)
        {
            var file = files.FirstOrDefault(item => string.Equals(item.FileName, breakpoint.FileName, StringComparison.OrdinalIgnoreCase));
            if (file is not null && breakpoint.Resolve(file.Source) is { } line)
                lines.Add(new ScriptBreakpointLine(breakpoint.Id, file.FileName, line));
        }
        return lines.Count == 0 ? null : new ScriptDebugTarget(GetSession(), scriptId, lines);
    }

    internal static bool ShouldBreak(long id) => RoslynScriptSettings.BreakpointsEnabled && Active.TryGetValue(id, out var suspended) && !suspended;

    internal static void Suspend(long id)
    {
        if (!Active.TryUpdate(id, true, false)) return;
        string? scriptId;
        lock (Gate) scriptId = Scripts.FirstOrDefault(item => item.Value.Any(breakpoint => breakpoint.Id == id)).Key;
        if (scriptId is not null) BreakpointsChanged?.Invoke(null, scriptId);
    }

    /// <summary>有断点因为没有附加调试器而停用时的提示。</summary>
    internal static RoslynScriptDiagnostic? GetSuspendedWarning(ScriptDebugTarget target) =>
        target.Breakpoints.FirstOrDefault(item => Active.TryGetValue(item.Id, out var suspended) && suspended) is not { } breakpoint
            ? null
            : new RoslynScriptDiagnostic(
                "SE1003",
                DiagnosticSeverity.Warning,
                $"第 {breakpoint.Line} 行的断点没有停下：没有附加调试器。去掉断点再加上可以重试。",
                0,
                0,
                Origin: RoslynScriptDiagnosticOrigin.Infrastructure);

    /// <summary>更换调试文件目录，测试用。</summary>
    internal static void UseDirectory(string? directory)
    {
        lock (Gate) _session = directory is null ? null : new ScriptDebugSession(Path.GetFullPath(directory));
    }

    private static ScriptDebugSession GetSession()
    {
        lock (Gate) return _session ??= new ScriptDebugSession(DefaultDirectory);
    }
}
