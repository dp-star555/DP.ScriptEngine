using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ScriptEngine.Language;

namespace ScriptEngine.Wpf;

/// <summary>
/// 代码补全弹层：左侧带类别图标的候选列表（模糊过滤、最近使用优先），右侧显示签名和文档。
/// 弹层不获取焦点，按键由编辑器转交给 <see cref="HandleKey"/>。
/// </summary>
internal sealed class ScriptCompletionPopup
{
    private const int RecentCapacity = 128;
    private readonly Popup _popup;
    private readonly Border _frame;
    private readonly ListBox _list;
    private readonly Border _detailsFrame;
    private readonly TextBlock _detailsTitle = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detailsKind = new() { Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detailsBody = new() { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<string, long> _recent = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<RoslynScriptCompletionItem> _source = Array.Empty<RoslynScriptCompletionItem>();
    private long _sequence;
    private ScriptEditorPalette _palette = ScriptEditorPalette.From(null, null);

    public ScriptCompletionPopup()
    {
        _list = new ListBox
        {
            Focusable = false,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            ItemTemplate = CreateTemplate(),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        var itemStyle = new Style(typeof(ListBoxItem));
        itemStyle.Setters.Add(new Setter(UIElement.FocusableProperty, false));
        itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6, 2, 8, 2)));
        _list.ItemContainerStyle = itemStyle;
        _list.SelectionChanged += (_, _) =>
        {
            ShowDetails();
            if (_list.SelectedItem is not null) _list.ScrollIntoView(_list.SelectedItem);
        };
        _list.MouseDoubleClick += (_, e) =>
        {
            if (_list.SelectedItem is null) return;
            TryAcceptSelection();
            e.Handled = true;
        };

        var details = new StackPanel();
        details.Children.Add(_detailsTitle);
        details.Children.Add(_detailsKind);
        details.Children.Add(_detailsBody);
        _detailsFrame = new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            Child = new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false }
        };
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(61, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(39, GridUnitType.Star) });
        layout.Children.Add(_list);
        Grid.SetColumn(_detailsFrame, 1);
        layout.Children.Add(_detailsFrame);
        _frame = new Border
        {
            Width = 620,
            Height = 260,
            BorderThickness = new Thickness(1),
            Child = layout,
            SnapsToDevicePixels = true
        };
        _popup = new Popup
        {
            Child = _frame,
            StaysOpen = true,
            AllowsTransparency = false,
            Placement = PlacementMode.Bottom,
            Focusable = false
        };
    }

    public event EventHandler<RoslynScriptCompletionItem>? ItemAccepted;

    public bool IsOpen => _popup.IsOpen;

    public int ItemCount => _list.Items.Count;

    public RoslynScriptCompletionItem? SelectedItem => (_list.SelectedItem as CompletionRow)?.Item;

    public void Open(UIElement target, Rect caret, IEnumerable<RoslynScriptCompletionItem> items, string filter, ScriptEditorPalette palette)
    {
        _source = items.ToArray();
        ApplyPalette(palette);
        SetItems(filter);
        if (_list.Items.Count == 0)
        {
            Dismiss();
            return;
        }
        _popup.PlacementTarget = target;
        _popup.PlacementRectangle = caret;
        if (_popup.IsOpen)
        {
            // 触发重新定位：同一弹层继续跟随光标。
            _popup.HorizontalOffset += 0.01;
            _popup.HorizontalOffset = 0;
        }
        else _popup.IsOpen = true;
    }

    public void UpdateFilter(string filter)
    {
        if (!_popup.IsOpen) return;
        SetItems(filter);
        if (_list.Items.Count == 0) Dismiss();
    }

    public bool HandleKey(Key key)
    {
        if (!_popup.IsOpen) return false;
        switch (key)
        {
            case Key.Up: Move(-1); return true;
            case Key.Down: Move(1); return true;
            case Key.PageUp: Move(-8); return true;
            case Key.PageDown: Move(8); return true;
            case Key.Home: Select(0); return true;
            case Key.End: Select(_list.Items.Count - 1); return true;
            case Key.Enter:
            case Key.Tab:
                TryAcceptSelection();
                return true;
            case Key.Escape:
                Dismiss();
                return true;
            default:
                return false;
        }
    }

    public void Dismiss()
    {
        _source = Array.Empty<RoslynScriptCompletionItem>();
        _list.ItemsSource = null;
        _popup.IsOpen = false;
    }

    public bool TryAcceptSelection()
    {
        var item = SelectedItem;
        if (item is null) return false;
        _recent[Identity(item)] = ++_sequence;
        if (_recent.Count > RecentCapacity)
            foreach (var key in _recent.OrderBy(entry => entry.Value).Take(_recent.Count - RecentCapacity).Select(entry => entry.Key).ToArray())
                _recent.Remove(key);
        Dismiss();
        ItemAccepted?.Invoke(this, item);
        return true;
    }

    private void SetItems(string filter)
    {
        var rows = _source
            .Select(item => (Item: item,
                Score: RoslynScriptCompletionMatcher.GetScore(item.FilterText ?? item.DisplayText, filter),
                Recent: _recent.TryGetValue(Identity(item), out var sequence) ? sequence : 0))
            .Where(entry => entry.Score < int.MaxValue)
            .OrderBy(entry => entry.Score)
            .ThenByDescending(entry => entry.Item.MatchPriority)
            .ThenByDescending(entry => entry.Recent)
            .ThenBy(entry => entry.Item.SortText ?? entry.Item.DisplayText, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Item.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new CompletionRow(entry.Item))
            .ToArray();
        _list.ItemsSource = rows;
        _list.SelectedIndex = rows.Length > 0 ? 0 : -1;
        ShowDetails();
    }

    private void Move(int delta) => Select(Math.Max(0, Math.Min(_list.Items.Count - 1, Math.Max(0, _list.SelectedIndex) + delta)));

    private void Select(int index)
    {
        if (_list.Items.Count == 0) return;
        _list.SelectedIndex = index;
    }

    private void ShowDetails()
    {
        var item = SelectedItem;
        _detailsTitle.Text = item?.DisplayText ?? string.Empty;
        _detailsKind.Text = item is null ? string.Empty : string.IsNullOrWhiteSpace(item.InlineDescription) ? CategoryName(item.Kind) : item.InlineDescription;
        _detailsBody.Text = item?.Description ?? string.Empty;
        _detailsBody.Visibility = string.IsNullOrWhiteSpace(_detailsBody.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyPalette(ScriptEditorPalette palette)
    {
        _palette = palette;
        _frame.Background = palette.PopupBackground;
        _frame.BorderBrush = palette.PopupBorder;
        _list.Foreground = palette.ForegroundBrush;
        _detailsFrame.Background = palette.PopupAltBackground;
        _detailsTitle.Foreground = palette.ForegroundBrush;
        _detailsKind.Foreground = palette.Muted;
        _detailsBody.Foreground = palette.ForegroundBrush;
        _list.Resources[SystemColors.HighlightBrushKey] = palette.Selection;
        _list.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = palette.Selection;
        _list.Resources[SystemColors.HighlightTextBrushKey] = palette.ForegroundBrush;
        _list.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = palette.ForegroundBrush;
    }

    private static DataTemplate CreateTemplate()
    {
        var root = new FrameworkElementFactory(typeof(DockPanel));
        root.SetValue(DockPanel.LastChildFillProperty, true);

        var glyph = new FrameworkElementFactory(typeof(Border));
        glyph.SetValue(DockPanel.DockProperty, Dock.Left);
        glyph.SetValue(FrameworkElement.WidthProperty, 15.0);
        glyph.SetValue(FrameworkElement.HeightProperty, 15.0);
        glyph.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        glyph.SetBinding(Border.BackgroundProperty, new Binding(nameof(CompletionRow.GlyphBrush)));
        glyph.SetBinding(Border.CornerRadiusProperty, new Binding(nameof(CompletionRow.GlyphRadius)));
        var glyphText = new FrameworkElementFactory(typeof(TextBlock));
        glyphText.SetBinding(TextBlock.TextProperty, new Binding(nameof(CompletionRow.Glyph)));
        glyphText.SetValue(TextBlock.ForegroundProperty, Brushes.White);
        glyphText.SetValue(TextBlock.FontSizeProperty, 9.5);
        glyphText.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        glyphText.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        glyphText.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        glyph.AppendChild(glyphText);
        root.AppendChild(glyph);

        var category = new FrameworkElementFactory(typeof(TextBlock));
        category.SetValue(DockPanel.DockProperty, Dock.Right);
        category.SetValue(UIElement.OpacityProperty, 0.62);
        category.SetValue(FrameworkElement.MarginProperty, new Thickness(12, 0, 0, 0));
        category.SetValue(FrameworkElement.MaxWidthProperty, 150.0);
        category.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        category.SetBinding(TextBlock.TextProperty, new Binding(nameof(CompletionRow.Category)));
        root.AppendChild(category);

        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(CompletionRow.DisplayText)));
        name.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(CompletionRow.ToolTip)));
        root.AppendChild(name);
        return new DataTemplate { VisualTree = root };
    }

    internal static string CategoryName(RoslynScriptCompletionKind kind) => kind switch
    {
        RoslynScriptCompletionKind.Class or RoslynScriptCompletionKind.Type => "类",
        RoslynScriptCompletionKind.Interface => "接口",
        RoslynScriptCompletionKind.Struct => "结构",
        RoslynScriptCompletionKind.Enum => "枚举",
        RoslynScriptCompletionKind.Delegate => "委托",
        RoslynScriptCompletionKind.Method => "方法",
        RoslynScriptCompletionKind.Property => "属性",
        RoslynScriptCompletionKind.Field => "字段",
        RoslynScriptCompletionKind.Constant => "常量",
        RoslynScriptCompletionKind.Event => "事件",
        RoslynScriptCompletionKind.Namespace => "命名空间",
        RoslynScriptCompletionKind.Variable => "变量",
        RoslynScriptCompletionKind.Keyword => "关键字",
        RoslynScriptCompletionKind.Snippet => "代码片段",
        RoslynScriptCompletionKind.HostContext => "宿主上下文",
        _ => string.Empty
    };

    private static string Identity(RoslynScriptCompletionItem item) => item.Kind + "\0" + item.DisplayText + "\0" + item.InsertionText;

    /// <summary>列表行（绑定用，必须是公共属性）。</summary>
    public sealed class CompletionRow
    {
        private static readonly Dictionary<RoslynScriptCompletionKind, Brush> GlyphBrushes = new();

        public CompletionRow(RoslynScriptCompletionItem item)
        {
            Item = item;
            var (color, glyph, round) = item.Kind switch
            {
                RoslynScriptCompletionKind.Method => (Color.FromRgb(138, 105, 190), "M", true),
                RoslynScriptCompletionKind.Property => (Color.FromRgb(49, 132, 191), "P", false),
                RoslynScriptCompletionKind.Field => (Color.FromRgb(49, 132, 191), "F", false),
                RoslynScriptCompletionKind.Constant => (Color.FromRgb(75, 145, 190), "C", false),
                RoslynScriptCompletionKind.Class or RoslynScriptCompletionKind.Type => (Color.FromRgb(40, 155, 145), "C", false),
                RoslynScriptCompletionKind.Interface => (Color.FromRgb(45, 145, 165), "I", false),
                RoslynScriptCompletionKind.Struct => (Color.FromRgb(55, 135, 180), "S", false),
                RoslynScriptCompletionKind.Enum => (Color.FromRgb(196, 127, 55), "E", false),
                RoslynScriptCompletionKind.Delegate => (Color.FromRgb(155, 105, 175), "D", false),
                RoslynScriptCompletionKind.Event => (Color.FromRgb(196, 127, 55), "E", true),
                RoslynScriptCompletionKind.Namespace => (Color.FromRgb(175, 145, 55), "N", false),
                RoslynScriptCompletionKind.Variable => (Color.FromRgb(90, 145, 185), "V", true),
                RoslynScriptCompletionKind.Keyword => (Color.FromRgb(160, 100, 165), "K", false),
                RoslynScriptCompletionKind.Snippet => (Color.FromRgb(185, 105, 70), "S", false),
                RoslynScriptCompletionKind.HostContext => (Color.FromRgb(40, 145, 175), "H", true),
                _ => (Color.FromRgb(110, 125, 145), "·", true)
            };
            Glyph = glyph;
            GlyphRadius = new CornerRadius(round ? 7.5 : 2);
            lock (GlyphBrushes)
            {
                if (!GlyphBrushes.TryGetValue(item.Kind, out var brush))
                {
                    brush = new SolidColorBrush(color);
                    brush.Freeze();
                    GlyphBrushes[item.Kind] = brush;
                }
                GlyphBrush = brush;
            }
        }

        public RoslynScriptCompletionItem Item { get; }
        public string DisplayText => Item.DisplayText;
        public string Category => string.IsNullOrWhiteSpace(Item.InlineDescription) ? CategoryName(Item.Kind) : Item.InlineDescription!;
        public string? ToolTip => string.IsNullOrWhiteSpace(Item.Description) ? null : Item.Description;
        public string Glyph { get; }
        public Brush GlyphBrush { get; }
        public CornerRadius GlyphRadius { get; }
    }
}

