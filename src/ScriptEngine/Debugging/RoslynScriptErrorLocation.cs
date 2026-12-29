using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis.Text;
using ScriptEngine.Compilation;
using ScriptEngine.Debugging;

namespace ScriptEngine;

/// <summary>脚本运行出错的源码位置。引擎原样抛出脚本异常，位置按异常对象用 <see cref="Find"/> 查询。</summary>
/// <param name="SourceName">出错的脚本文件名，单文件脚本是 Program.cs。</param>
/// <param name="Line">从 1 开始的行号。</param>
/// <param name="Column">从 1 开始的列号。</param>
/// <param name="EndLine">出错语句的结束行。</param>
/// <param name="EndColumn">出错语句的结束列。</param>
public sealed record RoslynScriptErrorLocation(string SourceName, int Line, int Column, int EndLine, int EndColumn)
{
    // 按异常对象挂位置：异常被回收时一起消失，也不受 net48 的 Exception.Data 只收可序列化值的限制。
    private static readonly ConditionalWeakTable<Exception, RoslynScriptErrorLocation> Known = new();

    /// <summary>查询异常在脚本里的位置；宿主把脚本异常包了一层时沿内部异常查找，找不到返回 null。</summary>
    public static RoslynScriptErrorLocation? Find(Exception? exception)
    {
        if (exception is null) return null;
        if (Known.TryGetValue(exception, out var location)) return location;
        if (exception is not AggregateException aggregate) return Find(exception.InnerException);
        foreach (var inner in aggregate.InnerExceptions)
            if (Find(inner) is { } found) return found;
        return null;
    }

    /// <summary>在脚本程序集卸载前记下异常的位置；符号读不出来时按没有位置处理，不影响原异常。</summary>
    internal static RoslynScriptErrorLocation? Capture(
        Exception exception,
        Assembly scriptAssembly,
        byte[] pdb,
        IReadOnlyList<RoslynScriptSourceFile> files,
        ScriptDebugTarget? debug)
    {
        // 打开了优化时，运行时给出的语句偏移不准；报错行号宁缺勿错。
        if (scriptAssembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled != true) return null;
        try
        {
            if (Locate(exception, scriptAssembly, pdb, files, debug) is not { } location) return null;
            // 同一个异常对象被反复抛出时，以最后一次为准。
            lock (Known)
            {
                Known.Remove(exception);
                Known.Add(exception, location);
            }
            return location;
        }
        catch (Exception failure) when (failure is BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static RoslynScriptErrorLocation? Locate(
        Exception? exception,
        Assembly scriptAssembly,
        byte[] pdb,
        IReadOnlyList<RoslynScriptSourceFile> files,
        ScriptDebugTarget? debug)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            var frames = new StackTrace(exception, fNeedFileInfo: false).GetFrames() ?? Array.Empty<StackFrame>();
            foreach (var frame in frames)
            {
                if (frame?.GetMethod() is not { } method || method.Module.Assembly != scriptAssembly) continue;
                if (ReadSequencePoint(pdb, method.MetadataToken, GetOffset(frame, method, exception, frame == frames[0]), exception is ScriptLoopStoppedException, files, debug) is { } location)
                    return location;
            }
        }
        return null;
    }

    /// <summary>出错的指令位置。</summary>
    private static int GetOffset(StackFrame frame, MethodBase method, Exception exception, bool isThrowing)
    {
        var offset = frame.GetILOffset();
#if NETFRAMEWORK
        // .NET Framework 对 throw 语句给出的是下一条指令，正好是后面那条语句的开头；退回到 throw 本身。
        if (isThrowing && offset > 0 && method.GetMethodBody()?.GetILAsByteArray() is { } code && offset <= code.Length
            && code[offset - 1] == 0x7A && !IsRaisedByNextStatement())
            return offset - 1;

        // 空引用、除零这类由运行时报的错也可能出在后面那条语句的开头；紧挨着 throw new 同类异常时才算 throw 的。
        bool IsRaisedByNextStatement() =>
            exception is NullReferenceException or ArithmeticException or IndexOutOfRangeException or InvalidCastException
                or ArrayTypeMismatchException or OutOfMemoryException or TypeInitializationException
            && !(offset >= 6 && code[offset - 6] == 0x73
                 && method.Module.ResolveMethod(BitConverter.ToInt32(code, offset - 5)).DeclaringType == exception.GetType());
#endif
        return offset;
    }

    private static unsafe RoslynScriptErrorLocation? ReadSequencePoint(
        byte[] pdb,
        int methodToken,
        int offset,
        bool inLoopCheck,
        IReadOnlyList<RoslynScriptSourceFile> files,
        ScriptDebugTarget? debug)
    {
        fixed (byte* start = pdb)
        {
            var reader = new MetadataReader(start, pdb.Length);
            var method = (MethodDefinitionHandle)MetadataTokens.EntityHandle(methodToken);
            var information = reader.GetMethodDebugInformation(method.ToDebugInformationHandle());
            if (offset < 0 || information.SequencePointsBlob.IsNil) return null;
            SequencePoint? nearest = null;
            foreach (var point in information.GetSequencePoints())
            {
                if (point.Offset <= offset)
                {
                    if (!point.IsHidden) nearest = point;
                    continue;
                }
                // 断点调试的产物里，循环的判断没有自己的位置，用循环体里紧跟着的位置找回循环。
                if (debug is null || !inLoopCheck) break;
                if (point.IsHidden) continue;
                nearest = point;
                break;
            }
            if (nearest is not { } found) return null;
            var path = reader.GetString(reader.GetDocument(found.Document).Name);
            var file = files.FirstOrDefault(item => string.Equals(
                debug is null ? item.FileName : debug.Session.GetSourcePath(debug.ScriptId, item.FileName),
                path,
                StringComparison.Ordinal));
            if (file is null) return null;
            var span = new LinePositionSpan(
                new LinePosition(found.StartLine - 1, found.StartColumn - 1),
                new LinePosition(found.EndLine - 1, found.EndColumn - 1));
            var tree = RoslynCompilationFactory.ParseUserSource(file);
            // 正常执行的脚本在循环里加了取消判断，换回用户源码的列；断点调试的产物里位置已经是用户源码的。
            if (debug is null)
                span = LoopGuardedSource.Create(tree) is { } guarded ? guarded.Source.ToOriginal(span) : span;
            else if (inLoopCheck)
                span = DebugInstrumentedSource.FindLoop(tree, span.Start) ?? span;
            return new RoslynScriptErrorLocation(
                file.FileName, span.Start.Line + 1, span.Start.Character + 1, span.End.Line + 1, span.End.Character + 1);
        }
    }
}
