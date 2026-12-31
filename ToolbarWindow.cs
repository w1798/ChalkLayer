using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ChalkLayer;

/// <summary>
/// Floating toolbar (compact strip).
/// Collapsed it is a small draggable circle showing the current mode.
/// Expanded it is a narrow vertical strip (~78px) with only the everyday
/// tools; less-used groups （圖形／顏色／粗細／更多） open a small submenu
/// beside the strip when tapped, instead of one big panel covering the
/// e-book. The strip stays above the overlay at all times (see
/// BringToFront) so every button remains clickable while writing.
/// </summary>
public sealed class ToolbarWindow : Window
{
    private enum SubmenuKind { None, Shapes, Colors, Widths, More, Selection, Eraser, Pages }

    private readonly Controller _c;
    private readonly Dictionary<int, System.Windows.Media.Imaging.BitmapSource> _snapshots = new();

    private void CaptureSnapshot(int pageIndex)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int w = (int)(SystemParameters.PrimaryScreenWidth * dpi.DpiScaleX);
            int h = (int)(SystemParameters.PrimaryScreenHeight * dpi.DpiScaleY);
            var shot = Native.CapturePrimaryScreen(w, h);
            if (shot != null) _snapshots[pageIndex] = shot;
        }
        catch { /* snapshot is best-effort */ }
    }
    private readonly Border _circle;
    private readonly TextBlock _circleLabel;
    private readonly Grid _expandedRoot;
    private readonly Border _strip;
    private readonly Border _submenuPanel;
    private readonly StackPanel _submenuContent;
    private readonly TextBlock _submenuTitle;
    private readonly Button _modeButton;
    private readonly Button _shapeButton;
    private readonly Button _colorButton;
    private readonly Button _widthButton;
    private readonly Button _moreButton;
    private readonly TextBlock _pageLabel;
    private readonly Dictionary<ToolKind, Button> _toolButtons = new();
    private readonly Dictionary<string, Button> _colorButtons = new();
    private readonly Dictionary<double, Button> _widthButtons = new();
    private readonly List<(Slider Slider, TextBlock Value)> _widthSliders = new();
    private bool _syncingWidthSliders;
    private readonly Dictionary<int, Button> _dashButtons = new();
    private Button? _prevPageButton;
    private StackPanel _stripStack = null!;
    private readonly List<(string Key, UIElement Row)> _stripRows = new();
    private static long _suppressClickUntil;
    private TextBlock? _tableRowsLabel;
    private TextBlock? _tableColsLabel;
    private Button? _hideButton;
    private Button? _operateInkButton;
    private Button? _blackboardColorButton;
    private Button? _eraserButton;
    private Button? _pasteButton;
    private Button? _blackboardButton;
    private Button? _smoothingButton;
    private bool _expanded;
    private SubmenuKind _submenu = SubmenuKind.None;
    private bool _submenuOnLeft = true;

    private const double StripWidth = 78;
    private const double SubmenuWidth = 244;
    private const double SubmenuGap = 4;
    private const double CircleSize = 56;

    private const int HotKeyToggleMode = 1;
    private const int HotKeyExit = 2;
    private const int HotKeyOpenPanel = 3;

    public ToolbarWindow(Controller controller)
    {
        _c = controller;
        _c.BeforePageChange += () => CaptureSnapshot(_c.PageIndex);
        Title = Lang.T("圖層筆工具列", "ChalkLayer toolbar");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        // Panel taps should register at once, not after gesture recognition.
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);

        // The collapsed circle is a plain Border, not a Button: Button's own
        // capture/pressed handling interfered with tap/drag detection.
        _circleLabel = new TextBlock
        {
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            FontSize = 12,
            LineHeight = 15,
            IsHitTestVisible = false,
        };
        _circle = new Border
        {
            Width = CircleSize,
            Height = CircleSize,
            CornerRadius = new CornerRadius(CircleSize / 2),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(3),
            Cursor = Cursors.Hand,
            Child = _circleLabel,
        };
        EnableDrag(_circle, onTap: () => SetExpanded(true));

        // ---- Main strip: everyday tools only ----
        _modeButton = StripButton("🖱", "", () =>
        {
            CloseSubmenu();
            _c.SetWriteMode(!_c.WriteMode);
        }, height: 40);
        _shapeButton = StripButton("◯", "", () => ToggleSubmenu(SubmenuKind.Shapes), tooltip: Lang.T("圖形", "Shapes"), iconSize: 24,
            iconColor: "#546E7A");
        _colorButton = StripButton("🎨", "", () => ToggleSubmenu(SubmenuKind.Colors), tooltip: Lang.T("顏色", "Colors"));
        // Plain template: the default button template paints hover/pressed
        // light blue over Background, and after a touch tap the promoted
        // mouse stays hovering, so the chosen color sometimes never showed.
        _colorButton.Template = new ControlTemplate(typeof(Button))
        {
            VisualTree = BuildColorButtonTree(),
        };
        _widthButton = StripButton("━", "", () => ToggleSubmenu(SubmenuKind.Widths), height: 44);
        _moreButton = StripButton("●●●", "", () => ToggleSubmenu(SubmenuKind.More), tooltip: Lang.T("更多", "More"), iconSize: 11);

        _pageLabel = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        };

        // Strip order set by the user 2026-12-29: page controls first,
        // then mode and writing tools, More/Hide at the bottom.
        _eraserButton = StripButton("🧽", "", () =>
        {
            // Tapping eraser activates it right away with the last chosen
            // kind (default precise); the submenu is only for switching kind,
            // ignoring it still leaves the eraser active, not the pen.
            _c.SetEraserMode(_c.EraserMode);
            ToggleSubmenu(SubmenuKind.Eraser);
        }, height: 44, iconColor: "#F9A825", tooltip: Lang.T("橡皮擦", "Eraser"));
        _toolButtons[ToolKind.Eraser] = _eraserButton;
        var lassoButton = StripButton("⬚", "", () =>
        {
            // Already lassoing with a selection: reopen the selection actions.
            if (_c.Tool == ToolKind.Lasso && _c.SelectedCount > 0)
                ToggleSubmenu(SubmenuKind.Selection);
            else { CloseSubmenu(); _c.SetTool(ToolKind.Lasso); }
        }, iconColor: "#8E24AA", tooltip: Lang.T("圈選", "Lasso"), iconSize: 26);
        _toolButtons[ToolKind.Lasso] = lassoButton;
        _prevPageButton = StripButton("◀", "", () => _c.GoToPage(_c.PageIndex - 1), height: 34, tooltip: Lang.T("上頁", "Prev"));

        var stack = new StackPanel { Margin = new Thickness(4, 2, 4, 4) };
        _stripStack = stack;
        void AddRow(string key, UIElement row)
        {
            _stripRows.Add((key, row));
            AttachRowDrag(row);
        }
        AddRow("page", _pageLabel);
        AddRow("pages", HalfRow(
            _prevPageButton,
            StripButton("▶", "", () => _c.NextPage(), height: 34, tooltip: Lang.T("下頁（最後一頁按了開新頁）", "Next (new page at end)"))));
        AddRow("overview", StripButton("⧉", "", () => ToggleSubmenu(SubmenuKind.Pages), tooltip: Lang.T("圖層總覽", "Pages"), iconSize: 24,
            height: 36, iconColor: "#37474F"));
        AddRow("undo", HalfRow(
            StripButton("↩", "", () => _c.Undo(), height: 34, tooltip: Lang.T("復原", "Undo")),
            StripButton("↪", "", () => _c.Redo(), height: 34, tooltip: Lang.T("重做", "Redo"))));
        AddRow("export", HalfRow(
            StripButton("📤", Lang.T("匯出", "Exp."), () => { CloseSubmenu(); _c.ExportScreenPng(); },
                height: 40, tooltip: Lang.T("匯出含背景的 PNG", "Export PNG with background")),
            StripButton("📥", Lang.T("匯入", "Imp."), () => { CloseSubmenu(); _c.ImportPng(); },
                height: 40, tooltip: Lang.T("匯入 PNG 圖片當背景", "Import PNG as background"))));
        AddRow("mode", _modeButton);
        AddRow("pens", HalfRow(
            ToolStripButton("🖊", Lang.T("筆", "Pen"), ToolKind.Pen, "#1565C0"),
            ToolStripButton("✒", Lang.T("鋼筆", "Fountain pen"), ToolKind.Fountain, "#4E342E")));
        AddRow("marker", HalfRow(
            ToolStripButton("🖍", Lang.T("螢光筆", "Highlighter"), ToolKind.Highlighter, "#EC407A"),
            _eraserButton));
        AddRow("lasso", HalfRow(lassoButton, _shapeButton));
        AddRow("color", HalfRow(_colorButton, _widthButton));
        AddRow("more", _moreButton);
        AddRow("hide", StripButton("", Lang.T("收合", "Hide"), () => SetExpanded(false), height: 38, labelSize: 16));
        ApplyStripOrder();

        var scroll = new ScrollViewer
        {
            Content = stack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            Focusable = false,
        };

        var dock = new DockPanel { LastChildFill = true };
        var header = HeaderRow();
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(scroll);

        _strip = new Border
        {
            Width = StripWidth,
            VerticalAlignment = VerticalAlignment.Top, // submenu height must not stretch the main panel
            Background = new SolidColorBrush(Color.FromArgb(245, 255, 255, 255)),
            CornerRadius = new CornerRadius(12),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xBD, 0xBD, 0xBD)),
            BorderThickness = new Thickness(1),
            Child = dock,
        };

        // ---- Submenu panel: opens beside the strip on demand ----
        _submenuTitle = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        var submenuClose = MakeButton("✕", () => CloseSubmenu());
        submenuClose.Width = 34;
        submenuClose.Height = 32;
        var submenuHeader = new Grid
        {
            Margin = new Thickness(2, 6, 6, 2),
            Cursor = Cursors.SizeAll, // drag handle, like the main panel
            Background = Brushes.Transparent,
        };
        submenuHeader.ColumnDefinitions.Add(new ColumnDefinition());
        submenuHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_submenuTitle, 0);
        Grid.SetColumn(submenuClose, 1);
        submenuHeader.Children.Add(_submenuTitle);
        submenuHeader.Children.Add(submenuClose);
        AttachSubmenuDrag(submenuHeader);

        _submenuContent = new StackPanel { Margin = new Thickness(6, 2, 6, 8) };
        var submenuScroll = new ScrollViewer
        {
            Content = _submenuContent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            Focusable = false,
        };
        var submenuDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(submenuHeader, Dock.Top);
        submenuDock.Children.Add(submenuHeader);
        submenuDock.Children.Add(submenuScroll);

        _submenuPanel = new Border
        {
            Width = SubmenuWidth,
            Background = new SolidColorBrush(Color.FromArgb(248, 255, 255, 255)),
            CornerRadius = new CornerRadius(12),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xBD, 0xBD, 0xBD)),
            BorderThickness = new Thickness(1),
            Child = submenuDock,
            RenderTransform = _submenuShift,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Top,
        };

        _expandedRoot = new Grid { Visibility = Visibility.Collapsed };
        LayoutColumns();

        var root = new Grid();
        root.Children.Add(_circle);
        root.Children.Add(_expandedRoot);
        Content = root;

        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) =>
        {
            Native.UnregisterGlobalHotKey(this, HotKeyToggleMode);
            Native.UnregisterGlobalHotKey(this, HotKeyExit);
            Native.UnregisterGlobalHotKey(this, HotKeyOpenPanel);
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // Safety hotkeys that work even while the e-book has focus:
        // Ctrl+Alt+W toggles write/operate, Ctrl+Alt+Q exits (with confirm).
        Native.RegisterGlobalHotKey(this, HotKeyToggleMode, Native.ModControl | Native.ModAlt, 0x57); // W
        Native.RegisterGlobalHotKey(this, HotKeyExit, Native.ModControl | Native.ModAlt, 0x51);       // Q
        Native.RegisterGlobalHotKey(this, HotKeyOpenPanel, Native.ModControl | Native.ModAlt, 0x50);  // P
        var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            const int wmHotKey = 0x0312;
            if (msg == wmHotKey)
            {
                if (wParam.ToInt32() == HotKeyToggleMode) { _c.SetWriteMode(!_c.WriteMode); handled = true; }
                else if (wParam.ToInt32() == HotKeyExit) { _c.Exit(); handled = true; }
                else if (wParam.ToInt32() == HotKeyOpenPanel)
                { SetExpanded(true); BringToFront(); handled = true; }
            }
            return IntPtr.Zero;
        });
    }

    // ---- Submenu open/close, keeping the strip anchored in place ----

    private double CurrentSubmenuWidth => _submenu switch
    {
        SubmenuKind.Pages => 356,
        // Two-column submenus: wider but half the height on the big screen.
        // Width fits content so submenus cover as little screen as possible.
        SubmenuKind.More => Lang.English ? 448 : 392,
        SubmenuKind.Shapes => Lang.English ? 380 : 340,
        SubmenuKind.Widths => 300,
        SubmenuKind.Eraser => 260,
        // Single-column lists (user, 2026-12-30): narrow vertical strip.
        SubmenuKind.Colors => 300,
        SubmenuKind.Selection => 160,
        _ => SubmenuWidth,
    };

    internal double StripLeft =>
        Left + (_submenu != SubmenuKind.None && _submenuOnLeft ? CurrentSubmenuWidth + SubmenuGap : 0);

    private void LayoutColumns()
    {
        _expandedRoot.Children.Clear();
        _expandedRoot.ColumnDefinitions.Clear();
        _expandedRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _expandedRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _submenuPanel.Margin = _submenuOnLeft
            ? new Thickness(0, 0, SubmenuGap, 0)
            : new Thickness(SubmenuGap, 0, 0, 0);
        if (_submenuOnLeft)
        {
            Grid.SetColumn(_submenuPanel, 0);
            Grid.SetColumn(_strip, 1);
        }
        else
        {
            Grid.SetColumn(_strip, 0);
            Grid.SetColumn(_submenuPanel, 1);
        }
        _expandedRoot.Children.Add(_submenuPanel);
        _expandedRoot.Children.Add(_strip);
    }

    private void ToggleSubmenu(SubmenuKind kind)
    {
        if (_submenu == kind) { CloseSubmenu(); return; }
        double stripLeft = StripLeft;
        var work = SystemParameters.WorkArea;
        // Open toward the middle of the screen so it never spills off-edge.
        _submenu = kind;
        double subWidth = CurrentSubmenuWidth;
        _submenuOnLeft = stripLeft + StripWidth / 2 > work.Left + work.Width / 2;
        if (_submenuOnLeft && stripLeft - subWidth - SubmenuGap < work.Left + 4)
            _submenuOnLeft = false;
        if (!_submenuOnLeft && stripLeft + StripWidth + SubmenuGap + subWidth > work.Right - 4)
            _submenuOnLeft = true;

        _submenuPanel.Width = subWidth;
        _submenuShiftY = Lang.SubmenuShift.TryGetValue(kind.ToString(), out var saved)
            ? saved : 0;
        _submenuShift.Y = _submenuShiftY;
        BuildSubmenu(kind);
        RefreshState(); // set final labels before first render (no flicker)
        _submenuPanel.Visibility = Visibility.Visible;
        LayoutColumns();
        UpdateLayout();
        Left = _submenuOnLeft ? stripLeft - subWidth - SubmenuGap : stripLeft;
        KeepOnScreen();
        BringToFront();
        RefreshState();
    }

    private void CloseSubmenu()
    {
        if (_submenu == SubmenuKind.None) return;
        double stripLeft = StripLeft;
        _submenu = SubmenuKind.None;
        _submenuPanel.Visibility = Visibility.Collapsed;
        LayoutColumns();
        UpdateLayout();
        Left = stripLeft;
        KeepOnScreen();
        BringToFront();
        RefreshState();
    }

    private void BuildSubmenu(SubmenuKind kind)
    {
        _submenuContent.Children.Clear();
        _hideButton = _blackboardButton = _smoothingButton = _operateInkButton = _pasteButton = _blackboardColorButton = null;
        _tableRowsLabel = _tableColsLabel = null;
        switch (kind)
        {
            case SubmenuKind.Shapes:
                _submenuTitle.Text = Lang.T("圖形（拖曳畫出）", "Shapes (drag to draw)");
                // Single two-column grid; layout set by the user 2026-12-28.
                var shapeGrid = new UniformGrid { Columns = 2 };
                Button ShapeBtn(string label, ToolKind tool)
                {
                    var btn = SubmenuButton(label, () => { CloseSubmenu(); _c.SetTool(tool); });
                    btn.Tag = tool.ToString();
                    btn.Content = IconLabel(tool, label);
                    _toolButtons[tool] = btn;
                    return btn;
                }
                // Order set by the user 2026-12-29 (row-major):
                // left  橫欄/直列/表格/箭頭線/雙箭頭線/橢圓/直線，
                // right 正三角形/正方形/正圓/正圓＋圓心/角度/油漆桶/矩形.
                var colsRow = StepperRow(Lang.T("橫欄", "Cols"),
                    () => _tableColsLabel = new TextBlock(), isRows: false);
                colsRow.Tag = "cols";
                shapeGrid.Children.Add(colsRow);
                shapeGrid.Children.Add(ShapeBtn(Lang.T("正三角形", "Triangle"), ToolKind.Triangle));
                var rowsRow = StepperRow(Lang.T("直列", "Rows"),
                    () => _tableRowsLabel = new TextBlock(), isRows: true);
                rowsRow.Tag = "rows";
                shapeGrid.Children.Add(rowsRow);
                shapeGrid.Children.Add(ShapeBtn(Lang.T("正方形", "Square"), ToolKind.Square));
                shapeGrid.Children.Add(ShapeBtn(Lang.T("表格（拖曳）", "Table (drag)"), ToolKind.Table));
                shapeGrid.Children.Add(ShapeBtn(Lang.T("正圓", "Circle"), ToolKind.Circle));
                shapeGrid.Children.Add(ShapeBtn(Lang.T("箭頭線", "Arrow"), ToolKind.Arrow));
                shapeGrid.Children.Add(ShapeBtn(Lang.T("正圓＋圓心", "Circle+center"), ToolKind.CircleCenter));
                shapeGrid.Children.Add(ShapeBtn(Lang.T("雙箭頭線", "Double arrow"), ToolKind.DoubleArrow));
                shapeGrid.Children.Add(ShapeBtn(Lang.T("角度", "Angle"), ToolKind.Angle));
                shapeGrid.Children.Add(ShapeBtn(Lang.T("橢圓", "Ellipse"), ToolKind.Ellipse));
                var bucketBtn = SubmenuButton(Lang.T("油漆桶", "Bucket"),
                    () => { CloseSubmenu(); _c.SetTool(ToolKind.Bucket); });
                var bucketRow = new StackPanel { Orientation = Orientation.Horizontal };
                bucketRow.Children.Add(BucketIcon(40, 26));
                bucketRow.Children.Add(new TextBlock
                {
                    Text = Lang.T("油漆桶", "Bucket"), FontSize = 15,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                });
                bucketBtn.Content = bucketRow;
                bucketBtn.ToolTip = Lang.T("點圖形工具畫的形狀填色", "Tap a shape to fill it");
                bucketBtn.Tag = "Bucket";
                _toolButtons[ToolKind.Bucket] = bucketBtn;
                shapeGrid.Children.Add(bucketBtn);
                shapeGrid.Children.Add(ShapeBtn(Lang.T("直線", "Line"), ToolKind.Line));
                shapeGrid.Children.Add(ShapeBtn(Lang.T("矩形", "Rectangle"), ToolKind.Rectangle));
                SortGrid(shapeGrid, Lang.ShapeOrder);
                AttachGridDrag(shapeGrid, o => { Lang.ShapeOrder = o; Lang.Save(); });
                _submenuContent.Children.Add(shapeGrid);
                break;

            case SubmenuKind.Colors:
                _submenuTitle.Text = Lang.T("顏色（12 色）", "Colors (12)");
                _colorButtons.Clear();
                var grid = new UniformGrid { Columns = 2 };
                foreach (var (name, hex) in new[]
                {
                    // Classic pure colours (red/yellow/green/blue/black) as
                    // in the teacher's reference swatches.
                    // Default layout set by the user 2026-12-29 (row-major).
                    (Lang.T("紫", "Purple"), "#8E24AA"), (Lang.T("粉", "Pink"), "#EC407A"),
                    (Lang.T("棕", "Brown"), "#6D4C41"), ("黑", "#000000"),
                    (Lang.T("灰", "Gray"), "#757575"), ("白", "#FFFFFF"),
                    (Lang.T("橙", "Orange"), "#FB8C00"), (Lang.T("黃", "Yellow"), "#FFFF00"),
                    (Lang.T("綠", "Green"), "#00FF00"), (Lang.T("藍", "Blue"), "#0000FF"),
                    (Lang.T("青", "Cyan"), "#00ACC1"), (Lang.T("紅", "Red"), "#FF0000"),
                })
                {
                    var btn = MakeButton(name, () => { CloseSubmenu(); _c.SetColor(hex); });
                    btn.Height = 36;
                    btn.FontSize = 14;
                    btn.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                    btn.Foreground = hex is "#FFFFFF" or "#FFFF00" or "#00FF00" ? Brushes.Black : Brushes.White;
                    btn.BorderBrush = Brushes.Gray;
                    btn.Tag = hex;
                    _colorButtons[hex] = btn;
                    grid.Children.Add(btn);
                }
                SortGrid(grid, Lang.ColorOrder);
                AttachGridDrag(grid, o => { Lang.ColorOrder = o; Lang.Save(); });
                _submenuContent.Children.Add(grid);
                break;

            case SubmenuKind.Widths:
                _submenuTitle.Text = Lang.T("筆寬與線型", "Width & line style");
                _widthButtons.Clear();
                _widthSliders.Clear();
                _dashButtons.Clear();
                foreach (var (group, widths, sliderMin, sliderMax) in new[]
                {
                    (Lang.T("細", "S"), new[] { 2.0, 3.0, 4.0 }, 1.0, 5.0),
                    (Lang.T("中", "M"), new[] { 5.0, 7.0, 9.0 }, 6.0, 12.0),
                    (Lang.T("粗", "L"), new[] { 13.0, 16.0, 20.0 }, 13.0, 30.0),
                })
                {
                    var row = new Grid();
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                    for (int i = 0; i < 3; i++) row.ColumnDefinitions.Add(new ColumnDefinition());
                    var label = new TextBlock
                    {
                        Text = group, FontSize = 15, FontWeight = FontWeights.Bold,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    };
                    Grid.SetColumn(label, 0);
                    row.Children.Add(label);
                    for (int i = 0; i < 3; i++)
                    {
                        double w = widths[i];
                        var btn = SubmenuButton($"●{w:0}",
                            () => { CloseSubmenu(); _c.SetWidth(w); });
                        btn.Height = 40;
                        btn.FontSize = 11 + w * 0.5;
                        _widthButtons[w] = btn;
                        Grid.SetColumn(btn, i + 1);
                        row.Children.Add(btn);
                    }
                    _submenuContent.Children.Add(row);
                    // Slider under each group for in-between widths:
                    // 細 1-5, 中 6-12, 粗 13-20 (integer steps).
                    var sliderRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                    sliderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                    sliderRow.ColumnDefinitions.Add(new ColumnDefinition());
                    sliderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                    var rangeLabel = new TextBlock
                    {
                        Text = $"{sliderMin:0}-{sliderMax:0}", FontSize = 11,
                        Foreground = Brushes.Gray,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    };
                    var slider = new Slider
                    {
                        Minimum = sliderMin, Maximum = sliderMax,
                        TickFrequency = 1, IsSnapToTickEnabled = true,
                        IsMoveToPointEnabled = true, Height = 36,
                        VerticalAlignment = VerticalAlignment.Center,
                        Focusable = false,
                        Value = Math.Clamp(_c.PenWidth, sliderMin, sliderMax),
                    };
                    ScrollViewer.SetPanningMode(slider, PanningMode.None);
                    // Touch drag directly: the stock Slider thumb does not
                    // follow a finger drag on the big touchscreen (tap to
                    // point worked, dragging did not). Map touch x to value.
                    void SliderTouch(object? sender, TouchEventArgs e)
                    {
                        double x = e.GetTouchPoint(slider).Position.X;
                        double ratio = slider.ActualWidth > 0
                            ? Math.Clamp(x / slider.ActualWidth, 0, 1) : 0;
                        slider.Value = Math.Round(
                            slider.Minimum + ratio * (slider.Maximum - slider.Minimum));
                        e.Handled = true;
                    }
                    slider.PreviewTouchDown += (sender, e) =>
                    {
                        slider.CaptureTouch(e.TouchDevice);
                        SliderTouch(sender, e);
                    };
                    slider.PreviewTouchMove += SliderTouch;
                    slider.PreviewTouchUp += (_, e) =>
                    {
                        slider.ReleaseTouchCapture(e.TouchDevice);
                        e.Handled = true;
                    };
                    var valueLabel = new TextBlock
                    {
                        Text = $"{slider.Value:0}", FontSize = 14,
                        FontWeight = FontWeights.Bold,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    };
                    slider.ValueChanged += (_, e) =>
                    {
                        valueLabel.Text = $"{e.NewValue:0}";
                        if (!_syncingWidthSliders) _c.SetWidth(e.NewValue);
                    };
                    _widthSliders.Add((slider, valueLabel));
                    Grid.SetColumn(rangeLabel, 0);
                    Grid.SetColumn(slider, 1);
                    Grid.SetColumn(valueLabel, 2);
                    sliderRow.Children.Add(rangeLabel);
                    sliderRow.Children.Add(slider);
                    sliderRow.Children.Add(valueLabel);
                    _submenuContent.Children.Add(sliderRow);
                }
                var dashRow = new UniformGrid { Columns = 3 };
                foreach (var (label, dash) in new[]
                {
                    (Lang.T("━━ 實", "━━ Sol."), 0), (Lang.T("┅┅ 虛", "┅┅ Dash"), 1), (Lang.T("···· 點", "···· Dot"), 2),
                })
                {
                    int d = dash;
                    var btn = SubmenuButton(label, () => { CloseSubmenu(); _c.SetDash(d); });
                    btn.Height = 40;
                    _dashButtons[d] = btn;
                    dashRow.Children.Add(btn);
                }
                _submenuContent.Children.Add(dashRow);
                break;

            case SubmenuKind.Pages:
                CaptureSnapshot(_c.PageIndex);
                _submenuTitle.Text = Lang.T($"圖層總覽（共 {_c.PageCount} 頁，點選跳頁）", $"Pages ({_c.PageCount} total, tap to jump)");
                var pageGrid = new StackPanel();
                for (int i = 0; i < _c.PageCount; i++)
                {
                    int index = i;
                    var thumb = new Image
                    {
                        Source = _snapshots.TryGetValue(i, out var shot)
                            ? shot
                            : InkCanvas.RenderThumbnail(_c.Pages[i],
                                SystemParameters.PrimaryScreenWidth,
                                SystemParameters.PrimaryScreenHeight, 300),
                        Width = 300,
                        Height = 169,
                        Stretch = Stretch.Fill,
                    };
                    var label = new TextBlock
                    {
                        Text = i == _c.PageIndex ? Lang.T($"第 {i + 1} 頁（目前）", $"Page {i + 1} (current)") : Lang.T($"第 {i + 1} 頁", $"Page {i + 1}"),
                        FontSize = 13,
                        FontWeight = i == _c.PageIndex ? FontWeights.Bold : FontWeights.Normal,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 3, 0, 2),
                    };
                    var cell = new StackPanel();
                    cell.Children.Add(thumb);
                    cell.Children.Add(label);
                    var btn = MakeButton("", () => { CloseSubmenu(); _c.GoToPage(index); });
                    btn.Content = cell;
                    btn.Height = 205; // thumbnail 169 + label (MakeButton defaults to 38)
                    btn.Padding = new Thickness(4);
                    btn.Margin = new Thickness(3);
                    if (i == _c.PageIndex)
                    {
                        btn.BorderBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x88, 0xE5));
                        btn.BorderThickness = new Thickness(3);
                    }
                    pageGrid.Children.Add(btn);
                }
                _submenuContent.Children.Add(pageGrid);
                break;

            case SubmenuKind.More:
                _submenuTitle.Text = Lang.T("圖層筆 ChalkLayer 1.0.5", "ChalkLayer 1.0.5");
                var moreGrid = new UniformGrid { Columns = 2 };
                // Row-major; default order set by the user 2026-12-29:
                // left  平滑/匯出/重置順序/全選/清除/移除背景圖/結束，
                // right 語言/匯入/隱藏/操作保留/黑板底色/黑板模式.
                void AddMore(string key, Button btn)
                {
                    btn.Tag = key;
                    moreGrid.Children.Add(btn);
                }
                _smoothingButton = SubmenuButton(Lang.T("〰　筆跡平滑：強", "〰　Smoothing: Strong"), () => _c.CycleSmoothing());
                AddMore("smooth", _smoothingButton);
                AddMore("language", SubmenuButton(Lang.T("🌐　Language: English", "🌐　語言：中文"),
                    () => _c.ToggleLanguage()));
                AddMore("export", SubmenuButton(Lang.T("📤　匯出書寫圖層筆跡", "📤　Export ink layer"),
                    () => { CloseSubmenu(); _c.SaveSession(); }));
                AddMore("import", SubmenuButton(Lang.T("📥　匯入書寫圖層筆跡", "📥　Import ink layer"),
                    () => { CloseSubmenu(); _c.LoadSession(); }));
                AddMore("reset", SubmenuButton(Lang.T("↕　重置面板順序", "↕　Reset panel order"),
                    () => ConfirmResetOrders()));
                _hideButton = SubmenuButton(Lang.T("👁　隱藏書寫圖層", "👁　Hide ink layer"), () => { CloseSubmenu(); _c.ToggleOverlayVisible(); });
                AddMore("hide", _hideButton);
                AddMore("selectall", SubmenuButton(Lang.T("◎　全選筆跡", "◎　Select all ink"),
                    () => { CloseSubmenu(); _c.SelectAll(); }));
                _operateInkButton = SubmenuButton(Lang.T("☐　操作時保留書寫圖層", "☐　Keep ink in operate mode"), () => _c.ToggleKeepInkInOperate());
                AddMore("keepink", _operateInkButton);
                AddMore("clear", SubmenuButton(Lang.T("🗑　清除本頁", "🗑　Clear page"),
                    () => { CloseSubmenu(); _c.ClearPage(); }));
                _blackboardColorButton = SubmenuButton(Lang.T("🎨　黑板底色：深綠", "🎨　Board color: Dark green"),
                    () => _c.CycleBlackboardColor());
                AddMore("boardcolor", _blackboardColorButton);
                AddMore("removebg", SubmenuButton(Lang.T("🖼　移除背景圖", "🖼　Remove background"),
                    () => { CloseSubmenu(); _c.RemoveBackgroundImage(); }));
                _blackboardButton = SubmenuButton(Lang.T("⬛　黑板模式", "⬛　Blackboard"), () => { CloseSubmenu(); _c.ToggleBlackboard(); });
                AddMore("blackboard", _blackboardButton);
                AddMore("help", SubmenuButton(Lang.T("❓　操作說明", "❓　Help"),
                    () => { CloseSubmenu(); _c.ShowHelp(); }));
                AddMore("resetexport", SubmenuButton(Lang.T("📁　重置儲存位置", "📁　Reset export folder"),
                    () =>
                    {
                        Lang.ExportDir = null;
                        Lang.Save();
                        CloseSubmenu();
                        _c.ShowToastPublic(Lang.T("儲存位置已重置，下次匯出重新詢問",
                            "Export folder reset; asked again next export"));
                    }));
                var exit = SubmenuButton(Lang.T("✕　結束程式", "✕　Exit"), () => { CloseSubmenu(); _c.Exit(); });
                exit.FontWeight = FontWeights.Bold;
                exit.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xCD, 0xD2));
                AddMore("exit", exit);
                AddMore("resetpos", SubmenuButton(Lang.T("⌂　重置面板位置", "⌂　Reset panel positions"),
                    () =>
                    {
                        Lang.SubmenuShift.Clear();
                        Lang.Save();
                        _submenuShiftY = 0;
                        _submenuShift.Y = 0;
                        CloseSubmenu();
                    }));
                // Default layout set by the user 2026-12-30.
                SortGrid(moreGrid, Lang.MoreOrder ?? new[]
                {
                    "language", "help", "export", "import",
                    "reset", "resetpos", "resetexport", "smooth",
                    "selectall", "hide", "clear", "keepink",
                    "removebg", "boardcolor", "exit", "blackboard",
                });
                AttachGridDrag(moreGrid, o => { Lang.MoreOrder = o; Lang.Save(); });
                _submenuContent.Children.Add(moreGrid);
                break;

            case SubmenuKind.Eraser:
                _submenuTitle.Text = Lang.T("橡皮擦（三種）", "Eraser (3 kinds)");
                foreach (var (label, mode) in new[]
                {
                    (Lang.T("🧽　皮擦（畫到才擦）", "🧽　Precise (touched)"), EraserMode.Precise),
                    (Lang.T("⬚　區擦（框內擦掉）", "⬚　Block (inside box)"), EraserMode.Block),
                    (Lang.T("🎯　點擦（連同色一起擦）", "🎯　Tap erase (same color)"), EraserMode.Connected),
                })
                {
                    var btn = SubmenuButton(
                        (_c.EraserMode == mode ? "● " : "○ ") + label,
                        () => { CloseSubmenu(); _c.SetEraserMode(mode); });
                    if (_c.EraserMode == mode)
                        btn.Background = new SolidColorBrush(Color.FromRgb(0xBB, 0xDE, 0xFB));
                    _submenuContent.Children.Add(btn);
                }
                break;

            case SubmenuKind.Selection:
                _submenuTitle.Text = Lang.T($"選取（{_c.SelectedCount} 筆）", $"Selected ({_c.SelectedCount})");
                _submenuContent.Children.Add(new TextBlock
                {
                    Text = Lang.T("拖框內移動、拉右下角縮放、拉上方 ⟳ 旋轉", "Drag to move, corner to scale, top ⟳ to rotate"),
                    FontSize = 11,
                    Foreground = Brushes.Gray,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 0, 4, 6),
                });
                // Only three actions (user, 2026-12-30): 複製 = duplicate.
                var selGrid = new UniformGrid { Columns = 1 };
                selGrid.Children.Add(SubmenuButton(Lang.T("✕　取消", "✕　Cancel"),
                    () => { CloseSubmenu(); _c.ClearSelection(); }));
                var delete = SubmenuButton(Lang.T("🗑　刪除", "🗑　Delete"),
                    () => { CloseSubmenu(); _c.DeleteSelection(); });
                delete.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xCD, 0xD2));
                selGrid.Children.Add(delete);
                selGrid.Children.Add(SubmenuButton(Lang.T("⧉　複製", "⧉　Duplicate"),
                    () => { CloseSubmenu(); _c.DuplicateSelection(); }));
                _submenuContent.Children.Add(selGrid);
                break;
        }
    }

    // ---- State / layout ----

    public void RefreshState()
    {
        bool write = _c.WriteMode;
        // Mode must be unmistakable: colour + wording on circle and strip.
        _circleLabel.Text = write ? Lang.T("✏\n書寫中", "✏\nWrite") : Lang.T("👆\n操作中", "👆\nOper.");
        _circle.Background = new SolidColorBrush(write
            ? Color.FromRgb(0xE5, 0x39, 0x35)
            : Color.FromRgb(0x2E, 0x7D, 0x32));
        _modeButton.Content = write ? (object)CursorIcon()
            : TwoLine("✏", "", 24, 13);
        _modeButton.Background = new SolidColorBrush(write
            ? Color.FromRgb(0xFF, 0xCD, 0xD2)
            : Color.FromRgb(0xC8, 0xE6, 0xC9));
        _modeButton.ToolTip = write ? Lang.T("書寫模式：可寫。點此切操作模式翻電子書", "Write mode. Tap to operate")
                                    : Lang.T("操作模式：不能寫。點此切書寫模式", "Operate mode. Tap to write");
        _pageLabel.Text = Lang.T($"{_c.PageIndex + 1}/{_c.PageCount} 頁", $"Page {_c.PageIndex + 1}/{_c.PageCount}");
        if (_prevPageButton != null) _prevPageButton.IsEnabled = _c.PageIndex > 0;
        // Shape button icon follows the selected shape.
        var (shapeIcon, shapeName) = _c.Tool switch
        {
            ToolKind.Line => ("╱", Lang.T("直線", "Line")),
            ToolKind.Rectangle => ("▭", Lang.T("矩形", "Rectangle")),
            ToolKind.Square => ("⬜", Lang.T("正方形", "Square")),
            ToolKind.Triangle => ("△", Lang.T("正三角形", "Triangle")),
            ToolKind.Ellipse => ("⬭", Lang.T("橢圓", "Ellipse")),
            ToolKind.Circle => ("◯", Lang.T("正圓", "Circle")),
            ToolKind.CircleCenter => ("◎", Lang.T("正圓＋圓心", "Circle+center")),
            ToolKind.Angle => ("∠", Lang.T("角度", "Angle")),
            ToolKind.Arrow => ("➜", Lang.T("箭頭線", "Arrow")),
            ToolKind.DoubleArrow => ("↔", Lang.T("雙箭頭線", "Double arrow")),
            ToolKind.Table => ("▦", Lang.T("表格", "Table")),
            ToolKind.Bucket => ("🪣", Lang.T("油漆桶", "Bucket")),
            _ => ("◯", Lang.T("圖形", "Shapes")),
        };
        _shapeButton.ToolTip = shapeName;
        _shapeButton.Content = _c.Tool == ToolKind.Bucket
            ? BucketIcon(30, 26)
            : ShapeIcon(_c.Tool, 30, 26); // non-shape tools: wavy freehand icon

        var penColor = (Color)ColorConverter.ConvertFromString(_c.PenColorHex);
        _colorButton.Background = new SolidColorBrush(penColor);
        var colorFg = _c.PenColorHex is "#FFFFFF" or "#FFFF00" or "#00FF00" ? Brushes.Black : Brushes.White;
        _colorButton.Content = TwoLine("🎨", "", 20, 12, colorFg);
        string widthName = _c.PenWidth switch
        {
            2 => Lang.T("細1", "S1"), 3 => Lang.T("細2", "S2"), 4 => Lang.T("細3", "S3"),
            5 => Lang.T("中1", "M1"), 7 => Lang.T("中2", "M2"), 9 => Lang.T("中3", "M3"),
            13 => Lang.T("粗1", "L1"), 16 => Lang.T("粗2", "L2"), 20 => Lang.T("粗3", "L3"),
            _ => $"{_c.PenWidth:0}",
        };
        string dashName = _c.LineDash switch { 1 => Lang.T("虛", "Dash"), 2 => Lang.T("點", "Dot"), _ => Lang.T("實", "Sol.") };
        _widthButton.Content = TwoLine(widthName, dashName, 14, 12);
        _widthButton.ToolTip = Lang.T($"筆寬：{_c.PenWidth:0}（點選粗細、滑動微調與線型）", $"Width: {_c.PenWidth:0} (tap, slide, line style)");

        var active = new SolidColorBrush(Color.FromRgb(0xBB, 0xDE, 0xFB));
        var idle = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF5));
        var open = new SolidColorBrush(Color.FromRgb(0xFF, 0xF3, 0xE0));
        foreach (var (tool, btn) in _toolButtons)
            btn.Background = tool == _c.Tool ? active : idle;
        bool shapeActive = _c.Tool is ToolKind.Line or ToolKind.Rectangle or ToolKind.Ellipse
            or ToolKind.Square or ToolKind.Triangle or ToolKind.Circle or ToolKind.CircleCenter
            or ToolKind.Arrow or ToolKind.DoubleArrow or ToolKind.Table or ToolKind.Angle or ToolKind.Bucket;
        _shapeButton.Background = shapeActive ? active
            : _submenu == SubmenuKind.Shapes ? open : idle;
        if (_submenu == SubmenuKind.Widths) _widthButton.Background = open;
        else _widthButton.Background = idle;
        _moreButton.Background = _submenu == SubmenuKind.More ? open : idle;

        foreach (var (hex, btn) in _colorButtons)
            btn.BorderThickness = new Thickness(hex == _c.PenColorHex ? 3 : 1);
        foreach (var (width, btn) in _widthButtons)
            btn.Background = width == _c.PenWidth ? active : idle;
        _syncingWidthSliders = true;
        foreach (var (slider, valueLabel) in _widthSliders)
        {
            slider.Value = Math.Clamp(_c.PenWidth, slider.Minimum, slider.Maximum);
            valueLabel.Text = $"{slider.Value:0}";
        }
        _syncingWidthSliders = false;
        foreach (var (dash, btn) in _dashButtons)
            btn.Background = dash == _c.LineDash ? active : idle;
        if (_tableColsLabel != null) _tableColsLabel.Text = Lang.T($"橫欄：{_c.TableCols}", $"Cols: {_c.TableCols}");
        if (_tableRowsLabel != null) _tableRowsLabel.Text = Lang.T($"直列：{_c.TableRows}", $"Rows: {_c.TableRows}");
        if (_hideButton != null)
            _hideButton.Content = _c.OverlayVisible ? Lang.T("👁　隱藏書寫圖層", "👁　Hide ink layer") : Lang.T("👁　顯示書寫圖層", "👁　Show ink layer");
        if (_blackboardButton != null)
            _blackboardButton.Content = _c.Blackboard ? Lang.T("⬛　關黑板模式", "⬛　Blackboard off") : Lang.T("⬛　黑板模式", "⬛　Blackboard");
        if (_blackboardColorButton != null)
            _blackboardColorButton.Content = Lang.T($"🎨　黑板底色：{_c.BlackboardColorName}", $"🎨　Board color: {_c.BlackboardColorName}");
        if (_operateInkButton != null)
            _operateInkButton.Content = _c.KeepInkInOperate
                ? Lang.T("☑　操作時保留書寫圖層", "☑　Keep ink in operate mode")
                : Lang.T("☐　操作時保留書寫圖層", "☐　Keep ink in operate mode");
        if (_eraserButton != null)
            _eraserButton.Content = TwoLine("🧽", _c.EraserMode switch
            {
                EraserMode.Block => Lang.T("區擦", "Block"),
                EraserMode.Connected => Lang.T("點擦", "Tap"),
                _ => Lang.T("皮擦", "Prec."),
            }, 16, 11, iconColor: new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#F9A825")));
        if (_pasteButton != null)
            _pasteButton.IsEnabled = _c.ClipboardCount > 0;
        if (_submenu == SubmenuKind.Selection)
            _submenuTitle.Text = Lang.T($"選取（{_c.SelectedCount} 筆）", $"Selected ({_c.SelectedCount})");
        if (_smoothingButton != null)
            _smoothingButton.Content = _c.Smoothing switch
            {
                SmoothingKind.Strong => Lang.T("〰　筆跡平滑：強", "〰　Smoothing: Strong"),
                SmoothingKind.Weak => Lang.T("〰　筆跡平滑：弱", "〰　Smoothing: Weak"),
                _ => Lang.T("〰　筆跡平滑：關", "〰　Smoothing: Off"),
            };
    }

    public void SetExpanded(bool expanded)
    {
        if (!expanded && _submenu != SubmenuKind.None)
        {
            double stripLeft = StripLeft;
            _submenu = SubmenuKind.None;
            _submenuPanel.Visibility = Visibility.Collapsed;
            LayoutColumns();
            Left = stripLeft;
        }
        // Anchor the top-right corner when near the right edge (the default
        // top-right home), so expanding grows left/down from the corner and
        // collapsing returns the circle to the same corner. Elsewhere the
        // toolbar simply stays where the user dragged it.
        var work = SystemParameters.WorkArea;
        double rightEdge = Left + ActualWidth;
        double topEdge = Top;
        bool nearRight = rightEdge > work.Right - 24;
        _expanded = expanded;
        if (expanded) _c.OnToolbarExpanded(); // reopening defaults to the pen
        _circle.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        _expandedRoot.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateLayout();
        if (nearRight) Left = rightEdge - ActualWidth;
        Top = topEdge;
        if (expanded)
        {
            Activate(); // toolbar holds keyboard focus for shortcuts (overlay never activates)
        }
        KeepOnScreen();
        BringToFront();
    }

    /// <summary>Close an ignored submenu once writing starts (selection stays).</summary>
    public void CloseSubmenuForWriting()
    {
        if (_submenu != SubmenuKind.None && _submenu != SubmenuKind.Selection)
            CloseSubmenu();
    }

    /// <summary>Pop the selection actions open (after a successful lasso).</summary>
    public void OpenSelectionSubmenu()
    {
        if (_expanded && _submenu != SubmenuKind.Selection)
            ToggleSubmenu(SubmenuKind.Selection);
    }

    /// <summary>Collapse back to the circle (called when entering write mode).</summary>
    public void CollapsePanel()
    {
        if (_expanded) SetExpanded(false);
    }

    public void KeepOnScreenPublic() => KeepOnScreen();

    /// <summary>
    /// Keep the toolbar above the full-screen overlay at all times. Both are
    /// topmost, so whichever was activated last wins; v0.2 let the overlay
    /// win and its invisible surface ate the clicks on 「結束 ✕」 and the
    /// mode toggle. Raising without activation avoids focus fights.
    /// </summary>
    public void BringToFront()
    {
        // Toggling Topmost forces a real z-order change above the overlay.
        Topmost = false;
        Topmost = true;
        Native.BringToFrontNoActivate(this);
    }


    // ---- Main-panel row reorder: long-press a row, drag up/down ----
    private void ApplyStripOrder()
    {
        var order = Lang.StripOrder;
        var rows = order == null ? _stripRows
            : _stripRows.OrderBy(r =>
            {
                int i = Array.IndexOf(order, r.Key);
                return i < 0 ? int.MaxValue : i;
            }).ToList();
        _stripStack.Children.Clear();
        foreach (var (_, row) in rows) _stripStack.Children.Add(row);
    }

    private void ResetStripOrder()
    {
        Lang.StripOrder = null;
        Lang.Save();
        ApplyStripOrder();
    }

    private void AttachRowDrag(UIElement row)
    {
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450),
        };
        bool dragging = false;
        bool moved = false;
        double startY = 0;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            dragging = true;
            moved = false;
            row.Opacity = 0.55;
            // No click suppression yet: a slow tap (>450ms, no move) must
            // still fire the button, or taps randomly need a second try.
        };
        void Down(double y)
        {
            startY = y;
            dragging = false;
            timer.Stop();
            timer.Start();
        }
        void Move(double y)
        {
            if (!dragging)
            {
                if (Math.Abs(y - startY) > 10) timer.Stop();
                return;
            }
            if (Math.Abs(y - startY) > 8)
            {
                moved = true;
                _suppressClickUntil = Environment.TickCount64 + 1000;
            }
            int idx = _stripStack.Children.IndexOf(row);
            if (idx < 0) return;
            // Swap with neighbour when the pointer crosses its midpoint.
            foreach (int dir in new[] { -1, 1 })
            {
                int n = idx + dir;
                if (n < 0 || n >= _stripStack.Children.Count) continue;
                var other = (FrameworkElement)_stripStack.Children[n];
                double top = other.TranslatePoint(new Point(0, 0), _stripStack).Y;
                double mid = top + other.ActualHeight / 2;
                if ((dir < 0 && y < mid) || (dir > 0 && y > mid))
                {
                    _stripStack.Children.RemoveAt(idx);
                    _stripStack.Children.Insert(n, row);
                    break;
                }
            }
        }
        void Up()
        {
            timer.Stop();
            if (!dragging) return;
            dragging = false;
            row.Opacity = 1;
            if (!moved) return; // slow tap: let the button click fire
            _suppressClickUntil = Environment.TickCount64 + 600;
            Lang.StripOrder = _stripStack.Children.Cast<UIElement>()
                .Select(r => _stripRows.First(x => x.Row == r).Key).ToArray();
            Lang.Save();
        }
        row.AddHandler(UIElement.PreviewTouchDownEvent,
            new EventHandler<TouchEventArgs>((_, e) => Down(e.GetTouchPoint(_stripStack).Position.Y)), true);
        row.AddHandler(UIElement.PreviewTouchMoveEvent,
            new EventHandler<TouchEventArgs>((_, e) => Move(e.GetTouchPoint(_stripStack).Position.Y)), true);
        row.AddHandler(UIElement.PreviewTouchUpEvent,
            new EventHandler<TouchEventArgs>((_, _) => Up()), true);
        row.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler((_, e) => Down(e.GetPosition(_stripStack).Y)), true);
        row.AddHandler(UIElement.PreviewMouseMoveEvent,
            new MouseEventHandler((_, e) =>
            {
                if (e.LeftButton == MouseButtonState.Pressed)
                    Move(e.GetPosition(_stripStack).Y);
            }), true);
        row.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent,
            new MouseButtonEventHandler((_, _) => Up()), true);
    }


    private static void SortGrid(System.Windows.Controls.Primitives.UniformGrid grid, string[]? order)
    {
        if (order == null) return;
        var items = grid.Children.Cast<FrameworkElement>()
            .OrderBy(el =>
            {
                int i = Array.IndexOf(order, el.Tag as string ?? "");
                return i < 0 ? int.MaxValue : i;
            }).ToList();
        grid.Children.Clear();
        foreach (var el in items) grid.Children.Add(el);
    }

    private void ConfirmResetOrders()
    {
        var answer = MessageBox.Show(this,
            Lang.T("重置主面板、「更多」、圖形與顏色的順序為預設？",
                   "Reset panel, More, Shapes and Colors order to default?"),
            Lang.T("圖層筆", "ChalkLayer"),
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        Lang.StripOrder = Lang.MoreOrder = Lang.ShapeOrder = Lang.ColorOrder = null;
        Lang.Save();
        ApplyStripOrder();
        CloseSubmenu();
    }

    /// <summary>Long-press drag reorder inside a two-column submenu grid.</summary>
    private void AttachGridDrag(System.Windows.Controls.Primitives.UniformGrid grid,
        Action<string[]> save, int columns = 2)
    {
        foreach (FrameworkElement el in grid.Children.Cast<FrameworkElement>().ToList())
        {
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(450),
            };
            bool dragging = false;
            bool moved = false;
            Point start = new();
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                dragging = true;
                moved = false;
                el.Opacity = 0.55;
            };
            void Down(Point p)
            {
                start = p;
                dragging = false;
                timer.Stop();
                timer.Start();
            }
            void Move(Point p)
            {
                if (!dragging)
                {
                    if ((p - start).Length > 10) timer.Stop();
                    return;
                }
                if ((p - start).Length > 8)
                {
                    moved = true;
                    _suppressClickUntil = Environment.TickCount64 + 1000;
                }
                int count = grid.Children.Count;
                if (count == 0 || grid.ActualWidth <= 0) return;
                int rows = (count + columns - 1) / columns;
                double rowH = grid.ActualHeight / rows;
                int col = columns == 1 ? 0
                    : Math.Clamp((int)(p.X / (grid.ActualWidth / columns)), 0, columns - 1);
                int row = Math.Clamp((int)(p.Y / rowH), 0, rows - 1);
                int target = Math.Clamp(row * columns + col, 0, count - 1);
                int idx = grid.Children.IndexOf(el);
                if (target != idx)
                {
                    grid.Children.RemoveAt(idx);
                    grid.Children.Insert(target, el);
                }
            }
            void Up()
            {
                timer.Stop();
                if (!dragging) return;
                dragging = false;
                el.Opacity = 1;
                if (!moved) return;
                _suppressClickUntil = Environment.TickCount64 + 600;
                save(grid.Children.Cast<FrameworkElement>()
                    .Select(x => x.Tag as string ?? "").ToArray());
            }
            el.AddHandler(UIElement.PreviewTouchDownEvent,
                new EventHandler<TouchEventArgs>((_, e) => Down(e.GetTouchPoint(grid).Position)), true);
            el.AddHandler(UIElement.PreviewTouchMoveEvent,
                new EventHandler<TouchEventArgs>((_, e) => Move(e.GetTouchPoint(grid).Position)), true);
            el.AddHandler(UIElement.PreviewTouchUpEvent,
                new EventHandler<TouchEventArgs>((_, _) => Up()), true);
            el.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler((_, e) => Down(e.GetPosition(grid))), true);
            el.AddHandler(UIElement.PreviewMouseMoveEvent,
                new MouseEventHandler((_, e) =>
                {
                    if (e.LeftButton == MouseButtonState.Pressed)
                        Move(e.GetPosition(grid));
                }), true);
            el.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent,
                new MouseButtonEventHandler((_, _) => Up()), true);
        }
    }


    /// <summary>Drawn top-view mouse (cable + wheel), like the reference
    /// picture the user picked 2026-12-29; emoji mice read too small.</summary>
    private static Canvas MouseIcon()
    {
        var canvas = new Canvas { Width = 30, Height = 38 };
        var black = new SolidColorBrush(Color.FromRgb(0x21, 0x21, 0x21));
        var dark = new SolidColorBrush(Color.FromRgb(0x42, 0x42, 0x42));
        // Cable
        var cable = new System.Windows.Shapes.Path
        {
            Stroke = black, StrokeThickness = 2,
            Data = new PathGeometry(new[]
            {
                new PathFigure(new Point(15, 8), new PathSegment[]
                {
                    new BezierSegment(new Point(15, 1), new Point(24, 0),
                        new Point(28, 2), true),
                }, false),
            }),
        };
        canvas.Children.Add(cable);
        // Body
        var body = new System.Windows.Shapes.Path
        {
            Fill = black,
            Data = new PathGeometry(new[]
            {
                new PathFigure(new Point(3, 16), new PathSegment[]
                {
                    new BezierSegment(new Point(3, 9), new Point(8, 7),
                        new Point(15, 7), true),
                    new BezierSegment(new Point(22, 7), new Point(27, 9),
                        new Point(27, 16), true),
                    new LineSegment(new Point(27, 26), true),
                    new BezierSegment(new Point(27, 34), new Point(21, 37),
                        new Point(15, 37), true),
                    new BezierSegment(new Point(9, 37), new Point(3, 34),
                        new Point(3, 26), true),
                }, true),
            }),
        };
        canvas.Children.Add(body);
        // Button split line + wheel
        var split = new System.Windows.Shapes.Line
        {
            X1 = 15, Y1 = 7, X2 = 15, Y2 = 20,
            Stroke = dark, StrokeThickness = 1.2,
        };
        canvas.Children.Add(split);
        var wheel = new System.Windows.Shapes.Rectangle
        {
            Width = 5, Height = 10, RadiusX = 2.5, RadiusY = 2.5,
            Fill = dark, Stroke = Brushes.White, StrokeThickness = 1,
        };
        Canvas.SetLeft(wheel, 12.5);
        Canvas.SetTop(wheel, 10);
        canvas.Children.Add(wheel);
        // Tilted 45 degrees, like the reference cursor pictures.
        canvas.RenderTransform = new RotateTransform(-45, 15, 19);
        return canvas;
    }


    /// <summary>Mouse-pointer arrow (white, black outline), the classic
    /// "operate" symbol; naturally tilted like a real cursor.</summary>
    private static Canvas CursorIcon()
    {
        var canvas = new Canvas { Width = 30, Height = 38 };
        var arrow = new System.Windows.Shapes.Polygon
        {
            Fill = Brushes.White,
            Stroke = Brushes.Black,
            StrokeThickness = 2.4,
            StrokeLineJoin = PenLineJoin.Round,
            Points = new PointCollection
            {
                new(7, 3), new(7, 29), new(13.5, 23.5), new(17, 33),
                new(21, 31.5), new(17.5, 22.5), new(25, 22.5),
            },
        };
        canvas.Children.Add(arrow);
        // Extra tilt so the arrow sits at about 45 degrees.
        canvas.RenderTransform = new RotateTransform(-18, 15, 19);
        return canvas;
    }


    private readonly TranslateTransform _submenuShift = new();
    private double _submenuShiftY;

    /// <summary>Drag the submenu by its title bar up/down (2026-12-30).</summary>
    private void AttachSubmenuDrag(UIElement header)
    {
        bool dragging = false;
        double startY = 0, startShift = 0;
        void Down(double y) { dragging = true; startY = y; startShift = _submenuShiftY; }
        void Move(double y)
        {
            if (!dragging) return;
            _submenuShiftY = Math.Clamp(startShift + (y - startY), -600, 600);
            _submenuShift.Y = _submenuShiftY;
        }
        void Up()
        {
            if (!dragging) return;
            dragging = false;
            if (_submenu != SubmenuKind.None)
            {
                Lang.SubmenuShift[_submenu.ToString()] = _submenuShiftY;
                Lang.Save();
            }
        }
        header.AddHandler(UIElement.PreviewTouchDownEvent,
            new EventHandler<TouchEventArgs>((_, e) =>
            {
                if (IsInsideButton(e.OriginalSource)) return;
                header.CaptureTouch(e.TouchDevice);
                Down(e.GetTouchPoint(this).Position.Y);
            }), true);
        header.AddHandler(UIElement.PreviewTouchMoveEvent,
            new EventHandler<TouchEventArgs>((_, e) => Move(e.GetTouchPoint(this).Position.Y)), true);
        header.AddHandler(UIElement.PreviewTouchUpEvent,
            new EventHandler<TouchEventArgs>((_, e) =>
            {
                header.ReleaseTouchCapture(e.TouchDevice);
                Up();
            }), true);
        header.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler((_, e) =>
            {
                if (IsInsideButton(e.OriginalSource)) return;
                header.CaptureMouse();
                Down(e.GetPosition(this).Y);
            }), true);
        header.AddHandler(UIElement.PreviewMouseMoveEvent,
            new MouseEventHandler((_, e) =>
            {
                if (e.LeftButton == MouseButtonState.Pressed)
                    Move(e.GetPosition(this).Y);
            }), true);
        header.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent,
            new MouseButtonEventHandler((_, _) =>
            {
                header.ReleaseMouseCapture();
                Up();
            }), true);
    }


    private static bool IsInsideButton(object? source)
    {
        var el = source as DependencyObject;
        while (el != null)
        {
            if (el is Button) return true;
            el = VisualTreeHelper.GetParent(el);
        }
        return false;
    }

    private void KeepOnScreen()
    {
        double maxH = Math.Max(240, SystemParameters.WorkArea.Height - 16);
        _strip.MaxHeight = maxH;
        _submenuPanel.MaxHeight = maxH;
        UpdateLayout();
        var work = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : (_expanded ? StripWidth : CircleSize);
        double h = ActualHeight > 0 ? ActualHeight : CircleSize;
        double maxLeft = Math.Max(work.Left + 4, work.Right - w - 4);
        double maxTop = Math.Max(work.Top + 4, work.Bottom - h - 4);
        if (double.IsNaN(Left) || Left < work.Left + 4) Left = work.Left + 4;
        if (Left > maxLeft) Left = maxLeft;
        if (double.IsNaN(Top) || Top < work.Top + 4) Top = work.Top + 4;
        if (Top > maxTop) Top = maxTop;
    }

    // ---- Building blocks ----

    private UIElement HeaderRow()
    {
        var drag = new TextBlock
        {
            Text = "⠿1.0.5",
            FontSize = 12,
            Foreground = Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            Cursor = Cursors.SizeAll,
            ToolTip = Lang.T("圖層筆 ChalkLayer 1.0.5（拖曳移動工具列）", "ChalkLayer 1.0.5 (drag to move)"),
        };
        EnableDrag(drag);
        var exit = MakeButton("✕", () => _c.Exit());
        exit.Width = 30;
        exit.Height = 30;
        exit.FontWeight = FontWeights.Bold;
        exit.FontSize = 15;
        exit.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xCD, 0xD2));
        exit.ToolTip = Lang.T("結束程式", "Exit");

        var grid = new Grid { Margin = new Thickness(2, 5, 5, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(drag, 0);
        Grid.SetColumn(exit, 1);
        grid.Children.Add(drag);
        grid.Children.Add(exit);
        return grid;
    }

    private Button ToolStripButton(string icon, string tooltip, ToolKind tool, string? iconColor = null)
    {
        var btn = StripButton(icon, "", () => { CloseSubmenu(); _c.SetTool(tool); },
            iconColor: iconColor, tooltip: tooltip);
        _toolButtons[tool] = btn;
        return btn;
    }

    private static UIElement HalfRow(Button left, Button right)
    {
        var grid = new UniformGrid { Columns = 2 };
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private static StackPanel TwoLine(string icon, string label, double iconSize, double labelSize,
        Brush? foreground = null, Brush? iconColor = null)
    {
        var panel = new StackPanel();
        if (icon.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = icon,
                FontSize = iconSize,
                FontWeight = FontWeights.Bold,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = iconColor ?? foreground ?? Brushes.Black,
            });
        if (label.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = label,
                // Long English labels shrink instead of clipping; the main
                // panel width stays fixed in both languages.
                FontSize = label.Length > 7 ? Math.Min(labelSize, 9)
                    : label.Length > 5 ? Math.Min(labelSize, 10) : labelSize,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = foreground ?? Brushes.Black,
            });
        return panel;
    }

    private static Button StripButton(string icon, string label, Action onClick,
        double height = 36, string? iconColor = null, string? tooltip = null,
        double iconSize = 19, double labelSize = 12)
    {
        var btn = MakeButton("", onClick);
        btn.Content = TwoLine(icon, label, iconSize, labelSize,
            iconColor: iconColor != null
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(iconColor))
                : null);
        btn.Height = height;
        btn.ToolTip = tooltip ?? label;
        return btn;
    }

    private static Button SubmenuButton(string text, Action onClick)
    {
        var btn = MakeButton(text, onClick);
        btn.Height = 44;
        btn.FontSize = 14;
        btn.HorizontalContentAlignment = HorizontalAlignment.Left;
        btn.Padding = new Thickness(8, 0, 2, 0);
        return btn;
    }

    private static StackPanel IconLabel(ToolKind tool, string label)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(ShapeIcon(tool, 40, 26));
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        });
        return row;
    }

    /// <summary>Drawn paint-bucket icon: handle, trapezoid body, paint
    /// surface and a drip (the 🪣 emoji rendered too plainly).</summary>
    private static Canvas BucketIcon(double w, double h)
    {
        var canvas = new Canvas
        {
            Width = w, Height = h,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        double cx = w / 2;
        var outline = new SolidColorBrush(Color.FromRgb(0x37, 0x47, 0x4F));
        var body = new SolidColorBrush(Color.FromRgb(0x90, 0xA4, 0xAE));
        var paint = new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35));
        // Handle: arc over the top.
        var handle = new System.Windows.Shapes.Path
        {
            Stroke = outline, StrokeThickness = 2.2,
            Data = new PathGeometry(new[]
            {
                new PathFigure(new Point(cx - w * 0.30, h * 0.34), new PathSegment[]
                {
                    new ArcSegment(new Point(cx + w * 0.30, h * 0.34),
                        new Size(w * 0.30, h * 0.34), 0, false,
                        SweepDirection.Clockwise, true),
                }, false),
            }),
        };
        canvas.Children.Add(handle);
        // Body: trapezoid, wider at the top.
        var bucket = new Polygon
        {
            Points = new PointCollection
            {
                new(cx - w * 0.34, h * 0.32), new(cx + w * 0.34, h * 0.32),
                new(cx + w * 0.26, h * 0.94), new(cx - w * 0.26, h * 0.94),
            },
            Fill = body, Stroke = outline, StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round,
        };
        canvas.Children.Add(bucket);
        // Paint surface ellipse at the rim.
        var surface = new Ellipse
        {
            Width = w * 0.68, Height = h * 0.20, Fill = paint,
            Stroke = outline, StrokeThickness = 1.6,
        };
        Canvas.SetLeft(surface, cx - w * 0.34);
        Canvas.SetTop(surface, h * 0.22);
        canvas.Children.Add(surface);
        // Drip running down the front.
        var drip = new Polygon
        {
            Points = new PointCollection
            {
                new(cx - 2.5, h * 0.38), new(cx + 2.5, h * 0.38),
                new(cx + 2.5, h * 0.62), new(cx, h * 0.74), new(cx - 2.5, h * 0.62),
            },
            Fill = paint,
        };
        canvas.Children.Add(drip);
        return canvas;
    }

    /// <summary>Drawn shape icon (glyphs render at wildly different sizes).</summary>
    private static Canvas ShapeIcon(ToolKind tool, double w, double h)
    {
        var canvas = new Canvas
        {
            Width = w,
            Height = h,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#37474F"));
        double t = 2.6; // stroke thickness
        Line Seg(double x1, double y1, double x2, double y2, double thick = 0) => new()
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = brush, StrokeThickness = thick > 0 ? thick : t,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        };
        void Add(UIElement el, double x = 0, double y = 0)
        {
            Canvas.SetLeft(el, x);
            Canvas.SetTop(el, y);
            canvas.Children.Add(el);
        }
        double cx = w / 2, cy = h / 2;
        switch (tool)
        {
            case ToolKind.Line:
                Add(Seg(4, h - 4, w - 4, 4));
                break;
            case ToolKind.Rectangle:
                Add(new Rectangle { Width = w - 8, Height = h - 10, Stroke = brush, StrokeThickness = t }, 4, 5);
                break;
            case ToolKind.Square:
                double sq = h - 6;
                Add(new Rectangle { Width = sq, Height = sq, Stroke = brush, StrokeThickness = t }, cx - sq / 2, 3);
                break;
            case ToolKind.Triangle:
                Add(new Polygon
                {
                    Points = new PointCollection
                    {
                        new(cx, 3), new(4, h - 3), new(w - 4, h - 3),
                    },
                    Stroke = brush, StrokeThickness = t, StrokeLineJoin = PenLineJoin.Round,
                });
                break;
            case ToolKind.Ellipse:
                Add(new Ellipse { Width = w - 6, Height = h - 10, Stroke = brush, StrokeThickness = t }, 3, 5);
                break;
            case ToolKind.Circle:
            case ToolKind.CircleCenter:
                double d = h - 4;
                Add(new Ellipse { Width = d, Height = d, Stroke = brush, StrokeThickness = t }, cx - d / 2, 2);
                if (tool == ToolKind.CircleCenter)
                    Add(new Ellipse { Width = 5, Height = 5, Fill = brush }, cx - 2.5, cy - 2.5);
                break;
            case ToolKind.Angle:
                Add(Seg(6, h - 4, w - 4, h - 4));
                Add(Seg(6, h - 4, w - 10, 4));
                break;
            case ToolKind.Arrow:
            case ToolKind.DoubleArrow:
                double ay = cy;
                Add(Seg(tool == ToolKind.DoubleArrow ? 8 : 4, ay,
                        tool == ToolKind.DoubleArrow ? w - 8 : w - 4, ay, 3.2));
                Add(new Polygon
                {
                    Points = new PointCollection
                    {
                        new(w - 2, ay), new(w - 13, ay - 6), new(w - 13, ay + 6),
                    },
                    Fill = brush,
                });
                if (tool == ToolKind.DoubleArrow)
                    Add(new Polygon
                    {
                        Points = new PointCollection
                        {
                            new(2, ay), new(13, ay - 6), new(13, ay + 6),
                        },
                        Fill = brush,
                    });
                break;
            case ToolKind.Table:
                Add(new Rectangle { Width = w - 8, Height = h - 6, Stroke = brush, StrokeThickness = t }, 4, 3);
                Add(Seg(cx, 3, cx, h - 3));
                Add(Seg(4, cy, w - 4, cy));
                break;
            default:
                // Wavy freehand line: the shapes-menu entry icon.
                Add(new System.Windows.Shapes.Path
                {
                    Stroke = brush, StrokeThickness = 3,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Data = new PathGeometry(new[]
                    {
                        new PathFigure(new Point(2, cy - 3), new PathSegment[]
                        {
                            new BezierSegment(new Point(w * 0.35, cy - 8),
                                new Point(w * 0.55, cy + 9), new Point(w * 0.72, cy + 6), true),
                            new BezierSegment(new Point(w * 0.85, cy + 4),
                                new Point(w - 4, cy - 4), new Point(w - 2, cy - 7), true),
                        }, false),
                    }),
                });
                break;
        }
        return canvas;
    }


    private static FrameworkElementFactory BuildColorButtonTree()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetBinding(Border.BackgroundProperty,
            new System.Windows.Data.Binding("Background")
            { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderBrushProperty,
            new System.Windows.Data.Binding("BorderBrush")
            { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderThicknessProperty,
            new System.Windows.Data.Binding("BorderThickness")
            { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty,
            HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty,
            VerticalAlignment.Center);
        border.AppendChild(presenter);
        return border;
    }

    private static Button MakeButton(string text, Action? onClick = null)
    {
        var btn = new Button
        {
            Content = text,
            Height = 38,
            FontSize = 14,
            Margin = new Thickness(2),
            Padding = new Thickness(2, 0, 2, 0),
            Focusable = false, // keep keyboard focus on the toolbar window for shortcuts
            Cursor = Cursors.Hand,
            // Plain template for every button: the default template paints
            // hover/pressed light blue over Background, hiding the color
            // button's chosen color, the mode button's pink/green, swatches
            // and selected states (2026-12-31 field report).
            Template = new ControlTemplate(typeof(Button))
            {
                VisualTree = BuildColorButtonTree(),
            },
        };
        if (onClick != null)
        {
            // Touch directly, not via promoted mouse Click: on the big
            // touchscreen a tap on these small buttons often drifted outside
            // the bounds before release (cancelling Click) or waited on
            // press-and-hold recognition, so the panel needed many taps or a
            // long press (2026-12-28 field report; writing itself was fine).
            // Capture the touch and fire on release wherever the finger is.
            bool touchPressed = false;
            long lastTouchFireTick = 0;
            btn.Click += (_, _) =>
            {
                if (Environment.TickCount64 < _suppressClickUntil) return;
                // A touch tap sometimes still promotes to a mouse Click
                // despite Handled, firing the action twice: a submenu toggle
                // then opens and instantly closes (2026-12-28 field report:
                // 「更多」 sometimes opens, sometimes vanishes at once).
                // Ignore Clicks that follow a touch fire within 800ms.
                if (Environment.TickCount64 - lastTouchFireTick < 800) return;
                onClick();
            };
            btn.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (Environment.TickCount64 - lastTouchFireTick < 800)
                    e.Handled = true; // promoted mouse press after a touch tap
            };
            btn.PreviewTouchDown += (_, e) =>
            {
                if (!btn.IsEnabled) return;
                touchPressed = true;
                btn.CaptureTouch(e.TouchDevice);
                e.Handled = true;
            };
            btn.PreviewTouchUp += (_, e) =>
            {
                if (!touchPressed) return;
                touchPressed = false;
                btn.ReleaseTouchCapture(e.TouchDevice);
                e.Handled = true;
                if (btn.IsEnabled && Environment.TickCount64 >= _suppressClickUntil)
                {
                    lastTouchFireTick = Environment.TickCount64;
                    onClick();
                }
            };
            btn.LostTouchCapture += (_, _) => touchPressed = false;
        }
        return btn;
    }

    /// <summary>Label + minus/plus row for the table rows/columns setting.</summary>
    private Grid StepperRow(string label, Func<TextBlock> makeLabel, bool isRows)
    {
        var text = makeLabel();
        text.Text = label;
        text.FontSize = 14;
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Margin = new Thickness(6, 0, 0, 0);
        var minus = MakeButton("－", () => _c.AdjustTable(isRows ? -1 : 0, isRows ? 0 : -1));
        var plus = MakeButton("＋", () => _c.AdjustTable(isRows ? 1 : 0, isRows ? 0 : 1));
        minus.Height = plus.Height = 38;
        minus.FontSize = plus.FontSize = 16;
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        Grid.SetColumn(text, 0);
        Grid.SetColumn(minus, 1);
        Grid.SetColumn(plus, 2);
        grid.Children.Add(text);
        grid.Children.Add(minus);
        grid.Children.Add(plus);
        return grid;
    }

    /// <summary>
    /// Drag the toolbar by the collapsed circle / drag handle; a plain tap
    /// still activates (onTap). Mouse and touch are both handled explicitly:
    /// touch does not reliably promote to mouse-move during a drag, and
    /// Button.Click proved unreliable after capture handling, which left
    /// the collapsed circle unable to reopen the panel or be moved.
    /// Positions are tracked in screen coordinates.
    /// </summary>
    private void EnableDrag(UIElement element, Action? onTap = null)
    {
        Point startScreen = default;
        double startLeft = 0, startTop = 0;
        bool dragging = false;
        bool pressed = false;

        void Press(Point screen)
        {
            startScreen = screen;
            startLeft = Left;
            startTop = Top;
            dragging = false;
            pressed = true;
        }

        void Move(Point screen)
        {
            if (!pressed) return;
            double dx = screen.X - startScreen.X, dy = screen.Y - startScreen.Y;
            if (!dragging && dx * dx + dy * dy < 64) return; // <8px = tap
            dragging = true;
            Left = startLeft + dx;
            Top = startTop + dy;
        }

        void Release()
        {
            pressed = false;
            if (dragging)
            {
                KeepOnScreen();
                BringToFront();
            }
            else
            {
                onTap?.Invoke();
            }
            dragging = false;
        }

        element.MouseLeftButtonDown += (_, e) =>
        {
            Press(PointToScreen(e.GetPosition(this)));
            element.CaptureMouse();
        };
        element.MouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                Move(PointToScreen(e.GetPosition(this)));
        };
        element.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!pressed) return;
            e.Handled = true; // tap/drag fully handled here, no Button.Click
            element.ReleaseMouseCapture();
            Release();
        };
        element.TouchDown += (_, e) =>
        {
            Press(PointToScreen(e.GetTouchPoint(this).Position));
            element.CaptureTouch(e.TouchDevice);
            e.Handled = true;
        };
        element.TouchMove += (_, e) =>
        {
            Move(PointToScreen(e.GetTouchPoint(this).Position));
            e.Handled = true;
        };
        element.TouchUp += (_, e) =>
        {
            if (!pressed) return;
            element.ReleaseTouchCapture(e.TouchDevice);
            Release();
            e.Handled = true;
        };
    }
}
