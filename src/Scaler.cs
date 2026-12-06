using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace AskEverywhere
{
    // A private copy of the capture, so the scaler reads raw pixels while the original
    // Bitmap stays free for Clone/Save: GDI+ fails when a locked bitmap is cloned.
    internal sealed class CaptureImage : IDisposable
    {
        private readonly FrameBuffer buffer;
        public IntPtr Bits { get; private set; }
        public int Stride { get; private set; }
        public Size Size { get; private set; }

        public CaptureImage(Bitmap bitmap)
        {
            Size = bitmap.Size;
            buffer = new FrameBuffer(bitmap.Width, bitmap.Height);
            Bits = buffer.Bits;
            Stride = buffer.Stride;
            buffer.CopyPixels(bitmap, PixelFormat.Format32bppArgb);
        }

        public void Dispose()
        {
            Bits = IntPtr.Zero;
            if (buffer != null) buffer.Dispose();
        }
    }

    // A DIB section we can both write pixels into and BitBlt from, so a frame is
    // composed in memory and presented with one blit.
    internal sealed class FrameBuffer : IDisposable
    {
        private const int BiRgb = 0;
        private const int DibRgbColors = 0;
        private const int SrcCopy = 0x00CC0020;
        private const int UlwAlpha = 2;
        private const int UlwOpaque = 4;
        private IntPtr section;
        private IntPtr memoryDc;
        private IntPtr previous;
        private bool disposed;

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public int Size;
            public int Width;
            public int Height;
            public short Planes;
            public short BitCount;
            public int Compression;
            public int SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public int ClrUsed;
            public int ClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BlendFunction
        {
            public byte Operation;
            public byte Flags;
            public byte Opacity;
            public byte AlphaFormat;
        }

        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader header, int usage, out IntPtr bits, IntPtr section, int offset);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, int rop);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr target,
            IntPtr position, ref Size size, IntPtr source, ref Point origin, int colorKey, ref BlendFunction blend, int flags);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr target,
            ref Point position, ref Size size, IntPtr source, ref Point origin, int colorKey, IntPtr blend, int flags);

        public IntPtr Bits { get; private set; }
        public IntPtr Dc { get { return memoryDc; } }
        public int Stride { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }

        public FrameBuffer(int width, int height)
        {
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);
            long strideBytes = (long)Width * 4L;
            if (strideBytes > int.MaxValue) throw new ArgumentOutOfRangeException("width");
            Stride = (int)strideBytes;
            long totalBytes = strideBytes * Height;
            if (totalBytes > int.MaxValue) throw new OutOfMemoryException("画面缓冲区尺寸过大。");
            var header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf(typeof(BitmapInfoHeader)),
                Width = Width,
                Height = -Height,          // top-down rows
                Planes = 1,
                BitCount = 32,
                Compression = BiRgb
            };
            IntPtr bits;
            section = CreateDIBSection(IntPtr.Zero, ref header, DibRgbColors, out bits, IntPtr.Zero, 0);
            if (section == IntPtr.Zero || bits == IntPtr.Zero)
            {
                if (section != IntPtr.Zero) { DeleteObject(section); section = IntPtr.Zero; }
                throw new OutOfMemoryException("无法创建画面缓冲区。");
            }
            Bits = bits;
            IntPtr screen = GetDC(IntPtr.Zero);
            memoryDc = CreateCompatibleDC(screen);
            ReleaseDC(IntPtr.Zero, screen);
            if (memoryDc == IntPtr.Zero)
            {
                DeleteObject(section);
                section = IntPtr.Zero;
                Bits = IntPtr.Zero;
                throw new OutOfMemoryException("无法创建设备上下文。");
            }
            previous = SelectObject(memoryDc, section);
        }

        ~FrameBuffer()
        {
            ReleaseNative();
        }

        public void Present(IntPtr target, Rectangle area)
        {
            if (disposed || memoryDc == IntPtr.Zero || target == IntPtr.Zero) return;
            Rectangle clipped = Rectangle.Intersect(area, new Rectangle(0, 0, Width, Height));
            if (clipped.Width <= 0 || clipped.Height <= 0) return;
            BitBlt(target, clipped.X, clipped.Y, clipped.Width, clipped.Height, memoryDc, clipped.X, clipped.Y, SrcCopy);
        }

        public unsafe void CopyFrom(FrameBuffer source, Rectangle area)
        {
            if (source == null || disposed || source.disposed || Bits == IntPtr.Zero || source.Bits == IntPtr.Zero) return;
            Rectangle r = Rectangle.Intersect(area, Rectangle.Intersect(new Rectangle(0, 0, Width, Height), new Rectangle(0, 0, source.Width, source.Height)));
            if (r.Width <= 0 || r.Height <= 0) return;
            long bytes = (long)r.Width * 4L;
            byte* src = (byte*)source.Bits + (long)r.X * 4L;
            byte* dst = (byte*)Bits + (long)r.X * 4L;
            for (int y = r.Top; y < r.Bottom; y++)
                Buffer.MemoryCopy(src + (long)y * source.Stride, dst + (long)y * Stride, bytes, bytes);
        }

        public unsafe void CopyPixels(Bitmap bitmap, PixelFormat format)
        {
            if (bitmap == null || disposed || Bits == IntPtr.Zero) return;
            int copyW = Math.Min(Width, bitmap.Width);
            int copyH = Math.Min(Height, bitmap.Height);
            if (copyW <= 0 || copyH <= 0) return;
            long copyBytes = (long)copyW * 4L;
            BitmapData source = bitmap.LockBits(new Rectangle(0, 0, copyW, copyH), ImageLockMode.ReadOnly, format);
            try
            {
                for (int y = 0; y < copyH; y++)
                    Buffer.MemoryCopy((byte*)source.Scan0 + (long)y * source.Stride, (byte*)Bits + (long)y * Stride, copyBytes, copyBytes);
            }
            finally { bitmap.UnlockBits(source); }
        }

        // Pre-computes a dimmed copy of the screen in a DIB section so overlay drags
        // can BitBlt dimmed + bright regions without GDI+ DrawImage or alpha blending.
        public unsafe void CopyDimmed(FrameBuffer source, Color shade)
        {
            if (source == null || disposed || source.disposed || Bits == IntPtr.Zero || source.Bits == IntPtr.Zero) return;
            int width = Math.Min(Width, source.Width);
            int height = Math.Min(Height, source.Height);
            if (width <= 0 || height <= 0) return;
            int shadeA = shade.A;
            int invA = 255 - shadeA;
            int shadeB = shade.B * shadeA;
            int shadeG = shade.G * shadeA;
            int shadeR = shade.R * shadeA;
            int srcStride = source.Stride;
            int dstStride = Stride;
            IntPtr srcBase = source.Bits;
            IntPtr dstBase = Bits;
            Parallel.For(0, height, y =>
            {
                byte* src = (byte*)srcBase + (long)y * srcStride;
                byte* dst = (byte*)dstBase + (long)y * dstStride;
                int end = width * 4;
                for (int at = 0; at < end; at += 4)
                {
                    dst[at] = (byte)((src[at] * invA + shadeB + 127) / 255);
                    dst[at + 1] = (byte)((src[at + 1] * invA + shadeG + 127) / 255);
                    dst[at + 2] = (byte)((src[at + 2] * invA + shadeR + 127) / 255);
                    dst[at + 3] = 255;
                }
            });
        }

        public unsafe void ForceOpaqueAlpha()
        {
            if (disposed || Bits == IntPtr.Zero || Width <= 0 || Height <= 0) return;
            int width = Width;
            int height = Height;
            int stride = Stride;
            IntPtr bitsBase = Bits;
            Parallel.For(0, height, y =>
            {
                byte* row = (byte*)bitsBase + (long)y * stride;
                int end = width * 4;
                for (int at = 3; at < end; at += 4) row[at] = 255;
            });
        }

        public unsafe Bitmap CloneRegion(Rectangle area)
        {
            if (disposed || Bits == IntPtr.Zero) return null;
            Rectangle r = Rectangle.Intersect(area, new Rectangle(0, 0, Width, Height));
            if (r.Width <= 0 || r.Height <= 0) return null;
            var result = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb);
            try
            {
                BitmapData target = result.LockBits(new Rectangle(0, 0, r.Width, r.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    long rowBytes = (long)r.Width * 4L;
                    byte* srcBase = (byte*)Bits + (long)r.X * 4L;
                    byte* dstBase = (byte*)target.Scan0;
                    for (int y = 0; y < r.Height; y++)
                        Buffer.MemoryCopy(srcBase + (long)(r.Top + y) * Stride, dstBase + (long)y * target.Stride, rowBytes, rowBytes);
                }
                finally { result.UnlockBits(target); }
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        public Color ReadPixel(int x, int y)
        {
            if (disposed || Bits == IntPtr.Zero || x < 0 || y < 0 || x >= Width || y >= Height) return Color.Empty;
            int argb = Marshal.ReadInt32(Bits, y * Stride + x * 4);
            return Color.FromArgb((argb >> 24) & 0xFF, (argb >> 16) & 0xFF, (argb >> 8) & 0xFF, argb & 0xFF);
        }

        public bool PresentLayer(IntPtr window)
        {
            if (disposed || memoryDc == IntPtr.Zero || Bits == IntPtr.Zero) return false;
            Size size = new Size(Width, Height);
            Point origin = Point.Empty;
            var blend = new BlendFunction { Opacity = 255, AlphaFormat = 1 }; // Source-over, per-pixel alpha.
            return UpdateLayeredWindow(window, IntPtr.Zero, IntPtr.Zero, ref size, memoryDc, ref origin, 0, ref blend, UlwAlpha);
        }

        public bool PresentOpaqueLayer(IntPtr window, Point position)
        {
            if (disposed || memoryDc == IntPtr.Zero || Bits == IntPtr.Zero) return false;
            Size size = new Size(Width, Height);
            Point origin = Point.Empty;
            return UpdateLayeredWindow(window, IntPtr.Zero, ref position, ref size, memoryDc,
                ref origin, 0, IntPtr.Zero, UlwOpaque);
        }

        public void Dispose()
        {
            ReleaseNative();
            GC.SuppressFinalize(this);
        }

        private void ReleaseNative()
        {
            if (disposed) return;
            disposed = true;
            Bits = IntPtr.Zero;
            if (memoryDc != IntPtr.Zero)
            {
                if (previous != IntPtr.Zero) SelectObject(memoryDc, previous);
                DeleteDC(memoryDc);
                memoryDc = IntPtr.Zero;
                previous = IntPtr.Zero;
            }
            if (section != IntPtr.Zero) { DeleteObject(section); section = IntPtr.Zero; }
        }
    }

    // Multithreaded resampling, the way a scene-viewer does it: a frame has to be
    // ready inside a 16 ms window, so the rows are split across cores.
    internal static class Scaler
    {
        private sealed class AxisSpan
        {
            public int First;
            public float[] Weights;
        }

        private static AxisSpan[] AreaSpans(int sourceStart, int sourceLength, int scaledStart, int scaledLength, int targetStart, int count)
        {
            var spans = new AxisSpan[count];
            double step = sourceLength / (double)scaledLength;
            int sourceEnd = sourceStart + sourceLength - 1;
            for (int i = 0; i < count; i++)
            {
                double left = sourceStart + (targetStart + i - scaledStart) * step;
                double right = left + step;
                int first = Math.Max(sourceStart, Math.Min(sourceEnd, (int)Math.Floor(left)));
                int last = Math.Max(first, Math.Min(sourceEnd, (int)Math.Ceiling(right) - 1));
                var weights = new float[last - first + 1];
                for (int j = first; j <= last; j++)
                    weights[j - first] = (float)(Math.Max(0, Math.Min(right, j + 1) - Math.Max(left, j)) / step);
                spans[i] = new AxisSpan { First = first, Weights = weights };
            }
            return spans;
        }

        // Integrate every source pixel covered by an output pixel. Bilinear sampling
        // only sees four pixels and aliases thin text/lines when reducing the image.
        public static unsafe void ComposeArea(IntPtr source, int sourceStride, Rectangle sourceArea,
            IntPtr target, int targetStride, Rectangle targetArea, Rectangle scaledArea)
        {
            if (source == IntPtr.Zero || target == IntPtr.Zero || sourceStride <= 0 || targetStride <= 0) return;
            if (targetArea.Width <= 0 || targetArea.Height <= 0 || sourceArea.Width <= 0 || sourceArea.Height <= 0) return;
            if (scaledArea.Width <= 0 || scaledArea.Height <= 0) return;
            var xs = AreaSpans(sourceArea.X, sourceArea.Width, scaledArea.X, scaledArea.Width, targetArea.X, targetArea.Width);
            var ys = AreaSpans(sourceArea.Y, sourceArea.Height, scaledArea.Y, scaledArea.Height, targetArea.Y, targetArea.Height);
            Parallel.For(0, targetArea.Height, row =>
            {
                AxisSpan y = ys[row];
                byte* output = (byte*)target + (long)(targetArea.Y + row) * targetStride + (long)targetArea.X * 4L;
                for (int col = 0; col < targetArea.Width; col++)
                {
                    AxisSpan x = xs[col];
                    float b = 0, g = 0, r = 0;
                    for (int j = 0; j < y.Weights.Length; j++)
                    {
                        byte* input = (byte*)source + (long)(y.First + j) * sourceStride + (long)x.First * 4L;
                        for (int i = 0; i < x.Weights.Length; i++)
                        {
                            float weight = y.Weights[j] * x.Weights[i];
                            b += input[i * 4] * weight;
                            g += input[i * 4 + 1] * weight;
                            r += input[i * 4 + 2] * weight;
                        }
                    }
                    output[col * 4] = (byte)Math.Min(255, Math.Max(0, Math.Round(b)));
                    output[col * 4 + 1] = (byte)Math.Min(255, Math.Max(0, Math.Round(g)));
                    output[col * 4 + 2] = (byte)Math.Min(255, Math.Max(0, Math.Round(r)));
                    output[col * 4 + 3] = 255;
                }
            });
        }

        public static void Compose(IntPtr source, int sourceStride, Rectangle sourceArea,
            IntPtr target, int targetStride, Rectangle targetArea, bool nearest)
        {
            Compose(source, sourceStride, sourceArea, target, targetStride, targetArea, targetArea, nearest);
        }

        public static void Compose(IntPtr source, int sourceStride, Rectangle sourceArea,
            IntPtr target, int targetStride, Rectangle targetArea, Rectangle scaledArea, bool nearest)
        {
            if (source == IntPtr.Zero || target == IntPtr.Zero || sourceStride <= 0 || targetStride <= 0) return;
            if (targetArea.Width <= 0 || targetArea.Height <= 0) return;
            if (sourceArea.Width <= 0 || sourceArea.Height <= 0) return;
            if (scaledArea.Width <= 0 || scaledArea.Height <= 0) return;
            int bands = Math.Max(1, Math.Min(Environment.ProcessorCount * 2, targetArea.Height / 16));
            if (bands <= 1) { Band(source, sourceStride, sourceArea, target, targetStride, targetArea, scaledArea, nearest, targetArea.Y, targetArea.Bottom); return; }
            Parallel.For(0, bands, i =>
            {
                int from = targetArea.Y + targetArea.Height * i / bands;
                int to = targetArea.Y + targetArea.Height * (i + 1) / bands;
                Band(source, sourceStride, sourceArea, target, targetStride, targetArea, scaledArea, nearest, from, to);
            });
        }

        private static unsafe void Band(IntPtr source, int sourceStride, Rectangle sourceArea,
            IntPtr target, int targetStride, Rectangle targetArea, Rectangle scaledArea, bool nearest, int fromRow, int toRow)
        {
            byte* src = (byte*)source;
            byte* dst = (byte*)target;
            int sourceMaxX = sourceArea.Right - 1;
            int sourceMaxY = sourceArea.Bottom - 1;
            // Same scale: a row copy beats any sampling path when target lies cleanly within source/scaled bounds.
            if (sourceArea.Width == scaledArea.Width && sourceArea.Height == scaledArea.Height &&
                targetArea.Left >= scaledArea.Left && targetArea.Right <= scaledArea.Right &&
                fromRow >= scaledArea.Top && toRow <= scaledArea.Bottom)
            {
                long bytes = (long)targetArea.Width * 4L;
                long sxOffset = (long)(sourceArea.X + targetArea.X - scaledArea.X) * 4L;
                for (int y = fromRow; y < toRow; y++)
                {
                    int sy = sourceArea.Y + y - scaledArea.Y;
                    byte* from = src + (long)sy * sourceStride + sxOffset;
                    byte* to = dst + (long)y * targetStride + (long)targetArea.X * 4L;
                    Buffer.MemoryCopy(from, to, bytes, bytes);
                }
                return;
            }
            double stepX = sourceArea.Width / (double)scaledArea.Width;
            double stepY = sourceArea.Height / (double)scaledArea.Height;

            for (int y = fromRow; y < toRow; y++)
            {
                double sourceY = sourceArea.Y + (y - scaledArea.Y + 0.5) * stepY - 0.5;
                int y0 = (int)Math.Floor(sourceY);
                if (y0 < sourceArea.Y) y0 = sourceArea.Y;
                if (y0 > sourceMaxY) y0 = sourceMaxY;
                int y1 = y0 + 1 <= sourceMaxY ? y0 + 1 : y0;
                double fy = sourceY - y0;
                if (fy < 0) fy = 0; else if (fy > 1) fy = 1;

                int sampleY = nearest ? Math.Max(sourceArea.Y, Math.Min(sourceMaxY,
                    (int)(sourceArea.Y + (y - scaledArea.Y + 0.5) * stepY))) : y0;
                byte* row0 = src + (long)sampleY * sourceStride;
                byte* row1 = src + (long)y1 * sourceStride;
                byte* outRow = dst + (long)y * targetStride + (long)targetArea.X * 4L;

                if (nearest)
                {
                    for (int x = 0; x < targetArea.Width; x++)
                    {
                        int sx = (int)(sourceArea.X + (targetArea.X + x - scaledArea.X + 0.5) * stepX);
                        if (sx > sourceMaxX) sx = sourceMaxX;
                        if (sx < sourceArea.X) sx = sourceArea.X;
                        int* s = (int*)(row0 + sx * 4);
                        int* o = (int*)(outRow + x * 4);
                        *o = *s | unchecked((int)0xFF000000);
                    }
                    continue;
                }

                for (int x = 0; x < targetArea.Width; x++)
                {
                    double sourceX = sourceArea.X + (targetArea.X + x - scaledArea.X + 0.5) * stepX - 0.5;
                    int x0 = (int)Math.Floor(sourceX);
                    if (x0 < sourceArea.X) x0 = sourceArea.X;
                    if (x0 > sourceMaxX) x0 = sourceMaxX;
                    int x1 = x0 + 1 <= sourceMaxX ? x0 + 1 : x0;
                    double fx = sourceX - x0;
                    if (fx < 0) fx = 0; else if (fx > 1) fx = 1;

                    byte* p00 = row0 + x0 * 4;
                    byte* p10 = row0 + x1 * 4;
                    byte* p01 = row1 + x0 * 4;
                    byte* p11 = row1 + x1 * 4;
                    byte* o = outRow + x * 4;
                    for (int channel = 0; channel < 3; channel++)
                    {
                        double top = p00[channel] + (p10[channel] - p00[channel]) * fx;
                        double bottom = p01[channel] + (p11[channel] - p01[channel]) * fx;
                        o[channel] = (byte)(top + (bottom - top) * fy);
                    }
                    o[3] = 255;
                }
            }
        }
    }
}
