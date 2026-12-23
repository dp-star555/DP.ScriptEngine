using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using ScriptEngine.Compilation;

namespace ScriptEngine.Language;

/// <summary>
/// 整理缩进和词间空格，不增删换行，因此空行、单行写法和注释都保持原样。
/// 语句和成员按所在的大括号缩进；折行的表达式随所在语句整体移动，保留用户自己的对齐。
/// </summary>
internal static class ScriptSourceFormatter
{
    /// <summary>格式化需要的修改，按位置排列；源码有语法错误时为空，避免按错误的结构移动代码。</summary>
    public static IReadOnlyList<RoslynScriptTextChange> GetChanges(string source, int indentSize)
    {
        var root = CSharpSyntaxTree.ParseText(source, RoslynCompilationFactory.ParseOptions).GetRoot();
        if (root.ContainsDiagnostics && root.GetDiagnostics().Any(item => item.Severity == DiagnosticSeverity.Error))
            return Array.Empty<RoslynScriptTextChange>();
        var changes = new List<RoslynScriptTextChange>();
        AddSpacing(root, changes);
        new Indenter(root, indentSize).AddChanges(changes);
        AddTrailingWhitespace(root, changes);
        changes.Sort((left, right) => left.Start.CompareTo(right.Start));
        var formatted = Apply(source, changes);
        // 格式化只能动空白；万一改变了代码结构，宁可不改。
        return Tokens(root).SequenceEqual(Tokens(CSharpSyntaxTree.ParseText(formatted, RoslynCompilationFactory.ParseOptions).GetRoot()))
            ? changes
            : Array.Empty<RoslynScriptTextChange>();
    }

    private static IEnumerable<(int Kind, string Text)> Tokens(SyntaxNode root) =>
        root.DescendantTokens().Select(token => (token.RawKind, token.Text));

    private static string Apply(string source, IReadOnlyList<RoslynScriptTextChange> changes) =>
        SourceText.From(source)
            .WithChanges(changes.Select(change => new TextChange(new TextSpan(change.Start, change.Length), change.NewText)))
            .ToString();

    /// <summary>同一行里相邻两个词之间该不该有空格，以 Roslyn 规范化后的结果为准。</summary>
    private static void AddSpacing(SyntaxNode root, List<RoslynScriptTextChange> changes)
    {
        using var normalized = root.NormalizeWhitespace(elasticTrivia: false).DescendantTokens().GetEnumerator();
        var text = root.SyntaxTree.GetText();
        SyntaxToken previous = default;
        SyntaxToken previousNormalized = default;
        foreach (var token in root.DescendantTokens())
        {
            if (!normalized.MoveNext()) return;
            var start = previous.Span.End;
            var length = token.SpanStart - start;
            if (!previous.IsKind(SyntaxKind.None) && !token.IsKind(SyntaxKind.EndOfFileToken)
                && !previous.IsKind(SyntaxKind.DotDotToken) && !token.IsKind(SyntaxKind.DotDotToken)
                && previous.TrailingTrivia.All(IsWhitespace) && token.LeadingTrivia.All(IsWhitespace)
                && !IsInsideInterpolation(token))
            {
                var spaced = NeedsSpace(previous, token)
                             ?? previousNormalized.TrailingTrivia.Count + normalized.Current.LeadingTrivia.Count > 0;
                var actual = text.ToString(new TextSpan(start, length));
                var expected = spaced ? " " : string.Empty;
                if (actual != expected) changes.Add(new RoslynScriptTextChange(start, length, expected));
            }
            previous = token;
            previousNormalized = normalized.Current;
        }
    }

    private static bool IsWhitespace(SyntaxTrivia trivia) => trivia.IsKind(SyntaxKind.WhitespaceTrivia);

    /// <summary>词在内插字符串中间（起始引号除外）；那里的空白可能是字符串内容。</summary>
    private static bool IsInsideInterpolation(SyntaxToken token) =>
        token.Parent!.AncestorsAndSelf().Any(node => node is InterpolatedStringExpressionSyntax && node.SpanStart < token.SpanStart);

