namespace ScriptEngine.Tests;

/// <summary>编辑器用到的补全、同名位置和引用路径。</summary>
public sealed class RoslynScriptEditingTests
{
    [Theory]
    [InlineData("values.|\nvar next = 1;", "Add")]
    [InlineData("values.|\nint next = 1;", "Add")]
    [InlineData("values.Co|\nvar next = 1;", "Count")]
    [InlineData("values.|\nnext = 1;", "Add")]
    [InlineData("values.|\nawait Task.Yield();", "Add")]
    [InlineData("values.|\nreturn;", "Add")]
    [InlineData("text.Name.|\nvar next = 1;", "Length")]
    [InlineData("Math.|\nvar next = 1;", "Max")]
    [InlineData("System.Text.|\nvar next = 1;", "StringBuilder")]
    public async Task Completion_WorksWhileTypingBetweenLines(string body, string expected) =>
        Assert.Contains(await CompleteAsync(body), item => item.InsertionText.StartsWith(expected, StringComparison.Ordinal));

    [Theory]
    [InlineData("// values.|")]
    [InlineData("var s = \"values.|\";")]
    [InlineData("var val|")]
    public async Task Completion_StaysClosedWhereNamesAreFreeText(string body) => Assert.Empty(await CompleteAsync(body));

    [Fact]
    public async Task Completion_PutsLocalsFirst() => Assert.Equal("values", (await CompleteAsync("va|"))[0].InsertionText);

    [Fact]
    public async Task Completion_AddsMissingUsing()
    {
        const string source = "class Demo { void Run() { Regex } }";
        using var service = new RoslynScriptService();

        var items = await service.GetCompletionsAsync(source, source.IndexOf("Regex", StringComparison.Ordinal) + 5);

        var item = Assert.Single(items, item => item.DisplayText == "Regex");
        var changes = item.TextChanges!.OrderByDescending(change => change.Start);
        var result = changes.Aggregate(source, (text, change) => text.Remove(change.Start, change.Length).Insert(change.Start, change.NewText));
        Assert.StartsWith("using System.Text.RegularExpressions;", result);
        Assert.Equal(result.IndexOf("{ Regex }", StringComparison.Ordinal) + 7, item.NewCaretPosition);
    }

    [Fact]
    public async Task Occurrences_FollowTheSymbolNotTheName()
    {
        const string source = "class Demo { int value; void A() { value++; } void B() { int value = 1; value++; } }";
        using var service = new RoslynScriptService();

        var field = await service.GetOccurrencesAsync(source, source.IndexOf("value", StringComparison.Ordinal) + 2);
        var local = await service.GetOccurrencesAsync(source, source.LastIndexOf("value", StringComparison.Ordinal) + 5);

        Assert.Equal(2, field.Count);
        Assert.Equal(2, local.Count);
        Assert.Empty(field.Select(item => item.Start).Intersect(local.Select(item => item.Start)));
        Assert.All(field.Concat(local), item => Assert.Equal("value", source.Substring(item.Start, item.Length)));
        Assert.Empty(await service.GetOccurrencesAsync(source, source.IndexOf("A()", StringComparison.Ordinal)));
        Assert.Empty(await service.GetOccurrencesAsync(source, source.IndexOf("void", StringComparison.Ordinal)));
        Assert.Empty(await service.GetOccurrencesAsync(string.Empty, 0));
        Assert.Empty(await service.GetOccurrencesAsync(source, 9999));
    }

    [Fact]
    public async Task RelativeReference_IsFoundInProgramDirectory()
    {
        var name = Path.GetFileName(typeof(RoslynScriptEditingTests).Assembly.Location);
        var previous = Environment.CurrentDirectory;
        using var service = new RoslynScriptService();
        try
        {
            // 工作目录与程序目录不同，例如从快捷方式启动。
            Environment.CurrentDirectory = Path.GetTempPath();
            var result = await service.CompileProgramAsync(
                "using ScriptEngine;\npublic sealed class P : ICSharpProgram { public ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken) => new(nameof(ScriptEngine.Tests.RoslynScriptEditingTests)); }",
                new RoslynScriptEnvironment { ReferencePaths = new[] { name } });
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
    }

    [Fact]
    public void PortablePath_IsRelativeOnlyInsideProgramDirectory()
    {
        var inside = Path.Combine(AppContext.BaseDirectory, "plugins", "Laser.dll");
        var outside = Path.Combine(Path.GetTempPath(), "Laser.dll");

        Assert.Equal(Path.Combine("plugins", "Laser.dll"), RoslynScriptReferenceInspector.GetPortablePath(inside));
        Assert.Equal(inside, RoslynScriptReferenceInspector.GetFullPath(Path.Combine("plugins", "Laser.dll")));
        Assert.Equal(outside, RoslynScriptReferenceInspector.GetPortablePath(outside));
    }

    private static async Task<IReadOnlyList<RoslynScriptCompletionItem>> CompleteAsync(string body)
    {
        var source = "class Demo { public string Name = \"\"; async Task Run(Demo text) { var values = new List<int>(); int next;\n" + body + "\n} }";
        var caret = source.IndexOf('|');
        using var service = new RoslynScriptService();
        return await service.GetCompletionsAsync(source.Remove(caret, 1), caret);
    }
}
