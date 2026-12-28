using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;

namespace ChalkLayer;

/// <summary>Freehand stroke or a two-point shape (line / rectangle / ellipse).</summary>
public enum ShapeKind { Freehand, Line, Rectangle, Ellipse, Triangle, Arrow, DoubleArrow, Table, CircleCenter, Angle, TextLabel }

/// <summary>One pen stroke. Points are in overlay (device-independent) coordinates.</summary>
public sealed class StrokeData
{
    public List<Point> Points { get; set; } = new();
    public string ColorHex { get; set; } = "#FF0000";
    /// <summary>Bucket fill colour for closed shapes; empty = no fill.</summary>
    public string FillColorHex { get; set; } = "";
    public double Width { get; set; } = 6;
    public bool Highlighter { get; set; }
    public ShapeKind Shape { get; set; } = ShapeKind.Freehand;
    /// <summary>Line style: 0 solid, 1 dashed, 2 dotted.</summary>
    public int Dash { get; set; }
    /// <summary>Dash pattern phase in px along the path, so erasing a dashed
    /// stroke does not make the remaining dashes jump.</summary>
    public double DashPhase { get; set; }
    /// <summary>Per-point widths for the fountain pen (parallel to Points).</summary>
    public List<double> Widths { get; set; } = new();
    /// <summary>Table grid size (Shape == Table only).</summary>
    public int Rows { get; set; }
    /// <summary>Text for Shape == TextLabel (e.g. an angle degree label).</summary>
    public string Text { get; set; } = "";
    public int Cols { get; set; }

    public StrokeData Clone() => new()
    {
        Points = new List<Point>(Points),
        ColorHex = ColorHex,
        FillColorHex = FillColorHex,
        Width = Width,
        Highlighter = Highlighter,
        Shape = Shape,
        Dash = Dash,
        DashPhase = DashPhase,
        Widths = new List<double>(Widths),
        Rows = Rows,
        Text = Text,
        Cols = Cols,
    };

    /// <summary>
    /// Bounding box of the stroke points. Reserved for the planned lasso
    /// selection / move / scale / rotate / copy-paste features: strokes are
    /// point lists, so whole-stroke selection and coordinate transforms
    /// (translate, scale about a centre, rotate about a centre) are simple
    /// point mappings. Note: a rotated rectangle/ellipse cannot be stored
    /// as a two-point shape; that feature should convert such shapes to
    /// freehand polygon points (or add a rotation field) when implemented.
    /// </summary>
    [JsonIgnore]
    public Rect Bounds
    {
        get
        {
            if (Points.Count == 0) return Rect.Empty;
            double minX = Points.Min(q => q.X), maxX = Points.Max(q => q.X);
            double minY = Points.Min(q => q.Y), maxY = Points.Max(q => q.Y);
            return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
        }
    }

    /// <summary>Copy of this stroke with every point mapped (move/scale/rotate).</summary>
    public StrokeData Transformed(Func<Point, Point> map)
    {
        var copy = Clone();
        copy.Points = Points.Select(map).ToList();
        return copy;
    }

    public Color Color
    {
        get
        {
            var c = (Color)ColorConverter.ConvertFromString(ColorHex);
            if (Highlighter) c.A = 90; // translucent marker
            return c;
        }
    }
}

/// <summary>Strokes belonging to one manually-synced page.</summary>
public sealed class PageData
{
    public List<StrokeData> Strokes { get; set; } = new();
    public bool Blackboard { get; set; }
    /// <summary>Blackboard background colour (black / white / eye-care tints).</summary>
    public string BlackboardColorHex { get; set; } = "#1B2A24"; // 深綠 (default since 1.0.2)
    /// <summary>Imported PNG shown as this page's background picture
    /// (base64; empty = none). Not editable ink.</summary>
    public string BackgroundImageBase64 { get; set; } = "";

    public PageData Clone() => new()
    {
        Strokes = Strokes.Select(s => s.Clone()).ToList(),
        Blackboard = Blackboard,
        BlackboardColorHex = BlackboardColorHex,
        BackgroundImageBase64 = BackgroundImageBase64,
    };
}

/// <summary>Serializable session file (.json).</summary>
public sealed class SessionData
{
    public int Version { get; set; } = 1;
    public int CurrentPage { get; set; }
    public List<PageData> Pages { get; set; } = new();
}
