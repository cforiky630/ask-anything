using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace AskEverywhere
{
    // Gaussian-like blur (three box passes) used by the translation loading effect.
    internal static class ImageBlur
    {
        private const int PassCount = 3;
        // The radius follows the image so text of a typical size dissolves into a soft
        // smear without turning the whole picture into a flat colour.
        public static int RadiusFor(Size size)
        {
            int radius = Math.Min(size.Width, size.Height) / 38;
            return Math.Max(3, Math.Min(10, radius));
        }

        public static Rectangle SourceArea(Rectangle effectBounds, Size imageSize, int radius)
        {
            // Each pass samples another radius. Leave two more pixels for interpolation.
            int padding = PassCount * radius + 2;
            return Rectangle.Intersect(new Rectangle(Point.Empty, imageSize),
                Rectangle.Inflate(effectBounds, padding, padding));
        }

        public static Bitmap Gaussian(Bitmap source, int radius, Size imageSize, Point origin)
        {
            if (source == null || source.Width <= 0 || source.Height <= 0 || imageSize.Width <= 0 || imageSize.Height <= 0)
                return null;
            radius = Math.Max(1, radius);
            int width = source.Width, height = source.Height;
            int stride = width * 4;
            var buffer = new byte[stride * height];
            BitmapData data = source.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buffer, y * stride, stride);
            }
            finally { source.UnlockBits(data); }

            var scratch = new byte[buffer.Length];
            for (int pass = 0; pass < PassCount; pass++)
            {
                Horizontal(buffer, scratch, width, height, radius);
                Vertical(scratch, buffer, width, height, radius);
            }
            for (int i = 3; i < buffer.Length; i += 4) buffer[i] = 255;

            var result = new Bitmap(imageSize.Width, imageSize.Height, PixelFormat.Format32bppPArgb);
            try
            {
                Rectangle copyArea = Rectangle.Intersect(new Rectangle(origin, source.Size), new Rectangle(Point.Empty, imageSize));
                if (copyArea.Width > 0 && copyArea.Height > 0)
                {
                    int srcOffsetX = copyArea.X - origin.X;
                    int srcOffsetY = copyArea.Y - origin.Y;
                    int copyBytes = copyArea.Width * 4;
                    BitmapData target = result.LockBits(copyArea, ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                    try
                    {
                        for (int y = 0; y < copyArea.Height; y++)
                            Marshal.Copy(buffer, (srcOffsetY + y) * stride + srcOffsetX * 4, IntPtr.Add(target.Scan0, y * target.Stride), copyBytes);
                    }
                    finally { result.UnlockBits(target); }
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        private static void Horizontal(byte[] from, byte[] to, int width, int height, int radius)
        {
            int window = radius * 2 + 1;
            Parallel.For(0, height, delegate(int y)
            {
                int row = y * width * 4;
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int i = -radius; i <= radius; i++) sum += from[row + Clamp(i, width - 1) * 4 + c];
                    for (int x = 0; x < width; x++)
                    {
                        to[row + x * 4 + c] = (byte)((sum + window / 2) / window);
                        sum += from[row + Clamp(x + radius + 1, width - 1) * 4 + c] - from[row + Clamp(x - radius, width - 1) * 4 + c];
                    }
                }
            });
        }

        private static void Vertical(byte[] from, byte[] to, int width, int height, int radius)
        {
            int window = radius * 2 + 1;
            int stride = width * 4;
            Parallel.For(0, width, delegate(int x)
            {
                for (int c = 0; c < 3; c++)
                {
                    int column = x * 4 + c;
                    int sum = 0;
                    for (int i = -radius; i <= radius; i++) sum += from[Clamp(i, height - 1) * stride + column];
                    for (int y = 0; y < height; y++)
                    {
                        to[y * stride + column] = (byte)((sum + window / 2) / window);
                        sum += from[Clamp(y + radius + 1, height - 1) * stride + column] - from[Clamp(y - radius, height - 1) * stride + column];
                    }
                }
            });
        }

        private static int Clamp(int value, int max)
        {
            return value < 0 ? 0 : (value > max ? max : value);
        }
    }
}
