using System.Windows;

namespace ScriptEngine.Wpf.Demo;

internal static class Program
{
    [STAThread]
    private static void Main() => new Application().Run(new DemoWindow());
}
