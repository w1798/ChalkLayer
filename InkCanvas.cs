using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ChalkLayer;

public enum ToolKind { Pen, Fountain, Highlighter, Eraser, Line, Rectangle, Ellipse, Square, Triangle, Circle, Arrow, DoubleArrow, Table, Lasso, CircleCenter, Angle, Bucket }

/// <summary>Precise = only the exact part the eraser path touches is removed (default);
/// Block = drag a rectangle, only the ink inside it is erased, outside stays;
/// Connected = tap a stroke and every touching stroke of the same colour goes too.</summary>
public enum EraserMode { Precise, Block, Connected }

/// <summary>Stroke smoothing strength, switchable from the toolbar for comparison.</summary>
public enum SmoothingKind { Off, Weak, Strong }

/// <summary>
/// Custom drawing surface tuned for handwriting feel on a large touchscreen:
/// - High-frequency input: stylus coalesced points (GetStylusPoints), raw touch
///   events (not promoted mouse), mouse as fallback. Pressure is not required,
///   because classroom touchscreens usually report touch only.
/// - Smoothing: Catmull-Rom spline through the sampled points (Strong),
///   midpoint quadratic curves (Weak), or raw polyline (Off).
/// - Incremental rendering: finished strokes are cached in a bitmap; while
///   writing, only the current stroke is redrawn, never the whole page.
/// - Tiny minimum point distance (1.2px) removes jitter without cutting
///   corners or flattening small characters.
/// </summary>
public sealed class InkCanvas : FrameworkElement
{
    private PageData _page = new();
    public PageData Page
    {
        get => _page;
        set { _page = value; _selected.Clear(); _cacheDirty = true; ClearLiveStroke(); InvalidateVisual(); }
    }

    private ToolKind _tool = ToolKind.Pen;
    public ToolKind Tool
    {
        get => _tool;
        set { _tool = value; Cursor = ToolCursor(); }
    }
    /// <summary>Last pen kind chosen (Pen/Fountain/Highlighter); shape tools
    /// inherit its style, so the highlighter can draw straight lines etc.</summary>
    public ToolKind PenKind { get; set; } = ToolKind.Pen;
    public EraserMode EraserMode { get; set; } = EraserMode.Precise;
    public string PenColorHex { get; set; } = "#FF0000";
    public double PenWidth { get; set; } = 4; // default: 細3
    /// <summary>Line style for new strokes: 0 solid, 1 dashed, 2 dotted.</summary>
    public int LineDash { get; set; }
    /// <summary>Table size for the table tool (rows x columns).</summary>
    public int TableRows { get; set; } = 3;
    public int TableCols { get; set; } = 4;
    public bool WritingEnabled { get; set; } = true;
    public SmoothingKind Smoothing { get; set; } = SmoothingKind.Strong;

    /// <summary>Raised before a stroke/erase mutates the page (for undo snapshots).</summary>
    public event Action? BeforeChange;
    public event Action? Changed;
    /// <summary>Raised when a stroke/erase begins (controller re-raises the toolbar above the overlay).</summary>
    public event Action? InputBegan;
    /// <summary>Raised when the lasso selection changes (toolbar shows selection actions).</summary>
    public event Action? SelectionChanged;

    private StrokeData? _current;
    private bool _erasing;
    private bool _blockErasing;
    private int _angleStage; // 0 idle, 1 dragging first side, 2 waiting, 3 dragging second side
    private Point _shapeStart;
    private long _lastMoveTick;
    private double _fountainWidth;
    private Point _blockStart;
    private Rect _blockRect;

    // ---- Lasso selection state ----
    private enum DragMode { None, Lasso, Move, Scale, Rotate }
    private readonly HashSet<int> _selected = new();
    private List<StrokeData> _clipboard = new();
    private int _pasteCount;
    private DragMode _drag = DragMode.None;
    private List<Point> _lassoPoints = new();
    private Point _dragStart;
    private Rect _dragBounds;
    private List<(List<Point> Points, double Width)> _dragSnapshot = new();
    private bool _dragUndoTaken;
    private bool _eraseSnapshotTaken;
    private int? _activeTouchId;
    private int? _activeStylusId;

    // Cache of finished strokes so writing never redraws the whole page.
    private RenderTargetBitmap? _cache;
    private string _bgBase64 = "";
    private BitmapImage? _bgImage;

    /// <summary>Decoded background picture for a page (null = none).</summary>
    private static BitmapImage? DecodeBackground(string base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        try
        {
            var img = new BitmapImage();
            using var ms = new MemoryStream(Convert.FromBase64String(base64));
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch { return null; }
    }

    private BitmapImage? BackgroundImage
    {
        get
        {
            if (_bgBase64 != Page.BackgroundImageBase64)
            {
                _bgBase64 = Page.BackgroundImageBase64;
                _bgImage = DecodeBackground(_bgBase64);
            }
            return _bgImage;
        }
    }

    /// <summary>Draw the background picture fitted (aspect kept, centred).</summary>
    private static void DrawBackground(DrawingContext dc, BitmapImage? img, double w, double h)
    {
        if (img == null || img.PixelWidth == 0 || img.PixelHeight == 0) return;
        double scale = Math.Min(w / img.PixelWidth, h / img.PixelHeight);
        double dw = img.PixelWidth * scale, dh = img.PixelHeight * scale;
        dc.DrawImage(img, new Rect((w - dw) / 2, (h - dh) / 2, dw, dh));
    }

    public void RefreshBackground()
    {
        _bgBase64 = "\0"; // force re-decode
        _cacheDirty = true;
        InvalidateVisual();
    }
    private bool _cacheDirty = true;

    // The in-progress stroke lives in its own DrawingVisual child. Updating
    // it invalidates only the stroke's bounds, instead of re-rendering the
    // full-screen transparent overlay (background + cached page bitmap) on
    // every touch-move, which was the main writing-lag cost on the big
    // touchscreen (2026-12-28 field report: slow, insensitive touch).
    private readonly DrawingVisual _liveVisual = new();

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _liveVisual;

    private void RedrawLiveStroke()
    {
        using var dc = _liveVisual.RenderOpen();
        if (_current != null) DrawStroke(dc, _current, Smoothing);
    }

    private void ClearLiveStroke()
    {
        using var dc = _liveVisual.RenderOpen();
    }

    public InkCanvas()
    {
        // Alpha=1, not alpha=0: fully transparent pixels of a layered window
        // can let mouse clicks fall through at OS level ("mouse cannot
        // write"). Alpha 1 is invisible but keeps the surface clickable.
        Background = Controller.NearTransparent;
        IsManipulationEnabled = false;
        Cursor = Cursors.Pen;
        AddVisualChild(_liveVisual);
        // Touch must reach the canvas immediately: press-and-hold (right-click
        // emulation), flicks and tap/touch feedback all make Windows wait or
        // animate before delivering points, which feels like insensitive,
        // laggy writing on a classroom touchscreen.
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);
    }

    // Background property (FrameworkElement has none of its own here).
    public Brush Background { get; set; } = Controller.NearTransparent;

