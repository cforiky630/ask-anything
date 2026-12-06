using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// Editable artwork shared by every generated size. No fonts or external tools.
public static class IconArtwork
{
    public static Bitmap Render(int size, bool tray)
    {
        var image = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(image))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(size / 64f, size / 64f);
            // One folded ribbon, readable as the initial A at small sizes.
            if (tray)
            {
                using (var ink = new SolidBrush(Color.FromArgb(0, 137, 225)))
                using (var shape = new GraphicsPath(FillMode.Alternate))
                {
                    shape.AddPolygon(new[] {new PointF(28, 6), new PointF(37, 6), new PointF(60, 56), new PointF(48, 56), new PointF(43, 45), new PointF(21, 45), new PointF(16, 56), new PointF(4, 56)});
                    shape.AddPolygon(new[] {new PointF(32.5f, 20), new PointF(25, 36), new PointF(40, 36)});
                    g.FillPath(ink, shape);
                }
            }
            else
            {
                using (var left = new LinearGradientBrush(new Point(7, 55), new Point(33, 7), Color.FromArgb(0, 113, 188), Color.FromArgb(0, 156, 232)))
                    g.FillPolygon(left, new[] {new PointF(4, 56), new PointF(28, 6), new PointF(37, 6), new PointF(16, 56)});
                using (var bridge = new SolidBrush(Color.FromArgb(0, 105, 179)))
                    g.FillPolygon(bridge, new[] {new PointF(25, 35), new PointF(40, 35), new PointF(44, 45), new PointF(20, 45)});
                using (var right = new LinearGradientBrush(new Point(29, 6), new Point(58, 56), Color.FromArgb(52, 188, 250), Color.FromArgb(0, 137, 224)))
                    g.FillPolygon(right, new[] {new PointF(28, 6), new PointF(37, 6), new PointF(60, 56), new PointF(48, 56)});
            }
        }
        return image;
    }

    public static void Generate(string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (bool tray in new[] {false, true})
        {
            string name = tray ? "askanywhere-tray" : "askanywhere";
            int[] sizes = {16, 20, 24, 32, 40, 48, 64, 128, 256};
            var frames = new byte[sizes.Length][];
            for (int i = 0; i < sizes.Length; i++)
                using (var bitmap = Render(sizes[i], tray))
                using (var stream = new MemoryStream())
                { bitmap.Save(stream, ImageFormat.Png); frames[i] = stream.ToArray(); }
            using (var writer = new BinaryWriter(File.Create(Path.Combine(folder, name + ".ico"))))
            {
                writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
                    writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
                    writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)32);
                    writer.Write(frames[i].Length); writer.Write(offset); offset += frames[i].Length;
                }
                foreach (var frame in frames) writer.Write(frame);
            }
            using (var preview = Render(256, tray)) preview.Save(Path.Combine(folder, name + ".png"), ImageFormat.Png);
        }
        using (var sheet = new Bitmap(640, 320))
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.FromArgb(241, 245, 246));
            using (var icon = Render(256, false)) g.DrawImageUnscaled(icon, 24, 32);
            g.FillRectangle(Brushes.DimGray, 320, 160, 320, 160);
            foreach (int size in new[] {16, 20, 24, 32, 48})
            {
                int x = 320 + Array.IndexOf(new[] {16, 20, 24, 32, 48}, size) * 58;
                using (var icon = Render(size, true)) { g.DrawImageUnscaled(icon, x+8, 80-size/2); g.DrawImageUnscaled(icon, x+8, 240-size/2); }
            }
            sheet.Save(Path.Combine(folder, "icon-preview.png"), ImageFormat.Png);
        }
    }
}
