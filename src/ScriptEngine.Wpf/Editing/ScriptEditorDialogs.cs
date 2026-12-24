using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ScriptEngine.Workspaces;

namespace ScriptEngine.Wpf;

/// <summary>脚本编辑器用的小对话框。外观跟随所属窗口（背景、前景、字体和资源）。</summary>
internal static class ScriptEditorDialogs
{
    /// <summary>创建跟随所属窗口外观的对话框。</summary>
    public static Window Create(DependencyObject? owner, string title, double width, double height, bool resizable = false)
    {
        var window = new Window
        {
            Title = title,
            Width = width,
            Height = height,
            ResizeMode = resizable ? ResizeMode.CanResizeWithGrip : ResizeMode.NoResize
        };
        Apply(window, owner);
        return window;
    }

    /// <summary>让窗口跟随所属窗口：所有权、居中、背景、前景、字体和资源。</summary>
    public static void Apply(Window window, DependencyObject? owner)
    {
        window.ShowInTaskbar = false;
        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var ownerWindow = OwnerOf(owner);
        if (ownerWindow is null) return;
        if (new WindowInteropHelper(ownerWindow).Handle != IntPtr.Zero)
        {
            window.Owner = ownerWindow;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        window.Resources.MergedDictionaries.Add(ownerWindow.Resources);
        window.Background = ownerWindow.Background;
        window.Foreground = ownerWindow.Foreground;
        window.FontFamily = ownerWindow.FontFamily;
        window.FontSize = ownerWindow.FontSize;
    }

    public static Window? OwnerOf(DependencyObject? owner) => owner as Window ?? (owner is null ? null : Window.GetWindow(owner));

    public static Button Button(string text, bool isDefault = false, bool isCancel = false) => new()
    {
        Content = text,
        MinWidth = 80,
        Padding = new Thickness(12, 4, 12, 4),
        Margin = new Thickness(8, 0, 0, 0),
        IsDefault = isDefault,
        IsCancel = isCancel
    };

    public static FrameworkElement Footer(params UIElement[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var button in buttons) panel.Children.Add(button);
        DockPanel.SetDock(panel, Dock.Bottom);
        return panel;
    }

    public static void Info(DependencyObject? owner, string message, string title) => Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    public static bool Confirm(DependencyObject? owner, string message, string title) =>
        Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    public static void Error(DependencyObject? owner, string message, string title) => Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Error);

    private static MessageBoxResult Show(DependencyObject? owner, string message, string title, MessageBoxButton buttons, MessageBoxImage image) =>
        OwnerOf(owner) is { } window
            ? MessageBox.Show(window, message, title, buttons, image)
            : MessageBox.Show(message, title, buttons, image);

    /// <summary>管理 DLL 引用；没有所属窗口、取消或没有变化时返回 null。</summary>
    public static IReadOnlyList<string>? EditReferences(DependencyObject? owner, IReadOnlyList<string> paths)
    {
        if (OwnerOf(owner) is not { } ownerWindow) return null;
        var window = new RoslynScriptReferenceManagerWindow(ownerWindow, paths);
        return window.ShowDialog() == true && !window.ReferencePaths.SequenceEqual(paths, StringComparer.OrdinalIgnoreCase) ? window.ReferencePaths : null;
    }

