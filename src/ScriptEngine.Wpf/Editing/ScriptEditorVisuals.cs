using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace ScriptEngine.Wpf;

/// <summary>按编辑器底色推导的配色：深色底用 VS 深色语法色，浅色底用 VS 浅色语法色。</summary>
internal sealed class ScriptEditorPalette
{
    private readonly Dictionary<RoslynScriptHighlightKind, Brush> _syntax;

    private ScriptEditorPalette(Color background, Color foreground)
    {
        Background = background;
        Foreground = foreground;
        IsDark = Luminance(background) < 0.5;
        _syntax = IsDark
            ? new Dictionary<RoslynScriptHighlightKind, Brush>
            {
                [RoslynScriptHighlightKind.Keyword] = Frozen(86, 156, 214),
                [RoslynScriptHighlightKind.String] = Frozen(206, 145, 120),
                [RoslynScriptHighlightKind.Comment] = Frozen(106, 153, 85),
                [RoslynScriptHighlightKind.Type] = Frozen(78, 201, 176),
                [RoslynScriptHighlightKind.Number] = Frozen(181, 206, 168),
                [RoslynScriptHighlightKind.Method] = Frozen(220, 220, 170),
                [RoslynScriptHighlightKind.Property] = Frozen(156, 220, 254),
                [RoslynScriptHighlightKind.XmlDocTag] = Frozen(128, 128, 128)
            }
            : new Dictionary<RoslynScriptHighlightKind, Brush>
            {
                [RoslynScriptHighlightKind.Keyword] = Frozen(0, 0, 255),
                [RoslynScriptHighlightKind.String] = Frozen(163, 21, 21),
                [RoslynScriptHighlightKind.Comment] = Frozen(0, 128, 0),
                [RoslynScriptHighlightKind.Type] = Frozen(43, 145, 175),
                [RoslynScriptHighlightKind.Number] = Frozen(9, 134, 88),
                [RoslynScriptHighlightKind.Method] = Frozen(116, 83, 31),
                [RoslynScriptHighlightKind.Property] = Frozen(31, 55, 127),
                [RoslynScriptHighlightKind.XmlDocTag] = Frozen(128, 128, 128)
            };
        BackgroundBrush = Frozen(background);
        ForegroundBrush = Frozen(foreground);
        Muted = Frozen(Blend(background, foreground, 0.6));
        LineNumber = Frozen(Blend(background, foreground, 0.45));
        CurrentLine = Frozen(Blend(background, foreground, IsDark ? 0.07 : 0.05));
        Selection = Frozen(Color.FromArgb(IsDark ? (byte)150 : (byte)90, 0, 122, 204));
        BraceBackground = Frozen(Blend(background, foreground, 0.14));
        BraceBorder = Frozen(Blend(background, foreground, 0.4));
        Error = Frozen(IsDark ? Color.FromRgb(245, 80, 80) : Color.FromRgb(218, 38, 38));
        Warning = Frozen(IsDark ? Color.FromRgb(245, 180, 60) : Color.FromRgb(196, 130, 0));
        PopupBackground = Frozen(Blend(background, foreground, IsDark ? 0.06 : 0.0));
        PopupAltBackground = Frozen(Blend(background, foreground, IsDark ? 0.1 : 0.04));
        PopupBorder = Frozen(Blend(background, foreground, 0.25));
        Accent = Frozen(IsDark ? Color.FromRgb(86, 156, 214) : Color.FromRgb(0, 102, 204));
        FoldMarker = Frozen(Blend(background, foreground, 0.65));
    }

    public Color Background { get; }
    public Color Foreground { get; }
    public bool IsDark { get; }
    public Brush BackgroundBrush { get; }
    public Brush ForegroundBrush { get; }
    public Brush Muted { get; }
    public Brush LineNumber { get; }
    public Brush CurrentLine { get; }
    public Brush Selection { get; }
    public Brush BraceBackground { get; }
    public Brush BraceBorder { get; }
    public Brush Error { get; }
    public Brush Warning { get; }
    public Brush PopupBackground { get; }
    public Brush PopupAltBackground { get; }
    public Brush PopupBorder { get; }
    public Brush Accent { get; }
    public Brush FoldMarker { get; }

