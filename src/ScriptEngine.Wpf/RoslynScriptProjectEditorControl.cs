using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ScriptEngine.Workspaces;

namespace ScriptEngine.Wpf;

/// <summary>
/// 多文件脚本项目编辑器：每个文件一个标签（修改时带 *，可关闭），统一提供项目级编译、诊断、跨文件补全、
/// 定义跳转、重命名、查找引用（底部结果面板）、代码修复、项目级撤销 / 重做和前进 / 后退导航。
/// </summary>
public sealed class RoslynScriptProjectEditorControl : UserControl, IDisposable
{
    private const int ProjectHistoryCapacity = 32;
    private const int NavigationHistoryCapacity = 64;
    private readonly TabControl _tabs = new() { Padding = new Thickness(0) };
    private readonly ScriptToolbar _toolbar;
    private readonly Grid _layout = new();
    private readonly DataGrid _references = new();
    private readonly Border _referencesPanel = new() { BorderThickness = new Thickness(0, 1, 0, 0) };
    private readonly TextBlock _referencesTitle = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly GridSplitter _splitter = new() { Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows };
    private readonly Stack<ProjectHistoryEntry> _projectUndo = new();
    private readonly Stack<ProjectHistoryEntry> _projectRedo = new();
    private readonly Stack<NavigationLocation> _navigationBackward = new();
    private readonly Stack<NavigationLocation> _navigationForward = new();
    private readonly DispatcherTimer _completionTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _diagnosticTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private CancellationTokenSource? _completionCancellation;
    private CancellationTokenSource? _diagnosticCancellation;
    private CancellationTokenSource? _workspaceCancellation;
    private IReadOnlyList<RoslynScriptDiagnostic> _projectDiagnostics = Array.Empty<RoslynScriptDiagnostic>();
    private RoslynScriptService _scriptService = new();
    private IRoslynScriptProjectEditingService? _projectEditingService;
    private IRoslynScriptCompletionProvider? _completionProvider;
    private IDisposable? _ownedWorkspaceService;
    private string? _scriptId;
    private RoslynScriptEnvironment _scriptEnvironment = new();
    private bool _ownsScriptService = true;
    private bool _loading;
    private bool _disposed;
    private int _autoCompletionMinimumPrefixLength = 2;
    private bool _autoCompletionEnabled = true;
    private bool _liveDiagnosticsEnabled = true;
    private bool _navigatingHistory;