    /// <summary>
    /// The whole canvas bounds are writable, even where no stroke has been
    /// drawn yet. Without this, hit testing relies only on rendered pixels.
    /// (In operate mode the controller sets IsHitTestVisible=false and the
    /// window is WS_EX_TRANSPARENT, so clicks still pass to the e-book.)
    /// </summary>
    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters) =>
        new PointHitTestResult(this, hitTestParameters.HitPoint);

    protected override void OnRender(DrawingContext dc)
    {
        // Fill with transparent so the whole surface receives input in write mode.
        dc.DrawRectangle(Background, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_cacheDirty) RebuildCache();
        if (_cache != null)
            dc.DrawImage(_cache, new Rect(0, 0, ActualWidth, ActualHeight));
        // The in-progress stroke is drawn by _liveVisual (child), not here.
        DrawSelectionOverlay(dc);
    }

    private void RebuildCache()
    {
        _cacheDirty = false;
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX));
        int h = Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY));
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(dpi.DpiScaleX, dpi.DpiScaleY));
            DrawBackground(dc, BackgroundImage, ActualWidth, ActualHeight);
            foreach (var stroke in Page.Strokes) DrawStroke(dc, stroke, Smoothing);
            dc.Pop();
        }
        _cache = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        _cache.Render(visual);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _cacheDirty = true;
    }

    private static void DrawStroke(DrawingContext dc, StrokeData stroke, SmoothingKind smoothing)
    {
        if (stroke.Points.Count == 0) return;
        var brush = new SolidColorBrush(stroke.Color);
        brush.Freeze();
        var pen = new Pen(brush, stroke.Width)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
            DashCap = PenLineCap.Round,
            DashStyle = stroke.Dash switch
            {
                1 => new DashStyle(new DoubleCollection { 2, 2 },
                        stroke.Width > 0 ? stroke.DashPhase / stroke.Width : 0),
                2 => new DashStyle(new DoubleCollection { 0, 2 },
                        stroke.Width > 0 ? stroke.DashPhase / stroke.Width : 0),
                _ => DashStyles.Solid,
            },
        };
        pen.Freeze();

        Brush? fillBrush = null;
        if (!string.IsNullOrEmpty(stroke.FillColorHex))
        {
            var fc = (Color)ColorConverter.ConvertFromString(stroke.FillColorHex);
            fillBrush = new SolidColorBrush(fc);
            fillBrush.Freeze();
        }
        var pts = stroke.Points;
        if (stroke.Shape != ShapeKind.Freehand && (pts.Count >= 2 || stroke.Shape == ShapeKind.TextLabel))
        {
            var rect = pts.Count >= 2 ? new Rect(pts[0], pts[1]) : Rect.Empty;
            if (stroke.Shape == ShapeKind.TextLabel)
            {
                var text = new FormattedText(stroke.Text,
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Microsoft JhengHei UI, Segoe UI"),
                    stroke.Width, brush, 1.0);
                dc.DrawText(text, new Point(pts[0].X - text.Width / 2,
                    pts[0].Y - text.Height / 2));
            }
            else if (stroke.Shape == ShapeKind.Angle && pts.Count >= 3)
                DrawAngle(dc, pen, brush, stroke);
            else if (stroke.Shape == ShapeKind.Line) dc.DrawLine(pen, pts[0], pts[1]);
            else if (stroke.Shape is ShapeKind.Arrow or ShapeKind.DoubleArrow)
            {
                // Fixed-size head, independent of pen width; the shaft stops
                // at the head base so it never pokes past the tip.
                double dx = pts[1].X - pts[0].X, dy = pts[1].Y - pts[0].Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                double head = Math.Min(ArrowHeadLength, len);
                double ux = len > 0 ? dx / len : 1, uy = len > 0 ? dy / len : 0;
                var shaftEnd = new Point(pts[1].X - ux * head * 0.9, pts[1].Y - uy * head * 0.9);
                var shaftStart = stroke.Shape == ShapeKind.DoubleArrow
                    ? new Point(pts[0].X + ux * head * 0.9, pts[0].Y + uy * head * 0.9)
                    : pts[0];
                dc.DrawLine(pen, shaftStart, shaftEnd);
                DrawArrowHead(dc, brush, tip: pts[1], from: pts[0], head);
                if (stroke.Shape == ShapeKind.DoubleArrow)
                    DrawArrowHead(dc, brush, tip: pts[0], from: pts[1], head);
            }
            else if (stroke.Shape == ShapeKind.Table)
            {
                if (fillBrush != null) dc.DrawRectangle(fillBrush, null, rect);
                int rows = Math.Max(1, stroke.Rows), cols = Math.Max(1, stroke.Cols);
                for (int i = 0; i <= cols; i++)
                {
                    double x = rect.X + rect.Width * i / cols;
                    dc.DrawLine(pen, new Point(x, rect.Y), new Point(x, rect.Bottom));
                }
                for (int j = 0; j <= rows; j++)
                {
                    double y = rect.Y + rect.Height * j / rows;
                    dc.DrawLine(pen, new Point(rect.X, y), new Point(rect.Right, y));
                }
            }
            else if (stroke.Shape == ShapeKind.Triangle && pts.Count >= 3)
            {
                if (fillBrush != null)
                {
                    var tri = new StreamGeometry();
                    using (var ctx = tri.Open())
                    {
                        ctx.BeginFigure(pts[0], true, true);
                        ctx.LineTo(pts[1], true, false);
                        ctx.LineTo(pts[2], true, false);
                    }
                    tri.Freeze();
                    dc.DrawGeometry(fillBrush, null, tri);
                }
                dc.DrawLine(pen, pts[0], pts[1]);
                dc.DrawLine(pen, pts[1], pts[2]);
                dc.DrawLine(pen, pts[2], pts[0]);
            }
            else if (stroke.Shape == ShapeKind.Rectangle) dc.DrawRectangle(fillBrush, pen, rect);
            else
            {
                var centre = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
                dc.DrawEllipse(fillBrush, pen, centre, rect.Width / 2, rect.Height / 2);
                if (stroke.Shape == ShapeKind.CircleCenter)
                {
                    double dot = Math.Max(3, stroke.Width * 0.9);
                    dc.DrawEllipse(brush, null, centre, dot, dot);
                }
            }
            return;
        }
        if (pts.Count == 1)
        {
            dc.DrawEllipse(brush, null, pts[0], stroke.Width / 2, stroke.Width / 2);
            return;
        }
        if (stroke.Widths.Count == pts.Count && pts.Count > 1)
        {
            // Fountain pen: width varies per point (speed-based, tapered).
            // Dash/dot: phase advances with arc length so segments join up.
            double arc = stroke.DashPhase;
            for (int i = 1; i < pts.Count; i++)
            {
                double w = Math.Max(0.6, (stroke.Widths[i - 1] + stroke.Widths[i]) / 2);
                var segPen = new Pen(brush, w)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    DashCap = PenLineCap.Round,
                    DashStyle = stroke.Dash switch
                    {
                        1 => new DashStyle(new DoubleCollection { 2, 2 }, arc / w),
                        2 => new DashStyle(new DoubleCollection { 0, 2 }, arc / w),
                        _ => DashStyles.Solid,
                    },
                };
                segPen.Freeze();
                dc.DrawLine(segPen, pts[i - 1], pts[i]);
                double dx = pts[i].X - pts[i - 1].X, dy = pts[i].Y - pts[i - 1].Y;
                arc += Math.Sqrt(dx * dx + dy * dy);
            }
            return;
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(pts[0], false, false);
            if (smoothing == SmoothingKind.Off || pts.Count == 2 || stroke.Dash != 0)
            {
                for (int i = 1; i < pts.Count; i++) ctx.LineTo(pts[i], true, false);
            }
            else if (smoothing == SmoothingKind.Weak)
            {
                // Midpoint quadratic: curve passes near points, very stable.
                for (int i = 1; i < pts.Count - 1; i++)
                {
                    var mid = new Point((pts[i].X + pts[i + 1].X) / 2, (pts[i].Y + pts[i + 1].Y) / 2);
                    ctx.QuadraticBezierTo(pts[i], mid, true, false);
                }
                ctx.LineTo(pts[^1], true, false);
            }
            else
            {
                // Catmull-Rom spline converted to cubic Beziers: the curve passes
                // through every sampled point, so fast strokes and small characters
                // keep their shape without polygonal corners.
                for (int i = 0; i < pts.Count - 1; i++)
                {
                    var p0 = pts[Math.Max(0, i - 1)];
                    var p1 = pts[i];
                    var p2 = pts[i + 1];
                    var p3 = pts[Math.Min(pts.Count - 1, i + 2)];
                    var c1 = new Point(p1.X + (p2.X - p0.X) / 6, p1.Y + (p2.Y - p0.Y) / 6);
                    var c2 = new Point(p2.X - (p3.X - p1.X) / 6, p2.Y - (p3.Y - p1.Y) / 6);
                    ctx.BezierTo(c1, c2, p2, true, false);
                }
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    // ---- Input: touch (raw, highest priority on the big screen) ----

    protected override void OnTouchDown(TouchEventArgs e)
    {
        if (!WritingEnabled) return;
        if (_activeTouchId != null) { e.Handled = true; return; } // ignore extra fingers/palm
        _activeTouchId = e.TouchDevice.Id;
        CaptureTouch(e.TouchDevice);
        BeginAt(e.GetTouchPoint(this).Position);
        e.Handled = true; // prevent promoted mouse events duplicating the stroke
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        if (!WritingEnabled || e.TouchDevice.Id != _activeTouchId) return;
        MoveTo(e.GetTouchPoint(this).Position);
        e.Handled = true;
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        if (e.TouchDevice.Id != _activeTouchId) return;
        _activeTouchId = null;
        EndStroke();
        ReleaseTouchCapture(e.TouchDevice);
        e.Handled = true;
    }

    // ---- Input: active stylus with coalesced points ----

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        if (!WritingEnabled) return;
        if (_activeStylusId != null || _activeTouchId != null) { e.Handled = true; return; }
        _activeStylusId = e.StylusDevice.Id;
        CaptureStylus();
        var points = e.GetStylusPoints(this);
        BeginAt(points.Count > 0 ? points[0].ToPoint() : e.GetPosition(this));
        for (int i = 1; i < points.Count; i++) MoveTo(points[i].ToPoint());
        e.Handled = true;
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        if (!WritingEnabled || (_current == null && !_erasing
            && _drag == DragMode.None && !_blockErasing)) return;
        if (e.StylusDevice.Id != _activeStylusId) return;
        // GetStylusPoints returns every coalesced sample since the last event,
        // not just the latest position: fast writing keeps its true shape.
        foreach (var p in e.GetStylusPoints(this)) MoveTo(p.ToPoint());
        e.Handled = true;
    }

    protected override void OnStylusUp(StylusEventArgs e)
    {
        if (e.StylusDevice.Id != _activeStylusId) return;
        _activeStylusId = null;
        EndStroke();
        ReleaseStylusCapture();
        e.Handled = true;
    }

    // ---- Pointer cancel / leave / capture lost (big-touchscreen stability) ----
    // Palm contact, a second finger, the OS taking over a gesture, or the
    // display changing can cancel a pointer mid-stroke; every path must end
    // the stroke cleanly instead of leaving the canvas stuck or crashing.

    protected override void OnTouchLeave(TouchEventArgs e)
    {
        if (e.TouchDevice.Id != _activeTouchId) return;
        _activeTouchId = null;
        EndStroke();
        e.Handled = true;
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        if (e.TouchDevice.Id != _activeTouchId) return;
        _activeTouchId = null;
        EndStroke();
    }

    protected override void OnStylusLeave(StylusEventArgs e)
    {
        if (e.StylusDevice.Id != _activeStylusId) return;
        _activeStylusId = null;
        EndStroke();
        e.Handled = true;
    }

    protected override void OnLostStylusCapture(StylusEventArgs e)
    {
        if (e.StylusDevice.Id != _activeStylusId) return;
        _activeStylusId = null;
        EndStroke();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_activeTouchId == null && _activeStylusId == null) EndStroke();
    }

    // ---- Input: mouse (desktop testing / mouse annotation) ----

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (!WritingEnabled || e.ChangedButton != MouseButton.Left) return;
        if ((_current != null && _angleStage != 2) || _erasing) return; // touch/stylus already writing
        CaptureMouse();
        BeginAt(e.GetPosition(this));
        e.Handled = true;
    }


    // ---- Per-tool mouse cursors (drawn, cached) ----
    private static readonly Dictionary<ToolKind, Cursor> _toolCursors = new();

    internal Cursor ToolCursor()
    {
        if (_toolCursors.TryGetValue(_tool, out var cached)) return cached;
        var cursor = MakeToolCursor(_tool);
        _toolCursors[_tool] = cursor;
        return cursor;
    }

    private static Cursor MakeToolCursor(ToolKind tool)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var black = new Pen(Brushes.Black, 1.6);
            switch (tool)
            {
                case ToolKind.Fountain:
                    // Nib: teardrop with slit, tip at bottom-left.
                    var nib = new StreamGeometry();
                    using (var ctx = nib.Open())
                    {
                        // Tip at top-left, blunt rounded tail at bottom-right.
                        ctx.BeginFigure(new Point(4, 4), true, true);
                        ctx.BezierTo(new Point(5, 13), new Point(9, 20), new Point(16, 25), true, false);
                        ctx.BezierTo(new Point(20, 28), new Point(26, 27), new Point(27, 22), true, false);
                        ctx.BezierTo(new Point(27, 15), new Point(20, 8), new Point(13, 6), true, false);
                        ctx.BezierTo(new Point(9, 5), new Point(6, 4), new Point(4, 4), true, false);
                    }
                    dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x8D, 0x6E, 0x63)), black, nib);
                    dc.DrawLine(black, new Point(5, 5), new Point(17, 20));
                    dc.DrawEllipse(Brushes.Black, null, new Point(18, 21), 1.8, 1.8);
                    break;
                case ToolKind.Highlighter:
                    // Thick marker, chisel tip bottom-left.
                    dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(200, 0xEC, 0x40, 0x7A)), black,
                        Geometry.Parse("M4,8 L14,26 L24,20 L12,4 Z"));
                    dc.DrawLine(new Pen(Brushes.White, 2), new Point(6, 9), new Point(12, 5));
                    break;
                case ToolKind.Eraser:
                    // Classic eraser with paper sleeve, diagonal.
                    dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0xF4, 0x8F, 0xB1)), black,
                        Geometry.Parse("M3,14 L14,25 L25,14 L14,3 Z"));
                    dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x1E, 0x88, 0xE5)), black,
                        Geometry.Parse("M11,22 L20,29 L29,20 L20,11 Z"));
                    dc.DrawLine(new Pen(Brushes.White, 1.6), new Point(14, 20), new Point(23, 23));
                    break;
                case ToolKind.Lasso:
                    var dash = new Pen(new SolidColorBrush(Color.FromRgb(0x8E, 0x24, 0xAA)), 2)
                    { DashStyle = DashStyles.Dash };
                    dc.DrawRectangle(null, dash, new Rect(8, 8, 21, 21));
                    dc.DrawGeometry(Brushes.White, black,
                        Geometry.Parse("M3,3 L3,16 L7,12 L9,17 L11,16 L9,11 L15,11 Z"));
                    break;
                case ToolKind.Bucket:
                    dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x42, 0xA5, 0xF5)), black,
                        Geometry.Parse("M6,12 L26,12 L23,28 L9,28 Z"));
                    dc.DrawLine(black, new Point(6, 12), new Point(16, 4));
                    dc.DrawLine(black, new Point(26, 12), new Point(16, 4));
                    break;
                case ToolKind.Pen:
                    dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x15, 0x65, 0xC0)), black,
                        Geometry.Parse("M4,4 L7,14 L22,29 L29,22 L14,7 Z"));
                    dc.DrawGeometry(Brushes.White, black,
                        Geometry.Parse("M4,4 L7,14 L14,7 Z"));
                    break;
                default: // shape tools: crosshair
                    var cross = new Pen(Brushes.Black, 1.8);
                    dc.DrawLine(cross, new Point(16, 2), new Point(16, 30));
                    dc.DrawLine(cross, new Point(2, 16), new Point(30, 16));
                    dc.DrawEllipse(null, cross, new Point(16, 16), 7, 7);
                    break;
            }
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
            32, 32, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var png = new System.IO.MemoryStream();
        encoder.Save(png);
        var pngBytes = png.ToArray();
        int hotX = tool == ToolKind.Bucket ? 16 : tool == ToolKind.Lasso ? 3 : 4;
        int hotY = tool == ToolKind.Bucket ? 22 : tool == ToolKind.Lasso ? 3 : 4;
        if (tool is not (ToolKind.Pen or ToolKind.Fountain or ToolKind.Highlighter
            or ToolKind.Eraser or ToolKind.Lasso or ToolKind.Bucket))
        { hotX = 16; hotY = 16; }
        using var cur = new System.IO.MemoryStream();
        using (var w = new System.IO.BinaryWriter(cur, System.Text.Encoding.Default, true))
        {
            w.Write((ushort)0); w.Write((ushort)2); w.Write((ushort)1);
            w.Write((byte)32); w.Write((byte)32); w.Write((byte)0); w.Write((byte)0);
            w.Write((ushort)hotX); w.Write((ushort)hotY);
            w.Write(pngBytes.Length); w.Write(22);
            w.Write(pngBytes);
        }
        cur.Position = 0;
        return new Cursor(cur);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        // Hover feedback over a lasso selection: four-arrow move cursor
        // inside the box, diagonal resize cursor at the bottom-right
        // corner, so it is obvious the selection can be dragged (2026-12-30).
        if (Tool == ToolKind.Lasso && _selected.Count > 0 && _drag == DragMode.None)
        {
            var p = e.GetPosition(this);
            var bounds = SelectionBounds;
            if (!bounds.IsEmpty)
            {
                var inflated = bounds; inflated.Inflate(12, 12);
                Cursor = Distance(p, ScaleHandleCentre(inflated)) <= 28
                    ? Cursors.SizeNWSE
                    : Distance(p, RotateHandleCentre(inflated)) <= 28
                        ? Cursors.Hand
                        : inflated.Contains(p) ? Cursors.SizeAll : ToolCursor();
            }
        }
        else if (Cursor != Cursors.Cross && _drag == DragMode.None)
            Cursor = Cursors.Pen;
        if (_activeTouchId != null || _activeStylusId != null) return;
        if (!WritingEnabled || (_current == null && !_erasing
            && _drag == DragMode.None && !_blockErasing)) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndStroke(); return; }
        MoveTo(e.GetPosition(this));
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (_activeTouchId != null || _activeStylusId != null) return;
        EndStroke();
        ReleaseMouseCapture();
    }

    private void BeginAt(Point p)
    {
        if (_angleStage == 2 && Tool == ToolKind.Angle && _current != null)
        {
            InputBegan?.Invoke();
            _angleStage = 3;
            _current.Points[2] = SnapAngleEnd(_current.Points[0], _current.Points[1], p);
            RedrawLiveStroke();
            return;
        }
        if (_angleStage != 0 && Tool != ToolKind.Angle)
        {
            _angleStage = 0; // tool switched mid-angle: discard the half angle
            _current = null;
            ClearLiveStroke();
        }
        if (_current != null || _erasing || _drag != DragMode.None || _blockErasing) return;
        InputBegan?.Invoke();
        if (Tool == ToolKind.Lasso) { BeginLasso(p); return; }
        if (Tool == ToolKind.Bucket) { BucketFillAt(p); return; }
        if (_selected.Count > 0) ClearSelection();
        if (Tool == ToolKind.Eraser)
        {
            if (EraserMode == EraserMode.Block)
            {
                _blockErasing = true;
                _blockStart = p;
                _blockRect = new Rect(p, p);
                InvalidateVisual();
                return;
            }
            if (EraserMode == EraserMode.Connected)
            {
                EraseConnectedAt(p);
                return;
            }
            _erasing = true;
            _eraseSnapshotTaken = false;
            EraseAt(p);
            return;
        }
        BeforeChange?.Invoke();
        var shape = Tool switch
        {
            ToolKind.Line => ShapeKind.Line,
            ToolKind.Rectangle or ToolKind.Square => ShapeKind.Rectangle,
            ToolKind.Ellipse or ToolKind.Circle => ShapeKind.Ellipse,
            ToolKind.CircleCenter => ShapeKind.CircleCenter,
            ToolKind.Triangle => ShapeKind.Triangle,
            ToolKind.Arrow => ShapeKind.Arrow,
            ToolKind.DoubleArrow => ShapeKind.DoubleArrow,
            ToolKind.Table => ShapeKind.Table,
            ToolKind.Angle => ShapeKind.Angle,
            _ => ShapeKind.Freehand,
        };
        bool IsHighlighterStroke(ShapeKind sh) =>
            Tool == ToolKind.Highlighter ||
            (sh != ShapeKind.Freehand && PenKind == ToolKind.Highlighter);
        _shapeStart = p;
        _current = new StrokeData
        {
            ColorHex = PenColorHex,
            Width = IsHighlighterStroke(shape) ? 26 : PenWidth,
            Highlighter = IsHighlighterStroke(shape),
            Shape = shape,
            Dash = LineDash, // fountain pen and highlighter support dash/dot too
            Rows = TableRows,
            Cols = TableCols,
            Points = shape == ShapeKind.Freehand ? new List<Point> { p }
                : shape is ShapeKind.Triangle or ShapeKind.Angle ? new List<Point> { p, p, p }
                : new List<Point> { p, p },
        };
        if (Tool == ToolKind.Angle) _angleStage = 1;
        if (Tool == ToolKind.Fountain)
        {
            _fountainWidth = PenWidth * 0.7; // tapered start
            _current.Widths.Add(_fountainWidth);
            _lastMoveTick = Environment.TickCount64;
        }
        RedrawLiveStroke();
    }

    /// <summary>
    /// Paint bucket for shape-tool shapes only: tap inside a rectangle /
    /// ellipse / circle / triangle / table to fill it with the current
    /// colour; tapping again with the same colour removes the fill.
    /// Topmost shape wins. Freehand loops are not filled.
    /// </summary>
    private void BucketFillAt(Point p)
    {
        for (int i = Page.Strokes.Count - 1; i >= 0; i--)
        {
            var st = Page.Strokes[i];
            if (!ShapeContains(st, p)) continue;
            BeforeChange?.Invoke();
            st.FillColorHex = st.FillColorHex == PenColorHex ? "" : PenColorHex;
            _cacheDirty = true;
            InvalidateVisual();
            Changed?.Invoke();
            return;
        }
    }

    private static bool ShapeContains(StrokeData st, Point p)
    {
        if (st.Points.Count < 2) return false;
        var rect = new Rect(st.Points[0], st.Points[1]);
        switch (st.Shape)
        {
            case ShapeKind.Rectangle:
            case ShapeKind.Table:
                return rect.Contains(p);
            case ShapeKind.Ellipse:
            case ShapeKind.CircleCenter:
                if (rect.Width <= 0 || rect.Height <= 0) return false;
                double nx = (p.X - (rect.X + rect.Width / 2)) / (rect.Width / 2);
                double ny = (p.Y - (rect.Y + rect.Height / 2)) / (rect.Height / 2);
                return nx * nx + ny * ny <= 1;
            case ShapeKind.Triangle:
                if (st.Points.Count < 3) return false;
                double Sign(Point a, Point b, Point c) =>
                    (a.X - c.X) * (b.Y - c.Y) - (b.X - c.X) * (a.Y - c.Y);
                double d1 = Sign(p, st.Points[0], st.Points[1]);
                double d2 = Sign(p, st.Points[1], st.Points[2]);
                double d3 = Sign(p, st.Points[2], st.Points[0]);
                bool neg = d1 < 0 || d2 < 0 || d3 < 0;
                bool pos = d1 > 0 || d2 > 0 || d3 > 0;
                return !(neg && pos);
            default:
                return false;
        }
    }

    private void MoveTo(Point p)
    {
        if (_blockErasing)
        {
            _blockRect = new Rect(_blockStart, p);
            InvalidateVisual();
            return;
        }
        if (_drag != DragMode.None) { DragTo(p); return; }
        if (_erasing) { EraseAt(p); return; }
        if (_current == null) return;
        if (_current.Shape != ShapeKind.Freehand)
        {
            var start = _shapeStart;
            if (Tool == ToolKind.Angle && _current.Shape == ShapeKind.Angle)
            {
                if (_angleStage == 1) _current.Points[1] = SnapDirection(start, p);
                else if (_angleStage == 3)
                    _current.Points[2] = SnapAngleEnd(_current.Points[0], _current.Points[1], p);
                RedrawLiveStroke();
                return;
            }
            if (Tool is ToolKind.Square or ToolKind.Circle or ToolKind.CircleCenter)
            {
                double side = Math.Max(Math.Abs(p.X - start.X), Math.Abs(p.Y - start.Y));
                _current.Points[1] = new Point(
                    start.X + Math.Sign(p.X - start.X) * side,
                    start.Y + Math.Sign(p.Y - start.Y) * side);
            }
            else if (Tool == ToolKind.Triangle)
            {
                double width = p.X - start.X;
                double height = Math.Sign(p.Y - start.Y == 0 ? 1 : p.Y - start.Y)
                    * Math.Abs(width) * 0.866; // equilateral
                _current.Points[0] = new Point(start.X + width / 2, start.Y);
                _current.Points[1] = new Point(start.X, start.Y + height);
                _current.Points[2] = new Point(start.X + width, start.Y + height);
            }
            else
            {
                _current.Points[1] = p; // drag the opposite corner / line end
            }
            RedrawLiveStroke();
            return;
        }
        var last = _current.Points[^1];
        double dx = p.X - last.X, dy = p.Y - last.Y;
        if (dx * dx + dy * dy < 1.44) return; // <1.2px: jitter only, never cut corners
        _current.Points.Add(p);
        if (Tool == ToolKind.Fountain)
        {
            long now = Environment.TickCount64;
            double dt = Math.Max(1, now - _lastMoveTick);
            _lastMoveTick = now;
            double speed = Math.Sqrt(dx * dx + dy * dy) / dt; // px per ms
            // Slow = thick, fast = thin, like a real fountain pen nib.
            double target = PenWidth * Math.Clamp(1.9 - speed * 0.85, 0.3, 1.9);
            _fountainWidth += (target - _fountainWidth) * 0.4;
            _current.Widths.Add(_fountainWidth);
        }
        RedrawLiveStroke(); // only the live stroke's bounds repaint
    }

    private void EndStroke()
    {
        if (_angleStage == 2) return; // waiting for the second side (capture-lost repeats EndStroke)
        if (_blockErasing) { EndBlockErase(); return; }
        if (_drag != DragMode.None) { EndDrag(); return; }
        if (_angleStage == 1 && _current != null)
        {
            _angleStage = 2; // first side done; next drag draws the second side
            RedrawLiveStroke();
            return;
        }
        if (_angleStage == 3) _angleStage = 0;
        if (_current != null)
        {
            // Taper the fountain-pen tail.
            if (_current.Widths.Count == _current.Points.Count && _current.Widths.Count > 2)
            {
                _current.Widths[^1] *= 0.35;
                _current.Widths[^2] *= 0.65;
            }
            Page.Strokes.Add(_current);
            _current = null;
            ClearLiveStroke();
            _cacheDirty = true; // bake the finished stroke into the cache once
            Changed?.Invoke();
        }
        if (_erasing && _eraseSnapshotTaken) Changed?.Invoke();
        _erasing = false;
        InvalidateVisual();
    }

    /// <summary>
    /// Block eraser: only the ink inside the dragged rectangle is erased;
    /// ink outside stays, strokes are split at the rectangle edge.
    /// </summary>
    private void EndBlockErase()
    {
        _blockErasing = false;
        var rect = _blockRect;
        bool anyInside = Page.Strokes.Any(st =>
            DensePoints(st).Any(q => rect.Contains(q)));
        if (anyInside)
        {
            BeforeChange?.Invoke();
            var result = new List<StrokeData>();
            foreach (var stroke in Page.Strokes)
            {
                if (!DensePoints(stroke).Any(q => rect.Contains(q)))
                {
                    result.Add(stroke); // untouched: keep shape (angle arc/label)
                    continue;
                }
                SplitErase(result, stroke, q => rect.Contains(q));
                if (stroke.Shape == ShapeKind.Angle)
                    AddAngleLabel(result, stroke, q => rect.Contains(q));
            }
            Page.Strokes = result;
            _selected.Clear();
            _cacheDirty = true;
            Changed?.Invoke();
        }
        InvalidateVisual();
    }

    /// <summary>
    /// Connected eraser: tap a stroke and it plus every touching stroke of
    /// the same colour (transitively) is erased.
    /// </summary>
    private void EraseConnectedAt(Point p)
    {
        int start = -1; double best = 20;
        for (int i = 0; i < Page.Strokes.Count; i++)
        {
            double d = SamplePoints(Page.Strokes[i]).Min(q => Distance(q, p));
            if (d < best) { best = d; start = i; }
        }
        if (start < 0) return;
        string colour = Page.Strokes[start].ColorHex;
        var remove = new HashSet<int> { start };
        var queue = new Queue<int>(new[] { start });
        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            for (int i = 0; i < Page.Strokes.Count; i++)
            {
                if (remove.Contains(i) || Page.Strokes[i].ColorHex != colour) continue;
                if (StrokesTouch(Page.Strokes[current], Page.Strokes[i]))
                {
                    remove.Add(i);
                    queue.Enqueue(i);
                }
            }
        }
        BeforeChange?.Invoke();
        foreach (int i in remove.OrderByDescending(i => i))
            Page.Strokes.RemoveAt(i);
        _selected.Clear();
        _cacheDirty = true;
        Changed?.Invoke();
        InvalidateVisual();
    }

    private static bool StrokesTouch(StrokeData a, StrokeData b)
    {
        double threshold = (a.Width + b.Width) / 2 + 4;
        var boundsA = a.Bounds; boundsA.Inflate(threshold, threshold);
        if (!boundsA.IntersectsWith(b.Bounds)) return false;
        foreach (var qa in DensePoints(a))
            foreach (var qb in DensePoints(b))
                if (Distance(qa, qb) <= threshold) return true;
        return false;
    }

    /// <summary>Arrow head length: fixed, does not follow pen width.</summary>
    private const double ArrowHeadLength = 46;

    /// <summary>Render a page as a small thumbnail image for the layer overview.</summary>
    public static System.Windows.Media.Imaging.RenderTargetBitmap RenderThumbnail(
        PageData page, double sourceWidth, double sourceHeight, int thumbWidth)
    {
        double scale = thumbWidth / Math.Max(1, sourceWidth);
        int thumbHeight = Math.Max(1, (int)(sourceHeight * scale));
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bg = page.Blackboard
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(page.BlackboardColorHex))
                : Brushes.White;
            dc.DrawRectangle(bg, null, new Rect(0, 0, thumbWidth, thumbHeight));
            DrawBackground(dc, DecodeBackground(page.BackgroundImageBase64), thumbWidth, thumbHeight);
            dc.PushTransform(new ScaleTransform(scale, scale));
            foreach (var stroke in page.Strokes)
            {
                // Thicken thin strokes so they stay visible at thumbnail size.
                var shown = stroke.Clone();
                shown.Width = Math.Max(shown.Width, 16);
                if (shown.Widths.Count > 0)
                    shown.Widths = shown.Widths.Select(w => Math.Max(w, 16)).ToList();
                DrawStroke(dc, shown, SmoothingKind.Strong);
            }
            dc.Pop();
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
            thumbWidth, thumbHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    private static void DrawArrowHead(DrawingContext dc, Brush brush, Point tip, Point from, double head)
    {
        double dx = tip.X - from.X, dy = tip.Y - from.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1 || head < 1) return;
        double ux = dx / len, uy = dy / len;
        // Long, narrow head so the arrow looks sharp, not blunt.
        var baseCentre = new Point(tip.X - ux * head * 0.92, tip.Y - uy * head * 0.92);
        double half = head * 0.30;
        var left = new Point(baseCentre.X - uy * half, baseCentre.Y + ux * half);
        var right = new Point(baseCentre.X + uy * half, baseCentre.Y - ux * half);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(tip, true, true);
            ctx.LineTo(left, true, false);
            ctx.LineTo(right, true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(brush, null, geo);
    }

    /// <summary>Stroke as a dense point list (shapes sampled along their outline).</summary>
    private static double AngleDeg(Point from, Point to) =>
        Math.Atan2(to.Y - from.Y, to.X - from.X) * 180 / Math.PI;

    private static Point Polar(Point centre, double deg, double len)
    {
        double rad = deg * Math.PI / 180;
        return new Point(centre.X + len * Math.Cos(rad), centre.Y + len * Math.Sin(rad));
    }

    /// <summary>First angle side: snap direction to 15-degree steps when close.</summary>
    private static Point SnapDirection(Point vertex, Point p)
    {
        double len = Math.Max(10, Distance(vertex, p));
        double deg = AngleDeg(vertex, p);
        double snapped = Math.Round(deg / 15) * 15;
        if (Math.Abs(snapped - deg) <= 4) deg = snapped;
        return Polar(vertex, deg, len);
    }

    /// <summary>Second angle side: snap the included angle to common angles.</summary>
    private static Point SnapAngleEnd(Point vertex, Point end1, Point p)
    {
        double len = Math.Max(10, Distance(vertex, p));
        double baseDeg = AngleDeg(vertex, end1);
        double deg = AngleDeg(vertex, p);
        double included = ((deg - baseDeg) % 360 + 360) % 360;
        if (included > 180) included -= 360; // signed, -180..180
        double snapped = Math.Round(Math.Abs(included) / 5) * 5;
        deg = baseDeg + Math.Sign(included == 0 ? 1 : included) * snapped;
        return Polar(vertex, deg, len);
    }

    private static (double A1, double Sweep, double Radius) AngleArc(StrokeData stroke)
    {
        var v = stroke.Points[0];
        double a1 = AngleDeg(v, stroke.Points[1]);
        double a2 = AngleDeg(v, stroke.Points[2]);
        double sweep = ((a2 - a1) % 360 + 360) % 360;
        if (sweep > 180) sweep -= 360;
        double radius = Math.Min(42,
            Math.Min(Distance(v, stroke.Points[1]), Distance(v, stroke.Points[2])) * 0.45);
        return (a1, sweep, radius);
    }

    /// <summary>When an angle is partially erased, keep its degree label as text.</summary>
    private static void AddAngleLabel(List<StrokeData> result, StrokeData stroke,
        Func<Point, bool> erased)
    {
        var (a1, sweep, radius) = AngleArc(stroke);
        if (radius < 8) return;
        var at = Polar(stroke.Points[0], a1 + sweep / 2, radius + 20);
        if (erased(at)) return;
        result.Add(new StrokeData
        {
            Shape = ShapeKind.TextLabel,
            Text = $"{Math.Abs(sweep):0}°",
            ColorHex = stroke.ColorHex,
            Width = Math.Max(16, stroke.Width * 3.2),
            Points = new List<Point> { at },
        });
    }

    private static void DrawAngle(DrawingContext dc, Pen pen, Brush brush, StrokeData stroke)
    {
        var v = stroke.Points[0];
        var e1 = stroke.Points[1];
        var e2 = stroke.Points[2];
        dc.DrawLine(pen, v, e1);
        if (Distance(v, e2) < 1) return;
        dc.DrawLine(pen, v, e2);
        var (a1, sweep, radius) = AngleArc(stroke);
        if (radius < 8) return;
        var arc = new StreamGeometry();
        using (var ctx = arc.Open())
        {
            ctx.BeginFigure(Polar(v, a1, radius), false, false);
            int steps = Math.Max(2, (int)(Math.Abs(sweep) / 3));
            for (int k = 1; k <= steps; k++)
                ctx.LineTo(Polar(v, a1 + sweep * k / steps, radius), true, false);
        }
        arc.Freeze();
        dc.DrawGeometry(null, pen, arc);
        var label = new FormattedText(
            $"{Math.Abs(sweep):0}°",
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft JhengHei UI, Segoe UI"),
            Math.Max(16, stroke.Width * 3.2), brush, 1.0);
        var at = Polar(v, a1 + sweep / 2, radius + 20);
        dc.DrawText(label, new Point(at.X - label.Width / 2, at.Y - label.Height / 2));
    }

    private static List<Point> DensePoints(StrokeData stroke)
    {
        if (stroke.Shape == ShapeKind.Freehand || stroke.Points.Count < 2)
            return stroke.Points;
        var pts = new List<Point>();
        void Segment(Point a, Point b)
        {
            int steps = Math.Max(1, (int)(Distance(a, b) / 4));
            for (int k = 0; k <= steps; k++) // include endpoint, else erasing
            // anywhere shortens every side's tail
                pts.Add(new Point(a.X + (b.X - a.X) * k / steps,
                                  a.Y + (b.Y - a.Y) * k / steps));
        }
        if (stroke.Shape == ShapeKind.Angle && stroke.Points.Count >= 3)
        {
            Segment(stroke.Points[0], stroke.Points[1]);
            pts.Add(new Point(double.NaN, double.NaN));
            Segment(stroke.Points[0], stroke.Points[2]);
            pts.Add(new Point(double.NaN, double.NaN));
            var (a1, sweep, radius) = AngleArc(stroke);
            if (radius >= 8)
            {
                int steps = Math.Max(2, (int)(Math.Abs(sweep) / 3));
                for (int k = 0; k <= steps; k++)
                    pts.Add(Polar(stroke.Points[0], a1 + sweep * k / steps, radius));
            }
        }
        else if (stroke.Shape is ShapeKind.Line or ShapeKind.Arrow or ShapeKind.DoubleArrow)
        {
            Segment(stroke.Points[0], stroke.Points[1]);
            pts.Add(stroke.Points[1]);
        }
        else if (stroke.Shape == ShapeKind.Table)
        {
            var r = new Rect(stroke.Points[0], stroke.Points[1]);
            int rows = Math.Max(1, stroke.Rows), cols = Math.Max(1, stroke.Cols);
            for (int i = 0; i <= cols; i++)
            {
                double x = r.X + r.Width * i / cols;
                Segment(new Point(x, r.Y), new Point(x, r.Bottom));
                pts.Add(new Point(double.NaN, double.NaN)); // subpath break
            }
            for (int j = 0; j <= rows; j++)
            {
                double y = r.Y + r.Height * j / rows;
                Segment(new Point(r.X, y), new Point(r.Right, y));
                pts.Add(new Point(double.NaN, double.NaN));
            }
            pts.Add(r.BottomRight);
        }
        else if (stroke.Shape == ShapeKind.Triangle && stroke.Points.Count >= 3)
        {
            Segment(stroke.Points[0], stroke.Points[1]);
            pts.Add(new Point(double.NaN, double.NaN));
            Segment(stroke.Points[1], stroke.Points[2]);
            pts.Add(new Point(double.NaN, double.NaN));
            Segment(stroke.Points[2], stroke.Points[0]);
            pts.Add(stroke.Points[0]);
        }
        else
        {
            var r = new Rect(stroke.Points[0], stroke.Points[1]);
            if (stroke.Shape == ShapeKind.Rectangle)
            {
                Segment(r.TopLeft, r.TopRight);
                Segment(r.TopRight, r.BottomRight);
                Segment(r.BottomRight, r.BottomLeft);
                Segment(r.BottomLeft, r.TopLeft);
                pts.Add(r.TopLeft);
            }
            else // Ellipse / CircleCenter
            {
                if (stroke.Shape == ShapeKind.CircleCenter)
                {
                    pts.Add(new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
                    pts.Add(new Point(double.NaN, double.NaN)); // dot is its own subpath
                }
                for (int k = 0; k <= 72; k++)
                {
                    double a = k * 2 * Math.PI / 72;
                    pts.Add(new Point(r.X + r.Width / 2 + r.Width / 2 * Math.Cos(a),
                                      r.Y + r.Height / 2 + r.Height / 2 * Math.Sin(a)));
                }
            }
        }
        return pts;
    }

    /// <summary>Precise eraser: removes stroke points within the radius, splitting strokes.</summary>
    private void EraseAt(Point p)
    {
        // Precise eraser: only the exact part the path touches is removed
        // (radius follows the pen width).
        double radius = Math.Max(4, PenWidth * 0.9);
        bool anyHit = Page.Strokes.Any(s =>
            DensePoints(s).Any(q => Distance(q, p) <= radius + s.Width / 2));
        if (!anyHit) return;
        if (!_eraseSnapshotTaken)
        {
            BeforeChange?.Invoke();
            _eraseSnapshotTaken = true;
        }
        var result = new List<StrokeData>();
        foreach (var stroke in Page.Strokes)
        {
            if (!DensePoints(stroke).Any(q => Distance(q, p) <= radius + stroke.Width / 2))
            {
                result.Add(stroke); // untouched: keep shape (angle arc/label)
                continue;
            }
            // Shapes split like freehand: only the touched part is erased.
            SplitErase(result, stroke, q => Distance(q, p) <= radius + stroke.Width / 2);
            if (stroke.Shape == ShapeKind.Angle)
                AddAngleLabel(result, stroke,
                    q => Distance(q, p) <= radius + stroke.Width / 2);
        }
        Page.Strokes = result;
        _selected.Clear();
        _cacheDirty = true;
        InvalidateVisual();
    }


    /// <summary>Split a stroke by an erase test, keeping each remaining
    /// segment's dash phase so dashed/dotted lines do not shift.</summary>
    private static void SplitErase(List<StrokeData> result, StrokeData stroke,
        Func<Point, bool> erased)
    {
        var segment = new List<Point>();
        double run = 0, segPhase = stroke.DashPhase;
        Point? prev = null;
        foreach (var q in DensePoints(stroke))
        {
            if (double.IsNaN(q.X))
            {
                if (segment.Count > 0)
                { result.Add(CloneSegment(stroke, segment, segPhase)); segment = new(); }
                prev = null;
                run = 0; // each subpath (angle side, table line...) restarts its dash
                continue;
            }
            if (prev is Point pv) run += Distance(pv, q);
            prev = q;
            if (erased(q))
            {
                if (segment.Count > 0)
                { result.Add(CloneSegment(stroke, segment, segPhase)); segment = new(); }
            }
            else
            {
                if (segment.Count == 0) segPhase = stroke.DashPhase + run;
                segment.Add(q);
            }
        }
        if (segment.Count > 0) result.Add(CloneSegment(stroke, segment, segPhase));
    }

    private static StrokeData CloneSegment(StrokeData stroke, List<Point> segment, double phase)
    {
        var clone = CloneWith(stroke, segment, phase);
        // A lone centre point redraws as a plain dot: keep the original
        // centre-dot size instead of shrinking to pen width.
        if (segment.Count == 1 && stroke.Shape == ShapeKind.CircleCenter)
            clone.Width = Math.Max(3, stroke.Width * 0.9) * 2;
        return clone;
    }

    private static StrokeData CloneWith(StrokeData s, List<Point> points, double phase = 0) => new()
    {
        Points = points,
        ColorHex = s.ColorHex,
        Width = s.Width,
        Highlighter = s.Highlighter,
        // Segments are polylines: keeping the original shape kind would
        // redraw a rectangle/ellipse from the first two segment points and
        // make ink outside the erased area vanish or move.
        Shape = ShapeKind.Freehand,
        Dash = s.Dash,
        DashPhase = phase,
        Rows = s.Rows,
        Cols = s.Cols,
    };

    private static double Distance(Point a, Point b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Force a full redraw (page switch, undo/redo, smoothing change).</summary>
    public void Refresh()
    {
        _cacheDirty = true;
        RedrawLiveStroke();
        InvalidateVisual();
    }


    // ---- Lasso selection: select / move / scale / rotate / copy-paste ----

    public int SelectedCount => _selected.Count;
    public int ClipboardCount => _clipboard.Count;

    public Rect SelectionBounds
    {
        get
        {
            Rect bounds = Rect.Empty;
            foreach (int i in _selected)
                if (i >= 0 && i < Page.Strokes.Count)
                    bounds.Union(Page.Strokes[i].Bounds);
            return bounds;
        }
    }

    public void ClearSelection()
    {
        if (_selected.Count == 0) return;
        _selected.Clear();
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public void SelectAll()
    {
        _selected.Clear();
        for (int i = 0; i < Page.Strokes.Count; i++) _selected.Add(i);
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public int CopySelection()
    {
        _clipboard = _selected.OrderBy(i => i)
            .Where(i => i >= 0 && i < Page.Strokes.Count)
            .Select(i => Page.Strokes[i].Clone()).ToList();
        _pasteCount = 0;
        return _clipboard.Count;
    }

    public void PasteClipboard()
    {
        if (_clipboard.Count == 0) return;
        BeforeChange?.Invoke();
        _pasteCount++;
        double offset = 24 * _pasteCount;
        _selected.Clear();
        foreach (var stroke in _clipboard)
        {
            var copy = stroke.Transformed(q => new Point(q.X + offset, q.Y + offset));
            Page.Strokes.Add(copy);
            _selected.Add(Page.Strokes.Count - 1);
        }
        _cacheDirty = true;
        SelectionChanged?.Invoke();
        Changed?.Invoke();
        InvalidateVisual();
    }

    public void DuplicateSelection()
    {
        if (CopySelection() > 0) PasteClipboard();
    }

    public void DeleteSelection()
    {
        if (_selected.Count == 0) return;
        BeforeChange?.Invoke();
        foreach (int i in _selected.OrderByDescending(i => i))
            if (i >= 0 && i < Page.Strokes.Count) Page.Strokes.RemoveAt(i);
        _selected.Clear();
        _cacheDirty = true;
        SelectionChanged?.Invoke();
        Changed?.Invoke();
        InvalidateVisual();
    }

    public void ScaleSelection(double factor)
    {
        var bounds = SelectionBounds;
        if (bounds.IsEmpty) return;
        var centre = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        TransformSelection(q => new Point(
            centre.X + (q.X - centre.X) * factor,
            centre.Y + (q.Y - centre.Y) * factor), factor);
    }

    public void RotateSelection(double degrees)
    {
        var bounds = SelectionBounds;
        if (bounds.IsEmpty) return;
        var centre = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        double rad = degrees * Math.PI / 180;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        ConvertShapesToPolygons();
        TransformSelection(q =>
        {
            double dx = q.X - centre.X, dy = q.Y - centre.Y;
            return new Point(centre.X + dx * cos - dy * sin, centre.Y + dx * sin + dy * cos);
        });
    }

    public void NudgeSelection(double dx, double dy) =>
        TransformSelection(q => new Point(q.X + dx, q.Y + dy));

    private void TransformSelection(Func<Point, Point> map, double widthScale = 1)
    {
        if (_selected.Count == 0) return;
        BeforeChange?.Invoke();
        ApplyTransform(map, widthScale);
        Changed?.Invoke();
    }

    private void ApplyTransform(Func<Point, Point> map, double widthScale = 1)
    {
        foreach (int i in _selected)
        {
            if (i < 0 || i >= Page.Strokes.Count) continue;
            var stroke = Page.Strokes[i];
            stroke.Points = stroke.Points.Select(map).ToList();
            if (widthScale != 1)
                stroke.Width = Math.Clamp(stroke.Width * widthScale, 1, 60);
        }
        _cacheDirty = true;
        InvalidateVisual();
    }

    /// <summary>Rotated rectangles/ellipses cannot stay two-point shapes; bake them to polygons.</summary>
    private void ConvertShapesToPolygons()
    {
        foreach (int i in _selected.OrderByDescending(x => x).ToList())
        {
            if (i < 0 || i >= Page.Strokes.Count) continue;
            var stroke = Page.Strokes[i];
            if (stroke.Shape is ShapeKind.Freehand or ShapeKind.Line
                    or ShapeKind.Arrow or ShapeKind.DoubleArrow
                || stroke.Points.Count < 2) continue;
            if (stroke.Shape == ShapeKind.Table)
            {
                // A rotated table becomes its grid lines as freehand strokes.
                var tr = new Rect(stroke.Points[0], stroke.Points[1]);
                int rows = Math.Max(1, stroke.Rows), cols = Math.Max(1, stroke.Cols);
                var lines = new List<StrokeData>();
                for (int k = 0; k <= cols; k++)
                {
                    double x = tr.X + tr.Width * k / cols;
                    var line = stroke.Clone();
                    line.Shape = ShapeKind.Freehand;
                    line.Points = new List<Point> { new(x, tr.Y), new(x, tr.Bottom) };
                    lines.Add(line);
                }
                for (int k = 0; k <= rows; k++)
                {
                    double y = tr.Y + tr.Height * k / rows;
                    var line = stroke.Clone();
                    line.Shape = ShapeKind.Freehand;
                    line.Points = new List<Point> { new(tr.X, y), new(tr.Right, y) };
                    lines.Add(line);
                }
                Page.Strokes.RemoveAt(i);
                Page.Strokes.InsertRange(i, lines);
                var remapped = _selected
                    .SelectMany(idx => idx == i
                        ? Enumerable.Range(i, lines.Count)
                        : new[] { idx > i ? idx + lines.Count - 1 : idx })
                    .ToList();
                _selected.Clear();
                _selected.UnionWith(remapped);
                continue;
            }
            if (stroke.Shape == ShapeKind.Triangle)
            {
                if (stroke.Points.Count >= 3)
                    stroke.Points = new List<Point>(stroke.Points) { stroke.Points[0] };
                stroke.Shape = ShapeKind.Freehand;
                continue;
            }
            var r = new Rect(stroke.Points[0], stroke.Points[1]);
            if (stroke.Shape == ShapeKind.Rectangle)
            {
                stroke.Points = new List<Point>
                {
                    r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft, r.TopLeft,
                };
            }
            else
            {
                var pts = new List<Point>();
                for (int k = 0; k <= 48; k++)
                {
                    double a = k * 2 * Math.PI / 48;
                    pts.Add(new Point(r.X + r.Width / 2 + r.Width / 2 * Math.Cos(a),
                                      r.Y + r.Height / 2 + r.Height / 2 * Math.Sin(a)));
                }
                stroke.Points = pts;
            }
            stroke.Shape = ShapeKind.Freehand;
        }
    }

    private Point RotateHandleCentre(Rect bounds) =>
        new(bounds.X + bounds.Width / 2, Math.Max(20, bounds.Y - 36));
    private Point ScaleHandleCentre(Rect bounds) => new(bounds.Right, bounds.Bottom);

    private void BeginLasso(Point p)
    {
        if (_selected.Count > 0)
        {
            var bounds = SelectionBounds;
            if (!bounds.IsEmpty)
            {
                var inflated = bounds; inflated.Inflate(12, 12);
                if (Distance(p, RotateHandleCentre(inflated)) <= 28)
                { StartTransformDrag(DragMode.Rotate, p, inflated); return; }
                if (Distance(p, ScaleHandleCentre(inflated)) <= 28)
                { StartTransformDrag(DragMode.Scale, p, inflated); return; }
                if (inflated.Contains(p))
                { StartTransformDrag(DragMode.Move, p, inflated); return; }
            }
        }
        _drag = DragMode.Lasso;
        _lassoPoints = new List<Point> { p };
        InvalidateVisual();
    }

    private void StartTransformDrag(DragMode mode, Point p, Rect bounds)
    {
        _drag = mode;
        _dragStart = p;
        _dragBounds = bounds;
        _dragUndoTaken = false;
        if (mode == DragMode.Rotate) ConvertShapesToPolygons();
        _dragSnapshot = _selected.OrderBy(i => i)
            .Where(i => i >= 0 && i < Page.Strokes.Count)
            .Select(i => (new List<Point>(Page.Strokes[i].Points), Page.Strokes[i].Width))
            .ToList();
    }

    private void DragTo(Point p)
    {
        if (_drag == DragMode.Lasso)
        {
            var last = _lassoPoints[^1];
            if (Distance(p, last) >= 3) { _lassoPoints.Add(p); InvalidateVisual(); }
            return;
        }
        var centre = new Point(_dragBounds.X + _dragBounds.Width / 2,
                               _dragBounds.Y + _dragBounds.Height / 2);
        Func<Point, Point> map;
        double widthScale = 1;
        switch (_drag)
        {
            case DragMode.Move:
                double dx = p.X - _dragStart.X, dy = p.Y - _dragStart.Y;
                if (!_dragUndoTaken && dx * dx + dy * dy < 9) return;
                map = q => new Point(q.X + dx, q.Y + dy);
                break;
            case DragMode.Scale:
                double startDist = Math.Max(10, Distance(_dragStart, centre));
                double factor = Math.Clamp(Distance(p, centre) / startDist, 0.1, 8);
                widthScale = factor;
                map = q => new Point(centre.X + (q.X - centre.X) * factor,
                                     centre.Y + (q.Y - centre.Y) * factor);
                break;
            case DragMode.Rotate:
                double a0 = Math.Atan2(_dragStart.Y - centre.Y, _dragStart.X - centre.X);
                double a1 = Math.Atan2(p.Y - centre.Y, p.X - centre.X);
                double cos = Math.Cos(a1 - a0), sin = Math.Sin(a1 - a0);
                map = q =>
                {
                    double ddx = q.X - centre.X, ddy = q.Y - centre.Y;
                    return new Point(centre.X + ddx * cos - ddy * sin,
                                     centre.Y + ddx * sin + ddy * cos);
                };
                break;
            default:
                return;
        }
        if (!_dragUndoTaken) { BeforeChange?.Invoke(); _dragUndoTaken = true; }
        // Restore the snapshot, then apply the total transform (no drift).
        var indices = _selected.OrderBy(i => i)
            .Where(i => i >= 0 && i < Page.Strokes.Count).ToList();
        for (int k = 0; k < Math.Min(indices.Count, _dragSnapshot.Count); k++)
        {
            Page.Strokes[indices[k]].Points = new List<Point>(_dragSnapshot[k].Points);
            Page.Strokes[indices[k]].Width = _dragSnapshot[k].Width;
        }
        ApplyTransform(map, widthScale);
    }

    private void EndDrag()
    {
        var mode = _drag;
        _drag = DragMode.None;
        if (mode == DragMode.Lasso)
        {
            FinishLasso();
        }
        else if (_dragUndoTaken)
        {
            _cacheDirty = true;
            Changed?.Invoke();
        }
        _lassoPoints = new List<Point>();
        InvalidateVisual();
    }

    private void FinishLasso()
    {
        _selected.Clear();
        if (_lassoPoints.Count >= 3)
        {
            double minX = _lassoPoints.Min(q => q.X), maxX = _lassoPoints.Max(q => q.X);
            double minY = _lassoPoints.Min(q => q.Y), maxY = _lassoPoints.Max(q => q.Y);
            if (maxX - minX < 12 && maxY - minY < 12)
            {
                // A tap: select the nearest stroke, if any.
                var tap = _lassoPoints[0];
                int best = -1; double bestDist = 18;
                for (int i = 0; i < Page.Strokes.Count; i++)
                {
                    double d = SamplePoints(Page.Strokes[i]).Min(q => Distance(q, tap));
                    if (d < bestDist) { bestDist = d; best = i; }
                }
                if (best >= 0) _selected.Add(best);
            }
            else
            {
                for (int i = 0; i < Page.Strokes.Count; i++)
                {
                    var samples = SamplePoints(Page.Strokes[i]);
                    // Any part of the stroke inside the loop selects it;
                    // requiring most points inside made long strokes unselectable.
                    if (samples.Any(q => PointInPolygon(q, _lassoPoints)))
                        _selected.Add(i);
                }
            }
        }
        SelectionChanged?.Invoke();
    }

    private static List<Point> SamplePoints(StrokeData stroke)
    {
        if (stroke.Shape == ShapeKind.Freehand || stroke.Points.Count < 2)
            return stroke.Points;
        var r = new Rect(stroke.Points[0], stroke.Points[1]);
        if (stroke.Shape is ShapeKind.Line or ShapeKind.Arrow or ShapeKind.DoubleArrow)
            return new List<Point>
            {
                stroke.Points[0], stroke.Points[1],
                new((stroke.Points[0].X + stroke.Points[1].X) / 2,
                    (stroke.Points[0].Y + stroke.Points[1].Y) / 2),
            };
        if (stroke.Shape == ShapeKind.Triangle && stroke.Points.Count >= 3)
            return new List<Point>(stroke.Points)
            {
                new(stroke.Points.Average(q => q.X), stroke.Points.Average(q => q.Y)),
            };
        if (stroke.Shape is ShapeKind.Rectangle or ShapeKind.Table)
            return new List<Point> { r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft,
                new(r.X + r.Width / 2, r.Y + r.Height / 2) };
        var pts = new List<Point>();
        for (int k = 0; k < 12; k++)
        {
            double a = k * 2 * Math.PI / 12;
            pts.Add(new Point(r.X + r.Width / 2 + r.Width / 2 * Math.Cos(a),
                              r.Y + r.Height / 2 + r.Height / 2 * Math.Sin(a)));
        }
        return pts;
    }

    private static bool PointInPolygon(Point p, List<Point> polygon)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var a = polygon[i]; var b = polygon[j];
            if ((a.Y > p.Y) != (b.Y > p.Y)
                && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    private void DrawSelectionOverlay(DrawingContext dc)
    {
        var blue = new SolidColorBrush(Color.FromRgb(0x1E, 0x88, 0xE5));
        blue.Freeze();
        if (_drag == DragMode.Lasso && _lassoPoints.Count > 1)
        {
            var pen = new Pen(blue, 2) { DashStyle = DashStyles.Dash };
            pen.Freeze();
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(_lassoPoints[0], false, true);
                for (int i = 1; i < _lassoPoints.Count; i++)
                    ctx.LineTo(_lassoPoints[i], true, false);
            }
            geo.Freeze();
            dc.DrawGeometry(null, pen, geo);
        }
        if (_blockErasing)
        {
            var red = new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35));
            red.Freeze();
            var blockPen = new Pen(red, 2) { DashStyle = DashStyles.Dash };
            blockPen.Freeze();
            var blockFill = new SolidColorBrush(Color.FromArgb(36, 0xE5, 0x39, 0x35));
            blockFill.Freeze();
            dc.DrawRectangle(blockFill, blockPen, _blockRect);
        }
        if (_selected.Count == 0) return;
        var bounds = SelectionBounds;
        if (bounds.IsEmpty) return;
        bounds.Inflate(12, 12);
        var fill = new SolidColorBrush(Color.FromArgb(28, 0x1E, 0x88, 0xE5));
        fill.Freeze();
        var borderPen = new Pen(blue, 2) { DashStyle = DashStyles.Dash };
        borderPen.Freeze();
        dc.DrawRectangle(fill, borderPen, bounds);
        // Rotate handle above the top edge, scale handle at bottom-right.
        var rotate = RotateHandleCentre(bounds);
        var linePen = new Pen(blue, 1.5); linePen.Freeze();
        dc.DrawLine(linePen, new Point(bounds.X + bounds.Width / 2, bounds.Y), rotate);
        dc.DrawEllipse(Brushes.White, linePen, rotate, 13, 13);
        var glyph = new FormattedText("⟳", System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI"), 16, blue,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(glyph, new Point(rotate.X - glyph.Width / 2, rotate.Y - glyph.Height / 2));
        var scale = ScaleHandleCentre(bounds);
        dc.DrawRectangle(Brushes.White, linePen,
            new Rect(scale.X - 11, scale.Y - 11, 22, 22));
        var scaleGlyph = new FormattedText("⤡", System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI"), 14, blue,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(scaleGlyph, new Point(scale.X - scaleGlyph.Width / 2,
                                          scale.Y - scaleGlyph.Height / 2));
    }

    /// <summary>Render current page strokes to a PNG file.</summary>
    public void ExportPng(string path, string? blackboardColorHex)
    {
        int w = Math.Max(1, (int)ActualWidth);
        int h = Math.Max(1, (int)ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(blackboardColorHex != null
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(blackboardColorHex))
                : Brushes.Transparent,
                null, new Rect(0, 0, w, h));
            DrawBackground(dc, BackgroundImage, w, h);
            foreach (var stroke in Page.Strokes) DrawStroke(dc, stroke, Smoothing);
        }
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = new FileStream(path, FileMode.Create);
        encoder.Save(fs);
    }
}
