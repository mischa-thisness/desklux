using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace DeskLuxWin.UI;

/// <summary>
/// Renders high-DPI system tray icons and multi-size .ico app icons matching macOS DeskLux.app 1:1.
/// Shared 0..32 vector specification across Windows (GDI+) and macOS (CoreGraphics):
///   - 8-ray radiant sun centered at (16.0, 12.6), core radius 4.5, rays 7.1..10.3 (round caps)
///   - Warm Solar Gold (#FFB84D) when peer-synced & online; soft slate silver (#BCC6D6) otherwise
///   - Bottom live luminance micro-bar at y=27.6 (x=4.2..27.8) proportional to targetNits/maxNits
///   - Top-right emerald peer-online dot (#4CDF7A with dark halo) when peer is active & connected
/// </summary>
public static class TrayIconRenderer
{
    public static Bitmap RenderTrayBitmap(int size, double targetNits, double maxNits, bool syncedOnline)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        float s = size / 32f;
        g.ScaleTransform(s, s);

        double span = Math.Max(60.0, maxNits - 15.0);
        float ratio = (float)Math.Clamp((targetNits - 15.0) / span, 0.05, 1.0);

        Color accent = syncedOnline
            ? Color.FromArgb(255, 255, 184, 77)   // #FFB84D Solar Gold
            : Color.FromArgb(255, 188, 198, 214); // #BCC6D6 Cool Silver

        // 1. 8-ray radiant sun (exact shared 0..32 coordinates with macOS CoreGraphics)
        float cx = 16.0f;
        float cy = 12.6f;
        float coreR = 4.5f;
        float rayIn = 7.1f;
        float rayOut = 10.3f;

        using (var rayPen = new Pen(accent, 2.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            for (int i = 0; i < 8; i++)
            {
                double ang = i * Math.PI / 4.0;
                float cos = (float)Math.Cos(ang);
                float sin = (float)Math.Sin(ang);
                g.DrawLine(rayPen, cx + cos * rayIn, cy + sin * rayIn, cx + cos * rayOut, cy + sin * rayOut);
            }
        }

        using (var coreBrush = new SolidBrush(accent))
        {
            g.FillEllipse(coreBrush, cx - coreR, cy - coreR, coreR * 2f, coreR * 2f);
        }

        // 2. Bottom live luminance micro-bar (mirrors macOS menu bar & BeamWin style)
        float barY = 27.6f;
        float barX0 = 4.2f;
        float barX1 = 27.8f;
        using (var trackPen = new Pen(Color.FromArgb(100, 255, 255, 255), 2.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawLine(trackPen, barX0, barY, barX1, barY);
        }
        float fillW = Math.Max(1.8f, (barX1 - barX0) * ratio);
        using (var fillPen = new Pen(accent, 2.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawLine(fillPen, barX0, barY, barX0 + fillW, barY);
        }

        // 3. Top-right emerald peer-online status badge
        if (syncedOnline)
        {
            using var halo = new SolidBrush(Color.FromArgb(235, 18, 22, 30));
            g.FillEllipse(halo, 22.4f, 0.5f, 8.8f, 8.8f);
            using var emerald = new SolidBrush(Color.FromArgb(255, 76, 223, 122));
            g.FillEllipse(emerald, 23.8f, 1.9f, 6.0f, 6.0f);
        }

        return bmp;
    }

    public static IntPtr CreateSunHicon(double targetNits, double maxNits, bool syncedOnline)
    {
        using var bmp = RenderTrayBitmap(32, targetNits, maxNits, syncedOnline);
        return bmp.GetHicon();
    }

    /// <summary>
    /// Renders DeskLux's dark squircle + warm amber halo + 8-ray golden sun app icon
    /// matching macOS AppIcon.icns 1:1, and writes a crisp multi-size PNG-embedded .ico.
    /// </summary>
    public static void SaveAppIconFile(string icoPath)
    {
        int[] sizes = { 16, 32, 48, 64, 128, 256 };
        var pngBlobs = new List<(int Size, byte[] Data)>();

        foreach (int px in sizes)
        {
            using var bmp = RenderAppIconBitmap(px);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            pngBlobs.Add((px, ms.ToArray()));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(icoPath)!);
        using var fs = new FileStream(icoPath, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);

        bw.Write((ushort)0); // reserved
        bw.Write((ushort)1); // ICO type
        bw.Write((ushort)pngBlobs.Count);

        int offset = 6 + 16 * pngBlobs.Count;
        foreach (var (sz, data) in pngBlobs)
        {
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)data.Length);
            bw.Write((uint)offset);
            offset += data.Length;
        }
        foreach (var (_, data) in pngBlobs) bw.Write(data);
    }

    private static Bitmap RenderAppIconBitmap(int px)
    {
        var bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        float s = px;
        float pad = s * 0.07f;
        var cardRect = new RectangleF(pad, pad, s - 2 * pad, s - 2 * pad);
        float radius = s * 0.22f;

        using (var cardPath = RoundedRect(cardRect, radius))
        using (var grad = new LinearGradientBrush(cardRect, Color.FromArgb(255, 28, 33, 48), Color.FromArgb(255, 13, 18, 28), 90f))
        {
            g.FillPath(grad, cardPath);

            // Warm gold luminance halo
            float hPad = s * 0.16f;
            using var haloPath = new GraphicsPath();
            haloPath.AddEllipse(hPad, hPad, s - 2 * hPad, s - 2 * hPad);
            using var pgb = new PathGradientBrush(haloPath)
            {
                CenterColor = Color.FromArgb(72, 255, 184, 77),
                SurroundColors = new[] { Color.FromArgb(0, 255, 184, 77) }
            };
            g.FillPath(pgb, haloPath);

            // Amber rim border
            using var rimPen = new Pen(Color.FromArgb(145, 255, 184, 77), Math.Max(1.0f, s * 0.024f));
            g.DrawPath(rimPen, cardPath);
        }

        // Centered 8-ray golden sun
        float cx = s * 0.5f;
        float cy = s * 0.5f;
        float coreR = s * 0.145f;
        float rIn = s * 0.225f;
        float rOut = s * 0.325f;
        Color gold = Color.FromArgb(255, 255, 194, 86);

        using (var rayPen = new Pen(gold, Math.Max(1.4f, s * 0.068f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4.0;
                g.DrawLine(rayPen, cx + (float)Math.Cos(a) * rIn, cy + (float)Math.Sin(a) * rIn,
                    cx + (float)Math.Cos(a) * rOut, cy + (float)Math.Sin(a) * rOut);
            }
        }
        using (var coreBrush = new SolidBrush(gold))
        {
            g.FillEllipse(coreBrush, cx - coreR, cy - coreR, coreR * 2f, coreR * 2f);
        }

        return bmp;
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr hIcon);
}
