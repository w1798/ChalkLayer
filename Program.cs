using System.IO;
using System.Threading;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ChalkLayer;

/// <summary>
/// 圖層筆 (ChalkLayer) 1.0.2
/// Transparent annotation overlay for teaching on a large touchscreen:
/// write over any e-book / PPT / PDF, switch to operate mode to flip pages.
/// Clean-room implementation; no third-party code or assets.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main()
    {
        // Single instance: a second launch exits silently, no message.
        using var mutex = new Mutex(true, @"Local\ChalkLayer.SingleInstance", out bool createdNew);
        if (!createdNew) return;
        Lang.Load();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var controller = new Controller();
        controller.Start();
        app.Run();
    }
}

public sealed class Controller
{
    private readonly List<PageData> _pages = new() { new PageData() };
    private int _pageIndex;
    // Start in operate mode: the e-book is usable immediately; the teacher
    // opens the toolbar and taps 書寫中 to write.
    private bool _writeMode;
    private bool _overlayVisible = true;
    // By default the ink layer disappears in operate mode; keeping it is an
    // opt-in toggle in the panel （操作時保留書寫圖層）, off unless selected.
    private bool _keepInkInOperate;

    private readonly Stack<List<StrokeData>> _undo = new();
    private readonly Stack<List<StrokeData>> _redo = new();

    private Window _overlay = null!;
    private InkCanvas _canvas = null!;
    private Border _writeFrame = null!;
    private ToolbarWindow _toolbar = null!;

    private PageData CurrentPage => _pages[_pageIndex];

    // Alpha=1 (visually invisible) instead of fully transparent: a layered
    // window whose pixels are all alpha 0 can let mouse clicks fall through
    // at OS level, which looks exactly like "mouse cannot write". Alpha 1
    // keeps the whole overlay hit-testable in write mode.
    internal static readonly Brush NearTransparent = CreateNearTransparent();

    private static Brush CreateNearTransparent()
    {
        var brush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        brush.Freeze();
        return brush;
    }

