using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace AskEverywhere
{
    internal static class PaddleOcr
    {
        private const string Library = "rapidocrlite.dll";
        private const int MaxImageSide = 3200;
        private static readonly object gate = new object();
        private static readonly Encoding pathEncoding = Encoding.GetEncoding(Encoding.Default.CodePage,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        private static EngineHandle engine;
        private static bool initialized;
        // Environment.TickCount keeps this compatible with every reference set the
        // build script can find; the signed difference survives the 24.9 day wrap.
        private static int lastUsedAt;
        private static bool hasLastUsed;

        public static void Prewarm()
        {
            lock (gate)
            {
                EnsureEngine();
                if (engine != null && !engine.IsInvalid)
                {
                    lastUsedAt = Environment.TickCount;
                    hasLastUsed = true;
                }
            }
        }

        // Releases the detector and recognizer sessions after an idle period.
        // rpocr_destroy hands roughly 30 MB of weights and arena back to the OS;
        // the next TryRead rebuilds the engine in about 150 ms.
        public static void TrimIfIdle(int now, int idleMs)
        {
            EngineHandle released = null;
            if (!Monitor.TryEnter(gate)) return;
            try
            {
                if (engine == null || engine.IsInvalid) return;
                if (idleMs > 0 && hasLastUsed && unchecked(now - lastUsedAt) < idleMs) return;
                released = engine;
                engine = null;
                initialized = false;
                hasLastUsed = false;
                lastUsedAt = 0;
            }
            finally { Monitor.Exit(gate); }
            if (released != null) released.Dispose();
        }

        public static void Release()
        {
            EngineHandle released;
            lock (gate)
            {
                released = engine;
                engine = null;
                initialized = false;
                hasLastUsed = false;
                lastUsedAt = 0;
            }
            if (released != null) released.Dispose();
        }

        public static bool TryRead(Bitmap image, out string text)
        {
            List<OcrBlock> unused;
            return TryRead(image, out text, out unused);
        }

        public static bool TryRead(Bitmap image, out string text, out List<OcrBlock> blocks)
        {
            bool handled;
            return TryReadWithStatus(image, out text, out blocks, out handled);
        }

        public static bool TryReadWithStatus(Bitmap image, out string text, out List<OcrBlock> blocks, out bool handled)
        {
            text = "";
            blocks = new List<OcrBlock>();
            handled = false;
            if (image == null) return false;
            if (image.Width <= 0 || image.Height <= 0)
            {
                handled = true;
                return false;
            }
            lock (gate)
            {
                EnsureEngine();
                if (engine == null) return false;
                lastUsedAt = Environment.TickCount;
                hasLastUsed = true;

                double scale;
                int offsetX, offsetY;
                using (Bitmap input = PrepareImage(image, out scale, out offsetX, out offsetY))
                {
                    bool ok = TryRecognize(input, image.Size, scale, offsetX, offsetY, out text, out blocks, out handled);
                    lastUsedAt = Environment.TickCount;
                    hasLastUsed = true;
                    return ok;
                }
            }
        }

        private static void EnsureEngine()
        {
            if (initialized) return;
            initialized = true;
            try { engine = CreateEngine(); }
            catch (DllNotFoundException ex) { Trace.WriteLine(ex.Message); }
            catch (BadImageFormatException ex) { Trace.WriteLine(ex.Message); }
            catch (EntryPointNotFoundException ex) { Trace.WriteLine(ex.Message); }
        }

        private static unsafe EngineHandle CreateEngine()
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string models = Path.Combine(root, "paddleocr");
            string det = Path.Combine(models, "PP-OCRv6_det_small.onnx");
            string rec = Path.Combine(models, "PP-OCRv6_rec_small.onnx");
            string dict = Path.Combine(models, "PP-OCRv6_small_dict.txt");
            if (!Environment.Is64BitProcess || !File.Exists(Path.Combine(root, Library)) ||
                !File.Exists(det) || !File.Exists(rec) || !File.Exists(dict)) return null;

            var options = new NativeOptions();
            rpocr_options_init_ex(ref options, (UIntPtr)Marshal.SizeOf(typeof(NativeOptions)));
            options.Backend = 0; // CPU
            options.DetLimitSideLen = 192;
            options.DetLimitType = 1; // Upscale a short side to the limit.
            options.DetUseDilation = 1;
            options.ModelType = 1; // PP-OCR models
            options.UseCls = 0;
            for (int i = 0; i < 3; i++)
            {
                options.DetMean[i] = options.DetStd[i] = .5f;
                options.RecMean[i] = options.RecStd[i] = .5f;
            }

            byte[] detPath = NativePath(det), recPath = NativePath(rec), dictPath = NativePath(dict);
            if (detPath == null || recPath == null || dictPath == null) return null;
            IntPtr handle = rpocr_create(detPath, recPath, dictPath, ref options);
            if (handle != IntPtr.Zero) return new EngineHandle(handle);
            Trace.WriteLine("Paddle OCR: " + ReadUtf8(rpocr_last_error()));
            return null;
        }

        private static Bitmap PrepareImage(Bitmap image, out double scale, out int offsetX, out int offsetY)
        {
            scale = Math.Min(1.0, MaxImageSide / (double)Math.Max(image.Width, image.Height));
            int width = Math.Max(1, (int)Math.Round(image.Width * scale));
            int height = Math.Max(1, (int)Math.Round(image.Height * scale));
            // Bound the detector's upscale for selections like a single long code line.
            int paddedWidth = Math.Max(width, (height + 7) / 8);
            int paddedHeight = Math.Max(height, (width + 7) / 8);
            offsetX = (paddedWidth - width) / 2;
            offsetY = (paddedHeight - height) / 2;
            var input = new Bitmap(paddedWidth, paddedHeight, PixelFormat.Format24bppRgb);
            try
            {
                using (Graphics graphics = Graphics.FromImage(input))
                {
                    graphics.Clear(image.GetPixel(0, 0));
                    graphics.CompositingMode = CompositingMode.SourceCopy;
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.DrawImage(image, new Rectangle(offsetX, offsetY, width, height),
                        new Rectangle(Point.Empty, image.Size), GraphicsUnit.Pixel);
                }
                return input;
            }
            catch { input.Dispose(); throw; }
        }

        private static unsafe bool TryRecognize(
            Bitmap input,
            Size originalSize,
            double scale,
            int offsetX,
            int offsetY,
            out string text,
            out List<OcrBlock> blocks,
            out bool handled)
        {
            text = "";
            blocks = new List<OcrBlock>();
            handled = false;
            byte[] pixels = ReadRgb(input);
            var result = new NativeResult();
            try
            {
                int status;
                fixed (byte* rgb = pixels)
                {
                    var image = new NativeImage { Width = input.Width, Height = input.Height, Rgb = new IntPtr(rgb) };
                    status = rpocr_run_ex(engine, ref image, 3, ref result); // Detect and recognize.
                }
                if (status != 0)
                {
                    Trace.WriteLine("Paddle OCR: " + ReadUtf8(rpocr_last_error()));
                    return false;
                }

                var lines = new List<OcrLineSpacing>();
                var lineBoxes = new List<Rectangle>();
                int size = Marshal.SizeOf(typeof(NativeBox));
                ulong rawCount = result.Count.ToUInt64();
                if (rawCount > 0 && result.Items == IntPtr.Zero) return false;
                int count = checked((int)rawCount);
                handled = true;
                double invScale = scale > 0 ? 1.0 / scale : 1.0;
                Rectangle imageBounds = new Rectangle(Point.Empty, originalSize);
                for (int i = 0; i < count; i++)
                {
                    var line = (NativeBox)Marshal.PtrToStructure(IntPtr.Add(result.Items, i * size), typeof(NativeBox));
                    if (line.Confidence < .5f) continue;
                    string value = ReadUtf8(line.Text);
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    lines.Add(new OcrLineSpacing(value, new Rectangle(line.X, line.Y, line.Width, line.Height),
                        ReadCenters(ref result, i, line, value.Length), pixels, input.Size));

                    int bx = (int)Math.Round((line.X - offsetX) * invScale);
                    int by = (int)Math.Round((line.Y - offsetY) * invScale);
                    int bw = Math.Max(4, (int)Math.Round(line.Width * invScale));
                    int bh = Math.Max(4, (int)Math.Round(line.Height * invScale));
                    Rectangle box = Rectangle.Intersect(new Rectangle(bx, by, bw, bh), imageBounds);
                    lineBoxes.Add(box);
                }
                var output = new StringBuilder();
                for (int i = 0; i < lines.Count; i++)
                {
                    string formatted = lines[i].Format(lines);
                    if (output.Length != 0) output.Append('\n');
                    output.Append(formatted);
                    Rectangle box = lineBoxes[i];
                    if (box.Width >= 4 && box.Height >= 4)
                    {
                        string trimmed = formatted.Trim();
                        if (trimmed.Length > 0) blocks.Add(new OcrBlock { Bounds = box, Text = trimmed });
                    }
                }
                text = output.ToString();
                return text.Length != 0;
            }
            finally { rpocr_result_free(ref result); }
        }

        private static float[] ReadCenters(ref NativeResult result, int index, NativeBox line, int count)
        {
            float left = (line.TopLeft.X + line.BottomLeft.X) / 2;
            float right = (line.TopRight.X + line.BottomRight.X) / 2;
            if (right <= left || Math.Abs(line.TopRight.Y - line.TopLeft.Y) > line.Height / 5f ||
                Math.Abs(line.BottomLeft.X - line.TopLeft.X) > line.Height / 5f) return null;
            NativeChars chars;
            if (rpocr_result_chars(ref result, (UIntPtr)(uint)index, out chars) != 0 ||
                chars.Count.ToUInt64() != (ulong)count || chars.RecSteps <= 0 ||
                chars.CropWidth <= 0 || chars.CropHeight <= 0 || !(chars.MaxAspect > 0) || chars.Columns == IntPtr.Zero) return null;

            double step = chars.CropHeight * chars.MaxAspect / chars.RecSteps * (right - left) / chars.CropWidth;
            var positions = new float[count];
            for (int i = 0; i < count; i++)
                positions[i] = left + (float)((Marshal.ReadInt32(chars.Columns, i * sizeof(int)) + .5) * step);
            return positions;
        }

        private static byte[] ReadRgb(Bitmap bitmap)
        {
            int rowBytes = bitmap.Width * 3;
            var pixels = new byte[rowBytes * bitmap.Height];
            BitmapData data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                for (int y = 0; y < bitmap.Height; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * rowBytes, rowBytes);
            }
            finally { bitmap.UnlockBits(data); }
            for (int i = 0; i < pixels.Length; i += 3)
            {
                byte blue = pixels[i];
                pixels[i] = pixels[i + 2];
                pixels[i + 2] = blue;
            }
            return pixels;
        }

        private static byte[] NativePath(string path)
        {
            // The SDK opens narrow Windows paths with the active ANSI code page.
            try { return pathEncoding.GetBytes(path + "\0"); }
            catch (EncoderFallbackException)
            {
                var shortPath = new StringBuilder(260);
                uint length = GetShortPathName(path, shortPath, (uint)shortPath.Capacity);
                if (length >= shortPath.Capacity)
                {
                    shortPath = new StringBuilder((int)length + 1);
                    length = GetShortPathName(path, shortPath, (uint)shortPath.Capacity);
                }
                if (length == 0 || length >= shortPath.Capacity) return null;
                try { return pathEncoding.GetBytes(shortPath.ToString() + "\0"); }
                catch (EncoderFallbackException) { return null; }
            }
        }

        private static string ReadUtf8(IntPtr address)
        {
            if (address == IntPtr.Zero) return "";
            int size = 0;
            while (Marshal.ReadByte(address, size) != 0) size++;
            var bytes = new byte[size];
            Marshal.Copy(address, bytes, 0, size);
            return Encoding.UTF8.GetString(bytes);
        }

        private sealed class EngineHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public EngineHandle(IntPtr value) : base(true) { SetHandle(value); }
            protected override bool ReleaseHandle()
            {
                rpocr_destroy(handle);
                return true;
            }
        }

        // Struct layouts follow the pinned SDK header.
        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct NativeOptions
        {
            public int StructSize, Backend;
            public float DetThreshold, DetBoxThreshold, DetUnclipRatio;
            public int DetLimitSideLen, RecHeight, RecMaxWidth, RecBatchSize, RecBatchWidthBucket, RecParallelism,
                HybridGraphParallelism, DetBatchSize, BatchPreprocessParallelism, ImageBatchParallelism, DetLimitType;
            public fixed float DetMean[3], DetStd[3], RecMean[3], RecStd[3];
            public int DetUseDilation, DetMaxCandidates, VulkanDeviceIndex, RecFastMode, ModelType, UseCls;
            public float ClsThreshold;
            public int ClsBatchSize, ClsHeight, ClsWidth, ClsCropLongLines;
            public IntPtr ClsModel;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeImage
        {
            public int Width, Height;
            public IntPtr Rgb;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeBox
        {
            public IntPtr Text;
            public float Confidence;
            public int X, Y, Width, Height;
            public PointF TopLeft, TopRight, BottomRight, BottomLeft;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeResult
        {
            public IntPtr Items;
            public UIntPtr Count;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeChars
        {
            public int RecSteps, CropWidth, CropHeight;
            public double MaxAspect;
            public UIntPtr Count;
            public IntPtr Columns, Probabilities;
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern void rpocr_options_init_ex(ref NativeOptions options, UIntPtr size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern IntPtr rpocr_create(byte[] detector, byte[] recognizer, byte[] dictionary, ref NativeOptions options);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern void rpocr_destroy(IntPtr engine);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern int rpocr_run_ex(EngineHandle engine, ref NativeImage image, int tasks, ref NativeResult result);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern void rpocr_result_free(ref NativeResult result);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern int rpocr_result_chars(ref NativeResult result, UIntPtr index, out NativeChars chars);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern IntPtr rpocr_last_error();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetShortPathName(string path, StringBuilder shortPath, uint capacity);
    }
}
