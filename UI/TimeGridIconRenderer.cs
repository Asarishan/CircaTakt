using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TimeGrid.UI;

/// <summary>
/// TimeGrid 新版图标（第一版：深底四色断环表盘 + 极简猫耳 + Gemini 四角星）
/// 纯 GDI+ 矢量绘制，零外部图片依赖，可直接替换 TrayAppContext.cs 中的 CreateSoftGridIcon，
/// 也可导出多分辨率 .ico 作为 .exe 应用图标。
/// </summary>
public static class TimeGridIconRenderer
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>
    /// 生成托盘图标（建议 32x32，自动超采样防锯齿；小尺寸下会自动加粗断环保证 16x16 锐利）。
    /// 可直接在 TrayAppContext.cs 替换 CreateSoftGridIcon(paused)。
    /// </summary>
    public static Icon CreateTrayIcon(bool paused, int size = 32)
    {
        using var bmp = RenderBitmap(size, paused);
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    /// <summary>
    /// 导出包含 16/24/32/48/64/128/256 多分辨率 PNG 帧的标准 Windows .ico 图标文件。
    /// </summary>
    public static void SaveMultiResolutionIco(string outputPath)
    {
        int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
        var frames = new List<(int Size, byte[] Png)>(sizes.Length);
        foreach (int s in sizes)
        {
            using var bmp = RenderBitmap(s, paused: false);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            frames.Add((s, ms.ToArray()));
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);

        // ICONDIR header
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)frames.Count);

        int offset = 6 + frames.Count * 16;
        foreach (var (s, png) in frames)
        {
            bw.Write((byte)(s >= 256 ? 0 : s));
            bw.Write((byte)(s >= 256 ? 0 : s));
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)png.Length);
            bw.Write((uint)offset);
            offset += png.Length;
        }
        foreach (var (_, png) in frames)
            bw.Write(png);
    }

    /// <summary>
    /// 渲染任意尺寸位图（支持 16 / 32 / 48 / 64 / 128 / 256）。
    /// </summary>
    public static Bitmap RenderBitmap(int size, bool paused = false)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.Clear(Color.Transparent);

        // 统一在 256x256 逻辑坐标系中绘制，再按目标尺寸缩放
        float scale = size / 256f;
        g.ScaleTransform(scale, scale);

        bool compact = size <= 32;

        // 1. 深炭灰圆角底板
        var bgRect = new RectangleF(8f, 8f, 240f, 240f);
        using (var bgPath = CreateRoundedRect(bgRect, 56f))
        using (var bgBrush = new LinearGradientBrush(
            new PointF(8f, 8f),
            new PointF(248f, 248f),
            Color.FromArgb(26, 28, 34),
            Color.FromArgb(18, 19, 24)))
        using (var borderPen = new Pen(Color.FromArgb(28, 255, 255, 255), compact ? 4f : 2.2f))
        {
            g.FillPath(bgBrush, bgPath);
            g.DrawPath(borderPen, bgPath);
        }

        // 2. 顶部极简几何猫耳（位于四色环后方）
        var earOuterColor = paused ? Color.FromArgb(52, 55, 64) : Color.FromArgb(54, 59, 74);
        var earInnerColor = Color.FromArgb(28, 31, 40);

        DrawCatEar(g, isRight: false, earOuterColor, earInnerColor, compact);
        DrawCatEar(g, isRight: true, earOuterColor, earInnerColor, compact);

        // 3. 内表盘暗底（遮盖耳根衔接处）
        const float cx = 128f;
        const float cy = 138f;
        const float radius = 74f;

        using (var innerDialBrush = new SolidBrush(Color.FromArgb(20, 21, 26)))
        {
            g.FillEllipse(innerDialBrush, cx - radius, cy - radius, radius * 2f, radius * 2f);
        }

        // 4. 四色断环表盘（小尺寸自动加粗，保证 16x16 清晰）
        float ringWidth = compact ? 20f : 15f;
        var arcRect = new RectangleF(cx - radius, cy - radius, radius * 2f, radius * 2f);

        Color cFocus = paused ? Color.FromArgb(98, 102, 114) : Color.FromArgb(10, 132, 255);  // #0A84FF
        Color cPlay  = paused ? Color.FromArgb(98, 102, 114) : Color.FromArgb(242, 92, 84);   // #F25C54
        Color cWork  = paused ? Color.FromArgb(98, 102, 114) : Color.FromArgb(48, 209, 88);   // #30D158
        Color cChat  = paused ? Color.FromArgb(98, 102, 114) : Color.FromArgb(255, 159, 10);  // #FF9F0A

        // 角度遵循 GDI+ 规则：0° 为 3 点钟，顺时针为正；正交方向对称留 16° 缺口（每段扫 74°）
        DrawArcSegment(g, arcRect, -82f, 74f, cPlay,  ringWidth); // 右上：红
        DrawArcSegment(g, arcRect,   8f, 74f, cWork,  ringWidth); // 右下：绿
        DrawArcSegment(g, arcRect,  98f, 74f, cChat,  ringWidth); // 左下：橙
        DrawArcSegment(g, arcRect, 188f, 74f, cFocus, ringWidth); // 左上：蓝

        // 5. 中心元素：运行中显示 Gemini 四角星，暂停时显示双竖暂停条（也可改为暗灰四角星）
        if (paused)
        {
            using var pauseBrush = new SolidBrush(Color.FromArgb(175, 180, 192));
            using var p1 = CreateRoundedRect(new RectangleF(cx - 24f, cy - 28f, 16f, 56f), 6f);
            using var p2 = CreateRoundedRect(new RectangleF(cx + 8f,  cy - 28f, 16f, 56f), 6f);
            g.FillPath(pauseBrush, p1);
            g.FillPath(pauseBrush, p2);
        }
        else
        {
            float starRadius = compact ? 44f : 42f;
            using var starPath = CreateFourPointStar(cx, cy, starRadius, concavity: 0.22f);
            using var starBrush = new LinearGradientBrush(
                new PointF(cx - starRadius, cy - starRadius),
                new PointF(cx + starRadius, cy + starRadius),
                Color.White,
                Color.FromArgb(212, 228, 255));
            g.FillPath(starBrush, starPath);
        }

        return bmp;
    }

    private static void DrawCatEar(Graphics g, bool isRight, Color outerColor, Color innerColor, bool compact)
    {
        float M(float x) => isRight ? 256f - x : x;

        using var outer = new GraphicsPath();
        // 二次贝塞尔转三次贝塞尔，绘制微弧几何猫耳
        outer.AddBezier(
            new PointF(M(60f), 118f),
            new PointF(M(54f), 84f),
            new PointF(M(56f), 60f),
            new PointF(M(62f), 46f));
        outer.AddBezier(
            new PointF(M(62f), 46f),
            new PointF(M(78f), 48f),
            new PointF(M(98f), 58f),
            new PointF(M(112f), 78f));
        outer.CloseFigure();

        using var outerBrush = new SolidBrush(outerColor);
        g.FillPath(outerBrush, outer);

        // 小尺寸（<=32px）省略内耳暗层，保持轮廓更干净
        if (!compact)
        {
            using var inner = new GraphicsPath();
            inner.AddBezier(
                new PointF(M(69f), 102f),
                new PointF(M(66f), 82f),
                new PointF(M(67f), 68f),
                new PointF(M(70f), 60f));
            inner.AddBezier(
                new PointF(M(70f), 60f),
                new PointF(M(80f), 62f),
                new PointF(M(91f), 69f),
                new PointF(M(100f), 81f));
            inner.CloseFigure();

            using var innerBrush = new SolidBrush(innerColor);
            g.FillPath(innerBrush, inner);
        }
    }

    private static void DrawArcSegment(Graphics g, RectangleF rect, float startAngle, float sweepAngle, Color color, float width)
    {
        using var pen = new Pen(color, width)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawArc(pen, rect, startAngle, sweepAngle);
    }

    private static GraphicsPath CreateFourPointStar(float cx, float cy, float r, float concavity)
    {
        float c = r * concavity;
        var path = new GraphicsPath();
        // 顶 -> 右
        path.AddBezier(cx, cy - r, cx, cy - c, cx + c, cy, cx + r, cy);
        // 右 -> 底
        path.AddBezier(cx + r, cy, cx + c, cy, cx, cy + c, cx, cy + r);
        // 底 -> 左
        path.AddBezier(cx, cy + r, cx, cy + c, cx - c, cy, cx - r, cy);
        // 左 -> 顶
        path.AddBezier(cx - r, cy, cx - c, cy, cx, cy - c, cx, cy - r);
        path.CloseFigure();
        return path;
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
