using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using ScriptEngine.Debugging;

namespace ScriptEngine.Compilation;

/// <summary>
/// 断点调试用的语法树：断点处加上停下的代码，循环体开头加上取消判断。
/// 插入的代码单独占行，用 #line 把后面的位置接回用户源码，调试器里看到的行列与用户源码一致。
/// </summary>
internal sealed class DebugInstrumentedSource
{
    // 超过插入代码的长度即可：这一行里从这个列之前开始的语句都对应到整条用户语句。
    private const int WholeLine = 60000;

    private readonly SourceText _text;
    private readonly string _path;
    private readonly SortedDictionary<int, Insertion> _insertions = new();

    private DebugInstrumentedSource(SourceText text, string path)
    {
        _text = text;
        _path = path;
    }

    /// <summary>生成语法树；没有断点和循环时内容与用户源码相同。</summary>
    public static (SyntaxTree Tree, bool HasEmptyLoop) Create(
        SyntaxTree tree,
        string path,
        IReadOnlyList<ScriptBreakpointLine> breakpoints,
        CancellationToken cancellationToken = default)
    {
        var source = new DebugInstrumentedSource(tree.GetText(cancellationToken), path);
        var root = tree.GetRoot(cancellationToken);
        var stops = breakpoints
            .Select(item => (item.Id, Statement: FindStatement(root, source._text, item.Line - 1)))
            .Where(item => item.Statement is not null)
            .GroupBy(item => item.Statement!, item => item.Id)
            .ToDictionary(group => group.Key, group => group.First());
        var hasEmptyLoop = false;
        // 插值字符串里不能换行写指令，那里的循环和断点不处理。
        foreach (var node in root.DescendantNodes(node => node is not InterpolatedStringExpressionSyntax))
        {
            if (LoopGuardedSource.GetLoopBody(node) is { } body && !IsInFinally(node))
            {
                hasEmptyLoop |= body is EmptyStatementSyntax;
                if (body is BlockSyntax block) source.At(block.OpenBraceToken.Span.End).Hidden(LoopGuardedSource.Guard);
                else source.Wrap(body, LoopGuardedSource.Guard);
            }
            if (node is StatementSyntax statement && stops.TryGetValue(statement, out var id))
            {
                if (statement.Parent is not (BlockSyntax or SwitchSectionSyntax or GlobalStatementSyntax)) source.Wrap(statement, string.Empty);
                source.At(statement.SpanStart).Breaks.Add((source.GetStopSpan(statement), CreateStop(id)));
            }
        }
        source.KeepStatementSpans(root);
        var text = SourceText.From(source.Build(), Encoding.UTF8);
        return (CSharpSyntaxTree.ParseText(text, RoslynCompilationFactory.ParseOptions, path, cancellationToken), hasEmptyLoop);
    }

    /// <summary>某一行的断点实际停下的行，都从 1 开始。</summary>
    public static int? GetBreakpointLine(SyntaxTree tree, int line)
    {
        var text = tree.GetText();
        return FindStatement(tree.GetRoot(), text, line - 1) is { } statement
            ? text.Lines.GetLineFromPosition(statement.SpanStart).LineNumber + 1
            : null;
    }

    /// <summary>循环体里某个位置所在循环的语句头。</summary>
    public static LinePositionSpan? FindLoop(SyntaxTree tree, LinePosition position)
    {
        var text = tree.GetText();
        var offset = text.Lines.GetPosition(position);
        var loop = tree.GetRoot().DescendantNodes()
            .LastOrDefault(node => LoopGuardedSource.GetLoopBody(node) is { } body && body.Span.Contains(offset));
        if (loop is null) return null;
        var start = text.Lines.GetLineFromPosition(loop.SpanStart);
        return text.Lines.GetLinePositionSpan(TextSpan.FromBounds(loop.SpanStart, Math.Min(loop.Span.End, start.End)));
    }

    /// <summary>某一行（从 0 开始）的断点对应的语句：这一行开始的语句，其次是跨过这一行的语句，再次是同一个方法里后面第一条语句。</summary>
    private static StatementSyntax? FindStatement(SyntaxNode root, SourceText text, int line)
    {
        if (line < 0 || line >= text.Lines.Count) return null;
        StatementSyntax? containing = null;
        StatementSyntax? following = null;
        foreach (var statement in root.DescendantNodes(node => node is not InterpolatedStringExpressionSyntax).OfType<StatementSyntax>())
        {
            if (statement is BlockSyntax or LocalFunctionStatementSyntax || statement.IsMissing) continue;
            var start = text.Lines.GetLineFromPosition(statement.SpanStart).LineNumber;
            if (start == line) return statement;
            if (start > line)
            {
                following = statement;
                break;
            }
            if (text.Lines.GetLineFromPosition(statement.Span.End).LineNumber >= line) containing = statement;
        }
        if (containing is not null && (following is null || !containing.Span.Contains(following.Span)) && !HasBlock(containing)) return containing;
        if (following is null) return null;
        var body = following.Ancestors().FirstOrDefault(node => node is MemberDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax);
        return body is not null && text.Lines.GetLineFromPosition(body.SpanStart).LineNumber <= line ? following : null;

        // 里面有语句块时，后面没有语句的行是右花括号。
        static bool HasBlock(StatementSyntax statement) => statement.DescendantNodes().Any(node => node is BlockSyntax or SwitchSectionSyntax);
    }

