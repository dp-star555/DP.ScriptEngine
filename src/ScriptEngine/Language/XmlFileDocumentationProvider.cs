using System.Globalization;
using System.Xml;
using Microsoft.CodeAnalysis;

namespace ScriptEngine.Language;

/// <summary>读取 DLL 旁边的 XML 注释文件；第一次查询时才加载，文件损坏时按没有注释处理。</summary>
internal sealed class XmlFileDocumentationProvider : DocumentationProvider
{
    private readonly string _path;
    private readonly Lazy<IReadOnlyDictionary<string, string>> _members;

    public XmlFileDocumentationProvider(string path)
    {
        _path = path;
        _members = new Lazy<IReadOnlyDictionary<string, string>>(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    protected override string GetDocumentationForSymbol(
        string documentationMemberID,
        CultureInfo preferredCulture,
        CancellationToken cancellationToken = default) =>
        _members.Value.TryGetValue(documentationMemberID, out var xml) ? xml : string.Empty;

    public override bool Equals(object? obj) =>
        obj is XmlFileDocumentationProvider other && string.Equals(_path, other._path, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(_path);

    private IReadOnlyDictionary<string, string> Load()
    {
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            reader.MoveToContent();
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Name == "member" && reader.GetAttribute("name") is { } name)
                    members[name] = reader.ReadOuterXml();
                else
                    reader.Read();
            }
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"脚本引用的 XML 注释读取失败：{_path}，{exception.Message}");
        }
        return members;
    }
}
