using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tesseract;

namespace AskEverywhere
{
    internal sealed class OcrBlock
    {
        public Rectangle Bounds;
        public string Text;
    }

    internal sealed class OcrRead
    {
        public string Text;
        public List<OcrBlock> Blocks;
        public long ElapsedMs;
    }

    // One engine per process. Loading eng+chi_sim costs hundreds of milliseconds,
    // which used to be paid again on every single "extract text" click. The engine
    // is single threaded, so callers serialize on this gate.
    internal static class OcrEngine
    {
        private static readonly object gate = new object();
        private static TesseractEngine engine;
        private static int lastUsedAt;
        private static bool hasLastUsed;

        public static string DataPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tessdata"); }
        }

        public static T Use<T>(Func<TesseractEngine, T> work)
        {
            lock (gate)
            {
                if (engine == null)
                {
                    engine = new TesseractEngine(DataPath, "eng+chi_sim", EngineMode.Default);
                    engine.SetVariable("preserve_interword_spaces", true);
                }
                lastUsedAt = Environment.TickCount;
                hasLastUsed = true;
                try { return work(engine); }
                finally
                {
                    lastUsedAt = Environment.TickCount;
                    hasLastUsed = true;
                }
            }
        }

        public static void TrimIfIdle(int now, int idleMs)
        {
            TesseractEngine released = null;
            if (!Monitor.TryEnter(gate)) return;
            try
            {
                if (engine == null) return;
                if (idleMs > 0 && hasLastUsed && unchecked(now - lastUsedAt) < idleMs) return;
                released = engine;
                engine = null;
                hasLastUsed = false;
                lastUsedAt = 0;
            }
            finally { Monitor.Exit(gate); }
            if (released != null) released.Dispose();
        }

        public static void Release()
        {
            TesseractEngine released;
            lock (gate)
            {
                released = engine;
                engine = null;
                hasLastUsed = false;
                lastUsedAt = 0;
            }
            if (released != null) released.Dispose();
        }

        // Called once in the background at startup so the first click is warm.
        public static void Prewarm()
        {
            try { PaddleOcr.Prewarm(); }
            catch (Exception) { }
        }
    }

    internal static class LocalOcr
    {
        // The bitmap is duplicated on the calling thread and the copy is released
        // after the worker finishes, so the preview can keep painting and the form
        // can be disposed while recognition is still running.
        public static Task<OcrRead> ReadAsync(Bitmap image)
        {
            if (image == null) throw new ArgumentNullException("image");
            Bitmap copy = (Bitmap)image.Clone();
            return Task.Run(delegate
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    if (InferenceWorkerClient.Enabled)
                    {
                        try { return InferenceWorkerClient.ReadOcr(copy); }
                        catch (WorkerUnavailableException ex) { Trace.WriteLine("OCR worker fallback: " + ex.Message); }
                    }
                    string text;
                    List<OcrBlock> blocks;
                    bool handled;
                    if (PaddleOcr.TryReadWithStatus(copy, out text, out blocks, out handled) || handled)
                        return new OcrRead { Text = text, Blocks = blocks, ElapsedMs = watch.ElapsedMilliseconds };

                    byte[] png;
                    using (var data = new MemoryStream())
                    {
                        copy.Save(data, System.Drawing.Imaging.ImageFormat.Png);
                        png = data.ToArray();
                    }
                    blocks = new List<OcrBlock>();
                    text = OcrEngine.Use(delegate(TesseractEngine active)
                    {
                        using (var pix = Pix.LoadFromMemory(png))
                        using (var page = active.Process(pix))
                            return ReadTesseract(page, blocks);
                    });
                    watch.Stop();
                    return new OcrRead { Text = text, Blocks = blocks, ElapsedMs = watch.ElapsedMilliseconds };
                }
                finally { copy.Dispose(); }
            });
        }

        private static string ReadTesseract(Page page, List<OcrBlock> blocks)
        {
            using (ResultIterator lineIter = page.GetIterator())
            {
                lineIter.Begin();
                do
                {
                    string lineText = lineIter.GetText(PageIteratorLevel.TextLine);
                    Rect lineBounds;
                    if (!string.IsNullOrWhiteSpace(lineText) &&
                        lineIter.TryGetBoundingBox(PageIteratorLevel.TextLine, out lineBounds) &&
                        lineBounds.Width >= 4 && lineBounds.Height >= 4)
                    {
                        blocks.Add(new OcrBlock {
                            Bounds = new Rectangle(lineBounds.X1, lineBounds.Y1, lineBounds.Width, lineBounds.Height),
                            Text = lineText.Trim()
                        });
                    }
                } while (lineIter.Next(PageIteratorLevel.TextLine));
            }
            string raw = page.GetText().TrimEnd('\r', '\n', '\f');
            if (raw.Length == 0) return raw;
            var output = new StringBuilder(raw.Length);
            int offset = 0;
            bool previousHan = false;
            Rect previous = new Rect();
            using (ResultIterator iterator = page.GetIterator())
            {
                iterator.Begin();
                do
                {
                    string symbol = iterator.GetText(PageIteratorLevel.Symbol);
                    if (string.IsNullOrEmpty(symbol)) continue;
                    int start = offset;
                    while (start < raw.Length && char.IsWhiteSpace(raw[start])) start++;
                    if (symbol.Length > raw.Length - start ||
                        string.CompareOrdinal(raw, start, symbol, 0, symbol.Length) != 0) return raw;

                    Rect bounds;
                    bool han = iterator.TryGetBoundingBox(PageIteratorLevel.Symbol, out bounds) &&
                        symbol.Length == 1 && IsHan(symbol[0]);
                    // Tesseract adds a space at its word boundaries, including within Chinese
                    // sentences. Keep the separator when the screenshot has a visible gap.
                    bool joined = previousHan && han && start == offset + 1 && raw[offset] == ' ' &&
                        !iterator.IsAtBeginningOf(PageIteratorLevel.TextLine) &&
                        bounds.X1 > previous.X1 && bounds.Y1 < previous.Y2 && bounds.Y2 > previous.Y1 &&
                        Math.Min(bounds.Width, previous.Width) >= 8 &&
                        bounds.X1 - previous.X2 <= Math.Min(bounds.Width, previous.Width) / 6;
                    if (!joined) output.Append(raw, offset, start - offset);
                    output.Append(symbol);
                    offset = start + symbol.Length;
                    previousHan = han;
                    previous = bounds;
                } while (iterator.Next(PageIteratorLevel.Symbol));
            }
            return offset == raw.Length ? output.ToString() : raw;
        }

        private static bool IsHan(char c)
        {
            return (c >= '\u3400' && c <= '\u4dbf') || (c >= '\u4e00' && c <= '\u9fff') ||
                (c >= '\uf900' && c <= '\ufaff');
        }
    }
}
