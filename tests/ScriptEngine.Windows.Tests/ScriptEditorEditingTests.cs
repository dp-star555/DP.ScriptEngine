using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ScriptEngine.Wpf;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace ScriptEngine.Windows.Tests;

/// <summary>编辑过程中着色、错误标记、查找和格式化的行为。</summary>
public sealed class ScriptEditorEditingTests
{
    private const string Source = "using ScriptEngine;\n\npublic sealed class Demo : ICSharpProgram\n{\n    // 说明\n    public ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)\n    {\n        var value = 1;\n        value += missing;\n        return new(value);\n    }\n}\n";

    [Fact]
    public void Errors_StayWhileTypingAndFollowTheText() => Run(async editor =>
    {
        editor.LiveDiagnosticsEnabled = false;
        editor.ShowDiagnostics(await editor.GetDiagnosticsAsync());
        Assert.True(editor.IsDiagnosticListOpen);
        Assert.Equal(9, Assert.Single(editor.CurrentDiagnostics).Line);

        editor.Replace(0, 0, "// 上面加两行\n\n");

        var error = Assert.Single(editor.CurrentDiagnostics);
        Assert.Equal(11, error.Line);
        Assert.Equal("missing", editor.ScriptText.Substring(error.Start, error.Length));

        editor.CaretOffset = 0;
        Assert.True(editor.GoToDiagnostic());
        Assert.Equal(error.Start, editor.CaretOffset);

        editor.Replace(error.Start, error.Length, string.Empty);
        Assert.Empty(editor.CurrentDiagnostics);
        Assert.False(editor.GoToDiagnostic());
    });

    [Fact]
    public void LiveAnalysis_DoesNotOpenTheList() => Run(async editor =>
    {
        await editor.AnalyzeDiagnosticsAsync();

        Assert.Single(editor.CurrentDiagnostics);
        Assert.False(editor.IsDiagnosticListOpen);
    });

    [Fact]
    public void RuntimeError_StaysUntilItsLineChanges() => Run(async editor =>
    {
        editor.LiveDiagnosticsEnabled = false;
        var start = editor.ScriptText.IndexOf("var value", StringComparison.Ordinal);
        editor.ShowDiagnostics(new[]
        {
            new RoslynScriptDiagnostic("IOException", DiagnosticSeverity.Error, "设备断线", start, 14, 8, 9, "Program.cs", RoslynScriptDiagnosticOrigin.Runtime)
        });

        await editor.AnalyzeDiagnosticsAsync();
        Assert.Equal(2, editor.CurrentDiagnostics.Count);
        editor.Replace(editor.ScriptText.IndexOf("missing", StringComparison.Ordinal), 7, "2");
        await editor.AnalyzeDiagnosticsAsync();
        Assert.Equal("IOException", Assert.Single(editor.CurrentDiagnostics).Id);

        editor.Replace(editor.ScriptText.IndexOf("= 1;", StringComparison.Ordinal) + 2, 1, "2");
        Assert.Empty(editor.CurrentDiagnostics);
    });

    [Fact]
    public void ErrorWithoutLocation_IsListed() => Run(editor =>
    {
        editor.ShowDiagnostics(new[]
        {
            new RoslynScriptDiagnostic("SE0001", DiagnosticSeverity.Error, "找不到入口", 0, 0, 1, 1, "Program.cs", RoslynScriptDiagnosticOrigin.Infrastructure)
        });

        Assert.Equal("SE0001", Assert.Single(editor.CurrentDiagnostics).Id);
        Assert.True(editor.IsDiagnosticListOpen);
        editor.ScriptText = "class Other { }";
        Assert.Empty(editor.CurrentDiagnostics);
        return Task.CompletedTask;
    });

