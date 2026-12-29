using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Indentation;
using ICSharpCode.AvalonEdit.Rendering;
using ScriptEngine.Workspaces;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;
using SyntaxFacts = Microsoft.CodeAnalysis.CSharp.SyntaxFacts;
using ScriptEngine.Language;

namespace ScriptEngine.Wpf;

/// <summary>
/// 基于 AvalonEdit 渲染、由 Roslyn 提供语义能力的原生 WPF C# 编辑器：语法 / 语义着色、实时诊断波浪线和概览条、
/// 补全、签名帮助、悬停信息、折叠、括号匹配、代码片段、查找替换、格式化和快速修复。
/// 配色跟随 <see cref="Control.Background"/> / <see cref="Control.Foreground"/>（深色底与浅色底各一套语法色）。
/// </summary>
public sealed class RoslynScriptEditorControl : UserControl, IDisposable
{
    private const double DefaultFontSize = 14;
    private readonly TextEditor _editor = new();
    private readonly ScriptDiagnosticOverviewBar _overview;
    private readonly ScriptBreakpointMargin _breakpoints;
    private readonly LineNumberMargin? _lineNumbers;
    private readonly ScriptHighlightColorizer _colorizer = new();
    private readonly ScriptDiagnosticRenderer _diagnosticRenderer;
    private readonly ScriptBraceRenderer _braceRenderer = new();
    private readonly ScriptMarkRenderer _occurrences;
    private readonly ScriptMarkRenderer _matches;
    private readonly ScriptToolbar _toolbar;
    private readonly ScriptStatusBar _statusBar = new();
    private readonly ScriptFindBar _findBar;
    private readonly FoldingManager _folding;
    private readonly DispatcherTimer _highlightTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly DispatcherTimer _completionTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _diagnosticTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer _occurrenceTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly ScriptCompletionPopup _completion = new();
    private readonly ScriptCallTip _callTip = new();
    private readonly ScriptEditorInputBehavior _input = new();
    private CancellationTokenSource? _highlightCancellation;
    private CancellationTokenSource? _completionCancellation;
    private CancellationTokenSource? _diagnosticCancellation;
    private CancellationTokenSource? _signatureCancellation;
    private CancellationTokenSource? _quickInfoCancellation;
    private CancellationTokenSource? _occurrenceCancellation;
    // 没有具体代码位置的错误（引用缺失、入口不对等），只出现在错误列表里。
    private IReadOnlyList<RoslynScriptDiagnostic> _generalDiagnostics = Array.Empty<RoslynScriptDiagnostic>();
    private ScriptEditorPalette _palette = ScriptEditorPalette.From(null, null);
    private RoslynScriptEnvironment _scriptEnvironment = new();
    private IRoslynScriptCompletionProvider? _completionProvider;
    private string? _scriptId;
    private RoslynScriptService _scriptService = new();
    private bool _ownsScriptService = true;
    private bool _autoCompletionEnabled = true;
    private int _autoCompletionMinimumPrefixLength = 2;
    private bool _liveDiagnosticsEnabled = true;
    private bool _settingText;
    private bool _insertingPair;
    private bool _disposed;
    private bool _syntaxScheduled;
    private bool _syntaxRunning;
    private bool _runtimeErrorTouched;
    private bool _warmedUp;
    private bool _paused;
    private bool _diagnosticsPending;
    private bool _publishingBreakpoints;
    private bool _replacedAll;
    private bool _chordStarted;
    private int _textVersion;
    private int _diagnosedLineCount;
    private int _zoom;