    private static void AddTrailingWhitespace(SyntaxNode root, List<RoslynScriptTextChange> changes)
    {
        var text = root.SyntaxTree.GetText();
        foreach (var trivia in root.DescendantTrivia())
            if (IsWhitespace(trivia) && trivia.Span.End < text.Length && text[trivia.Span.End] is '\r' or '\n')
                changes.Add(new RoslynScriptTextChange(trivia.SpanStart, trivia.Span.Length, string.Empty));
    }

    /// <summary>规范化结果与 Visual Studio 默认风格不一致的地方；返回 null 表示按规范化结果。</summary>
    private static bool? NeedsSpace(SyntaxToken left, SyntaxToken right)
    {
        if (left.IsKind(SyntaxKind.SemicolonToken) && right.Parent is ForStatementSyntax) return true;
        if (left.Kind() is SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken
            || right.Kind() is SyntaxKind.CloseParenToken or SyntaxKind.CloseBracketToken or SyntaxKind.CommaToken or SyntaxKind.DotToken
                or SyntaxKind.SemicolonToken
            || left.IsKind(SyntaxKind.OmittedTypeArgumentToken) || right.IsKind(SyntaxKind.OmittedTypeArgumentToken)
            || right.Parent is PostfixUnaryExpressionSyntax or TypeArgumentListSyntax && !left.IsKind(SyntaxKind.CommaToken)
            || right.IsKind(SyntaxKind.OpenParenToken) && right.Parent is ArgumentListSyntax or ParameterListSyntax { Parent: not LambdaExpressionSyntax }
            || right.IsKind(SyntaxKind.OpenBracketToken) && left.Parent is NullableTypeSyntax)
            return false;
        if (left.Kind() is SyntaxKind.OpenBraceToken or SyntaxKind.IsKeyword or SyntaxKind.WhenKeyword or SyntaxKind.AndKeyword
                or SyntaxKind.OrKeyword or SyntaxKind.NotKeyword or SyntaxKind.InKeyword or SyntaxKind.ReturnKeyword
            || right.Kind() is SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken or SyntaxKind.IsKeyword or SyntaxKind.AsKeyword
                or SyntaxKind.WhenKeyword or SyntaxKind.AndKeyword or SyntaxKind.OrKeyword or SyntaxKind.InKeyword or SyntaxKind.WithKeyword or SyntaxKind.SwitchKeyword
            || right.Parent is ParenthesizedVariableDesignationSyntax && right.IsKind(SyntaxKind.OpenParenToken))
            return true;
        return null;
    }

    /// <summary>按语法结构计算每一行的缩进；从上到下处理，内层直接用外层已经算好的结果。</summary>
    private sealed class Indenter
    {
        private readonly SyntaxNode _root;
        private readonly SourceText _text;
        private readonly int _size;
        private readonly int[] _old;
        private readonly int[] _new;

        // 以词或注释开头、可以调整的行；多行字符串的内容和预处理指令不动。
        private readonly bool[] _movable;

        public Indenter(SyntaxNode root, int indentSize)
        {
            _root = root;
            _text = root.SyntaxTree.GetText();
            _size = Math.Max(1, indentSize);
            _old = _text.Lines.Select(line => CountColumns(line.ToString())).ToArray();
            _new = (int[])_old.Clone();
            _movable = new bool[_old.Length];
        }

        public void AddChanges(List<RoslynScriptTextChange> changes)
        {
            foreach (var token in _root.DescendantTokens())
            {
                var line = Line(token);
                var first = IsFirstOnLine(token.SpanStart) && !token.IsKind(SyntaxKind.EndOfFileToken) && !IsInsideInterpolation(token);
                if (first)
                {
                    _movable[line] = true;
                    _new[line] = Math.Max(0, GetIndent(token, line));
                }
                foreach (var trivia in token.LeadingTrivia)
                    if (IsMovable(trivia) && IsFirstOnLine(trivia.FullSpan.Start))
                        SetComment(trivia, token.IsKind(SyntaxKind.EndOfFileToken) ? 0
                            : IsClose(token) && OpenBrace(token.Parent) is { } open ? _new[Line(open)] + _size
                            : _new[line]);
            }
            for (var index = 0; index < _new.Length; index++)
            {
                var content = _text.Lines[index].ToString();
                var width = content.Length - content.TrimStart(' ', '\t').Length;
                var expected = new string(' ', _new[index]);
                if (_movable[index] && content.Substring(0, width) != expected)
                    changes.Add(new RoslynScriptTextChange(_text.Lines[index].Start, width, expected));
            }
        }

