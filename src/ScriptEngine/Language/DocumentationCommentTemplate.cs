using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ScriptEngine.Language;

/// <summary>在类型或成员上一行输入 /// 后补全的注释模板。</summary>
/// <param name="Text">接在 /// 后面插入的文字。</param>
/// <param name="CaretOffset">插入后光标相对插入位置的偏移，停在 summary 里。</param>
internal sealed record DocumentationCommentTemplate(string Text, int CaretOffset)
{
    /// <summary>光标刚输入完第三个斜杠时生成模板；这一行下面不是声明，或已经有注释时返回 null。</summary>
    public static DocumentationCommentTemplate? Create(string source, int caret)
    {
        var lineStart = caret == 0 ? 0 : source.LastIndexOf('\n', caret - 1) + 1;
        var lineEnd = source.IndexOf('\n', caret);
        if (lineEnd < 0 || source.Substring(lineStart, caret - lineStart).Trim() != "///" || source.Substring(caret, lineEnd - caret).Trim().Length > 0) return null;
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var token = root.FindToken(lineEnd, findInsideTrivia: false);
        if (token.SpanStart < lineEnd) token = token.GetNextToken();
        var declaration = token.Parent?.AncestorsAndSelf()
            .Where(node => node.SpanStart == token.SpanStart)
            .LastOrDefault(node => node is MemberDeclarationSyntax and not (BaseNamespaceDeclarationSyntax or GlobalStatementSyntax or IncompleteMemberSyntax) or LocalFunctionStatementSyntax or EnumMemberDeclarationSyntax);
        if (declaration is null) return null;
        // 上面已经有 /// 时是在续写注释。
        var comments = declaration.GetLeadingTrivia().ToFullString().Split('\n').Count(line => line.TrimStart().StartsWith("///", StringComparison.Ordinal));
        if (comments > 1) return null;

        var newLine = source[Math.Max(0, lineEnd - 1)] == '\r' ? "\r\n" : "\n";
        var prefix = newLine + source.Substring(lineStart, source.IndexOf('/', lineStart) - lineStart) + "/// ";
        var text = new StringBuilder(" <summary>").Append(prefix);
        var caretOffset = text.Length;
        text.Append(prefix).Append("</summary>");
        var (typeParameters, parameters, returnType) = declaration switch
        {
            MethodDeclarationSyntax item => (item.TypeParameterList, (BaseParameterListSyntax?)item.ParameterList, item.ReturnType),
            LocalFunctionStatementSyntax item => (item.TypeParameterList, item.ParameterList, item.ReturnType),
            DelegateDeclarationSyntax item => (item.TypeParameterList, item.ParameterList, item.ReturnType),
            BaseMethodDeclarationSyntax item => (null, item.ParameterList, null),
            IndexerDeclarationSyntax item => (null, item.ParameterList, item.Type),
            TypeDeclarationSyntax item => (item.TypeParameterList, item.ParameterList, null),
            _ => (null, null, null)
        };
        foreach (var parameter in typeParameters?.Parameters ?? default) text.Append(prefix).Append($"<typeparam name=\"{parameter.Identifier.ValueText}\"></typeparam>");
        foreach (var parameter in parameters?.Parameters ?? default) text.Append(prefix).Append($"<param name=\"{parameter.Identifier.ValueText}\"></param>");
        if (returnType is not null and not PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword }) text.Append(prefix).Append("<returns></returns>");
        return new DocumentationCommentTemplate(text.ToString(), caretOffset);
    }
}
