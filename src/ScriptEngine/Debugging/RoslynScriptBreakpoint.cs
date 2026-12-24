namespace ScriptEngine;

/// <summary>脚本里的一个断点。</summary>
/// <param name="FileName">脚本文件名，单文件脚本是 Program.cs。</param>
/// <param name="Line">从 1 开始的行号。</param>
/// <param name="LineText">这一行的文字；执行的源码与编辑器里的行号错开时（宿主补了开头、还没保存）按文字找回这一行。</param>
public sealed record RoslynScriptBreakpoint(string FileName, int Line, string LineText)
{
    /// <summary>单文件脚本使用的文件名。</summary>
    public const string DefaultFileName = "Program.cs";

    private static long _lastId;

    /// <summary>断点标识；行号随编辑移动时不变。</summary>
    public long Id { get; init; } = Interlocked.Increment(ref _lastId);

    /// <summary>断点在给定源码里的行号；这一行已经不存在时返回 null。</summary>
    internal int? Resolve(string source)
    {
        var lines = source.Split('\n');
        var text = LineText.Trim();
        for (var distance = 0; distance < lines.Length; distance++)
        {
            if (Matches(Line - distance)) return Line - distance;
            if (Matches(Line + distance)) return Line + distance;
        }
        return Matches(1) ? 1 : null;

        bool Matches(int line) => line >= 1 && line <= lines.Length && string.Equals(lines[line - 1].Trim(), text, StringComparison.Ordinal);
    }
}
