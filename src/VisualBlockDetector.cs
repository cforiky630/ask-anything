using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace AskEverywhere
{
    // Fallback for apps that expose only one large UI Automation rectangle.
    // It detects text blocks from the frozen screenshot without any service.
    internal static class VisualBlockDetector
    {
        public static List<Rectangle> Capture(Bitmap image, Point origin)
        {
            if (image == null) return new List<Rectangle>();
            using (image)
            {
                var regions = new List<Rectangle>();
                if (image.Width <= 0 || image.Height <= 0) return regions;
                const int scale = 4;
                int width = Math.Max(1, image.Width / scale);
                int height = Math.Max(1, image.Height / scale);
                int stride;
                byte[] pixels = SampleQuarter(image, width, height, out stride);
                CaptureFlatRegions(pixels, stride, width, height, scale, image.Size, origin, regions);
                CaptureTextBlocks(pixels, stride, width, height, scale, image.Size, origin, regions);
                return regions;
            }
        }

        private static byte[] SampleQuarter(Bitmap image, int width, int height, out int stride)
        {
            using (var small = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Low;
                    g.DrawImage(image, new Rectangle(0, 0, width, height));
                }
                BitmapData data = small.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                stride = data.Stride;
                byte[] pixels = new byte[stride * height];
                try { Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); }
                finally { small.UnlockBits(data); }
                return pixels;
            }
        }

        // Fast morphological text/content block finder on the quarter-resolution buffer.
        // Replaces loading Tesseract purely for visual preselection (~10 ms vs ~170-330 ms + 61 MB).
        private static void CaptureTextBlocks(byte[] pixels, int stride, int width, int height, int scale, Size imageSize, Point origin, List<Rectangle> regions)
        {
            if (width < 6 || height < 4 || regions.Count >= 200) return;
            int count = width * height;
            var luma = new byte[count];
            for (int y = 0; y < height; y++)
            {
                int row = y * stride;
                int off = y * width;
                for (int x = 0; x < width; x++)
                {
                    int i = row + x * 4;
                    luma[off + x] = (byte)((pixels[i + 2] + (pixels[i + 1] << 1) + pixels[i]) >> 2);
                }
            }

            // Detect pixels with local bidirectional luminance contrast so 1px horizontal/vertical
            // divider lines do not seed huge border components, while glyphs and UI icons do.
            var stroke = new bool[count];
            bool any = false;
            for (int y = 0; y + 1 < height; y++)
            {
                int off = y * width;
                for (int x = 0; x + 1 < width; x++)
                {
                    int idx = off + x;
                    int c = luma[idx];
                    int dx = Math.Abs(c - luma[idx + 1]);
                    int dy = Math.Abs(c - luma[idx + width]);
                    int dyNext = Math.Abs(luma[idx + 1] - luma[idx + width + 1]);
                    int dxDown = Math.Abs(luma[idx + width] - luma[idx + width + 1]);
                    if ((dx >= 22 && (dy >= 10 || dyNext >= 10 || dxDown >= 16)) ||
                        (dy >= 22 && (dx >= 10 || dxDown >= 10 || dyNext >= 16)))
                    {
                        stroke[idx] = true;
                        any = true;
                    }
                }
            }
            if (!any) return;

            // Separable horizontal (radius 3 => ~12 full-res px) + vertical (radius 2 => ~8 full-res px) dilation
            // merges characters and nearby lines into cohesive paragraphs/cards.
            var horiz = new bool[count];
            for (int y = 0; y < height; y++)
            {
                int off = y * width;
                int activeRun = 0;
                for (int x = 0; x < Math.Min(3, width); x++) if (stroke[off + x]) activeRun++;
                for (int x = 0; x < width; x++)
                {
                    int addX = x + 3;
                    if (addX < width && stroke[off + addX]) activeRun++;
                    int remX = x - 4;
                    if (remX >= 0 && stroke[off + remX]) activeRun--;
                    if (activeRun > 0) horiz[off + x] = true;
                }
            }

            var dilated = new bool[count];
            for (int x = 0; x < width; x++)
            {
                int activeRun = 0;
                for (int y = 0; y < Math.Min(2, height); y++) if (horiz[y * width + x]) activeRun++;
                for (int y = 0; y < height; y++)
                {
                    int addY = y + 2;
                    if (addY < height && horiz[addY * width + x]) activeRun++;
                    int remY = y - 3;
                    if (remY >= 0 && horiz[remY * width + x]) activeRun--;
                    if (activeRun > 0) dilated[y * width + x] = true;
                }
            }

            var seen = new bool[count];
            var queue = new int[count];
            for (int start = 0; start < count; start++)
            {
                if (!dilated[start] || seen[start]) continue;
                int head = 0, tail = 0;
                seen[start] = true;
                queue[tail++] = start;
                int minX = width, maxX = -1, minY = height, maxY = -1;
                while (head < tail)
                {
                    int at = queue[head++];
                    int x = at % width, y = at / width;
                    if (stroke[at])
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                    if (x > 0 && dilated[at - 1] && !seen[at - 1]) { seen[at - 1] = true; queue[tail++] = at - 1; }
                    if (x + 1 < width && dilated[at + 1] && !seen[at + 1]) { seen[at + 1] = true; queue[tail++] = at + 1; }
                    if (y > 0 && dilated[at - width] && !seen[at - width]) { seen[at - width] = true; queue[tail++] = at - width; }
                    if (y + 1 < height && dilated[at + width] && !seen[at + width]) { seen[at + width] = true; queue[tail++] = at + width; }
                }
                if (maxX < minX || maxY < minY) continue;
                int rw = maxX - minX + 1, rh = maxY - minY + 1;
                if (rw * rh >= count * 6 / 10) continue;
                int x0 = Math.Max(0, minX * scale - 2);
                int y0 = Math.Max(0, minY * scale - 2);
                int x1 = Math.Min(imageSize.Width, (maxX + 1) * scale + 2);
                int y1 = Math.Min(imageSize.Height, (maxY + 1) * scale + 2);
                int fw = x1 - x0, fh = y1 - y0;
                if (fw >= 24 && fh >= 16)
                {
                    regions.Add(new Rectangle(origin.X + x0, origin.Y + y0, fw, fh));
                    if (regions.Count >= 200) break;
                }
            }
        }

        // Find flat-color containers such as cards, panels and buttons.
        // Sampling at quarter resolution keeps this bounded on large screens.
        private static void CaptureFlatRegions(byte[] pixels, int stride, int width, int height, int scale, Size imageSize, Point origin, List<Rectangle> regions)
        {
            int count = width * height;
            var colors = new int[count];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int i = y * stride + x * 4;
                    colors[y * width + x] = ((pixels[i + 2] >> 4) << 8) |
                        ((pixels[i + 1] >> 4) << 4) | (pixels[i] >> 4);
                }
            var seen = new bool[count];
            var queue = new int[count];
            for (int start = 0; start < count; start++)
            {
                if (seen[start]) continue;
                int color = colors[start], head = 0, tail = 0;
                seen[start] = true;
                queue[tail++] = start;
                int minX = start % width, maxX = minX, minY = start / width, maxY = minY;
                while (head < tail)
                {
                    int at = queue[head++], x = at % width, y = at / width;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    if (x > 0) Add(at - 1, color, colors, seen, queue, ref tail);
                    if (x + 1 < width) Add(at + 1, color, colors, seen, queue, ref tail);
                    if (y > 0) Add(at - width, color, colors, seen, queue, ref tail);
                    if (y + 1 < height) Add(at + width, color, colors, seen, queue, ref tail);
                }
                int regionWidth = maxX - minX + 1, regionHeight = maxY - minY + 1;
                int boxArea = regionWidth * regionHeight;
                if (regionWidth < 20 || regionHeight < 7 || boxArea >= count * 9 / 10 ||
                    tail < boxArea * 6 / 10) continue;
                regions.Add(new Rectangle(origin.X + minX * scale, origin.Y + minY * scale,
                    Math.Min(imageSize.Width - minX * scale, regionWidth * scale),
                    Math.Min(imageSize.Height - minY * scale, regionHeight * scale)));
                if (regions.Count >= 200) break;
            }
        }

        private static void Add(int index, int color, int[] colors, bool[] seen, int[] queue, ref int tail)
        {
            if (!seen[index] && colors[index] == color) { seen[index] = true; queue[tail++] = index; }
        }
    }
}