    /// <summary>创建包含一个空 Program.cs 的项目编辑器。</summary>
    public RoslynScriptProjectEditorControl()
    {
        ConfigureLayout();
        _toolbar = new ScriptToolbar(() => ActivePage?.Editor, EditReferences);
        _toolbar.ApplyPalette(ScriptEditorPalette.From(Background, Foreground));
        DockPanel.SetDock(_toolbar, Dock.Top);
        var root = new DockPanel();
        root.Children.Add(_toolbar);
        root.Children.Add(_layout);
        Content = root;
        _tabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, _tabs)) return;
            _completionTimer.Stop();
            _completionCancellation?.Cancel();
            _toolbar.Refresh();
            ActiveFileChanged?.Invoke(this, EventArgs.Empty);
        };
        _completionTimer.Tick += (_, _) =>
        {
            _completionTimer.Stop();
            _ = ShowProjectCompletionsAsync();
        };
        _diagnosticTimer.Tick += (_, _) =>
        {
            _diagnosticTimer.Stop();
            _ = AnalyzeProjectDiagnosticsAsync();
        };
        var workspace = TryCreateOptionalWorkspaceService();
        _projectEditingService = workspace as IRoslynScriptProjectEditingService;
        _completionProvider = workspace as IRoslynScriptCompletionProvider;
        _ownedWorkspaceService = workspace as IDisposable;
        LoadProject(new RoslynScriptProject { SourceFiles = new[] { new RoslynScriptSourceFile("Program.cs", string.Empty) } });
    }

    /// <summary>任一文件内容、名称或文件集合变化时发生。</summary>
    public event EventHandler? ProjectChanged;

    /// <summary>活动文件变化时发生。</summary>
    public event EventHandler? ActiveFileChanged;

    /// <summary>项目级实时诊断刷新完成时发生。</summary>
    public event EventHandler<ScriptDiagnosticsUpdatedEventArgs>? DiagnosticsUpdated;

    /// <summary>查找引用完成时发生；设置 Handled 后不显示内置结果面板。</summary>
    public event EventHandler<ScriptReferencesFoundEventArgs>? ReferencesFound;

    /// <summary>用户在工具栏里改了 DLL 引用后发生；新的引用已经在 <see cref="ScriptEnvironment"/> 里，由宿主保存。</summary>
    public event EventHandler? ReferencePathsChanged;

    /// <summary>是否显示顶部工具栏，默认显示；命令作用于当前文件。</summary>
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

    /// <summary>项目全部源码文件的快照；设置时清空项目历史和导航历史。</summary>
    public RoslynScriptProject Project
    {
        get => CreateProjectSnapshot();
        set
        {
            _projectUndo.Clear();
            _projectRedo.Clear();
            _navigationBackward.Clear();
            _navigationForward.Clear();
            LoadProject(value ?? throw new ArgumentNullException(nameof(value)));
        }
    }

    /// <summary>活动文件名。</summary>
    public string ActiveFileName => ActivePage?.FileName ?? string.Empty;

    /// <summary>活动的单文件编辑器。</summary>
    public RoslynScriptEditorControl ActiveEditor => ActivePage?.Editor ?? throw new InvalidOperationException("The project editor has no active file.");

    /// <summary>全部文件名。</summary>
    public IReadOnlyList<string> FileNames => Pages.Select(page => page.FileName).ToArray();

    /// <summary>有未保存修改的文件名。</summary>
    public IReadOnlyList<string> ModifiedFileNames => Pages.Where(page => page.IsModified).Select(page => page.FileName).ToArray();

    public bool CanUndoProjectEdit => CanRestore(_projectUndo);
    public bool CanRedoProjectEdit => CanRestore(_projectRedo);

    /// <summary>查找引用结果面板是否可见。</summary>
    public bool ReferencesPanelVisible => _referencesPanel.Visibility == Visibility.Visible;

    /// <summary>项目共享的脚本服务；外部设置后由调用方负责释放。</summary>
    public RoslynScriptService ScriptService
    {
        get => _scriptService;
        set
        {
            if (value is null) throw new ArgumentNullException(nameof(value));
            if (ReferenceEquals(value, _scriptService)) return;
            if (_ownsScriptService) _scriptService.Dispose();
            _scriptService = value;
            _ownsScriptService = false;
            foreach (var page in Pages) page.Editor.ScriptService = value;
            ScheduleDiagnostics();
        }
    }

    /// <summary>项目级语义编辑实现；引用了 ScriptEngine.Workspaces 时自动发现默认实现。</summary>
    public IRoslynScriptProjectEditingService? ProjectEditingService
    {
        get => _projectEditingService;
        set
        {
            var previous = _projectEditingService;
            _projectEditingService = value;
            if (_completionProvider is null || ReferenceEquals(_completionProvider, previous))
                _completionProvider = value as IRoslynScriptCompletionProvider;
        }
    }

    /// <summary>上下文感知的项目补全提供器。</summary>
    public IRoslynScriptCompletionProvider? CompletionProvider
    {
        get => _completionProvider;
        set
        {
            _completionCancellation?.Cancel();
            _completionProvider = value;
        }
    }

    /// <summary>全部文件共享的引用、导入、上下文和安全策略。</summary>
    public RoslynScriptEnvironment ScriptEnvironment
    {
        get => _scriptEnvironment;
        set
        {
            _scriptEnvironment = value ?? throw new ArgumentNullException(nameof(value));
            foreach (var page in Pages) page.Editor.ScriptEnvironment = value;
            ScheduleDiagnostics();
        }
    }

    /// <summary>执行这个项目时使用的稳定标识；设置后每个文件左侧显示断点栏，为空时不能设置断点。</summary>
    public string? ScriptId
    {
        get => _scriptId;
        set
        {
            _scriptId = value;
            foreach (var page in Pages) page.Editor.ScriptId = value;
        }
    }

    public bool AutoCompletionEnabled
    {
        get => _autoCompletionEnabled;
        set
        {
            _autoCompletionEnabled = value;
            if (value) return;
            _completionTimer.Stop();
            _completionCancellation?.Cancel();
        }
    }

    public int AutoCompletionMinimumPrefixLength
    {
        get => _autoCompletionMinimumPrefixLength;
        set => _autoCompletionMinimumPrefixLength = value is >= 1 and <= 10 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public int AutoCompletionDelay
    {
        get => (int)_completionTimer.Interval.TotalMilliseconds;
        set => _completionTimer.Interval = value is >= 50 and <= 2000 ? TimeSpan.FromMilliseconds(value) : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public bool LiveDiagnosticsEnabled
    {
        get => _liveDiagnosticsEnabled;
        set
        {
            _liveDiagnosticsEnabled = value;
            if (value) ScheduleDiagnostics();
            else
            {
                _diagnosticTimer.Stop();
                _diagnosticCancellation?.Cancel();
            }
        }
    }

    public int LiveDiagnosticsDelay
    {
        get => (int)_diagnosticTimer.Interval.TotalMilliseconds;
        set => _diagnosticTimer.Interval = value is >= 200 and <= 5000 ? TimeSpan.FromMilliseconds(value) : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>添加文件并设为活动文件。</summary>
    public void AddFile(string fileName, string source = "")
    {
        var normalized = ValidateFileName(fileName);
        if (FindPage(normalized) is not null) throw new ArgumentException($"Script file already exists: {normalized}", nameof(fileName));
        var page = CreatePage(normalized, source ?? string.Empty, markSaved: false);
        _tabs.Items.Add(page);
        _tabs.SelectedItem = page;
        OnProjectChanged();
    }

    /// <summary>删除文件；项目至少保留一个文件。</summary>
    public bool RemoveFile(string fileName)
    {
        if (_tabs.Items.Count <= 1 || FindPage(fileName) is not { } page) return false;
        RemovePage(page);
        OnProjectChanged();
        return true;
    }

    /// <summary>重命名文件。</summary>
    public bool RenameFile(string oldFileName, string newFileName)
    {
        if (FindPage(oldFileName) is not { } page) return false;
        var normalized = ValidateFileName(newFileName);
        if (FindPage(normalized) is { } existing && !ReferenceEquals(existing, page))
            throw new ArgumentException($"Script file already exists: {normalized}", nameof(newFileName));
        page.FileName = normalized;
        page.Editor.RenameBreakpointFile(normalized);
        page.MetadataModified = true;
        page.UpdateHeader();
        OnProjectChanged();
        return true;
    }

    /// <summary>切换到指定文件。</summary>
    public bool SelectFile(string fileName)
    {
        if (FindPage(fileName) is not { } page) return false;
        _tabs.SelectedItem = page;
        return true;
    }

    /// <summary>把所有文件标记为已保存。</summary>
    public void MarkProjectSaved()
    {
        foreach (var page in Pages)
        {
            page.Editor.MarkSaved();
            page.MetadataModified = false;
            page.UpdateHeader();
        }
    }

    /// <summary>关闭文件；有未保存修改时由回调（未提供则弹窗）决定是否放弃。项目至少保留一个文件。</summary>
    public bool TryCloseFile(string fileName, Func<string, bool>? confirmDiscardChanges = null)
    {
        if (_tabs.Items.Count <= 1 || FindPage(fileName) is not { } page) return false;
        if (page.IsModified)
        {
            var discard = confirmDiscardChanges?.Invoke(page.FileName)
                          ?? ScriptEditorDialogs.Confirm(this, $"{page.FileName} 有尚未保存的修改。放弃修改并关闭吗？", "关闭脚本文件");
            if (!discard) return false;
        }
        RemovePage(page);
        OnProjectChanged();
        return true;
    }

    public bool UndoProjectEdit() => RestoreProjectHistory(_projectUndo, _projectRedo);
    public bool RedoProjectEdit() => RestoreProjectHistory(_projectRedo, _projectUndo);
    public bool NavigateBackward() => RestoreNavigation(_navigationBackward, _navigationForward);
    public bool NavigateForward() => RestoreNavigation(_navigationForward, _navigationBackward);

    /// <summary>隐藏查找引用结果面板。</summary>
    public void HideReferencesPanel()
    {
        _referencesPanel.Visibility = Visibility.Collapsed;
        _splitter.Visibility = Visibility.Collapsed;
        _layout.RowDefinitions[2].Height = new GridLength(0);
    }

    public Task<IReadOnlyList<RoslynScriptReferenceLocation>> FindReferencesAsync(string fileName, int position, CancellationToken cancellationToken = default) =>
        RequireEditingService().FindReferencesAsync(CreateProjectSnapshot(), fileName, position, ScriptEnvironment, cancellationToken);

    public Task<RoslynScriptWorkspaceEdit?> CreateRenameEditAsync(string fileName, int position, string newName, CancellationToken cancellationToken = default) =>
        RequireEditingService().RenameSymbolAsync(CreateProjectSnapshot(), fileName, position, newName, ScriptEnvironment, cancellationToken);

    public Task<IReadOnlyList<RoslynScriptWorkspaceEdit>> GetProjectCodeFixesAsync(string fileName, RoslynScriptDiagnostic diagnostic, CancellationToken cancellationToken = default) =>
        RequireEditingService().GetCodeFixesAsync(CreateProjectSnapshot(), fileName, diagnostic, ScriptEnvironment, cancellationToken);

    /// <summary>原子应用项目级编辑（可用项目撤销还原）；默认拒绝有冲突的编辑。</summary>
    public void ApplyWorkspaceEdit(RoslynScriptWorkspaceEdit edit, bool allowConflicts = false)
    {
        if (edit is null) throw new ArgumentNullException(nameof(edit));
        if (edit.OriginalProjectRevision is not null
            && !string.Equals(edit.OriginalProjectRevision, CreateProjectSnapshot().ComputeSourceRevision(), StringComparison.Ordinal))
            throw new InvalidOperationException("The project changed; an edit based on old source cannot be applied.");
        if (edit.HasConflicts && !allowConflicts)
            throw new InvalidOperationException("The project edit has name or compilation conflicts and must be explicitly allowed.");
        PushHistory(_projectUndo, new ProjectHistoryEntry(CreateProjectSnapshot(), ActiveFileName, ActiveEditor.CaretOffset, edit.Title, edit.Project.ComputeSourceRevision()));
        _projectRedo.Clear();
        var activeName = ActiveFileName;
        var activePosition = ActiveEditor.CaretOffset;
        var output = edit.Project.SourceFiles.ToDictionary(item => item.FileName, StringComparer.OrdinalIgnoreCase);
        var sameFiles = FileNames.OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(output.Keys.OrderBy(item => item, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        if (!sameFiles)
        {
            LoadProject(edit.Project, markSaved: false);
        }
        else
        {
            _loading = true;
            try
            {
                foreach (var page in Pages) page.Editor.ScriptText = output[page.FileName].Source;
            }
            finally
            {
                _loading = false;
            }
            foreach (var page in Pages) page.UpdateHeader();
            OnProjectChanged();
        }
        SelectFile(activeName);
        ActiveEditor.CaretOffset = Math.Min(activePosition, ActiveEditor.TextLength);
    }

    /// <summary>编译整个项目。</summary>
    public Task<RoslynScriptCompilationResult> CompileProjectAsync(CancellationToken cancellationToken = default) =>
        ScriptService.CompileProjectAsync(CreateProjectSnapshot(), ScriptEnvironment, cancellationToken);

    /// <summary>立即运行一次项目级诊断并分发到各文件。</summary>
    public async Task AnalyzeProjectDiagnosticsAsync()
    {
        var project = CreateProjectSnapshot();
        var signature = Signature(project);
        _diagnosticCancellation?.Cancel();
        _diagnosticCancellation?.Dispose();
        var cancellation = _diagnosticCancellation = new CancellationTokenSource();
        try
        {
            var diagnostics = await ScriptService.GetProjectDiagnosticsAsync(project, ScriptEnvironment, cancellation.Token);
            if (_disposed || cancellation.IsCancellationRequested || !string.Equals(signature, Signature(CreateProjectSnapshot()), StringComparison.Ordinal)) return;
            ShowDiagnostics(diagnostics, analyzed: true);
            DiagnosticsUpdated?.Invoke(this, new ScriptDiagnosticsUpdatedEventArgs(diagnostics));
        }
        catch (OperationCanceledException)
        {
            // 新快照替代旧诊断。
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Script project diagnostics failed: {exception}");
        }
    }

    /// <summary>按文件名把一次编译或运行的诊断显示到对应文件；不属于某个文件的显示在当前文件的错误列表里。</summary>
    public void ShowDiagnostics(IEnumerable<RoslynScriptDiagnostic> diagnostics) => ShowDiagnostics(diagnostics, analyzed: false);

    private void ShowDiagnostics(IEnumerable<RoslynScriptDiagnostic> diagnostics, bool analyzed)
    {
        _projectDiagnostics = diagnostics.ToArray();
        var pages = Pages.ToArray();
        var grouped = _projectDiagnostics.ToLookup(item =>
            pages.FirstOrDefault(page => string.Equals(page.FileName, item.SourceName, StringComparison.OrdinalIgnoreCase)) ?? ActivePage);
        foreach (var page in pages)
        {
            var fileDiagnostics = grouped[page].ToArray();
            if (analyzed) page.Editor.ShowAnalyzedDiagnostics(fileDiagnostics);
            else page.Editor.ShowDiagnostics(fileDiagnostics);
            page.ErrorCount = fileDiagnostics.Count(item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            page.UpdateHeader();
        }
    }

    /// <summary>安排项目级实时诊断。</summary>
    public void ScheduleDiagnostics()
    {
        _diagnosticTimer.Stop();
        if (LiveDiagnosticsEnabled && !_loading) _diagnosticTimer.Start();
    }

    /// <summary>把焦点放进活动文件。</summary>
    public new bool Focus() => ActivePage?.Editor.Focus() == true;

    /// <summary>停止后台工作并释放各文件编辑器和自有服务。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _completionTimer.Stop();
        _diagnosticTimer.Stop();
        _completionCancellation?.Cancel();
        _diagnosticCancellation?.Cancel();
        _workspaceCancellation?.Cancel();
        foreach (var page in Pages.ToArray()) page.Editor.Dispose();
        _ownedWorkspaceService?.Dispose();
        _ownedWorkspaceService = null;
        if (_ownsScriptService) _scriptService.Dispose();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_tabs is null || e.Property != BackgroundProperty && e.Property != ForegroundProperty
            && e.Property != FontFamilyProperty && e.Property != FontSizeProperty) return;
        foreach (var page in Pages) CopyAppearance(page.Editor);
        var palette = ScriptEditorPalette.From(Background, Foreground);
        _toolbar.ApplyPalette(palette);
        _referencesPanel.Background = palette.BackgroundBrush;
        _referencesPanel.BorderBrush = palette.PopupBorder;
        _references.Background = palette.BackgroundBrush;
        _references.RowBackground = palette.BackgroundBrush;
        _references.AlternatingRowBackground = palette.PopupAltBackground;
        _references.Foreground = palette.ForegroundBrush;
        _referencesTitle.Foreground = palette.ForegroundBrush;
    }

    private IEnumerable<FilePage> Pages => _tabs.Items.OfType<FilePage>();
    private FilePage? ActivePage => _tabs.SelectedItem as FilePage;

    private void ConfigureLayout()
    {
        _layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
        _layout.Children.Add(_tabs);
        Grid.SetRow(_splitter, 1);
        _splitter.Visibility = Visibility.Collapsed;
        _layout.Children.Add(_splitter);

        _references.AutoGenerateColumns = false;
        _references.IsReadOnly = true;
        _references.SelectionMode = DataGridSelectionMode.Single;
        _references.HeadersVisibility = DataGridHeadersVisibility.Column;
        _references.GridLinesVisibility = DataGridGridLinesVisibility.None;
        _references.BorderThickness = new Thickness(0);
        _references.Columns.Add(new DataGridTextColumn { Header = "类型", Binding = new Binding(nameof(ReferenceRow.Kind)), Width = 64 });
        _references.Columns.Add(new DataGridTextColumn { Header = "文件", Binding = new Binding(nameof(ReferenceRow.FileName)), Width = 220 });
        _references.Columns.Add(new DataGridTextColumn { Header = "行", Binding = new Binding(nameof(ReferenceRow.Line)), Width = 56 });
        _references.Columns.Add(new DataGridTextColumn { Header = "列", Binding = new Binding(nameof(ReferenceRow.Column)), Width = 56 });
        _references.Columns.Add(new DataGridTextColumn { Header = "代码", Binding = new Binding(nameof(ReferenceRow.Preview)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        _references.MouseDoubleClick += (_, _) => NavigateToSelectedReference();
        _references.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            NavigateToSelectedReference();
            e.Handled = true;
        };
        var close = new Button { Content = "✕", Width = 28, Height = 24, BorderThickness = new Thickness(0), Background = Brushes.Transparent, ToolTip = "关闭" };
        close.SetBinding(ForegroundProperty, new Binding(nameof(TextBlock.Foreground)) { Source = _referencesTitle });
        close.Click += (_, _) => HideReferencesPanel();
        var header = new DockPanel { Height = 30 };
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(_referencesTitle);
        var panel = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        panel.Children.Add(_references);
        _referencesPanel.Child = panel;
        _referencesPanel.Visibility = Visibility.Collapsed;
        Grid.SetRow(_referencesPanel, 2);
        _layout.Children.Add(_referencesPanel);
    }

    private void ShowReferencesPanel(IReadOnlyList<RoslynScriptReferenceLocation> locations)
    {
        var sources = Pages.ToDictionary(page => page.FileName, page => page.Editor.ScriptText, StringComparer.OrdinalIgnoreCase);
        var rows = locations.Select(location => new ReferenceRow(location, sources.TryGetValue(location.FileName, out var source) ? source : string.Empty)).ToArray();
        _references.ItemsSource = rows;
        _referencesTitle.Text = $"查找所有引用 · {rows.Count(row => !row.Location.IsDefinition)} 处引用，{rows.Count(row => row.Location.IsDefinition)} 处定义";
        _referencesPanel.Visibility = Visibility.Visible;
        _splitter.Visibility = Visibility.Visible;
        var height = Math.Min(Math.Max(150, ActualHeight / 3), Math.Max(150, ActualHeight - 120));
        _layout.RowDefinitions[2].Height = new GridLength(height);
        if (rows.Length > 0) _references.SelectedIndex = 0;
    }

    private void NavigateToSelectedReference()
    {
        if (_references.SelectedItem is ReferenceRow row) NavigateToReference(row.Location);
    }

    private bool RestoreProjectHistory(Stack<ProjectHistoryEntry> source, Stack<ProjectHistoryEntry> destination)
    {
        if (!CanRestore(source)) return false;
        var entry = source.Pop();
        PushHistory(destination, new ProjectHistoryEntry(CreateProjectSnapshot(), ActiveFileName, ActiveEditor.CaretOffset, entry.Title, entry.Project.ComputeSourceRevision()));
        LoadProject(entry.Project, markSaved: false);
        SelectFile(entry.ActiveFileName);
        ActiveEditor.CaretOffset = Math.Min(entry.CaretPosition, ActiveEditor.TextLength);
        return true;
    }

    private bool CanRestore(Stack<ProjectHistoryEntry> stack) =>
        stack.Count > 0 && string.Equals(stack.Peek().ExpectedCurrentRevision, CreateProjectSnapshot().ComputeSourceRevision(), StringComparison.Ordinal);

    private static void PushHistory<T>(Stack<T> stack, T entry, int capacity = ProjectHistoryCapacity)
    {
        if (stack.Count >= capacity)
        {
            var keep = stack.Take(capacity - 1).Reverse().ToArray();
            stack.Clear();
            foreach (var item in keep) stack.Push(item);
        }
        stack.Push(entry);
    }

    private bool RestoreNavigation(Stack<NavigationLocation> source, Stack<NavigationLocation> destination)
    {
        if (source.Count == 0) return false;
        var current = CaptureNavigation();
        var target = source.Pop();
        if (current is not null) PushNavigation(destination, current);
        _navigatingHistory = true;
        try
        {
            if (!SelectFile(target.FileName)) return false;
            ActiveEditor.Select(Math.Min(target.Start, ActiveEditor.TextLength), Math.Min(target.Length, Math.Max(0, ActiveEditor.TextLength - target.Start)));
            ActiveEditor.Focus();
            return true;
        }
        finally
        {
            _navigatingHistory = false;
        }
    }

    private void RecordNavigationOrigin()
    {
        if (_navigatingHistory || CaptureNavigation() is not { } location) return;
        PushNavigation(_navigationBackward, location);
        _navigationForward.Clear();
    }

    private NavigationLocation? CaptureNavigation() => ActivePage is null
        ? null
        : new NavigationLocation(ActiveFileName, ActiveEditor.SelectionStart, Math.Max(1, ActiveEditor.SelectionLength));

    private static void PushNavigation(Stack<NavigationLocation> stack, NavigationLocation location)
    {
        if (stack.Count > 0 && stack.Peek() == location) return;
        PushHistory(stack, location, NavigationHistoryCapacity);
    }

    private void HandleProjectKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        e.Handled = (modifiers, key) switch
        {
            (ModifierKeys.Control | ModifierKeys.Alt, Key.Z) => UndoProjectEdit(),
            (ModifierKeys.Control | ModifierKeys.Alt, Key.Y) => RedoProjectEdit(),
            (ModifierKeys.Alt, Key.Left) => NavigateBackward(),
            (ModifierKeys.Alt, Key.Right) => NavigateForward(),
            (ModifierKeys.Control, Key.F4) => ActivePage is { } page && TryCloseFile(page.FileName),
            _ => e.Handled
        };
    }

    private void LoadProject(RoslynScriptProject project, bool markSaved = true)
    {
        var files = project.SourceFiles;
        if (files is null || files.Count == 0) throw new ArgumentException("A project needs at least one source file.", nameof(project));
        _loading = true;
        try
        {
            foreach (var page in Pages.ToArray()) RemovePage(page);
            foreach (var file in files)
            {
                var name = ValidateFileName(file.FileName);
                if (FindPage(name) is not null) throw new ArgumentException($"Duplicate script file name: {name}", nameof(project));
                _tabs.Items.Add(CreatePage(name, file.Source ?? string.Empty, markSaved));
            }
            _tabs.SelectedIndex = 0;
        }
        finally
        {
            _loading = false;
        }
        OnProjectChanged();
    }

    private FilePage CreatePage(string fileName, string source, bool markSaved)
    {
        var editor = new RoslynScriptEditorControl
        {
            ScriptService = ScriptService,
            ScriptEnvironment = ScriptEnvironment,
            AutoCompletionEnabled = false,
            LiveDiagnosticsEnabled = false,
            ShowToolbar = false,
            ScriptText = source,
            BreakpointFileName = fileName,
            ScriptId = _scriptId
        };
        CopyAppearance(editor);
        editor.ResetHistory();
        var page = new FilePage(fileName, editor, metadataModified: !markSaved, this);
        editor.TextChanged += (_, _) => OnProjectChanged();
        editor.ModifiedChanged += (_, _) => page.UpdateHeader();
        editor.UndoStateChanged += (_, _) => _toolbar.Refresh();
        editor.CharacterEntered += (_, character) => ScheduleCompletion(character);
        editor.CompletionRequested += (_, _) => _ = ShowProjectCompletionsAsync();
        editor.DefinitionRequested += (_, e) => _ = NavigateDefinitionAsync(page.FileName, e.Position);
        editor.RenameRequested += (_, e) => _ = PromptRenameAsync(page.FileName, e.Position);
        editor.FindReferencesRequested += (_, e) => _ = ShowReferencesAsync(page.FileName, e.Position);
        editor.CodeFixRequested += (_, e) => _ = ShowCodeFixesAsync(page.FileName, e.Position);
        editor.PreviewKeyDown += (_, e) => HandleProjectKey(e);
        return page;
    }

    private void EditReferences()
    {
        if (ScriptEditorDialogs.EditReferences(this, ScriptEnvironment.ReferencePaths) is not { } paths) return;
        ScriptEnvironment = ScriptEnvironment.WithReferencePaths(paths);
        ReferencePathsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CopyAppearance(RoslynScriptEditorControl editor)
    {
        if (ReadLocalValue(BackgroundProperty) != DependencyProperty.UnsetValue || Background is not null) editor.Background = Background;
        if (ReadLocalValue(ForegroundProperty) != DependencyProperty.UnsetValue) editor.Foreground = Foreground;
        if (ReadLocalValue(FontFamilyProperty) != DependencyProperty.UnsetValue) editor.FontFamily = FontFamily;
        if (ReadLocalValue(FontSizeProperty) != DependencyProperty.UnsetValue) editor.FontSize = FontSize;
    }

    private void RemovePage(FilePage page)
    {
        _tabs.Items.Remove(page);
        page.Editor.Dispose();
    }

    private void OnProjectChanged()
    {
        if (_loading) return;
        _completionCancellation?.Cancel();
        _diagnosticCancellation?.Cancel();
        _workspaceCancellation?.Cancel();
        _projectDiagnostics = Array.Empty<RoslynScriptDiagnostic>();
        ScheduleDiagnostics();
        ProjectChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleCompletion(char character)
    {
        if (!AutoCompletionEnabled || ActivePage is null) return;
        var editor = ActiveEditor;
        var prefix = editor.CaretOffset - RoslynScriptService.GetCompletionStart(editor.ScriptText, editor.CaretOffset);
        if (character == '.')
        {
            _completionTimer.Stop();
            _ = ShowProjectCompletionsAsync();
        }
        else if ((character == '_' || char.IsLetterOrDigit(character)) && prefix >= AutoCompletionMinimumPrefixLength)
        {
            _completionTimer.Stop();
            _completionTimer.Start();
        }
        else
        {
            _completionTimer.Stop();
            _completionCancellation?.Cancel();
        }
    }

    private async Task ShowProjectCompletionsAsync()
    {
        _completionTimer.Stop();
        if (ActivePage is null) return;
        var editor = ActiveEditor;
        var fileName = ActiveFileName;
        var project = CreateProjectSnapshot();
        var source = editor.ScriptText;
        var caret = editor.CaretOffset;
        _completionCancellation?.Cancel();
        _completionCancellation?.Dispose();
        var cancellation = _completionCancellation = new CancellationTokenSource();
        try
        {
            var provider = CompletionProvider;
            var items = provider is null
                ? await ScriptService.GetProjectCompletionsAsync(project, fileName, caret, ScriptEnvironment, cancellation.Token)
                : await provider.GetCompletionsAsync(project, fileName, caret, ScriptEnvironment, cancellation.Token);
            if (_disposed || cancellation.IsCancellationRequested || ActivePage?.Editor != editor || caret != editor.CaretOffset
                || !string.Equals(source, editor.ScriptText, StringComparison.Ordinal))
                return;
            editor.ShowCompletionItems(items);
        }
        catch (OperationCanceledException)
        {
            // 后续输入替代旧补全。
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Script project completion failed: {exception}");
        }
    }

    private async Task NavigateDefinitionAsync(string fileName, int position)
    {
        var definition = await ScriptService.GetProjectDefinitionAsync(CreateProjectSnapshot(), fileName, position, ScriptEnvironment);
        if (definition is null || _disposed || !definition.IsSource || definition.SourceName is null) return;
        RecordNavigationOrigin();
        if (!SelectFile(definition.SourceName)) return;
        ActiveEditor.Select(definition.Start, Math.Max(1, definition.Length));
        ActiveEditor.Focus();
    }

    private async Task PromptRenameAsync(string fileName, int position)
    {
        if (!EnsureEditingService()) return;
        var identifier = IdentifierAt(FindPage(fileName)?.Editor.ScriptText ?? string.Empty, position);
        if (identifier.Name.Length == 0) return;
        var newName = ScriptEditorDialogs.RequestNewName(this, identifier.Name.TrimStart('@'));
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName, identifier.Name, StringComparison.Ordinal)) return;
        var project = CreateProjectSnapshot();
        var signature = Signature(project);
        var cancellation = BeginWorkspaceOperation();
        try
        {
            var edit = await _projectEditingService!.RenameSymbolAsync(project, fileName, position, newName!, ScriptEnvironment, cancellation.Token);
            if (!CanApply(signature, cancellation)) return;
            if (edit is null)
            {
                ScriptEditorDialogs.Info(this, "当前位置没有可重命名的源码符号。", "重命名符号");
                return;
            }
            if (edit.HasConflicts && !ScriptEditorDialogs.Confirm(this, "新名称会产生名称或编译冲突。仍要重命名吗？", "重命名冲突")) return;
            if (!ScriptEditorDialogs.ConfirmEdit(this, edit, ScriptEditorPalette.From(Background, Foreground))) return;
            ApplyWorkspaceEdit(edit, allowConflicts: edit.HasConflicts);
            if (SelectFile(fileName)) ActiveEditor.Select(identifier.Start, newName!.Length);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            ShowWorkspaceError("重命名符号失败", exception);
        }
    }

    private async Task ShowReferencesAsync(string fileName, int position)
    {
        if (!EnsureEditingService()) return;
        var project = CreateProjectSnapshot();
        var signature = Signature(project);
        var cancellation = BeginWorkspaceOperation();
        try
        {
            var locations = await _projectEditingService!.FindReferencesAsync(project, fileName, position, ScriptEnvironment, cancellation.Token);
            if (!CanApply(signature, cancellation)) return;
            var args = new ScriptReferencesFoundEventArgs(locations);
            ReferencesFound?.Invoke(this, args);
            if (args.Handled) return;
            if (locations.Count == 0)
            {
                ScriptEditorDialogs.Info(this, "没有找到源码声明或引用。", "查找所有引用");
                return;
            }
            ShowReferencesPanel(locations);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            ShowWorkspaceError("查找引用失败", exception);
        }
    }

    private async Task ShowCodeFixesAsync(string fileName, int position)
    {
        if (!EnsureEditingService()) return;
        var project = CreateProjectSnapshot();
        var signature = Signature(project);
        var cancellation = BeginWorkspaceOperation();
        try
        {
            var diagnostic = FindDiagnostic(_projectDiagnostics, fileName, position);
            if (diagnostic is null)
                diagnostic = FindDiagnostic(await ScriptService.GetProjectDiagnosticsAsync(project, ScriptEnvironment, cancellation.Token), fileName, position);
            if (diagnostic is null || !CanApply(signature, cancellation))
            {
                ScriptEditorDialogs.Info(this, "光标位置没有可修复的项目诊断。", "代码修复");
                return;
            }
            var edits = await _projectEditingService!.GetCodeFixesAsync(project, fileName, diagnostic, ScriptEnvironment, cancellation.Token);
            if (!CanApply(signature, cancellation)) return;
            var selected = ScriptEditorDialogs.SelectEdit(this, edits);
            if (selected is null)
            {
                if (edits.Count == 0) ScriptEditorDialogs.Info(this, "该诊断没有可用的项目级语义修复。", "代码修复");
                return;
            }
            if (selected.HasConflicts && !ScriptEditorDialogs.Confirm(this, "该修复会产生新的编译冲突。仍要应用吗？", "代码修复冲突")) return;
            if (!ScriptEditorDialogs.ConfirmEdit(this, selected, ScriptEditorPalette.From(Background, Foreground))) return;
            ApplyWorkspaceEdit(selected, allowConflicts: selected.HasConflicts);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            ShowWorkspaceError("项目代码修复失败", exception);
        }
    }

    private void NavigateToReference(RoslynScriptReferenceLocation location)
    {
        RecordNavigationOrigin();
        if (!SelectFile(location.FileName)) return;
        ActiveEditor.Select(location.Start, Math.Max(1, location.Length));
        ActiveEditor.Focus();
    }

    private CancellationTokenSource BeginWorkspaceOperation()
    {
        _workspaceCancellation?.Cancel();
        _workspaceCancellation?.Dispose();
        return _workspaceCancellation = new CancellationTokenSource();
    }

    private bool CanApply(string signature, CancellationTokenSource cancellation) =>
        !_disposed && !cancellation.IsCancellationRequested && string.Equals(signature, Signature(CreateProjectSnapshot()), StringComparison.Ordinal);

    private bool EnsureEditingService()
    {
        if (_projectEditingService is not null) return true;
        ScriptEditorDialogs.Info(this, "高级项目编辑需要引用 ScriptEngine.Workspaces，并设置 ProjectEditingService。", "高级编辑不可用");
        return false;
    }

    private IRoslynScriptProjectEditingService RequireEditingService() =>
        _projectEditingService ?? throw new InvalidOperationException("Advanced project editing requires ScriptEngine.Workspaces and ProjectEditingService.");

    private static object? TryCreateOptionalWorkspaceService()
    {
        try
        {
            var type = Type.GetType("ScriptEngine.Workspaces.RoslynScriptWorkspaceService, ScriptEngine.Workspaces", throwOnError: false);
            return type is null ? null : Activator.CreateInstance(type);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Loading optional ScriptEngine.Workspaces failed: {exception}");
            return null;
        }
    }

    private static RoslynScriptDiagnostic? FindDiagnostic(IEnumerable<RoslynScriptDiagnostic> diagnostics, string fileName, int position) => diagnostics
        .Where(item => item.Origin == RoslynScriptDiagnosticOrigin.UserSource
                       && string.Equals(item.SourceName, fileName, StringComparison.OrdinalIgnoreCase)
                       && position >= item.Start && position <= item.Start + Math.Max(1, item.Length))
        .OrderByDescending(item => item.Severity)
        .ThenBy(item => item.Length)
        .FirstOrDefault();

    private static (string Name, int Start) IdentifierAt(string source, int position)
    {
        if (source.Length == 0) return (string.Empty, 0);
        var index = Math.Min(Math.Max(position, 0), source.Length - 1);
        if (!IsIdentifierCharacter(source[index]) && index > 0 && IsIdentifierCharacter(source[index - 1])) index--;
        if (!IsIdentifierCharacter(source[index])) return (string.Empty, index);
        var start = index;
        while (start > 0 && IsIdentifierCharacter(source[start - 1])) start--;
        if (start > 0 && source[start - 1] == '@') start--;
        var end = index + 1;
        while (end < source.Length && IsIdentifierCharacter(source[end])) end++;
        return (source.Substring(start, end - start), start);
    }

    private static bool IsIdentifierCharacter(char value) => value == '_' || char.IsLetterOrDigit(value);

    private void ShowWorkspaceError(string title, Exception exception)
    {
        Debug.WriteLine($"{title}: {exception}");
        if (!_disposed) ScriptEditorDialogs.Error(this, exception.Message, title);
    }

    private RoslynScriptProject CreateProjectSnapshot() => new()
    {
        SourceFiles = Pages.Select(page => new RoslynScriptSourceFile(page.FileName, page.Editor.ScriptText)).ToArray()
    };

    private FilePage? FindPage(string fileName) =>
        Pages.FirstOrDefault(page => string.Equals(page.FileName, fileName, StringComparison.OrdinalIgnoreCase));

    private static string ValidateFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("Script file name must not be empty.", nameof(fileName));
        var normalized = fileName.Trim().Replace('\\', '/');
        if (System.IO.Path.IsPathRooted(normalized) || normalized.Split('/').Any(part => part == "..")
            || !normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Invalid script file name: {fileName}", nameof(fileName));
        return normalized;
    }

    private static string Signature(RoslynScriptProject project) =>
        string.Join("\n", project.SourceFiles.Select(file => file.FileName + "\0" + file.Source.Length + "\0" + file.Source));

    /// <summary>一个文件标签：标题显示文件名、修改星号、错误数和关闭按钮。</summary>
    private sealed class FilePage : TabItem
    {
        private readonly TextBlock _title = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _errors = new() { Margin = new Thickness(6, 0, 0, 0), Foreground = Brushes.IndianRed, VerticalAlignment = VerticalAlignment.Center };

        public FilePage(string fileName, RoslynScriptEditorControl editor, bool metadataModified, RoslynScriptProjectEditorControl owner)
        {
            FileName = fileName;
            Editor = editor;
            MetadataModified = metadataModified;
            Content = editor;
            var close = new Button
            {
                Content = "✕",
                FontSize = 10,
                Padding = new Thickness(3, 0, 3, 0),
                Margin = new Thickness(8, 0, 0, 0),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Focusable = false,
                ToolTip = "关闭文件（Ctrl+F4）"
            };
            close.SetBinding(ForegroundProperty, new Binding(nameof(Foreground)) { Source = this });
            close.Click += (_, _) => owner.TryCloseFile(FileName);
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(_title);
            header.Children.Add(_errors);
            header.Children.Add(close);
            Header = header;
            var menu = new ContextMenu();
            menu.Opened += (_, _) =>
            {
                menu.Items.Clear();
                menu.Items.Add(Item("关闭文件", owner._tabs.Items.Count > 1, () => owner.TryCloseFile(FileName)));
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("撤销项目修改（Ctrl+Alt+Z）", owner.CanUndoProjectEdit, () => owner.UndoProjectEdit()));
                menu.Items.Add(Item("重做项目修改（Ctrl+Alt+Y）", owner.CanRedoProjectEdit, () => owner.RedoProjectEdit()));
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("标记全部已保存", owner.ModifiedFileNames.Count > 0, owner.MarkProjectSaved));
            };
            menu.Items.Add(new MenuItem());
            header.ContextMenu = menu;
            UpdateHeader();
        }

        public string FileName { get; set; }
        public RoslynScriptEditorControl Editor { get; }
        public bool MetadataModified { get; set; }
        public int ErrorCount { get; set; }
        public bool IsModified => Editor.IsModified || MetadataModified;

        public void UpdateHeader()
        {
            _title.Text = IsModified ? FileName + " *" : FileName;
            _errors.Text = ErrorCount > 0 ? "● " + ErrorCount : string.Empty;
            _errors.Visibility = ErrorCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static MenuItem Item(string header, bool enabled, Action click)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => click();
            return item;
        }
    }

    /// <summary>引用结果行（绑定用）。</summary>
    public sealed class ReferenceRow
    {
        public ReferenceRow(RoslynScriptReferenceLocation location, string source)
        {
            Location = location;
            var start = Math.Min(Math.Max(0, location.Start), source.Length);
            var lineStart = source.LastIndexOf('\n', Math.Max(0, start - 1)) + 1;
            if (start == 0) lineStart = 0;
            var lineEnd = source.IndexOf('\n', start);
            Preview = source.Substring(lineStart, (lineEnd < 0 ? source.Length : lineEnd) - lineStart).Trim();
        }

        public RoslynScriptReferenceLocation Location { get; }
        public string Kind => Location.IsDefinition ? "定义" : "引用";
        public string FileName => Location.FileName;
        public int Line => Location.Line;
        public int Column => Location.Column;
        public string Preview { get; }
    }

    private sealed record ProjectHistoryEntry(RoslynScriptProject Project, string ActiveFileName, int CaretPosition, string Title, string ExpectedCurrentRevision);

    private sealed record NavigationLocation(string FileName, int Start, int Length);
}