/// <summary>签名帮助 / 快速信息 / 诊断提示的小浮层。</summary>
internal sealed class ScriptCallTip
{
    private readonly Popup _popup;
    private readonly Border _frame;
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 640 };

    public ScriptCallTip()
    {
        _frame = new Border { BorderThickness = new Thickness(1), Padding = new Thickness(8, 5, 8, 5), Child = _text };
        _popup = new Popup { Child = _frame, StaysOpen = true, Placement = PlacementMode.Bottom, Focusable = false };
    }

    public CallTipPurpose Purpose { get; private set; }

    public bool IsOpen => _popup.IsOpen;

    /// <summary>显示提示；<paramref name="highlight"/> 是要加粗的子串（签名中的当前参数）。</summary>
    public void Show(UIElement target, Rect anchor, string text, CallTipPurpose purpose, ScriptEditorPalette palette, string? highlight = null)
    {
        _frame.Background = palette.PopupBackground;
        _frame.BorderBrush = palette.PopupBorder;
        _text.Foreground = palette.ForegroundBrush;
        _text.Inlines.Clear();
        var lines = text.Replace("\r", string.Empty).Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            if (index > 0) _text.Inlines.Add(new LineBreak());
            var line = lines[index];
            var start = highlight is { Length: > 0 } && index == 0 ? line.IndexOf(highlight, StringComparison.Ordinal) : -1;
            if (start < 0)
            {
                _text.Inlines.Add(new Run(line) { Foreground = index == 0 ? palette.ForegroundBrush : palette.Muted });
                continue;
            }
            _text.Inlines.Add(new Run(line.Substring(0, start)));
            _text.Inlines.Add(new Run(highlight) { FontWeight = FontWeights.Bold, Foreground = palette.Accent });
            _text.Inlines.Add(new Run(line.Substring(start + highlight!.Length)));
        }
        Purpose = purpose;
        _popup.PlacementTarget = target;
        _popup.PlacementRectangle = anchor;
        _popup.IsOpen = false;
        _popup.IsOpen = true;
    }

    public void Hide()
    {
        _popup.IsOpen = false;
        Purpose = CallTipPurpose.None;
    }
}

internal enum CallTipPurpose
{
    None,
    Signature,
    Hover
}
