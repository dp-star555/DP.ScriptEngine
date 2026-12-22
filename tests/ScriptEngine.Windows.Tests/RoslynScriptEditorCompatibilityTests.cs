using Microsoft.CodeAnalysis;

namespace ScriptEngine.Windows.Tests;

public sealed class RoslynScriptEditorCompatibilityTests
{
    [Fact]
    public void WpfEditor_NativeEditorFormatsFindsAndFolds()
    {
        RunInSta(() =>
        {
            var editor = new ScriptEngine.Wpf.RoslynScriptEditorControl
            {
                ScriptText = "class Demo{void Run(){var value=1;}}",
                LiveDiagnosticsEnabled = false
            };
            var window = new System.Windows.Window { Content = editor, Width = 640, Height = 420 };
            window.Show();
            window.UpdateLayout();

            Assert.True(editor.FormatDocument());
            Assert.True(editor.FindNext("value", wholeWord: true));
            editor.RefreshFolding();
            editor.CollapseAllFolds();
            editor.ExpandAllFolds();
            editor.ShowWhitespace = true;
            editor.Zoom = 1;

            Assert.True(editor.ShowWhitespace);
            Assert.Equal(1, editor.Zoom);
            window.Close();
        });
    }

    [Fact]
    public void WpfProjectEditor_ManagesMultiFileProject()
    {
        RunInSta(() =>
        {
            var editor = new ScriptEngine.Wpf.RoslynScriptProjectEditorControl
            {
                LiveDiagnosticsEnabled = false,
                Project = CreateMultiFileProject()
            };
            var window = new System.Windows.Window { Content = editor, Width = 700, Height = 460 };
            window.Show();
            window.UpdateLayout();

            Assert.Equal(2, editor.FileNames.Count);
            Assert.True(editor.SelectFile("Helper.cs"));
            Assert.True(editor.CompileProjectAsync().GetAwaiter().GetResult().Success);
            window.Close();
        });
    }

    private static RoslynScriptProject CreateMultiFileProject() => new()
    {
        SourceFiles = new[]
        {
            new RoslynScriptSourceFile("Main.cs", """
using ScriptEngine;
public sealed class Program : ICSharpProgram
{
    public ValueTask<object?> ExecuteAsync(CSharpProgramContext context, CancellationToken cancellationToken)
        => new ValueTask<object?>(Helper.Value);
}
"""),
            new RoslynScriptSourceFile("Helper.cs", "internal static class Helper { public static int Value => 42; }")
        }
    };

    private static void RunInSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }
}
