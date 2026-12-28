using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ChalkLayer;

/// <summary>
/// Floating toolbar (v1.0.2, compact strip).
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
        Title = "圖層筆工具列";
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
        }, height: 36);
        _shapeButton = StripButton("◯", "", () => ToggleSubmenu(SubmenuKind.Shapes), tooltip: "圖形", iconSize: 24,
            iconColor: "#546E7A");
        _colorButton = StripButton("🎨", "", () => ToggleSubmenu(SubmenuKind.Colors), tooltip: "顏色");
        _widthButton = StripButton("━", "", () => ToggleSubmenu(SubmenuKind.Widths), height: 44);
        _moreButton = StripButton("●●●", "", () => ToggleSubmenu(SubmenuKind.More), tooltip: "更多", iconSize: 11);

        _pageLabel = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        };

        var stack = new StackPanel { Margin = new Thickness(4, 2, 4, 4) };
        stack.Children.Add(_modeButton);
        stack.Children.Add(HalfRow(
            ToolStripButton("🖊", "筆", ToolKind.Pen, "#1565C0"),
            ToolStripButton("✒", "鋼筆", ToolKind.Fountain, "#4E342E")));
        _eraserButton = StripButton("🧽", "", () =>
        {
            // Tapping eraser activates it right away with the last chosen
            // kind (default precise); the submenu is only for switching kind,
            // ignoring it still leaves the eraser active, not the pen.
            _c.SetEraserMode(_c.EraserMode);
            ToggleSubmenu(SubmenuKind.Eraser);
        }, height: 44, iconColor: "#F9A825", tooltip: "橡皮擦");
        _toolButtons[ToolKind.Eraser] = _eraserButton;
        stack.Children.Add(HalfRow(
            ToolStripButton("🖍", "螢光筆", ToolKind.Highlighter, "#EC407A"),
            _eraserButton));
        var lassoButton = StripButton("⬚", "", () =>
        {
            // Already lassoing with a selection: reopen the selection actions.
            if (_c.Tool == ToolKind.Lasso && _c.SelectedCount > 0)
                ToggleSubmenu(SubmenuKind.Selection);
            else { CloseSubmenu(); _c.SetTool(ToolKind.Lasso); }
        }, iconColor: "#8E24AA", tooltip: "圈選", iconSize: 26);
        _toolButtons[ToolKind.Lasso] = lassoButton;
        stack.Children.Add(HalfRow(lassoButton, _shapeButton));
        stack.Children.Add(HalfRow(_colorButton, _widthButton));
        stack.Children.Add(_pageLabel);
        _prevPageButton = StripButton("◀", "", () => _c.GoToPage(_c.PageIndex - 1), height: 34, tooltip: "上頁");
        stack.Children.Add(HalfRow(
            _prevPageButton,
            StripButton("▶", "", () => _c.NextPage(), height: 34, tooltip: "下頁（最後一頁按了開新頁）")));
        stack.Children.Add(StripButton("⧉", "", () => ToggleSubmenu(SubmenuKind.Pages), tooltip: "圖層總覽", iconSize: 24,
            height: 36, iconColor: "#37474F"));
        stack.Children.Add(HalfRow(
            StripButton("↩", "", () => _c.Undo(), height: 34, tooltip: "復原"),
            StripButton("↪", "", () => _c.Redo(), height: 34, tooltip: "重做")));
        stack.Children.Add(HalfRow(
            StripButton("📤", "匯出", () => { CloseSubmenu(); _c.ExportScreenPng(); },
                height: 40, tooltip: "匯出含背景的 PNG"),
            StripButton("📥", "匯入", () => { CloseSubmenu(); _c.ImportPng(); },
                height: 40, tooltip: "匯入 PNG 圖片當背景")));
        stack.Children.Add(_moreButton);
        stack.Children.Add(StripButton("", "收合", () => SetExpanded(false), height: 38, labelSize: 16));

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
        var submenuHeader = new Grid { Margin = new Thickness(2, 6, 6, 2) };
        submenuHeader.ColumnDefinitions.Add(new ColumnDefinition());
        submenuHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_submenuTitle, 0);
        Grid.SetColumn(submenuClose, 1);
        submenuHeader.Children.Add(_submenuTitle);
        submenuHeader.Children.Add(submenuClose);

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
        SubmenuKind.Shapes or SubmenuKind.Colors or SubmenuKind.More
            or SubmenuKind.Selection => 392,
        _ => SubmenuWidth,
    };

    private double StripLeft =>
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
                _submenuTitle.Text = "圖形（拖曳畫出）";
                // Single two-column grid; layout set by the user 2026-12-28.
                var shapeGrid = new UniformGrid { Columns = 2 };
                Button ShapeBtn(string label, ToolKind tool)
                {
                    var btn = SubmenuButton(label, () => { CloseSubmenu(); _c.SetTool(tool); });
                    btn.Content = IconLabel(tool, label);
                    _toolButtons[tool] = btn;
                    return btn;
                }
                shapeGrid.Children.Add(ShapeBtn("直線", ToolKind.Line));
                shapeGrid.Children.Add(ShapeBtn("矩形", ToolKind.Rectangle));
                shapeGrid.Children.Add(ShapeBtn("正方形", ToolKind.Square));
                shapeGrid.Children.Add(ShapeBtn("正三角形", ToolKind.Triangle));
                shapeGrid.Children.Add(ShapeBtn("橢圓", ToolKind.Ellipse));
                shapeGrid.Children.Add(ShapeBtn("正圓", ToolKind.Circle));
                shapeGrid.Children.Add(ShapeBtn("正圓＋圓心", ToolKind.CircleCenter));
                shapeGrid.Children.Add(ShapeBtn("角度", ToolKind.Angle));
                shapeGrid.Children.Add(StepperRow("橫欄",
                    () => _tableColsLabel = new TextBlock(), isRows: false));
                var bucketBtn = SubmenuButton("油漆桶",
                    () => { CloseSubmenu(); _c.SetTool(ToolKind.Bucket); });
                var bucketRow = new StackPanel { Orientation = Orientation.Horizontal };
                bucketRow.Children.Add(BucketIcon(40, 26));
                bucketRow.Children.Add(new TextBlock
                {
                    Text = "油漆桶", FontSize = 15,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                });
                bucketBtn.Content = bucketRow;
                bucketBtn.ToolTip = "點圖形工具畫的形狀填色";
                _toolButtons[ToolKind.Bucket] = bucketBtn;
                shapeGrid.Children.Add(bucketBtn);
                shapeGrid.Children.Add(StepperRow("直列",
                    () => _tableRowsLabel = new TextBlock(), isRows: true));
                shapeGrid.Children.Add(ShapeBtn("箭頭線", ToolKind.Arrow));
                shapeGrid.Children.Add(ShapeBtn("表格（拖曳）", ToolKind.Table));
                shapeGrid.Children.Add(ShapeBtn("雙箭頭線", ToolKind.DoubleArrow));
                _submenuContent.Children.Add(shapeGrid);
                break;

            case SubmenuKind.Colors:
                _submenuTitle.Text = "顏色（12 色）";
                _colorButtons.Clear();
                var grid = new UniformGrid { Columns = 2 };
                foreach (var (name, hex) in new[]
                {
                    // Classic pure colours (red/yellow/green/blue/black) as
                    // in the teacher's reference swatches.
                    ("紅", "#FF0000"), ("橙", "#FB8C00"), ("黃", "#FFFF00"), ("綠", "#00FF00"),
                    ("青", "#00ACC1"), ("藍", "#0000FF"), ("紫", "#8E24AA"), ("粉", "#EC407A"),
                    ("棕", "#6D4C41"), ("黑", "#000000"), ("灰", "#757575"), ("白", "#FFFFFF"),
                })
                {
                    var btn = MakeButton(name, () => { CloseSubmenu(); _c.SetColor(hex); });
                    btn.Height = 36;
                    btn.FontSize = 14;
                    btn.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                    btn.Foreground = hex is "#FFFFFF" or "#FFFF00" or "#00FF00" ? Brushes.Black : Brushes.White;
                    btn.BorderBrush = Brushes.Gray;
                    _colorButtons[hex] = btn;
                    grid.Children.Add(btn);
                }
                _submenuContent.Children.Add(grid);
                break;

            case SubmenuKind.Widths:
                _submenuTitle.Text = "筆寬與線型";
                _widthButtons.Clear();
                _widthSliders.Clear();
                _dashButtons.Clear();
                foreach (var (group, widths, sliderMin, sliderMax) in new[]
                {
                    ("細", new[] { 2.0, 3.0, 4.0 }, 1.0, 5.0),
                    ("中", new[] { 5.0, 7.0, 9.0 }, 6.0, 12.0),
                    ("粗", new[] { 13.0, 16.0, 20.0 }, 13.0, 30.0),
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
                    ("━━ 實", 0), ("┅┅ 虛", 1), ("···· 點", 2),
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
                _submenuTitle.Text = $"圖層總覽（共 {_c.PageCount} 頁，點選跳頁）";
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
                        Text = i == _c.PageIndex ? $"第 {i + 1} 頁（目前）" : $"第 {i + 1} 頁",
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
                _submenuTitle.Text = "圖層筆 ChalkLayer 1.0.2";
                var moreGrid = new UniformGrid { Columns = 2 };
                // Row-major fill; order set by the user 2026-12-28:
                // left column 匯出黑板筆跡/平滑/全選/清除/結束，
                // right column 匯入黑板筆跡/隱藏/操作保留/黑板底色/黑板模式.
                moreGrid.Children.Add(SubmenuButton("📤　匯出黑板筆跡",
                    () => { CloseSubmenu(); _c.SaveSession(); }));
                moreGrid.Children.Add(SubmenuButton("📥　匯入黑板筆跡",
                    () => { CloseSubmenu(); _c.LoadSession(); }));
                _smoothingButton = SubmenuButton("〰　筆跡平滑：強", () => _c.CycleSmoothing());
                moreGrid.Children.Add(_smoothingButton);
                _hideButton = SubmenuButton("👁　隱藏書寫層", () => _c.ToggleOverlayVisible());
                moreGrid.Children.Add(_hideButton);
                moreGrid.Children.Add(SubmenuButton("◎　全選筆跡",
                    () => { CloseSubmenu(); _c.SelectAll(); }));
                _operateInkButton = SubmenuButton("☐　操作時保留書寫層", () => _c.ToggleKeepInkInOperate());
                moreGrid.Children.Add(_operateInkButton);
                moreGrid.Children.Add(SubmenuButton("🗑　清除本頁",
                    () => { CloseSubmenu(); _c.ClearPage(); }));
                _blackboardColorButton = SubmenuButton("🎨　黑板底色：深綠",
                    () => _c.CycleBlackboardColor());
                moreGrid.Children.Add(_blackboardColorButton);
                moreGrid.Children.Add(SubmenuButton("🖼　移除背景圖",
                    () => { CloseSubmenu(); _c.RemoveBackgroundImage(); }));
                _blackboardButton = SubmenuButton("⬛　黑板模式", () => _c.ToggleBlackboard());
                moreGrid.Children.Add(_blackboardButton);
                var exit = SubmenuButton("✕　結束程式", () => { CloseSubmenu(); _c.Exit(); });
                exit.FontWeight = FontWeights.Bold;
                exit.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xCD, 0xD2));
                moreGrid.Children.Add(exit);
                _submenuContent.Children.Add(moreGrid);
                break;

            case SubmenuKind.Eraser:
                _submenuTitle.Text = "橡皮擦（三種）";
                foreach (var (label, mode) in new[]
                {
                    ("🧽　皮擦（畫到才擦）", EraserMode.Precise),
                    ("⬚　區擦（框內擦掉）", EraserMode.Block),
                    ("🎯　點擦（連同色一起擦）", EraserMode.Connected),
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
                _submenuTitle.Text = $"選取（{_c.SelectedCount} 筆）";
                _submenuContent.Children.Add(new TextBlock
                {
                    Text = "拖框內移動、拉右下角縮放、拉上方 ⟳ 旋轉",
                    FontSize = 11,
                    Foreground = Brushes.Gray,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 0, 4, 6),
                });
                var selGrid = new UniformGrid { Columns = 2 };
                selGrid.Children.Add(SubmenuButton("⧉　複製", () => _c.CopySelection()));
                _pasteButton = SubmenuButton("📋　貼上", () => _c.PasteClipboard());
                selGrid.Children.Add(_pasteButton);
                selGrid.Children.Add(SubmenuButton("⧉＋　複製一份", () => _c.DuplicateSelection()));
                selGrid.Children.Add(SubmenuButton("🔍＋　放大", () => _c.ScaleSelection(1.25)));
                selGrid.Children.Add(SubmenuButton("🔍－　縮小", () => _c.ScaleSelection(0.8)));
                selGrid.Children.Add(SubmenuButton("⟳　旋轉 15°", () => _c.RotateSelection(15)));
                selGrid.Children.Add(SubmenuButton("⟲　旋轉 -15°", () => _c.RotateSelection(-15)));
                var delete = SubmenuButton("🗑　刪除選取",
                    () => { CloseSubmenu(); _c.DeleteSelection(); });
                delete.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xCD, 0xD2));
                selGrid.Children.Add(delete);
                selGrid.Children.Add(SubmenuButton("✕　取消選取",
                    () => { CloseSubmenu(); _c.ClearSelection(); }));
                _submenuContent.Children.Add(selGrid);
                break;
        }
    }

    // ---- State / layout ----

    public void RefreshState()
    {
        bool write = _c.WriteMode;
        // Mode must be unmistakable: colour + wording on circle and strip.
        _circleLabel.Text = write ? "✏\n書寫中" : "👆\n操作中";
        _circle.Background = new SolidColorBrush(write
            ? Color.FromRgb(0xE5, 0x39, 0x35)
            : Color.FromRgb(0x2E, 0x7D, 0x32));
        _modeButton.Content = TwoLine(write ? "🖱" : "✏", "", 22, 13);
        _modeButton.Background = new SolidColorBrush(write
            ? Color.FromRgb(0xFF, 0xCD, 0xD2)
            : Color.FromRgb(0xC8, 0xE6, 0xC9));
        _modeButton.ToolTip = write ? "書寫模式：可寫。點此切操作模式翻電子書"
                                    : "操作模式：不能寫。點此切書寫模式";
        _pageLabel.Text = $"{_c.PageIndex + 1}/{_c.PageCount} 頁";
        if (_prevPageButton != null) _prevPageButton.IsEnabled = _c.PageIndex > 0;
        // Shape button icon follows the selected shape.
        var (shapeIcon, shapeName) = _c.Tool switch
        {
            ToolKind.Line => ("╱", "直線"),
            ToolKind.Rectangle => ("▭", "矩形"),
            ToolKind.Square => ("⬜", "正方形"),
            ToolKind.Triangle => ("△", "正三角形"),
            ToolKind.Ellipse => ("⬭", "橢圓"),
            ToolKind.Circle => ("◯", "正圓"),
            ToolKind.CircleCenter => ("◎", "正圓＋圓心"),
            ToolKind.Angle => ("∠", "角度"),
            ToolKind.Arrow => ("➜", "箭頭線"),
            ToolKind.DoubleArrow => ("↔", "雙箭頭線"),
            ToolKind.Table => ("▦", "表格"),
            ToolKind.Bucket => ("🪣", "油漆桶"),
            _ => ("◯", "圖形"),
        };
        _shapeButton.ToolTip = shapeName;
        _shapeButton.Content = _c.Tool == ToolKind.Bucket
            ? BucketIcon(30, 26)
            : ShapeIcon(
                shapeIcon == "◯" && shapeName == "圖形" ? ToolKind.Circle : _c.Tool, 30, 26);

        var penColor = (Color)ColorConverter.ConvertFromString(_c.PenColorHex);
        _colorButton.Background = new SolidColorBrush(penColor);
        var colorFg = _c.PenColorHex is "#FFFFFF" or "#FFFF00" or "#00FF00" ? Brushes.Black : Brushes.White;
        _colorButton.Content = TwoLine("🎨", "", 20, 12, colorFg);
        string widthName = _c.PenWidth switch
        {
            2 => "細1", 3 => "細2", 4 => "細3",
            5 => "中1", 7 => "中2", 9 => "中3",
            13 => "粗1", 16 => "粗2", 20 => "粗3",
            _ => $"{_c.PenWidth:0}",
        };
        string dashName = _c.LineDash switch { 1 => "虛", 2 => "點", _ => "實" };
        _widthButton.Content = TwoLine(widthName, dashName, 14, 12);
        _widthButton.ToolTip = $"筆寬：{_c.PenWidth:0}（點選粗細、滑動微調與線型）";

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
        if (_tableColsLabel != null) _tableColsLabel.Text = $"橫欄：{_c.TableCols}";
        if (_tableRowsLabel != null) _tableRowsLabel.Text = $"直列：{_c.TableRows}";
        if (_hideButton != null)
            _hideButton.Content = _c.OverlayVisible ? "👁　隱藏書寫層" : "👁　顯示書寫層";
        if (_blackboardButton != null)
            _blackboardButton.Content = _c.Blackboard ? "⬛　關黑板模式" : "⬛　黑板模式";
        if (_blackboardColorButton != null)
            _blackboardColorButton.Content = $"🎨　黑板底色：{_c.BlackboardColorName}";
        if (_operateInkButton != null)
            _operateInkButton.Content = _c.KeepInkInOperate
                ? "☑　操作時保留書寫層"
                : "☐　操作時保留書寫層";
        if (_eraserButton != null)
            _eraserButton.Content = TwoLine("🧽", _c.EraserMode switch
            {
                EraserMode.Block => "區擦",
                EraserMode.Connected => "點擦",
                _ => "皮擦",
            }, 16, 11, iconColor: new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#F9A825")));
        if (_pasteButton != null)
            _pasteButton.IsEnabled = _c.ClipboardCount > 0;
        if (_submenu == SubmenuKind.Selection)
            _submenuTitle.Text = $"選取（{_c.SelectedCount} 筆）";
        if (_smoothingButton != null)
            _smoothingButton.Content = _c.Smoothing switch
            {
                SmoothingKind.Strong => "〰　筆跡平滑：強",
                SmoothingKind.Weak => "〰　筆跡平滑：弱",
                _ => "〰　筆跡平滑：關",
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
            Text = "⠿1.0.2",
            FontSize = 12,
            Foreground = Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            Cursor = Cursors.SizeAll,
            ToolTip = "圖層筆 ChalkLayer 1.0.2（拖曳移動工具列）",
        };
        EnableDrag(drag);
        var exit = MakeButton("✕", () => _c.Exit());
        exit.Width = 30;
        exit.Height = 30;
        exit.FontWeight = FontWeights.Bold;
        exit.FontSize = 15;
        exit.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xCD, 0xD2));
        exit.ToolTip = "結束程式";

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
                FontSize = labelSize,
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
                double dd = h - 4;
                Add(new Ellipse { Width = dd, Height = dd, Stroke = brush, StrokeThickness = t }, cx - dd / 2, 2);
                break;
        }
        return canvas;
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
                if (btn.IsEnabled)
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
