using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace ScriptEngine.Language;

/// <summary>
/// 找到引用 DLL 的 XML 注释文件：先看 DLL 旁边的同名文件；框架自带的 DLL 旁边没有注释，
/// 装了开发工具的电脑上从 .NET 的引用包或 .NET Framework 的引用程序集目录取。
/// </summary>
internal static class ReferenceDocumentation
{
    /// <summary>运行时把很多类型合在这几个 DLL 里，注释仍按引用程序集分开存放。</summary>
    private static readonly string[] CoreFiles =
    {
        "System.Runtime", "System.Collections", "System.Threading", "System.Collections.Concurrent", "System.Runtime.InteropServices",
        "System.Threading.Thread", "System.Threading.ThreadPool", "System.Memory", "System.Runtime.Extensions", "System.Diagnostics.Tracing",
        "System.Numerics.Vectors"
    };

    public static DocumentationProvider? Find(string assemblyPath)
    {
        var files = FindFiles(assemblyPath);
        return files.Count == 0 ? null : new XmlFileDocumentationProvider(files);
    }

    internal static IReadOnlyList<string> FindFiles(string assemblyPath)
    {
        var directory = Path.GetDirectoryName(assemblyPath);
        if (string.IsNullOrEmpty(directory)) return Array.Empty<string>();
        var name = Path.GetFileNameWithoutExtension(assemblyPath);
        if (FindFile(directory!, name) is { } own) return new[] { own };
        if (FindFrameworkDirectory(directory!) is not { } framework) return Array.Empty<string>();
        var names = name switch
        {
            "System.Private.CoreLib" or "System.Private.Uri" => CoreFiles,
            "System.Private.Xml" => new[] { "System.Xml.ReaderWriter", "System.Xml.XmlSerializer" },
            "System.Private.Xml.Linq" => new[] { "System.Xml.XDocument" },
            _ => new[] { name }
        };
        return names.Select(item => FindFile(framework, item)).OfType<string>().ToArray();
    }

    /// <summary>有当前界面语言的译文时优先用译文。</summary>
    private static string? FindFile(string directory, string name)
    {
        for (var culture = CultureInfo.CurrentUICulture; culture.Name.Length > 0; culture = culture.Parent)
        {
            var translated = Path.Combine(directory, culture.Name, name + ".xml");
            if (File.Exists(translated)) return translated;
        }
        var path = Path.Combine(directory, name + ".xml");
        return File.Exists(path) ? path : null;
    }

    private static string? FindFrameworkDirectory(string assemblyDirectory)
    {
        try
        {
            // <dotnet>/shared/Microsoft.NETCore.App/8.0.11 对应 <dotnet>/packs/Microsoft.NETCore.App.Ref/8.0.x/ref/net8.0。
            var shared = new DirectoryInfo(assemblyDirectory);
            if (string.Equals(shared.Parent?.Parent?.Name, "shared", StringComparison.OrdinalIgnoreCase)
                && TryGetVersion(shared.Name) is { } version)
            {
                var pack = Path.Combine(shared.Parent!.Parent!.Parent!.FullName, "packs", shared.Parent.Name + ".Ref");
                if (!Directory.Exists(pack)) return null;
                return Directory.GetDirectories(pack)
                    .Select(path => (Path: Path.Combine(path, "ref", $"net{version.Major}.{version.Minor}"), Version: TryGetVersion(Path.GetFileName(path))))
                    .Where(item => item.Version?.Major == version.Major && Directory.Exists(item.Path))
                    .OrderByDescending(item => item.Version)
                    .Select(item => item.Path)
                    .FirstOrDefault();
            }
            // .NET Framework 从 Windows 目录加载，注释在引用程序集目录。
            if (!assemblyDirectory.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)
                || Environment.GetFolderPath(Environment.SpecialFolder.Windows).Length == 0) return null;
            var references = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Reference Assemblies", "Microsoft", "Framework", ".NETFramework");
            if (!Directory.Exists(references)) return null;
            return Directory.GetDirectories(references, "v4.*")
                .Where(path => File.Exists(Path.Combine(path, "mscorlib.xml")))
                .OrderByDescending(path => TryGetVersion(Path.GetFileName(path).TrimStart('v')))
                .FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Version? TryGetVersion(string name) =>
        Version.TryParse(Regex.Match(name, @"^\d+(\.\d+)+").Value, out var version) ? version : null;
}
