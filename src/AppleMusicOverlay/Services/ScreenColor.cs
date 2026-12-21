using System.Runtime.InteropServices;
using System.Windows.Media;

namespace AppleMusicOverlay.Services;

internal static class ScreenColor
{
    // Read just the selected pixel, including on monitors with negative coordinates.
    public static Color? Read()
    {
        if (!GetCursorPos(out var point)) return null;
        nint dc = GetDC(0);
        if (dc == 0) return null;
        try
        {
            uint rgb = GetPixel(dc, point.X, point.Y);
            return rgb == uint.MaxValue ? null : Color.FromRgb((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16));
        }
        finally { ReleaseDC(0, dc); }
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
}
