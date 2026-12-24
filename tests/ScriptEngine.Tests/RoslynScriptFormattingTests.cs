using System.Text;
using System.Text.RegularExpressions;

namespace ScriptEngine.Tests;

/// <summary>格式化只整理缩进和空格，不增删换行。</summary>
public sealed class RoslynScriptFormattingTests
{
    private const string Formatted = """"
using System;

/// <summary>说明</summary>
/// <remarks>第二行</remarks>
[Obsolete]
public sealed class Demo<T> : IDisposable
    where T : class
{
    private readonly int[] _values = { 1, 2, 3 };
    private int? _last;

    // 读取
    public int this[int index] => _values[index];

    public string Name { get; set; } = "a  b";

    public void Dispose()
    {
        var text = $"{_values[0]:F2}  x {  Name  }";
        var raw = """
               保持  原样
            """;

        if (_last is { } last && last > -1)
            Run(last);
        else if (_last is null)
        {
            // 结尾的注释
        }
        else
            Run(!true ? 1 : 2);

        for (; ; )
        {
            break;
        }

        switch (_values.Length)
        {
            case 0:
                return;
            case 1 when Name != null:
            default:
                Run((int)1.5);
                break;
        }

        Action<int> callback = value =>
        {
            Run(value);
        };
        var list = new System.Collections.Generic.List<(int Id, string Text)>
        {
            (1, "a"),
            (2, "b")
        };
        var total = list
            .FindAll(item => item.Id > 0
                             && item.Text != null)
            .Count;
        var kind = total switch
        {
            0 => "none",
            _ => "some"
        };
        try { Run(total); }
        catch (Exception exception) when (exception is not null) { }
        finally
        {
            do
            {
                total--;
            }
            while (total > 0);
        }
        /* 多行
           注释 */
    }

    #region 其他
    private static void Run(int value) { }
    #endregion
}
"""";

    [Fact]
    public void TidySource_IsUnchanged() => Assert.Empty(RoslynScriptService.GetFormattingChanges(Formatted));

    [Fact]
    public void LostSpacing_IsRestored()
    {
        var messy = Formatted.Replace(" = ", "=").Replace(", ", ",").Replace(" => ", "=>").Replace(" > ", "  >  ").Replace("if (", "if(").Replace("Run(", "Run (");

        Assert.Equal(Formatted, Format(messy));
    }

    [Fact]
    public void LostIndentation_IsRestored()
    {
        // 原样字符串的内容不参与缩进，折行的条件统一补一级。
        const string source = "class Demo\n{\nvoid Run(int a)\n{\nif (a > 0)\nRun(\na - 1);\n// 注释\nforeach (var b in new[] { 1 })\n{\nswitch (b)\n{\ncase 1:\nbreak;\n}\n}\n}\n}\n";
        const string expected = "class Demo\n{\n    void Run(int a)\n    {\n        if (a > 0)\n            Run(\n                a - 1);\n        // 注释\n        foreach (var b in new[] { 1 })\n        {\n            switch (b)\n            {\n                case 1:\n                    break;\n            }\n        }\n    }\n}\n";

        Assert.Equal(expected, Format(source));
    }

    [Theory]
    [InlineData("\tint a;   \n\n\n\tint b;", "    int a;\n\n\n    int b;")]
    [InlineData("  int a;\r\n    \r\n      int b;", "    int a;\r\n\r\n    int b;")]
    [InlineData("void Run(){var value=1;}", "    void Run() { var value = 1; }")]
    public void BlankLinesAndLineBreaks_AreKept(string member, string expected) =>
        Assert.Equal("class Demo\n{\n" + expected + "\n}", Format("class Demo\n{\n" + member + "\n}"));

    [Theory]
    [InlineData("class Demo {")]
    [InlineData("class Demo{ void Run(){ var x=; } }")]
    [InlineData("")]
    [InlineData("   \n\t\n")]
    public void BrokenOrEmptySource_IsNotTouched(string source) => Assert.DoesNotContain(
        RoslynScriptService.GetFormattingChanges(source), change => change.NewText.Length > 0);

    [Fact]
    public void RandomWhitespace_NeverChangesTokensAndSettles()
    {
        var random = new Random(20261223);
        for (var round = 0; round < 200; round++)
        {
            var messy = Regex.Replace(Formatted, @"(?m)^[ ]+(?=\S)", match =>
                match.Index > Formatted.IndexOf("\"\"\"", StringComparison.Ordinal) && match.Index < Formatted.LastIndexOf("\"\"\"", StringComparison.Ordinal) + 3
                    ? match.Value
                    : new string(random.Next(4) == 0 ? '\t' : ' ', random.Next(12)));

            var once = Format(messy);

            Assert.Equal(Compact(Formatted), Compact(once));
            Assert.Equal(once, Format(once));
        }
    }

    private static string Compact(string source) => Regex.Replace(source, @"[ \t]", string.Empty);

    private static string Format(string source)
    {
        var text = new StringBuilder(source);
        foreach (var change in RoslynScriptService.GetFormattingChanges(source).Reverse())
            text.Remove(change.Start, change.Length).Insert(change.Start, change.NewText);
        return text.ToString();
    }
}