    /// <summary>创建编辑器。</summary>
    public RoslynScriptEditorControl()
    {
        _editor.FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New");
        _editor.FontSize = DefaultFontSize;
        _editor.ShowLineNumbers = true;
        _editor.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        _editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _editor.Options.ConvertTabsToSpaces = true;
        _editor.Options.IndentationSize = 4;
        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;
        _editor.Options.HighlightCurrentLine = true;
        _editor.Options.EnableRectangularSelection = true;
        _editor.Options.CutCopyWholeLine = true;
        _editor.TextArea.IndentationStrategy = new RoslynIndentationStrategy(this);
        _editor.TextArea.TextView.LineTransformers.Add(_colorizer);
        _colorizer.Attach(_editor.Document);
        _diagnosticRenderer = new ScriptDiagnosticRenderer(_editor.Document);
        _overview = new ScriptDiagnosticOverviewBar(_editor.TextArea.TextView);
        _occurrences = new ScriptMarkRenderer(_editor.Document, palette => palette.Occurrence);
        _matches = new ScriptMarkRenderer(_editor.Document, palette => palette.Match);
        _editor.TextArea.TextView.BackgroundRenderers.Add(_occurrences);
        _editor.TextArea.TextView.BackgroundRenderers.Add(_matches);
        _editor.TextArea.TextView.BackgroundRenderers.Add(_diagnosticRenderer);
        _editor.TextArea.TextView.BackgroundRenderers.Add(_braceRenderer);
        _folding = FoldingManager.Install(_editor.TextArea);

        // 行号左侧留白，行号和折叠标记之间不要自带的虚线。
        foreach (var margin in _editor.TextArea.LeftMargins)
        {
            if (margin is LineNumberMargin numbers) _lineNumbers = numbers;
            else if (margin is System.Windows.Shapes.Line line) line.Visibility = Visibility.Collapsed;
        }

        _breakpoints = new ScriptBreakpointMargin(_editor.Document);
        _breakpoints.LineClicked += (_, line) => ToggleBreakpoint(line);
        _editor.TextArea.LeftMargins.Insert(0, _breakpoints);
        ScriptId = null;
        _findBar = new ScriptFindBar(this);
        _toolbar = new ScriptToolbar(() => this, EditReferences);
        var layout = new DockPanel();
        DockPanel.SetDock(_toolbar, Dock.Top);
        DockPanel.SetDock(_overview, Dock.Right);
        DockPanel.SetDock(_statusBar, Dock.Bottom);
        layout.Children.Add(_toolbar);
        layout.Children.Add(_statusBar);
        layout.Children.Add(_overview);
        var code = new Grid();
        code.Children.Add(_editor);
        code.Children.Add(_findBar);
        layout.Children.Add(code);
        Content = layout;

        _overview.DiagnosticRequested += (_, diagnostic) => NavigateToDiagnostic(diagnostic);
        _statusBar.DiagnosticRequested += (_, diagnostic) => NavigateToDiagnostic(diagnostic);
        _completion.ItemAccepted += (_, item) => CommitCompletion(item);
        _highlightTimer.Tick += async (_, _) =>
        {
            _highlightTimer.Stop();
            try
            {
                _findBar.Search(reveal: false);
                await UpdateFoldingAsync();
                await HighlightAsync();
                WarmUp();
            }
            catch (OperationCanceledException)
            {
                // 新文本的分析已经取代本次请求。
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"Script semantic highlighting failed: {exception}");
            }
        };
        _completionTimer.Tick += (_, _) =>
        {
            _completionTimer.Stop();
            _ = ShowAutomaticCompletionsAsync();
        };
        _diagnosticTimer.Tick += (_, _) =>
        {
            _diagnosticTimer.Stop();
            _ = AnalyzeDiagnosticsAsync();
        };
        _occurrenceTimer.Tick += (_, _) =>
        {
            _occurrenceTimer.Stop();
            _ = MarkOccurrencesAsync();
        };
        _editor.Document.Changing += (_, e) => _runtimeErrorTouched |= _diagnosticRenderer.TouchesRuntimeError(e.Offset, e.RemovalLength);
        _editor.Document.Changed += (_, e) =>
        {
            _textVersion++;
            _replacedAll |= e.Offset == 0 && e.RemovalLength > 0 && e.InsertionLength == TextLength;
            if (!_settingText) _colorizer.Shift(e.Offset, e.RemovalLength, e.InsertionLength, e.InsertedText.IndexOf('\n', 0, e.InsertionLength) >= 0);
        };
        _editor.Document.TextChanged += (_, _) => OnDocumentChanged();
        _editor.Document.UndoStack.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UndoStack.IsOriginalFile)) ModifiedChanged?.Invoke(this, EventArgs.Empty);
            else if (e.PropertyName is nameof(UndoStack.CanUndo) or nameof(UndoStack.CanRedo)) OnUndoStateChanged();
        };
        _editor.TextArea.TextEntering += OnTextEntering;
        _editor.TextArea.TextEntered += OnTextEntered;
        _editor.TextArea.PreviewKeyDown += OnPreviewKeyDown;
        _editor.TextArea.Caret.PositionChanged += (_, _) => OnCaretMoved();
        _editor.TextArea.PreviewMouseDown += (_, _) => ClearCompletionState();
        _editor.TextArea.LostKeyboardFocus += (_, e) =>
        {
            if (e.NewFocus is DependencyObject target && IsAncestorOf(target)) return;
            ClearCompletionState();
            _callTip.Hide();
        };
        _editor.TextArea.TextView.MouseHover += async (_, e) => await ShowHoverAsync(e);
        _editor.TextArea.TextView.MouseHoverStopped += (_, _) => HideHover();
        _editor.TextArea.TextView.ScrollOffsetChanged += (_, _) =>
        {
            ClearCompletionState();
            _callTip.Hide();
        };
        _editor.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            Zoom += e.Delta > 0 ? 1 : -1;
            e.Handled = true;
        };
        _editor.ContextMenuOpening += (_, _) => _editor.ContextMenu = CreateContextMenu();
        _editor.ContextMenu = new ContextMenu();
        ApplyAppearance();
        // 断点是进程级的：只在控件显示期间订阅，避免静态事件一直引用已关闭的编辑器。
        Loaded += (_, _) =>
        {
            RoslynScriptDebugging.BreakpointsChanged -= OnBreakpointsChanged;
            RoslynScriptDebugging.BreakpointsChanged += OnBreakpointsChanged;
            RoslynScriptSettings.Changed -= OnSettingsChanged;
            RoslynScriptSettings.Changed += OnSettingsChanged;
            _breakpoints.ShowEnabled();
            ShowBreakpoints();
            if (!_paused) return;
            // 切走页签时停下的分析，切回来接着做。
            _paused = false;
            ScheduleHighlight();
            if (_diagnosticsPending) ScheduleDiagnostics();
        };
        Unloaded += (_, _) =>
        {
            RoslynScriptDebugging.BreakpointsChanged -= OnBreakpointsChanged;
            RoslynScriptSettings.Changed -= OnSettingsChanged;
            // 不显示时不分析；宿主忘了 Dispose 时，计时器和分析也不会拖住已关闭的编辑器。
            _paused = true;
            StopBackgroundWork();
        };
    }

    /// <summary>用户输入一个字符后发生（项目编辑器用来安排跨文件补全）。</summary>
    public event EventHandler<char>? CharacterEntered;

    /// <summary>用户编辑文本后发生；程序设置 <see cref="ScriptText"/> 不触发。</summary>
    public event EventHandler? TextChanged;

    /// <summary>用户按 F12 请求跳转定义时发生；未订阅时由单文件编辑器自行处理。</summary>
    public event EventHandler<ScriptDefinitionRequestedEventArgs>? DefinitionRequested;

    /// <summary>用户按 F2 请求项目级重命名时发生。</summary>
    public event EventHandler<ScriptSymbolRequestedEventArgs>? RenameRequested;

    /// <summary>用户按 Shift+F12 请求查找项目引用时发生。</summary>
    public event EventHandler<ScriptSymbolRequestedEventArgs>? FindReferencesRequested;

    /// <summary>用户按 Ctrl+. 请求项目级代码修复时发生。</summary>
    public event EventHandler<ScriptSymbolRequestedEventArgs>? CodeFixRequested;

    /// <summary>文档进入或离开已保存状态时发生。</summary>
    public event EventHandler? ModifiedChanged;

    /// <summary>用户在工具栏里改了 DLL 引用后发生；新的引用已经在 <see cref="ScriptEnvironment"/> 里，由宿主保存。</summary>
    public event EventHandler? ReferencePathsChanged;

    /// <summary>能不能撤销或重做变化时发生。</summary>
    internal event EventHandler? UndoStateChanged;

    /// <summary>用户按 Ctrl+Space 请求手动补全时发生；未订阅时控件直接显示内置补全。</summary>
    public event EventHandler? CompletionRequested;

    /// <summary>是否在输入标识符或点号后自动显示代码补全。</summary>
    public bool AutoCompletionEnabled
    {
        get => _autoCompletionEnabled;
        set
        {
            _autoCompletionEnabled = value;
            if (value) return;
            _completionTimer.Stop();
            _completionCancellation?.Cancel();
            ClearCompletionState();
        }
    }

    /// <summary>自动弹出补全列表所需的最少标识符字符数（1-10，默认 2）。</summary>
    public int AutoCompletionMinimumPrefixLength
    {
        get => _autoCompletionMinimumPrefixLength;
        set => _autoCompletionMinimumPrefixLength = value is >= 1 and <= 10
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), "Auto completion prefix length must be between 1 and 10.");
    }

    /// <summary>标识符输入停止后弹出补全列表的延迟毫秒数（50-2000）。</summary>
    public int AutoCompletionDelay
    {
        get => (int)_completionTimer.Interval.TotalMilliseconds;
        set => _completionTimer.Interval = value is >= 50 and <= 2000
            ? TimeSpan.FromMilliseconds(value)
            : throw new ArgumentOutOfRangeException(nameof(value), "Auto completion delay must be between 50 and 2000 ms.");
    }

    /// <summary>是否在编辑停止后自动刷新 Roslyn 错误和警告。</summary>
    public bool LiveDiagnosticsEnabled
    {
        get => _liveDiagnosticsEnabled;
        set
        {
            _liveDiagnosticsEnabled = value;
            if (value)
            {
                ScheduleDiagnostics();
                return;
            }
            _diagnosticTimer.Stop();
            _diagnosticCancellation?.Cancel();
        }
    }

    /// <summary>实时诊断的防抖延迟毫秒数（200-5000）。</summary>
    public int LiveDiagnosticsDelay
    {
        get => (int)_diagnosticTimer.Interval.TotalMilliseconds;
        set => _diagnosticTimer.Interval = value is >= 200 and <= 5000
            ? TimeSpan.FromMilliseconds(value)
            : throw new ArgumentOutOfRangeException(nameof(value), "Live diagnostics delay must be between 200 and 5000 ms.");
    }

    /// <summary>脚本服务；外部设置后由调用方负责释放。</summary>
    public RoslynScriptService ScriptService
    {
        get => _scriptService;
        set
        {
            if (value is null) throw new ArgumentNullException(nameof(value));
            if (ReferenceEquals(_scriptService, value)) return;
            CancelBackgroundWork();
            if (_ownsScriptService) _scriptService.Dispose();
            _scriptService = value;
            _ownsScriptService = false;
            ScheduleHighlight();
            ScheduleDiagnostics();
        }
    }

    /// <summary>可选的完整 Roslyn CompletionService 适配器；未设置时使用轻量核心补全。</summary>
    public IRoslynScriptCompletionProvider? CompletionProvider
    {
        get => _completionProvider;
        set
        {
            if (ReferenceEquals(_completionProvider, value)) return;
            _completionCancellation?.Cancel();
            _completionProvider = value;
            ClearCompletionState();
        }
    }

    /// <summary>引用、导入、上下文和安全策略。</summary>
    public RoslynScriptEnvironment ScriptEnvironment
    {
        get => _scriptEnvironment;
        set
        {
            _scriptEnvironment = value ?? throw new ArgumentNullException(nameof(value));
            CancelBackgroundWork();
            ScheduleHighlight();
            ScheduleDiagnostics();
        }
    }

    /// <summary>
    /// 执行这份脚本时使用的稳定标识。设置后左侧显示断点栏，断点按标识保存在 <see cref="RoslynScriptDebugging"/> 里，
    /// 重新打开编辑器仍在；为空时不能设置断点。
    /// </summary>
    public string? ScriptId
    {
        get => _scriptId;
        set
        {
            _scriptId = string.IsNullOrWhiteSpace(value) ? null : value;
            _breakpoints.Visibility = _scriptId is null ? Visibility.Collapsed : Visibility.Visible;
            if (_lineNumbers is not null) _lineNumbers.Margin = new Thickness(_scriptId is null ? 12 : 2, 0, 6, 0);
            ShowBreakpoints();
        }
    }

    /// <summary>是否显示顶部工具栏，默认显示。</summary>
    public bool ShowToolbar
    {
        get => _toolbar.Visibility == Visibility.Visible;
        set => _toolbar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>工具栏最左边的宿主内容，例如编译、运行、停止；用 <see cref="ScriptToolbarButton"/> 时外观与自带的按钮一致。</summary>
    public object? ToolbarStart
    {
        get => _toolbar.Start;
        set => _toolbar.Start = value;
    }

    /// <summary>工具栏最右边的宿主内容，例如编译状态。</summary>
    public object? ToolbarEnd
    {
        get => _toolbar.End;
        set => _toolbar.End = value;
    }

    /// <summary>工具栏是否显示“DLL 引用”，默认不显示；打开后由宿主在 <see cref="ReferencePathsChanged"/> 里保存。</summary>
    public bool CanEditReferences
    {
        get => _toolbar.ShowReferences;
        set => _toolbar.ShowReferences = value;
    }

    /// <summary>是否显示底部状态条（错误数量和列表、光标位置），默认显示。</summary>
    public bool ShowStatusBar
    {
        get => _statusBar.Visibility == Visibility.Visible;
        set => _statusBar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>源码。设置时光标回到开头，不触发 <see cref="TextChanged"/>。</summary>
    public string ScriptText
    {
        get => _editor.Document.Text;
        set
        {
            value ??= string.Empty;
            if (string.Equals(_editor.Document.Text, value, StringComparison.Ordinal)) return;
            _completionTimer.Stop();
            _completionCancellation?.Cancel();
            ClearCompletionState();
            _settingText = true;
            try { _editor.Document.Text = value; }
            finally { _settingText = false; }
            _editor.Select(0, 0);
            // 换了一份源码，上一份的错误不再适用。
            SetDiagnostics(Array.Empty<RoslynScriptDiagnostic>());
            _replacedAll = false;
            ShowBreakpoints();
            _colorizer.SetSyntax(ScriptService.GetSyntacticHighlightSpans(value), TextLength);
            _editor.TextArea.TextView.Redraw();
            ApplyFolding(ScriptService.GetFoldingSpans(value));
            OnCaretMoved();
            ScheduleHighlight();
            ScheduleDiagnostics();
        }
    }

    /// <summary>文档是否有尚未标记为已保存的修改。</summary>
    public bool IsModified => !_editor.Document.UndoStack.IsOriginalFile;

    /// <summary>将当前文档版本标记为已保存。</summary>
    public void MarkSaved() => _editor.Document.UndoStack.MarkAsOriginalFile();

    /// <summary>清空撤销历史并标记为已保存（载入新文档时用）。</summary>
    public void ResetHistory()
    {
        _editor.Document.UndoStack.ClearAll();
        _editor.Document.UndoStack.MarkAsOriginalFile();
    }

    /// <summary>光标位置。</summary>
    public int CaretOffset
    {
        get => _editor.CaretOffset;
        set => _editor.CaretOffset = Clamp(value, 0, TextLength);
    }

    /// <summary>选区起点（无选区时为光标位置）；设置会清除选区。</summary>
    public int SelectionStart
    {
        get => _editor.SelectionLength > 0 ? _editor.SelectionStart : _editor.CaretOffset;
        set
        {
            var offset = Clamp(value, 0, TextLength);
            _editor.Select(offset, 0);
            _editor.CaretOffset = offset;
        }
    }

    /// <summary>选区长度。</summary>
    public int SelectionLength => _editor.SelectionLength;

    /// <summary>文档长度。</summary>
    public int TextLength => _editor.Document.TextLength;

    /// <summary>选中文本；设置时替换选区。</summary>
    public string SelectedText
    {
        get => _editor.SelectedText;
        set => _editor.SelectedText = value ?? string.Empty;
    }

    /// <summary>选中一段文本并滚动到可见。</summary>
    public void Select(int start, int length)
    {
        var offset = Clamp(start, 0, TextLength);
        var count = Clamp(length, 0, TextLength - offset);
        _editor.Select(offset, count);
        _editor.CaretOffset = offset + count;
        var location = _editor.Document.GetLocation(offset);
        _editor.ScrollTo(location.Line, location.Column);
    }

    /// <summary>全选。</summary>
    public void SelectAll() => _editor.SelectAll();

    /// <summary>把输入焦点放进代码区。</summary>
    public new bool Focus()
    {
        _editor.TextArea.Focus();
        return Keyboard.Focus(_editor.TextArea) == _editor.TextArea || _editor.TextArea.IsKeyboardFocusWithin;
    }

    /// <summary>用替换文本替换一段源码，光标放在替换内容之后。</summary>
    public void Replace(int start, int length, string value)
    {
        var offset = Clamp(start, 0, TextLength);
        _editor.Document.Replace(offset, Clamp(length, 0, TextLength - offset), value ?? string.Empty);
        _editor.CaretOffset = Math.Min(TextLength, offset + (value?.Length ?? 0));
    }

    public Task<IReadOnlyList<RoslynScriptCompletionItem>> GetCompletionsAsync(CancellationToken cancellationToken = default) =>
        GetCompletionsAsync(ScriptText, CaretOffset, cancellationToken);

    /// <summary>当前调用表达式的方法签名和活动参数。</summary>
    public Task<RoslynScriptSignatureHelp?> GetSignatureHelpAsync(CancellationToken cancellationToken = default) =>
        ScriptService.GetSignatureHelpAsync(ScriptText, CaretOffset, ScriptEnvironment, cancellationToken);

    /// <summary>指定字符位置的符号快速信息。</summary>
    public Task<RoslynScriptQuickInfo?> GetQuickInfoAsync(int position, CancellationToken cancellationToken = default) =>
        ScriptService.GetQuickInfoAsync(ScriptText, position, ScriptEnvironment, cancellationToken);

    /// <summary>指定位置符号的定义。</summary>
    public Task<RoslynScriptDefinitionLocation?> GetDefinitionAsync(int position, CancellationToken cancellationToken = default) =>
        ScriptService.GetDefinitionAsync(ScriptText, position, ScriptEnvironment, cancellationToken);

    /// <summary>诊断对应的可用代码修复。</summary>
    public IReadOnlyList<RoslynScriptCodeAction> GetCodeActions(RoslynScriptDiagnostic diagnostic) =>
        ScriptService.GetCodeActions(ScriptText, diagnostic, ScriptEnvironment);

    /// <summary>应用代码修复（可撤销），光标留在原来的代码处。</summary>
    public void ApplyCodeAction(RoslynScriptCodeAction action)
    {
        if (action is null) throw new ArgumentNullException(nameof(action));
        if (action.Start < 0 || action.Length < 0 || action.Start + action.Length > TextLength)
            throw new ArgumentOutOfRangeException(nameof(action), "Code action range is outside the document.");
        _editor.Document.Replace(action.Start, action.Length, action.Replacement);
    }

    public IReadOnlyList<RoslynScriptDiagnostic> GetDiagnostics() => ScriptService.GetDiagnostics(ScriptText, ScriptEnvironment);

    public Task<IReadOnlyList<RoslynScriptDiagnostic>> GetDiagnosticsAsync(CancellationToken cancellationToken = default) =>
        ScriptService.GetDiagnosticsAsync(ScriptText, ScriptEnvironment, cancellationToken);

    public IReadOnlyList<RoslynScriptDiagnostic> CompileProgram() => ScriptService.CompileProgram(ScriptText, ScriptEnvironment);

    public async Task<RoslynScriptCompilationResult> CompileProgramAsync(CancellationToken cancellationToken = default) =>
        await ScriptService.CompileProgramAsync(ScriptText, ScriptEnvironment, cancellationToken).ConfigureAwait(true);

    /// <summary>以纯文本候选显示补全列表。</summary>
    public void ShowCompletionList(IEnumerable<string> candidates) => ShowCompletionItems(
        candidates.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => new RoslynScriptCompletionItem(item, item)));

    /// <summary>显示带类别图标、说明和模糊过滤的补全项。</summary>
    public void ShowCompletionItems(IEnumerable<RoslynScriptCompletionItem> candidates)
    {
        var items = candidates
            .Where(item => !string.IsNullOrWhiteSpace(item.DisplayText))
            .Select(item => item with { DisplayText = NormalizeDisplayText(item.DisplayText) })
            .Where(item => item.DisplayText.Length > 0)
            .GroupBy(item => item.DisplayText + "\0" + item.InsertionText, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        if (items.Length == 0 || !IsVisible)
        {
            ClearCompletionState();
            return;
        }
        _completion.Open(_editor.TextArea.TextView, CaretRect(CompletionStart()), items, CurrentCompletionFilter(), _palette);
    }

    /// <summary>补全列表当前是否可见。</summary>
    public bool IsCompletionListVisible => _completion.IsOpen;

    public bool CanUndo => _editor.CanUndo;
    public bool CanRedo => _editor.CanRedo;

    /// <summary>缩放级别（字号增量，-10 到 20，0 为默认）；Ctrl+滚轮也可调整。</summary>
    public int Zoom
    {
        get => _zoom;
        set
        {
            _zoom = Clamp(value, -10, 20);
            _editor.FontSize = Math.Max(6, BaseFontSize + _zoom);
        }
    }

    /// <summary>是否显示空格和制表符。</summary>
    public bool ShowWhitespace
    {
        get => _editor.Options.ShowSpaces;
        set
        {
            _editor.Options.ShowSpaces = value;
            _editor.Options.ShowTabs = value;
        }
    }

    /// <summary>是否自动换行。</summary>
    public bool WordWrap
    {
        get => _editor.WordWrap;
        set => _editor.WordWrap = value;
    }

    public void Undo() => _editor.Undo();
    public void Redo() => _editor.Redo();
    public void Copy() => _editor.Copy();
    public void Cut() => _editor.Cut();
    public void Paste() => _editor.Paste();

    /// <summary>跳转到从 1 开始的行。</summary>
    public void GoToLine(int lineNumber) => NavigateToLine(Clamp(lineNumber - 1, 0, _editor.Document.LineCount - 1));

    /// <summary>在编辑器右上角打开查找 / 替换。</summary>
    public void ShowFindReplace(bool showReplace = false) => _findBar.Open(showReplace);

    /// <summary>查找下一个（或上一个）匹配并选中。</summary>
    public bool FindNext(string text, bool matchCase = false, bool wholeWord = false, bool wrap = true, bool forward = true)
    {
        var matches = FindAll(text, matchCase, wholeWord);
        var start = _editor.SelectionStart;
        var end = start + _editor.SelectionLength;
        var found = forward
            ? matches.FirstOrDefault(item => item.Start >= end) ?? (wrap ? matches.FirstOrDefault() : null)
            : matches.LastOrDefault(item => item.Start + item.Length <= start) ?? (wrap ? matches.LastOrDefault() : null);
        if (found is null) return false;
        Select(found.Start, found.Length);
        return true;
    }

    /// <summary>查找全部匹配的位置，按先后排列。</summary>
    public IReadOnlyList<RoslynScriptTextSpan> FindAll(string text, bool matchCase = false, bool wholeWord = false)
    {
        var matches = new List<RoslynScriptTextSpan>();
        if (string.IsNullOrEmpty(text)) return matches;
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var source = ScriptText;
        for (var found = FindText(source, text, 0, comparison, wholeWord); found >= 0; found = FindText(source, text, found + text.Length, comparison, wholeWord))
            matches.Add(new RoslynScriptTextSpan(found, text.Length));
        return matches;
    }

    /// <summary>替换全文匹配项（一次撤销），返回替换次数。</summary>
    public int ReplaceAll(string searchText, string replacement, bool matchCase = false, bool wholeWord = false)
    {
        var matches = FindAll(searchText, matchCase, wholeWord);
        ApplyChanges(matches.Select(item => new RoslynScriptTextChange(item.Start, item.Length, replacement ?? string.Empty)));
        return matches.Count;
    }

    /// <summary>整理缩进和空格（一次撤销）；不增删换行，光标留在原来的代码处。有语法错误或已经整齐时返回 false。</summary>
    public bool FormatDocument()
    {
        var changes = RoslynScriptService.GetFormattingChanges(ScriptText, _editor.Options.IndentationSize);
        ApplyChanges(changes);
        return changes.Count > 0;
    }

    /// <summary>跳到光标之后（或之前）的下一处错误或警告，到头后从另一端继续。</summary>
    public bool GoToDiagnostic(bool forward = true)
    {
        var diagnostics = _diagnosticRenderer.Current();
        var caret = SelectionStart;
        var next = forward
            ? diagnostics.FirstOrDefault(item => item.Start > caret) ?? diagnostics.FirstOrDefault()
            : diagnostics.LastOrDefault(item => item.Start < caret) ?? diagnostics.LastOrDefault();
        if (next is null) return false;
        NavigateToDiagnostic(next);
        return true;
    }

    /// <summary>打开 using 管理；确定后只改动有变化的行（一次撤销），光标留在原来的代码处。</summary>
    public void EditUsings()
    {
        var window = new ScriptUsingWindow(this, RoslynScriptService.GetUsings(ScriptText), ScriptEnvironment.Imports);
        if (window.ShowDialog() == true) SetUsings(window.Entries);
    }

    internal void SetUsings(IReadOnlyList<string> entries)
    {
        var before = ScriptText;
        var after = RoslynScriptService.SetUsings(before, entries);
        if (string.Equals(before, after, StringComparison.Ordinal)) return;
        var start = 0;
        while (start < before.Length && start < after.Length && before[start] == after[start]) start++;
        var end = 0;
        while (end < before.Length - start && end < after.Length - start && before[before.Length - 1 - end] == after[after.Length - 1 - end]) end++;
        ApplyChanges(new[] { new RoslynScriptTextChange(start, before.Length - start - end, after.Substring(start, after.Length - start - end)) });
    }

    private void EditReferences()
    {
        if (ScriptEditorDialogs.EditReferences(this, ScriptEnvironment.ReferencePaths) is not { } paths) return;
        ScriptEnvironment = ScriptEnvironment.WithReferencePaths(paths);
        ReferencePathsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnUndoStateChanged()
    {
        _toolbar.Refresh();
        UndoStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>选中的行都已注释时取消注释，否则加上注释（一次撤销）。</summary>
    public void ToggleLineComment()
    {
        var lines = SelectedCodeLines();
        if (lines.Length > 0 && lines.All(line => _editor.Document.GetText(line).TrimStart().StartsWith("//", StringComparison.Ordinal))) UncommentLines();
        else CommentLines();
    }

    /// <summary>给选中的行加上 // 注释，没有选中时是光标所在的行；空行跳过（一次撤销）。</summary>
    public void CommentLines()
    {
        var document = _editor.Document;
        var lines = SelectedCodeLines();
        if (lines.Length == 0) return;
        // 注释符对齐在缩进最少的那一行，块里的缩进不变。
        var column = lines.Min(line => TextUtilities.GetLeadingWhitespace(document, line).Length);
        ApplyChanges(lines.Select(line => new RoslynScriptTextChange(line.Offset + column, 0, "// ")));
    }

    /// <summary>去掉选中行的 // 注释，没有注释的行不变（一次撤销）。</summary>
    public void UncommentLines()
    {
        var document = _editor.Document;
        ApplyChanges(SelectedCodeLines()
            .Select(line => (Start: TextUtilities.GetLeadingWhitespace(document, line).EndOffset, End: line.EndOffset))
            .Where(line => line.End - line.Start >= 2 && document.GetText(line.Start, 2) == "//")
            .Select(line => new RoslynScriptTextChange(line.Start, line.End - line.Start > 2 && document.GetCharAt(line.Start + 2) == ' ' ? 3 : 2, string.Empty))
            .ToArray());
    }

    /// <summary>选中范围内有内容的行；选到下一行行首时不算下一行。</summary>
    private DocumentLine[] SelectedCodeLines()
    {
        var document = _editor.Document;
        var first = document.GetLineByOffset(_editor.SelectionLength > 0 ? _editor.SelectionStart : _editor.CaretOffset).LineNumber;
        var end = _editor.SelectionLength > 0 ? _editor.SelectionStart + _editor.SelectionLength : _editor.CaretOffset;
        var lastLine = document.GetLineByOffset(end);
        var last = lastLine.LineNumber > first && end == lastLine.Offset ? lastLine.LineNumber - 1 : lastLine.LineNumber;
        return Enumerable.Range(first, last - first + 1)
            .Select(document.GetLineByNumber)
            .Where(line => !string.IsNullOrWhiteSpace(document.GetText(line)))
            .ToArray();
    }

    /// <summary>加上或去掉断点（F9）；这一行没有可停的语句时移到后面第一条语句。</summary>
    /// <param name="line">从 1 开始的行号，默认光标所在的行。</param>
    /// <returns>没有设置 <see cref="ScriptId"/>，或附近没有可停的语句时返回 false。</returns>
    public bool ToggleBreakpoint(int? line = null)
    {
        if (_scriptId is null || RoslynScriptService.GetBreakpointLine(ScriptText, line ?? _editor.TextArea.Caret.Line) is not { } target) return false;
        _breakpoints.Toggle(target, BreakpointFileName);
        PublishBreakpoints();
        return true;
    }

    /// <summary>去掉这个文件的全部断点。</summary>
    public void ClearBreakpoints()
    {
        if (_scriptId is null || _breakpoints.IsEmpty) return;
        _breakpoints.Clear();
        PublishBreakpoints();
    }

    /// <summary>移除所有行末空白，返回移除的字符数。</summary>
    public int TrimTrailingWhitespace()
    {
        var document = _editor.Document;
        var removed = 0;
        document.BeginUpdate();
        try
        {
            for (var number = document.LineCount; number >= 1; number--)
            {
                var line = document.GetLineByNumber(number);
                var end = line.EndOffset;
                var start = end;
                while (start > line.Offset && document.GetCharAt(start - 1) is ' ' or '\t') start--;
                if (start == end) continue;
                document.Remove(start, end - start);
                removed += end - start;
            }
        }
        finally
        {
            document.EndUpdate();
        }
        return removed;
    }

    /// <summary>插入内置 C# 代码片段。</summary>
    public bool InsertSnippet(string shortcut) => TryInsertSnippet(shortcut, CompletionStart(), CaretOffset);

    /// <summary>立即重新计算折叠区域。</summary>
    public void RefreshFolding() => ApplyFolding(ScriptService.GetFoldingSpans(ScriptText));

    /// <summary>展开全部折叠。</summary>
    public void ExpandAllFolds()
    {
        foreach (var section in _folding.AllFoldings) section.IsFolded = false;
    }

    /// <summary>收起全部折叠。</summary>
    public void CollapseAllFolds()
    {
        foreach (var section in _folding.AllFoldings) section.IsFolded = true;
    }

    /// <summary>安排一次后台语义着色。</summary>
    public void ScheduleHighlight()
    {
        _highlightTimer.Stop();
        _highlightTimer.Start();
    }

    /// <summary>按防抖延迟安排一次实时诊断。</summary>
    public void ScheduleDiagnostics()
    {
        _diagnosticTimer.Stop();
        if (!LiveDiagnosticsEnabled) return;
        _diagnosticsPending = true;
        _diagnosticTimer.Start();
    }

    /// <summary>立即分析当前快照并显示错误、警告和概览标记。</summary>
    public async Task AnalyzeDiagnosticsAsync()
    {
        var source = ScriptText;
        var environment = ScriptEnvironment;
        _diagnosticCancellation?.Cancel();
        _diagnosticCancellation?.Dispose();
        var cancellation = _diagnosticCancellation = new CancellationTokenSource();
        try
        {
            var diagnostics = await ScriptService.GetDiagnosticsAsync(source, environment, cancellation.Token);
            if (_disposed || cancellation.IsCancellationRequested || !ReferenceEquals(environment, ScriptEnvironment)
                || !string.Equals(source, ScriptText, StringComparison.Ordinal))
                return;
            ShowAnalyzedDiagnostics(diagnostics);
        }
        catch (OperationCanceledException)
        {
            // 继续输入后下一次分析会替代本次请求。
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Script live diagnostics failed: {exception}");
        }
    }

    /// <summary>立即进行一次完整（语法 + 语义）着色。</summary>
    public async Task HighlightAsync()
    {
        var source = ScriptText;
        _highlightCancellation?.Cancel();
        _highlightCancellation?.Dispose();
        var cancellation = _highlightCancellation = new CancellationTokenSource();
        IReadOnlyList<RoslynScriptHighlightSpan> spans;
        try
        {
            spans = await ScriptService.GetHighlightSpansAsync(source, ScriptEnvironment, cancellation.Token);
        }
        catch (OperationCanceledException) { return; }
        if (_disposed || cancellation.IsCancellationRequested || !string.Equals(source, ScriptText, StringComparison.Ordinal)) return;
        Redraw(_colorizer.SetAll(spans, TextLength));
        UpdateBraceHighlighting();
    }

    /// <summary>
    /// 显示一次编译或运行的错误和警告：波浪线、右侧标记和底部列表；有错误时展开列表。
    /// 运行时错误一直保留到那一行被修改或下次调用本方法，不会被实时分析的结果盖掉。
    /// </summary>
    public void ShowDiagnostics(IEnumerable<RoslynScriptDiagnostic> diagnostics)
    {
        SetDiagnostics(diagnostics);
        if (_statusBar.HasErrors) _statusBar.IsListOpen = true;
    }

    /// <summary>显示编辑过程中自动分析的结果：不展开列表，保留上次运行的错误。</summary>
    internal void ShowAnalyzedDiagnostics(IEnumerable<RoslynScriptDiagnostic> diagnostics) =>
        SetDiagnostics(diagnostics.Concat(_diagnosticRenderer.Current().Where(item => item.Origin == RoslynScriptDiagnosticOrigin.Runtime)));

    private void SetDiagnostics(IEnumerable<RoslynScriptDiagnostic> diagnostics)
    {
        var visible = diagnostics.Where(item => item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning).ToArray();
        _diagnosticRenderer.Set(visible.Where(HasLocation), TextLength);
        _generalDiagnostics = visible.Where(item => !HasLocation(item)).Select(item => item with { Line = 0 }).ToArray();
        _runtimeErrorTouched = false;
        _diagnosticsPending = false;
        UpdateDiagnosticViews();
        _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);

        static bool HasLocation(RoslynScriptDiagnostic item) =>
            item.Origin is RoslynScriptDiagnosticOrigin.UserSource or RoslynScriptDiagnosticOrigin.Runtime && item.Start >= 0 && item.Line > 0;
    }

    private void UpdateDiagnosticViews()
    {
        var located = _diagnosticRenderer.Current();
        _diagnosedLineCount = _editor.Document.LineCount;
        _overview.SetDiagnostics(located);
        _statusBar.SetDiagnostics(_generalDiagnostics.Concat(located).ToArray());
    }

    /// <summary>停止后台分析并释放自有的脚本服务。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RoslynScriptDebugging.BreakpointsChanged -= OnBreakpointsChanged;
        RoslynScriptSettings.Changed -= OnSettingsChanged;
        StopBackgroundWork();
        if (_ownsScriptService) _scriptService.Dispose();
    }

    private void StopBackgroundWork()
    {
        _highlightTimer.Stop();
        _completionTimer.Stop();
        _diagnosticTimer.Stop();
        _occurrenceTimer.Stop();
        CancelBackgroundWork();
        _occurrenceCancellation?.Cancel();
        _signatureCancellation?.Cancel();
        _quickInfoCancellation?.Cancel();
        ClearCompletionState();
        _callTip.Hide();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == BackgroundProperty || e.Property == ForegroundProperty) ApplyAppearance();
        else if (e.Property == FontFamilyProperty && _editor is not null && ReadLocalValue(FontFamilyProperty) != DependencyProperty.UnsetValue)
            _editor.FontFamily = FontFamily;
        else if (e.Property == FontSizeProperty && _editor is not null && ReadLocalValue(FontSizeProperty) != DependencyProperty.UnsetValue)
            _editor.FontSize = Math.Max(6, FontSize + _zoom);
    }

    /// <summary>当前显示的全部错误和警告，位置已经跟随编辑移动。</summary>
    public IReadOnlyList<RoslynScriptDiagnostic> CurrentDiagnostics => _generalDiagnostics.Concat(_diagnosticRenderer.Current()).ToArray();

    internal bool IsDiagnosticListOpen => _statusBar.IsListOpen;

    internal ScriptToolbar Toolbar => _toolbar;

    internal ScriptFindBar FindBar => _findBar;

    internal ScriptHighlightColorizer Colorizer => _colorizer;

    private double BaseFontSize => ReadLocalValue(FontSizeProperty) != DependencyProperty.UnsetValue ? FontSize : DefaultFontSize;

    private void ApplyAppearance()
    {
        if (_editor is null) return;
        _palette = ScriptEditorPalette.From(Background, Foreground);
        _colorizer.Palette = _palette;
        _diagnosticRenderer.Palette = _palette;
        _braceRenderer.Palette = _palette;
        _overview.Palette = _palette;
        _occurrences.Palette = _palette;
        _matches.Palette = _palette;
        _breakpoints.Palette = _palette;
        _breakpoints.InvalidateVisual();
        _toolbar.ApplyPalette(_palette);
        _statusBar.ApplyPalette(_palette);
        _findBar.ApplyPalette(_palette);
        _editor.Background = _palette.BackgroundBrush;
        _editor.Foreground = _palette.ForegroundBrush;
        _editor.LineNumbersForeground = _palette.LineNumber;
        _editor.TextArea.TextView.CurrentLineBackground = _palette.CurrentLine;
        _editor.TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        _editor.TextArea.SelectionBrush = _palette.Selection;
        _editor.TextArea.SelectionForeground = null;
        _editor.TextArea.SelectionBorder = null;
        _editor.TextArea.Caret.CaretBrush = _palette.ForegroundBrush;
        _editor.SetValue(FoldingMargin.FoldingMarkerBrushProperty, _palette.FoldMarker);
        _editor.SetValue(FoldingMargin.FoldingMarkerBackgroundBrushProperty, _palette.BackgroundBrush);
        _editor.SetValue(FoldingMargin.SelectedFoldingMarkerBrushProperty, _palette.ForegroundBrush);
        _editor.SetValue(FoldingMargin.SelectedFoldingMarkerBackgroundBrushProperty, _palette.CurrentLine);
        _overview.InvalidateVisual();
        _editor.TextArea.TextView.Redraw();
    }

    /// <summary>断点所属的文件名；多文件项目里是标签对应的文件。</summary>
    internal string BreakpointFileName { get; set; } = RoslynScriptBreakpoint.DefaultFileName;

    /// <summary>文件改名时断点跟着改到新的文件名下。</summary>
    internal void RenameBreakpointFile(string fileName)
    {
        var breakpoints = _breakpoints.Current().Select(item => item with { FileName = fileName }).ToArray();
        _breakpoints.Clear();
        PublishBreakpoints();
        BreakpointFileName = fileName;
        _breakpoints.Show(breakpoints);
        PublishBreakpoints();
    }

    private void ShowBreakpoints()
    {
        if (_scriptId is not null) _breakpoints.Show(RoslynScriptDebugging.GetBreakpoints(_scriptId).Where(IsInThisFile));
        else _breakpoints.Clear();
    }

    private void PublishBreakpoints()
    {
        if (_scriptId is null) return;
        _publishingBreakpoints = true;
        try
        {
            RoslynScriptDebugging.SetBreakpoints(
                _scriptId,
                RoslynScriptDebugging.GetBreakpoints(_scriptId).Where(item => !IsInThisFile(item)).Concat(_breakpoints.Current()));
        }
        finally
        {
            _publishingBreakpoints = false;
        }
    }

    private bool IsInThisFile(RoslynScriptBreakpoint breakpoint) =>
        string.Equals(breakpoint.FileName, BreakpointFileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>断点在别处改动或被停用（可能在脚本线程上）。</summary>
    private void OnBreakpointsChanged(object? sender, string scriptId)
    {
        if (_publishingBreakpoints && Dispatcher.CheckAccess()) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed && string.Equals(scriptId, _scriptId, StringComparison.Ordinal)) ShowBreakpoints();
        }));
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(_breakpoints.ShowEnabled));

    private void OnDocumentChanged()
    {
        _input.Reset();
        if (_settingText) return;
        if (!_breakpoints.IsEmpty)
        {
            if (_replacedAll) _breakpoints.Restore();
            PublishBreakpoints();
        }
        _replacedAll = false;
        _completionTimer.Stop();
        _completionCancellation?.Cancel();
        if (_completion.IsOpen) _completion.UpdateFilter(CurrentCompletionFilter());
        _diagnosticTimer.Stop();
        _diagnosticCancellation?.Cancel();
        if (_runtimeErrorTouched) SetDiagnostics(_generalDiagnostics.Concat(_diagnosticRenderer.Current().Where(item => item.Origin != RoslynScriptDiagnosticOrigin.Runtime)));
        else if (_diagnosedLineCount != _editor.Document.LineCount || _overview.Count != _diagnosticRenderer.Count) UpdateDiagnosticViews();
        ScheduleSyntacticHighlighting();
        ScheduleHighlight();
        ScheduleDiagnostics();
        TextChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnCaretMoved()
    {
        UpdateBraceHighlighting();
        var caret = _editor.TextArea.Caret;
        _statusBar.SetPosition(caret.Line, caret.Column);
        _occurrenceTimer.Stop();
        _occurrenceTimer.Start();
    }

    /// <summary>重新计算不依赖语义模型的语法色；已有颜色随文字移动，算好之前不会变成纯色。</summary>
    private void ScheduleSyntacticHighlighting()
    {
        if (_syntaxScheduled) return;
        _syntaxScheduled = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _syntaxScheduled = false;
            _ = UpdateSyntacticHighlightingAsync();
        }));
    }

    private async Task UpdateSyntacticHighlightingAsync()
    {
        // 正在计算时由那一轮在结束后接着算最新的文字。
        if (_syntaxRunning) return;
        _syntaxRunning = true;
        try
        {
            int version;
            do
            {
                version = _textVersion;
                var source = ScriptText;
                var service = ScriptService;
                var spans = await Task.Run(() => service.GetSyntacticHighlightSpans(source));
                if (_disposed) return;
                if (version != _textVersion) continue;
                Redraw(_colorizer.SetSyntax(spans, TextLength));
                UpdateBraceHighlighting();
            }
            while (version != _textVersion);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Script syntactic highlighting failed: {exception}");
        }
        finally
        {
            _syntaxRunning = false;
        }
    }

    private void Redraw((int Start, int End)? range)
    {
        if (range is not { } changed) return;
        var start = Clamp(changed.Start, 0, TextLength);
        _editor.TextArea.TextView.Redraw(start, Clamp(changed.End, start, TextLength) - start);
    }

    private async Task UpdateFoldingAsync()
    {
        var version = _textVersion;
        var source = ScriptText;
        var service = ScriptService;
        var spans = await Task.Run(() => service.GetFoldingSpans(source));
        if (version == _textVersion) ApplyFolding(spans);
    }

    private void ApplyFolding(IReadOnlyList<RoslynScriptFoldingSpan> spans)
    {
        if (_disposed) return;
        var document = _editor.Document;
        var foldings = spans
            .Where(span => span.EndLine > span.StartLine && span.StartLine >= 0 && span.StartLine < document.LineCount)
            .Select(span => new NewFolding(
                document.GetLineByNumber(span.StartLine + 1).EndOffset,
                document.GetLineByNumber(Math.Min(document.LineCount, span.EndLine + 1)).EndOffset) { Name = " … " })
            .Where(folding => folding.EndOffset > folding.StartOffset)
            .OrderBy(folding => folding.StartOffset)
            .ToArray();
        _folding.UpdateFoldings(foldings, -1);
    }

    /// <summary>给光标所在的变量、方法或类型在本文件里的全部位置加底色。</summary>
    private async Task MarkOccurrencesAsync()
    {
        var version = _textVersion;
        var caret = CaretOffset;
        _occurrenceCancellation?.Cancel();
        _occurrenceCancellation?.Dispose();
        var cancellation = _occurrenceCancellation = new CancellationTokenSource();
        try
        {
            var spans = await ScriptService.GetOccurrencesAsync(ScriptText, caret, ScriptEnvironment, cancellation.Token);
            if (_disposed || cancellation.IsCancellationRequested || version != _textVersion || caret != CaretOffset) return;
            if (_occurrences.Set(spans)) _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        }
        catch (OperationCanceledException)
        {
            // 光标又动了，由下一次计算代替。
        }
    }

    /// <summary>标出查找到的全部匹配。</summary>
    internal void ShowMatches(IReadOnlyList<RoslynScriptTextSpan> matches)
    {
        if (_matches.Set(matches)) _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    }

    /// <summary>首次着色完成后在后台准备好补全和格式化，第一次用时不再等待。</summary>
    private void WarmUp()
    {
        if (_warmedUp) return;
        _warmedUp = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await RoslynScriptService.WarmUpAsync();
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"Script editor warm-up failed: {exception}");
            }
        });
    }

    /// <summary>应用一组互不重叠的修改（一次撤销）；光标随所在的文字移动。</summary>
    private void ApplyChanges(IEnumerable<RoslynScriptTextChange> changes)
    {
        var document = _editor.Document;
        document.BeginUpdate();
        try
        {
            foreach (var change in changes.OrderByDescending(change => change.Start))
                document.Replace(change.Start, change.Length, change.NewText);
        }
        finally
        {
            document.EndUpdate();
        }
    }

    private void OnTextEntering(object? sender, TextCompositionEventArgs e)
    {
        if (e.Text.Length != 1) return;
        var character = e.Text[0];
        if (_completion.IsOpen && (character == '.'
                                   || character == '(' && _completion.SelectedItem?.InsertionText.EndsWith(")", StringComparison.Ordinal) != true))
            _completion.TryAcceptSelection();
        if (TryWrapSelection(character) || TrySkipClosingCharacter(character)) e.Handled = true;
    }

    private void OnTextEntered(object? sender, TextCompositionEventArgs e)
    {
        if (_insertingPair || e.Text.Length == 0) return;
        var character = e.Text is "\r\n" or "\r" ? '\n' : e.Text[e.Text.Length - 1];
        InsertAutomaticPair(character);
        ApplyAutomaticIndent(character);
        if (character == '/') InsertDocumentationTemplate();
        else if (character == '\n') ContinueDocumentationComment();
        CharacterEntered?.Invoke(this, character);
        ScheduleAutomaticCompletion(character);
        if (character is '(' or ',') _ = ShowSignatureHelpAsync();
        else if (character == ')' && _callTip.Purpose == CallTipPurpose.Signature) _callTip.Hide();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 中文输入法打开时，组合键报告为 ImeProcessed，真正的键在 ImeProcessedKey 里。
        var modifiers = Keyboard.Modifiers;
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed when (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0 => e.ImeProcessedKey,
            _ => e.Key
        };
        var control = (modifiers & ModifierKeys.Control) != 0;
        var shift = (modifiers & ModifierKeys.Shift) != 0;
        var alt = (modifiers & ModifierKeys.Alt) != 0;
        if (key is not (Key.LeftCtrl or Key.RightCtrl))
        {
            // Visual Studio 的两段快捷键：Ctrl+K 之后再按 Ctrl+C、Ctrl+U 或 Ctrl+D。
            var second = _chordStarted;
            _chordStarted = !second && control && !shift && !alt && key == Key.K;
            if (_chordStarted || second && control && key switch
                {
                    Key.C => Run(CommentLines),
                    Key.U => Run(UncommentLines),
                    Key.D => Run(() => FormatDocument()),
                    _ => false
                })
            {
                e.Handled = true;
                return;
            }
        }
        if (key == Key.Tab && TryHandleSnippetTab(control, alt, shift))
        {
            e.Handled = true;
            return;
        }
        if (key != Key.Tab) _input.Reset();
        if (!control && !alt && _completion.HandleKey(key))
        {
            e.Handled = true;
            return;
        }
        if (_completion.IsOpen && key is Key.Left or Key.Right) ClearCompletionState();
        if (key == Key.Escape && _callTip.IsOpen)
        {
            _callTip.Hide();
            e.Handled = true;
            return;
        }
        if (key == Key.Escape && _findBar.Visibility == Visibility.Visible)
        {
            _findBar.Close();
            e.Handled = true;
            return;
        }
        if (key == Key.Back && !control && !alt && ScriptEditorInputBehavior.ShouldDeletePair(ScriptText, CaretOffset, SelectionLength))
        {
            _editor.Document.Remove(CaretOffset - 1, 2);
            e.Handled = true;
            return;
        }
        e.Handled = (control, shift, alt, key) switch
        {
            (true, false, false, Key.Space) => Run(RequestCompletion),
            (true, false, false, Key.Oem2) => Run(ToggleLineComment),
            (true, false, false, Key.Divide) => Run(ToggleLineComment),
            (true, false, false, Key.F) => Run(() => ShowFindReplace()),
            (true, false, false, Key.H) => Run(() => ShowFindReplace(showReplace: true)),
            (false, _, false, Key.F3) => Run(() => FindAgain(forward: !shift)),
            (false, _, false, Key.F8) => Run(() => GoToDiagnostic(forward: !shift)),
            (false, false, false, Key.F9) when _scriptId is not null => Run(() => ToggleBreakpoint()),
            (true, true, false, Key.F9) when _scriptId is not null => Run(ClearBreakpoints),
            (true, false, false, Key.G) => Run(PromptGoToLine),
            (true, true, false, Key.F) => Run(() => FormatDocument()),
            (true, false, false, Key.OemPeriod) when CodeFixRequested is not null => Run(RequestCodeFix),
            (true, false, false, Key.OemPeriod) => Run(ShowQuickFixMenu),
            (true, false, false, Key.OemPlus or Key.Add) => Run(() => Zoom++),
            (true, false, false, Key.OemMinus or Key.Subtract) => Run(() => Zoom--),
            (true, false, false, Key.D0 or Key.NumPad0) => Run(() => Zoom = 0),
            (false, true, false, Key.F12) when FindReferencesRequested is not null => Run(RequestFindReferences),
            (false, false, false, Key.F2) when RenameRequested is not null => Run(RequestRename),
            (false, false, false, Key.F12) => Run(RequestDefinition),
            _ => false
        };
    }

    /// <summary>F3：重复上次的查找；还没查找过时查找选中的文字。</summary>
    private void FindAgain(bool forward)
    {
        if (_findBar.SearchText.Length == 0) ShowFindReplace();
        else _findBar.Move(forward);
    }

    private static bool Run(Action action)
    {
        action();
        return true;
    }

    private void RequestCompletion()
    {
        _completionTimer.Stop();
        _completionCancellation?.Cancel();
        if (CompletionRequested is not null) CompletionRequested(this, EventArgs.Empty);
        else _ = ShowAutomaticCompletionsAsync();
    }

    private void PromptGoToLine()
    {
        var current = _editor.Document.GetLineByOffset(CaretOffset).LineNumber;
        if (ScriptEditorDialogs.AskLine(this, current, _editor.Document.LineCount) is { } line) GoToLine(line);
    }

    private void ScheduleAutomaticCompletion(char character)
    {
        if (!AutoCompletionEnabled) return;
        if (character == '.')
        {
            _completionTimer.Stop();
            ClearCompletionState();
            _ = ShowAutomaticCompletionsAsync();
            return;
        }
        var prefixLength = CaretOffset - CompletionStart();
        var identifier = character == '_' || char.IsLetter(character) || char.IsDigit(character) && prefixLength > 1;
        if (identifier && prefixLength >= AutoCompletionMinimumPrefixLength)
        {
            _completionTimer.Stop();
            _completionTimer.Start();
            return;
        }
        _completionTimer.Stop();
        _completionCancellation?.Cancel();
        ClearCompletionState();
    }

    private Task<IReadOnlyList<RoslynScriptCompletionItem>> GetCompletionsAsync(string source, int caret, CancellationToken cancellationToken)
    {
        var provider = CompletionProvider;
        if (provider is null) return ScriptService.GetCompletionsAsync(source, caret, ScriptEnvironment, cancellationToken);
        return provider.GetCompletionsAsync(
            new RoslynScriptProject { SourceFiles = new[] { new RoslynScriptSourceFile("Program.cs", source) } },
            "Program.cs",
            caret,
            ScriptEnvironment,
            cancellationToken);
    }

    private async Task ShowAutomaticCompletionsAsync()
    {
        _completionTimer.Stop();
        var source = ScriptText;
        var caret = CaretOffset;
        _completionCancellation?.Cancel();
        _completionCancellation?.Dispose();
        var cancellation = _completionCancellation = new CancellationTokenSource();
        try
        {
            var items = await GetCompletionsAsync(source, caret, cancellation.Token);
            if (_disposed || cancellation.IsCancellationRequested || caret != CaretOffset
                || !string.Equals(source, ScriptText, StringComparison.Ordinal))
                return;
            ShowCompletionItems(ShouldIncludeSnippetCompletions(source, caret) ? items.Concat(SnippetCompletions()) : items);
        }
        catch (OperationCanceledException)
        {
            // 继续输入后下一次补全会替代本次请求。
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Script completion failed: {exception}");
        }
    }

    private void CommitCompletion(RoslynScriptCompletionItem item)
    {
        var edit = _input.CreateCompletionEdit(item, ScriptText, CaretOffset);
        if (item.Kind == RoslynScriptCompletionKind.Snippet)
        {
            var change = edit.Changes.Single();
            TryInsertSnippet(item.InsertionText, change.Start, change.Start + change.Length);
        }
        else
        {
            _insertingPair = true;
            try { ApplyChanges(edit.Changes); }
            finally { _insertingPair = false; }
            _editor.Select(Clamp(edit.NewCaretPosition, 0, TextLength), 0);
            _editor.CaretOffset = Clamp(edit.NewCaretPosition, 0, TextLength);
        }
        ClearCompletionState();
        if (item.InsertionText.EndsWith("(", StringComparison.Ordinal) || item.CaretOffset < 0) _ = ShowSignatureHelpAsync();
    }

    private void ClearCompletionState() => _completion.Dismiss();

    private async Task ShowSignatureHelpAsync()
    {
        var source = ScriptText;
        var caret = CaretOffset;
        _signatureCancellation?.Cancel();
        _signatureCancellation?.Dispose();
        var cancellation = _signatureCancellation = new CancellationTokenSource();
        try
        {
            var help = await ScriptService.GetSignatureHelpAsync(source, caret, ScriptEnvironment, cancellation.Token);
            if (help is null || _disposed || cancellation.IsCancellationRequested || caret != CaretOffset
                || !string.Equals(source, ScriptText, StringComparison.Ordinal))
                return;
            var text = help.DisplayText;
            if (help.Overloads.Count > 1) text += $"\n（另有 {help.Overloads.Count - 1} 个重载）";
            var parameter = help.Parameters.Count == 0 ? null : help.Parameters[Math.Min(help.ActiveParameter, help.Parameters.Count - 1)];
            if (!string.IsNullOrWhiteSpace(help.Documentation)) text += "\n" + help.Documentation;
            if (!string.IsNullOrWhiteSpace(parameter?.Documentation)) text += "\n" + parameter!.Name + "：" + parameter.Documentation;
            _callTip.Show(_editor.TextArea.TextView, CaretRect(help.ApplicableSpanStart), text, CallTipPurpose.Signature, _palette, parameter?.DisplayText);
        }
        catch (OperationCanceledException)
        {
            // 后续按键会替代本次签名请求。
        }
    }

    private async Task ShowHoverAsync(MouseEventArgs e)
    {
        if (_callTip.Purpose == CallTipPurpose.Signature || _completion.IsOpen) return;
        var position = _editor.TextArea.TextView.GetPositionFloor(e.GetPosition(_editor.TextArea.TextView) + _editor.TextArea.TextView.ScrollOffset);
        if (position is null) return;
        var offset = _editor.Document.GetOffset(position.Value.Location);
        var anchor = new Rect(e.GetPosition(_editor.TextArea.TextView), new Size(1, 16));
        if (_diagnosticRenderer.At(offset) is { } diagnostic)
        {
            var actions = GetCodeActions(diagnostic);
            var hint = actions.Count == 0 ? string.Empty : $"\n快速修复：{actions[0].Title}（Ctrl+. 或右键）";
            _callTip.Show(_editor.TextArea.TextView, anchor, $"{(diagnostic.Origin == RoslynScriptDiagnosticOrigin.Runtime ? "上次运行出错 · " : string.Empty)}{diagnostic.Id}: {diagnostic.Message}\n第 {diagnostic.Line} 行，第 {diagnostic.Column} 列{hint}", CallTipPurpose.Hover, _palette);
            return;
        }
        var source = ScriptText;
        _quickInfoCancellation?.Cancel();
        _quickInfoCancellation?.Dispose();
        var cancellation = _quickInfoCancellation = new CancellationTokenSource();
        try
        {
            var info = await ScriptService.GetQuickInfoAsync(source, offset, ScriptEnvironment, cancellation.Token);
            if (info is null || _disposed || cancellation.IsCancellationRequested || !string.Equals(source, ScriptText, StringComparison.Ordinal)) return;
            var text = string.IsNullOrWhiteSpace(info.Documentation) ? info.DisplayText : info.DisplayText + "\n" + info.Documentation;
            _callTip.Show(_editor.TextArea.TextView, anchor, text, CallTipPurpose.Hover, _palette);
        }
        catch (OperationCanceledException)
        {
            // 鼠标移开后取消旧的快速信息。
        }
    }

    private void HideHover()
    {
        _quickInfoCancellation?.Cancel();
        if (_callTip.Purpose == CallTipPurpose.Hover) _callTip.Hide();
    }

    private ContextMenu CreateContextMenu()
    {
        var menu = new ContextMenu();
        var caret = CaretOffset;
        if (_diagnosticRenderer.At(caret) is { } diagnostic)
        {
            foreach (var action in GetCodeActions(diagnostic))
            {
                var selected = action;
                menu.Items.Add(MenuItem("快速修复：" + action.Title, null, () => ApplyCodeAction(selected)));
            }
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        }
        menu.Items.Add(MenuItem("转到定义", "F12", RequestDefinition));
        if (RenameRequested is not null) menu.Items.Add(MenuItem("重命名符号…", "F2", RequestRename));
        if (FindReferencesRequested is not null) menu.Items.Add(MenuItem("查找所有引用", "Shift+F12", RequestFindReferences));
        if (CodeFixRequested is not null) menu.Items.Add(MenuItem("项目代码修复…", "Ctrl+.", RequestCodeFix));
        menu.Items.Add(new Separator());
        if (_scriptId is not null)
        {
            menu.Items.Add(MenuItem("断点", "F9", () => ToggleBreakpoint()));
            menu.Items.Add(MenuItem("清除全部断点", "Ctrl+Shift+F9", ClearBreakpoints, !_breakpoints.IsEmpty));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(MenuItem("剪切", "Ctrl+X", Cut, _editor.SelectionLength > 0));
        menu.Items.Add(MenuItem("复制", "Ctrl+C", Copy));
        menu.Items.Add(MenuItem("粘贴", "Ctrl+V", Paste, Clipboard.ContainsText()));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("格式化文档", "Ctrl+Shift+F", () => FormatDocument()));
        menu.Items.Add(MenuItem("注释选中的行", "Ctrl+K, Ctrl+C", CommentLines));
        menu.Items.Add(MenuItem("取消注释", "Ctrl+K, Ctrl+U", UncommentLines));
        menu.Items.Add(MenuItem("全部折叠", null, CollapseAllFolds, _folding.AllFoldings.Any()));
        menu.Items.Add(MenuItem("全部展开", null, ExpandAllFolds, _folding.AllFoldings.Any()));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("查找…", "Ctrl+F", () => ShowFindReplace()));
        menu.Items.Add(MenuItem("替换…", "Ctrl+H", () => ShowFindReplace(showReplace: true)));
        menu.Items.Add(MenuItem("跳转到行…", "Ctrl+G", PromptGoToLine));
        return menu;
    }

    private void ShowQuickFixMenu()
    {
        var diagnostic = _diagnosticRenderer.At(CaretOffset);
        var actions = diagnostic is null ? Array.Empty<RoslynScriptCodeAction>() : GetCodeActions(diagnostic);
        if (actions.Count == 0) return;
        var menu = new ContextMenu { PlacementTarget = _editor.TextArea.TextView, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, PlacementRectangle = CaretRect(CaretOffset) };
        foreach (var action in actions)
        {
            var selected = action;
            menu.Items.Add(MenuItem(action.Title, null, () => ApplyCodeAction(selected)));
        }
        menu.IsOpen = true;
    }

    private static MenuItem MenuItem(string header, string? gesture, Action click, bool enabled = true)
    {
        var item = new MenuItem { Header = header, InputGestureText = gesture ?? string.Empty, IsEnabled = enabled };
        item.Click += (_, _) => click();
        return item;
    }

    private void RequestDefinition()
    {
        if (DefinitionRequested is not null) DefinitionRequested(this, new ScriptDefinitionRequestedEventArgs(CaretOffset));
        else _ = NavigateToDefinitionAsync();
    }

    private void RequestRename() => RenameRequested?.Invoke(this, new ScriptSymbolRequestedEventArgs(CaretOffset));
    private void RequestFindReferences() => FindReferencesRequested?.Invoke(this, new ScriptSymbolRequestedEventArgs(CaretOffset));
    private void RequestCodeFix() => CodeFixRequested?.Invoke(this, new ScriptSymbolRequestedEventArgs(CaretOffset));

    private async Task NavigateToDefinitionAsync()
    {
        var source = ScriptText;
        var caret = CaretOffset;
        var definition = await ScriptService.GetDefinitionAsync(source, caret, ScriptEnvironment);
        if (definition is null || _disposed || !string.Equals(source, ScriptText, StringComparison.Ordinal)) return;
        if (definition.IsSource && string.Equals(definition.SourceName, "Program.cs", StringComparison.OrdinalIgnoreCase))
        {
            Select(definition.Start, Math.Max(1, definition.Length));
            Focus();
            return;
        }
        var location = definition.IsSource ? definition.SourceName : "元数据：" + definition.SourceName;
        _callTip.Show(_editor.TextArea.TextView, CaretRect(caret), definition.DisplayText + "\n" + location, CallTipPurpose.Hover, _palette);
    }

    private void InsertAutomaticPair(char character)
    {
        if (character == '\n')
        {
            ExpandPairedBraceOnNewLine();
            return;
        }
        var caret = CaretOffset;
        var close = ScriptEditorInputBehavior.GetAutomaticClosingCharacter(
            character,
            SelectionLength,
            caret < TextLength ? _editor.Document.GetCharAt(caret) : null,
            character is not ('"' or '\'') || ShouldPairQuote(character, caret));
        if (close == '\0') return;
        _insertingPair = true;
        try
        {
            _editor.Document.Insert(caret, close.ToString(), AnchorMovementType.BeforeInsertion);
            _editor.CaretOffset = caret;
        }
        finally
        {
            _insertingPair = false;
        }
    }

    /// <summary>在声明上一行输入第三个斜杠时补全注释模板。</summary>
    private void InsertDocumentationTemplate()
    {
        var caret = CaretOffset;
        if (caret < 3 || _editor.Document.GetText(caret - 3, 3) != "///"
            || DocumentationCommentTemplate.Create(ScriptText, caret) is not { } template) return;
        _editor.Document.Insert(caret, template.Text);
        _editor.CaretOffset = caret + template.CaretOffset;
    }

    /// <summary>在 /// 注释里换行时，新行接着写注释。</summary>
    private void ContinueDocumentationComment()
    {
        var document = _editor.Document;
        var line = document.GetLineByOffset(CaretOffset);
        if (line.PreviousLine is not { } previous) return;
        var text = document.GetText(previous);
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith("///", StringComparison.Ordinal) || document.GetText(line).TrimStart().StartsWith("///", StringComparison.Ordinal)) return;
        var whitespace = TextUtilities.GetLeadingWhitespace(document, line);
        var prefix = text.Substring(0, text.Length - trimmed.Length) + "/// ";
        document.Replace(whitespace, prefix);
        _editor.CaretOffset = line.Offset + prefix.Length;
    }

    private bool ShouldPairQuote(char quote, int caret)
    {
        var line = _editor.Document.GetLineByOffset(caret);
        var before = _editor.Document.GetText(line.Offset, Math.Max(0, caret - line.Offset - 1));
        var unescaped = 0;
        for (var index = 0; index < before.Length; index++)
        {
            if (before[index] != quote) continue;
            var slashes = 0;
            for (var previous = index - 1; previous >= 0 && before[previous] == '\\'; previous--) slashes++;
            if (slashes % 2 == 0) unescaped++;
        }
        return unescaped % 2 == 0 && !(caret > 1 && _colorizer.IsCommentAt(caret - 2));
    }

    private void ExpandPairedBraceOnNewLine()
    {
        var caret = CaretOffset;
        if (!ScriptEditorInputBehavior.TryGetPairedBraceOpening(ScriptText, caret, out var opening)) return;
        var document = _editor.Document;
        var openingIndent = document.GetText(TextUtilities.GetLeadingWhitespace(document, document.GetLineByOffset(opening)));
        _insertingPair = true;
        try
        {
            var newLine = TextUtilities.GetNewLineFromDocument(document, document.GetLineByOffset(caret).LineNumber);
            document.Insert(caret, newLine + openingIndent, AnchorMovementType.BeforeInsertion);
            _editor.CaretOffset = caret;
        }
        finally
        {
            _insertingPair = false;
        }
    }

    private void ApplyAutomaticIndent(char character)
    {
        var document = _editor.Document;
        var line = document.GetLineByOffset(CaretOffset);
        if (!ScriptEditorInputBehavior.ShouldApplyAutomaticIndent(character, document.GetText(line).Trim())) return;
        var indentation = ScriptService.GetIndentation(ScriptText, CaretOffset, Math.Max(1, _editor.Options.IndentationSize));
        SetIndentation(line, indentation);
        var caretOffset = character is '{' or '}' ? 1 : 0;
        _editor.CaretOffset = Math.Min(line.EndOffset, line.Offset + indentation + caretOffset);
    }

    internal void SetIndentation(DocumentLine line, int columns)
    {
        var document = _editor.Document;
        var whitespace = TextUtilities.GetLeadingWhitespace(document, line);
        var text = new string(' ', Math.Max(0, columns));
        if (!string.Equals(document.GetText(whitespace), text, StringComparison.Ordinal)) document.Replace(whitespace, text);
    }

    private bool TryHandleSnippetTab(bool control, bool alt, bool shift)
    {
        var decision = _input.ProcessTab(ScriptText, CaretOffset, SelectionLength, control, alt, shift);
        if (decision.Kind == ScriptSnippetDecisionKind.None) return false;
        _completion.Dismiss();
        if (decision.Kind == ScriptSnippetDecisionKind.Expand)
        {
            _callTip.Hide();
            return TryInsertSnippet(decision.Shortcut, decision.Start, decision.End);
        }
        _callTip.Show(_editor.TextArea.TextView, CaretRect(CaretOffset), $"再按一次 Tab 插入 {decision.Shortcut} 代码片段", CallTipPurpose.Hover, _palette);
        return true;
    }

    private bool TrySkipClosingCharacter(char character)
    {
        if (character is not (')' or ']' or '}' or '"' or '\'')) return false;
        if (!ScriptEditorInputBehavior.ShouldSkipClosingCharacter(ScriptText, CaretOffset, SelectionLength, character)) return false;
        _editor.CaretOffset++;
        if (character == ')' && _callTip.Purpose == CallTipPurpose.Signature) _callTip.Hide();
        return true;
    }

    private bool TryWrapSelection(char opening)
    {
        if (SelectionLength == 0 || _editor.TextArea.Selection.IsMultiline && opening is '"' or '\'') return false;
        var closing = opening switch { '(' => ')', '[' => ']', '{' => '}', '"' => '"', '\'' => '\'', _ => '\0' };
        if (closing == '\0') return false;
        var start = _editor.SelectionStart;
        var selected = _editor.SelectedText;
        _editor.Document.Replace(start, selected.Length, opening + selected + closing);
        _editor.Select(start + 1, selected.Length);
        return true;
    }

    private bool TryInsertSnippet(string shortcut, int replaceStart, int replaceEnd)
    {
        if (!_input.TryCreateSnippetEdit(shortcut, ScriptText, replaceStart, replaceEnd, SelectionLength > 0 ? SelectedText : string.Empty, out var edit))
            return false;
        _insertingPair = true;
        try
        {
            _editor.Document.Replace(edit.Start, edit.Length, edit.NewText);
        }
        finally
        {
            _insertingPair = false;
        }
        _editor.Select(Clamp(edit.NewCaretPosition, 0, TextLength), 0);
        _editor.CaretOffset = Clamp(edit.NewCaretPosition, 0, TextLength);
        return true;
    }

    private IEnumerable<RoslynScriptCompletionItem> SnippetCompletions()
    {
        var start = CompletionStart();
        return _input.GetSnippetCompletions(ScriptText.Substring(start, CaretOffset - start)).ToArray();
    }

    internal static bool ShouldIncludeSnippetCompletions(string source, int caret)
    {
        var start = RoslynScriptService.GetCompletionStart(source, Clamp(caret, 0, source.Length));
        return start <= 0 || source[start - 1] is not ('.' or ':');
    }

    private void UpdateBraceHighlighting()
    {
        var (first, second) = FindBracePair(CaretOffset);
        if (_braceRenderer.Set(first, second)) _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    }

    private (int First, int Second) FindBracePair(int caret)
    {
        var source = ScriptText;
        if (source.Length == 0) return (-1, -1);
        int brace = -1;
        if (caret > 0 && IsBrace(source[caret - 1]) && !_colorizer.IsLiteralOrComment(caret - 1)) brace = caret - 1;
        else if (caret < source.Length && IsBrace(source[caret]) && !_colorizer.IsLiteralOrComment(caret)) brace = caret;
        if (brace >= 0) return (brace, MatchBrace(source, brace));
        // 不在括号旁：高亮光标所在的 { } 块。
        var depth = 0;
        for (var position = Math.Min(caret - 1, source.Length - 1); position >= 0; position--)
        {
            var character = source[position];
            if (character is not ('{' or '}') || _colorizer.IsLiteralOrComment(position)) continue;
            if (character == '}') depth++;
            else if (depth > 0) depth--;
            else
            {
                var match = MatchBrace(source, position);
                return match >= caret ? (position, match) : (-1, -1);
            }
        }
        return (-1, -1);
    }

    private int MatchBrace(string source, int position)
    {
        var character = source[position];
        var (open, close, step) = character switch
        {
            '(' => ('(', ')', 1),
            '[' => ('[', ']', 1),
            '{' => ('{', '}', 1),
            ')' => (')', '(', -1),
            ']' => (']', '[', -1),
            _ => ('}', '{', -1)
        };
        var depth = 0;
        for (var index = position; index >= 0 && index < source.Length; index += step)
        {
            var current = source[index];
            if (current != open && current != close || _colorizer.IsLiteralOrComment(index)) continue;
            if (current == open) depth++;
            else if (--depth == 0) return index;
        }
        return -1;
    }

    private static bool IsBrace(char character) => character is '(' or ')' or '[' or ']' or '{' or '}';

    private void NavigateToLine(int lineIndex)
    {
        var number = Clamp(lineIndex + 1, 1, _editor.Document.LineCount);
        var line = _editor.Document.GetLineByNumber(number);
        foreach (var section in _folding.GetFoldingsContaining(line.Offset)) section.IsFolded = false;
        _editor.Select(line.Offset, 0);
        _editor.CaretOffset = line.Offset;
        _editor.ScrollTo(number, 0);
        Focus();
    }

    private void NavigateToDiagnostic(RoslynScriptDiagnostic diagnostic)
    {
        if (diagnostic.Line <= 0) return;
        NavigateToLine(diagnostic.Line - 1);
        SelectionStart = diagnostic.Start;
        Focus();
    }

    private Rect CaretRect(int offset)
    {
        var view = _editor.TextArea.TextView;
        var location = _editor.Document.GetLocation(Clamp(offset, 0, TextLength));
        var position = new TextViewPosition(location);
        var top = view.GetVisualPosition(position, VisualYPosition.LineTop) - view.ScrollOffset;
        var bottom = view.GetVisualPosition(position, VisualYPosition.LineBottom) - view.ScrollOffset;
        return new Rect(top, bottom);
    }

    private int CompletionStart() => RoslynScriptService.GetCompletionStart(ScriptText, CaretOffset);

    private string CurrentCompletionFilter()
    {
        var caret = CaretOffset;
        var start = RoslynScriptService.GetCompletionStart(ScriptText, caret);
        return ScriptText.Substring(start, Math.Max(0, caret - start));
    }

    private void CancelBackgroundWork()
    {
        _highlightCancellation?.Cancel();
        _completionCancellation?.Cancel();
        _diagnosticCancellation?.Cancel();
    }

    private static string NormalizeDisplayText(string item) =>
        string.Join(" ", item.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));

    private static int FindText(string source, string value, int start, StringComparison comparison, bool wholeWord)
    {
        var position = Math.Max(0, start);
        while (position <= source.Length - value.Length)
        {
            var found = source.IndexOf(value, position, comparison);
            if (found < 0) return -1;
            if (!wholeWord || IsWordBoundary(source, found - 1) && IsWordBoundary(source, found + value.Length)) return found;
            position = found + 1;
        }
        return -1;
    }

    private static bool IsWordBoundary(string source, int position) =>
        position < 0 || position >= source.Length || !SyntaxFacts.IsIdentifierPartCharacter(source[position]);

    private static int Clamp(int value, int minimum, int maximum) => value < minimum ? minimum : value > maximum ? maximum : value;

    /// <summary>回车后按 Roslyn 语法树计算新行缩进。</summary>
    private sealed class RoslynIndentationStrategy : IIndentationStrategy
    {
        private readonly RoslynScriptEditorControl _owner;

        public RoslynIndentationStrategy(RoslynScriptEditorControl owner) => _owner = owner;

        public void IndentLine(TextDocument document, DocumentLine line)
        {
            var indentation = _owner.ScriptService.GetIndentation(document.Text, line.Offset, Math.Max(1, _owner._editor.Options.IndentationSize));
            _owner.SetIndentation(line, indentation);
        }

        public void IndentLines(TextDocument document, int beginLine, int endLine)
        {
            for (var number = beginLine; number <= endLine; number++) IndentLine(document, document.GetLineByNumber(number));
        }
    }
}
