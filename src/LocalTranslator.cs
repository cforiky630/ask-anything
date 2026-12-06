using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AskEverywhere
{
    internal sealed class TranslationResult
    {
        public string Text { get; set; }
        public bool HasEnglish { get; set; }
    }

    // Offline English to Chinese translation using quantized MarianMT and SentencePiece.
    // All weights, vocabularies, and runtime libraries live inside the app folder.
    internal static class LocalTranslator
    {
        [DllImport("opustranslate.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern IntPtr OpusLoad(string encoderPath, string decoderPath, int threads);

        [DllImport("opustranslate.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern int OpusTranslateBatchCancelable(
            IntPtr handle,
            long[] inputIds,
            int[] inputLengths,
            int batchSize,
            int stride,
            int padTokenId,
            int eosTokenId,
            int maxLen,
            int[] outTokens,
            int[] outLengths,
            IntPtr canceled);

        [DllImport("opustranslate.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern void OpusFree(IntPtr handle);

        public const string NoEnglishMessage = "未找到可翻译的英文";
        private const int PadTokenId = 65000;
        private const int EosTokenId = 0;
        private const int UnkTokenId = 1;
        private const int MaxEncoderTokens = 512;
        private const int MaxDecodeTokens = 192;
        private const int MaxBatchChunk = 8;

        private static readonly object syncRoot = new object();
        private static volatile Engine engine;
        private static int warming;
        // Environment.TickCount rather than TickCount64: this compiles against every
        // .NET Framework reference set the build script can find, and the signed
        // difference below stays correct across the 24.9 day wrap.
        private static int lastUsedAt;
        private static bool hasLastUsed;

        // Sentence level memo that outlives the engine: the same UI strings come back
        // constantly, and a hit costs nothing instead of a full decode.
        private const int MemoLimit = 512;
        private static readonly object memoLock = new object();
        private static readonly Dictionary<string, string> memo = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Queue<string> memoOrder = new Queue<string>();
        private static long memoGlossaryVersion = -1;

        private static void SyncMemoGlossaryLocked()
        {
            long version = TermMasker.GlossaryVersion;
            if (version != memoGlossaryVersion)
            {
                memo.Clear();
                memoOrder.Clear();
                memoGlossaryVersion = version;
            }
        }

        private static bool TryRemember(string source, out string text)
        {
            text = null;
            string key = source == null ? "" : source.Trim();
            if (key.Length == 0) return false;
            lock (memoLock)
            {
                SyncMemoGlossaryLocked();
                return memo.TryGetValue(key, out text);
            }
        }

        private static void Remember(string source, string text)
        {
            string key = source == null ? "" : source.Trim();
            if (key.Length == 0 || string.IsNullOrWhiteSpace(text)) return;
            lock (memoLock)
            {
                SyncMemoGlossaryLocked();
                if (memo.ContainsKey(key)) return;
                if (memoOrder.Count >= MemoLimit) memo.Remove(memoOrder.Dequeue());
                memo[key] = text;
                memoOrder.Enqueue(key);
            }
        }

        // Initialize the single resident translation engine on the startup worker.
        // Kept for the smoke tests; the tray app now loads it on first use instead.
        public static void Prewarm()
        {
            if (Interlocked.CompareExchange(ref warming, 1, 0) != 0) return;
            try
            {
                lock (syncRoot)
                {
                    GetEngine();
                    // A load done on the user's behalf counts as activity, so the idle
                    // sweep does not drop it again before the first translation arrives.
                    lastUsedAt = Environment.TickCount;
                    hasLastUsed = true;
                }
            }
            catch (Exception ex) { Trace.WriteLine(ex.Message); }
            finally { Volatile.Write(ref warming, 0); }
        }

        // Releases the ONNX sessions when nothing has needed them for a while.
        // GetEngine recreates the engine on the next translation.
        public static void TrimIfIdle(int now, int idleMs)
        {
            Engine released = null;
            if (!Monitor.TryEnter(syncRoot)) return;
            try
            {
                if (engine == null) return;
                if (idleMs > 0 && hasLastUsed && unchecked(now - lastUsedAt) < idleMs) return;
                released = engine;
                engine = null;
                hasLastUsed = false;
                lastUsedAt = 0;
            }
            finally { Monitor.Exit(syncRoot); }
            if (released != null) released.Dispose();
        }

        public static void Release()
        {
            Engine released;
            lock (syncRoot)
            {
                released = engine;
                engine = null;
                hasLastUsed = false;
                lastUsedAt = 0;
            }
            if (released != null) released.Dispose();
        }

        public static bool IsLoaded
        {
            get { return engine != null || InferenceWorkerClient.IsTranslatorLoaded; }
        }

        public static Task<TranslationResult> TranslateAsync(string text, CancellationToken cancel)
        {
            return Task.Run(() => Translate(text, cancel), cancel);
        }

        public static TranslationResult Translate(string text, CancellationToken cancel = default(CancellationToken))
        {
            return TranslateTextCoreAsync(text, cancel, (segments, token) => Task.FromResult(TranslateBatch(segments, token))).GetAwaiter().GetResult();
        }

        internal static Task<TranslationResult> TranslateWithProviderAsync(string text, CancellationToken cancel,
            Func<IList<string>, CancellationToken, Task<string[]>> provider)
        {
            return Task.Run(() => TranslateTextCoreAsync(text, cancel, provider));
        }

        private static async Task<TranslationResult> TranslateTextCoreAsync(string text, CancellationToken cancel,
            Func<IList<string>, CancellationToken, Task<string[]>> provider)
        {
            if (string.IsNullOrWhiteSpace(text))
                return new TranslationResult { Text = "" };

            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var prefixes = new string[lines.Length];
            var partsByLine = new List<string>[lines.Length];
            var english = new List<string>();
            for (int i = 0; i < lines.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    lines[i] = "";
                    continue;
                }
                string content;
                SplitMarkdownPrefix(lines[i], out prefixes[i], out content);
                List<string> parts = SplitSentences(content);
                int countBefore = english.Count;
                foreach (string part in parts)
                    if (IsEnglishSource(part)) english.Add(part.Trim());
                if (english.Count != countBefore) partsByLine[i] = parts;
            }

            if (english.Count == 0) return new TranslationResult { Text = "" };
            string[] translations = await provider(english, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (translations.All(string.IsNullOrWhiteSpace))
                return new TranslationResult { Text = "", HasEnglish = true };

            int next = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                if (partsByLine[i] == null) continue;
                var line = new StringBuilder(prefixes[i]);
                var translatedRun = new StringBuilder();
                foreach (string part in partsByLine[i])
                {
                    if (IsEnglishSource(part))
                    {
                        string translated = translations[next++];
                        if (!string.IsNullOrWhiteSpace(translated))
                        {
                            translatedRun.Append(translated);
                            continue;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(part))
                    {
                        line.Append(translatedRun.ToString().Trim());
                        translatedRun.Clear();
                        line.Append(part);
                    }
                }
                line.Append(translatedRun.ToString().Trim());
                lines[i] = line.ToString();
            }
            return new TranslationResult
            {
                Text = string.Join(Environment.NewLine, lines).Trim(),
                HasEnglish = true
            };
        }

        // Translates recognized OCR blocks directly onto a copy of the source bitmap,
        // grouping wrapped paragraph lines and painting the translated text in-place.
        public static Task<Bitmap> TranslateImageAsync(
            Bitmap sourceImage,
            OcrRead ocrRead,
            CancellationToken cancel)
        {
            return TranslateImageWithProviderAsync(sourceImage, ocrRead, cancel,
                (segments, token) => Task.FromResult(TranslateBatch(segments, token)));
        }

        internal static Task<Bitmap> TranslateImageWithProviderAsync(Bitmap sourceImage, OcrRead ocrRead,
            CancellationToken cancel, Func<IList<string>, CancellationToken, Task<string[]>> provider)
        {
            cancel.ThrowIfCancellationRequested();
            Bitmap clone = (Bitmap)sourceImage.Clone();
            return Task.Run(async () =>
            {
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    return await TranslateImageInternalAsync(clone, ocrRead, cancel, provider).ConfigureAwait(false);
                }
                finally
                {
                    clone.Dispose();
                }
            });
        }

        private static async Task<Bitmap> TranslateImageInternalAsync(
            Bitmap sourceImage,
            OcrRead ocrRead,
            CancellationToken cancel, Func<IList<string>, CancellationToken, Task<string[]>> provider)
        {
            if (ocrRead == null || ocrRead.Blocks == null || ocrRead.Blocks.Count == 0) return null;

            List<ParagraphRegion> regions = GroupOcrBlocks(ocrRead.Blocks);
            List<ParagraphRegion> english = regions.Where(region => region.IsEnglish).ToList();
            if (english.Count == 0) return null;
            string[] translations = await provider(english.Select(region => region.SourceText).ToList(), cancel).ConfigureAwait(false);
            for (int i = 0; i < english.Count; i++)
                english[i].TranslatedText = (translations[i] ?? "").Trim();
            cancel.ThrowIfCancellationRequested();
            // Keep untranslated regions in the layout so longer translations can't cover them.
            var renderClock = Stopwatch.StartNew();
            Bitmap rendered = english.Any(region => region.TranslatedText.Length > 0)
                ? RenderRegionsOnBitmap(sourceImage, regions) : null;
            Trace.WriteLine("Translation image_render_ms=" + renderClock.ElapsedMilliseconds);
            return rendered;
        }

        private sealed class ParagraphRegion
        {
            public Rectangle UnionBounds;
            public readonly List<Rectangle> LineBounds = new List<Rectangle>();
            public string SourceText = "";
            public string TranslatedText = "";
            public int AverageLineHeight;
            public bool IsEnglish;
        }

        private static List<OcrBlock> SortBlocksInReadingOrder(List<OcrBlock> blocks)
        {
            var byTop = new List<OcrBlock>(blocks);
            byTop.Sort((a, b) =>
            {
                int cmp = a.Bounds.Top.CompareTo(b.Bounds.Top);
                return cmp != 0 ? cmp : a.Bounds.Left.CompareTo(b.Bounds.Left);
            });
            var rows = new List<List<OcrBlock>>();
            var rowCenters = new List<double>();
            var rowHeights = new List<double>();
            foreach (OcrBlock b in byTop)
            {
                double centerY = b.Bounds.Top + b.Bounds.Height * 0.5;
                int matchedRow = -1;
                for (int r = rows.Count - 1; r >= 0; r--)
                {
                    double tol = Math.Min(rowHeights[r], b.Bounds.Height) * 0.55;
                    if (Math.Abs(centerY - rowCenters[r]) <= tol)
                    {
                        matchedRow = r;
                        break;
                    }
                    if (rowCenters[r] + rowHeights[r] < b.Bounds.Top) break;
                }
                if (matchedRow < 0)
                {
                    var row = new List<OcrBlock> { b };
                    rows.Add(row);
                    rowCenters.Add(centerY);
                    rowHeights.Add(b.Bounds.Height);
                }
                else
                {
                    var row = rows[matchedRow];
                    row.Add(b);
                    double sumC = 0, sumH = 0;
                    for (int k = 0; k < row.Count; k++)
                    {
                        sumC += row[k].Bounds.Top + row[k].Bounds.Height * 0.5;
                        sumH += row[k].Bounds.Height;
                    }
                    rowCenters[matchedRow] = sumC / row.Count;
                    rowHeights[matchedRow] = sumH / row.Count;
                }
            }
            var ordered = new List<OcrBlock>(byTop.Count);
            foreach (List<OcrBlock> row in rows)
            {
                row.Sort((a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
                ordered.AddRange(row);
            }
            return ordered;
        }

        private static List<ParagraphRegion> GroupOcrBlocks(IList<OcrBlock> rawBlocks)
        {
            var usable = new List<OcrBlock>(rawBlocks.Count);
            foreach (OcrBlock b in rawBlocks)
            {
                if (IsUsableBlock(b))
                    usable.Add(b);
            }
            List<OcrBlock> sorted = SortBlocksInReadingOrder(usable);

            var regions = new List<ParagraphRegion>();
            foreach (OcrBlock block in sorted)
            {
                bool english = IsEnglishSource(block.Text);
                ParagraphRegion prev = regions.Count > 0 ? regions[regions.Count - 1] : null;
                if (prev != null && prev.IsEnglish == english && CanMergeIntoParagraph(prev, block))
                {
                    prev.LineBounds.Add(block.Bounds);
                    prev.UnionBounds = Rectangle.Union(prev.UnionBounds, block.Bounds);
                    int totalH = 0;
                    for (int i = 0; i < prev.LineBounds.Count; i++) totalH += prev.LineBounds[i].Height;
                    prev.AverageLineHeight = totalH / prev.LineBounds.Count;
                    prev.SourceText = JoinWrappedLines(prev.SourceText, block.Text);
                }
                else
                {
                    var region = new ParagraphRegion
                    {
                        UnionBounds = block.Bounds,
                        SourceText = block.Text.Trim(),
                        AverageLineHeight = block.Bounds.Height,
                        IsEnglish = english
                    };
                    region.LineBounds.Add(block.Bounds);
                    regions.Add(region);
                }
            }
            return regions;
        }

        private static bool CanMergeIntoParagraph(ParagraphRegion prev, OcrBlock next)
        {
            Rectangle lastLine = prev.LineBounds[prev.LineBounds.Count - 1];
            int h1 = prev.AverageLineHeight;
            int h2 = next.Bounds.Height;
            int minH = Math.Min(h1, h2);
            int maxH = Math.Max(h1, h2);
            // Height mismatch indicates different font size (e.g. title vs body)
            if (maxH - minH > minH * 0.30f) return false;

            // In tightly-spaced wrapped paragraph lines, vertical gap is very small
            int vGap = next.Bounds.Top - lastLine.Bottom;
            if (vGap < -minH * 0.35f || vGap > minH * 0.38f) return false;

            // Avoid merging table columns that sit side by side on the same row.
            if (next.Bounds.Top < lastLine.Bottom - maxH / 3) return false;

            // Sentence terminators end a sentence / block
            string prevText = prev.SourceText.TrimEnd();
            if (prevText.Length > 0)
            {
                char lastChar = prevText[prevText.Length - 1];
                if (lastChar == '。' || lastChar == '！' || lastChar == '？' ||
                    lastChar == '.' || lastChar == '!' || lastChar == '?' ||
                    lastChar == '：' || lastChar == ':' || lastChar == '；' || lastChar == ';' ||
                    lastChar == '…' || lastChar == ')' || lastChar == '）' || lastChar == '】' || lastChar == '》')
                    return false;
            }

            // Bullet points, list markers or open brackets start a new item
            string nextText = next.Text.TrimStart();
            if (nextText.Length > 0)
            {
                char firstChar = nextText[0];
                if (firstChar == '•' || firstChar == '·' || firstChar == '-' || firstChar == '*' ||
                    firstChar == '—' || firstChar == '◆' || firstChar == '■' || firstChar == '▶' ||
                    firstChar == '(' || firstChar == '（' || firstChar == '[' || firstChar == '【')
                    return false;
                if (char.IsDigit(firstChar) && nextText.Length > 1 && (nextText[1] == '.' || nextText[1] == '、' || nextText[1] == ')'))
                    return false;
            }

            // Horizontal alignment: must be in the same column
            int leftDiff = Math.Abs(next.Bounds.Left - prev.UnionBounds.Left);
            if (leftDiff > minH * 1.5f) return false;

            // In a wrapped paragraph, the previous line MUST have reached near the right edge of the text column.
            // If the next line is significantly wider than the previous line, the previous line stopped short and did NOT wrap!
            if (next.Bounds.Right > lastLine.Right + minH * 2.0f) return false;

            // Also, the previous line must be reasonably long to have wrapped (at least ~7-8 characters)
            if (lastLine.Width < minH * 6.5f) return false;

            return true;
        }

        private static string JoinWrappedLines(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b.Trim();
            if (string.IsNullOrEmpty(b)) return a.Trim();
            a = a.TrimEnd();
            b = b.TrimStart();
            if (a.EndsWith("-") && a.Length >= 2 && IsAsciiLetter(a[a.Length - 2]) && IsAsciiLetter(b[0]))
                return a.Substring(0, a.Length - 1) + b;
            char lastA = a[a.Length - 1];
            char firstB = b[0];
            if (IsCjk(lastA) && IsCjk(firstB))
                return a + b;
            return a + " " + b;
        }

        private static bool IsAsciiLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        private static bool IsCjk(char c)
        {
            return c >= '\u4e00' && c <= '\u9fff';
        }

        private static Bitmap RenderRegionsOnBitmap(Bitmap sourceImage, List<ParagraphRegion> regions)
        {
            var canvas = new Bitmap(sourceImage.Width, sourceImage.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(canvas))
            {
                g.DrawImage(sourceImage, new Rectangle(0, 0, sourceImage.Width, sourceImage.Height));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                Rectangle imgBounds = new Rectangle(0, 0, sourceImage.Width, sourceImage.Height);
                foreach (ParagraphRegion region in regions)
                    if (!region.IsEnglish)
                        foreach (Rectangle bounds in region.LineBounds)
                            g.ExcludeClip(bounds);

                foreach (ParagraphRegion region in regions)
                {
                    if (string.IsNullOrWhiteSpace(region.TranslatedText)) continue;
                    Color bgColor, fgColor;
                    SampleBackgroundAndInk(sourceImage, region.UnionBounds, out bgColor, out fgColor);

                    // Erase each detected line box cleanly.
                    using (var eraseBrush = new SolidBrush(bgColor))
                    {
                        foreach (Rectangle lineBox in region.LineBounds)
                        {
                            Rectangle inflated = Rectangle.Intersect(Rectangle.Inflate(lineBox, 2, 2), imgBounds);
                            using (GraphicsPath linePath = VisualTheme.Round(inflated, 3))
                                g.FillPath(eraseBrush, linePath);
                        }
                        if (region.LineBounds.Count > 1)
                        {
                            Rectangle unionBox = Rectangle.Intersect(Rectangle.Inflate(region.UnionBounds, 2, 1), imgBounds);
                            using (GraphicsPath unionPath = VisualTheme.Round(unionBox, 4))
                                g.FillPath(eraseBrush, unionPath);
                        }
                    }

                    DrawFittedParagraph(g, sourceImage, regions, region, bgColor, fgColor, imgBounds);
                }
            }
            return canvas;
        }

        // Draws the translation at roughly the size of the original text. A longer
        // translation first grows into free space to the right and below the original
        // lines (only where the background is plain and no other text sits); font size
        // stays anchored close to the original text size (never shrinking below 82%).
        private static void DrawFittedParagraph(
            Graphics g,
            Bitmap source,
            List<ParagraphRegion> all,
            ParagraphRegion region,
            Color bgColor,
            Color fgColor,
            Rectangle imgBounds)
        {
            Rectangle box = region.UnionBounds;
            int lineH = Math.Max(8, region.AverageLineHeight);
            bool isSingleLine = region.LineBounds.Count == 1;

            // Find right boundary: nearest other text block on this row or image boundary
            int rightLimit = imgBounds.Right - 4;
            foreach (ParagraphRegion other in all)
            {
                if (other == region) continue;
                Rectangle o = other.UnionBounds;
                if (o.Top < box.Bottom && o.Bottom > box.Top && o.Left >= box.Right - 2)
                    rightLimit = Math.Min(rightLimit, o.Left - 4);
            }

            // Find bottom boundary: nearest other text block below or image boundary
            int bottomLimit = imgBounds.Bottom - 4;
            foreach (ParagraphRegion other in all)
            {
                if (other == region) continue;
                Rectangle o = other.UnionBounds;
                if (o.Left < rightLimit && o.Right > box.Left && o.Top >= box.Bottom - 2)
                    bottomLimit = Math.Min(bottomLimit, o.Top - 2);
            }

            // Target visual font size proportional to the original line height
            // In Windows UI fonts (Microsoft YaHei UI, Segoe UI), line-height is ~1.3-1.4x font size in pixels.
            float basePx = Math.Max(9.5f, Math.Min(80f, lineH * 0.76f));
            float minPx = Math.Max(8.5f, basePx * 0.82f); // Never shrink below 82% of original font size

            // Determine maximum available width into plain background
            int availWidth = Math.Max(box.Width, rightLimit - box.Left);
            int maxPlainWidth = box.Width;
            if (availWidth > box.Width)
            {
                int testW = availWidth - box.Width;
                int maxStep = Math.Min(testW, Math.Max(box.Width * 3, 260));
                if (IsPlainArea(source, new Rectangle(box.Right, box.Top, maxStep, box.Height), bgColor))
                    maxPlainWidth = box.Width + maxStep;
            }

            string text = region.TranslatedText ?? "";
            using (var format = new StringFormat(StringFormat.GenericTypographic))
            {
                format.Alignment = StringAlignment.Near;
                format.LineAlignment = StringAlignment.Near;
                format.Trimming = StringTrimming.EllipsisCharacter;

                float chosenPx = basePx;
                int chosenWidth = box.Width;
                int chosenHeight = box.Height;

                if (isSingleLine)
                {
                    // Single line text: PRIORITIZE keeping it on a single line
                    format.FormatFlags = StringFormatFlags.NoWrap;
                    bool fitsOnOneLine = false;

                    for (float px = basePx; px >= minPx; px -= 0.5f)
                    {
                        using (var font = new Font("Microsoft YaHei UI", px, FontStyle.Regular, GraphicsUnit.Pixel))
                        {
                            SizeF sz = g.MeasureString(text, font, PointF.Empty, format);
                            int neededW = (int)Math.Ceiling(sz.Width) + 4;
                            if (neededW <= maxPlainWidth)
                            {
                                chosenPx = px;
                                chosenWidth = Math.Max(box.Width, neededW);
                                chosenHeight = Math.Max(box.Height, (int)Math.Ceiling(sz.Height));
                                fitsOnOneLine = true;
                                break;
                            }
                        }
                    }

                    if (!fitsOnOneLine)
                    {
                        int availHeight = bottomLimit - box.Top;
                        int maxPlainHeight = box.Height;
                        int extraH = Math.Min(availHeight - box.Height, (int)(lineH * 1.5f));
                        if (extraH >= lineH * 0.8f &&
                            IsPlainArea(source, new Rectangle(box.Left, box.Bottom, maxPlainWidth, extraH), bgColor))
                        {
                            maxPlainHeight = box.Height + extraH;
                        }

                        if (maxPlainHeight >= lineH * 1.7f)
                        {
                            format.FormatFlags = 0;
                            bool fitted = false;
                            for (float px = basePx * 0.90f; px >= minPx; px -= 0.5f)
                            {
                                using (var font = new Font("Microsoft YaHei UI", px, FontStyle.Regular, GraphicsUnit.Pixel))
                                {
                                    SizeF sz = g.MeasureString(text, font, maxPlainWidth, format);
                                    if (sz.Height <= maxPlainHeight + 2f && sz.Width <= maxPlainWidth + 2f)
                                    {
                                        chosenPx = px;
                                        chosenWidth = Math.Max(box.Width, (int)Math.Ceiling(sz.Width) + 2);
                                        chosenHeight = Math.Max(box.Height, (int)Math.Ceiling(sz.Height));
                                        fitted = true;
                                        break;
                                    }
                                }
                            }
                            if (!fitted)
                            {
                                chosenPx = minPx;
                                chosenWidth = maxPlainWidth;
                                chosenHeight = maxPlainHeight;
                            }
                        }
                        else
                        {
                            chosenPx = minPx;
                            chosenWidth = maxPlainWidth;
                            chosenHeight = box.Height;
                        }
                    }
                }
                else
                {
                    // Multi-line paragraph
                    format.FormatFlags = 0;
                    int availHeight = bottomLimit - box.Top;
                    int maxPlainHeight = box.Height;
                    int extraH = Math.Min(availHeight - box.Height, lineH);
                    if (extraH > 0 && IsPlainArea(source, new Rectangle(box.Left, box.Bottom, maxPlainWidth, extraH), bgColor))
                        maxPlainHeight = box.Height + extraH;

                    bool fitted = false;
                    for (float px = basePx; px >= minPx; px -= 0.5f)
                    {
                        using (var font = new Font("Microsoft YaHei UI", px, FontStyle.Regular, GraphicsUnit.Pixel))
                        {
                            SizeF sz = g.MeasureString(text, font, maxPlainWidth, format);
                            if (sz.Height <= maxPlainHeight + lineH * 0.2f && sz.Width <= maxPlainWidth + 2f)
                            {
                                chosenPx = px;
                                chosenWidth = Math.Max(box.Width, (int)Math.Ceiling(sz.Width) + 2);
                                chosenHeight = Math.Max(box.Height, (int)Math.Ceiling(sz.Height));
                                fitted = true;
                                break;
                            }
                        }
                    }
                    if (!fitted)
                    {
                        chosenPx = minPx;
                        chosenWidth = maxPlainWidth;
                        chosenHeight = maxPlainHeight;
                    }
                }

                // Erase any newly expanded area into plain background with bgColor
                Rectangle drawRect = new Rectangle(box.Left, box.Top, chosenWidth, chosenHeight);
                drawRect.Intersect(imgBounds);
                if (drawRect.Width > box.Width || drawRect.Height > box.Height)
                {
                    using (var eraseBrush = new SolidBrush(bgColor))
                    {
                        Rectangle inflated = Rectangle.Inflate(drawRect, 1, 1);
                        inflated.Intersect(imgBounds);
                        g.FillRectangle(eraseBrush, inflated);
                    }
                }

                using (var finalFont = new Font("Microsoft YaHei UI", chosenPx, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var textBrush = new SolidBrush(fgColor))
                {
                    SizeF finalSize = g.MeasureString(text, finalFont, drawRect.Width, format);
                    float yOffset = 0f;
                    if (finalSize.Height < box.Height)
                        yOffset = (box.Height - finalSize.Height) * 0.5f;

                    var finalRect = new RectangleF(drawRect.Left, drawRect.Top + yOffset, drawRect.Width + 2, drawRect.Height + 2);
                    g.DrawString(text, finalFont, textBrush, finalRect, format);
                }
            }
        }

        // True when nearly every sampled pixel of the area still looks like the paragraph's background.
        private static bool IsPlainArea(Bitmap source, Rectangle area, Color bg)
        {
            area.Intersect(new Rectangle(0, 0, source.Width, source.Height));
            if (area.Width <= 0 || area.Height <= 0) return false;
            int matches = 0, total = 0;
            int stepsX = Math.Min(10, Math.Max(2, area.Width / 6));
            int stepsY = Math.Min(6, Math.Max(2, area.Height / 6));
            for (int iy = 0; iy < stepsY; iy++)
            {
                for (int ix = 0; ix < stepsX; ix++)
                {
                    int x = area.Left + (area.Width - 1) * ix / Math.Max(1, stepsX - 1);
                    int y = area.Top + (area.Height - 1) * iy / Math.Max(1, stepsY - 1);
                    Color c = source.GetPixel(x, y);
                    int distance = Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B);
                    total++;
                    if (distance <= 48) matches++;
                }
            }
            return total > 0 && matches * 100 >= total * 85;
        }
        private static unsafe void SampleBackgroundAndInk(Bitmap bmp, Rectangle rect, out Color bg, out Color fg)
        {
            Rectangle safe = Rectangle.Intersect(Rectangle.Inflate(rect, 2, 2), new Rectangle(0, 0, bmp.Width, bmp.Height));
            if (safe.Width <= 0 || safe.Height <= 0)
            {
                bg = Color.White;
                fg = VisualTheme.Ink;
                return;
            }

            long rSum = 0, gSum = 0, bSum = 0, count = 0;
            BitmapData data = bmp.LockBits(safe, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte* basePtr = (byte*)data.Scan0;
                int stride = data.Stride;
                int w = safe.Width;
                int h = safe.Height;

                // Sample perimeter pixels (top, bottom, left, right edges) to estimate local background.
                for (int x = 0; x < w; x++)
                {
                    byte* topP = basePtr + x * 4;
                    byte* botP = basePtr + (h - 1) * stride + x * 4;
                    bSum += topP[0] + botP[0];
                    gSum += topP[1] + botP[1];
                    rSum += topP[2] + botP[2];
                    count += 2;
                }
                for (int y = 1; y < h - 1; y++)
                {
                    byte* leftP = basePtr + y * stride;
                    byte* rightP = basePtr + y * stride + (w - 1) * 4;
                    bSum += leftP[0] + rightP[0];
                    gSum += leftP[1] + rightP[1];
                    rSum += leftP[2] + rightP[2];
                    count += 2;
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            int bgR = count > 0 ? (int)(rSum / count) : 255;
            int bgG = count > 0 ? (int)(gSum / count) : 255;
            int bgB = count > 0 ? (int)(bSum / count) : 255;
            bg = Color.FromArgb(255, bgR, bgG, bgB);

            int bgLuma = (bgR * 77 + bgG * 150 + bgB * 29) >> 8;
            fg = bgLuma >= 135 ? Color.FromArgb(255, 24, 29, 36) : Color.FromArgb(255, 246, 248, 252);
        }

        private static bool IsUsableBlock(OcrBlock block)
        {
            return block != null && !string.IsNullOrWhiteSpace(block.Text) &&
                block.Bounds.Width >= 4 && block.Bounds.Height >= 4;
        }

        public static bool IsEnglishBlock(OcrBlock block)
        {
            return IsUsableBlock(block) && IsEnglishSource(block.Text);
        }

        private static bool IsEnglishSource(string text)
        {
            int latin = 0;
            int other = 0;
            foreach (char ch in text)
            {
                if (IsAsciiLetter(ch) || (ch >= '\uFF21' && ch <= '\uFF3A') ||
                    (ch >= '\uFF41' && ch <= '\uFF5A') ||
                    (ch >= '\u00C0' && ch <= '\u024F' && char.IsLetter(ch)))
                    latin++;
                else if (char.IsLetter(ch))
                    other++;
            }
            // Short Latin abbreviations inside otherwise Chinese text are kept as written.
            return latin > other * 3L;
        }

        private static void SplitMarkdownPrefix(string line, out string prefix, out string content)
        {
            Match m = Regex.Match(line, @"^(\s*(?:#{1,6}\s+|[-*+]\s+|\d+\.\s+|>\s+)+)(.*)$");
            if (m.Success)
            {
                prefix = m.Groups[1].Value;
                content = m.Groups[2].Value;
            }
            else
            {
                Match indent = Regex.Match(line, @"^(\s+)(.*)$");
                if (indent.Success)
                {
                    prefix = indent.Groups[1].Value;
                    content = indent.Groups[2].Value;
                }
                else
                {
                    prefix = "";
                    content = line;
                }
            }
        }

        private static List<string> SplitSentences(string text)
        {
            var result = new List<string>();
            var current = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                current.Append(ch);
                bool boundary = false;
                if (ch == '。' || ch == '！' || ch == '？' || ch == '；')
                {
                    boundary = true;
                }
                else if ((ch == '.' || ch == '!' || ch == '?') &&
                         (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1])))
                {
                    if (current.Length >= 12)
                        boundary = true;
                }
                else if (current.Length >= 180 && (ch == ',' || ch == '，' || ch == ';'))
                {
                    boundary = true;
                }
                else if (current.Length >= 320 && char.IsWhiteSpace(ch))
                {
                    boundary = true;
                }
                else if (current.Length >= 400)
                {
                    boundary = true;
                }

                if (boundary)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            if (current.Length > 0)
                result.Add(current.ToString());
            return result;
        }

        private static string CleanChineseOutput(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = Regex.Replace(text, @"\s+([，。！？：；、）》」】])", "$1");
            s = Regex.Replace(s, @"([（《「【])\s+", "$1");
            s = Regex.Replace(s, @"([\u4e00-\u9fff])\s+([\u4e00-\u9fff])", "$1$2");
            s = Regex.Replace(s, @"([\u4e00-\u9fff]),\s*", "$1，");
            return s.Trim();
        }

        internal static string[] TranslateBatch(IList<string> english, CancellationToken cancel)
        {
            if (english == null || english.Count == 0) return new string[0];
            // Answer a fully remembered batch without touching the engine at all: after
            // an idle unload this is the difference between instant and a 300 ms reload.
            var remembered = new string[english.Count];
            bool allRemembered = true;
            for (int i = 0; i < english.Count; i++)
            {
                string hit;
                if (TryRemember(english[i], out hit)) remembered[i] = hit;
                else allRemembered = false;
            }
            if (allRemembered) return remembered;

            if (InferenceWorkerClient.Enabled)
            {
                try
                {
                    var uniquePending = new List<string>();
                    var sourceToUnique = new Dictionary<string, int>(StringComparer.Ordinal);
                    var segmentToUnique = new int[english.Count];
                    for (int i = 0; i < english.Count; i++)
                    {
                        if (remembered[i] != null) { segmentToUnique[i] = -1; continue; }
                        string src = (english[i] ?? "").Trim();
                        int idx;
                        if (!sourceToUnique.TryGetValue(src, out idx))
                        {
                            idx = uniquePending.Count;
                            sourceToUnique[src] = idx;
                            uniquePending.Add(src);
                        }
                        segmentToUnique[i] = idx;
                    }
                    if (uniquePending.Count > 0)
                    {
                        var sw = Stopwatch.StartNew();
                        string[] remote = InferenceWorkerClient.TranslateBatch(uniquePending, cancel);
                        for (int k = 0; k < uniquePending.Count; k++)
                        {
                            string tr = k < remote.Length ? (remote[k] ?? "") : "";
                            if (!string.IsNullOrWhiteSpace(tr)) Remember(uniquePending[k], tr);
                        }
                        for (int i = 0; i < english.Count; i++)
                        {
                            int u = segmentToUnique[i];
                            if (u >= 0) remembered[i] = u < remote.Length ? (remote[u] ?? "") : "";
                        }
                        Trace.WriteLine("Translation segments=" + english.Count + " unique=" + uniquePending.Count +
                            " via_worker=true ms=" + sw.ElapsedMilliseconds);
                    }
                    return remembered;
                }
                catch (WorkerUnavailableException ex)
                {
                    Trace.WriteLine("Translation worker fallback: " + ex.Message);
                }
            }

            var wait = Stopwatch.StartNew();
            while (!Monitor.TryEnter(syncRoot, 25)) cancel.ThrowIfCancellationRequested();
            try
            {
                cancel.ThrowIfCancellationRequested();
                lastUsedAt = Environment.TickCount;
                long queuedMs = wait.ElapsedMilliseconds;
                var active = GetEngine();
                long loadedMs = wait.ElapsedMilliseconds - queuedMs;
                string[] result = active.TranslateBatch(english, cancel);
                Trace.WriteLine("Translation segments=" + english.Count + " queue_ms=" + queuedMs +
                    " load_ms=" + loadedMs + " infer_ms=" + (wait.ElapsedMilliseconds - queuedMs - loadedMs));
                return result;
            }
            finally { lastUsedAt = Environment.TickCount; hasLastUsed = true; Monitor.Exit(syncRoot); }
        }

        private sealed class NativeCancellation : IDisposable
        {
            public readonly IntPtr Flag = Marshal.AllocHGlobal(4);
            private readonly CancellationTokenRegistration registration;
            private int disposed;
            public NativeCancellation(CancellationToken token)
            {
                Marshal.WriteInt32(Flag, 0);
                registration = token.Register(() =>
                {
                    if (Volatile.Read(ref disposed) == 0 && Flag != IntPtr.Zero)
                        Marshal.WriteInt32(Flag, 1);
                });
            }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                registration.Dispose(); // Wait for a racing callback before freeing its flag.
                if (Flag != IntPtr.Zero) Marshal.FreeHGlobal(Flag);
            }
        }

        private static Engine GetEngine()
        {
            if (engine == null) engine = new Engine();
            return engine;
        }

        private static string ResolveModelFolder()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string candidate1 = Path.Combine(baseDir, "translator", "en-zh");
            if (Directory.Exists(candidate1)) return candidate1;
            string candidate2 = Path.Combine(baseDir, "..", "vendor", "translator", "en-zh");
            if (Directory.Exists(candidate2)) return Path.GetFullPath(candidate2);
            return candidate1;
        }

        private struct VocabEntry
        {
            public int Id;
            public float Score;
            public bool HasScore;
        }

        private sealed class Engine : IDisposable
        {
            private readonly IntPtr handle;
            private readonly Dictionary<string, VocabEntry> vocab;
            private readonly string[] idToPiece;
            private readonly int maxPieceLength;
            private bool released;

            public Engine()
            {
                string folder = ResolveModelFolder();
                string encoderPath = Path.Combine(folder, "encoder_model_quantized.onnx");
                string decoderPath = Path.Combine(folder, "decoder_model_quantized.onnx");
                string spmPath = Path.Combine(folder, "source.spm");
                string vocabPath = Path.Combine(folder, "vocab.json");

                if (!File.Exists(encoderPath) || !File.Exists(decoderPath) || !File.Exists(spmPath) || !File.Exists(vocabPath))
                    throw new FileNotFoundException("离线翻译模型文件缺失：" + folder);

                LoadVocabulary(vocabPath, spmPath, out vocab, out idToPiece, out maxPieceLength);
                int threads = Math.Max(2, Math.Min(4, Environment.ProcessorCount));
                handle = OpusLoad(encoderPath, decoderPath, threads);
                if (handle == IntPtr.Zero)
                    throw new InvalidOperationException("无法加载离线翻译引擎（opustranslate.dll / onnxruntime.dll）");
            }

            // Drops both sessions and their arena buffers. The handle is not used
            // again: callers reach the engine only through GetEngine. A native bridge
            // from an older build has no OpusFree export, in which case the sessions
            // simply stay alive as they used to.
            public void Dispose()
            {
                if (released) return;
                released = true;

                if (handle == IntPtr.Zero) return;
                try { OpusFree(handle); }
                catch (EntryPointNotFoundException) { }
                catch (DllNotFoundException) { }
                catch (BadImageFormatException) { }
            }

            private static bool EndsWithTerminal(string s)
            {
                if (string.IsNullOrWhiteSpace(s)) return true;
                char c = s[s.Length - 1];
                return c == '.' || c == '!' || c == '?' || c == '。' || c == '！' || c == '？' || c == ':' || c == '：' || c == ';' || c == '；';
            }

            private List<long[]> EncodeBounded(string text)
            {
                var chunks = new List<long[]>();
                long[] full = Encode(text);
                if (full.Length <= MaxEncoderTokens)
                {
                    chunks.Add(full);
                    return chunks;
                }
                // Split into token slices of <= (MaxEncoderTokens - 1) content tokens + EOS
                // so the 512-token encoder position embedding limit is never exceeded.
                int maxBody = MaxEncoderTokens - 1;
                int contentLen = full.Length - 1; // exclude trailing EOS
                for (int offset = 0; offset < contentLen; )
                {
                    int take = Math.Min(maxBody, contentLen - offset);
                    var slice = new long[take + 1];
                    Array.Copy(full, offset, slice, 0, take);
                    slice[take] = EosTokenId;
                    chunks.Add(slice);
                    offset += take;
                }
                return chunks;
            }

            public string[] TranslateBatch(IList<string> segments, CancellationToken cancel)
            {
                if (segments == null || segments.Count == 0) return new string[0];
                cancel.ThrowIfCancellationRequested();
                var results = new string[segments.Count];
                var pendingChunks = new List<long[]>();
                var segmentSliceRange = new Dictionary<int, int[]>();
                var first = new Dictionary<string, int>(StringComparer.Ordinal);
                var aliases = Enumerable.Repeat(-1, segments.Count).ToArray();
                var terms = new string[segments.Count][];
                var addedPeriod = new bool[segments.Count];
                for (int i = 0; i < segments.Count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    string source = (segments[i] ?? "").Trim(), remembered;
                    if (TryRemember(source, out remembered)) { results[i] = remembered; continue; }
                    int previous;
                    if (first.TryGetValue(source, out previous)) { aliases[i] = previous; continue; }
                    string masked = TermMasker.Mask(source, out terms[i]);
                    if (terms[i].Length > 0 && TermMasker.IsOnlyMarkers(masked)) { results[i] = source; continue; }
                    first.Add(source, i);
                    addedPeriod[i] = !EndsWithTerminal(masked);
                    List<long[]> slices = EncodeBounded(addedPeriod[i] ? masked + "." : masked);
                    int startChunk = pendingChunks.Count;
                    pendingChunks.AddRange(slices);
                    segmentSliceRange[i] = new int[] { startChunk, slices.Count };
                }
                // Group similar lengths, retaining output order through chunk indices.
                var order = Enumerable.Range(0, pendingChunks.Count)
                    .OrderBy(idx => pendingChunks[idx].Length).ThenBy(idx => idx).ToList();
                var decodedChunks = new string[pendingChunks.Count];
                Trace.WriteLine("Translation requested=" + segments.Count + " unique_pending=" + segmentSliceRange.Count);
                using (var nativeCancel = new NativeCancellation(cancel))
                for (int start = 0; start < order.Count; )
                {
                    cancel.ThrowIfCancellationRequested();
                    int count = 1, shortest = pendingChunks[order[start]].Length;
                    while (count < MaxBatchChunk && start + count < order.Count &&
                        pendingChunks[order[start + count]].Length <= shortest * 2 + 8) count++;
                    int stride = pendingChunks[order[start + count - 1]].Length;
                    var flatInputs = new long[count * stride];
                    var inLengths = new int[count];
                    for (int b = 0; b < count; b++)
                    {
                        long[] sequence = pendingChunks[order[start + b]];
                        inLengths[b] = sequence.Length;
                        for (int j = 0; j < stride; j++)
                            flatInputs[b * stride + j] = j < sequence.Length ? sequence[j] : PadTokenId;
                    }
                    var outTokens = new int[count * MaxDecodeTokens];
                    var outLengths = new int[count];
                    int rc = OpusTranslateBatchCancelable(handle, flatInputs, inLengths, count, stride,
                        PadTokenId, EosTokenId, MaxDecodeTokens, outTokens, outLengths, nativeCancel.Flag);
                    cancel.ThrowIfCancellationRequested();
                    if (rc == -10) throw new OperationCanceledException(cancel);
                    if (rc != 0) throw new InvalidOperationException("离线翻译推理失败（" + rc + "）。");
                    for (int b = 0; b < count; b++)
                        decodedChunks[order[start + b]] = DecodeSlice(outTokens, b * MaxDecodeTokens, outLengths[b]);
                    cancel.ThrowIfCancellationRequested();
                    start += count;
                }
                foreach (KeyValuePair<int, int[]> entry in segmentSliceRange)
                {
                    int index = entry.Key;
                    int chunkStart = entry.Value[0];
                    int chunkCount = entry.Value[1];
                    string combined;
                    if (chunkCount == 1)
                    {
                        combined = decodedChunks[chunkStart];
                    }
                    else
                    {
                        var sb = new StringBuilder();
                        for (int k = 0; k < chunkCount; k++) sb.Append(decodedChunks[chunkStart + k]);
                        combined = sb.ToString();
                    }
                    if (addedPeriod[index]) combined = combined.TrimEnd('.', '。', ' ', '\t');
                    results[index] = TermMasker.Restore(CleanChineseOutput(combined), terms[index]);
                    Remember(segments[index], results[index]);
                }
                for (int i = 0; i < aliases.Length; i++) if (aliases[i] >= 0) results[i] = results[aliases[i]];
                return results;
            }
            private long[] Encode(string text)
            {
                string trimmed = text.Trim();
                string normalized;
                try { normalized = trimmed.Normalize(NormalizationForm.FormKC); }
                catch (ArgumentException) { normalized = trimmed; }
                if (normalized.Length == 0) return new long[] { EosTokenId };
                normalized = Regex.Replace(normalized, @"\s+", " ", RegexOptions.None, TimeSpan.FromMilliseconds(250));
                string norm = "\u2581" + normalized.Replace(' ', '\u2581');
                int n = norm.Length;

                var bestScore = new float[n + 1];
                var bestPrev = new int[n + 1];
                var bestId = new int[n + 1];
                bestScore[0] = 0f;
                for (int i = 1; i <= n; i++) bestScore[i] = -1e30f;

                for (int i = 0; i < n; i++)
                {
                    if (bestScore[i] <= -1e29f) continue;
                    int limit = Math.Min(n, i + maxPieceLength);
                    for (int j = i + 1; j <= limit; j++)
                    {
                        string sub = norm.Substring(i, j - i);
                        VocabEntry entry;
                        bool found = vocab.TryGetValue(sub, out entry);
                        if (found && entry.HasScore)
                        {
                            float candidate = bestScore[i] + entry.Score;
                            if (candidate > bestScore[j])
                            {
                                bestScore[j] = candidate;
                                bestPrev[j] = i;
                                bestId[j] = entry.Id;
                            }
                        }
                        else if (j == i + 1 && bestScore[j] <= -1e29f)
                        {
                            bestScore[j] = bestScore[i] - 20f;
                            bestPrev[j] = i;
                            bestId[j] = found ? entry.Id : UnkTokenId;
                        }
                    }
                }

                var reversedIds = new List<int>();
                int cur = n;
                while (cur > 0)
                {
                    reversedIds.Add(bestId[cur]);
                    cur = bestPrev[cur];
                }

                var ids = new long[reversedIds.Count + 1];
                for (int i = 0; i < reversedIds.Count; i++)
                    ids[i] = reversedIds[reversedIds.Count - 1 - i];
                ids[reversedIds.Count] = EosTokenId;
                return ids;
            }

            private string DecodeSlice(int[] tokens, int offset, int count)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < count; i++)
                {
                    int id = tokens[offset + i];
                    if (id == EosTokenId || id == PadTokenId) continue;
                    string piece = (uint)id < (uint)idToPiece.Length ? idToPiece[id] : null;
                    if (piece != null && piece != "<unk>" && piece != "<s>" && piece != "</s>" && piece != "<pad>")
                        sb.Append(piece);
                }
                return sb.ToString().Replace('\u2581', ' ').Trim();
            }

            private static void LoadVocabulary(
                string vocabPath,
                string spmPath,
                out Dictionary<string, VocabEntry> vocabMap,
                out string[] reverseArray,
                out int maxLen)
            {
                vocabMap = new Dictionary<string, VocabEntry>(65024, StringComparer.Ordinal);
                int maxId = ParseVocabJsonFast(File.ReadAllText(vocabPath, Encoding.UTF8), vocabMap);
                if (vocabMap.Count == 0) throw new InvalidDataException("离线翻译词表为空：" + vocabPath);

                int tableLen = maxId >= 0 && maxId <= 2000000 ? maxId + 1 : 0;
                reverseArray = new string[tableLen];
                foreach (KeyValuePair<string, VocabEntry> kv in vocabMap)
                {
                    int id = kv.Value.Id;
                    if ((uint)id < (uint)reverseArray.Length) reverseArray[id] = kv.Key;
                }

                byte[] buf = File.ReadAllBytes(spmPath);
                maxLen = 16;
                int pos = 0;
                while (pos < buf.Length)
                {
                    ulong tag = ReadVarint(buf, ref pos);
                    int fieldNum = (int)(tag >> 3);
                    int wireType = (int)(tag & 7);
                    if (wireType == 2)
                    {
                        ulong rawLen = ReadVarint(buf, ref pos);
                        if (rawLen > (ulong)(buf.Length - pos)) break;
                        int len = (int)rawLen;
                        int end = pos + len;
                        if (fieldNum == 1)
                        {
                            int spos = pos;
                            string piece = "";
                            float score = 0f;
                            int ptype = 1;
                            while (spos < end)
                            {
                                ulong stag = ReadVarint(buf, ref spos);
                                int sfn = (int)(stag >> 3);
                                int swt = (int)(stag & 7);
                                if (swt == 2)
                                {
                                    ulong rawSLen = ReadVarint(buf, ref spos);
                                    if (rawSLen > (ulong)(end - spos)) { spos = end; break; }
                                    int slen = (int)rawSLen;
                                    if (sfn == 1) piece = Encoding.UTF8.GetString(buf, spos, slen);
                                    spos += slen;
                                }
                                else if (swt == 5)
                                {
                                    if (spos + 4 > end) break;
                                    if (sfn == 2) score = BitConverter.ToSingle(buf, spos);
                                    spos += 4;
                                }
                                else if (swt == 0)
                                {
                                    ulong val = ReadVarint(buf, ref spos);
                                    if (sfn == 3) ptype = (int)val;
                                }
                                else if (swt == 1)
                                {
                                    if (spos + 8 > end) break;
                                    spos += 8;
                                }
                                else
                                {
                                    break;
                                }
                            }
                            if (ptype == 1 && piece.Length > 0)
                            {
                                VocabEntry entry;
                                if (vocabMap.TryGetValue(piece, out entry))
                                {
                                    entry.Score = score;
                                    entry.HasScore = true;
                                    vocabMap[piece] = entry;
                                    if (piece.Length > maxLen) maxLen = piece.Length;
                                }
                            }
                        }
                        pos = end;
                    }
                    else if (wireType == 0)
                    {
                        ReadVarint(buf, ref pos);
                    }
                    else if (wireType == 5)
                    {
                        if (pos + 4 > buf.Length) break;
                        pos += 4;
                    }
                    else if (wireType == 1)
                    {
                        if (pos + 8 > buf.Length) break;
                        pos += 8;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            // Direct single-pass scanner for flat {"piece": id} vocab.json (~10ms vs 350ms for JavaScriptSerializer).
            private static int ParseVocabJsonFast(string json, Dictionary<string, VocabEntry> vocabMap)
            {
                int maxId = -1;
                int i = 0;
                int n = json.Length;
                var sb = new StringBuilder(32);
                while (i < n)
                {
                    while (i < n && json[i] != '"') i++;
                    if (i >= n) break;
                    i++; // skip opening quote
                    sb.Clear();
                    while (i < n)
                    {
                        char c = json[i++];
                        if (c == '"') break;
                        if (c == '\\' && i < n)
                        {
                            char esc = json[i++];
                            switch (esc)
                            {
                                case '"': sb.Append('"'); break;
                                case '\\': sb.Append('\\'); break;
                                case '/': sb.Append('/'); break;
                                case 'b': sb.Append('\b'); break;
                                case 'f': sb.Append('\f'); break;
                                case 'n': sb.Append('\n'); break;
                                case 'r': sb.Append('\r'); break;
                                case 't': sb.Append('\t'); break;
                                case 'u':
                                    if (i + 4 <= n)
                                    {
                                        int code;
                                        if (int.TryParse(json.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                                            sb.Append((char)code);
                                        i += 4;
                                    }
                                    break;
                                default: sb.Append(esc); break;
                            }
                        }
                        else
                        {
                            sb.Append(c);
                        }
                    }
                    string key = sb.ToString();
                    while (i < n && (json[i] == ':' || char.IsWhiteSpace(json[i]))) i++;
                    int numStart = i;
                    while (i < n && ((json[i] >= '0' && json[i] <= '9') || json[i] == '-')) i++;
                    if (i > numStart)
                    {
                        int id;
                        if (int.TryParse(json.Substring(numStart, i - numStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                        {
                            VocabEntry entry;
                            vocabMap.TryGetValue(key, out entry);
                            entry.Id = id;
                            vocabMap[key] = entry;
                            if (id > maxId && id <= 2000000) maxId = id;
                        }
                    }
                }
                return maxId;
            }

            private static ulong ReadVarint(byte[] buf, ref int pos)
            {
                ulong result = 0;
                int shift = 0;
                while (pos < buf.Length && shift < 64)
                {
                    byte b = buf[pos++];
                    result |= (ulong)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0) break;
                    shift += 7;
                }
                return result;
            }
        }
    }
}
