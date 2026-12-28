using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint view, ref ScreenPoint point);
    [DllImport("user32.dll")] static extern nint GetDC(nint view);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint view, nint dc);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("gdi32.dll")] static extern bool BitBlt(nint dst, int x, int y, int width, int height, nint src,
        int sx, int sy, int op);

    internal readonly record struct TaCallout(int Left, int Right, int Center, int Height);
    internal sealed record TaCalloutScanResult(TaCallout[] Callouts, int BluePixelHits, int OutOfRangeSizeHits,
        double AverageLuma, uint WindowDpi, string? Diagnostic);

    // SOLIDWORKS draws these labels inside the graphics view; they have no separate HWND.
    // Detect candidate frames in memory only. Never select one without an exact native tooltip.
    static TaCalloutScanResult CaptureCalloutsWithDiagnostics(nint view)
    {
        Need(GetClientRect(view, out var r) && r.Right > 0 && r.Bottom > 0 &&
            (long)r.Right*r.Bottom <= 20_000_000, "不支持当前模型视图大小。");
        uint dpi = 96;
        try
        {
            uint queried = GetDpiForWindow(view);
            if (queried > 0) dpi = queried;
        }
        catch { }
        var rect = new Rectangle(0, 0, r.Right, r.Bottom);
        using var bmp = new Bitmap(r.Right, r.Bottom, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(bmp))
        {
            var src = GetDC(view);
            Need(src != 0, "无法读取模型视图。");
            try
            {
                var dst = graphics.GetHdc();
                try { Need(BitBlt(dst, 0, 0, r.Right, r.Bottom, src, 0, 0, 0xCC0020), "读取标注失败。"); }
                finally { graphics.ReleaseHdc(dst); }
            }
            finally { ReleaseDC(view, src); }
        }
        var bits = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        int[] buffer = new int[rect.Width * rect.Height];
        try
        {
            Need(bits.Stride == rect.Width*4, "不支持此像素排列。");
            Marshal.Copy(bits.Scan0, buffer, 0, buffer.Length);
        }
        finally { bmp.UnlockBits(bits); }
        return AnalyzeCallouts(buffer, r.Right, r.Bottom, dpi);
    }

    static TaCallout[] CaptureCallouts(nint view) => CaptureCalloutsWithDiagnostics(view).Callouts;

    internal static TaCallout[] FindCallouts(int[] buffer, int width, int height) =>
        AnalyzeCallouts(buffer, width, height, 96).Callouts;

    internal static TaCalloutScanResult AnalyzeCallouts(int[] buffer, int width, int height, uint windowDpi = 96)
    {
        Need(width > 0 && height > 0 && (long)width * height == buffer.Length, "标注视图大小无效。");
        int Color(int x, int y) => buffer[y*width + x] & 0xffffff;
        const int blue = 0x53a9ff;
        var found = new List<TaCallout>();
        int blueHits = 0;
        int outOfRangeSizeHits = 0;

        int stepX = Math.Max(1, width / 64);
        int stepY = Math.Max(1, height / 64);
        double lumaSum = 0;
        int lumaSamples = 0;
        for (int sy = 0; sy < height; sy += stepY)
        for (int sx = 0; sx < width; sx += stepX)
        {
            int c = Color(sx, sy);
            int cr = (c >> 16) & 0xFF, cg = (c >> 8) & 0xFF, cb = c & 0xFF;
            lumaSum += 0.299 * cr + 0.587 * cg + 0.114 * cb;
            lumaSamples++;
        }
        double avgLuma = lumaSamples > 0 ? lumaSum / lumaSamples : 0;

        for (int y = 1; y < height - 15; y++)
        for (int x = 1; x < width - 48; x++)
        {
            if (Color(x, y) != blue) continue;
            blueHits++;
            if (Color(x - 1, y) != 0xffffff || Color(x, y - 1) != 0) continue;
            int bottom = y;
            while (bottom < height && Color(x, bottom) == blue) bottom++;
            int size = bottom - y;
            if (size is < 16 or > 110)
            {
                if (size >= 8) outOfRangeSizeHits++;
                continue;
            }
            if (bottom >= height || x + size*4 >= width) continue;
            // The leader can interrupt the upper OR lower black edge. Measure both.
            int right = x;
            foreach (var row in new[] { y - 1, bottom - 1, bottom - 2 })
            {
                int edge = x + size / 3;
                while (edge < width && Color(edge, row) == 0) edge++;
                right = Math.Max(right, edge);
            }
            if (right - x < size*2 || right + 3*size >= width) continue;
            // One-pixel rounding at the top/bottom border is DPI dependent.
            for (int d = right - 1; d >= right - 3; d--)
            {
                if (!Enumerable.Range(y + 1, size - 3).All(row => Color(d, row) == 0)) continue;
                int rightBound = d + 1;
                int centerY = (bottom + y) / 2;
                if (x >= 1 && rightBound > x && rightBound < width && centerY >= 1 && centerY < height)
                    found.Add(new(x, rightBound, centerY, size));
                break;
            }
        }

        string? diagnostic = null;
        if (found.Count == 0)
        {
            int scalePct = (int)Math.Round(windowDpi * 100.0 / 96.0);
            if (outOfRangeSizeHits > 0 || windowDpi > 192)
            {
                diagnostic = $"未识别到有效的 TolAnalyst 约束标注：疑似高 DPI 缩放异常或标注高度超出支持范围（当前 DPI={windowDpi}，约 {scalePct}%，异常高度命中 {outOfRangeSizeHits} 处，支持范围 16..110 px）。请调整显示缩放至 100%–200% 并使用 SOLIDWORKS 浅色主题后重试。";
            }
            else if (blueHits == 0)
            {
                string themeHint = avgLuma < 140 ? "检测到视口偏暗，疑似使用了深色/中深色主题。" : "";
                diagnostic = $"未命中 TolAnalyst 标注目标色（0x53A9FF，视口平均亮度 {avgLuma:F0}/255，DPI={windowDpi}/{scalePct}%）。{themeHint}TolAnalyst 标注识别要求 SOLIDWORKS 浅色主题（Light）与默认标注配色，且约束标注需在视口内可见。";
            }
            else
            {
                diagnostic = $"检测到标注目标色（{blueHits} 像素）但未定位到完整浅色主题标注框（视口平均亮度 {avgLuma:F0}/255，DPI={windowDpi}/{scalePct}%）；可能由非浅色主题、非整数高 DPI 缩放导致边缘抗锯齿或视口遮挡引起。请切换为浅色主题并检查显示缩放后重试。";
            }
        }

        return new TaCalloutScanResult(found.ToArray(), blueHits, outOfRangeSizeHits, avgLuma, windowDpi, diagnostic);
    }
}
