using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace ScriptEngine.Wpf;

/// <summary>编辑器最左侧的断点栏：点一下加上或去掉断点；断点随所在的行移动，停用的断点是空心圆。</summary>
internal sealed class ScriptBreakpointMargin : AbstractMargin
{
    private const double MarginWidth = 18;
    private readonly TextDocument _document;
    private readonly List<Marker> _markers = new();
    private int _hoveredLine;

    public ScriptBreakpointMargin(TextDocument document)
    {
        _document = document;
        Cursor = Cursors.Arrow;
        ShowEnabled();
    }

    /// <summary>点了某一行；参数是从 1 开始的行号。</summary>
    public event EventHandler<int>? LineClicked;

    public ScriptEditorPalette Palette { get; set; } = ScriptEditorPalette.From(null, null);

    public bool IsEmpty => _markers.Count == 0;

    /// <summary>显示一组断点；这一行已经不在文档里的断点不显示。</summary>
    public void Show(IEnumerable<RoslynScriptBreakpoint> breakpoints)
    {
        _markers.Clear();
        var source = _document.Text;
        foreach (var breakpoint in breakpoints)
            if (breakpoint.Resolve(source) is { } line) Add(breakpoint, line);
        InvalidateVisual();
    }

    /// <summary>断点功能打开或关闭后更新提示和图形。</summary>
    public void ShowEnabled()
    {
        ToolTip = RoslynScriptSettings.BreakpointsEnabled ? "单击设置断点（F9），运行到这里时打开调试器" : "断点已在设置里关闭，运行时不会停下";
        InvalidateVisual();
    }

    /// <summary>加上断点；这一行已经有断点时去掉。</summary>
    public void Toggle(int line, string fileName)
    {
        if (_markers.RemoveAll(marker => marker.Anchor.Line == line) == 0)
            Add(new RoslynScriptBreakpoint(fileName, line, string.Empty), line);
        InvalidateVisual();
    }

    public void Clear()
    {
        _markers.Clear();
        InvalidateVisual();
    }

    /// <summary>全部断点当前的行号和文字；所在的行删掉后断点一起去掉。</summary>
    public IReadOnlyList<RoslynScriptBreakpoint> Current()
    {
        _markers.RemoveAll(marker => marker.Anchor.IsDeleted);
        foreach (var marker in _markers)
        {
            var line = _document.GetLineByNumber(marker.Anchor.Line);
            var text = _document.GetText(line);
            if (marker.Breakpoint.Line != line.LineNumber || !string.Equals(marker.Breakpoint.LineText, text, StringComparison.Ordinal))
                marker.Breakpoint = marker.Breakpoint with { Line = line.LineNumber, LineText = text };
        }
        return _markers.Select(marker => marker.Breakpoint)
            .GroupBy(breakpoint => breakpoint.Line).Select(group => group.First())
            .OrderBy(breakpoint => breakpoint.Line).ToArray();
    }

    /// <summary>整篇文字被替换后按原来那一行的文字找回断点。</summary>
    public void Restore() => Show(_markers.Select(marker => marker.Breakpoint).ToArray());

    protected override Size MeasureOverride(Size availableSize) => new(MarginWidth, 0);

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null) oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
        if (newTextView is not null) newTextView.VisualLinesChanged += OnVisualLinesChanged;
        base.OnTextViewChanged(oldTextView, newTextView);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        // 透明底色让整栏都能点。
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (TextView is not { VisualLinesValid: true } view) return;
        foreach (var visual in view.VisualLines)
        {
            var first = visual.FirstDocumentLine.LineNumber;
            var last = visual.LastDocumentLine.LineNumber;
            var marker = _markers.FirstOrDefault(item => !item.Anchor.IsDeleted && item.Anchor.Line >= first && item.Anchor.Line <= last);
            var hovered = marker is null && _hoveredLine == first;
            if (marker is null && !hovered) continue;
            var height = visual.TextLines[0].Height;
            var radius = Math.Min(6, height * 0.36);
            var center = new Point(MarginWidth / 2, visual.VisualTop - view.VerticalOffset + height / 2);
            if (hovered) drawingContext.PushOpacity(0.35);
            if (!RoslynScriptSettings.BreakpointsEnabled || (marker is not null && RoslynScriptDebugging.IsSuspended(marker.Breakpoint)))
                drawingContext.DrawEllipse(null, new Pen(Palette.Error, 1.5), center, radius - 0.75, radius - 0.75);
            else
                drawingContext.DrawEllipse(Palette.Error, null, center, radius, radius);
            if (hovered) drawingContext.Pop();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (LineAt(e) is not { } line) return;
        LineClicked?.Invoke(this, line);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Hover(LineAt(e) ?? 0);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        Hover(0);
    }

    private void Hover(int line)
    {
        if (_hoveredLine == line) return;
        _hoveredLine = line;
        InvalidateVisual();
    }

    private int? LineAt(MouseEventArgs e) =>
        TextView is { VisualLinesValid: true } view
            ? view.GetVisualLineFromVisualTop(e.GetPosition(view).Y + view.VerticalOffset)?.FirstDocumentLine.LineNumber
            : null;

    private void Add(RoslynScriptBreakpoint breakpoint, int line)
    {
        // 锚在这一行的第一个字上：在前面插入文字或换行时跟着走，整行删掉时一起去掉。
        var anchor = _document.CreateAnchor(TextUtilities.GetLeadingWhitespace(_document, _document.GetLineByNumber(line)).EndOffset);
        anchor.MovementType = AnchorMovementType.AfterInsertion;
        _markers.Add(new Marker(breakpoint, anchor));
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e) => InvalidateVisual();

    private sealed class Marker
    {
        public Marker(RoslynScriptBreakpoint breakpoint, TextAnchor anchor)
        {
            Breakpoint = breakpoint;
            Anchor = anchor;
        }

        public RoslynScriptBreakpoint Breakpoint { get; set; }

        public TextAnchor Anchor { get; }
    }
}
