using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace ScriptEngine.Language;

/// <summary>
/// 从 XML 注释文件取成员注释。文件只扫描一遍，记下每个成员的位置；内容按需读取，内存紧张时可以回收。
/// 框架的一个 DLL 对应多个注释文件，按顺序查找。
/// </summary>
internal sealed class XmlFileDocumentationProvider : DocumentationProvider
{
    private readonly XmlDocumentationFile[] _files;

    public XmlFileDocumentationProvider(IEnumerable<string> paths) =>
        _files = paths.Select(path => new XmlDocumentationFile(path)).ToArray();

    protected override string GetDocumentationForSymbol(
        string documentationMemberID,
        CultureInfo preferredCulture,
        CancellationToken cancellationToken = default)
    {
        foreach (var file in _files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Find(documentationMemberID) is { } xml) return xml;
        }
        return string.Empty;
    }

    public override bool Equals(object? obj) =>
        obj is XmlFileDocumentationProvider other
        && _files.Select(file => file.Path).SequenceEqual(other._files.Select(file => file.Path), StringComparer.OrdinalIgnoreCase);

    public override int GetHashCode() => _files.Length == 0 ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(_files[0].Path);

    private sealed class XmlDocumentationFile
    {
        private static readonly byte[] MemberStart = Encoding.UTF8.GetBytes("<member name=\"");
        private static readonly byte[] MemberEnd = Encoding.UTF8.GetBytes("</member>");
        private readonly object _gate = new();
        private readonly WeakReference<byte[]> _content = new(Array.Empty<byte>());
        private Dictionary<string, (int Start, int Length)>? _members;

        public XmlDocumentationFile(string path) => Path = path;

        public string Path { get; }

        public string? Find(string member)
        {
            lock (_gate)
            {
                try
                {
                    byte[]? content = null;
                    _members ??= Scan(content = Read());
                    if (!_members.TryGetValue(member, out var position)) return null;
                    content ??= Read();
                    // 文件在运行期间被替换过时位置会失效，重新扫描。
                    if (!IsMember(content, position.Start, member))
                    {
                        _members = Scan(content);
                        if (!_members.TryGetValue(member, out position)) return null;
                    }
                    return Encoding.UTF8.GetString(content, position.Start, position.Length);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine($"脚本引用的 XML 注释读取失败：{Path}，{exception.Message}");
                    _members ??= new Dictionary<string, (int, int)>();
                    return null;
                }
            }
        }

        private byte[] Read()
        {
            if (_content.TryGetTarget(out var content) && content.Length > 0) return content;
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream((int)stream.Length);
            stream.CopyTo(buffer);
            content = buffer.ToArray();
            _content.SetTarget(content);
            return content;
        }

        private static Dictionary<string, (int Start, int Length)> Scan(byte[] content)
        {
            var members = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
            var position = 0;
            while (Next(content, MemberStart, position) is var start and >= 0)
            {
                var name = start + MemberStart.Length;
                var nameEnd = Array.IndexOf(content, (byte)'"', name);
                var end = nameEnd < 0 ? -1 : Next(content, MemberEnd, nameEnd);
                if (end < 0) break;
                end += MemberEnd.Length;
                members[Encoding.UTF8.GetString(content, name, nameEnd - name)] = (start, end - start);
                position = end;
            }
            return members;
        }

        private static bool IsMember(byte[] content, int start, string member)
        {
            var name = Encoding.UTF8.GetBytes(member + "\"");
            return start + MemberStart.Length + name.Length <= content.Length
                && content.AsSpan(start, MemberStart.Length).SequenceEqual(MemberStart)
                && content.AsSpan(start + MemberStart.Length, name.Length).SequenceEqual(name);
        }

        private static int Next(byte[] content, byte[] value, int start)
        {
            var index = content.AsSpan(start).IndexOf(value);
            return index < 0 ? -1 : start + index;
        }
    }
}