    public static ScriptEditorPalette From(Brush? background, Brush? foreground)
    {
        var back = (background as SolidColorBrush)?.Color ?? Color.FromRgb(30, 30, 30);
        var fore = (foreground as SolidColorBrush)?.Color ?? (Luminance(back) < 0.5 ? Color.FromRgb(220, 220, 220) : Color.FromRgb(30, 30, 30));
        if (back.A < 255) back = Color.FromRgb(back.R, back.G, back.B);
        return new ScriptEditorPalette(back, fore);
    }

    public Brush? Syntax(RoslynScriptHighlightKind kind) => _syntax.TryGetValue(kind, out var brush) ? brush : null;

    public Brush Severity(DiagnosticSeverity severity) => severity == DiagnosticSeverity.Error ? Error : Warning;

    public static Color Blend(Color background, Color foreground, double amount)
    {
        var ratio = Math.Max(0d, Math.Min(1d, amount));
        return Color.FromRgb(
            (byte)Math.Round(background.R + (foreground.R - background.R) * ratio),
            (byte)Math.Round(background.G + (foreground.G - background.G) * ratio),
            (byte)Math.Round(background.B + (foreground.B - background.B) * ratio));
    }

    private static double Luminance(Color color) => (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255d;

    private static Brush Frozen(byte r, byte g, byte b) => Frozen(Color.FromRgb(r, g, b));

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// 语法色：即时的语法区间整篇替换；后台语义区间（类型、方法、属性）放在随文档偏移的段集合里，
/// 输入期间保留上一轮语义色，避免每个字符都把代码刷成纯文本再等后台结果。
/// </summary>
internal sealed class ScriptHighlightColorizer : DocumentColorizingTransformer
{
    private RoslynScriptHighlightSpan[] _syntax = Array.Empty<RoslynScriptHighlightSpan>();
    private TextSegmentCollection<HighlightSegment>? _semantic;

    public ScriptEditorPalette Palette { get; set; } = ScriptEditorPalette.From(null, null);

    public void Attach(TextDocument document) => _semantic = new TextSegmentCollection<HighlightSegment>(document);

    /// <summary>只替换语法区间（关键字、字符串、注释等），保留现有语义段。</summary>
    public void SetSyntax(IEnumerable<RoslynScriptHighlightSpan> spans, int documentLength) =>
        _syntax = Normalize(spans.Where(span => !IsSemantic(span.Kind)), documentLength);

    /// <summary>用完整结果替换全部区间。</summary>
    public void SetAll(IEnumerable<RoslynScriptHighlightSpan> spans, int documentLength)
    {
        var all = spans.ToArray();
        _syntax = Normalize(all.Where(span => !IsSemantic(span.Kind)), documentLength);
        if (_semantic is null) return;
        _semantic.Clear();
        foreach (var span in Normalize(all.Where(span => IsSemantic(span.Kind)), documentLength))
            _semantic.Add(new HighlightSegment { StartOffset = span.Start, Length = span.Length, Kind = span.Kind });
    }

    /// <summary>该位置是否位于字符串或注释中（括号匹配、引号配对用）。</summary>
    public bool IsLiteralOrComment(int offset)
    {
        var index = FirstEndingAfter(offset);
        return index < _syntax.Length
               && _syntax[index].Start <= offset
               && _syntax[index].Kind is RoslynScriptHighlightKind.String or RoslynScriptHighlightKind.Comment or RoslynScriptHighlightKind.XmlDocTag;
    }

    public bool IsCommentAt(int offset)
    {
        var index = FirstEndingAfter(offset);
        return index < _syntax.Length && _syntax[index].Start <= offset
               && _syntax[index].Kind is RoslynScriptHighlightKind.Comment or RoslynScriptHighlightKind.XmlDocTag;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        var lineStart = line.Offset;
        var lineEnd = line.EndOffset;
        if (_semantic is not null)
            foreach (var segment in _semantic.FindOverlappingSegments(lineStart, line.Length))
                Paint(Math.Max(lineStart, segment.StartOffset), Math.Min(lineEnd, segment.EndOffset), segment.Kind);
        for (var index = FirstEndingAfter(lineStart); index < _syntax.Length && _syntax[index].Start < lineEnd; index++)
        {
            var span = _syntax[index];
            Paint(Math.Max(lineStart, span.Start), Math.Min(lineEnd, span.Start + span.Length), span.Kind);
        }
    }

    private void Paint(int start, int end, RoslynScriptHighlightKind kind)
    {
        if (end <= start || Palette.Syntax(kind) is not { } brush) return;
        ChangeLinePart(start, end, element => element.TextRunProperties.SetForegroundBrush(brush));
    }

    /// <summary>区间按起点排序且互不重叠，因此终点也单调；二分找第一个终点在 offset 之后的区间。</summary>
    private int FirstEndingAfter(int offset)
    {
        int low = 0, high = _syntax.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_syntax[middle].Start + _syntax[middle].Length <= offset) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static RoslynScriptHighlightSpan[] Normalize(IEnumerable<RoslynScriptHighlightSpan> spans, int documentLength)
    {
        var result = new List<RoslynScriptHighlightSpan>();
        var lastEnd = 0;
        foreach (var span in spans.Where(span => span.Length > 0 && span.Start >= 0 && span.Start < documentLength).OrderBy(span => span.Start))
        {
            var start = Math.Max(span.Start, lastEnd);
            var end = Math.Min(documentLength, span.Start + span.Length);
            if (end <= start) continue;
            result.Add(new RoslynScriptHighlightSpan(start, end - start, span.Kind));
            lastEnd = end;
        }
        return result.ToArray();
    }

    private static bool IsSemantic(RoslynScriptHighlightKind kind) =>
        kind is RoslynScriptHighlightKind.Type or RoslynScriptHighlightKind.Method or RoslynScriptHighlightKind.Property;

    private sealed class HighlightSegment : TextSegment
    {
        public RoslynScriptHighlightKind Kind { get; set; }
    }
}

/// <summary>错误 / 警告波浪线；段随编辑移动，重新诊断时整体替换。</summary>
internal sealed class ScriptDiagnosticRenderer : IBackgroundRenderer
{
    private readonly TextSegmentCollection<DiagnosticSegment> _segments;

    public ScriptDiagnosticRenderer(TextDocument document) => _segments = new TextSegmentCollection<DiagnosticSegment>(document);

    public ScriptEditorPalette Palette { get; set; } = ScriptEditorPalette.From(null, null);

    public KnownLayer Layer => KnownLayer.Selection;

    public void Set(IEnumerable<RoslynScriptDiagnostic> diagnostics, int documentLength)
    {
        _segments.Clear();
        if (documentLength == 0) return;
        foreach (var diagnostic in diagnostics)
        {
            var start = diagnostic.Length == 0
                ? Math.Max(0, Math.Min(documentLength - 1, diagnostic.Start - 1))
                : Math.Max(0, Math.Min(documentLength - 1, diagnostic.Start));
            var length = Math.Max(1, diagnostic.Length == 0 ? 1 : Math.Min(diagnostic.Length, documentLength - start));
            _segments.Add(new DiagnosticSegment(diagnostic) { StartOffset = start, Length = length });
        }
    }

    public void Clear() => _segments.Clear();

    public RoslynScriptDiagnostic? At(int offset) =>
        _segments.FindSegmentsContaining(offset).OrderByDescending(segment => segment.Diagnostic.Severity).FirstOrDefault()?.Diagnostic;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (_segments.Count == 0 || !textView.VisualLinesValid || textView.VisualLines.Count == 0) return;
        var first = textView.VisualLines[0].FirstDocumentLine.Offset;
        var last = textView.VisualLines[textView.VisualLines.Count - 1].LastDocumentLine.EndOffset;
        foreach (var segment in _segments.FindOverlappingSegments(first, last - first))
        {
            var pen = new Pen(Palette.Severity(segment.Diagnostic.Severity), 1.1);
            pen.Freeze();
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
                drawingContext.DrawGeometry(null, pen, Squiggle(rect.BottomLeft, Math.Max(4, rect.Width)));
        }
    }

    private static Geometry Squiggle(Point start, double width)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(start.X, start.Y - 1), false, false);
            var up = true;
            for (var x = 2.0; x <= width; x += 2.0, up = !up)
                context.LineTo(new Point(start.X + x, start.Y + (up ? -3 : -1)), true, true);
        }
        geometry.Freeze();
        return geometry;
    }

    private sealed class DiagnosticSegment : TextSegment
    {
        public DiagnosticSegment(RoslynScriptDiagnostic diagnostic) => Diagnostic = diagnostic;
        public RoslynScriptDiagnostic Diagnostic { get; }
    }
}