        private int GetIndent(SyntaxToken token, int line)
        {
            var parent = token.Parent!;
            if (IsClose(token) && OpenBrace(parent) is { } open) return _new[Line(open)];
            var node = parent;
            while (node.Parent is not null && node.Parent.GetFirstToken() == token) node = node.Parent;
            var container = node.Parent;
            if (OpenBrace(parent) == token && BraceOwner(parent) is { } owner)
                return GetBraceIndent(owner, line);
            if (parent is DoStatementSyntax && token.IsKind(SyntaxKind.WhileKeyword)) return _new[Line(parent.GetFirstToken())];
            switch (container)
            {
                case null or CompilationUnitSyntax or FileScopedNamespaceDeclarationSyntax:
                    return 0;
                case SwitchSectionSyntax section:
                    return _new[Line(section.GetFirstToken())]
                        + (node is not StatementSyntax || node is BlockSyntax && AreAligned(line, Line(section.GetFirstToken())) ? 0 : _size);
                case ElseClauseSyntax or CatchClauseSyntax or FinallyClauseSyntax when node is StatementSyntax:
                case IfStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax
                    or UsingStatementSyntax or LockStatementSyntax or FixedStatementSyntax when node is StatementSyntax:
                    // 连着写的 using、foreach 等可以左对齐。
                    var outer = Line(container.GetFirstToken());
                    return _new[outer] + (container.IsKind(node.Kind()) && AreAligned(line, outer) ? 0 : _size);
                case IfStatementSyntax or TryStatementSyntax when node is ElseClauseSyntax or CatchClauseSyntax or FinallyClauseSyntax:
                    return _new[Line(container.GetFirstToken())];
            }
            if (node is not LabeledStatementSyntax && OpenBrace(container) is { } brace && token.SpanStart > brace.SpanStart
                && (container is not ExpressionSyntax || IsLastOnLine(brace)))
                return _new[Line(brace)] + _size;
            // 特性下面的声明和特性对齐。
            if (token.GetPreviousToken().Parent is AttributeListSyntax { Parent: { } declaration }
                && declaration is MemberDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax)
                return _new[Line(declaration.GetFirstToken())];

            // 折行的表达式：随所在语句移动，保留用户自己的对齐；完全没有缩进时补一级。
            var closes = token.IsKind(SyntaxKind.CloseParenToken) || token.IsKind(SyntaxKind.CloseBracketToken);
            var statement = StartLine(parent, line, onlyStatements: true);
            if (statement >= 0 && _old[line] <= _old[statement] && !closes && !IsMultiline(token)) return _new[statement] + _size;
            var anchor = StartLine(parent, line, onlyStatements: false);
            return anchor < 0 ? _old[line] : _old[line] + _new[anchor] - _old[anchor];
        }

        /// <summary>单独成行的左大括号：与所属结构对齐；初始化器和 lambda 也可以与整条语句对齐，或保留用户的缩进。</summary>
        private int GetBraceIndent(SyntaxNode owner, int line)
        {
            var start = Line(owner.GetFirstToken());
            if (owner is not (ExpressionSyntax or EqualsValueClauseSyntax or ArrowExpressionClauseSyntax or ArgumentSyntax or ReturnStatementSyntax)) return _new[start];
            var statement = StartLine(owner, line, onlyStatements: true);
            if (statement >= 0 && AreAligned(line, statement)) return _new[statement];
            return _old[line] > _old[start] ? _old[line] + _new[start] - _old[start] : _new[start];
        }

