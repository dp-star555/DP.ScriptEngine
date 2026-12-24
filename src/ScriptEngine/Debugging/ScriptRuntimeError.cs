using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace ScriptEngine.Debugging;

/// <summary>一个脚本最近一次运行的错误；连同出错那一行的原文保存，源码改动后可以判断位置是否还有效。</summary>
internal sealed class ScriptRuntimeError
{
    private readonly string _exceptionType;
    private readonly string _message;
    private readonly RoslynScriptErrorLocation? _location;
    private readonly string _lineText;

    public ScriptRuntimeError(Exception exception, RoslynScriptErrorLocation? location, IReadOnlyList<RoslynScriptSourceFile> files)
    {
        _exceptionType = exception.GetType().Name;
        _message = exception.Message;
        _location = location;
        _lineText = string.Empty;
        if (location is null) return;
        var text = SourceText.From(files.First(file => file.FileName == location.SourceName).Source);
        _lineText = text.Lines[location.Line - 1].ToString();
    }

    /// <summary>不对应具体源码的诊断，只有行列号。</summary>
    public RoslynScriptDiagnostic ToDiagnostic() => new(
        _exceptionType,
        DiagnosticSeverity.Error,
        _message,
        0,
        0,
        _location?.Line ?? 0,
        _location?.Column ?? 0,
        _location?.SourceName,
        RoslynScriptDiagnosticOrigin.Runtime);

    /// <summary>按当前源码生成可跳转的诊断；没有位置，或出错那一行已经改动时返回 null。</summary>
    public RoslynScriptDiagnostic? ToDiagnostic(string source)
    {
        if (_location is null) return null;
        var text = SourceText.From(source);
        if (_location.Line > text.Lines.Count) return null;
        var line = text.Lines[_location.Line - 1];
        if (!string.Equals(line.ToString(), _lineText, StringComparison.Ordinal)) return null;
        var start = line.Start + _location.Column - 1;
        // 跨行语句只标到本行末尾。
        var end = _location.EndLine == _location.Line ? line.Start + _location.EndColumn - 1 : line.End;
        return new RoslynScriptDiagnostic(
            _exceptionType,
            DiagnosticSeverity.Error,
            _message,
            start,
            end - start,
            _location.Line,
            _location.Column,
            _location.SourceName,
            RoslynScriptDiagnosticOrigin.Runtime);
    }
}
