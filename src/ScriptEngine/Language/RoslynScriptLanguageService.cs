using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Xml.Linq;
using ScriptEngine.Compilation;

namespace ScriptEngine.Language;

/// <summary>为脚本编辑器提供诊断、基础语义补全和语义分类。</summary>
internal sealed class RoslynScriptLanguageService
{
    private readonly RoslynScriptAnalysisProvider _analysisProvider;
    private readonly object _syntacticTreeGate = new();
    private SyntaxTree? _latestSyntacticTree;

    public RoslynScriptLanguageService(RoslynScriptAnalysisProvider analysisProvider)
    {
        _analysisProvider = analysisProvider ?? throw new ArgumentNullException(nameof(analysisProvider));
    }

    private static readonly IReadOnlyList<RoslynScriptCompletionItem> KeywordCompletions =
        Enum.GetValues(typeof(SyntaxKind))
            .Cast<SyntaxKind>()
            .Where(SyntaxFacts.IsKeywordKind)
            .Select(SyntaxFacts.GetText)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct(StringComparer.Ordinal)
            .Select(text => new RoslynScriptCompletionItem(text, text, "C# 关键字", RoslynScriptCompletionKind.Keyword))
            .ToArray();

    /// <summary>同步获取诊断；仅保留给兼容调用，UI 应使用异步接口。</summary>
    public IReadOnlyList<RoslynScriptDiagnostic> GetDiagnostics(
        string? source,
        ScriptEnvironmentSnapshot environment,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return new[]
            {
                new RoslynScriptDiagnostic(
                    "CS0000",
                    DiagnosticSeverity.Error,
                    "C# 源代码不能为空。",
                    0,
                    0,
                    SourceName: "Program.cs")
            };
        }