        /// <summary>用户有意把两行左对齐；全文都顶格时不算。</summary>
        private bool AreAligned(int line, int other) => _old[line] == _old[other] && (_old[other] > 0 || _new[other] == 0);

        /// <summary>包含该词、并且从更靠前的行开始的最内层结构所在行；没有时返回 -1。</summary>
        private int StartLine(SyntaxNode node, int line, bool onlyStatements)
        {
            foreach (var ancestor in node.AncestorsAndSelf())
            {
                if (onlyStatements && ancestor is not (StatementSyntax or MemberDeclarationSyntax)) continue;
                var start = Line(ancestor.GetFirstToken());
                if (start < line) return start;
            }
            return -1;
        }

        /// <summary>单独成行的左大括号与谁对齐；普通代码块、集合里的元素返回 null，按所在位置缩进。</summary>
        private static SyntaxNode? BraceOwner(SyntaxNode node) => node switch
        {
            BlockSyntax { Parent: BlockSyntax or SwitchSectionSyntax or GlobalStatementSyntax or LabeledStatementSyntax } => null,
            InitializerExpressionSyntax { Parent: InitializerExpressionSyntax } or CollectionExpressionSyntax { Parent: CollectionElementSyntax } => null,
            BlockSyntax or AccessorListSyntax or InitializerExpressionSyntax or CollectionExpressionSyntax => node.Parent,
            BaseTypeDeclarationSyntax or NamespaceDeclarationSyntax or SwitchStatementSyntax or SwitchExpressionSyntax
                or AnonymousObjectCreationExpressionSyntax => node,
            _ => null
        };

        private static bool IsClose(SyntaxToken token) => token.IsKind(SyntaxKind.CloseBraceToken)
            || token.IsKind(SyntaxKind.CloseBracketToken) && token.Parent is CollectionExpressionSyntax;

        /// <summary>结构自己的左大括号，集合表达式则是左方括号。</summary>
        private static SyntaxToken? OpenBrace(SyntaxNode? node)
        {
            if (node is CollectionExpressionSyntax collection) return collection.OpenBracketToken;
            if (node is null) return null;
            foreach (var child in node.ChildNodesAndTokens())
                if (child.IsKind(SyntaxKind.OpenBraceToken)) return child.AsToken();
            return null;
        }

        private static bool IsMovable(SyntaxTrivia trivia) => trivia.Kind() is SyntaxKind.SingleLineCommentTrivia
            or SyntaxKind.MultiLineCommentTrivia or SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia
            or SyntaxKind.RegionDirectiveTrivia or SyntaxKind.EndRegionDirectiveTrivia;

        private void SetComment(SyntaxTrivia trivia, int indent)
        {
            var first = _text.Lines.GetLineFromPosition(trivia.FullSpan.Start).LineNumber;
            var last = _text.Lines.GetLineFromPosition(Math.Max(trivia.FullSpan.Start, trivia.FullSpan.End - 1)).LineNumber;
            var shift = indent - _old[first];
            for (var line = first; line <= last; line++)
            {
                // /* */ 的后续行保持与首行的相对位置，/// 的每一行都对齐。
                _movable[line] = _text.Lines[line].ToString().Trim().Length > 0;
                _new[line] = line == first || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ? indent : Math.Max(0, _old[line] + shift);
            }
        }

        private int Line(SyntaxToken token) => _text.Lines.GetLineFromPosition(token.SpanStart).LineNumber;

        private bool IsMultiline(SyntaxToken token) => _text.Lines.GetLineFromPosition(token.Span.End).LineNumber != Line(token);

        private bool IsFirstOnLine(int position)
        {
            while (position > 0 && _text[position - 1] is ' ' or '\t') position--;
            return position == 0 || _text[position - 1] is '\r' or '\n';
        }

        private bool IsLastOnLine(SyntaxToken token) =>
            token.TrailingTrivia.Any(SyntaxKind.EndOfLineTrivia);

        private int CountColumns(string line)
        {
            var columns = 0;
            foreach (var character in line)
            {
                if (character == ' ') columns++;
                else if (character == '\t') columns += _size - columns % _size;
                else break;
            }
            return columns;
        }
    }
}