    /// <summary>输入新符号名；取消返回 null。</summary>
    public static string? RequestNewName(DependencyObject? owner, string currentName)
    {
        var window = Create(owner, "重命名符号", 420, double.NaN);
        window.SizeToContent = SizeToContent.Height;
        var input = new TextBox { Text = currentName, Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(4, 3, 4, 3) };
        var ok = Button("确定", isDefault: true);
        var cancel = Button("取消", isCancel: true);
        ok.Click += (_, _) => window.DialogResult = true;
        var body = new DockPanel { Margin = new Thickness(16) };
        body.Children.Add(Footer(ok, cancel));
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "新名称" });
        stack.Children.Add(input);
        body.Children.Add(stack);
        window.Content = body;
        window.Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
        return window.ShowDialog() == true ? input.Text.Trim() : null;
    }

    /// <summary>从多个项目级修复中选一个；只有一个时直接返回。</summary>
    public static RoslynScriptWorkspaceEdit? SelectEdit(DependencyObject? owner, IReadOnlyList<RoslynScriptWorkspaceEdit> edits)
    {
        if (edits.Count == 0) return null;
        if (edits.Count == 1) return edits[0];
        var window = Create(owner, "选择代码修复", 560, 340, resizable: true);
        var list = new ListBox { BorderThickness = new Thickness(1) };
        foreach (var edit in edits)
        {
            var row = new StackPanel { Margin = new Thickness(2, 3, 2, 3) };
            row.Children.Add(new TextBlock { Text = edit.Title + (edit.HasConflicts ? "（有冲突）" : string.Empty) });
            row.Children.Add(new TextBlock { Text = string.Join("、", edit.ChangedFiles), Opacity = 0.65, FontSize = Math.Max(10, window.FontSize - 1) });
            list.Items.Add(row);
        }
        list.SelectedIndex = 0;
        var apply = Button("应用", isDefault: true);
        var cancel = Button("取消", isCancel: true);
        apply.Click += (_, _) => window.DialogResult = list.SelectedIndex >= 0;
        list.MouseDoubleClick += (_, _) =>
        {
            if (list.SelectedIndex >= 0) window.DialogResult = true;
        };
        var body = new DockPanel { Margin = new Thickness(16) };
        body.Children.Add(Footer(apply, cancel));
        body.Children.Add(list);
        window.Content = body;
        return window.ShowDialog() == true ? edits[list.SelectedIndex] : null;
    }

    /// <summary>预览项目级修改（每个文件修改前 / 修改后对照），确认后返回 true。</summary>
    public static bool ConfirmEdit(DependencyObject? owner, RoslynScriptWorkspaceEdit edit, ScriptEditorPalette palette)
    {
        if (edit is null) throw new ArgumentNullException(nameof(edit));
        var changes = edit.FileChanges ?? Array.Empty<RoslynScriptWorkspaceFileChange>();
        if (changes.Count == 0) return true;
        var window = Create(owner, "预览项目修改 - " + edit.Title, 1000, 640, resizable: true);
        var files = new ListBox { Width = 200, Margin = new Thickness(0, 0, 10, 0) };
        foreach (var change in changes) files.Items.Add(change.FileName);
        var before = PreviewEditor(palette);
        var after = PreviewEditor(palette);
        var comparison = new Grid();
        comparison.ColumnDefinitions.Add(new ColumnDefinition());
        comparison.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        comparison.ColumnDefinitions.Add(new ColumnDefinition());
        comparison.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        comparison.RowDefinitions.Add(new RowDefinition());
        AddCell(comparison, new TextBlock { Text = "修改前", Margin = new Thickness(0, 0, 0, 4) }, 0, 0);
        AddCell(comparison, new TextBlock { Text = "修改后", Margin = new Thickness(0, 0, 0, 4) }, 0, 2);
        AddCell(comparison, before, 1, 0);
        AddCell(comparison, after, 1, 2);
        files.SelectionChanged += (_, _) =>
        {
            if (files.SelectedIndex < 0) return;
            var change = changes[files.SelectedIndex];
            before.Text = change.OriginalSource;
            after.Text = change.ChangedSource;
            Reveal(before, change.Start, change.OriginalLength);
            Reveal(after, change.Start, change.NewText.Length);
        };
        var apply = Button($"应用 {changes.Count} 个文件", isDefault: true);
        var cancel = Button("取消", isCancel: true);
        apply.Click += (_, _) => window.DialogResult = true;
        var body = new DockPanel { Margin = new Thickness(16) };
        body.Children.Add(Footer(apply, cancel));
        DockPanel.SetDock(files, Dock.Left);
        body.Children.Add(files);
        body.Children.Add(comparison);
        window.Content = body;
        files.SelectedIndex = 0;
        return window.ShowDialog() == true;
    }

    /// <summary>跳转到行；返回从 1 开始的行号。</summary>
    public static int? AskLine(DependencyObject? owner, int currentLine, int lineCount)
    {
        var window = Create(owner, "跳转到行", 340, double.NaN);
        window.SizeToContent = SizeToContent.Height;
        var input = new TextBox { Text = currentLine.ToString(CultureInfo.InvariantCulture), Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(4, 3, 4, 3) };
        var error = new TextBlock { Foreground = Brushes.IndianRed, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        var ok = Button("跳转", isDefault: true);
        var cancel = Button("取消", isCancel: true);
        int result = 0;
        ok.Click += (_, _) =>
        {
            if (int.TryParse(input.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result) && result >= 1 && result <= lineCount)
            {
                window.DialogResult = true;
                return;
            }
            error.Text = $"请输入 1 到 {lineCount} 之间的行号。";
            error.Visibility = Visibility.Visible;
            input.SelectAll();
        };
        var body = new DockPanel { Margin = new Thickness(16) };
        body.Children.Add(Footer(ok, cancel));
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = $"行号（1 - {lineCount}）" });
        stack.Children.Add(input);
        stack.Children.Add(error);
        body.Children.Add(stack);
        window.Content = body;
        window.Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
        return window.ShowDialog() == true ? result : null;
    }

    private static TextEditor PreviewEditor(ScriptEditorPalette palette) => new()
    {
        IsReadOnly = true,
        ShowLineNumbers = true,
        FontFamily = new FontFamily("Consolas"),
        FontSize = 13,
        Background = palette.BackgroundBrush,
        Foreground = palette.ForegroundBrush,
        LineNumbersForeground = palette.LineNumber,
        BorderBrush = palette.PopupBorder,
        BorderThickness = new Thickness(1),
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private static void Reveal(TextEditor editor, int start, int length)
    {
        var offset = Math.Max(0, Math.Min(editor.Document.TextLength, start));
        editor.Select(offset, Math.Max(0, Math.Min(length, editor.Document.TextLength - offset)));
        var line = editor.Document.GetLineByOffset(offset).LineNumber;
        editor.Dispatcher.BeginInvoke(new Action(() => editor.ScrollTo(line, 0)), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static void AddCell(Grid grid, UIElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }
}
