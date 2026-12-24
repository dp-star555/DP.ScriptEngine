using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ScriptEngine.Compilation;

/// <summary>
/// 在每个循环体开头加上 <see cref="ScriptLoopGuard"/> 判断后的源码。插入的文字不含换行，行号不变，只有同一行后面的列会移动。
/// </summary>
internal sealed class LoopGuardedSource
{
    /// <summary>循环体开头执行的判断。</summary>
    internal const string Guard =
        "if(global::ScriptEngine.ScriptLoopGuard.Pending!=0)global::ScriptEngine.ScriptLoopGuard.Check();";

    private readonly SourceText _original;
    private readonly SourceText _guarded;
    private readonly IReadOnlyList<Insertion> _insertions;

    private LoopGuardedSource(SourceText original, SourceText guarded, IReadOnlyList<Insertion> insertions, bool hasEmptyLoop)
    {
        _original = original;
        _guarded = guarded;
        _insertions = insertions;
        HasEmptyLoop = hasEmptyLoop;
    }

    /// <summary>有 while(x); 这样的空循环体：加上判断后编译器不再给出“可能误写的空语句”警告。</summary>
    public bool HasEmptyLoop { get; }

    /// <summary>生成加了判断的语法树；没有循环时返回 null，直接使用原来的语法树。</summary>
    public static (LoopGuardedSource Source, SyntaxTree Tree)? Create(SyntaxTree tree, CancellationToken cancellationToken = default)
    {
        var insertions = new List<Insertion>();
        var hasEmptyLoop = false;
        // finally 里的循环在收尾，不打断。
        foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes(node => node is not FinallyClauseSyntax))
        {
            if (GetLoopBody(node) is not { } body) continue;
            if (body is BlockSyntax block)
            {
                insertions.Add(new Insertion(block.OpenBraceToken.Span.End, Guard, node.Span));
                continue;
            }
            hasEmptyLoop |= body is EmptyStatementSyntax;
            insertions.Add(new Insertion(body.SpanStart, "{" + Guard, node.Span));
            insertions.Add(new Insertion(body.Span.End, "}", node.Span));
        }
        if (insertions.Count == 0) return null;

        var original = tree.GetText(cancellationToken);
        // 位置相同时保持先后：嵌套循环外层的 { 在前；} 不分先后。
        var ordered = insertions.OrderBy(item => item.Position).ToArray();
        var source = original.ToString();
        var builder = new StringBuilder(source.Length + ordered.Sum(item => item.Text.Length));
        var copied = 0;
        foreach (var insertion in ordered)
        {
            builder.Append(source, copied, insertion.Position - copied).Append(insertion.Text);
            copied = insertion.Position;
        }
        builder.Append(source, copied, source.Length - copied);
        var guarded = SourceText.From(builder.ToString(), Encoding.UTF8);
        return (new LoopGuardedSource(original, guarded, ordered, hasEmptyLoop),
            CSharpSyntaxTree.ParseText(guarded, RoslynCompilationFactory.ParseOptions, tree.FilePath, cancellationToken));
    }

    /// <summary>循环语句的循环体；不是循环时返回 null。</summary>
    internal static StatementSyntax? GetLoopBody(SyntaxNode node) => node switch
    {
        WhileStatementSyntax loop => loop.Statement,
        DoStatementSyntax loop => loop.Statement,
        ForStatementSyntax loop => loop.Statement,
        CommonForEachStatementSyntax loop => loop.Statement,
        _ => null
    };

    /// <summary>把编译产物里的位置换回用户源码；落在插入的判断上时返回那个循环的位置。</summary>
    public LinePositionSpan ToOriginal(LinePositionSpan guarded)
    {
        var start = _guarded.Lines.GetPosition(guarded.Start);
        var shift = 0;
        foreach (var insertion in _insertions)
        {
            var position = insertion.Position + shift;
            if (position > start) break;
            if (start < position + insertion.Text.Length)
            {
                var loop = _original.Lines.GetLinePositionSpan(insertion.Loop);
                return new LinePositionSpan(loop.Start, _original.Lines.GetLinePosition(
                    Math.Min(insertion.Loop.End, _original.Lines[loop.Start.Line].End)));
            }
            shift += insertion.Text.Length;
        }
        return new LinePositionSpan(Position(guarded.Start), Position(guarded.End));
    }

    private LinePosition Position(LinePosition guarded)
    {
        var offset = _guarded.Lines.GetPosition(guarded);
        var shift = 0;
        foreach (var insertion in _insertions)
        {
            if (insertion.Position + shift + insertion.Text.Length > offset) break;
            shift += insertion.Text.Length;
        }
        return _original.Lines.GetLinePosition(Math.Min(offset - shift, _original.Length));
    }

    private sealed record Insertion(int Position, string Text, TextSpan Loop);
}
