using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class MemoryOptimizationSmoke
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string moduleName);

    private static int checks;

    private static void Check(bool ok, string message)
    {
        checks++;
        if (!ok) throw new Exception("Check #" + checks + " failed: " + message);
    }

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Application.EnableVisualStyles();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);

        try
        {
            string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AskAnywhere.exe");
            Assembly app = Assembly.LoadFrom(exePath);

            Type workerClientType = app.GetType("AskEverywhere.InferenceWorkerClient", true);
            Type localOcrType = app.GetType("AskEverywhere.LocalOcr", true);
            Type ocrEngineType = app.GetType("AskEverywhere.OcrEngine", true);
            Type translatorType = app.GetType("AskEverywhere.LocalTranslator", true);
            Type fbType = app.GetType("AskEverywhere.FrameBuffer", true);
            Type selType = app.GetType("AskEverywhere.SelectionForm", true);

            FieldInfo enabledField = workerClientType.GetField("Enabled", Any);
            PropertyInfo runningProp = workerClientType.GetProperty("IsRunning", Any);
            PropertyInfo workerTrLoadedProp = workerClientType.GetProperty("IsTranslatorLoaded", Any);
            MethodInfo workerTrimMethod = workerClientType.GetMethod("TrimIfIdle", Any);
            MethodInfo workerShutdownMethod = workerClientType.GetMethod("Shutdown", Any);

            // Ensure parent never loads native inference DLLs in worker mode
            Check(GetModuleHandle("rapidocrlite.dll") == IntPtr.Zero, "rapidocrlite.dll already loaded in parent");
            Check(GetModuleHandle("onnxruntime.dll") == IntPtr.Zero, "onnxruntime.dll already loaded in parent");
            Check(GetModuleHandle("opustranslate.dll") == IntPtr.Zero, "opustranslate.dll already loaded in parent");

            // 1. Worker Isolation Mode: OCR + Translation + Cancel + TrimIfIdle
            enabledField.SetValue(null, true);
            try
            {
                using (var textImg = new Bitmap(620, 140, PixelFormat.Format32bppArgb))
                using (Graphics g = Graphics.FromImage(textImg))
                using (var font = new Font("Arial", 32, FontStyle.Bold))
                {
                    g.Clear(Color.White);
                    g.DrawString("WORKER OCR 789", font, Brushes.Black, 16, 36);
                    var ocrTask = (Task)localOcrType.GetMethod("ReadAsync", Any).Invoke(null, new object[] { textImg });
                    ocrTask.GetAwaiter().GetResult();
                    object ocrRead = ocrTask.GetType().GetProperty("Result").GetValue(ocrTask, null);
                    string ocrText = (string)ocrRead.GetType().GetField("Text").GetValue(ocrRead);
                    Check(ocrText != null && ocrText.Contains("789"), "worker OCR failed to recognize 789: " + ocrText);
                    Check((bool)runningProp.GetValue(null, null), "worker process not running after OCR");
                    Check(GetModuleHandle("rapidocrlite.dll") == IntPtr.Zero, "parent unexpectedly loaded rapidocrlite.dll in worker mode");
                }

                using (var blankImg = new Bitmap(280, 100, PixelFormat.Format32bppArgb))
                using (Graphics g = Graphics.FromImage(blankImg))
                {
                    g.Clear(Color.White);
                    var ocrTask = (Task)localOcrType.GetMethod("ReadAsync", Any).Invoke(null, new object[] { blankImg });
                    ocrTask.GetAwaiter().GetResult();
                    object ocrRead = ocrTask.GetType().GetProperty("Result").GetValue(ocrTask, null);
                    string ocrText = (string)ocrRead.GetType().GetField("Text").GetValue(ocrRead);
                    Check(string.IsNullOrWhiteSpace(ocrText), "worker blank OCR non-empty: " + ocrText);
                    Check(ocrEngineType.GetField("engine", Any).GetValue(null) == null, "Tesseract loaded on blank worker OCR");
                }

                // Translation through worker
                object trRes = translatorType.GetMethod("Translate", Any).Invoke(null, new object[] {
                    "The worker process handles offline translation cleanly.", CancellationToken.None
                });
                string trText = (string)trRes.GetType().GetProperty("Text").GetValue(trRes, null);
                Check(!string.IsNullOrWhiteSpace(trText), "worker translation returned empty text");
                Check((bool)workerTrLoadedProp.GetValue(null, null), "InferenceWorkerClient.IsTranslatorLoaded was false");
                Check((bool)translatorType.GetProperty("IsLoaded", Any).GetValue(null, null), "LocalTranslator.IsLoaded was false in worker mode");
                Check(translatorType.GetField("engine", Any).GetValue(null) == null, "parent created in-process translator engine while worker enabled");
                Check(GetModuleHandle("onnxruntime.dll") == IntPtr.Zero, "parent loaded onnxruntime.dll in worker mode");
                Check(GetModuleHandle("opustranslate.dll") == IntPtr.Zero, "parent loaded opustranslate.dll in worker mode");

                // In-flight cancellation across named pipe
                using (var cts = new CancellationTokenSource())
                {
                    var longBatch = new List<string>();
                    for (int i = 0; i < 6; i++)
                        longBatch.Add("Unique cancellation check paragraph " + Guid.NewGuid().ToString("N") +
                            ": Detailed verification of cross-process cancellation during transformer decoding across multiple steps.");
                    string joined = string.Join("\n", longBatch);
                    var slowTask = (Task)translatorType.GetMethod("TranslateAsync", Any).Invoke(null, new object[] { joined, cts.Token });
                    Thread.Sleep(25);
                    cts.Cancel();
                    bool canceled = false;
                    try { slowTask.GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { canceled = true; }
                    Check(canceled, "worker translation did not honor CancellationToken");
                }

                // Idle trim shuts worker process down completely
                bool trimmedEarly = (bool)workerTrimMethod.Invoke(null, new object[] { Environment.TickCount, 90000 });
                Check(!trimmedEarly && (bool)runningProp.GetValue(null, null), "worker trimmed before idle period elapsed");

                bool trimmedNow = (bool)workerTrimMethod.Invoke(null, new object[] { unchecked(Environment.TickCount + 120000), 90000 });
                Check(trimmedNow, "worker TrimIfIdle did not stop idle worker");
                Check(!(bool)runningProp.GetValue(null, null), "worker still running after TrimIfIdle");
                Check(!(bool)translatorType.GetProperty("IsLoaded", Any).GetValue(null, null), "IsLoaded remained true after worker stopped");
            }
            finally
            {
                enabledField.SetValue(null, false);
                workerShutdownMethod.Invoke(null, null);
            }

            // 2. In-process Active-Batch Compaction + MaxBatchChunk = 8 + Compact Vocabulary
            FieldInfo chunkField = translatorType.GetField("MaxBatchChunk", Any);
            Check((int)chunkField.GetValue(null) == 8, "expected MaxBatchChunk == 8");
            translatorType.GetMethod("Prewarm", Any).Invoke(null, null);
            try
            {
                object eng = translatorType.GetField("engine", Any).GetValue(null);
                Check(eng != null, "in-process translator failed to prewarm");
                Type engType = eng.GetType();
                FieldInfo reverseField = engType.GetField("idToPiece", Any);
                Check(reverseField.FieldType == typeof(string[]), "idToPiece should be compact string[]");
                Check(engType.GetField("scores", Any) == null, "redundant scores dictionary should be removed");

                // Mix short & long sentences in a single chunk (<=8) to exercise active-batch row compaction
                string mixedInput =
                    "Open.\n" +
                    "This long technical paragraph tests that short sentences completing early inside the same decoding batch do not corrupt the row mapping of longer sentences.\n" +
                    "Save.\n" +
                    "Another detailed English sentence ensuring every output row keeps its exact position when active rows compact mid-loop.\n" +
                    "Close.\n" +
                    "Verify final segment.";
                object mixRes = translatorType.GetMethod("Translate", Any).Invoke(null, new object[] { mixedInput, CancellationToken.None });
                string mixText = (string)mixRes.GetType().GetProperty("Text").GetValue(mixRes, null);
                string[] lines = mixText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                Check(lines.Length == 6, "mixed compaction expected 6 translated lines, got " + lines.Length + ": " + mixText);
                Check(lines[1].Length > lines[0].Length && lines[3].Length > lines[2].Length,
                    "row alignment corrupted by active-batch compaction:\n" + mixText);
            }
            finally
            {
                translatorType.GetMethod("Release", Any).Invoke(null, null);
            }

            // 3. FrameBuffer ForceOpaqueAlpha / ReadPixel / CloneRegion & SelectionForm internal FrameBuffer ctor
            using (var rawBmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                BitmapData rawData = rawBmp.LockBits(new Rectangle(0, 0, 32, 32), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int packed = (0 << 24) | (12 << 16) | (34 << 8) | 56;
                    for (int y = 0; y < 32; y++)
                        for (int x = 0; x < 32; x++)
                            Marshal.WriteInt32(rawData.Scan0, y * rawData.Stride + x * 4, packed);
                }
                finally { rawBmp.UnlockBits(rawData); }
                var fb = (IDisposable)Activator.CreateInstance(fbType, new object[] { 32, 32 });
                try
                {
                    fbType.GetMethod("CopyPixels", Any).Invoke(fb, new object[] { rawBmp, PixelFormat.Format32bppArgb });
                    fbType.GetMethod("ForceOpaqueAlpha", Any).Invoke(fb, null);
                    Color inside = (Color)fbType.GetMethod("ReadPixel", Any).Invoke(fb, new object[] { 10, 10 });
                    Check(inside.A == 255 && inside.R == 12 && inside.G == 34 && inside.B == 56,
                        "ForceOpaqueAlpha/ReadPixel mismatch: " + inside);
                    Color outside = (Color)fbType.GetMethod("ReadPixel", Any).Invoke(fb, new object[] { -1, 0 });
                    Check(outside == Color.Empty, "out-of-bounds ReadPixel should be Color.Empty");
                    using (var region = (Bitmap)fbType.GetMethod("CloneRegion", Any).Invoke(fb, new object[] { new Rectangle(4, 4, 12, 12) }))
                    {
                        Check(region != null && region.Width == 12 && region.Height == 12 && region.GetPixel(0, 0).ToArgb() == inside.ToArgb(),
                            "CloneRegion pixel mismatch");
                    }
                }
                finally { fb.Dispose(); }
            }

            var selFb = Activator.CreateInstance(fbType, new object[] { 80, 60 });
            using (var selInitBmp = new Bitmap(80, 60, PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(selInitBmp))
            {
                g.Clear(Color.FromArgb(255, 64, 128, 192));
                fbType.GetMethod("CopyPixels", Any).Invoke(selFb, new object[] { selInitBmp, PixelFormat.Format32bppArgb });
            }
            ConstructorInfo internalSelCtor = selType.GetConstructor(Any, null,
                new[] { typeof(Rectangle), fbType, typeof(List<Rectangle>), typeof(Point), typeof(Rectangle) }, null);
            Check(internalSelCtor != null, "missing internal SelectionForm(FrameBuffer) constructor");
            using (var form = (Form)internalSelCtor.Invoke(new object[] {
                new Rectangle(0, 0, 80, 60), selFb, new List<Rectangle>(), new Point(20, 20), Rectangle.Empty
            }))
            {
                Check(selType.GetField("brightBitmap", Any).GetValue(form) != null, "SelectionForm.brightBitmap not initialized");
                Point snapOrigin;
                object[] snapArgs = { new Rectangle(10, 10, 30, 30), null };
                using (var snap = (Bitmap)selType.GetMethod("CopySnapshot", Any).Invoke(form, snapArgs))
                {
                    snapOrigin = (Point)snapArgs[1];
                    Check(snap != null && snap.Width == 30 && snapOrigin == new Point(10, 10), "CopySnapshot failed");
                }
                Color px = (Color)selType.GetMethod("SamplePixel", Any).Invoke(form, new object[] { new Point(15, 15) });
                Check(px.A == 255 && px.R == 64 && px.G == 128 && px.B == 192, "SelectionForm SamplePixel mismatch: " + px);
            }

            Console.WriteLine("memory_optimization_checks=" + checks + " ok");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL checks=" + checks + " type=" + ex.GetType().FullName + " msg=" + ex.Message);
            if (ex.InnerException != null)
                Console.WriteLine("INNER type=" + ex.InnerException.GetType().FullName + " msg=" + ex.InnerException.Message);
            Console.WriteLine(ex.StackTrace);
            return 1;
        }
    }
}