    public void Start()
    {
        _canvas = new InkCanvas { Page = CurrentPage };
        _canvas.BeforeChange += PushUndoSnapshot;
        // Writing with a submenu still open (e.g. eraser choices ignored)
        // closes it; the selection submenu stays for its actions.
        // Reassert z-order on stroke start: occasionally (language switch
        // rebuilding the toolbar, another topmost app, mode flips) the
        // overlay ends up above the toolbar and ink draws over the panel.
        // Cheap SetWindowPos only, no Topmost toggle (that caused lag).
        _canvas.InputBegan += () =>
        {
            if (_writeMode && _overlay.Topmost) _overlay.Topmost = false;
            if (_toolbar != null) Native.BringToFrontNoActivate(_toolbar);
            _toolbar?.CloseSubmenuForWriting();
        };
        _canvas.SelectionChanged += () =>
        {
            RefreshToolbar();
            // Lassoing something pops the selection actions open beside the strip.
            if (_canvas.SelectedCount > 0) _toolbar?.OpenSelectionSubmenu();
        };

        _writeFrame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(160, 229, 57, 53)),
            BorderThickness = new Thickness(4),
            IsHitTestVisible = false,
        };

        var grid = new Grid();
        grid.Children.Add(_canvas);
        grid.Children.Add(_writeFrame);

        _overlay = new Window
        {
            Title = Lang.T("圖層筆", "ChalkLayer"),
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = NearTransparent,
            Cursor = Cursors.Cross,
            // Not topmost: the toolbar (topmost) must always be above the
            // overlay, or the collapsed circle cannot be tapped/dragged in
            // write mode. ApplyMode only raises it in operate+keep-ink mode.
            Topmost = false,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            Left = 0,
            Top = 0,
            Width = SystemParameters.PrimaryScreenWidth,
            Height = SystemParameters.PrimaryScreenHeight,
            Content = grid,
        };
        // Same no-gesture-delay settings as the canvas, at window level.
        Stylus.SetIsPressAndHoldEnabled(_overlay, false);
        Stylus.SetIsFlicksEnabled(_overlay, false);
        Stylus.SetIsTapFeedbackEnabled(_overlay, false);
        Stylus.SetIsTouchFeedbackEnabled(_overlay, false);
        _overlay.KeyDown += OnKeyDown;
        _overlay.SourceInitialized += (_, _) => ApplyMode();
        // Belt and braces: if the overlay ever gets activated, put the
        // toolbar back on top immediately.
        _overlay.Activated += (_, _) => _toolbar?.BringToFront();
        _overlay.Show();

        _toolbar = new ToolbarWindow(this);
        _toolbar.KeyDown += OnKeyDown;
        // Start with the panel open at the right edge, vertically centred,
        // in write mode (expanding always enters write mode, pen selected),
        // so the teacher can write immediately or tap 操作中 for the e-book.
        // Dragging it elsewhere sticks for the session; restarting resets
        // it to right-centre.
        var work = SystemParameters.WorkArea;
        _toolbar.Left = work.Right - 86;
        _toolbar.Top = work.Top + 8;
        _toolbar.Show();
        _toolbar.SetExpanded(true);
        _toolbar.Left = work.Right - _toolbar.ActualWidth - 8;
        _toolbar.Top = work.Top + Math.Max(0, (work.Height - _toolbar.ActualHeight) / 2);
        _toolbar.KeepOnScreenPublic();
        _toolbar.BringToFront();

        ApplyMode();
        RefreshToolbar();

        // Resolution / monitor / scaling changes mid-lesson must not crash
        // or leave the overlay the wrong size (a known big-screen failure).
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _overlay.Dispatcher.BeginInvoke(() =>
        {
            _overlay.Left = 0;
            _overlay.Top = 0;
            _overlay.Width = SystemParameters.PrimaryScreenWidth;
            _overlay.Height = SystemParameters.PrimaryScreenHeight;
            _canvas.Refresh();
            _toolbar.KeepOnScreenPublic();
            ApplyMode();
        });
    }

    // ---- Mode / visibility ----

    public bool WriteMode => _writeMode;

    public void SetWriteMode(bool write, bool collapse = true)
    {
        _writeMode = write;
        ApplyMode();
        RefreshToolbar();
        // Switching mode via the mode button shrinks the panel back to the
        // circle. Entering write mode by opening the panel keeps it open
        // (collapse: false) so tools can be chosen first.
        if (collapse) _toolbar?.CollapsePanel();
        // Re-raise once layout/show settles: showing the overlay for write
        // mode must never leave it above the collapsed circle, or the panel
        // can never be reopened.
        _overlay.Dispatcher.BeginInvoke(() => _toolbar?.BringToFront());
    }

    private void ApplyMode()
    {
        if (_overlay == null) return;
        // Overlay is topmost only when ink is kept visible in operate mode
        // (so e-book clicks don't bury it); in write mode it stays below
        // the topmost toolbar, guaranteeing the circle is reachable.
        _overlay.Topmost = !_writeMode && _keepInkInOperate;
        Native.SetClickThrough(_overlay, clickThrough: !_writeMode);
        Native.SetNoActivate(_overlay); // overlay never steals focus/z-order (v0.2 panel-click bug)
        _canvas.WritingEnabled = _writeMode;
        _canvas.IsHitTestVisible = _writeMode;
        _overlay.ForceCursor = true;
        _overlay.Cursor = _writeMode ? _canvas.ToolCursor() : Cursors.Arrow;
        // In operate mode the ink layer disappears unless the teacher has
        // turned on 操作時保留書寫圖層 in the panel.
        bool showOverlay = _overlayVisible && (_writeMode || _keepInkInOperate);
        if (showOverlay)
        {
            if (!_overlay.IsVisible) _overlay.Show();
            // Raise above the e-book within the normal band (toolbar stays
            // topmost above it). Without this the overlay can end up behind
            // the e-book after a mode switch and writing appears to do
            // nothing until some other panel action happens.
            if (_writeMode) Native.BringToFrontNoActivate(_overlay);
        }
        else if (_overlay.IsVisible) _overlay.Hide();
        _writeFrame.Visibility = _writeMode && showOverlay ? Visibility.Visible : Visibility.Collapsed;
        // Toolbar is always the topmost of the two, in both modes, so
        // 「結束 ✕」 and the mode toggle stay clickable while writing.
        _toolbar?.BringToFront();
    }

    public void ToggleOverlayVisible()
    {
        _overlayVisible = !_overlayVisible;
        ApplyMode();
        RefreshToolbar();
    }

    public bool OverlayVisible => _overlayVisible;

    /// <summary>Picking a pen / colour / shape / width / dash means the
    /// user wants to write, so a hidden ink layer comes back (2026-12-30).</summary>
    private void EnsureOverlayVisible()
    {
        if (_overlayVisible) return;
        _overlayVisible = true;
        ApplyMode();
    }

    public bool KeepInkInOperate => _keepInkInOperate;

    /// <summary>Opt-in: keep the ink layer visible in operate mode (default off = ink hides).</summary>
    public void ToggleKeepInkInOperate()
    {
        _keepInkInOperate = !_keepInkInOperate;
        if (_keepInkInOperate) _overlayVisible = true; // hidden layer would defeat it
        ApplyMode();
        RefreshToolbar();
    }

    // ---- Tools ----

    public ToolKind Tool => _canvas.Tool;
    public string PenColorHex => _canvas.PenColorHex;
    public double PenWidth => _canvas.PenWidth;

    /// <summary>
    /// Opening the panel means "I want to write": enter write mode
    /// immediately (panel stays open), pen as the default tool. This covers
    /// program start and reopening from the collapsed operate circle.
    /// </summary>
    public void OnToolbarExpanded()
    {
        _canvas.Tool = ToolKind.Pen;
        if (_overlay != null) _overlay.Cursor = _canvas.ToolCursor();
        _canvas.PenKind = ToolKind.Pen;
        _lastPenTool = ToolKind.Pen;
        _canvas.ClearSelection();
        if (!_writeMode) SetWriteMode(true, collapse: false);
        else RefreshToolbar();
    }

    private ToolKind _lastPenTool = ToolKind.Pen;

    public void SetTool(ToolKind tool)
    {
        if (tool is not (ToolKind.Eraser or ToolKind.Lasso)) EnsureOverlayVisible();
        if (tool is ToolKind.Pen or ToolKind.Fountain or ToolKind.Highlighter)
        {
            _lastPenTool = tool;
            _canvas.PenKind = tool;
        }
        _canvas.Tool = tool;
        // The overlay window's cursor wins over the canvas element's, so
        // update it here or the pen cursor never changes with the tool.
        if (_writeMode && _overlay != null) _overlay.Cursor = _canvas.ToolCursor();
        if (tool != ToolKind.Lasso) _canvas.ClearSelection();
        RefreshToolbar();
    }

    public EraserMode EraserMode => _canvas.EraserMode;

    public void SetEraserMode(EraserMode mode)
    {
        _canvas.EraserMode = mode;
        SetTool(ToolKind.Eraser);
    }

    // ---- Lasso selection passthroughs ----

    public int SelectedCount => _canvas.SelectedCount;
    public int ClipboardCount => _canvas.ClipboardCount;
    public void CopySelection() { _canvas.CopySelection(); RefreshToolbar(); }
    public void PasteClipboard() { _canvas.PasteClipboard(); RefreshToolbar(); }
    public void DuplicateSelection() { _canvas.DuplicateSelection(); RefreshToolbar(); }
    public void DeleteSelection() { _canvas.DeleteSelection(); RefreshToolbar(); }
    public void ScaleSelection(double factor) { _canvas.ScaleSelection(factor); RefreshToolbar(); }
    public void RotateSelection(double degrees) { _canvas.RotateSelection(degrees); RefreshToolbar(); }
    public void ClearSelection() { _canvas.ClearSelection(); RefreshToolbar(); }
    public void SelectAll()
    {
        EnsureOverlayVisible();
        _canvas.Tool = ToolKind.Lasso;
        _overlay.Cursor = _canvas.ToolCursor(); // SetTool does this; direct set must too
        _canvas.SelectAll();
        RefreshToolbar();
    }
    public void SetColor(string hex)
    {
        EnsureOverlayVisible();
        _canvas.PenColorHex = hex;
        if (_canvas.Tool is ToolKind.Eraser or ToolKind.Lasso)
        {
            _canvas.Tool = _lastPenTool;
            if (_overlay != null) _overlay.Cursor = _canvas.ToolCursor();
        }
        RefreshToolbar();
    }
    public void SetWidth(double width)
    {
        EnsureOverlayVisible();
        _canvas.PenWidth = width;
        if (_canvas.Tool is ToolKind.Eraser or ToolKind.Lasso)
        {
            _canvas.Tool = _lastPenTool;
            if (_overlay != null) _overlay.Cursor = _canvas.ToolCursor();
        }
        RefreshToolbar();
    }
    public int LineDash => _canvas.LineDash;
    public void SetDash(int dash)
    {
        EnsureOverlayVisible();
        _canvas.LineDash = dash;
        if (_canvas.Tool is ToolKind.Eraser or ToolKind.Lasso)
        {
            _canvas.Tool = _lastPenTool;
            if (_overlay != null) _overlay.Cursor = _canvas.ToolCursor();
        }
        RefreshToolbar();
    }
    public int TableRows => _canvas.TableRows;
    public int TableCols => _canvas.TableCols;
    public void AdjustTable(int rowsDelta, int colsDelta)
    {
        _canvas.TableRows = Math.Clamp(_canvas.TableRows + rowsDelta, 1, 20);
        _canvas.TableCols = Math.Clamp(_canvas.TableCols + colsDelta, 1, 20);
        RefreshToolbar();
    }

    public SmoothingKind Smoothing => _canvas.Smoothing;

    /// <summary>Cycle smoothing 強 → 弱 → 關 so the teacher can compare handwriting feel live.</summary>
    public void CycleSmoothing()
    {
        _canvas.Smoothing = _canvas.Smoothing switch
        {
            SmoothingKind.Strong => SmoothingKind.Weak,
            SmoothingKind.Weak => SmoothingKind.Off,
            _ => SmoothingKind.Strong,
        };
        _canvas.Refresh();
        RefreshToolbar();
    }

    // ---- Pages ----

    public int PageIndex => _pageIndex;
    public int PageCount => _pages.Count;
    public IReadOnlyList<PageData> Pages => _pages;

    /// <summary>Next page; on the last page this creates a new one (1/1 -> 2/2).</summary>
    public void NextPage()
    {
        if (_pageIndex >= _pages.Count - 1) AddPage();
        else GoToPage(_pageIndex + 1);
    }
    public bool Blackboard => CurrentPage.Blackboard;

    /// <summary>Raised before leaving a page (for layer snapshots).</summary>
    public event Action? BeforePageChange;

    public void GoToPage(int index)
    {
        if (Math.Clamp(index, 0, _pages.Count - 1) != _pageIndex)
            BeforePageChange?.Invoke();
        _canvas.ClearSelection();
        _pageIndex = Math.Clamp(index, 0, _pages.Count - 1);
        _canvas.Page = CurrentPage;
        _undo.Clear();
        _redo.Clear();
        ApplyBlackboardBackground();
        _canvas.Refresh();
        RefreshToolbar();
    }

    public void AddPage()
    {
        _pages.Insert(_pageIndex + 1, new PageData
        {
            Blackboard = CurrentPage.Blackboard,
            BlackboardColorHex = CurrentPage.BlackboardColorHex,
        });
        GoToPage(_pageIndex + 1);
    }

    /// <summary>Blackboard backgrounds: black, deep green, white, eye-care cream/green.</summary>
    public static readonly (string Name, string Hex)[] BlackboardColors =
    {
        ("黑", "#141414"), ("深綠", "#1B2A24"), ("白", "#FFFFFF"),
        ("護眼米", "#F5EEDD"), ("護眼綠", "#DCE8D4"),
    };

    public string BlackboardColorName
    {
        get
        {
            string name = BlackboardColors.FirstOrDefault(
                c => c.Hex == CurrentPage.BlackboardColorHex).Name ?? "黑";
            return Lang.English ? name switch
            {
                "深綠" => "Dark green", "白" => "White",
                "護眼米" => "Cream", "護眼綠" => "Pale green", _ => "Black",
            } : name;
        }
    }

    /// <summary>Switch UI language and rebuild the toolbar in place.</summary>
    public void ToggleLanguage()
    {
        // Capture strip position BEFORE flipping: submenu width differs by
        // language, so StripLeft computed after the flip would be off.
        double left = _toolbar.StripLeft, top = _toolbar.Top;
        Lang.English = !Lang.English;
        Lang.Save();
        var old = _toolbar;
        _toolbar = new ToolbarWindow(this);
        _toolbar.KeyDown += OnKeyDown;
        _toolbar.Left = left;
        _toolbar.Top = top;
        _toolbar.Show();
        _toolbar.SetExpanded(true);
        _toolbar.Left = left;
        _toolbar.Top = top;
        _toolbar.KeepOnScreenPublic();
        _toolbar.BringToFront();
        old.Close();
        RefreshToolbar();
    }

    public void ToggleBlackboard()
    {
        EnsureOverlayVisible();
        CurrentPage.Blackboard = !CurrentPage.Blackboard;
        EnsurePenVisible();
        ApplyBlackboardBackground();
        RefreshToolbar();
    }

    /// <summary>Cycle the blackboard background; picking a colour turns the blackboard on.</summary>
    public void CycleBlackboardColor()
    {
        EnsureOverlayVisible();
        int index = Array.FindIndex(BlackboardColors,
            c => c.Hex == CurrentPage.BlackboardColorHex);
        CurrentPage.BlackboardColorHex =
            BlackboardColors[(index + 1) % BlackboardColors.Length].Hex;
        CurrentPage.Blackboard = true;
        EnsurePenVisible();
        ApplyBlackboardBackground();
        RefreshToolbar();
    }

    private void EnsurePenVisible()
    {
        // Keep the pen visible against the background: dark board -> white pen,
        // light board / no board -> dark pen (only when it would be invisible).
        bool darkBoard = CurrentPage.Blackboard
            && CurrentPage.BlackboardColorHex is "#141414" or "#1B2A24";
        if (darkBoard && _canvas.PenColorHex == "#000000") _canvas.PenColorHex = "#FFFFFF";
        if (!darkBoard && _canvas.PenColorHex == "#FFFFFF") _canvas.PenColorHex = "#FF0000";
    }

    private void ApplyBlackboardBackground()
    {
        _overlay.Background = CurrentPage.Blackboard
            ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                CurrentPage.BlackboardColorHex))
            : NearTransparent;
    }

    // ---- Undo / redo / clear ----

    private void PushUndoSnapshot()
    {
        _undo.Push(CurrentPage.Strokes.Select(s => s.Clone()).ToList());
        while (_undo.Count > 50) TrimStack(_undo);
        _redo.Clear();
    }

    private static void TrimStack(Stack<List<StrokeData>> stack)
    {
        var items = stack.ToArray(); // newest first
        stack.Clear();
        for (int i = Math.Min(items.Length, 50) - 1; i >= 0; i--) stack.Push(items[i]);
    }

    public void Undo()
    {
        if (_undo.Count == 0) return;
        _canvas.ClearSelection();
        _redo.Push(CurrentPage.Strokes.Select(s => s.Clone()).ToList());
        CurrentPage.Strokes = _undo.Pop();
        _canvas.Refresh();
    }

    public void Redo()
    {
        if (_redo.Count == 0) return;
        _canvas.ClearSelection();
        _undo.Push(CurrentPage.Strokes.Select(s => s.Clone()).ToList());
        CurrentPage.Strokes = _redo.Pop();
        _canvas.Refresh();
    }

    // No mode switch: clearing must not collapse the panel / leave the layer.
    public void ClearPage()
    {
        EnsureOverlayVisible();
        ClearPageCore();
    }

    private void ClearPageCore()
    {
        if (CurrentPage.Strokes.Count == 0) return;
        var answer = MessageBox.Show(_toolbar, Lang.T("清除本頁所有筆跡？（清除後可用「復原」救回）", "Clear all ink on this page? (Undo can restore)"),
            Lang.T("圖層筆", "ChalkLayer"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        PushUndoSnapshot();
        _canvas.ClearSelection();
        CurrentPage.Strokes.Clear();
        _canvas.Refresh();
    }

    // ---- Export / session ----


    /// <summary>All exports go to Desktop\圖層筆匯出專區 (created if
    /// missing), one folder for PNG and ink JSON (user, 2026-12-31).</summary>
    private string ExportDir(bool ask = true)
    {
        // First export asks where (default Desktop\圖層筆匯出專區);
        // the choice is saved and never asked again (user, 2026-12-31).
        if (string.IsNullOrEmpty(Lang.ExportDir) && ask)
        {
            string fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Lang.T("圖層筆匯出專區", "ChalkLayer Exports"));
            Directory.CreateDirectory(fallback); // dialog errors on a missing folder
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = Lang.T("選擇匯出資料夾（之後不再詢問）",
                               "Choose export folder (asked only once)"),
                InitialDirectory = Environment.GetFolderPath(
                    Environment.SpecialFolder.Desktop),
                FolderName = fallback,
            };
            Lang.ExportDir = dialog.ShowDialog(_toolbar) == true
                ? dialog.FolderName : fallback;
            // Chose somewhere else: remove the pre-created default folder
            // if it is still empty, so no manual cleanup (2026-12-31).
            if (!string.Equals(Lang.ExportDir, fallback,
                    StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(fallback) &&
                !Directory.EnumerateFileSystemEntries(fallback).Any())
                Directory.Delete(fallback);
            Lang.Save();
        }
        if (string.IsNullOrEmpty(Lang.ExportDir))
            return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        Directory.CreateDirectory(Lang.ExportDir);
        return Lang.ExportDir;
    }

    private string UniqueExportPath(string fileName)
    {
        string dir = ExportDir();
        string path = Path.Combine(dir, fileName);
        if (!File.Exists(path)) return path;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 2; ; i++)
        {
            path = Path.Combine(dir, $"{stem}-{i}{ext}");
            if (!File.Exists(path)) return path;
        }
    }

    /// <summary>Auto-dismissing toast, no OK button to press.</summary>
    private void ShowToast(string message)
    {
        var toast = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(230, 33, 33, 33)),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(18, 10, 18, 10),
                Child = new TextBlock
                {
                    Text = message, Foreground = Brushes.White, FontSize = 15,
                },
            },
        };
        toast.Loaded += (_, _) =>
        {
            toast.Left = (SystemParameters.PrimaryScreenWidth - toast.ActualWidth) / 2;
            toast.Top = SystemParameters.PrimaryScreenHeight - toast.ActualHeight - 60;
            Native.SetNoActivate(toast);
        };
        toast.Show();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        timer.Tick += (_, _) => { timer.Stop(); toast.Close(); };
        timer.Start();
    }


    public void ShowToastPublic(string message) => ShowToast(message);

    /// <summary>In-app help (More menu), bilingual, works offline.</summary>
    public void ShowHelp()
    {
        string text = Lang.T(
@"圖層筆 ChalkLayer 操作說明

【模式】
・點圓圈展開面板＝書寫模式；點指標鍵＝操作模式（面板收成圓圈，可操作底下程式）。
・操作時保留書寫圖層：勾選後切操作模式筆跡仍顯示。

【工具】
・筆／鋼筆／螢光筆：三種筆，游標圖案不同；螢光筆也能畫圖形、虛線、點線。
・皮擦（畫到才擦）／區擦（框內擦掉）／點擦（同色一起擦）。
・圈選：框選筆跡後可移動、縮放、複製、刪除、取消。
・圖形：直線、矩形、正方形、三角形、橢圓、正圓、角度、箭頭、表格、油漆桶（填圖形內部）。
・顏色／筆寬：選色、粗細、實線／虛線／點線。

【圖層（頁）】
・上／下頁切換圖層，最後一頁按下一頁新增；圖層總覽看全部縮圖。
・黑板模式：整頁底色書寫，底色可換。

【匯出／匯入】
・主面板匯出＝PNG（含目前畫面）；匯入＝圖片當本頁背景。
・更多裡匯出／匯入書寫圖層筆跡＝.ink.json，可再編輯。
・第一次匯出詢問儲存資料夾（預設桌面「圖層筆匯出專區」），之後不再問；要改按「重置儲存位置」。

【面板】
・長按拖曳可調主面板與各選單順序；副面板拖標題列可移動，位置會記住。
・重置面板順序／重置面板位置在「更多」裡。

【快捷鍵】
・Esc：取消選取；沒選取時切回操作模式
・Ctrl+Z 復原、Ctrl+Y 重做
・Ctrl+C 複製選取、Ctrl+V 貼上、Ctrl+D 複製一份、Ctrl+A 全選
・Delete：刪除選取
・L 圈選、E 橡皮擦、P 筆、B 黑板模式開關
・PageUp／PageDown：上／下圖層
・全域（程式不在前景也能用）：Ctrl+Alt+W 書寫／操作切換、Ctrl+Alt+P 展開面板、Ctrl+Alt+Q 結束程式",
@"ChalkLayer Help

[Modes]
- Tap the circle to open the panel (writing mode); tap the cursor button for operate mode.
- Keep ink in operate mode: ink stays visible while operating.

[Tools]
- Pen / Fountain / Highlighter, each with its own cursor; highlighter also draws shapes and dashed lines.
- Erasers: Precise (touched), Block (inside box), Tap (same color).
- Lasso: move, resize, duplicate, delete, cancel.
- Shapes: line, rectangle, square, triangle, ellipse, circle, angle, arrows, table, bucket fill.
- Color / Width: color, thickness, solid / dashed / dotted.

[Layers (pages)]
- Previous/next page switches layers; next on the last page adds one. Overview shows thumbnails.
- Blackboard mode with changeable board color.

[Export / Import]
- Panel Export = PNG with screen; Import = picture as page background.
- More > Export/Import ink layer = .ink.json, editable later.
- First export asks for a folder (default Desktop); use Reset export folder to change it.

[Panel]
- Long-press drag reorders the panel and menus; drag submenu title bars to move them.
- Reset panel order / positions are in More.

[Shortcuts]
- Esc: cancel selection; otherwise back to operate mode
- Ctrl+Z undo, Ctrl+Y redo
- Ctrl+C copy, Ctrl+V paste, Ctrl+D duplicate, Ctrl+A select all
- Delete: delete selection
- L lasso, E eraser, P pen, B blackboard on/off
- PageUp/PageDown: previous/next layer
- Global: Ctrl+Alt+W writing/operate, Ctrl+Alt+P open panel, Ctrl+Alt+Q exit");
        var block = new TextBlock
        {
            FontSize = 16, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(18),
        };
        block.Inlines.Add(text + "\n\nCharles Nextime " +
            Lang.T("網頁程式集", "Web Programs") + " ");
        var link = new System.Windows.Documents.Hyperlink(
            new System.Windows.Documents.Run("https://w1798.github.io/web/"))
        {
            NavigateUri = new Uri("https://w1798.github.io/web/"),
        };
        link.RequestNavigate += (_, e) =>
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = e.Uri.AbsoluteUri, UseShellExecute = true,
            });
            e.Handled = true;
        };
        block.Inlines.Add(link);
        var window = new Window
        {
            Title = Lang.T("操作說明", "Help"),
            Width = Math.Min(920, SystemParameters.PrimaryScreenWidth - 40),
            Height = Math.Min(820, SystemParameters.PrimaryScreenHeight - 40),
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true,
            Content = new ScrollViewer { Content = block },
        };
        window.Show();
    }

    public void ExportPng() => WithOperateMode(ExportPngCore);

    private void ExportPngCore()
    {
        try
        {
            string path = UniqueExportPath(Lang.T(
                $"圖層筆-第{_pageIndex + 1}頁-{DateTime.Now:yyyyMMdd-HHmmss}.png",
                $"ChalkLayer-p{_pageIndex + 1}-{DateTime.Now:yyyyMMdd-HHmmss}.png"));
            _canvas.ExportPng(path,
                CurrentPage.Blackboard ? CurrentPage.BlackboardColorHex : null);
            ShowToast(Lang.T($"已匯出到{Path.GetFileName(Path.GetDirectoryName(path))}：{Path.GetFileName(path)}",
                             $"Exported to {Path.GetFileName(Path.GetDirectoryName(path))}: {Path.GetFileName(path)}"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(_toolbar, Lang.T($"匯出失敗：{ex.Message}", $"Export failed: {ex.Message}"), Lang.T("圖層筆", "ChalkLayer"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }


    /// <summary>Export PNG including the current screen (e-book + ink).
    /// The toolbar and the red write-mode frame hide briefly so neither
    /// is in the picture; ApplyMode restores the frame afterwards.</summary>
    public void ExportScreenPng()
    {
        string path = UniqueExportPath(Lang.T(
            $"圖層筆-畫面-第{_pageIndex + 1}頁-{DateTime.Now:yyyyMMdd-HHmmss}.png",
            $"ChalkLayer-screen-p{_pageIndex + 1}-{DateTime.Now:yyyyMMdd-HHmmss}.png"));
        bool wasVisible = _toolbar.IsVisible;
        _toolbar.Hide();
        _writeFrame.Visibility = Visibility.Collapsed;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                double scale = 1;
                var source = PresentationSource.FromVisual(_overlay);
                if (source?.CompositionTarget != null)
                    scale = source.CompositionTarget.TransformToDevice.M11;
                int w = (int)Math.Round(SystemParameters.PrimaryScreenWidth * scale);
                int h = (int)Math.Round(SystemParameters.PrimaryScreenHeight * scale);
                var shot = Native.CapturePrimaryScreen(w, h)
                    ?? throw new InvalidOperationException(Lang.T("螢幕擷取失敗", "Screen capture failed"));
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(shot));
                using var fs = new FileStream(path, FileMode.Create);
                encoder.Save(fs);
                if (wasVisible) _toolbar.Show();
                ApplyMode();
                ShowToast(Lang.T($"已匯出到{Path.GetFileName(Path.GetDirectoryName(path))}：{Path.GetFileName(path)}",
                                 $"Exported to {Path.GetFileName(Path.GetDirectoryName(path))}: {Path.GetFileName(path)}"));
            }
            catch (Exception ex)
            {
                if (wasVisible) _toolbar.Show();
                ApplyMode();
                MessageBox.Show(_toolbar, Lang.T($"匯出失敗：{ex.Message}", $"Export failed: {ex.Message}"), Lang.T("圖層筆", "ChalkLayer"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        timer.Start();
    }

    /// <summary>Import a PNG/JPG picture as the current page's background
    /// (shown under the ink; not editable).</summary>
    public void ImportPng() => WithOperateMode(ImportPngCore);

    private void ImportPngCore()
    {
        var dialog = new OpenFileDialog
        {
            Title = Lang.T("匯入 PNG 圖片（當本頁背景）", "Import PNG (page background)"),
            Filter = Lang.T("圖片|*.png;*.jpg;*.jpeg;*.bmp", "Images|*.png;*.jpg;*.jpeg;*.bmp"),
            InitialDirectory = ExportDir(ask: false),
        };
        if (dialog.ShowDialog(_toolbar) != true) return;
        try
        {
            CurrentPage.BackgroundImageBase64 =
                Convert.ToBase64String(File.ReadAllBytes(dialog.FileName));
            _canvas.RefreshBackground();
            RefreshToolbar();
        }
        catch (Exception ex)
        {
            MessageBox.Show(_toolbar, Lang.T($"匯入失敗：{ex.Message}", $"Import failed: {ex.Message}"), Lang.T("圖層筆", "ChalkLayer"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void RemoveBackgroundImage()
    {
        EnsureOverlayVisible();
        CurrentPage.BackgroundImageBase64 = "";
        _canvas.RefreshBackground();
        RefreshToolbar();
    }

    public void SaveSession() => WithOperateMode(SaveSessionCore);

    private void SaveSessionCore()
    {
        try
        {
            string path = UniqueExportPath(Lang.T(
                $"圖層筆-{DateTime.Now:yyyyMMdd-HHmmss}.ink.json",
                $"ChalkLayer-{DateTime.Now:yyyyMMdd-HHmmss}.ink.json"));
            var session = new SessionData { CurrentPage = _pageIndex, Pages = _pages };
            File.WriteAllText(path, JsonSerializer.Serialize(session));
            ShowToast(Lang.T($"已匯出到{Path.GetFileName(Path.GetDirectoryName(path))}：{Path.GetFileName(path)}",
                             $"Exported to {Path.GetFileName(Path.GetDirectoryName(path))}: {Path.GetFileName(path)}"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(_toolbar, Lang.T($"儲存失敗：{ex.Message}", $"Save failed: {ex.Message}"), Lang.T("圖層筆", "ChalkLayer"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void LoadSession() => WithOperateMode(LoadSessionCore);

    private void LoadSessionCore()
    {
        var dialog = new OpenFileDialog
        {
            Title = Lang.T("開啟筆跡檔", "Open ink file"),
            Filter = Lang.T("筆跡檔（圖層筆）|*.ink.json|JSON|*.json", "Ink file (ChalkLayer)|*.ink.json|JSON|*.json"),
            InitialDirectory = ExportDir(ask: false),
        };
        if (dialog.ShowDialog(_toolbar) != true) return;
        try
        {
            var session = JsonSerializer.Deserialize<SessionData>(File.ReadAllText(dialog.FileName));
            if (session == null || session.Pages.Count == 0) throw new InvalidDataException(Lang.T("檔案內容不正確", "Invalid file content"));
            _pages.Clear();
            _pages.AddRange(session.Pages);
            GoToPage(Math.Clamp(session.CurrentPage, 0, _pages.Count - 1));
        }
        catch (Exception ex)
        {
            MessageBox.Show(_toolbar, Lang.T($"開啟失敗：{ex.Message}", $"Open failed: {ex.Message}"), Lang.T("圖層筆", "ChalkLayer"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }


    /// <summary>
    /// Dialogs must not sit under the write-mode overlay (visible but unclickable),
    /// so temporarily switch to operate (click-through) mode while one is open.
    /// </summary>
    private void WithOperateMode(Action action)
    {
        bool wasWrite = _writeMode;
        if (wasWrite) SetWriteMode(false);
        try { action(); }
        finally { if (wasWrite) SetWriteMode(true); }
    }

    // ---- Exit / keyboard ----

    public void Exit() => WithOperateMode(ExitCore);

    private void ExitCore()
    {
        if (_pages.Any(p => p.Strokes.Count > 0))
        {
            var answer = MessageBox.Show(_toolbar, Lang.T("結束圖層筆？未儲存的筆跡會消失（可先用「存筆跡檔」保留）。", "Exit ChalkLayer? Unsaved ink will be lost (save ink file first)."),
                Lang.T("圖層筆", "ChalkLayer"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }
        Application.Current.Shutdown();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        switch (e.Key)
        {
            case Key.Escape:
                if (_canvas.SelectedCount > 0) ClearSelection();
                else SetWriteMode(false);
                e.Handled = true; break;
            case Key.Z when ctrl: Undo(); e.Handled = true; break;
            case Key.Y when ctrl: Redo(); e.Handled = true; break;
            case Key.C when ctrl: CopySelection(); e.Handled = true; break;
            case Key.V when ctrl: PasteClipboard(); e.Handled = true; break;
            case Key.D when ctrl: DuplicateSelection(); e.Handled = true; break;
            case Key.A when ctrl: SelectAll(); e.Handled = true; break;
            case Key.Delete: DeleteSelection(); e.Handled = true; break;
            case Key.L when !ctrl: SetTool(ToolKind.Lasso); e.Handled = true; break;
            case Key.PageDown: GoToPage(_pageIndex + 1); e.Handled = true; break;
            case Key.PageUp: GoToPage(_pageIndex - 1); e.Handled = true; break;
            case Key.E when !ctrl: SetTool(ToolKind.Eraser); e.Handled = true; break;
            case Key.P when !ctrl: SetTool(ToolKind.Pen); e.Handled = true; break;
            case Key.B when !ctrl: ToggleBlackboard(); e.Handled = true; break;
        }
    }

    private void RefreshToolbar() => _toolbar?.RefreshState();
}