        var analysis = _analysisProvider.Get(source, environment, cancellationToken);
        return analysis.GetDiagnostics(cancellationToken)
            .Concat(RoslynScriptSecurityPolicyEvaluator.Evaluate(
                analysis,
                environment.SecurityPolicy,
                cancellationToken))
            .ToArray();
    }

    /// <summary>获取多文件脚本项目诊断。</summary>
    public IReadOnlyList<RoslynScriptDiagnostic> GetProjectDiagnostics(
        IReadOnlyList<RoslynScriptSourceFile> files,
        ScriptEnvironmentSnapshot environment,
        CancellationToken cancellationToken)
    {
        var analysis = _analysisProvider.GetProject(files, environment, cancellationToken);
        return analysis.GetDiagnostics(cancellationToken)
            .Concat(RoslynScriptSecurityPolicyEvaluator.Evaluate(
                analysis,
                environment.SecurityPolicy,
                cancellationToken))
            .ToArray();
    }

    /// <summary>在后台线程获取诊断，避免阻塞 WinForms/WPF 消息循环。</summary>
    public Task<IReadOnlyList<RoslynScriptDiagnostic>> GetDiagnosticsAsync(
        string? source,
        ScriptEnvironmentSnapshot environment,
        CancellationToken cancellationToken) => Task.Run(
            () => GetDiagnostics(source, environment, cancellationToken),
            cancellationToken);

    /// <summary>异步获取光标位置的基础语义补全项。</summary>
    public Task<IReadOnlyList<RoslynScriptCompletionItem>> GetCompletionsAsync(
        string source,
        int caretIndex,
        ScriptEnvironmentSnapshot environment,
        IReadOnlyList<RoslynScriptContextItem> contextItems,
        CancellationToken cancellationToken) => Task.Run<IReadOnlyList<RoslynScriptCompletionItem>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var position = Clamp(caretIndex, 0, source.Length);
            var analysis = _analysisProvider.Get(source, environment, cancellationToken);
            return GetCompletions(
                source,
                position,
                analysis.PrimaryDocument,
                environment,
                contextItems,
                cancellationToken);
        }, cancellationToken);

    /// <summary>异步获取多文件项目中活动文件的跨文件语义补全。</summary>
    public Task<IReadOnlyList<RoslynScriptCompletionItem>> GetProjectCompletionsAsync(
        IReadOnlyList<RoslynScriptSourceFile> files,
        string activeFileName,
        int caretIndex,
        ScriptEnvironmentSnapshot environment,
        IReadOnlyList<RoslynScriptContextItem> contextItems,
        CancellationToken cancellationToken) => Task.Run<IReadOnlyList<RoslynScriptCompletionItem>>(() =>
        {
            var file = files.FirstOrDefault(item => string.Equals(item.FileName, activeFileName, StringComparison.OrdinalIgnoreCase))
                       ?? throw new ArgumentException($"脚本项目中不存在文件：{activeFileName}", nameof(activeFileName));
            var analysis = _analysisProvider.GetProject(files, environment, cancellationToken);
            var document = GetDocument(analysis, file.FileName);
            var position = Clamp(caretIndex, 0, file.Source.Length);
            return GetCompletions(file.Source, position, document, environment, contextItems, cancellationToken);
        }, cancellationToken);

    /// <summary>异步获取光标所在调用表达式的方法签名和当前参数。</summary>
    public Task<RoslynScriptSignatureHelp?> GetSignatureHelpAsync(
        string source,
        int caretIndex,
        ScriptEnvironmentSnapshot environment,
        CancellationToken cancellationToken) => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var position = Clamp(caretIndex, 0, source.Length);
            var analysis = _analysisProvider.Get(source, environment, cancellationToken);
            var tokenPosition = Math.Max(0, Math.Min(position == 0 ? 0 : position - 1, Math.Max(0, source.Length - 1)));
            var argumentList = analysis.Root.FindToken(tokenPosition, findInsideTrivia: true)
                .Parent?.AncestorsAndSelf()
                .OfType<BaseArgumentListSyntax>()
                .FirstOrDefault(list => list.SpanStart <= position);
            if (argumentList is null) return null;

            var methods = GetCallableSymbols(argumentList.Parent, analysis.SemanticModel, cancellationToken)
                .OfType<IMethodSymbol>()
                .Distinct<IMethodSymbol>(SymbolEqualityComparer.Default)
                .ToArray();
            if (methods.Length == 0) return null;

            var activeParameter = argumentList.Arguments.GetSeparators()
                .Count(separator => separator.SpanStart < position);
            var selected = methods
                .OrderBy(method => Math.Abs(method.Parameters.Length - (activeParameter + 1)))
                .ThenBy(method => method.Parameters.Length)
                .First();
            var documentation = GetDocumentationXml(selected);
            var parameters = selected.Parameters
                .Select(parameter => new RoslynScriptParameterInfo(
                    parameter.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    parameter.Name,
                    GetParameterDocumentation(documentation, parameter.Name)))
                .ToArray();
            var overloads = methods
                .Select(method => method.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            return new RoslynScriptSignatureHelp(
                selected.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                parameters,
                Math.Min(activeParameter, Math.Max(0, parameters.Length - 1)),
                argumentList.SpanStart,
                overloads,
                GetDocumentation(selected));
        }, cancellationToken);

    /// <summary>异步获取标识符、成员或类型的签名和 XML 文档摘要。</summary>
    public Task<RoslynScriptQuickInfo?> GetQuickInfoAsync(
        string source,
        int position,
        ScriptEnvironmentSnapshot environment,
        CancellationToken cancellationToken) => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Length == 0) return null;
            var analysis = _analysisProvider.Get(source, environment, cancellationToken);
            var effectivePosition = Clamp(position, 0, source.Length - 1);
            var token = analysis.Root.FindToken(effectivePosition, findInsideTrivia: true);
            if (!token.IsKind(SyntaxKind.IdentifierToken) || token.Parent is null) return null;
            var symbol = analysis.SemanticModel.GetSymbolInfo(token.Parent, cancellationToken).Symbol
                         ?? analysis.SemanticModel.GetDeclaredSymbol(token.Parent, cancellationToken);
            if (symbol is null) return null;
            return new RoslynScriptQuickInfo(
                symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                GetDocumentation(symbol),
                token.SpanStart,
                token.Span.Length);
        }, cancellationToken);

    /// <summary>光标所在标识符在当前文件里的全部出现位置；只有一处或不是标识符时为空。</summary>
    public Task<IReadOnlyList<RoslynScriptTextSpan>> GetOccurrencesAsync(
        string source,
        int position,
        ScriptEnvironmentSnapshot environment,
        CancellationToken cancellationToken) => Task.Run<IReadOnlyList<RoslynScriptTextSpan>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var analysis = _analysisProvider.Get(source, environment, cancellationToken);
            var root = analysis.Root;
            var caret = Clamp(position, 0, source.Length);
            var token = root.FindToken(caret);
            // 光标紧贴在词尾时也算在这个词上。
            if (!token.IsKind(SyntaxKind.IdentifierToken) || !token.Span.Contains(caret)) token = root.FindToken(Math.Max(0, caret - 1));
            if (!token.IsKind(SyntaxKind.IdentifierToken) || caret < token.SpanStart || caret > token.Span.End
                || Resolve(token) is not { } symbol)
                return Array.Empty<RoslynScriptTextSpan>();
            var spans = root.DescendantTokens()
                .Where(item => item.IsKind(SyntaxKind.IdentifierToken) && item.ValueText == token.ValueText
                               && SymbolEqualityComparer.Default.Equals(Resolve(item), symbol))
                .Select(item => new RoslynScriptTextSpan(item.SpanStart, item.Span.Length))
                .ToArray();
            return spans.Length > 1 ? spans : Array.Empty<RoslynScriptTextSpan>();

            ISymbol? Resolve(SyntaxToken identifier)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var found = analysis.SemanticModel.GetSymbolInfo(identifier.Parent!, cancellationToken).Symbol
                            ?? analysis.SemanticModel.GetDeclaredSymbol(identifier.Parent!, cancellationToken);
                // 构造函数和它的类型算同一个名字。
                return found is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
                    ? constructor.ContainingType.OriginalDefinition
                    : found?.OriginalDefinition;
            }
        }, cancellationToken);

    /// <summary>异步定位光标符号的源码定义；元数据符号返回只读描述位置。</summary>
    public Task<RoslynScriptDefinitionLocation?> GetDefinitionAsync(
        string source,
        int position,
        ScriptEnvironmentSnapshot environment,
        CancellationToken cancellationToken) => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Length == 0) return null;
            var analysis = _analysisProvider.Get(source, environment, cancellationToken);
            return GetDefinition(
                analysis,
                analysis.PrimaryDocument,
                Clamp(position, 0, source.Length - 1),
                cancellationToken);
        }, cancellationToken);

    /// <summary>异步定位多文件项目中活动文件符号的跨文件定义。</summary>
    public Task<RoslynScriptDefinitionLocation?> GetProjectDefinitionAsync(
        IReadOnlyList<RoslynScriptSourceFile> files,
        string activeFileName,
        int position,
        ScriptEnvironmentSnapshot environment,
        CancellationToken cancellationToken) => Task.Run(() =>
        {
            var file = files.FirstOrDefault(item => string.Equals(item.FileName, activeFileName, StringComparison.OrdinalIgnoreCase))
                       ?? throw new ArgumentException($"脚本项目中不存在文件：{activeFileName}", nameof(activeFileName));
            if (file.Source.Length == 0) return null;
            var analysis = _analysisProvider.GetProject(files, environment, cancellationToken);
            return GetDefinition(
                analysis,
                GetDocument(analysis, file.FileName),
                Clamp(position, 0, file.Source.Length - 1),
                cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// 仅根据语法树计算可立即显示的高亮，不创建 Compilation，也不读取平台程序集元数据。
    /// 编辑器先应用这批结果，再由后台语义分析补充类型、方法和属性颜色。
    /// </summary>
    public IReadOnlyList<RoslynScriptHighlightSpan> GetSyntacticHighlightSpans(
        string source,
        CancellationToken cancellationToken)
    {
        SyntaxTree tree;
        lock (_syntacticTreeGate)
        {
            tree = RoslynCompilationFactory.ParseUserSource(
                new RoslynScriptSourceFile("Program.cs", source ?? string.Empty),
                _latestSyntacticTree);
            _latestSyntacticTree = tree;
        }
        var spans = new List<RoslynScriptHighlightSpan>();
        foreach (var token in tree.GetRoot(cancellationToken).DescendantTokens())
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddTriviaHighlights(token.LeadingTrivia, spans);
            var kind = ClassifySyntacticToken(token);
            if (kind != RoslynScriptHighlightKind.Plain && token.Span.Length > 0)
                spans.Add(new RoslynScriptHighlightSpan(token.SpanStart, token.Span.Length, kind));
            AddTriviaHighlights(token.TrailingTrivia, spans);
        }
        return spans;
    }

    /// <summary>异步计算源码的完整语义高亮区间。</summary>
    public Task<IReadOnlyList<RoslynScriptHighlightSpan>> GetHighlightSpansAsync(
        string source,
        ScriptEnvironmentSnapshot environment,
        CancellationToken cancellationToken) => Task.Run<IReadOnlyList<RoslynScriptHighlightSpan>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var analysis = _analysisProvider.Get(source, environment, cancellationToken);
            var spans = new List<RoslynScriptHighlightSpan>();
            foreach (var token in analysis.Root.DescendantTokens())
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddTriviaHighlights(token.LeadingTrivia, spans);
                var kind = ClassifyToken(token, analysis.SemanticModel, cancellationToken);
                if (kind != RoslynScriptHighlightKind.Plain && token.Span.Length > 0)
                    spans.Add(new RoslynScriptHighlightSpan(token.SpanStart, token.Span.Length, kind));
                AddTriviaHighlights(token.TrailingTrivia, spans);
            }
            return spans;
        }, cancellationToken);

    private static IReadOnlyList<RoslynScriptCompletionItem> GetCompletions(
        string source,
        int position,
        RoslynScriptAnalysisDocument document,
        ScriptEnvironmentSnapshot environment,
        IReadOnlyList<RoslynScriptContextItem> contextItems,
        CancellationToken cancellationToken)
    {
        const int limit = 250;
        var prefixStart = RoslynScriptService.GetCompletionStart(source, position);
        var prefix = source.Substring(prefixStart, position - prefixStart);
        if (!AcceptsCompletion(document.Root, prefixStart, position)) return Array.Empty<RoslynScriptCompletionItem>();
        var token = document.Root.FindToken(Math.Max(0, prefixStart - 1), findInsideTrivia: true);
        var model = document.SemanticModel;
        var usingDirective = token.Parent?.FirstAncestorOrSelf<UsingDirectiveSyntax>();
        // 点号前面的部分：成员访问、命名空间限定名（using Vendor.Laser、Vendor.Laser.Device 变量）。
        var qualifier = token.IsKind(SyntaxKind.DotToken)
            ? token.Parent switch
            {
                MemberAccessExpressionSyntax access => access.Expression,
                QualifiedNameSyntax name => name.Left,
                _ => null
            }
            : null;
        var symbols = qualifier is not null
            ? LookupMembers(model, position, qualifier, token.Parent is QualifiedNameSyntax, cancellationToken)
            : usingDirective is not null
                ? model.LookupNamespacesAndTypes(position)
                : model.LookupSymbols(position);
        // 普通 using 只能写命名空间；using static 和别名后面可以是类型。
        if (usingDirective is { Alias: null } && !usingDirective.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
            symbols = symbols.Where(item => item is INamespaceSymbol).ToImmutableArray();

        // 说明文字要读 XML 注释，排好序后只为留下的候选生成。
        var candidates = symbols
            .Where(item => item.CanBeReferencedByName
                           && RoslynScriptCompletionMatcher.GetScore(item.Name, prefix) < int.MaxValue)
            .GroupBy(item => item.Name, StringComparer.Ordinal)
            .Select(group => (Item: new RoslynScriptCompletionItem(group.Key, group.Key, MatchPriority: GetPriority(group.First())),
                Symbol: (ISymbol?)group.First(), Count: group.Count()))
            .ToList();
        if (qualifier is null)
        {
            var keywords = KeywordCompletions.AsEnumerable();
            if (usingDirective is not null) keywords = keywords.Where(item => item.InsertionText == "static");
            else
            {
                Add(contextItems.Select(item => new RoslynScriptCompletionItem(
                    item.InsertionText,
                    item.InsertionText,
                    item.Description,
                    RoslynScriptCompletionKind.HostContext,
                    MatchPriority: 6)));
                if (prefix.Length >= 2) Add(GetUnimportedTypes(source, prefixStart, prefix, document, environment));
            }
            Add(keywords);
        }

        return candidates
            .OrderBy(entry => RoslynScriptCompletionMatcher.GetRank(entry.Item, prefix))
            .ThenBy(entry => entry.Item.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(entry =>
            {
                if (entry.Symbol is null) return entry.Item;
                cancellationToken.ThrowIfCancellationRequested();
                return ToCompletionItem(entry.Symbol, entry.Count - 1, entry.Item.MatchPriority);
            })
            .ToArray();

        void Add(IEnumerable<RoslynScriptCompletionItem> items) => candidates.AddRange(items
            .Where(item => RoslynScriptCompletionMatcher.GetScore(item.InsertionText, prefix) < int.MaxValue)
            .Select(item => (item, (ISymbol?)null, 1)));
    }

    /// <summary>注释、字符串里和正在给变量、参数、方法取名时不弹补全。</summary>
    private static bool AcceptsCompletion(SyntaxNode root, int prefixStart, int position)
    {
        if (position > 0 && IsComment(root.FindTrivia(position - 1)) && root.FindTrivia(position - 1) is var comment
            && (position < comment.Span.End || !comment.IsKind(SyntaxKind.MultiLineCommentTrivia)))
            return false;
        var token = root.FindToken(Math.Max(0, position - 1));
        if (token.SpanStart < position && ClassifySyntacticToken(token) == RoslynScriptHighlightKind.String
            && !token.IsKind(SyntaxKind.InterpolatedStringEndToken) && !token.IsKind(SyntaxKind.InterpolatedRawStringEndToken)
            && (position < token.Span.End || token.IsKind(SyntaxKind.InterpolatedStringTextToken) || token.ContainsDiagnostics))
            return false;
        if (!token.IsKind(SyntaxKind.IdentifierToken) || token.SpanStart != prefixStart) return true;
        var declared = token.Parent switch
        {
            VariableDeclaratorSyntax node => node.Identifier,
            SingleVariableDesignationSyntax node => node.Identifier,
            ForEachStatementSyntax node => node.Identifier,
            // 参数只写了一个词时可能是类型。
            ParameterSyntax { Type: not null } node => node.Identifier,
            MethodDeclarationSyntax node => node.Identifier,
            LocalFunctionStatementSyntax node => node.Identifier,
            PropertyDeclarationSyntax node => node.Identifier,
            BaseTypeDeclarationSyntax node => node.Identifier,
            _ => default
        };
        return declared != token;
    }

    /// <summary>还没有 using 的类型；选中后同时补上 using。</summary>
    private static IEnumerable<RoslynScriptCompletionItem> GetUnimportedTypes(
        string source,
        int prefixStart,
        string prefix,
        RoslynScriptAnalysisDocument document,
        ScriptEnvironmentSnapshot environment)
    {
        var imported = new HashSet<string>(environment.Imports, StringComparer.Ordinal);
        foreach (var directive in document.Root.Usings)
            if (directive is { Alias: null, Name: not null } && !directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
                imported.Add(directive.Name!.ToString());
        return ReferencedTypeIndex.FindByPrefix(environment, prefix)
            .Where(type => !imported.Contains(type.Namespace)
                           && !type.Name.EndsWith("Attribute", StringComparison.Ordinal))
            .Distinct()
            .OrderBy(type => type.Name.Length)
            .ThenBy(type => type.Namespace.Length)
            .Take(60)
            .Select(type =>
            {
                var usingEdit = RoslynScriptEditingService.CreateUsingEdit(document.Root, source, type.Namespace);
                return new RoslynScriptCompletionItem(
                    type.Name,
                    type.Name,
                    $"{type.Namespace}.{type.Name}{Environment.NewLine}选中后自动添加 using {type.Namespace}",
                    type.IsInterface ? RoslynScriptCompletionKind.Interface : RoslynScriptCompletionKind.Type,
                    InlineDescription: type.Namespace,
                    ReplacementStart: prefixStart,
                    ReplacementLength: prefix.Length,
                    NewCaretPosition: prefixStart + usingEdit.NewText.Length + type.Name.Length,
                    TextChanges: new[] { usingEdit, new RoslynScriptTextChange(prefixStart, prefix.Length, type.Name) },
                    MatchPriority: -40);
            });
    }

    private static int GetPriority(ISymbol symbol) => symbol switch
    {
        ILocalSymbol or IParameterSymbol or IRangeVariableSymbol => 8,
        IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol when !symbol.DeclaringSyntaxReferences.IsEmpty => 4,
        _ => 0
    };

    /// <summary>点号后可用的符号：命名空间给出子命名空间和类型，类型名给出嵌套类型，表达式给出成员。</summary>
    private static ImmutableArray<ISymbol> LookupMembers(
        SemanticModel model,
        int position,
        ExpressionSyntax qualifier,
        bool typesOnly,
        CancellationToken cancellationToken)
    {
        var symbol = model.GetSymbolInfo(qualifier, cancellationToken).Symbol;
        // 在两行代码之间写“变量.”时，会和下一行的开头连成一个类型名（values.var offset），这里按表达式重新识别。
        if (typesOnly && symbol is not INamespaceSymbol && qualifier.Ancestors().SkipWhile(node => node is NameSyntax).FirstOrDefault()
                is VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax })
        {
            var expression = SyntaxFactory.ParseExpression(qualifier.ToString());
            var type = symbol as ITypeSymbol
                       ?? model.GetSpeculativeTypeInfo(qualifier.SpanStart, expression, SpeculativeBindingOption.BindAsExpression).Type;
            return type is null or IErrorTypeSymbol
                ? ImmutableArray<ISymbol>.Empty
                : model.LookupSymbols(position, type, includeReducedExtensionMethods: symbol is null);
        }
        if (symbol is INamespaceSymbol || typesOnly)
            return symbol is INamespaceOrTypeSymbol container
                ? model.LookupNamespacesAndTypes(position, container)
                : ImmutableArray<ISymbol>.Empty;
        return model.GetTypeInfo(qualifier, cancellationToken).Type is { } valueType
            ? model.LookupSymbols(position, valueType, includeReducedExtensionMethods: true)
            : ImmutableArray<ISymbol>.Empty;
    }

    private static RoslynScriptDefinitionLocation? GetDefinition(
        RoslynScriptAnalysisSnapshot analysis,
        RoslynScriptAnalysisDocument document,
        int position,
        CancellationToken cancellationToken)
    {
        var token = document.Root.FindToken(position, findInsideTrivia: true);
        if (token.Parent is null) return null;
        var symbolInfo = document.SemanticModel.GetSymbolInfo(token.Parent, cancellationToken);
        var symbol = symbolInfo.Symbol
                     ?? symbolInfo.CandidateSymbols.FirstOrDefault()
                     ?? document.SemanticModel.GetDeclaredSymbol(token.Parent, cancellationToken);
        if (symbol is null) return null;
        var display = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var syntaxReference = symbol.DeclaringSyntaxReferences.FirstOrDefault(reference =>
            analysis.Documents.Any(item => ReferenceEquals(item.Tree, reference.SyntaxTree)));
        if (syntaxReference is null)
        {
            return new RoslynScriptDefinitionLocation(
                display,
                symbol.ContainingAssembly?.Name,
                0,
                0,
                0,
                0,
                false);
        }
        var syntax = syntaxReference.GetSyntax(cancellationToken);
        var locationSpan = syntax switch
        {
            BaseTypeDeclarationSyntax type => type.Identifier.Span,
            MethodDeclarationSyntax method => method.Identifier.Span,
            PropertyDeclarationSyntax property => property.Identifier.Span,
            VariableDeclaratorSyntax variable => variable.Identifier.Span,
            ParameterSyntax parameter => parameter.Identifier.Span,
            _ => syntax.Span
        };
        var line = syntax.SyntaxTree.GetLineSpan(locationSpan).StartLinePosition;
        return new RoslynScriptDefinitionLocation(
            display,
            syntax.SyntaxTree.FilePath,
            locationSpan.Start,
            locationSpan.Length,
            line.Line + 1,
            line.Character + 1,
            true);
    }

    private static RoslynScriptAnalysisDocument GetDocument(
        RoslynScriptAnalysisSnapshot analysis,
        string fileName) => analysis.Documents.FirstOrDefault(item =>
            string.Equals(item.FileName, fileName, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"Roslyn 分析快照中不存在文件：{fileName}");

    private static IEnumerable<ISymbol> GetCallableSymbols(
        SyntaxNode? callable,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        switch (callable)
        {
            case InvocationExpressionSyntax invocation:
            {
                var info = semanticModel.GetSymbolInfo(invocation.Expression, cancellationToken);
                if (info.Symbol is not null) yield return info.Symbol;
                foreach (var candidate in info.CandidateSymbols) yield return candidate;
                break;
            }
            case ObjectCreationExpressionSyntax creation:
            {
                var info = semanticModel.GetSymbolInfo(creation, cancellationToken);
                if (info.Symbol is not null) yield return info.Symbol;
                foreach (var candidate in info.CandidateSymbols) yield return candidate;
                break;
            }
            case ConstructorInitializerSyntax initializer:
            {
                var info = semanticModel.GetSymbolInfo(initializer, cancellationToken);
                if (info.Symbol is not null) yield return info.Symbol;
                foreach (var candidate in info.CandidateSymbols) yield return candidate;
                break;
            }
            case ElementAccessExpressionSyntax elementAccess:
            {
                var info = semanticModel.GetSymbolInfo(elementAccess, cancellationToken);
                if (info.Symbol is not null) yield return info.Symbol;
                foreach (var candidate in info.CandidateSymbols) yield return candidate;
                break;
            }
        }
    }

    private static RoslynScriptCompletionItem ToCompletionItem(ISymbol symbol, int overloads, int priority)
    {
        var isMethod = symbol is IMethodSymbol method && method.MethodKind != MethodKind.PropertyGet;
        var suffix = isMethod ? "()" : string.Empty;
        var description = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        if (GetDocumentation(symbol) is { Length: > 0 } documentation) description += Environment.NewLine + documentation;
        if (overloads > 0) description += Environment.NewLine + $"另有 {overloads} 个重载";
        return new RoslynScriptCompletionItem(
            symbol.Name + suffix,
            symbol.Name + suffix,
            description,
            ClassifyCompletion(symbol),
            isMethod ? -1 : 0,
            // 按名称匹配，不受方法后面括号的影响。
            FilterText: symbol.Name,
            MatchPriority: priority);
    }

    private static RoslynScriptCompletionKind ClassifyCompletion(ISymbol symbol) => symbol switch
    {
        INamespaceSymbol => RoslynScriptCompletionKind.Namespace,
        INamedTypeSymbol { TypeKind: TypeKind.Class } => RoslynScriptCompletionKind.Class,
        INamedTypeSymbol { TypeKind: TypeKind.Interface } => RoslynScriptCompletionKind.Interface,
        INamedTypeSymbol { TypeKind: TypeKind.Struct } => RoslynScriptCompletionKind.Struct,
        INamedTypeSymbol { TypeKind: TypeKind.Enum } => RoslynScriptCompletionKind.Enum,
        INamedTypeSymbol { TypeKind: TypeKind.Delegate } => RoslynScriptCompletionKind.Delegate,
        INamedTypeSymbol => RoslynScriptCompletionKind.Type,
        IMethodSymbol => RoslynScriptCompletionKind.Method,
        IPropertySymbol => RoslynScriptCompletionKind.Property,
        IFieldSymbol { IsConst: true } => RoslynScriptCompletionKind.Constant,
        IFieldSymbol => RoslynScriptCompletionKind.Field,
        IEventSymbol => RoslynScriptCompletionKind.Event,
        ILocalSymbol or IParameterSymbol => RoslynScriptCompletionKind.Variable,
        _ => RoslynScriptCompletionKind.None
    };

    private static RoslynScriptHighlightKind ClassifyToken(
        SyntaxToken token,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        var syntacticKind = ClassifySyntacticToken(token);
        if (syntacticKind != RoslynScriptHighlightKind.Plain) return syntacticKind;
        if (!token.IsKind(SyntaxKind.IdentifierToken)) return RoslynScriptHighlightKind.Plain;
        var symbol = model.GetSymbolInfo(token.Parent!, cancellationToken).Symbol
                     ?? model.GetDeclaredSymbol(token.Parent!, cancellationToken);
        return symbol switch
        {
            INamedTypeSymbol => RoslynScriptHighlightKind.Type,
            IMethodSymbol => RoslynScriptHighlightKind.Method,
            IPropertySymbol or IFieldSymbol => RoslynScriptHighlightKind.Property,
            _ => RoslynScriptHighlightKind.Plain
        };
    }

    private static RoslynScriptHighlightKind ClassifySyntacticToken(SyntaxToken token)
    {
        if (SyntaxFacts.IsKeywordKind(token.Kind())) return RoslynScriptHighlightKind.Keyword;
        switch (token.Kind())
        {
            case SyntaxKind.IdentifierToken when token.Parent is IdentifierNameSyntax { IsVar: true }:
                return RoslynScriptHighlightKind.Keyword;
            case SyntaxKind.StringLiteralToken:
            case SyntaxKind.SingleLineRawStringLiteralToken:
            case SyntaxKind.MultiLineRawStringLiteralToken:
            case SyntaxKind.Utf8StringLiteralToken:
            case SyntaxKind.Utf8SingleLineRawStringLiteralToken:
            case SyntaxKind.Utf8MultiLineRawStringLiteralToken:
            case SyntaxKind.CharacterLiteralToken:
            case SyntaxKind.InterpolatedStringStartToken:
            case SyntaxKind.InterpolatedVerbatimStringStartToken:
            case SyntaxKind.InterpolatedSingleLineRawStringStartToken:
            case SyntaxKind.InterpolatedMultiLineRawStringStartToken:
            case SyntaxKind.InterpolatedStringTextToken:
            case SyntaxKind.InterpolatedStringEndToken:
            case SyntaxKind.InterpolatedRawStringEndToken:
                return RoslynScriptHighlightKind.String;
            case SyntaxKind.NumericLiteralToken:
                return RoslynScriptHighlightKind.Number;
            default:
                return RoslynScriptHighlightKind.Plain;
        }
    }

    private static void AddTriviaHighlights(SyntaxTriviaList list, List<RoslynScriptHighlightSpan> spans)
    {
        foreach (var trivia in list)
        {
            if (trivia.IsDirective)
            {
                foreach (var token in trivia.GetStructure()!.DescendantTokens())
                    if (SyntaxFacts.IsKeywordKind(token.Kind()) && token.Span.Length > 0)
                        spans.Add(new RoslynScriptHighlightSpan(token.SpanStart, token.Span.Length, RoslynScriptHighlightKind.Keyword));
                continue;
            }
            if (!IsComment(trivia)) continue;
            // 文档注释里的标签单独着色，把注释切成几段，保证区间不重叠。
            var start = trivia.FullSpan.Start;
            if (trivia.HasStructure)
            {
                foreach (var tag in trivia.GetStructure()!.DescendantNodes()
                             .Where(node => node is XmlElementStartTagSyntax or XmlElementEndTagSyntax or XmlEmptyElementSyntax))
                {
                    AddComment(start, tag.SpanStart);
                    spans.Add(new RoslynScriptHighlightSpan(tag.SpanStart, tag.Span.Length, RoslynScriptHighlightKind.XmlDocTag));
                    start = tag.Span.End;
                }
            }
            AddComment(start, trivia.FullSpan.End);
        }

        void AddComment(int start, int end)
        {
            if (end > start) spans.Add(new RoslynScriptHighlightSpan(start, end - start, RoslynScriptHighlightKind.Comment));
        }
    }

    private static string? GetDocumentation(ISymbol symbol) =>
        GetDocumentationXml(symbol) is { } root ? Normalize(root.Descendants("summary").FirstOrDefault() ?? root) : null;

    private static string? GetParameterDocumentation(XElement? root, string name) =>
        root?.Descendants("param").FirstOrDefault(item => (string?)item.Attribute("name") == name) is { } parameter ? Normalize(parameter) : null;

    private static XElement? GetDocumentationXml(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml(expandIncludes: true);
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var root = XElement.Parse("<documentation>" + xml + "</documentation>");
            // <paramref name="x"/>、<see cref="T:A.B"/> 没有正文，换成它们指的名字，否则句子会缺词。
            foreach (var reference in root.Descendants().Where(item => item.IsEmpty).ToArray())
            {
                var name = (reference.Attribute("name") ?? reference.Attribute("langword") ?? reference.Attribute("cref"))?.Value;
                if (name is null) continue;
                var signature = name.IndexOf('(');
                if (signature > 0) name = name.Substring(0, signature);
                name = name.Substring(name.LastIndexOfAny(new[] { '.', ':' }) + 1);
                // 泛型在注释标识里写成 List`1，只留名字。
                var arity = name.IndexOf('`');
                reference.Value = arity > 0 ? name.Substring(0, arity) : name;
            }
            return root;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string? Normalize(XElement element)
    {
        var text = string.Join(" ", element.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text;
    }

    private static bool IsComment(SyntaxTrivia trivia) =>
        trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
        || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
        || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
        || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia);

    private static int Clamp(int value, int minimum, int maximum) =>
        value < minimum ? minimum : value > maximum ? maximum : value;
}