    [Fact]
    public void Find_MovesBothWaysAndReplacesInOneUndo() => Run(editor =>
    {
        editor.ScriptText = "a value Value values value";
        editor.CaretOffset = 0;

        Assert.Equal(4, editor.FindAll("value").Count);
        Assert.Equal(2, editor.FindAll("value", matchCase: true, wholeWord: true).Count);
        Assert.True(editor.FindNext("value", forward: false));
        Assert.Equal(21, editor.SelectionStart);
        Assert.True(editor.FindNext("value"));
        Assert.Equal(2, editor.SelectionStart);
        Assert.False(editor.FindNext("value", wrap: false, forward: false));

        editor.ShowFindReplace(showReplace: true);
        Assert.Equal("value", editor.FindBar.SearchText);
        Assert.Equal(4, editor.ReplaceAll("value", "x"));
        Assert.Equal("a x x xs x", editor.ScriptText);
        editor.Undo();
        Assert.Equal("a value Value values value", editor.ScriptText);
        editor.FindBar.Close();
        Assert.Equal(Visibility.Collapsed, editor.FindBar.Visibility);
        return Task.CompletedTask;
    });

    [Fact]
    public void Format_KeepsCaretBlankLinesAndUndoesOnce() => Run(editor =>
    {
        const string messy = "class Demo\n{\n\n\nvoid Run()\n{\nvar value=1;\n}\n}";
        editor.ScriptText = messy;
        editor.ResetHistory();
        editor.CaretOffset = messy.IndexOf("lue=1", StringComparison.Ordinal);

        Assert.True(editor.FormatDocument());

        Assert.Equal("class Demo\n{\n\n\n    void Run()\n    {\n        var value = 1;\n    }\n}", editor.ScriptText);
        Assert.StartsWith("lue = 1", editor.ScriptText.Substring(editor.CaretOffset));
        Assert.False(editor.FormatDocument());
        editor.Undo();
        Assert.Equal(messy, editor.ScriptText);
        return Task.CompletedTask;
    });

    [Fact]
    public void CodeFix_LeavesCaretInPlace() => Run(editor =>
    {
        var caret = editor.CaretOffset = editor.ScriptText.IndexOf("missing", StringComparison.Ordinal) + 3;
        editor.ApplyCodeAction(new RoslynScriptCodeAction("添加 using", 0, 0, "using System.IO;\n", "CS0246"));

        Assert.Equal(caret + "using System.IO;\n".Length, editor.CaretOffset);
        return Task.CompletedTask;
    });

    [Fact]
    public void ColorsShiftedDuringTyping_StayOrderedAndSettleToExactResult()
    {
        var random = new Random(20261223);
        using var service = new RoslynScriptService();
        var pieces = new[] { "a", " ", "\n", "\"", "/", "//", "/*", "*/", "{", "}", "(", ";", "var x = \"s\";", "'", "$\"{a}\"", "\r\n" };
        for (var round = 0; round < 40; round++)
        {
            var document = new TextDocument(Source);
            var colorizer = new ScriptHighlightColorizer();
            colorizer.Attach(document);
            colorizer.SetSyntax(service.GetSyntacticHighlightSpans(document.Text), document.TextLength);
            for (var edit = 0; edit < 60; edit++)
            {
                var offset = random.Next(document.TextLength + 1);
                var removed = random.Next(3) == 0 ? Math.Min(random.Next(12), document.TextLength - offset) : 0;
                var inserted = removed > 0 && random.Next(2) == 0 ? string.Empty : pieces[random.Next(pieces.Length)];
                document.Replace(offset, removed, inserted);
                colorizer.Shift(offset, removed, inserted.Length, inserted.Contains('\n'));
                var end = 0;
                foreach (var span in colorizer.Syntax)
                {
                    Assert.True(span.Start >= end && span.Length > 0 && span.Start + span.Length <= document.TextLength, $"{round}/{edit}: {span}");
                    end = span.Start + span.Length;
                }
            }

            var changed = colorizer.SetSyntax(service.GetSyntacticHighlightSpans(document.Text), document.TextLength);
            var exact = new ScriptHighlightColorizer();
            exact.SetSyntax(service.GetSyntacticHighlightSpans(document.Text), document.TextLength);
            Assert.Equal(exact.Syntax, colorizer.Syntax);
            Assert.Null(colorizer.SetSyntax(service.GetSyntacticHighlightSpans(document.Text), document.TextLength));
            if (changed is { } range) Assert.InRange(range.Start, 0, range.End);
        }
    }

