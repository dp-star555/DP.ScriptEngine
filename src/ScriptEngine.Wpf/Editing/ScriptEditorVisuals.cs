using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;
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
        Occurrence = Frozen(Blend(background, foreground, IsDark ? 0.16 : 0.1));
        Match = Frozen(IsDark ? Color.FromArgb(120, 200, 150, 40) : Color.FromArgb(130, 255, 205, 70));
        Error = Frozen(IsDark ? Color.FromRgb(245, 80, 80) : Color.FromRgb(218, 38, 38));
        Warning = Frozen(IsDark ? Color.FromRgb(245, 180, 60) : Color.FromRgb(196, 130, 0));
        PopupBackground = Frozen(Blend(background, foreground, IsDark ? 0.06 : 0.0));
        PopupAltBackground = Frozen(Blend(background, foreground, IsDark ? 0.1 : 0.04));
        PopupBorder = Frozen(Blend(background, foreground, 0.25));
        Accent = Frozen(IsDark ? Color.FromRgb(86, 156, 214) : Color.FromRgb(0, 102, 204));
        FoldMarker = Frozen(Blend(background, foreground, 0.35));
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
    /// <summary>光标所在变量的其他位置。</summary>
    public Brush Occurrence { get; }

    /// <summary>查找到的匹配。</summary>
    public Brush Match { get; }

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

    internal IReadOnlyList<RoslynScriptHighlightSpan> Syntax => _syntax;

    public void Attach(TextDocument document) => _semantic = new TextSegmentCollection<HighlightSegment>(document);

    /// <summary>文字改动后先把已有颜色移到新位置，后台算出准确结果之前界面不会变成纯色。</summary>
    public void Shift(int offset, int removed, int inserted, bool insertsLineBreak)
    {
        var shift = inserted - removed;
        var end = offset + removed;
        var result = new List<RoslynScriptHighlightSpan>(_syntax.Length);
        foreach (var span in _syntax)
        {
            var spanEnd = span.Start + span.Length;
            // 接着注释末尾往下写，仍然是注释。
            var extends = spanEnd == offset && removed == 0 && !insertsLineBreak && span.Kind == RoslynScriptHighlightKind.Comment;
            if (spanEnd <= offset && !extends) result.Add(span);
            else if (span.Start >= end && !extends) result.Add(shift == 0 ? span : span with { Start = span.Start + shift });
            else
            {
                var start = Math.Min(span.Start, offset);
                var length = Math.Max(spanEnd, end) + shift - start;
                if (length > 0 && (result.Count == 0 || result[result.Count - 1].Start + result[result.Count - 1].Length <= start))
                    result.Add(span with { Start = start, Length = length });
            }
        }
        _syntax = result.ToArray();
    }

    /// <summary>只替换语法区间（关键字、字符串、注释等），保留现有语义段；返回颜色有变化、需要重画的范围。</summary>
    public (int Start, int End)? SetSyntax(IEnumerable<RoslynScriptHighlightSpan> spans, int documentLength)
    {
        var previous = _syntax;
        _syntax = Normalize(spans.Where(span => !IsSemantic(span.Kind)), documentLength);
        return Difference(previous, _syntax);
    }

    /// <summary>用完整结果替换全部区间；返回颜色有变化、需要重画的范围。</summary>
    public (int Start, int End)? SetAll(IEnumerable<RoslynScriptHighlightSpan> spans, int documentLength)
    {
        var all = spans.ToArray();
        var syntax = SetSyntax(all, documentLength);
        if (_semantic is null) return syntax;
        var previous = _semantic.Where(item => item.Length > 0)
            .Select(item => new RoslynScriptHighlightSpan(item.StartOffset, item.Length, item.Kind)).ToArray();
        var next = Normalize(all.Where(span => IsSemantic(span.Kind)), documentLength);
        if (Difference(previous, next) is not { } semantic) return syntax;
        _semantic.Clear();
        foreach (var span in next)
            _semantic.Add(new HighlightSegment { StartOffset = span.Start, Length = span.Length, Kind = span.Kind });
        return syntax is { } other ? (Math.Min(other.Start, semantic.Start), Math.Max(other.End, semantic.End)) : semantic;
    }

    private static (int Start, int End)? Difference(RoslynScriptHighlightSpan[] previous, RoslynScriptHighlightSpan[] next)
    {
        var first = 0;
        while (first < previous.Length && first < next.Length && previous[first] == next[first]) first++;
        if (first == previous.Length && first == next.Length) return null;
        var last = 0;
        while (last < previous.Length - first && last < next.Length - first
               && previous[previous.Length - 1 - last] == next[next.Length - 1 - last]) last++;
        var start = int.MaxValue;
        var end = 0;
        foreach (var spans in new[] { previous, next })
        {
            if (spans.Length - last <= first) continue;
            start = Math.Min(start, spans[first].Start);
            end = Math.Max(end, spans[spans.Length - 1 - last].Start + spans[spans.Length - 1 - last].Length);
        }
        return (start, end);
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
    private readonly TextDocument _document;
    private readonly TextSegmentCollection<DiagnosticSegment> _segments;

    public ScriptDiagnosticRenderer(TextDocument document)
    {
        _document = document;
        _segments = new TextSegmentCollection<DiagnosticSegment>(document);
    }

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
            _segments.Add(new DiagnosticSegment(diagnostic, diagnostic.Length == 0 ? diagnostic.Start - start : 0) { StartOffset = start, Length = length });
        }
    }

    public RoslynScriptDiagnostic? At(int offset) =>
        _segments.FindSegmentsContaining(offset).Where(segment => segment.Length > 0)
            .OrderByDescending(segment => segment.Diagnostic.Severity).FirstOrDefault() is { } found ? Relocate(found) : null;

    /// <summary>对应文字还在的诊断数量。</summary>
    public int Count => _segments.Count(segment => segment.Length > 0);

    /// <summary>全部诊断在当前文档里的位置，按先后排列；对应文字已删掉的不算。</summary>
    public IReadOnlyList<RoslynScriptDiagnostic> Current() =>
        _segments.Where(segment => segment.Length > 0).Select(Relocate).ToArray();

    /// <summary>这处改动（改动前的位置）是否落在上次运行出错的那一行。</summary>
    public bool TouchesRuntimeError(int offset, int length)
    {
        foreach (var segment in _segments)
        {
            if (segment.Diagnostic.Origin != RoslynScriptDiagnosticOrigin.Runtime) continue;
            var line = _document.GetLineByOffset(segment.StartOffset);
            if (offset <= line.EndOffset && offset + length >= line.Offset) return true;
        }
        return false;
    }

    private RoslynScriptDiagnostic Relocate(DiagnosticSegment segment)
    {
        var location = _document.GetLocation(segment.StartOffset);
        return segment.Diagnostic with
        {
            Start = segment.StartOffset + segment.Offset,
            Length = segment.Diagnostic.Length == 0 ? 0 : segment.Length,
            Line = location.Line,
            Column = location.Column
        };
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (_segments.Count == 0 || !textView.VisualLinesValid || textView.VisualLines.Count == 0) return;
        var first = textView.VisualLines[0].FirstDocumentLine.Offset;
        var last = textView.VisualLines[textView.VisualLines.Count - 1].LastDocumentLine.EndOffset;
        foreach (var segment in _segments.FindOverlappingSegments(first, last - first))
        {
            if (segment.Length == 0) continue;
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
        public DiagnosticSegment(RoslynScriptDiagnostic diagnostic, int offset)
        {
            Diagnostic = diagnostic;
            Offset = offset;
        }

        public RoslynScriptDiagnostic Diagnostic { get; }

        /// <summary>零长度诊断（例如缺分号）画在前一个字符下面，这里记住和原位置的差。</summary>
        public int Offset { get; }
    }
}