/// <summary>光标旁或所在块的成对括号高亮。</summary>
internal sealed class ScriptBraceRenderer : IBackgroundRenderer
{
    private int _first = -1;
    private int _second = -1;

    public ScriptEditorPalette Palette { get; set; } = ScriptEditorPalette.From(null, null);

    public KnownLayer Layer => KnownLayer.Selection;

    public bool Set(int first, int second)
    {
        if (first == _first && second == _second) return false;
        _first = first;
        _second = second;
        return true;
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (_first < 0 || textView.Document is null) return;
        var pen = new Pen(_second < 0 ? Palette.Error : Palette.BraceBorder, 1);
        pen.Freeze();
        foreach (var offset in new[] { _first, _second })
        {
            if (offset < 0 || offset >= textView.Document.TextLength) continue;
            var builder = new BackgroundGeometryBuilder { CornerRadius = 1, AlignToWholePixels = true };
            builder.AddSegment(textView, new TextSegment { StartOffset = offset, Length = 1 });
            if (builder.CreateGeometry() is { } geometry) drawingContext.DrawGeometry(_second < 0 ? null : Palette.BraceBackground, pen, geometry);
        }
    }
}

/// <summary>编辑器右侧的诊断概览条：按行比例标出错误和警告，点击跳到最近的一处。</summary>
internal sealed class ScriptDiagnosticOverviewBar : FrameworkElement
{
    private IReadOnlyList<RoslynScriptDiagnostic> _diagnostics = Array.Empty<RoslynScriptDiagnostic>();
    private int _lineCount = 1;

