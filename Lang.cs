using System.IO;
using System.Text.Json;
using System.Linq;

namespace ChalkLayer;

/// <summary>UI language toggle (Chinese default / English). The choice is
/// saved to ChalkLayer.json next to the exe (falling back to AppData when
/// that folder is not writable) so the app starts in the chosen language.
/// All UI strings go through T(zh, en) so both languages stay in sync.</summary>
public static class Lang
{
    public static bool English;
    /// <summary>Saved main-panel row order (keys), null = default.</summary>
    public static string[]? StripOrder;
    public static string[]? MoreOrder;
    public static string[]? ShapeOrder;
    public static string[]? ColorOrder;
    /// <summary>Per-submenu vertical drag offset, by submenu kind name.</summary>
    public static System.Collections.Generic.Dictionary<string, double> SubmenuShift = new();
    /// <summary>Chosen export folder; null until first export asks.</summary>
    public static string? ExportDir;
    public static string T(string zh, string en) => English ? en : zh;

    private static string SettingsPath =>
        Path.Combine(AppContext.BaseDirectory, "ChalkLayer.json");

    private static string FallbackPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ChalkLayer", "ChalkLayer.json");

    public static void Load()
    {
        foreach (var path in new[] { SettingsPath, FallbackPath })
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("language", out var lang))
                    English = lang.GetString() == "en";
                string[]? ReadOrder(string name) =>
                    doc.RootElement.TryGetProperty(name, out var o) &&
                    o.ValueKind == JsonValueKind.Array
                        ? o.EnumerateArray().Select(e => e.GetString() ?? "").ToArray()
                        : null;
                StripOrder = ReadOrder("stripOrder");
                MoreOrder = ReadOrder("moreOrder");
                ShapeOrder = ReadOrder("shapeOrder");
                ColorOrder = ReadOrder("colorOrder");
                if (doc.RootElement.TryGetProperty("exportDir", out var edir))
                    ExportDir = edir.GetString();
                if (doc.RootElement.TryGetProperty("submenuShift", out var shift) &&
                    shift.ValueKind == JsonValueKind.Object)
                    SubmenuShift = shift.EnumerateObject()
                        .ToDictionary(p => p.Name, p => p.Value.GetDouble());
                return;
            }
            catch { /* unreadable settings: keep Chinese default */ }
        }
    }

    public static void Save()
    {
        string json = JsonSerializer.Serialize(new
        {
            language = English ? "en" : "zh",
            stripOrder = StripOrder,
            moreOrder = MoreOrder,
            shapeOrder = ShapeOrder,
            colorOrder = ColorOrder,
            submenuShift = SubmenuShift,
            exportDir = ExportDir,
        });
        try { File.WriteAllText(SettingsPath, json); return; }
        catch { /* exe folder not writable: fall back to AppData */ }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FallbackPath)!);
            File.WriteAllText(FallbackPath, json);
        }
        catch { /* cannot persist; language still applies this session */ }
    }
}
