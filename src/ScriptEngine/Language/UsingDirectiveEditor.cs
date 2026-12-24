using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ScriptEngine.Language;

/// <summary>读取和修改文件开头的 using；只增删有变化的行，注释、预处理指令和其他代码保持原样。</summary>
internal static class UsingDirectiveEditor
{
    /// <summary>文件里的 using 项，去掉重复。</summary>
    public static IReadOnlyList<string> GetEntries(string source) =>
        CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot().Usings
            .Select(Format)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>把 using 换成给出的项：多余的整行删除，缺少的加在已有 using 后面。</summary>
    public static string SetEntries(string source, IEnumerable<string> entries)
    {
        var missing = new HashSet<string>(
            entries.Select(item => item?.Trim() ?? string.Empty).Where(item => item.Length > 0).Select(item => Format(Parse(item))),
            StringComparer.Ordinal);
        var text = SourceText.From(source);
        var root = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
        var changes = new List<TextChange>();
        var kept = new List<UsingDirectiveSyntax>();
        foreach (var item in root.Usings)
        {
            if (missing.Remove(Format(item))) kept.Add(item);
            else changes.Add(new TextChange(GetRemovalSpan(text, item), string.Empty));
        }
        if (missing.Count > 0)
        {
            var newLine = source.Contains("\r\n") ? "\r\n" : source.Contains('\n') ? "\n" : Environment.NewLine;
            // 写在 #if 里面的 using 只在条件成立时有效，新的不能跟在它后面。
            var usable = kept.Where(item => GetConditionalDepth(root, item.SpanStart) == 0).ToArray();
            // global using 必须写在普通 using 前面。
            var added = missing.OrderBy(item => IsGlobal(item) ? 0 : 1).ThenBy(item => item, StringComparer.Ordinal).ToArray();
            if (usable.Length > 0)
            {
                AddLines(added.Where(IsGlobal), usable.LastOrDefault(item => IsGlobal(Format(item))) is { } last
                    ? GetLineEnd(text, last.Span.End)
                    : text.Lines.GetLineFromPosition(usable[0].SpanStart).Start);
                AddLines(added.Where(item => !IsGlobal(item)), GetLineEnd(text, usable[usable.Length - 1].Span.End));
            }
            else if (root.Externs.Count > 0)
            {
                AddLines(added, GetLineEnd(text, root.Externs.Last().Span.End));
            }
            else
            {
                var start = GetHeaderEnd(text, root);
                var separate = root.Usings.Count == 0 && start < text.Length && text.Lines.GetLineFromPosition(start).ToString().Trim().Length > 0;
                AddLines(separate ? added.Append(string.Empty) : added, start);
            }

            void AddLines(IEnumerable<string> items, int position)
            {
                var lines = string.Concat(items.Select(item => (item.Length == 0 ? item : Parse(item).ToString()) + newLine));
                if (lines.Length == 0) return;
                var onNewLine = position == 0 || text[position - 1] is '\n' or '\r';
                changes.Add(new TextChange(new TextSpan(position, 0), onNewLine ? lines : newLine + lines));
            }
        }
        return text.WithChanges(changes).ToString();
    }

    /// <summary>文件说明和开头的预处理指令之后的位置；紧挨着代码的注释属于代码，不算文件说明。</summary>
    private static int GetHeaderEnd(SourceText text, CompilationUnitSyntax root)
    {
        var token = root.GetFirstToken(includeZeroWidth: true);
        var result = 0;
        var depth = 0;
        var commentPending = false;
        foreach (var line in text.Lines.TakeWhile(line => line.Start < token.SpanStart))
        {
            var trivia = root.FindTrivia(line.Start + line.ToString().TakeWhile(char.IsWhiteSpace).Count());
            var content = line.ToString().Trim();
            if (trivia.IsDirective)
            {
                depth += GetDepthChange(trivia);
                if (depth > 0) continue;
                // #region 包着下面的代码，using 写在它前面。
                if (trivia.IsKind(SyntaxKind.RegionDirectiveTrivia)) break;
                result = line.EndIncludingLineBreak;
                commentPending = false;
            }
            else if (depth == 0 && content.Length > 0)
            {
                commentPending = true;
            }
            else if (depth == 0 && commentPending && IsTopLevel(root, line.Start))
            {
                result = line.EndIncludingLineBreak;
                commentPending = false;
            }
        }
        return result;
    }

    // 多行注释里面的空行不是注释的结尾。
    private static bool IsTopLevel(CompilationUnitSyntax root, int position) =>
        !root.FindTrivia(position).IsKind(SyntaxKind.MultiLineCommentTrivia);

    private static int GetConditionalDepth(CompilationUnitSyntax root, int position) =>
        root.DescendantTrivia().TakeWhile(item => item.SpanStart < position).Where(item => item.IsDirective).Sum(GetDepthChange);

    private static int GetDepthChange(SyntaxTrivia trivia) => trivia.Kind() switch
    {
        SyntaxKind.IfDirectiveTrivia => 1,
        SyntaxKind.EndIfDirectiveTrivia => -1,
        _ => 0
    };

    /// <summary>独占一行的 using 连同行尾注释整行删除；与其他代码同一行时只删这一句。</summary>
    private static TextSpan GetRemovalSpan(SourceText text, UsingDirectiveSyntax item)
    {
        var start = text.Lines.GetLineFromPosition(item.SpanStart).Start;
        var end = GetLineEnd(text, item.Span.End);
        var alone = text.ToString(TextSpan.FromBounds(start, item.SpanStart)).Trim().Length == 0
                    && item.GetTrailingTrivia().Span is var trailing && (trailing.IsEmpty ? item.Span.End : trailing.End) >= end;
        return alone ? TextSpan.FromBounds(start, end) : item.Span;
    }

    private static int GetLineEnd(SourceText text, int position) => text.Lines.GetLineFromPosition(position).EndIncludingLineBreak;

    private static bool IsGlobal(string entry) => entry.StartsWith("global ", StringComparison.Ordinal);

    private static string Format(UsingDirectiveSyntax item)
    {
        var prefix = item.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) ? "global " : string.Empty;
        if (item.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)) prefix += "static ";
        if (item.UnsafeKeyword.IsKind(SyntaxKind.UnsafeKeyword)) prefix += "unsafe ";
        // 别名可以指向元组、数组等任意类型，不一定是名称。
        var target = item.NamespaceOrType.WithoutTrivia().ToString();
        return prefix + (item.Alias is null ? target : item.Alias.Name + " = " + target);
    }

    private static UsingDirectiveSyntax Parse(string entry)
    {
        var text = entry.TrimEnd(';').TrimEnd();
        if (text.StartsWith("global ", StringComparison.Ordinal) && !text.StartsWith("global using ", StringComparison.Ordinal))
            text = "global using " + text.Substring("global ".Length);
        else if (!text.StartsWith("global using ", StringComparison.Ordinal) && !text.StartsWith("using ", StringComparison.Ordinal))
            text = "using " + text;
        var root = CSharpSyntaxTree.ParseText(text + ";").GetCompilationUnitRoot();
        if (root.Usings.Count != 1 || root.ContainsDiagnostics) throw new FormatException($"无效的 using 项：{entry}");
        return root.Usings[0].WithoutTrivia();
    }
}
