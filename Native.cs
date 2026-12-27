using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ChalkLayer;

/// <summary>Win32 helpers: click-through overlay and global hotkeys.</summary>
internal static class Native
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExLayered = 0x00080000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>
    /// When clickThrough is true the overlay lets all mouse/touch input pass to
    /// the e-book software underneath; the separate toolbar window is unaffected.
    /// </summary>
    public static void SetClickThrough(Window window, bool clickThrough)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int style = GetWindowLong(hwnd, GwlExStyle);
        style |= WsExLayered | WsExToolWindow; // keep off Alt-Tab / taskbar
        style = clickThrough ? style | WsExTransparent : style & ~WsExTransparent;
        SetWindowLong(hwnd, GwlExStyle, style);
    }

    /// <summary>
    /// The overlay must never take activation: activating a topmost window
    /// raises it above the (also topmost) toolbar, so the invisible overlay
    /// would swallow every click meant for 「結束 ✕」/ mode toggle and ink
    /// would draw over the panel (v0.2 bug). WS_EX_NOACTIVATE keeps clicks
    /// writing without stealing focus or z-order from the toolbar/e-book.
    /// </summary>
    public static void SetNoActivate(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int style = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, style | WsExNoActivate | WsExLayered | WsExToolWindow);
    }

    /// <summary>Raise a window to the top of the topmost band without activating it.</summary>
    public static void BringToFrontNoActivate(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        const uint swpNoSize = 0x0001, swpNoMove = 0x0002, swpNoActivate = 0x0010;
        // HWND_TOPMOST (-1) puts it in the topmost band; HWND_TOP (0) then
        // puts it at the very top of that band, above the overlay window.
        SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, swpNoSize | swpNoMove | swpNoActivate);
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, swpNoSize | swpNoMove | swpNoActivate);
    }

    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;

    public static bool RegisterGlobalHotKey(Window window, int id, uint modifiers, uint virtualKey)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        return hwnd != IntPtr.Zero && RegisterHotKey(hwnd, id, modifiers, virtualKey);
    }

    public static void UnregisterGlobalHotKey(Window window, int id)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero) UnregisterHotKey(hwnd, id);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hDC, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h,
        IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObj);

    /// <summary>Snapshot of the primary screen (desktop + ink) at physical pixels.</summary>
    public static BitmapSource? CapturePrimaryScreen(int widthPx, int heightPx)
    {
        if (widthPx <= 0 || heightPx <= 0) return null;
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr bmp = CreateCompatibleBitmap(screenDc, widthPx, heightPx);
        try
        {
            SelectObject(memDc, bmp);
            if (!BitBlt(memDc, 0, 0, widthPx, heightPx, screenDc, 0, 0, 0x00CC0020))
                return null;
            var source = Imaging.CreateBitmapSourceFromHBitmap(
                bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            DeleteObject(bmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
