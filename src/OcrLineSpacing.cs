using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;

namespace AskEverywhere
{
    // Only adds spacing supported by a visible gap. Every whitespace character
    // returned by the recognizer is kept verbatim.
    internal sealed class OcrLineSpacing
    {
        private readonly string text;
        private readonly Rectangle bounds;
        private readonly float[] centers;
        private readonly bool[] ink;
        private readonly int inkLeft;
        private readonly double spaceWidth;
        private readonly double indentWidth;
        private readonly bool wideSpacing;

        public OcrLineSpacing(string text, Rectangle bounds, float[] centers, byte[] rgb, Size image)
        {
            this.text = text;
            this.bounds = Rectangle.Intersect(bounds, new Rectangle(Point.Empty, image));
            this.centers = centers;
            if (centers == null || this.bounds.Width <= 0 || this.bounds.Height < 6) return;

            Rectangle area = this.bounds;
            ink = new bool[area.Width];
            int minY = area.Bottom, maxY = area.Top;
            int top = Math.Max(0, area.Top - 1);
            int bottom = Math.Min(image.Height - 1, area.Bottom);
            int unstableColumns = 0;
            for (int x = area.Left; x < area.Right; x++)
            {
                int start = (top * image.Width + x) * 3;
                int end = (bottom * image.Width + x) * 3;
                int a = Luminance(rgb, start), b = Luminance(rgb, end);
                if (Math.Abs(a - b) > 35) unstableColumns++;
                for (int y = area.Top; y < area.Bottom; y++)
                {
                    int pixel = (y * image.Width + x) * 3;
                    int luma = Luminance(rgb, pixel);
                    if (Math.Min(Math.Abs(luma - a), Math.Abs(luma - b)) < 38) continue;
                    ink[x - area.Left] = true;
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                }
            }
            int left = Array.IndexOf(ink, true);
            if (left < 0 || unstableColumns > area.Width / 4)
            {
                ink = null;
                return;
            }
            inkLeft = area.Left + left;
            double height = maxY - minY + 1;
            spaceWidth = Math.Max(2.0, height * .25);
            int smallestGap = int.MaxValue, samples = 0;
            for (int i = 1; i < text.Length - 1; i++)
            {
                if (text[i] != ' ' || !IsAsciiGlyph(text[i - 1]) || !IsAsciiGlyph(text[i + 1])) continue;
                int gap = VisibleGap(centers[i - 1], centers[i + 1]);
                if (gap < spaceWidth) continue;
                samples++;
                smallestGap = Math.Min(smallestGap, gap);
            }
            // A code font often uses a much wider space. Calibrate only when two
            // explicit word separators give a plausible measurement.
            if (samples >= 2) spaceWidth = Math.Max(spaceWidth, Math.Min(height * .7, smallestGap - height * .12));
            indentWidth = spaceWidth;
            wideSpacing = spaceWidth >= height * .45;
            if (wideSpacing)
            {
                var pitches = new List<float>();
                for (int i = 1; i < text.Length; i++)
                    if (IsAsciiGlyph(text[i - 1]) && IsAsciiGlyph(text[i])) pitches.Add(centers[i] - centers[i - 1]);
                if (pitches.Count >= 4)
                {
                    pitches.Sort();
                    float pitch = pitches[pitches.Count / 2];
                    if (pitch <= spaceWidth * 1.45) indentWidth = Math.Max(indentWidth, pitch);
                }
            }
        }

        public string Format(IList<OcrLineSpacing> lines)
        {
            if (ink == null) return text;
            var formatted = new StringBuilder(text.Length);
            int indent = Indent(lines);
            if (indent > 0) formatted.Append(' ', indent);

            int previous = -1;
            for (int i = 0; i < text.Length; i++)
            {
                if (!char.IsWhiteSpace(text[i]))
                {
                    if (previous >= 0)
                    {
                        int existing = i - previous - 1;
                        char before = text[previous], after = text[i];
                        bool wordBoundary = char.IsLetterOrDigit(before) && char.IsLetterOrDigit(after);
                        bool hasOneSpace = existing == 1 && text[i - 1] == ' ';
                        if ((existing == 0 && wordBoundary) || (hasOneSpace && before < 128 && after < 128))
                        {
                            int gap = VisibleGap(centers[previous], centers[i]);
                            int spaces = (int)Math.Round((gap - spaceWidth * .3) / spaceWidth);
                            double threshold = before < 128 && after < 128 ? 1.8 : 1.05;
                            if (hasOneSpace)
                            {
                                threshold = wideSpacing ? 1.85 : 2.05;
                                if (char.IsDigit(before) || char.IsDigit(after)) threshold = 2.65;
                            }
                            if (spaces > existing && gap >= spaceWidth * threshold)
                                formatted.Append(' ', Math.Min(spaces - existing, 8));
                        }
                    }
                    previous = i;
                }
                formatted.Append(text[i]);
            }
            return formatted.ToString();
        }

        private int Indent(IList<OcrLineSpacing> lines)
        {
            if (char.IsWhiteSpace(text[0])) return 0;
            int left = inkLeft;
            foreach (OcrLineSpacing other in lines)
            {
                if (other.ink == null || Math.Abs(other.bounds.Top - bounds.Top) > 3 * bounds.Height) continue;
                if (other.inkLeft >= inkLeft - 2 * bounds.Height &&
                    Math.Abs(other.bounds.Height - bounds.Height) <= bounds.Height / 3)
                    left = Math.Min(left, other.inkLeft);
            }
            return inkLeft - left >= bounds.Height * .65
                ? Math.Min(12, (int)Math.Round((inkLeft - left) / indentWidth))
                : 0;
        }

        private int VisibleGap(float leftCenter, float rightCenter)
        {
            int left = Math.Max(0, (int)Math.Round(leftCenter) - bounds.Left);
            int right = Math.Min(ink.Length - 1, (int)Math.Round(rightCenter) - bounds.Left);
            // Both sides of a gap must touch recognized ink inside this interval.
            while (left < right && !ink[left]) left++;
            while (right > left && !ink[right]) right--;
            int gap = 0, run = 0;
            for (int x = left; x < right; x++)
            {
                run = ink[x] ? 0 : run + 1;
                gap = Math.Max(gap, run);
            }
            return gap;
        }

        private static int Luminance(byte[] rgb, int i)
        {
            return (rgb[i] * 77 + rgb[i + 1] * 150 + rgb[i + 2] * 29) >> 8;
        }

        private static bool IsAsciiGlyph(char c) { return c > ' ' && c < '\u007f'; }
    }
}
