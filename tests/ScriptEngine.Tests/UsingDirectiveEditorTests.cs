namespace ScriptEngine.Tests;

/// <summary>管理 using 时只改有变化的行。</summary>
public sealed class UsingDirectiveEditorTests
{
    [Theory]
    // 文件说明、指令、行尾注释都保留。
    [InlineData("// 产品检测脚本\n#nullable disable\nusing System; // 基础引用\n\nclass A {}", "System|System.IO",
        "// 产品检测脚本\n#nullable disable\nusing System; // 基础引用\nusing System.IO;\n\nclass A {}")]
    [InlineData("// 说明\nusing System;\nusing System.IO; // 文件\n\nclass A {}", "System", "// 说明\nusing System;\n\nclass A {}")]
    [InlineData("// 说明\nusing System;\n\nclass A {}", "", "// 说明\n\nclass A {}")]
    // 没有 using 时写在文件说明后面、代码自己的注释前面。
    [InlineData("class A {}", "System", "using System;\n\nclass A {}")]
    [InlineData("/// <summary>类</summary>\nclass A {}", "System", "using System;\n\n/// <summary>类</summary>\nclass A {}")]
    [InlineData("// 说明\n\n/* 类\n\n*/\nclass A {}", "System", "// 说明\n\nusing System;\n\n/* 类\n\n*/\nclass A {}")]
    [InlineData("#define X\n#nullable disable\n#region 类\nclass A {}\n#endregion", "System", "#define X\n#nullable disable\nusing System;\n\n#region 类\nclass A {}\n#endregion")]
    [InlineData("", "System", "using System;\n")]
    [InlineData("using System;", "System|System.IO", "using System;\nusing System.IO;\n")]
    // 条件编译里的 using 不变，新的写在外面。
    [InlineData("#define X\n#if X\nusing System;\n#endif\n\nclass A {}", "System|System.IO", "#define X\nusing System.IO;\n#if X\nusing System;\n#endif\n\nclass A {}")]
    [InlineData("using System;\n#if X\nusing Missing;\n#endif\nclass A {}", "System|System.IO", "using System;\nusing System.IO;\n#if X\nusing Missing;\n#endif\nclass A {}")]
    // global、extern 的顺序，同一行多句，重复项。
    [InlineData("using System;\nclass A {}", "System|global System.IO", "global using System.IO;\nusing System;\nclass A {}")]
    [InlineData("class A {}", "System|global System.IO", "global using System.IO;\nusing System;\n\nclass A {}")]
    [InlineData("extern alias V;\nclass A {}", "System", "extern alias V;\nusing System;\nclass A {}")]
    [InlineData("using System; using System.IO; class A {}", "System", "using System;  class A {}")]
    [InlineData("using System;\nusing System;\nclass A {}", "System", "using System;\nclass A {}")]
    [InlineData("using P = (int X, int Y);\nusing static System.Math;\nclass A {}", "P = (int X, int Y)|static System.Math", "using P = (int X, int Y);\nusing static System.Math;\nclass A {}")]
    public void SetUsings_ChangesOnlyAffectedLines(string source, string entries, string expected)
    {
        var requested = entries.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);

        var windows = RoslynScriptService.SetUsings(source.Replace("\n", "\r\n"), requested);
        Assert.Equal(expected, RoslynScriptService.SetUsings(source, requested).Replace("\r\n", "\n"));
        Assert.Equal(expected, windows.Replace("\r\n", "\n"));
        Assert.Equal(windows, RoslynScriptService.SetUsings(windows, requested));
    }

    [Fact]
    public void SetUsings_WithTheSameEntriesReturnsTheSourceUnchanged()
    {
        const string source = "// a\r\n#pragma warning disable CS0168\nusing  System . IO ;\t// b\n\n\nusing System;\nclass A {}";
        Assert.Equal(source, RoslynScriptService.SetUsings(source, RoslynScriptService.GetUsings(source)));
    }
}