    public ScriptDiagnosticOverviewBar()
    {
        Width = 12;
        Cursor = Cursors.Hand;
        ToolTipService.SetInitialShowDelay(this, 200);
    }

    public ScriptEditorPalette Palette { get; set; } = ScriptEditorPalette.From(null, null);

    /// <summary>点击某处标记时发生，参数为从零开始的行号。</summary>
    public event EventHandler<int>? LineRequested;

    public void SetDiagnostics(IReadOnlyList<RoslynScriptDiagnostic> diagnostics, int lineCount)
    {
        _diagnostics = diagnostics;
        _lineCount = Math.Max(1, lineCount);
        var errors = diagnostics.Count(item => item.Severity == DiagnosticSeverity.Error);
        var warnings = diagnostics.Count - errors;
        ToolTip = diagnostics.Count == 0 ? "没有错误或警告" : string.Format(CultureInfo.CurrentCulture, "{0} 个错误，{1} 个警告", errors, warnings);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        drawingContext.DrawRectangle(Palette.BackgroundBrush, null, new Rect(RenderSize));
        var height = Math.Max(1, ActualHeight - 4);
        foreach (var diagnostic in _diagnostics.OrderBy(item => item.Severity))
        {
            var y = 2 + height * Math.Max(0, diagnostic.Line - 1) / _lineCount;
            drawingContext.DrawRectangle(Palette.Severity(diagnostic.Severity), null, new Rect(2, Math.Min(y, ActualHeight - 3), Math.Max(2, ActualWidth - 4), 3));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_diagnostics.Count == 0) return;
        var line = (int)(e.GetPosition(this).Y / Math.Max(1, ActualHeight) * _lineCount);
        var nearest = _diagnostics.OrderBy(item => Math.Abs(item.Line - 1 - line)).First();
        LineRequested?.Invoke(this, Math.Max(0, nearest.Line - 1));
        e.Handled = true;
    }
}