    private static bool IsInFinally(SyntaxNode node) => node.Ancestors().Any(item => item is FinallyClauseSyntax);

    // 直接写在脚本里调用，调试器停下时当前位置就是脚本的这一行。
    private static string CreateStop(long id)
    {
        var literal = id.ToString(CultureInfo.InvariantCulture) + "L";
        return "if(global::ScriptEngine.ScriptBreakpointHook.ShouldBreak(" + literal + "))"
            + "if(global::System.Diagnostics.Debugger.IsAttached)global::System.Diagnostics.Debugger.Break();"
            // Launch 附加成功时自己就会停下；它的返回值不可靠，以是否真的附加上为准。
            + "else{if(global::ScriptEngine.ScriptBreakpointHook.CanLaunchDebugger)global::System.Diagnostics.Debugger.Launch();"
            + "if(!global::System.Diagnostics.Debugger.IsAttached)global::ScriptEngine.ScriptBreakpointHook.Suspend(" + literal + ");}";
    }

    private Insertion At(int position)
    {
        if (!_insertions.TryGetValue(position, out var insertion)) _insertions[position] = insertion = new Insertion();
        return insertion;
    }

    private void Wrap(StatementSyntax statement, string code)
    {
        At(statement.SpanStart).Hidden("{" + code);
        At(statement.Span.End).Closing += "}";
    }

    /// <summary>断点停下时标出的范围：普通语句是整句，带语句体的只到语句头。</summary>
    private TextSpan GetStopSpan(StatementSyntax statement)
    {
        var end = statement switch
        {
            IfStatementSyntax item => item.CloseParenToken.Span.End,
            WhileStatementSyntax item => item.CloseParenToken.Span.End,
            ForStatementSyntax item => item.CloseParenToken.Span.End,
            CommonForEachStatementSyntax item => item.CloseParenToken.Span.End,
            SwitchStatementSyntax item => item.OpenBraceToken.GetPreviousToken().Span.End,
            LockStatementSyntax item => item.CloseParenToken.Span.End,
            UsingStatementSyntax item => item.CloseParenToken.Span.End,
            FixedStatementSyntax item => item.CloseParenToken.Span.End,
            DoStatementSyntax or TryStatementSyntax or CheckedStatementSyntax or UnsafeStatementSyntax => statement.GetFirstToken().Span.End,
            _ => statement.Span.End
        };
        return TextSpan.FromBounds(statement.SpanStart, end);
    }

    /// <summary>语句里的委托插入了代码时，语句自己的结束行会跟着后移，单独写明它的范围。</summary>
    private void KeepStatementSpans(SyntaxNode root)
    {
        foreach (var position in _insertions.Keys.ToArray())
        {
            foreach (var statement in root.FindToken(position).Parent!.AncestorsAndSelf().OfType<StatementSyntax>())
            {
                if (statement.SpanStart < position && position < statement.Span.End
                    && statement is ExpressionStatementSyntax or LocalDeclarationStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax or YieldStatementSyntax)
                    At(statement.SpanStart).Whole = statement.Span;
            }
        }
    }

    private string Build()
    {
        var source = _text.ToString();
        var builder = new StringBuilder(source.Length + _insertions.Count * 256);
        var copied = 0;
        foreach (var item in _insertions)
        {
            builder.Append(source, copied, item.Key - copied);
            copied = item.Key;
            var (position, insertion) = (item.Key, item.Value);
            if (insertion.Closing.Length + insertion.Opening.Length > 0)
                builder.Append("\n#line hidden\n").Append(insertion.Closing).Append(insertion.Opening);
            foreach (var (span, code) in insertion.Breaks)
                AppendSpan(builder, span, WholeLine).Append(code);
            var start = _text.Lines.GetLinePosition(position);
            if (insertion.Whole is { } whole) AppendSpan(builder, whole, start.Character + 1);
            else builder.Append("\n#line ").Append(start.Line + 1).Append(" \"").Append(_path).Append("\"\n");
            builder.Append(' ', start.Character);
        }
        return builder.Append(source, copied, source.Length - copied).ToString();
    }

    private StringBuilder AppendSpan(StringBuilder builder, TextSpan span, int offset)
    {
        // 指令里的结束列包含最后一个字符，所以不用再加 1。
        var lines = _text.Lines.GetLinePositionSpan(span);
        return builder.Append(FormattableString.Invariant(
            $"\n#line ({lines.Start.Line + 1},{lines.Start.Character + 1})-({lines.End.Line + 1},{lines.End.Character}) {offset} \"{_path}\"\n"));
    }

    private sealed class Insertion
    {
        /// <summary>前面的语句补上的右花括号。</summary>
        public string Closing { get; set; } = string.Empty;

        public string Opening { get; private set; } = string.Empty;

        public List<(TextSpan Span, string Code)> Breaks { get; } = new();

        /// <summary>从这里开始的语句的完整范围。</summary>
        public TextSpan? Whole { get; set; }

        public void Hidden(string code) => Opening += code;
    }
}