/// <summary>给一组文字加底色：光标所在变量的全部出现位置，或查找的全部匹配。</summary>
internal sealed class ScriptMarkRenderer : IBackgroundRenderer
{
    private readonly TextSegmentCollection<TextSegment> _segments;
    private readonly Func<ScriptEditorPalette, Brush> _fill;

    public ScriptMarkRenderer(TextDocument document, Func<ScriptEditorPalette, Brush> fill)
    {
        _segments = new TextSegmentCollection<TextSegment>(document);
        _fill = fill;
    }

    public ScriptEditorPalette Palette { get; set; } = ScriptEditorPalette.From(null, null);

    public KnownLayer Layer => KnownLayer.Selection;

    /// <summary>替换全部标记；前后都为空时返回 false，不用重画。</summary>
    public bool Set(IReadOnlyList<RoslynScriptTextSpan> spans)
    {
        if (_segments.Count == 0 && spans.Count == 0) return false;
        _segments.Clear();
        foreach (var span in spans) _segments.Add(new TextSegment { StartOffset = span.Start, Length = span.Length });
        return true;
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (_segments.Count == 0 || !textView.VisualLinesValid || textView.VisualLines.Count == 0) return;
        var first = textView.VisualLines[0].FirstDocumentLine.Offset;
        var last = textView.VisualLines[textView.VisualLines.Count - 1].LastDocumentLine.EndOffset;
        var builder = new BackgroundGeometryBuilder { CornerRadius = 2, AlignToWholePixels = true };
        foreach (var segment in _segments.FindOverlappingSegments(first, last - first))
        {
            if (segment.Length == 0) continue;
            builder.AddSegment(textView, segment);
            builder.CloseFigure();
        }
        if (builder.CreateGeometry() is { } geometry) drawingContext.DrawGeometry(_fill(Palette), null, geometry);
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

/// <summary>
/// 编辑器右侧的诊断概览条，点击跳到最近的一处。内容不用滚动时标记与出错的那一行对齐；
/// 需要滚动时按整篇内容的比例标在滚动条旁边，滑块经过标记时那一行就在画面里。
/// </summary>
internal sealed class ScriptDiagnosticOverviewBar : FrameworkElement
{
    private const double MarkHeight = 3;
    private readonly TextView _view;
    private IReadOnlyList<RoslynScriptDiagnostic> _diagnostics = Array.Empty<RoslynScriptDiagnostic>();
    private (double Top, double Scale) _placement;

    public ScriptDiagnosticOverviewBar(TextView view)
    {
        _view = view;
        Width = 12;
        Cursor = Cursors.Hand;
        ToolTipService.SetInitialShowDelay(this, 200);
        // 折叠、缩放、改变大小或出现滚动条都会改变标记的位置，这些都要等布局完成后才知道。
        LayoutUpdated += (_, _) =>
        {
            if (_diagnostics.Count > 0 && GetPlacement() != _placement) InvalidateVisual();
        };
    }

    public ScriptEditorPalette Palette { get; set; } = ScriptEditorPalette.From(null, null);

    /// <summary>正在标出的诊断数量。</summary>
    public int Count => _diagnostics.Count;

    /// <summary>点击某处时发生，参数是离它最近的一处诊断。</summary>
    public event EventHandler<RoslynScriptDiagnostic>? DiagnosticRequested;

    public void SetDiagnostics(IReadOnlyList<RoslynScriptDiagnostic> diagnostics)
    {
        _diagnostics = diagnostics;
        var errors = diagnostics.Count(item => item.Severity == DiagnosticSeverity.Error);
        var warnings = diagnostics.Count - errors;
        ToolTip = diagnostics.Count == 0 ? "没有错误或警告" : string.Format(CultureInfo.CurrentCulture, "{0} 个错误，{1} 个警告", errors, warnings);
        InvalidateVisual();
    }

    /// <summary>标记中心在概览条里的高度。</summary>
    internal double GetMarkCenter(RoslynScriptDiagnostic diagnostic)
    {
        var (top, scale) = GetPlacement();
        var line = Math.Max(1, Math.Min(_view.Document.LineCount, diagnostic.Line));
        // 出错的行折叠起来时，标在还看得见的那一行上。
        if (_view.GetService(typeof(FoldingManager)) is FoldingManager folding)
            foreach (var section in folding.GetFoldingsContaining(_view.Document.GetLineByNumber(line).Offset))
                if (section.IsFolded) line = Math.Min(line, _view.Document.GetLineByOffset(section.StartOffset).LineNumber);
        var center = top + (_view.GetVisualTopByDocumentLine(line) + _view.DefaultLineHeight / 2) * scale;
        return Math.Max(MarkHeight / 2, Math.Min(ActualHeight - MarkHeight / 2, center));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        drawingContext.DrawRectangle(Palette.BackgroundBrush, null, new Rect(RenderSize));
        _placement = GetPlacement();
        if (_view.Document is null || ActualHeight < MarkHeight) return;
        foreach (var diagnostic in _diagnostics.OrderBy(item => item.Severity))
            drawingContext.DrawRectangle(
                Palette.Severity(diagnostic.Severity),
                null,
                new Rect(2, GetMarkCenter(diagnostic) - MarkHeight / 2, Math.Max(2, ActualWidth - 4), MarkHeight));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_diagnostics.Count == 0) return;
        RequestNearest(e.GetPosition(this).Y);
        e.Handled = true;
    }

    internal void RequestNearest(double y) =>
        DiagnosticRequested?.Invoke(this, _diagnostics.OrderBy(item => Math.Abs(GetMarkCenter(item) - y)).First());

    /// <summary>内容顶端在概览条里的高度，以及内容高度到概览条的比例。</summary>
    private (double Top, double Scale) GetPlacement()
    {
        if (!IsVisible || !_view.IsVisible) return (0, 1);
        if (((IScrollInfo)_view).ScrollOwner is { ComputedVerticalScrollBarVisibility: Visibility.Visible, ExtentHeight: > 0 } owner && owner.ExtentHeight > owner.ViewportHeight)
        {
            // 滑块只在滚动条两端箭头之间移动；宿主的样式里没有标准滚动条时按可见区域算。
            var track = (owner.Template?.FindName("PART_VerticalScrollBar", owner) as ScrollBar)?.Track;
            var area = track is { ActualHeight: > 0 } ? (FrameworkElement)track : _view;
            return (TopOf(area), area.ActualHeight / owner.ExtentHeight);
        }
        return (TopOf(_view) - _view.VerticalOffset, 1);
    }

    private double TopOf(Visual element) => element.TransformToVisual(this).Transform(default).Y;
}
