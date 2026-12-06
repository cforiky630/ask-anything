using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Drawing.Imaging;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace AskEverywhere
{
    // Paints a pasted text card with GDI+ instead of capturing a RichTextBox. PrintWindow
    // on an off-screen RichEdit returns black or blank depending on compositing state,
    // which is what turned every copied paragraph into a black card.
    //
    // Everything here measures with the same flags it draws with, wraps CJK text at any
    // character boundary, and renders at the screen DPI so the card matches the weight and
    // size of the rest of the interface.
    internal static class TextCard
    {
        private const int PadX = 16;
        private const int PadY = 14;
        private const int MaxWidthDip = 720;
        private const int MinWidthDip = 200;

        // Measuring and drawing must agree, otherwise the wrap is computed against a
        // wider box than the one that gets painted and the last glyph is clipped.
        private const TextFormatFlags Metrics = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

        // GDI text (TextRenderer) has no ClearType on a memory bitmap: it falls back to
        // grayscale antialiasing, which reads heavier and muddier than the rest of the
        // interface. GDI+ draws subpixel text into a bitmap, so the card matches the UI.
        private static readonly StringFormat Typographic = CreateTypographic();
        private static StringFormat CreateTypographic()
        {
            var format = (StringFormat)StringFormat.GenericTypographic.Clone();
            format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            return format;
        }

        private enum Kind { Paragraph, Heading, Code, Bullet, Quote, Table }

        private sealed class Block
        {
            public Kind Kind;
            public int Level;
            public string Text;
            public string Prefix;
            public List<string[]> Rows;
            public bool HasHeader;
        }

        private sealed class Line
        {
            public Block Source;
            public string Text;
            public Font Font;
            public int Top;
            public int Height;
            public bool Code;
            public bool IsFirstLine = true;
            public bool Table;
            public int[] ColumnWidths;
        }

        public static Bitmap Render(string markdown)
        {
            string source = markdown ?? "";
            if (source.Length == 0) return null;
            string normalized = MarkdownView.LooksLikeHtml(source) ? MarkdownView.HtmlToMarkdown(source) : source;
            List<Block> blocks = Parse(normalized.Replace("\r\n", "\n").Replace('\r', '\n'));
            if (blocks.Count == 0) return null;

            int dpi = ScreenDpi();
            float scale = dpi / 96f;
            int padX = (int)Math.Round(PadX * scale);
            int padY = (int)Math.Round(PadY * scale);
            int maxWidth = (int)Math.Round(MaxWidthDip * scale);
            int minWidth = (int)Math.Round(MinWidthDip * scale);

            using (var probe = new Bitmap(1, 1, PixelFormat.Format32bppArgb))
            using (Graphics surface = Graphics.FromImage(probe))
            {
                surface.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                // Fonts are point based, so they already scale with the screen DPI; the padding
                // and the wrap width have to follow it explicitly.
                int contentWidth = MeasureCardWidth(surface, blocks, maxWidth, minWidth, scale);
                int width = contentWidth + padX * 2;

                var lines = new List<Line>();
                int y = padY;
                foreach (Block block in blocks)
                {
                    Font font = FontFor(block);
                    if (block.Kind == Kind.Code)
                    {
                        int codePadX = (int)(4 * scale);
                        int wrapMax = Math.Max(48, contentWidth - codePadX * 2);
                        string[] rawLines = block.Text.Length == 0 ? new[] { "" } : block.Text.Split('\n');
                        var wrappedCode = new List<string>();
                        foreach (string rl in rawLines)
                            wrappedCode.AddRange(WrapCodeLine(surface, rl, font, wrapMax));
                        int lh = LineHeight(surface, font) + 2;
                        int blockH = wrappedCode.Count * lh + (int)(12 * scale);
                        lines.Add(new Line
                        {
                            Source = block,
                            Font = font,
                            Top = y,
                            Height = blockH,
                            Code = true,
                            Text = string.Join("\n", wrappedCode.ToArray())
                        });
                        y += blockH + (int)(8 * scale);
                        continue;
                    }

                    if (block.Kind == Kind.Table && block.Rows != null && block.Rows.Count > 0)
                    {
                        int[] colWidths = MeasureTableColumns(surface, block.Rows, font, contentWidth, scale);
                        int rowPadY = (int)Math.Round(6 * scale);
                        int lineH = LineHeight(surface, font) + (int)(2 * scale);
                        int startY = y;
                        int tableH = 0;
                        for (int r = 0; r < block.Rows.Count; r++)
                        {
                            string[] cells = block.Rows[r];
                            int maxCellLines = 1;
                            Font rowFont = (block.HasHeader && r == 0) ? VisualTheme.EmphasisFont : font;
                            for (int c = 0; c < colWidths.Length; c++)
                            {
                                string cellText = c < cells.Length ? cells[c] : "";
                                int cellMaxW = Math.Max(24, colWidths[c] - (int)(10 * scale));
                                int cl = Wrap(surface, cellText, rowFont, cellMaxW).Count;
                                if (cl > maxCellLines) maxCellLines = cl;
                            }
                            tableH += maxCellLines * lineH + rowPadY * 2;
                        }
                        lines.Add(new Line
                        {
                            Source = block,
                            Font = font,
                            Top = startY,
                            Height = tableH,
                            Table = true,
                            ColumnWidths = colWidths
                        });
                        y += tableH + (int)(8 * scale);
                        continue;
                    }

                    int indent = block.Kind == Kind.Bullet
                        ? MeasureBulletIndent(surface, block, font, scale)
                        : (block.Kind == Kind.Quote ? (int)(10 * scale) : 0);
                    List<string> wrappedLines = Wrap(surface, block.Text, font, contentWidth - indent);
                    for (int li = 0; li < wrappedLines.Count; li++)
                    {
                        int lh = LineHeight(surface, font) + (int)(3 * scale);
                        lines.Add(new Line { Source = block, Text = wrappedLines[li], Font = font, Top = y, Height = lh, IsFirstLine = li == 0 });
                        y += lh;
                    }
                    y += block.Kind == Kind.Heading ? (int)(6 * scale) : (int)(4 * scale);
                }

                int height = Math.Max((int)(24 * scale), y + padY);
                if (height > 12000) return null;
                var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                try { bitmap.SetResolution(dpi, dpi); }
                catch (ArgumentException) { }
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(VisualTheme.Paper);
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    foreach (Line line in lines) DrawLine(graphics, line, padX, contentWidth, scale);
                }
                return bitmap;
            }
        }

        private static int MeasureBulletIndent(Graphics surface, Block block, Font font, float scale)
        {
            if (string.IsNullOrEmpty(block.Prefix)) return (int)(14 * scale);
            return MeasureWidth(surface, block.Prefix + " ", font) + (int)(2 * scale);
        }

        private static int[] MeasureTableColumns(Graphics surface, List<string[]> rows, Font font, int totalWidth, float scale)
        {
            int cols = 0;
            foreach (string[] r in rows) if (r.Length > cols) cols = r.Length;
            if (cols <= 0) return new int[0];
            var maxW = new int[cols];
            int cellPad = (int)Math.Ceiling(12 * scale);
            for (int r = 0; r < rows.Count; r++)
            {
                for (int c = 0; c < rows[r].Length; c++)
                {
                    int w = MeasureWidth(surface, rows[r][c], font) + cellPad;
                    if (w > maxW[c]) maxW[c] = w;
                }
            }
            int minCol = Math.Min((int)(44 * scale), totalWidth / cols);
            int sum = 0;
            for (int c = 0; c < cols; c++) { if (maxW[c] < minCol) maxW[c] = minCol; sum += maxW[c]; }
            var widths = new int[cols];
            int used = 0;
            for (int c = 0; c < cols; c++)
            {
                if (c == cols - 1) widths[c] = Math.Max(minCol, totalWidth - used);
                else
                {
                    int w = sum > 0 ? Math.Max(minCol, (int)Math.Round(totalWidth * (maxW[c] / (double)sum))) : minCol;
                    int remainMin = (cols - 1 - c) * minCol;
                    w = Math.Min(w, Math.Max(minCol, totalWidth - used - remainMin));
                    widths[c] = w;
                    used += w;
                }
            }
            return widths;
        }

        private static void DrawLine(Graphics graphics, Line line, int padX, int contentWidth, float scale)
        {
            Block block = line.Source;
            if (line.Code)
            {
                string[] raw = line.Text.Length == 0 ? new[] { "" } : line.Text.Split('\n');
                var back = new Rectangle(padX - (int)(6 * scale), line.Top - (int)(4 * scale),
                    contentWidth + (int)(12 * scale), line.Height);
                using (GraphicsPath path = VisualTheme.Round(back, (int)Math.Round(6 * scale)))
                using (var fill = new SolidBrush(VisualTheme.Field))
                    graphics.FillPath(fill, path);
                int y = line.Top;
                int stepY = LineHeight(graphics, line.Font) + 2;
                using (var codeInk = new SolidBrush(VisualTheme.Ink))
                foreach (string codeLine in raw)
                {
                    graphics.DrawString(codeLine, line.Font, codeInk, new PointF(padX, y), Typographic);
                    y += stepY;
                }
                return;
            }

            if (line.Table && block.Rows != null && line.ColumnWidths != null && line.ColumnWidths.Length > 0)
            {
                int cols = line.ColumnWidths.Length;
                int rowPadY = (int)Math.Round(6 * scale);
                int cellPadX = (int)Math.Round(5 * scale);
                int lineH = LineHeight(graphics, line.Font) + (int)(2 * scale);
                int ry = line.Top;
                using (var borderPen = new Pen(VisualTheme.Border, 1f))
                using (var headerFill = new SolidBrush(VisualTheme.Field))
                using (var ink = new SolidBrush(VisualTheme.Ink))
                {
                    for (int r = 0; r < block.Rows.Count; r++)
                    {
                        string[] cells = block.Rows[r];
                        bool header = block.HasHeader && r == 0;
                        Font rowFont = header ? VisualTheme.EmphasisFont : line.Font;
                        var wrappedCells = new List<string>[cols];
                        int maxLines = 1;
                        for (int c = 0; c < cols; c++)
                        {
                            string cellText = c < cells.Length ? cells[c] : "";
                            wrappedCells[c] = Wrap(graphics, cellText, rowFont, Math.Max(24, line.ColumnWidths[c] - cellPadX * 2));
                            if (wrappedCells[c].Count > maxLines) maxLines = wrappedCells[c].Count;
                        }
                        int rh = maxLines * lineH + rowPadY * 2;
                        int cx = padX;
                        for (int c = 0; c < cols; c++)
                        {
                            int cw = line.ColumnWidths[c];
                            var cellRect = new Rectangle(cx, ry, cw, rh);
                            if (header) graphics.FillRectangle(headerFill, cellRect);
                            graphics.DrawRectangle(borderPen, cellRect);
                            int ty = ry + rowPadY;
                            foreach (string cl in wrappedCells[c])
                            {
                                graphics.DrawString(cl, rowFont, ink, new PointF(cx + cellPadX, ty), Typographic);
                                ty += lineH;
                            }
                            cx += cw;
                        }
                        ry += rh;
                    }
                }
                return;
            }

            int x = padX;
            if (block.Kind == Kind.Bullet)
            {
                if (line.IsFirstLine)
                {
                    if (!string.IsNullOrEmpty(block.Prefix))
                    {
                        using (var numBrush = new SolidBrush(VisualTheme.Muted))
                            graphics.DrawString(block.Prefix, line.Font, numBrush, new PointF(padX, line.Top), Typographic);
                    }
                    else
                    {
                        int radius = (int)Math.Round(2 * scale);
                        using (var dot = new SolidBrush(VisualTheme.Muted))
                            graphics.FillEllipse(dot, padX + (int)(2 * scale), line.Top + line.Height / 2 - radius, radius * 2, radius * 2);
                    }
                }
                x += MeasureBulletIndent(graphics, block, line.Font, scale);
            }
            if (block.Kind == Kind.Quote)
            {
                using (var bar = new SolidBrush(VisualTheme.Track))
                    graphics.FillRectangle(bar, padX, line.Top + (int)(2 * scale), Math.Max(2, (int)Math.Round(3 * scale)), line.Height - (int)(4 * scale));
                x += (int)(10 * scale);
            }
            using (var brush = new SolidBrush(block.Kind == Kind.Quote ? VisualTheme.Muted : VisualTheme.Ink))
                graphics.DrawString(line.Text, line.Font, brush, new PointF(x, line.Top), Typographic);
        }

        private static Font FontFor(Block block)
        {
            switch (block.Kind)
            {
                case Kind.Heading:
                    return block.Level <= 1 ? VisualTheme.TitleFont
                        : block.Level == 2 ? HeadingTwo : VisualTheme.EmphasisFont;
                case Kind.Code:
                    return MonoFont;
                default:
                    return VisualTheme.ReadingFont;
            }
        }

        private static readonly Font MonoFont = new Font("Consolas", 9f);
        private static readonly Font HeadingTwo = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);

        private static int MeasureCardWidth(Graphics surface, List<Block> blocks, int maxWidth, int minWidth, float scale)
        {
            int widest = minWidth;
            foreach (Block block in blocks)
            {
                Font font = FontFor(block);
                if (block.Kind == Kind.Table && block.Rows != null)
                {
                    int cols = 0;
                    foreach (string[] r in block.Rows) if (r.Length > cols) cols = r.Length;
                    if (cols > 0)
                    {
                        var colW = new int[cols];
                        foreach (string[] r in block.Rows)
                            for (int c = 0; c < r.Length; c++)
                            {
                                int cw = MeasureWidth(surface, r[c], font) + (int)Math.Ceiling(14 * scale);
                                if (cw > colW[c]) colW[c] = cw;
                            }
                        int tableTotal = 0;
                        foreach (int cw in colW) tableTotal += cw;
                        if (tableTotal > widest) widest = tableTotal;
                    }
                    continue;
                }
                foreach (string raw in (block.Text ?? "").Split('\n'))
                {
                    int width = MeasureWidth(surface, raw, font);
                    if (block.Kind == Kind.Bullet) width += MeasureBulletIndent(surface, block, font, scale);
                    if (block.Kind == Kind.Quote) width += (int)(10 * scale);
                    if (block.Kind == Kind.Code) width += (int)(16 * scale);
                    if (width > widest) widest = width;
                }
            }
            return Math.Min(maxWidth, widest);
        }

        private static int MeasureWidth(Graphics surface, string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            float width = surface.MeasureString(text, font, PointF.Empty, Typographic).Width;
            return (int)Math.Ceiling(width) + 1;
        }

        private static int LineHeight(Graphics surface, Font font)
        {
            return (int)Math.Ceiling(font.GetHeight(surface));
        }

        private static List<string> WrapCodeLine(Graphics surface, string codeLine, Font font, int maxWidth)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(codeLine) || MeasureWidth(surface, codeLine, font) <= maxWidth)
            {
                result.Add(codeLine ?? "");
                return result;
            }
            var sb = new StringBuilder();
            foreach (char c in codeLine)
            {
                string next = sb.Length == 0 ? c.ToString() : sb.ToString() + c;
                if (sb.Length > 0 && MeasureWidth(surface, next, font) > maxWidth)
                {
                    result.Add(sb.ToString());
                    sb.Length = 0;
                }
                sb.Append(c);
            }
            if (sb.Length > 0) result.Add(sb.ToString());
            return result;
        }

        private static int ScreenDpi()
        {
            using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero))
                return Math.Max(96, (int)Math.Round(screen.DpiX));
        }

        private static List<Block> Parse(string text)
        {
            var blocks = new List<Block>();
            string[] lines = text.Split('\n');
            var paragraph = new StringBuilder();
            var code = new StringBuilder();
            bool inCode = false;

            Action flushParagraph = delegate
            {
                if (paragraph.Length == 0) return;
                blocks.Add(new Block { Kind = Kind.Paragraph, Text = paragraph.ToString() });
                paragraph.Length = 0;
            };

            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                string trimmed = raw.TrimStart();
                if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~"))
                {
                    if (inCode)
                    {
                        blocks.Add(new Block { Kind = Kind.Code, Text = code.ToString().TrimEnd('\n') });
                        code.Length = 0;
                        inCode = false;
                    }
                    else
                    {
                        flushParagraph();
                        inCode = true;
                    }
                    continue;
                }
                if (inCode) { code.Append(raw).Append('\n'); continue; }

                if (trimmed.Length == 0) { flushParagraph(); continue; }

                List<string[]> tableRows;
                bool hasHeader;
                int nextIdx;
                if (TryParseTable(lines, i, out tableRows, out hasHeader, out nextIdx))
                {
                    flushParagraph();
                    blocks.Add(new Block { Kind = Kind.Table, Rows = tableRows, HasHeader = hasHeader });
                    i = nextIdx - 1;
                    continue;
                }

                Match heading = Regex.Match(trimmed, @"^(#{1,6})\s+(.*)$");
                if (heading.Success)
                {
                    flushParagraph();
                    blocks.Add(new Block { Kind = Kind.Heading, Level = heading.Groups[1].Value.Length, Text = StripMarkers(heading.Groups[2].Value) });
                    continue;
                }
                Match ordered = Regex.Match(trimmed, @"^(\d+\.)\s+(.*)$");
                if (ordered.Success)
                {
                    flushParagraph();
                    blocks.Add(new Block { Kind = Kind.Bullet, Prefix = ordered.Groups[1].Value, Text = StripMarkers(ordered.Groups[2].Value) });
                    continue;
                }
                Match bullet = Regex.Match(trimmed, @"^[-*+]\s+(.*)$");
                if (bullet.Success)
                {
                    flushParagraph();
                    blocks.Add(new Block { Kind = Kind.Bullet, Text = StripMarkers(bullet.Groups[1].Value) });
                    continue;
                }
                if (trimmed.StartsWith(">"))
                {
                    flushParagraph();
                    blocks.Add(new Block { Kind = Kind.Quote, Text = StripMarkers(trimmed.TrimStart('>', ' ')) });
                    continue;
                }
                if (paragraph.Length > 0) paragraph.Append(' ');
                paragraph.Append(StripMarkers(trimmed));
            }
            if (inCode && code.Length > 0) blocks.Add(new Block { Kind = Kind.Code, Text = code.ToString().TrimEnd('\n') });
            flushParagraph();
            return blocks;
        }

        private static bool TryParseTable(string[] lines, int startIndex, out List<string[]> rows, out bool hasHeader, out int nextIndex)
        {
            rows = null;
            hasHeader = false;
            nextIndex = startIndex;
            string first = lines[startIndex].Trim();
            if (first.IndexOf('|') >= 0 && startIndex + 1 < lines.Length && IsMarkdownSeparator(lines[startIndex + 1]))
            {
                var list = new List<string[]>();
                list.Add(SplitPipeCells(first));
                int idx = startIndex + 2;
                while (idx < lines.Length)
                {
                    string row = lines[idx].Trim();
                    if (row.Length == 0 || row.IndexOf('|') < 0) break;
                    list.Add(SplitPipeCells(row));
                    idx++;
                }
                rows = list;
                hasHeader = true;
                nextIndex = idx;
                return true;
            }
            return false;
        }

        private static bool IsMarkdownSeparator(string line)
        {
            string trimmed = line.Trim();
            if (trimmed.IndexOf('|') < 0 || trimmed.IndexOf('-') < 0) return false;
            string inner = trimmed.Trim('|').Trim();
            if (inner.Length == 0) return false;
            foreach (string part in inner.Split('|'))
            {
                string cell = part.Trim().Trim(':');
                if (cell.Length < 1 || cell.Trim('-').Length != 0) return false;
            }
            return true;
        }

        private static string[] SplitPipeCells(string row)
        {
            string inner = row.Trim();
            if (inner.StartsWith("|")) inner = inner.Substring(1);
            if (inner.EndsWith("|")) inner = inner.Substring(0, inner.Length - 1);
            string[] parts = inner.Split('|');
            for (int i = 0; i < parts.Length; i++) parts[i] = StripMarkers(parts[i].Trim());
            return parts;
        }

        // Inline emphasis is dropped rather than rendered: the marker characters are what
        // make a pasted paragraph look wrong, and the card is a preview, not a document.
        private static string StripMarkers(string line)
        {
            if (string.IsNullOrEmpty(line)) return "";
            string s = line;
            s = Regex.Replace(s, @"`([^`]*)`", "$1");
            s = Regex.Replace(s, @"\*\*([^*]+)\*\*", "$1");
            s = Regex.Replace(s, @"(?<!\*)\*([^*]+)\*(?!\*)", "$1");
            s = Regex.Replace(s, @"__([^_]+)__", "$1");
            s = Regex.Replace(s, @"\[([^\]]*)\]\([^)]*\)", "$1");
            return s;
        }

        // Breaks a paragraph into line strings that provably fit maxWidth, measured with the
        // same flags used for drawing. Latin words move to the next line whole; CJK breaks
        // between characters, except before closing punctuation.
        private static List<string> Wrap(Graphics surface, string text, Font font, int maxWidth)
        {
            var lines = new List<string>();
            if (maxWidth < 40) maxWidth = 40;
            if (string.IsNullOrEmpty(text)) { lines.Add(""); return lines; }

            var current = new StringBuilder();
            foreach (string token in Tokenize(text))
            {
                // Kinsoku: closing punctuation never starts a line, so a comma that would
                // overflow rides on the line it belongs to.
                if (current.Length > 0 && token.Length == 1 && NoLineStart.Contains(token[0]) &&
                    MeasureWidth(surface, current + token, font) <= maxWidth + font.Height)
                {
                    current.Append(token);
                    continue;
                }
                string candidate = current.Length == 0 ? token : current + token;
                if (MeasureWidth(surface, candidate, font) <= maxWidth)
                {
                    current.Length = 0;
                    current.Append(candidate);
                    continue;
                }

                string finished = current.ToString().TrimEnd();
                if (finished.Length > 0) lines.Add(finished);
                current.Length = 0;
                // A single token wider than the box (a long URL, a code identifier) is broken
                // by character so it cannot run off the card.
                if (MeasureWidth(surface, token, font) > maxWidth)
                {
                    var piece = new StringBuilder();
                    foreach (char c in token)
                    {
                        string next = piece + c.ToString();
                        if (piece.Length > 0 && MeasureWidth(surface, next, font) > maxWidth)
                        {
                            lines.Add(piece.ToString());
                            piece.Length = 0;
                        }
                        piece.Append(c);
                    }
                    current.Append(piece);
                }
                else
                {
                    current.Append(token);
                }
            }
            if (current.Length > 0) lines.Add(current.ToString().TrimEnd());
            if (lines.Count == 0) lines.Add("");
            return lines;
        }

        private static readonly HashSet<char> NoLineStart = new HashSet<char>("，。、；：！？）》」』】…%,.;:!?)]}");

        // Splits into units that should never be broken in the middle: a Latin word, one CJK
        // character, or a run of spaces before a word.
        private static IEnumerable<string> Tokenize(string text)
        {
            var word = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool cjk = IsCjk(c) || NoLineStart.Contains(c);
                if (cjk || c == ' ')
                {
                    if (word.Length > 0) { yield return word.ToString(); word.Length = 0; }
                    if (c == ' ')
                    {
                        int start = i;
                        while (i + 1 < text.Length && text[i + 1] == ' ') i++;
                        yield return text.Substring(start, i - start + 1);
                        continue;
                    }
                    // Closing punctuation rides with the phrase that precedes it.
                    if (NoLineStart.Contains(c) && i > 0)
                    {
                        yield return c.ToString();
                        continue;
                    }
                    yield return c.ToString();
                    continue;
                }
                word.Append(c);
            }
            if (word.Length > 0) yield return word.ToString();
        }

        private static bool IsCjk(char c)
        {
            return (c >= '\u3400' && c <= '\u4dbf') || (c >= '\u4e00' && c <= '\u9fff') ||
                   (c >= '\uf900' && c <= '\ufaff') || (c >= '\u3040' && c <= '\u30ff');
        }
    }
}



