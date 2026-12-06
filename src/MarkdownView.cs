using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace AskEverywhere
{
    // Rich text view for answers and pasted notes: supports Markdown (headings, lists,
    // quotes, fenced code, inline styles, links), HTML fragments, and simple tables
    // (Markdown pipe tables, HTML <table>, and tab-separated TSV tables).
    internal sealed class MarkdownView : RichTextBox
    {
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
        [DllImport("user32.dll")] private static extern bool HideCaret(IntPtr window);
        // Own instance, not the shared VisualTheme one: this view disposes its fonts when
        // the card closes, and disposing a shared font would break every later card.
        private readonly Font body = new Font(VisualTheme.ReadingFont, FontStyle.Regular);
        private readonly Font bodyBold = new Font(VisualTheme.ReadingFont, FontStyle.Bold);
        private readonly Font bodyItalic = new Font(VisualTheme.ReadingFont, FontStyle.Italic);
        private readonly Font bodyStrike = new Font(VisualTheme.ReadingFont, FontStyle.Strikeout);
        private readonly Font mono = new Font("Consolas", 9f);
        private readonly Font monoBold = new Font("Consolas", 9f, FontStyle.Bold);
        private readonly Font bodyUnderline = new Font(VisualTheme.ReadingFont, FontStyle.Underline);
        private readonly Font[] headings = {
            new Font("Microsoft YaHei UI", 13.5f, FontStyle.Bold),
            new Font("Microsoft YaHei UI", 12f, FontStyle.Bold),
            new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold)
        };
        private static readonly Color CodeBack = VisualTheme.Field;
        private static readonly Color LinkColor = VisualTheme.Ink;
        private readonly Timer throttle = new Timer { Interval = 90 };
        private readonly Timer tableResizeThrottle = new Timer { Interval = 60 };
        private readonly StringBuilder sourceBuffer = new StringBuilder();
        private bool pending;
        private bool hasTables;
        private int lastRenderWidth;

        public MarkdownView()
        {
            BorderStyle = BorderStyle.None;
            ReadOnly = true;
            BackColor = VisualTheme.Paper;
            ForeColor = VisualTheme.Ink;
            Font = body;
            WordWrap = true;
            ScrollBars = RichTextBoxScrollBars.None;
            DetectUrls = false;
            ShortcutsEnabled = true;
            throttle.Tick += (s, e) => { throttle.Stop(); if (pending) { pending = false; Render(); } };
            tableResizeThrottle.Tick += (s, e) =>
            {
                tableResizeThrottle.Stop();
                if (hasTables && Width > 60 && Math.Abs(Width - lastRenderWidth) > 4 && !pending)
                    Render();
            };
        }

        public string Markdown { get { return sourceBuffer.ToString(); } }

        public void SetMarkdown(string text)
        {
            sourceBuffer.Length = 0;
            if (!string.IsNullOrEmpty(text)) sourceBuffer.Append(text);
            pending = false;
            throttle.Stop();
            tableResizeThrottle.Stop();
            Render();
        }

        // Streaming: keep the raw text and repaint at a readable rate instead of
        // rebuilding the document for every token.
        public void AppendMarkdown(string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return;
            sourceBuffer.Append(chunk);
            pending = true;
            if (!throttle.Enabled) throttle.Start();
        }

        public void Flush()
        {
            throttle.Stop();
            tableResizeThrottle.Stop();
            if (pending) { pending = false; Render(); }
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (hasTables && Width > 60 && Math.Abs(Width - lastRenderWidth) > 4 && !pending)
            {
                tableResizeThrottle.Stop();
                tableResizeThrottle.Start();
            }
        }

        private void Render()
        {
            SuspendLayout();
            try
            {
                Clear();
                hasTables = false;
                lastRenderWidth = Width;
                string source = sourceBuffer.ToString();
                string normalized = LooksLikeHtml(source) ? HtmlToMarkdown(source) : source;
                string[] lines = normalized.TrimEnd().Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                bool fenced = false;
                // Every block ends with a paragraph break; only write it between blocks
                // so the last line does not leave an empty paragraph below the answer.
                bool first = true;
                int index = 0;
                while (index < lines.Length)
                {
                    string line = lines[index];
                    string trimmedStart = line.TrimStart();
                    if (trimmedStart.StartsWith("```") || trimmedStart.StartsWith("~~~"))
                    {
                        fenced = !fenced;
                        index++;
                        continue;
                    }
                    if (fenced)
                    {
                        if (!first) NewLine();
                        first = false;
                        Write(line, mono, VisualTheme.Ink, CodeBack, 0);
                        index++;
                        continue;
                    }

                    List<string[]> tableRows;
                    char[] alignments;
                    bool hasHeader;
                    int nextIndex;
                    if (TryParseTable(lines, index, out tableRows, out alignments, out hasHeader, out nextIndex))
                    {
                        if (!first) NewLine();
                        first = false;
                        hasTables = true;
                        WriteTable(tableRows, alignments, hasHeader);
                        index = nextIndex;
                        continue;
                    }

                    index++;
                    if (!first) NewLine();
                    first = false;
                    if (line.Trim().Length == 0) continue;
                    string trimmed = trimmedStart;
                    if ((trimmed.StartsWith("---") && trimmed.Trim('-').Length == 0) ||
                        (trimmed.StartsWith("***") && trimmed.Trim('*').Length == 0) ||
                        (trimmed.StartsWith("___") && trimmed.Trim('_').Length == 0))
                    {
                        Write("────────", body, VisualTheme.Track, null, 0);
                        continue;
                    }
                    if (trimmed.StartsWith("#"))
                    {
                        int level = 0;
                        while (level < trimmed.Length && trimmed[level] == '#') level++;
                        if (level <= 6 && level < trimmed.Length && trimmed[level] == ' ')
                        {
                            Font heading = headings[Math.Min(level - 1, headings.Length - 1)];
                            WriteInline(trimmed.Substring(level + 1).Trim(), heading, VisualTheme.Ink, 0);
                            continue;
                        }
                    }
                    if (trimmed.StartsWith("> ") || trimmed == ">")
                    {
                        string quoteText = trimmed.Length > 2 ? trimmed.Substring(2) : "";
                        WriteInline("▏ " + quoteText, body, VisualTheme.Muted, 0);
                        continue;
                    }
                    if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ") || trimmed.StartsWith("+ "))
                    {
                        int leadingSpaces = line.Length - trimmed.Length;
                        int indent = Math.Min(36, (leadingSpaces / 2) * 12);
                        WriteInline("•  ", body, VisualTheme.Muted, indent);
                        WriteInline(trimmed.Substring(2), body, VisualTheme.Ink, indent);
                        continue;
                    }
                    int digits = 0;
                    while (digits < trimmed.Length && char.IsDigit(trimmed[digits])) digits++;
                    if (digits > 0 && digits + 1 < trimmed.Length && (trimmed[digits] == '.' || trimmed[digits] == ')') && trimmed[digits + 1] == ' ')
                    {
                        WriteInline(trimmed.Substring(0, digits + 1) + " ", body, VisualTheme.Muted, 0);
                        WriteInline(trimmed.Substring(digits + 2), body, VisualTheme.Ink, 0);
                        continue;
                    }
                    WriteInline(trimmed, body, VisualTheme.Ink, 0);
                }
            }
            finally
            {
                Select(TextLength, 0);
                SelectionFont = body;
                SelectionColor = VisualTheme.Ink;
                SelectionBackColor = BackColor;
                SelectionStart = TextLength;
                ResumeLayout();
            }
        }

        // ---- table parsing & RTF rendering -------------------------------------

        private static bool TryParseTable(string[] lines, int start, out List<string[]> rows, out char[] alignments, out bool hasHeader, out int nextIndex)
        {
            rows = null;
            alignments = null;
            hasHeader = false;
            nextIndex = start;
            if (start >= lines.Length) return false;

            string firstLine = lines[start].Trim();
            if (firstLine.Length == 0) return false;

            // 1. Standard Markdown table with separator row (| --- | --- | or --- | ---)
            if (firstLine.Contains("|") && start + 1 < lines.Length && IsSeparatorRow(lines[start + 1], out alignments))
            {
                string[] headerCells = SplitPipeRow(firstLine);
                if (headerCells.Length >= 2 || (firstLine.StartsWith("|") && firstLine.EndsWith("|") && headerCells.Length >= 1))
                {
                    rows = new List<string[]> { headerCells };
                    hasHeader = true;
                    int i = start + 2;
                    while (i < lines.Length)
                    {
                        string rowLine = lines[i].Trim();
                        if (rowLine.Length == 0 || !rowLine.Contains("|")) break;
                        if (rowLine.StartsWith("```") || rowLine.StartsWith("~~~")) break;
                        rows.Add(SplitPipeRow(rowLine));
                        i++;
                    }
                    NormalizeColumnCount(rows, ref alignments);
                    nextIndex = i;
                    return true;
                }
            }

            // 2. Simple pipe table without separator line (2+ consecutive | a | b | rows)
            if (firstLine.StartsWith("|") && firstLine.EndsWith("|") && firstLine.Length > 2)
            {
                string[] firstCells = SplitPipeRow(firstLine);
                if (firstCells.Length >= 2 && start + 1 < lines.Length)
                {
                    string secondLine = lines[start + 1].Trim();
                    if (secondLine.StartsWith("|") && secondLine.EndsWith("|"))
                    {
                        rows = new List<string[]> { firstCells };
                        hasHeader = true;
                        int i = start + 1;
                        while (i < lines.Length)
                        {
                            string rowLine = lines[i].Trim();
                            if (!rowLine.StartsWith("|") || !rowLine.EndsWith("|")) break;
                            if (IsSeparatorRow(rowLine, out alignments)) { i++; continue; }
                            rows.Add(SplitPipeRow(rowLine));
                            i++;
                        }
                        if (rows.Count >= 2)
                        {
                            NormalizeColumnCount(rows, ref alignments);
                            nextIndex = i;
                            return true;
                        }
                    }
                }
            }

            // 3. Tab-separated table (TSV copied from spreadsheets or browser tables)
            if (lines[start].Contains("\t") && start + 1 < lines.Length && lines[start + 1].Contains("\t"))
            {
                string[] firstCells = SplitTabRow(lines[start]);
                if (firstCells.Length >= 2)
                {
                    rows = new List<string[]> { firstCells };
                    hasHeader = true;
                    int i = start + 1;
                    while (i < lines.Length && lines[i].Trim().Length > 0 && lines[i].Contains("\t"))
                    {
                        rows.Add(SplitTabRow(lines[i]));
                        i++;
                    }
                    if (rows.Count >= 2)
                    {
                        NormalizeColumnCount(rows, ref alignments);
                        nextIndex = i;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsSeparatorRow(string raw, out char[] alignments)
        {
            alignments = null;
            string trimmed = raw.Trim();
            if (!trimmed.Contains("-") || !trimmed.Contains("|")) return false;
            string[] parts = SplitPipeRow(trimmed);
            if (parts.Length == 0) return false;
            var cols = new char[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                string cell = parts[i].Trim();
                if (cell.Length == 0) return false;
                bool leftColon = cell.StartsWith(":");
                bool rightColon = cell.EndsWith(":");
                string core = cell.Trim(':').Trim();
                if (core.Length < 1) return false;
                for (int c = 0; c < core.Length; c++)
                    if (core[c] != '-') return false;
                cols[i] = leftColon && rightColon ? 'c' : (rightColon ? 'r' : 'l');
            }
            alignments = cols;
            return true;
        }

        private static string[] SplitPipeRow(string line)
        {
            string s = line.Trim();
            if (s.StartsWith("|")) s = s.Substring(1);
            if (s.EndsWith("|") && !s.EndsWith("\\|")) s = s.Substring(0, s.Length - 1);
            var cells = new List<string>();
            var current = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] == '|')
                {
                    current.Append('|');
                    i++;
                }
                else if (s[i] == '|')
                {
                    cells.Add(current.ToString().Trim());
                    current.Length = 0;
                }
                else
                {
                    current.Append(s[i]);
                }
            }
            cells.Add(current.ToString().Trim());
            return cells.ToArray();
        }

        private static string[] SplitTabRow(string line)
        {
            string[] parts = line.Split('\t');
            for (int i = 0; i < parts.Length; i++) parts[i] = parts[i].Trim();
            return parts;
        }

        private static void NormalizeColumnCount(List<string[]> rows, ref char[] alignments)
        {
            int cols = 0;
            foreach (string[] row in rows)
                if (row.Length > cols) cols = row.Length;
            for (int r = 0; r < rows.Count; r++)
            {
                if (rows[r].Length == cols) continue;
                var padded = new string[cols];
                for (int c = 0; c < cols; c++)
                    padded[c] = c < rows[r].Length ? rows[r][c] : "";
                rows[r] = padded;
            }
            if (alignments == null || alignments.Length != cols)
            {
                var next = new char[cols];
                for (int c = 0; c < cols; c++)
                    next[c] = alignments != null && c < alignments.Length ? alignments[c] : 'l';
                alignments = next;
            }
        }

        private void WriteTable(List<string[]> rows, char[] alignments, bool hasHeader)
        {
            if (rows == null || rows.Count == 0) return;
            int cols = rows[0].Length;
            if (cols == 0) return;

            float dpiX = 96f;
            if (IsHandleCreated)
            {
                using (Graphics g = CreateGraphics()) dpiX = g.DpiX;
            }
            int availablePx = Math.Max(200, (ClientSize.Width > 40 ? ClientSize.Width : Width) - 8);
            int totalTwips = (int)Math.Round(availablePx * 1440.0 / dpiX);

            // Weight columns by content width with sensible bounds so narrow columns stay
            // compact and wide text columns receive proportional room to wrap cleanly.
            var weights = new double[cols];
            for (int c = 0; c < cols; c++)
            {
                int maxVisual = 4;
                for (int r = 0; r < rows.Count; r++)
                {
                    int len = VisualLength(StripInlineMarkers(rows[r][c]));
                    if (len > maxVisual) maxVisual = len;
                }
                weights[c] = Math.Max(4.0, Math.Min(36.0, maxVisual + 2.0));
            }
            double weightSum = 0;
            for (int c = 0; c < cols; c++) weightSum += weights[c];

            var rightEdges = new int[cols];
            int acc = 0;
            int minColTwips = Math.Min(720, Math.Max(120, totalTwips / Math.Max(1, cols)));
            int floorColTwips = Math.Max(120, minColTwips / 2);
            for (int c = 0; c < cols; c++)
            {
                if (c == cols - 1)
                {
                    rightEdges[c] = Math.Max(acc + floorColTwips, totalTwips);
                    acc = rightEdges[c];
                }
                else
                {
                    int remainingCols = cols - 1 - c;
                    int maxAllowed = Math.Max(floorColTwips, totalTwips - acc - remainingCols * floorColTwips);
                    int desired = Math.Max(minColTwips, (int)Math.Round(totalTwips * (weights[c] / weightSum)));
                    int w = Math.Min(maxAllowed, desired);
                    acc += w;
                    rightEdges[c] = acc;
                }
            }

            var rtf = new StringBuilder();
            rtf.Append(@"{\rtf1\ansi\ansicpg936\uc1\deff0{\fonttbl{\f0\fnil\fcharset134 Microsoft YaHei UI;}{\f1\fnil\fcharset0 Consolas;}}");
            // cf1 = Ink (#18181B), cf2 = Border (#D4D4D8), cf3 = Header fill (#F4F4F6), cf4 = Muted (#71717A)
            rtf.Append(@"{\colortbl;\red24\green24\blue27;\red212\green212\blue216;\red244\green244\blue246;\red113\green113\blue122;}");
            for (int r = 0; r < rows.Count; r++)
            {
                bool headerRow = hasHeader && r == 0;
                rtf.Append(@"\trowd\trgaph108\trleft0");
                for (int c = 0; c < cols; c++)
                {
                    if (headerRow) rtf.Append(@"\clcbpat3");
                    rtf.Append(@"\clpadl108\clpadr108\clpadt56\clpadb56\clpadfl3\clpadfr3\clpadft3\clpadfb3");
                    rtf.Append(@"\clbrdrt\brdrs\brdrw10\brdrcf2\clbrdrl\brdrs\brdrw10\brdrcf2\clbrdrb\brdrs\brdrw10\brdrcf2\clbrdrr\brdrs\brdrw10\brdrcf2");
                    rtf.Append(@"\cellx").Append(rightEdges[c]);
                }
                for (int c = 0; c < cols; c++)
                {
                    char align = alignments != null && c < alignments.Length ? alignments[c] : 'l';
                    string alignTag = align == 'c' ? @"\qc" : (align == 'r' ? @"\qr" : @"\ql");
                    rtf.Append(@"\pard\intbl").Append(alignTag).Append(@"\f0\fs19\cf1");
                    if (headerRow) rtf.Append(@"\b ");
                    else rtf.Append(' ');
                    AppendRtfInline(rtf, rows[r][c], headerRow);
                    if (headerRow) rtf.Append(@"\b0");
                    rtf.Append(@"\cell");
                }
                rtf.Append(@"\row");
            }
            rtf.Append('}');

            Select(TextLength, 0);
            SelectedRtf = rtf.ToString();
            // SelectedRtf ends the table with a trailing paragraph break; remove it so
            // our block loop controls spacing consistently without double blank lines.
            if (TextLength > 0 && Text[TextLength - 1] == '\n')
            {
                Select(TextLength - 1, 1);
                SelectedText = "";
            }
        }

        private static int VisualLength(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int count = 0;
            for (int i = 0; i < text.Length; i++)
                count += text[i] > 0x7F ? 2 : 1;
            return count;
        }

        private static string StripInlineMarkers(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("**", "").Replace("__", "").Replace("~~", "").Replace("`", "");
        }

        private static void AppendRtfInline(StringBuilder rtf, string text, bool boldBase)
        {
            if (string.IsNullOrEmpty(text)) return;
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '`')
                {
                    int end = text.IndexOf('`', i + 1);
                    if (end > i)
                    {
                        rtf.Append(@"{\f1\fs18\chshdng0\chcbpat3 ");
                        AppendRtfEscaped(rtf, text.Substring(i + 1, end - i - 1));
                        rtf.Append(@"}");
                        i = end + 1;
                        continue;
                    }
                }
                if ((c == '*' && i + 1 < text.Length && text[i + 1] == '*') ||
                    (c == '_' && i + 1 < text.Length && text[i + 1] == '_'))
                {
                    string marker = text.Substring(i, 2);
                    int end = text.IndexOf(marker, i + 2, StringComparison.Ordinal);
                    if (end > i + 1)
                    {
                        rtf.Append(@"{\b ");
                        AppendRtfEscaped(rtf, text.Substring(i + 2, end - i - 2));
                        rtf.Append(@"}");
                        i = end + 2;
                        continue;
                    }
                }
                if (c == '*')
                {
                    int end = text.IndexOf('*', i + 1);
                    if (end > i + 1)
                    {
                        rtf.Append(@"{\i ");
                        AppendRtfEscaped(rtf, text.Substring(i + 1, end - i - 1));
                        rtf.Append(@"}");
                        i = end + 1;
                        continue;
                    }
                }
                if (c == '[')
                {
                    int close = text.IndexOf(']', i + 1);
                    if (close > i && close + 1 < text.Length && text[close + 1] == '(')
                    {
                        int paren = text.IndexOf(')', close + 2);
                        if (paren > close)
                        {
                            rtf.Append(@"{\ul ");
                            AppendRtfEscaped(rtf, text.Substring(i + 1, close - i - 1));
                            rtf.Append(@"}");
                            i = paren + 1;
                            continue;
                        }
                    }
                }
                AppendRtfChar(rtf, c);
                i++;
            }
        }

        private static void AppendRtfEscaped(StringBuilder rtf, string text)
        {
            for (int i = 0; i < text.Length; i++)
                AppendRtfChar(rtf, text[i]);
        }

        private static void AppendRtfChar(StringBuilder rtf, char c)
        {
            if (c == '\\' || c == '{' || c == '}')
            {
                rtf.Append('\\').Append(c);
            }
            else if (c == '\n')
            {
                rtf.Append(@"\line ");
            }
            else if (c <= 0x7F)
            {
                rtf.Append(c);
            }
            else
            {
                rtf.Append(@"\u").Append((short)c).Append('?');
            }
        }

        // ---- HTML & clipboard normalization ------------------------------------

        private static readonly TimeSpan HtmlRegexTimeout = TimeSpan.FromMilliseconds(500);

        public static bool LooksLikeHtml(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string trimmed = text.TrimStart();
            if (trimmed.StartsWith("Version:", StringComparison.OrdinalIgnoreCase) &&
                trimmed.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (trimmed.StartsWith("```", StringComparison.Ordinal) ||
                trimmed.StartsWith("~~~", StringComparison.Ordinal))
                return false;
            try
            {
                string withoutCode = Regex.Replace(trimmed, @"(```|~~~)[\s\S]*?\1", "", RegexOptions.None, HtmlRegexTimeout);
                withoutCode = Regex.Replace(withoutCode, @"`[^`\r\n]*`", "", RegexOptions.None, HtmlRegexTimeout);
                if (Regex.IsMatch(withoutCode,
                    @"<(?:table|thead|tbody|tr|td|th|h[1-6]|div|ul|ol|li|blockquote|pre|code|strong|em|del|br|hr|span|article|section|html|body)\b(?:\s+[a-zA-Z_:][\w:.-]*(?:\s*=\s*(?:""[^""]*""|'[^']*'|[^\s""'=<>`]+))?)*\s*/?>",
                    RegexOptions.IgnoreCase, HtmlRegexTimeout))
                    return true;
                if (Regex.IsMatch(withoutCode,
                    @"</(?:table|thead|tbody|tr|td|th|h[1-6]|p|div|ul|ol|li|blockquote|pre|code|b|strong|i|em|u|s|del|a|span|article|section|html|body)\s*>",
                    RegexOptions.IgnoreCase, HtmlRegexTimeout))
                    return true;
                return Regex.IsMatch(withoutCode,
                    @"<a\s+href\s*=|<(?:b|i|u|s|p)\b[^>]*>[\s\S]*?</(?:b|i|u|s|p)\s*>",
                    RegexOptions.IgnoreCase, HtmlRegexTimeout);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        public static string ExtractHtmlFragment(string cfHtml)
        {
            if (string.IsNullOrEmpty(cfHtml)) return "";
            const string startMarker = "<!--StartFragment-->";
            const string endMarker = "<!--EndFragment-->";
            int s = cfHtml.IndexOf(startMarker, StringComparison.OrdinalIgnoreCase);
            if (s >= 0)
            {
                s += startMarker.Length;
                int e = cfHtml.IndexOf(endMarker, s, StringComparison.OrdinalIgnoreCase);
                if (e > s) return cfHtml.Substring(s, e - s);
            }
            int htmlPos = cfHtml.IndexOf("<html", StringComparison.OrdinalIgnoreCase);
            if (htmlPos > 0 && cfHtml.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
                return cfHtml.Substring(htmlPos);
            return cfHtml;
        }

        public static string HtmlToMarkdown(string rawHtml)
        {
            if (string.IsNullOrEmpty(rawHtml)) return "";
            string html = ExtractHtmlFragment(rawHtml);
            html = Regex.Replace(html, @"<!--[\s\S]*?-->", "", RegexOptions.Singleline, HtmlRegexTimeout);
            html = Regex.Replace(html, @"<\s*(head|style|script|noscript|svg)\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>", "", RegexOptions.IgnoreCase, HtmlRegexTimeout);
            html = Regex.Replace(html, @"<\s*(meta|link)\b[^>]*/?\s*>", "", RegexOptions.IgnoreCase, HtmlRegexTimeout);

            // Preserve <pre>...</pre> blocks behind sentinels so decoded angle brackets
            // inside code (e.g. #include <stdio.h> or generics) are never stripped later.
            var preBlocks = new List<string>();
            html = Regex.Replace(html, @"<\s*pre\b[^>]*>([\s\S]*?)<\s*/\s*pre\s*>", match =>
            {
                string inner = Regex.Replace(match.Groups[1].Value, @"<\s*br\s*/?\s*>", "\n", RegexOptions.IgnoreCase, HtmlRegexTimeout);
                inner = Regex.Replace(inner, @"<\s*/?\s*code\b[^>]*>", "", RegexOptions.IgnoreCase, HtmlRegexTimeout);
                inner = Regex.Replace(inner, @"<[^>]+>", "", RegexOptions.None, HtmlRegexTimeout);
                inner = DecodeEntities(inner).Trim('\r', '\n');
                string token = "\x02PREBLOCK_" + preBlocks.Count + "_\x03";
                preBlocks.Add("\n```\n" + inner + "\n```\n");
                return token;
            }, RegexOptions.IgnoreCase, HtmlRegexTimeout);

            // Convert <table>...</table> blocks into Markdown pipe tables first.
            html = Regex.Replace(html, @"<\s*table\b[^>]*>([\s\S]*?)<\s*/\s*table\s*>", match =>
            {
                return "\n" + ConvertHtmlTable(match.Groups[1].Value) + "\n";
            }, RegexOptions.IgnoreCase, HtmlRegexTimeout);

            // Convert ordered lists <ol>...</ol> and unordered lists <ul>...</ul>
            html = Regex.Replace(html, @"<\s*ol\b[^>]*>([\s\S]*?)<\s*/\s*ol\s*>", match =>
            {
                int num = 1;
                string items = Regex.Replace(match.Groups[1].Value, @"<\s*li\b[^>]*>([\s\S]*?)<\s*/\s*li\s*>", li =>
                {
                    return "\n" + (num++) + ". " + CleanInlineHtml(li.Groups[1].Value).Trim();
                }, RegexOptions.IgnoreCase);
                return "\n" + items + "\n";
            }, RegexOptions.IgnoreCase);

            html = Regex.Replace(html, @"<\s*ul\b[^>]*>([\s\S]*?)<\s*/\s*ul\s*>", match =>
            {
                string items = Regex.Replace(match.Groups[1].Value, @"<\s*li\b[^>]*>([\s\S]*?)<\s*/\s*li\s*>", li =>
                {
                    return "\n- " + CleanInlineHtml(li.Groups[1].Value).Trim();
                }, RegexOptions.IgnoreCase);
                return "\n" + items + "\n";
            }, RegexOptions.IgnoreCase);

            // Headings <h1>..<h6>
            html = Regex.Replace(html, @"<\s*h([1-6])\b[^>]*>([\s\S]*?)<\s*/\s*h\1\s*>", match =>
            {
                int level = int.Parse(match.Groups[1].Value);
                string prefix = new string('#', Math.Min(3, level));
                return "\n" + prefix + " " + CleanInlineHtml(match.Groups[2].Value).Trim() + "\n";
            }, RegexOptions.IgnoreCase);

            // Blockquotes
            html = Regex.Replace(html, @"<\s*blockquote\b[^>]*>([\s\S]*?)<\s*/\s*blockquote\s*>", match =>
            {
                string inner = CleanInlineHtml(match.Groups[1].Value).Trim();
                string[] qLines = inner.Replace("\r\n", "\n").Split('\n');
                var sb = new StringBuilder("\n");
                foreach (string ql in qLines)
                    if (ql.Trim().Length > 0) sb.Append("> ").Append(ql.Trim()).Append('\n');
                return sb.ToString();
            }, RegexOptions.IgnoreCase);

            // Horizontal rules & line breaks & block boundaries
            html = Regex.Replace(html, @"<\s*hr\b[^>]*/?\s*>", "\n---\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<\s*br\b[^>]*/?\s*>", "\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<\s*/\s*(p|div|section|article|header|footer|tr)\s*>", "\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<\s*(p|div|section|article|header|footer)\b[^>]*>", "\n", RegexOptions.IgnoreCase);

            string result = CleanInlineHtml(html);
            for (int p = 0; p < preBlocks.Count; p++)
                result = result.Replace("\x02PREBLOCK_" + p + "_\x03", preBlocks[p]);
            // Collapse excessive blank lines while preserving intentional paragraph breaks,
            // while keeping blank/whitespace lines inside fenced code blocks untouched.
            var cleanedLines = new List<string>();
            bool lastBlank = true;
            bool inPreFence = false;
            foreach (string rawLine in result.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string trimmed = rawLine.TrimEnd();
                if (trimmed.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inPreFence = !inPreFence;
                    cleanedLines.Add(trimmed);
                    lastBlank = false;
                    continue;
                }
                if (inPreFence)
                {
                    cleanedLines.Add(rawLine);
                    lastBlank = false;
                    continue;
                }
                if (trimmed.Trim().Length == 0)
                {
                    if (!lastBlank) { cleanedLines.Add(""); lastBlank = true; }
                }
                else
                {
                    cleanedLines.Add(trimmed);
                    lastBlank = false;
                }
            }
            return string.Join("\n", cleanedLines).Trim();
        }

        private static string ConvertHtmlTable(string tableInner)
        {
            MatchCollection rowMatches = Regex.Matches(tableInner, @"<\s*tr\b[^>]*>([\s\S]*?)<\s*/\s*tr\s*>", RegexOptions.IgnoreCase);
            if (rowMatches.Count == 0) return "";
            var rows = new List<string[]>();
            int maxCols = 0;
            foreach (Match rowMatch in rowMatches)
            {
                MatchCollection cellMatches = Regex.Matches(rowMatch.Groups[1].Value, @"<\s*(th|td)\b[^>]*>([\s\S]*?)<\s*/\s*\1\s*>", RegexOptions.IgnoreCase);
                if (cellMatches.Count == 0) continue;
                var cells = new string[cellMatches.Count];
                for (int i = 0; i < cellMatches.Count; i++)
                {
                    string cellText = CleanInlineHtml(cellMatches[i].Groups[2].Value);
                    cellText = Regex.Replace(cellText, @"\s+", " ").Trim().Replace("|", @"\|");
                    cells[i] = cellText;
                }
                if (cells.Length > maxCols) maxCols = cells.Length;
                rows.Add(cells);
            }
            if (rows.Count == 0 || maxCols == 0) return "";
            var sb = new StringBuilder();
            for (int r = 0; r < rows.Count; r++)
            {
                sb.Append("| ");
                for (int c = 0; c < maxCols; c++)
                {
                    if (c > 0) sb.Append(" | ");
                    sb.Append(c < rows[r].Length ? rows[r][c] : "");
                }
                sb.Append(" |\n");
                if (r == 0)
                {
                    sb.Append("| ");
                    for (int c = 0; c < maxCols; c++)
                    {
                        if (c > 0) sb.Append(" | ");
                        sb.Append("---");
                    }
                    sb.Append(" |\n");
                }
            }
            return sb.ToString().TrimEnd();
        }

        private static string CleanInlineHtml(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            string s = html;
            s = Regex.Replace(s, @"<\s*br\b[^>]*/?\s*>", " ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<\s*(b|strong)\b[^>]*>([\s\S]*?)<\s*/\s*\1\s*>", m =>
            {
                string inner = StripAllTags(m.Groups[2].Value).Trim();
                return inner.Length == 0 ? "" : "**" + inner + "**";
            }, RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<\s*(i|em)\b[^>]*>([\s\S]*?)<\s*/\s*\1\s*>", m =>
            {
                string inner = StripAllTags(m.Groups[2].Value).Trim();
                return inner.Length == 0 ? "" : "*" + inner + "*";
            }, RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<\s*(s|del|strike)\b[^>]*>([\s\S]*?)<\s*/\s*\1\s*>", m =>
            {
                string inner = StripAllTags(m.Groups[2].Value).Trim();
                return inner.Length == 0 ? "" : "~~" + inner + "~~";
            }, RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<\s*(code|kbd|samp)\b[^>]*>([\s\S]*?)<\s*/\s*\1\s*>", m =>
            {
                string inner = StripAllTags(m.Groups[2].Value).Trim();
                return inner.Length == 0 ? "" : "`" + inner + "`";
            }, RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<\s*a\b[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>([\s\S]*?)<\s*/\s*a\s*>", m =>
            {
                string href = m.Groups[1].Value.Trim();
                string label = StripAllTags(m.Groups[2].Value).Trim();
                if (label.Length == 0) label = href;
                if (href.Length == 0 || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                    return label;
                return "[" + label + "](" + href + ")";
            }, RegexOptions.IgnoreCase);
            s = StripAllTags(s);
            return DecodeEntities(s);
        }

        private static string StripAllTags(string s)
        {
            return Regex.Replace(s, @"<[^>]+>", "");
        }

        private static string DecodeEntities(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string decoded = WebUtility.HtmlDecode(s);
            return decoded.Replace('\u00A0', ' ');
        }

        // ---- inline & paragraph writers ----------------------------------------

        private void Write(string text, Font font, Color color, Color? back, int indent)
        {
            Select(TextLength, 0);
            SelectionFont = font;
            SelectionColor = color;
            SelectionBackColor = back.HasValue ? back.Value : BackColor;
            SelectionIndent = indent;
            AppendText(text);
        }

        private void WriteInline(string line, Font font, Color color, int indent)
        {
            int i = 0;
            var plain = new StringBuilder();
            while (i < line.Length)
            {
                char c = line[i];
                if (c == '`')
                {
                    int end = line.IndexOf('`', i + 1);
                    if (end > i)
                    {
                        FlushPlain(plain, font, color, indent);
                        WriteRun(line.Substring(i + 1, end - i - 1), mono, VisualTheme.Ink, CodeBack, indent);
                        i = end + 1;
                        continue;
                    }
                }
                if ((c == '*' && i + 1 < line.Length && line[i + 1] == '*') ||
                    (c == '_' && i + 1 < line.Length && line[i + 1] == '_'))
                {
                    string marker = line.Substring(i, 2);
                    int end = line.IndexOf(marker, i + 2, StringComparison.Ordinal);
                    if (end > i + 1)
                    {
                        FlushPlain(plain, font, color, indent);
                        WriteInlinePlain(line.Substring(i + 2, end - i - 2), Bold(font), color, indent);
                        i = end + 2;
                        continue;
                    }
                }
                if (c == '~' && i + 1 < line.Length && line[i + 1] == '~')
                {
                    int end = line.IndexOf("~~", i + 2, StringComparison.Ordinal);
                    if (end > i + 1)
                    {
                        FlushPlain(plain, font, color, indent);
                        WriteInlinePlain(line.Substring(i + 2, end - i - 2), bodyStrike, VisualTheme.Muted, indent);
                        i = end + 2;
                        continue;
                    }
                }
                if (c == '*')
                {
                    int end = line.IndexOf('*', i + 1);
                    if (end > i + 1)
                    {
                        FlushPlain(plain, font, color, indent);
                        WriteInlinePlain(line.Substring(i + 1, end - i - 1), Italic(font), color, indent);
                        i = end + 1;
                        continue;
                    }
                }
                if (c == '[')
                {
                    int close = line.IndexOf(']', i + 1);
                    if (close > i && close + 1 < line.Length && line[close + 1] == '(')
                    {
                        int paren = line.IndexOf(')', close + 2);
                        if (paren > close)
                        {
                            FlushPlain(plain, font, color, indent);
                            string label = line.Substring(i + 1, close - i - 1);
                            WriteRun(label, bodyUnderline, LinkColor, null, indent);
                            i = paren + 1;
                            continue;
                        }
                    }
                }
                plain.Append(c);
                i++;
            }
            FlushPlain(plain, font, color, indent);
        }

        private void FlushPlain(StringBuilder plain, Font font, Color color, int indent)
        {
            if (plain.Length == 0) return;
            WriteRun(plain.ToString(), font, color, null, indent);
            plain.Length = 0;
        }

        private void WriteInlinePlain(string text, Font font, Color color, int indent)
        {
            WriteRun(text, font, color, null, indent);
        }

        // Fonts are cached: a render pass happens on every streamed chunk, so creating
        // a Font per run would leak handles fast.
        private void WriteRun(string text, Font font, Color color, Color? back, int indent)
        {
            Select(TextLength, 0);
            SelectionFont = font;
            SelectionColor = color;
            SelectionBackColor = back.HasValue ? back.Value : BackColor;
            SelectionIndent = indent;
            AppendText(text);
        }

        private void NewLine() { WriteRaw("\n"); }

        private void WriteRaw(string text)
        {
            Select(TextLength, 0);
            SelectionFont = body;
            SelectionColor = VisualTheme.Ink;
            SelectionBackColor = BackColor;
            SelectionIndent = 0;
            AppendText(text);
        }

        private Font Bold(Font font)
        {
            if (font == mono) return monoBold;
            if (font == body) return bodyBold;
            return font;
        }

        private Font Italic(Font font)
        {
            return font == body ? bodyItalic : font;
        }

        // Renders Markdown, HTML or simple tables into a crisp paper-backed Bitmap so
        // F3 text pasting opens as a zoomable, draggable CapturePreviewForm just like
        // a pinned screen capture.
        // Wraps plain text in a fenced block when it reads like source code. Returns null
        // when the text is ordinary prose, or already contains its own fences.
        public static string AsCodeBlock(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || !LooksLikeCode(text)) return null;
            if (Regex.IsMatch(text, @"^\s*(```|~~~)", RegexOptions.Multiline)) return null;
            string language = GuessLanguage(text);
            return "```" + language + "\n" + text.Trim('\r', '\n') + "\n```";
        }

        // Deliberately conservative: prose with a stray brace must not become a code card.
        public static bool LooksLikeCode(string text)
        {
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (lines.Length < 2) return false;
            int code = 0, considered = 0;
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd();
                if (line.Trim().Length == 0) continue;
                considered++;
                string trimmed = line.TrimStart();
                bool indented = line.Length - trimmed.Length >= 2 || raw.StartsWith("\t");
                bool punctuation = trimmed.EndsWith(";") || trimmed.EndsWith("{") || trimmed.EndsWith("}") ||
                                   trimmed.EndsWith(");") || trimmed.EndsWith(":") || trimmed.EndsWith(",");
                bool keyword = Regex.IsMatch(trimmed,
                    @"^(def|class|import|from|return|if|elif|else|for|while|try|except|with|using|namespace|public|private|protected|static|void|var|let|const|function|async|await|package|func|fn|struct|enum|interface|#include|SELECT|INSERT|UPDATE|DELETE)\b") ||
                    trimmed.Contains("=>") || trimmed.Contains("()") || trimmed.StartsWith("</") ||
                    trimmed.StartsWith("<") && trimmed.EndsWith(">");
                if (indented || punctuation || keyword) code++;
            }
            if (considered < 2) return false;
            double ratio = code / (double)considered;
            int ascii = 0, letters = 0;
            foreach (char c in text)
            {
                if (c > 127) letters++;
                else if (!char.IsWhiteSpace(c)) ascii++;
            }
            double latinShare = ascii + letters == 0 ? 0 : ascii / (double)(ascii + letters);
            return ratio >= 0.5 && latinShare >= 0.7;
        }

        // Only used for the card heading; the renderer colours code the same regardless.
        public static string GuessLanguage(string text)
        {
            if (Regex.IsMatch(text, @"^\s*[{\[]", RegexOptions.Multiline) && text.Contains(":")) return "json";
            if (Regex.IsMatch(text, @"^\s*(def|import|from .+ import|class)\b", RegexOptions.Multiline)) return "python";
            if (Regex.IsMatch(text, @"^\s*(using|namespace)\b|public\s+(class|void|static)", RegexOptions.Multiline)) return "csharp";
            if (Regex.IsMatch(text, @"^\s*(function|const|let|=>|import .+ from)\b", RegexOptions.Multiline)) return "javascript";
            if (Regex.IsMatch(text, @"^\s*#include\b|int\s+main\s*\(", RegexOptions.Multiline)) return "c";
            if (Regex.IsMatch(text, @"^\s*(fn|let mut|impl|use )\b", RegexOptions.Multiline)) return "rust";
            if (Regex.IsMatch(text, @"^\s*(package|func)\b", RegexOptions.Multiline)) return "go";
            if (Regex.IsMatch(text, @"^\s*(SELECT|INSERT|UPDATE|DELETE)\b", RegexOptions.Multiline)) return "sql";
            return "code";
        }

        // PrintWindow on a RichTextBox comes back black or blank depending on how the
        // window was composited, which is exactly the "pasted text turns black" report.
        // Text cards are therefore painted with GDI+ directly; the RichTextBox capture is
        // only kept as a last resort for exotic markdown.
        public static Bitmap RenderToBitmap(string markdown)
        {
            try
            {
                Bitmap direct = TextCard.Render(markdown);
                if (direct != null) return direct;
            }
            catch (Exception) { }
            return RenderWithRichTextBox(markdown);
        }

        private static Bitmap RenderWithRichTextBox(string markdown)
        {
            string normalized = LooksLikeHtml(markdown) ? HtmlToMarkdown(markdown) : (markdown ?? "");
            int contentWidth = MeasureOptimalWidth(normalized);
            const int PadX = 16;
            const int PadY = 14;
            using (var host = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual,
                ShowInTaskbar = false,
                Location = new Point(-32000, -32000),
                Size = new Size(contentWidth + PadX * 2, 2000),
                BackColor = VisualTheme.Paper
            })
            using (var focusSink = new Button { Bounds = new Rectangle(-200, -200, 8, 8) })
            using (var view = new MarkdownView { Bounds = new Rectangle(PadX, PadY, contentWidth, 1800), TabStop = false })
            {
                int measuredHeight = 0;
                view.ContentsResized += (s, e) => { measuredHeight = e.NewRectangle.Height; };
                host.Controls.Add(focusSink);
                host.Controls.Add(view);
                host.Show();
                focusSink.Focus();
                view.SetMarkdown(markdown);
                Application.DoEvents();
                if (view.IsHandleCreated) HideCaret(view.Handle);

                int viewHeight = Math.Max(22, Math.Min(2200, (measuredHeight > 0 ? measuredHeight : 26) + 4));
                view.Height = viewHeight;
                int totalWidth = contentWidth + PadX * 2;
                int totalHeight = viewHeight + PadY * 2;
                host.ClientSize = new Size(totalWidth, totalHeight);
                Application.DoEvents();
                if (view.IsHandleCreated) HideCaret(view.Handle);

                var result = new Bitmap(totalWidth, totalHeight, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(result))
                {
                    g.Clear(VisualTheme.Paper);
                    using (var viewShot = new Bitmap(contentWidth, viewHeight, PixelFormat.Format32bppArgb))
                    {
                        using (Graphics vg = Graphics.FromImage(viewShot))
                        {
                            vg.Clear(VisualTheme.Paper);
                            IntPtr hdc = vg.GetHdc();
                            try { PrintWindow(view.Handle, hdc, 2); }
                            finally { vg.ReleaseHdc(hdc); }
                        }
                        g.DrawImageUnscaled(viewShot, PadX, PadY);
                    }
                }
                host.Close();
                return result;
            }
        }

        private static int MeasureOptimalWidth(string normalized)
        {
            string[] lines = normalized.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            bool hasTable = false;
            int maxPx = 120;
            using (var measureFont = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold))
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0) continue;
                    if ((line.Contains("|") && i + 1 < lines.Length && lines[i + 1].Contains("|")) ||
                        (line.Contains("\t") && i + 1 < lines.Length && lines[i + 1].Contains("\t")))
                        hasTable = true;
                    string clean = StripInlineMarkers(line);
                    while (clean.StartsWith("#")) clean = clean.Substring(1).TrimStart();
                    Size sz = TextRenderer.MeasureText(clean, measureFont);
                    if (sz.Width > maxPx) maxPx = sz.Width;
                }
            }
            if (hasTable) return Math.Max(320, Math.Min(540, maxPx + 64));
            return Math.Max(160, Math.Min(440, maxPx + 24));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                throttle.Dispose();
                tableResizeThrottle.Dispose();
                body.Dispose();
                bodyBold.Dispose();
                bodyItalic.Dispose();
                bodyStrike.Dispose();
                mono.Dispose();
                monoBold.Dispose();
                bodyUnderline.Dispose();
                foreach (Font heading in headings) heading.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}