    [Fact]
    public void TypingFast_EndsWithColorsOfTheLatestText() => Run(async editor =>
    {
        editor.LiveDiagnosticsEnabled = false;
        for (var index = 0; index < 200; index++) editor.Replace(editor.TextLength, 0, index % 7 == 0 ? "\n// 注释" : " x");
        await Task.Delay(1500);

        using var service = new RoslynScriptService();
        var expected = new ScriptHighlightColorizer();
        expected.SetSyntax(service.GetSyntacticHighlightSpans(editor.ScriptText), editor.TextLength);
        Assert.Equal(expected.Syntax, editor.Colorizer.Syntax);
    });

    [Fact]
    public void Comment_AddsRemovesAndUndoesAsOneStep() => Run(editor =>
    {
        const string code = "class A\n{\n    if (a)\n    {\n\n        b();\n    }\n}";
        const string commented = "class A\n{\n    // if (a)\n    // {\n\n    //     b();\n    // }\n}";
        editor.ScriptText = code;
        editor.ResetHistory();
        editor.Select(code.IndexOf("if", StringComparison.Ordinal), code.LastIndexOf('}') - code.IndexOf("if", StringComparison.Ordinal));

        editor.CommentLines();
        Assert.Equal(commented, editor.ScriptText);
        editor.Undo();
        Assert.Equal(code, editor.ScriptText);
        editor.Redo();
        editor.Select(0, editor.TextLength);
        editor.UncommentLines();
        Assert.Equal(code, editor.ScriptText);

        // 没有选中时只处理光标所在的行；没有空格的注释也能去掉。
        editor.ScriptText = "a();\n//b();";
        editor.CaretOffset = 0;
        editor.ToggleLineComment();
        Assert.Equal("// a();\n//b();", editor.ScriptText);
        editor.Select(0, editor.TextLength);
        editor.ToggleLineComment();
        Assert.Equal("a();\nb();", editor.ScriptText);
        return Task.CompletedTask;
    });

    [Fact]
    public void ThirdSlash_InsertsDocumentationAndEnterContinuesIt() => Run(editor =>
    {
        editor.ScriptText = "class A\n{\n    \n    int Add(int x)\n    {\n        return x;\n    }\n}";
        editor.CaretOffset = editor.ScriptText.IndexOf("    \n", StringComparison.Ordinal) + 4;
        Type(editor, "///");
        Assert.Equal("class A\n{\n    /// <summary>\n    /// \n    /// </summary>\n    /// <param name=\"x\"></param>\n    /// <returns></returns>\n    int Add(int x)\n    {\n        return x;\n    }\n}", editor.ScriptText);

        Type(editor, "加法");
        Type(editor, "\n");
        Type(editor, "第二行");
        Assert.Contains("    /// 加法\n    /// 第二行\n    /// </summary>", editor.ScriptText);

        // 行尾的三个斜杠、不在声明上方的三个斜杠都不补全。
        editor.ScriptText = "class A\n{\n    void B()\n    {\n        \n        var c = 1;\n    }\n}";
        editor.CaretOffset = editor.ScriptText.IndexOf("        \n", StringComparison.Ordinal) + 8;
        Type(editor, "///");
        Assert.Contains("        ///\n        var c", editor.ScriptText);
        return Task.CompletedTask;
    });

    private static void Type(RoslynScriptEditorControl editor, string text)
    {
        var area = FindTextArea(editor)!;
        foreach (var character in text) area.PerformTextInput(character.ToString());
    }

    private static TextArea? FindTextArea(DependencyObject root) =>
        root as TextArea ?? Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root))
            .Select(index => FindTextArea(VisualTreeHelper.GetChild(root, index)))
            .FirstOrDefault(area => area is not null);

    private static void Run(Func<RoslynScriptEditorControl, Task> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var frame = new DispatcherFrame();
            var editor = new RoslynScriptEditorControl { ScriptText = Source };
            var window = new Window { Content = editor, Width = 640, Height = 420 };
            window.Show();
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async () =>
            {
                try { await test(editor); }
                catch (Exception exception) { failure = exception; }
                finally
                {
                    window.Close();
                    editor.Dispose();
                    frame.Continue = false;
                }
            }));
            Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
