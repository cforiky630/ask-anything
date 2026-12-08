using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class AuditFixRegressionSmoke
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static int checks;

    private static void Check(bool ok, string message)
    {
        checks++;
        if (!ok) throw new Exception("Check #" + checks + " failed: " + message);
    }

    private static void Pump(int ms)
    {
        var watch = Stopwatch.StartNew();
        do { Application.DoEvents(); Thread.Sleep(10); } while (watch.ElapsedMilliseconds < ms);
    }

    private static ushort ReadPeMachine(string exePath)
    {
        using (FileStream fs = File.OpenRead(exePath))
        using (var reader = new BinaryReader(fs))
        {
            fs.Position = 0x3C;
            int peOffset = reader.ReadInt32();
            fs.Position = peOffset;
            uint signature = reader.ReadUInt32();
            if (signature != 0x00004550u) throw new InvalidDataException("Missing PE signature.");
            return reader.ReadUInt16();
        }
    }

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Application.EnableVisualStyles();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);

        string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AskAnywhere.exe");
        try
        {
        Assembly app = Assembly.LoadFrom(exePath);

        // 1. x64 PE target + .NET Framework 4.8 TargetFrameworkAttribute
        ushort machine = ReadPeMachine(exePath);
        Check(machine == 0x8664, "expected AMD64 PE (0x8664), got 0x" + machine.ToString("X4"));
        var tfm = (TargetFrameworkAttribute)Attribute.GetCustomAttribute(app, typeof(TargetFrameworkAttribute));
        Check(tfm != null && tfm.FrameworkName == ".NETFramework,Version=v4.8",
            "unexpected TargetFramework: " + (tfm == null ? "null" : tfm.FrameworkName));

        // 2 & 3. VisualBlockDetector and blank LocalOcr must leave Tesseract (OcrEngine.engine) unloaded
        Type ocrEngineType = app.GetType("AskEverywhere.OcrEngine", true);
        Type localOcrType = app.GetType("AskEverywhere.LocalOcr", true);
        Type blockType = app.GetType("AskEverywhere.VisualBlockDetector", true);
        ocrEngineType.GetMethod("Release", Any).Invoke(null, null);
        FieldInfo tessField = ocrEngineType.GetField("engine", Any);
        Check(tessField.GetValue(null) == null, "OcrEngine.Release did not clear engine");

        using (var blockImg = new Bitmap(800, 360, PixelFormat.Format32bppArgb))
        using (Graphics g = Graphics.FromImage(blockImg))
        {
            g.Clear(Color.FromArgb(236, 238, 242));
            g.FillRectangle(Brushes.White, 24, 24, 740, 130);
            g.FillRectangle(Brushes.White, 24, 190, 740, 130);
            using (var font = new Font("Arial", 26, FontStyle.Bold))
            {
                g.DrawString("FIRST VISUAL BLOCK", font, Brushes.Black, 40, 48);
                g.DrawString("SECOND VISUAL BLOCK", font, Brushes.Black, 40, 214);
            }
            var detected = (List<Rectangle>)blockType.GetMethod("Capture", Any).Invoke(null, new object[] { blockImg, Point.Empty });
            Check(detected != null && detected.Count >= 2, "VisualBlockDetector returned too few regions");
            Check(tessField.GetValue(null) == null, "VisualBlockDetector unexpectedly loaded Tesseract");
        }

        using (var blank = new Bitmap(300, 120, PixelFormat.Format32bppArgb))
        using (Graphics g = Graphics.FromImage(blank))
        {
            g.Clear(Color.White);
            var ocrTask = (Task)localOcrType.GetMethod("ReadAsync", Any).Invoke(null, new object[] { blank });
            ocrTask.GetAwaiter().GetResult();
            object ocrRead = ocrTask.GetType().GetProperty("Result").GetValue(ocrTask, null);
            string ocrText = (string)ocrRead.GetType().GetField("Text").GetValue(ocrRead);
            Check(string.IsNullOrWhiteSpace(ocrText), "blank image produced non-empty OCR: " + ocrText);
            Check(tessField.GetValue(null) == null, "blank LocalOcr.ReadAsync unexpectedly loaded Tesseract fallback");
        }

        // 4. TrimIfIdle TickCount wrap-around safety (PaddleOcr & LocalTranslator)
        Type paddleType = app.GetType("AskEverywhere.PaddleOcr", true);
        paddleType.GetMethod("Prewarm", Any).Invoke(null, null);
        FieldInfo paddleEngine = paddleType.GetField("engine", Any);
        FieldInfo paddleLast = paddleType.GetField("lastUsedAt", Any);
        FieldInfo paddleHasLast = paddleType.GetField("hasLastUsed", Any);
        Check(paddleEngine.GetValue(null) != null, "PaddleOcr failed to prewarm");
        int wrapBase = int.MaxValue - 1000;
        paddleLast.SetValue(null, wrapBase);
        paddleHasLast.SetValue(null, true);
        paddleType.GetMethod("TrimIfIdle", Any).Invoke(null, new object[] { unchecked(wrapBase + 5000), 90000 });
        Check(paddleEngine.GetValue(null) != null, "PaddleOcr.TrimIfIdle unwrapped TickCount too early");
        paddleType.GetMethod("TrimIfIdle", Any).Invoke(null, new object[] { unchecked(wrapBase + 100000), 90000 });
        Check(paddleEngine.GetValue(null) == null, "PaddleOcr.TrimIfIdle failed to release past idle threshold across TickCount wrap");

        // 5. TermMasker fixes: literal [T1], percentage/degree, C++/.NET glossary, all-caps runs (>6 chars)
        Type maskerType = app.GetType("AskEverywhere.TermMasker", true);
        MethodInfo maskMethod = maskerType.GetMethod("Mask", Any);
        MethodInfo restoreMethod = maskerType.GetMethod("Restore", Any);
        string dataDir = Environment.GetEnvironmentVariable("ASK_EVERYWHERE_DATA_DIR");
        string termsFile = string.IsNullOrEmpty(dataDir) ? null : Path.Combine(dataDir, "terms.txt");
        if (termsFile != null) File.WriteAllText(termsFile, "C++\n.NET\n");
        try
        {
            object[] maskArgs = { "Visual Studio Code keeps [T1], 85%, 25℃, C++, .NET, and TRANSLATION SETTINGS.", null };
            string masked = (string)maskMethod.Invoke(null, maskArgs);
            var terms = (string[])maskArgs[1];
            Check(masked != null && !masked.Contains("Visual Studio Code"), "expected proper noun Visual Studio Code to be masked: " + masked);
            Check(masked.Contains("TRANSLATION SETTINGS"), "all-caps TRANSLATION SETTINGS should not be masked as TitleCase: " + masked);
            bool sawPercent = false, sawCelsius = false, sawCpp = false, sawDotNet = false, sawLiteral = false;
            foreach (string term in terms)
            {
                if (term == "[T1]") sawLiteral = true;
                if (term.Contains("85%")) sawPercent = true;
                if (term.Contains("25℃")) sawCelsius = true;
                if (term == "C++") sawCpp = true;
                if (term == ".NET") sawDotNet = true;
            }
            Check(sawLiteral && sawPercent && sawCelsius && (termsFile == null || (sawCpp && sawDotNet)),
                "missing expected TermMasker captures in: " + string.Join(" | ", terms));
            string restored = (string)restoreMethod.Invoke(null, new object[] { masked, terms });
            Check(restored.Contains("[T1]") && restored.Contains("85%") && restored.Contains("25℃") && restored.Contains("C++"),
                "TermMasker Restore corrupted round-trip: " + restored);
        }
        finally
        {
            if (termsFile != null && File.Exists(termsFile)) File.Delete(termsFile);
        }

        // 6. LocalTranslator >512 encoder token input + TrimIfIdle wrap safety
        Type translatorType = app.GetType("AskEverywhere.LocalTranslator", true);
        string longParagraph = string.Join(" ", new string[60]).Replace(" ", "The system updates local translation buffers safely. ");
        object longResult = translatorType.GetMethod("Translate", Any).Invoke(null, new object[] { longParagraph, CancellationToken.None });
        string longTranslated = (string)longResult.GetType().GetProperty("Text").GetValue(longResult, null);
        Check(!string.IsNullOrWhiteSpace(longTranslated), "LocalTranslator returned empty for >512-token input");

        FieldInfo transEngine = translatorType.GetField("engine", Any);
        FieldInfo transLast = translatorType.GetField("lastUsedAt", Any);
        FieldInfo transHasLast = translatorType.GetField("hasLastUsed", Any);
        Check(transEngine.GetValue(null) != null, "LocalTranslator.engine was null after Translate");
        transLast.SetValue(null, wrapBase);
        transHasLast.SetValue(null, true);
        translatorType.GetMethod("TrimIfIdle", Any).Invoke(null, new object[] { unchecked(wrapBase + 5000), 90000 });
        Check(transEngine.GetValue(null) != null, "LocalTranslator.TrimIfIdle released early across TickCount wrap");
        translatorType.GetMethod("TrimIfIdle", Any).Invoke(null, new object[] { unchecked(wrapBase + 100000), 90000 });
        Check(transEngine.GetValue(null) == null, "LocalTranslator.TrimIfIdle did not release across TickCount wrap");

        // 7. AliyunTranslationClient.SplitText boundary [T1] + DescribeHttpFailure Code parsing
        Type aliyunType = app.GetType("AskEverywhere.AliyunTranslationClient", true);
        string padPrefix = new string('a', 4999);
        string straddling = padPrefix + "[T1] tail";
        var chunks = (List<string>)aliyunType.GetMethod("SplitText", Any).Invoke(null, new object[] { straddling });
        Check(chunks.Count == 2 && chunks[0] == padPrefix && chunks[1].StartsWith("[T1]"),
            "Aliyun SplitText split [T1] at 4999 boundary: count=" + chunks.Count);
        string errDesc = (string)aliyunType.GetMethod("DescribeHttpFailure", Any).Invoke(null, new object[] { 403, "{\"Code\":\"10013\"}" });
        Check(errDesc == "云端未开通或欠费", "unexpected DescribeHttpFailure mapping: " + errDesc);

        // 8. MarkdownView + TextCard fixes
        Type mdType = app.GetType("AskEverywhere.MarkdownView", true);
        MethodInfo looksHtml = mdType.GetMethod("LooksLikeHtml", Any);
        MethodInfo htmlToMd = mdType.GetMethod("HtmlToMarkdown", Any);
        Check(!(bool)looksHtml.Invoke(null, new object[] { "Compare a < b and List<int> in prose." }),
            "LooksLikeHtml false-positive on generics/comparison");
        Check(!(bool)looksHtml.Invoke(null, new object[] { "```html\n<div>example</div>\n```" }),
            "LooksLikeHtml false-positive inside fenced code block");
        Check((bool)looksHtml.Invoke(null, new object[] { "<p>Hello <b>world</b></p>" }),
            "LooksLikeHtml false-negative on valid HTML");
        string mdConverted = (string)htmlToMd.Invoke(null, new object[] {
            "<head><meta charset=\"utf-8\"><link rel=\"stylesheet\" href=\"a.css\"></head><pre><code>#include &lt;stdio.h&gt;</code></pre><p>Hi</p>"
        });
        Check(mdConverted.Contains("```") && mdConverted.Contains("#include <stdio.h>") && !mdConverted.Contains("charset"),
            "HtmlToMarkdown broke <pre><code> or <meta>: " + mdConverted);

        Type textCardType = app.GetType("AskEverywhere.TextCard", true);
        string longCode = new string('x', 200);
        string mdSample = "| ColA | ColB |\n| --- | --- |\n| 1 | 2 |\n\n```\n" + longCode + "\n```";
        using (var rendered = (Bitmap)textCardType.GetMethod("Render", Any).Invoke(null, new object[] { mdSample }))
        {
            Check(rendered != null && rendered.Width > 100 && rendered.Height > 60 && rendered.Height <= 12000,
                "TextCard failed to render table + 200-char code safely");
        }

        // 9. FrameBuffer Bits zeroed on Dispose & invalid dimension guard
        Type fbType = app.GetType("AskEverywhere.FrameBuffer", true);
        IDisposable fb = (IDisposable)Activator.CreateInstance(fbType, new object[] { 32, 32 });
        PropertyInfo bitsProp = fbType.GetProperty("Bits", Any);
        Check((IntPtr)bitsProp.GetValue(fb, null) != IntPtr.Zero, "FrameBuffer.Bits empty before Dispose");
        fb.Dispose();
        Check((IntPtr)bitsProp.GetValue(fb, null) == IntPtr.Zero, "FrameBuffer.Bits not zeroed on Dispose");
        bool threwOverflow = false;
        try { Activator.CreateInstance(fbType, new object[] { 60000, 60000 }); }
        catch (OutOfMemoryException) { threwOverflow = true; }
        catch (TargetInvocationException) { threwOverflow = true; }
        Check(threwOverflow, "FrameBuffer accepted overflowing dimension 60000x60000");

        // 10. Detached Extraction ResultCard Ask works even after CapturePreviewForm is closed
        Type previewType = app.GetType("AskEverywhere.CapturePreviewForm", true);
        Type kindType = app.GetType("AskEverywhere.ResultKind", true);
        Type detachedHostType = app.GetType("AskEverywhere.DetachedQuestionHost", true);
        Rectangle work = Screen.PrimaryScreen.WorkingArea;
        Rectangle sel = new Rectangle(work.Left + 80, work.Top + 80, 280, 180);
        var capBmp = new Bitmap(sel.Width, sel.Height);
        using (Graphics g = Graphics.FromImage(capBmp)) g.Clear(Color.CornflowerBlue);
        var preview = (Form)Activator.CreateInstance(previewType, new object[] { capBmp, sel, new Action(() => { }) });
        preview.Show();
        Pump(60);
        var extCard = (Form)previewType.GetMethod("CreateCard", Any).Invoke(preview, new object[] { Enum.Parse(kindType, "Extraction"), "识别文字" });
        extCard.GetType().GetMethod("SetExtractedText", Any).Invoke(extCard, new object[] { "Sample detached text" });
        extCard.GetType().GetMethod("Detach", Any).Invoke(extCard, null);
        preview.Close();
        preview.Dispose();
        Pump(80);
        Check(preview.IsDisposed && !extCard.IsDisposed, "expected preview disposed while detached card remains open");
        var askBtn = (Control)extCard.GetType().GetField("ask", Any).GetValue(extCard);
        askBtn.GetType().GetMethod("OnClick", Any).Invoke(askBtn, new object[] { EventArgs.Empty });
        Pump(100);
        var hostMap = (IDictionary)detachedHostType.GetField("hosts", Any).GetValue(null);
        Check(hostMap.Contains(extCard), "DetachedQuestionHost was not created after preview closed");
        object host = hostMap[extCard];
        var hostBar = (Form)detachedHostType.GetField("questionBar", Any).GetValue(host);
        Check(hostBar != null && !hostBar.IsDisposed && hostBar.Visible, "detached card Ask did not open QuestionBar after preview closed");
        extCard.Close();
        extCard.Dispose();
        Pump(60);

        // 11. AppPreferences partial field corruption tolerance + SelectionForm.CycleColorFormat persistence (isolated data dir)
        Type prefsType = app.GetType("AskEverywhere.AppPreferences", true);
        MethodInfo loadPrefs = prefsType.GetMethod("Load", Any);
        string settingsPath = (string)prefsType.GetProperty("FilePath", Any).GetValue(null, null);
        Check(settingsPath.IndexOf("tests", StringComparison.OrdinalIgnoreCase) >= 0,
            "refusing to mutate non-isolated settings path: " + settingsPath);
        File.WriteAllText(settingsPath, "{\"apiKey\":\"dpapi:CORRUPTED_DATA\",\"closeAfterExport\":false,\"colorFormat\":2}");
        loadPrefs.Invoke(null, null);
        Check(!(bool)prefsType.GetProperty("CloseAfterExport", Any).GetValue(null, null),
            "partial corruption clobbered valid closeAfterExport");
        Check((int)prefsType.GetProperty("ColorFormat", Any).GetValue(null, null) == 2,
            "partial corruption clobbered valid colorFormat");
        string loadNotice = (string)prefsType.GetProperty("LoadNotice", Any).GetValue(null, null);
        Check(!string.IsNullOrEmpty(loadNotice), "partial corruption did not emit LoadNotice");

        Type selectionType = app.GetType("AskEverywhere.SelectionForm", true);
        var dummyScreen = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
        using (var selectionForm = (Form)Activator.CreateInstance(selectionType, new object[] {
            new Rectangle(0, 0, 64, 64), dummyScreen, new List<Rectangle>(), new Point(10, 10), Rectangle.Empty
        }))
        {
            selectionType.GetMethod("CycleColorFormat", Any).Invoke(selectionForm, null);
            Check((int)prefsType.GetProperty("ColorFormat", Any).GetValue(null, null) == 0,
                "CycleColorFormat did not wrap 2 -> 0");
            prefsType.GetMethod("SetColorFormat", Any).Invoke(null, new object[] { 1 });
            loadPrefs.Invoke(null, null);
            Check((int)prefsType.GetProperty("ColorFormat", Any).GetValue(null, null) == 0,
                "CycleColorFormat did not persist ColorFormat to disk");
        }

        // 12. Auto-detect hover border pixel integrity, screen-edge clipping & zero ghost trails
        Type themeType = app.GetType("AskEverywhere.VisualTheme", true);
        Color hoverEdgeColor = (Color)themeType.GetField("SelectionHoverEdge", Any).GetValue(null);
        FieldInfo canvasSurfaceField = selectionType.GetField("canvasSurface", Any);
        FieldInfo hoverField = selectionType.GetField("hover", Any);
        FieldInfo magnifierOffField = selectionType.GetField("magnifierOff", Any);
        FieldInfo hoverWidthField = selectionType.GetField("hoverBorderWidth", Any);
        MethodInfo cloneRegion = canvasSurfaceField.FieldType.GetMethod("CloneRegion", Any);
        MethodInfo restoreBand = selectionType.GetMethod("RestoreBand", Any);
        MethodInfo drawChrome = selectionType.GetMethod("DrawChrome", Any);
        MethodInfo mouseMove = typeof(Control).GetMethod("OnMouseMove", Any);

        Rectangle hoverArea = new Rectangle(0, 0, 640, 420);
        Rectangle rightEdgeCandidate = new Rectangle(300, 60, 340, 360);
        Rectangle topLeftCandidate = new Rectangle(40, 30, 180, 130);
        using (var flatBg = new Bitmap(hoverArea.Width, hoverArea.Height, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(flatBg))
                g.Clear(Color.FromArgb(255, 160, 160, 160));
            using (var borderForm = (Form)Activator.CreateInstance(selectionType, new object[] {
                hoverArea, (Bitmap)flatBg.Clone(),
                new List<Rectangle> { topLeftCandidate, rightEdgeCandidate },
                new Point(450, 200), rightEdgeCandidate }))
            {
                magnifierOffField.SetValue(borderForm, true);
                borderForm.Show();
                borderForm.Update();
                Pump(30);

                Check((Rectangle)hoverField.GetValue(borderForm) == rightEdgeCandidate, "initial hover mismatch");
                int borderPx = (int)hoverWidthField.GetValue(borderForm);
                Check(borderPx >= 3, "expected hover border thickness >= 3 px, got " + borderPx);

                object canvas = canvasSurfaceField.GetValue(borderForm);
                using (var snap1 = (Bitmap)cloneRegion.Invoke(canvas, new object[] { hoverArea }))
                {
                    int targetArgb = hoverEdgeColor.ToArgb();
                    Check(snap1.GetPixel(300, 60).ToArgb() == targetArgb, "rightEdge top-left corner missing");
                    Check(snap1.GetPixel(639, 60).ToArgb() == targetArgb, "rightEdge top-right corner clipped");
                    Check(snap1.GetPixel(300, 419).ToArgb() == targetArgb, "rightEdge bottom-left corner clipped");
                    Check(snap1.GetPixel(639, 419).ToArgb() == targetArgb, "rightEdge bottom-right corner clipped");
                    for (int t = 0; t < borderPx; t++)
                    {
                        Check(snap1.GetPixel(450, 60 + t).ToArgb() == targetArgb, "rightEdge top border too thin at t=" + t);
                        Check(snap1.GetPixel(450, 419 - t).ToArgb() == targetArgb, "rightEdge bottom border clipped at t=" + t);
                        Check(snap1.GetPixel(300 + t, 200).ToArgb() == targetArgb, "rightEdge left border too thin at t=" + t);
                        Check(snap1.GetPixel(639 - t, 200).ToArgb() == targetArgb, "rightEdge right border clipped at t=" + t);
                    }
                    int dimmedArgb = snap1.GetPixel(10, 10).ToArgb();

                    // Transition from screen-edge hover to interior hover.
                    mouseMove.Invoke(borderForm, new object[] { new MouseEventArgs(MouseButtons.None, 0, 100, 80, 0) });
                    Check((Rectangle)hoverField.GetValue(borderForm) == topLeftCandidate, "hover did not switch to topLeft");

                    using (var incremental = (Bitmap)cloneRegion.Invoke(canvas, new object[] { hoverArea }))
                    {
                        Check(incremental.GetPixel(40, 30).ToArgb() == targetArgb, "topLeft top-left corner missing");
                        Check(incremental.GetPixel(219, 30).ToArgb() == targetArgb, "topLeft top-right corner missing");
                        Check(incremental.GetPixel(40, 159).ToArgb() == targetArgb, "topLeft bottom-left corner missing");
                        Check(incremental.GetPixel(219, 159).ToArgb() == targetArgb, "topLeft bottom-right corner missing");
                        Check(incremental.GetPixel(100, 30).ToArgb() == targetArgb, "topLeft top border missing");
                        Check(incremental.GetPixel(100, 159).ToArgb() == targetArgb, "topLeft bottom border missing");
                        Check(incremental.GetPixel(40, 80).ToArgb() == targetArgb, "topLeft left border missing");
                        Check(incremental.GetPixel(219, 80).ToArgb() == targetArgb, "topLeft right border missing");

                        // Verify zero ghost pixels from rightEdge.
                        Check(incremental.GetPixel(300, 200).ToArgb() == dimmedArgb, "ghost left over old rightEdge left border");
                        Check(incremental.GetPixel(639, 200).ToArgb() == dimmedArgb, "ghost left over old rightEdge right border");
                        Check(incremental.GetPixel(450, 60).ToArgb() == dimmedArgb, "ghost left over old rightEdge top border");
                        Check(incremental.GetPixel(450, 419).ToArgb() == dimmedArgb, "ghost left over old rightEdge bottom border");

                        restoreBand.Invoke(borderForm, new object[] { hoverArea, topLeftCandidate });
                        drawChrome.Invoke(borderForm, new object[] { topLeftCandidate, hoverArea });
                        using (var full = (Bitmap)cloneRegion.Invoke(canvas, new object[] { hoverArea }))
                        {
                            int diff = 0;
                            BitmapData a = incremental.LockBits(hoverArea, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                            BitmapData b = full.LockBits(hoverArea, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                            try
                            {
                                byte[] rowA = new byte[a.Stride];
                                byte[] rowB = new byte[b.Stride];
                                for (int y = 0; y < hoverArea.Height; y++)
                                {
                                    Marshal.Copy(IntPtr.Add(a.Scan0, y * a.Stride), rowA, 0, a.Stride);
                                    Marshal.Copy(IntPtr.Add(b.Scan0, y * b.Stride), rowB, 0, b.Stride);
                                    for (int x = 0; x < hoverArea.Width * 4; x++)
                                        if (rowA[x] != rowB[x]) { diff++; break; }
                                }
                            }
                            finally
                            {
                                incremental.UnlockBits(a);
                                full.UnlockBits(b);
                            }
                            Check(diff == 0, "incremental hover repaint differed on " + diff + " rows");
                        }
                    }

                    // Full-screen hover (cursor outside all window candidates).
                    mouseMove.Invoke(borderForm, new object[] { new MouseEventArgs(MouseButtons.None, 0, 10, 10, 0) });
                    Check((Rectangle)hoverField.GetValue(borderForm) == hoverArea, "full-screen hover fallback failed");
                    using (var fullHover = (Bitmap)cloneRegion.Invoke(canvas, new object[] { hoverArea }))
                    {
                        Check(fullHover.GetPixel(0, 0).ToArgb() == targetArgb, "full-screen hover top-left missing");
                        Check(fullHover.GetPixel(639, 0).ToArgb() == targetArgb, "full-screen hover top-right missing");
                        Check(fullHover.GetPixel(0, 419).ToArgb() == targetArgb, "full-screen hover bottom-left missing");
                        Check(fullHover.GetPixel(639, 419).ToArgb() == targetArgb, "full-screen hover bottom-right missing");
                        Check(fullHover.GetPixel(320, 0).ToArgb() == targetArgb, "full-screen hover top edge missing");
                        Check(fullHover.GetPixel(320, 419).ToArgb() == targetArgb, "full-screen hover bottom edge missing");
                        Check(fullHover.GetPixel(0, 210).ToArgb() == targetArgb, "full-screen hover left edge missing");
                        Check(fullHover.GetPixel(639, 210).ToArgb() == targetArgb, "full-screen hover right edge missing");
                        Check(fullHover.GetPixel(100, 30).ToArgb() == Color.FromArgb(255, 160, 160, 160).ToArgb(),
                            "stale inner hover border remained on full-screen bright canvas");
                    }
                }
            }
        }

        // 13. First-F1 global Esc hook state machine, sub-mode cancel & TrayContext modal gating
        Type hotkeyType = app.GetType("AskEverywhere.HotkeyWindow", true);
        MethodInfo onKeyboard = hotkeyType.GetMethod("OnKeyboard", Any);
        FieldInfo escDownField = hotkeyType.GetField("escDown", Any);
        int escInvocations = 0;
        bool escArmed = false;
        var hk = (IDisposable)Activator.CreateInstance(hotkeyType, new object[] {
            new Action(() => { }),
            new Action(() => { }),
            new Action(() => escInvocations++),
            new Func<bool>(() => escArmed)
        });
        IntPtr kbData = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.WriteInt32(kbData, (int)Keys.Escape);
            IntPtr rUnarmed = (IntPtr)onKeyboard.Invoke(hk, new object[] { 0, new IntPtr(0x100), kbData });
            Check(rUnarmed != new IntPtr(1) && escInvocations == 0, "Esc should pass through when selection is inactive");

            escArmed = true;
            IntPtr rDown = (IntPtr)onKeyboard.Invoke(hk, new object[] { 0, new IntPtr(0x100), kbData });
            Check(rDown == new IntPtr(1), "Esc keydown was not swallowed when selection armed");
            IntPtr rRepeat = (IntPtr)onKeyboard.Invoke(hk, new object[] { 0, new IntPtr(0x100), kbData });
            Check(rRepeat == new IntPtr(1), "Esc autorepeat was not swallowed");
            Pump(20);
            Check(escInvocations == 1, "Esc autorepeat double-fired escape action: " + escInvocations);

            // Disarm before key-up (simulates immediate dismissal on keydown): key-up must still reset escDown.
            escArmed = false;
            IntPtr rUp = (IntPtr)onKeyboard.Invoke(hk, new object[] { 0, new IntPtr(0x101), kbData });
            Check(rUp == new IntPtr(1) && !(bool)escDownField.GetValue(hk), "Esc keyup leaked or left escDown stuck");

            escArmed = true;
            onKeyboard.Invoke(hk, new object[] { 0, new IntPtr(0x100), kbData });
            Pump(20);
            onKeyboard.Invoke(hk, new object[] { 0, new IntPtr(0x101), kbData });
            Check(escInvocations == 2, "Second Esc press did not fire after previous keyup");

            escDownField.SetValue(hk, true);
            hotkeyType.GetMethod("ResetEscapeState", Any).Invoke(hk, null);
            Check(!(bool)escDownField.GetValue(hk), "ResetEscapeState did not clear escDown");
        }
        finally
        {
            Marshal.FreeHGlobal(kbData);
            hk.Dispose();
        }

        // CancelActiveSubMode cancels annotation tool first, then yields false for dismissal.
        Type annoToolType = selectionType.GetNestedType("AnnoTool", Any);
        using (var subModeForm = (Form)Activator.CreateInstance(selectionType, new object[] {
            new Rectangle(0, 0, 240, 180), new Bitmap(240, 180, PixelFormat.Format32bppArgb),
            new List<Rectangle>(), new Point(20, 20), Rectangle.Empty }))
        {
            selectionType.GetMethod("ApplySelection", Any).Invoke(subModeForm, new object[] { new Rectangle(20, 20, 160, 100) });
            selectionType.GetMethod("SelectTool", Any).Invoke(subModeForm, new[] { Enum.Parse(annoToolType, "Rectangle") });
            MethodInfo cancelSub = selectionType.GetMethod("CancelActiveSubMode", Any);
            bool firstCancel = (bool)cancelSub.Invoke(subModeForm, null);
            bool secondCancel = (bool)cancelSub.Invoke(subModeForm, null);
            Check(firstCancel && !secondCancel, "CancelActiveSubMode state transition mismatch");
            Check((bool)selectionType.GetField("hasSelection", Any).GetValue(subModeForm), "CancelActiveSubMode cleared selection");
        }

        Type trayType = app.GetType("AskEverywhere.TrayContext", true);
        FieldInfo modalDepthField = trayType.GetField("ModalDialogDepth", Any);
        FieldInfo selectingField = trayType.GetField("selecting", Any);
        FieldInfo selectionsField = trayType.GetField("selections", Any);
        FieldInfo fadingField = trayType.GetField("fadingSelections", Any);
        var tray = FormatterServices.GetUninitializedObject(trayType);
        var list = (IList)Activator.CreateInstance(selectionsField.FieldType);
        selectionsField.SetValue(tray, list);
        fadingField.SetValue(tray, Activator.CreateInstance(fadingField.FieldType));
        FieldInfo previewsField = trayType.GetField("previews", Any);
        previewsField.SetValue(tray, Activator.CreateInstance(previewsField.FieldType));
        FieldInfo pastedField = trayType.GetField("pastedCards", Any);
        pastedField.SetValue(tray, Activator.CreateInstance(pastedField.FieldType));
        var activeOverlay = (Form)Activator.CreateInstance(selectionType, new object[] {
            new Rectangle(0, 0, 240, 180), new Bitmap(240, 180, PixelFormat.Format32bppArgb),
            new List<Rectangle>(), new Point(20, 20), Rectangle.Empty });
        MethodInfo endSel = trayType.GetMethod("EndSelection", Any);
        Type actionEnum = app.GetType("AskEverywhere.CaptureAction", true);
        try
        {
            var previewDelegate = Delegate.CreateDelegate(
                selectionType.GetEvent("PreviewRequested", Any).EventHandlerType, tray, endSel);
            selectionType.GetEvent("PreviewRequested", Any).AddEventHandler(activeOverlay, previewDelegate);
            list.Add(activeOverlay);
            selectingField.SetValue(tray, true);
            activeOverlay.Show();
            Pump(20);
            Check((bool)selectingField.GetValue(tray) && list.Count == 1, "TrayContext selection fixture failed");

            modalDepthField.SetValue(null, 1);
            trayType.GetMethod("HandleSelectionEscape", Any).Invoke(tray, null);
            Check((bool)selectingField.GetValue(tray) && list.Count == 1 && !activeOverlay.IsDisposed,
                "HandleSelectionEscape dismissed while ModalDialogDepth > 0");

            modalDepthField.SetValue(null, 0);
            trayType.GetMethod("HandleSelectionEscape", Any).Invoke(tray, null);
            Check(!(bool)selectingField.GetValue(tray) && list.Count == 0,
                "HandleSelectionEscape did not dismiss active selection");
            Pump(200);
            Check(activeOverlay.IsDisposed, "Dismissed overlay was not disposed after fade");
        }
        finally
        {
            modalDepthField.SetValue(null, 0);
            endSel.Invoke(tray, new object[] { null, Rectangle.Empty, Enum.Parse(actionEnum, "Preview") });
            Pump(200);
            if (!activeOverlay.IsDisposed) activeOverlay.Dispose();
        }

        // 14. UI polish, DPI alignment & SettingsForm / CaptureToolbar / ResultCard rendering
        Type qBarType = app.GetType("AskEverywhere.QuestionBar", true);
        Type cardType = app.GetType("AskEverywhere.ResultCard", true);
        using (var qBar = (Form)Activator.CreateInstance(qBarType, new object[] { true, null, null }))
        using (var rCard = (Form)Activator.CreateInstance(cardType, new object[] { Enum.Parse(kindType, "Answer"), "测试卡片", null }))
        {
            Check(qBar.Width == rCard.Width,
                "QuestionBar width " + qBar.Width + " != ResultCard width " + rCard.Width);
            var applyStatus = cardType.GetMethod("ApplyStatus", Any);
            var statusLbl = (Control)cardType.GetField("status", Any).GetValue(rCard);
            applyStatus.Invoke(rCard, new object[] { "已复制" });
            Check(statusLbl.ForeColor == (Color)themeType.GetField("SuccessInk", Any).GetValue(null),
                "ResultCard success status color mismatch");
            applyStatus.Invoke(rCard, new object[] { "翻译失败：超时" });
            Check(statusLbl.ForeColor == (Color)themeType.GetField("DangerInk", Any).GetValue(null),
                "ResultCard danger status color mismatch");
            applyStatus.Invoke(rCard, new object[] { "正在思考…" });
            Check(statusLbl.ForeColor == (Color)themeType.GetField("Muted", Any).GetValue(null),
                "ResultCard muted status color mismatch");
        }

        Type settingsType = app.GetType("AskEverywhere.SettingsForm", true);
        using (var settings = (Form)Activator.CreateInstance(settingsType))
        {
            settings.Show();
            Application.DoEvents();
            Size baseSize = settings.Size;
            using (var shot = new Bitmap(settings.Width, settings.Height))
            {
                settings.DrawToBitmap(shot, new Rectangle(Point.Empty, settings.Size));
                settingsType.GetMethod("ShowCloudPage", Any).Invoke(settings, null);
                Application.DoEvents();
                Check(settings.Size == baseSize, "SettingsForm size changed on Cloud page");
                settings.DrawToBitmap(shot, new Rectangle(Point.Empty, settings.Size));

                settingsType.GetMethod("SelectPage", Any).Invoke(settings, new object[] { true });
                Application.DoEvents();
                Check(settings.Size == baseSize, "SettingsForm size changed on Shortcut page");
                settings.DrawToBitmap(shot, new Rectangle(Point.Empty, settings.Size));

                var shortcutPage = (Control)settingsType.GetField("shortcutPage", Any).GetValue(settings);
                Control shortcutList = shortcutPage.Controls[0];
                Type scType = shortcutList.GetType();
                int topPad = (int)scType.GetField("topPad", Any).GetValue(shortcutList);
                int bottomPad = (int)scType.GetField("bottomPad", Any).GetValue(shortcutList);
                int captionH = (int)scType.GetField("captionHeight", Any).GetValue(shortcutList);
                int rowH = (int)scType.GetField("rowHeight", Any).GetValue(shortcutList);
                Check(topPad + captionH + 9 * rowH + bottomPad <= shortcutPage.Height,
                    "ShortcutList 9 rows clipped: needed=" + (topPad + captionH + 9 * rowH + bottomPad) + " height=" + shortcutPage.Height);
            }

            var statusPill = (Control)settingsType.GetField("keyStatus", Any).GetValue(settings);
            Type toneEnum = settingsType.GetNestedType("PillTone", Any);
            PropertyInfo toneProp = statusPill.GetType().GetProperty("Tone", Any);
            using (var pillBmp = new Bitmap(Math.Max(1, statusPill.Width), Math.Max(1, statusPill.Height)))
            {
                foreach (string toneName in new[] { "Neutral", "Success", "Warning", "Danger" })
                {
                    toneProp.SetValue(statusPill, Enum.Parse(toneEnum, toneName), null);
                    statusPill.DrawToBitmap(pillBmp, new Rectangle(Point.Empty, pillBmp.Size));
                }
            }
            settings.Close();
        }

        Type toolbarType = app.GetType("AskEverywhere.CaptureToolbar", true);
        using (var tb = (Form)Activator.CreateInstance(toolbarType, new object[] { null }))
        {
            toolbarType.GetMethod("SetZoom", Any).Invoke(tb, new object[] { 1.0 });
            float tbScale = (float)toolbarType.GetField("dpiScale", Any).GetValue(tb);
            if (tbScale <= 1.01f) Check(tb.Width == 326, "CaptureToolbar 96 DPI width expected 326, got " + tb.Width);

            MethodInfo drawBar = toolbarType.GetMethod("DrawBar", Any);
            FieldInfo hoveredSlotField = toolbarType.GetField("hovered", Any);
            toolbarType.GetProperty("ShowTools", Any).SetValue(tb, true, null);
            toolbarType.GetProperty("ActiveTool", Any).SetValue(tb, 1, null);
            toolbarType.GetProperty("CloudTranslation", Any).SetValue(tb, true, null);
            toolbarType.GetMethod("SetStatus", Any).Invoke(tb, new object[] { "已复制" });
            using (var barBmp = new Bitmap(Math.Max(1, tb.Width), Math.Max(1, tb.Height)))
            using (Graphics g = Graphics.FromImage(barBmp))
            {
                drawBar.Invoke(tb, new object[] { g, true });
                hoveredSlotField.SetValue(tb, 6);
                drawBar.Invoke(tb, new object[] { g, true });
            }
        }

        // Check 15: customizable shortcuts model, persistence, hook rebind & Settings UI recorder.
        Type scActionEnum = app.GetType("AskEverywhere.ShortcutAction", true);
        Type bindingType = app.GetType("AskEverywhere.ShortcutBinding", true);
        Type scPrefsType = app.GetType("AskEverywhere.AppPreferences", true);
        Type scTrayType = app.GetType("AskEverywhere.TrayContext", true);
        Type scHotkeyType = app.GetType("AskEverywhere.HotkeyWindow", true);

        object actCapture = Enum.Parse(scActionEnum, "Capture");
        object actPaste = Enum.Parse(scActionEnum, "Paste");
        object actSelectAll = Enum.Parse(scActionEnum, "SelectAll");
        object actCopy = Enum.Parse(scActionEnum, "Copy");
        object actSave = Enum.Parse(scActionEnum, "Save");
        object actCopyColor = Enum.Parse(scActionEnum, "CopyColor");

        MethodInfo resetShortcutsMethod = scPrefsType.GetMethod("ResetShortcuts", Any);
        MethodInfo trySetShortcutMethod = scPrefsType.GetMethod("TrySetShortcut", Any);
        MethodInfo formatCompactMethod = scPrefsType.GetMethod("FormatCompact", Any);
        MethodInfo findConflictMethod = scPrefsType.GetMethod("FindConflict", Any);
        MethodInfo loadPrefsMethod = scPrefsType.GetMethod("Load", Any);
        MethodInfo savePrefsMethod = scPrefsType.GetMethod("Save", Any);
        PropertyInfo loadNoticeProp = scPrefsType.GetProperty("LoadNotice", Any);
        FieldInfo captureDepthField = scTrayType.GetField("ShortcutCaptureDepth", Any);

        MethodInfo tryParseBinding = bindingType.GetMethod("TryParse", Any);
        MethodInfo toCompactBinding = bindingType.GetMethod("ToCompactString", Any);
        MethodInfo toDisplayBinding = bindingType.GetMethod("ToDisplayString", Any);
        MethodInfo matchesKeyMethod = bindingType.GetMethod("Matches", Any);
        MethodInfo matchesHookMethod = bindingType.GetMethod("MatchesHook", Any);

        try
        {
            resetShortcutsMethod.Invoke(null, null);

            object[] parseArgs = new object[] { "Ctrl + Return", null };
            Check((bool)tryParseBinding.Invoke(null, parseArgs), "TryParse Ctrl+Return failed");
            Check((string)toCompactBinding.Invoke(parseArgs[1], null) == "Ctrl+Enter", "Ctrl+Return compact format mismatch");
            Check((string)toDisplayBinding.Invoke(parseArgs[1], null) == "Ctrl + Enter", "Ctrl+Return display format mismatch");
            Check((bool)matchesKeyMethod.Invoke(parseArgs[1], new object[] { new KeyEventArgs(Keys.Control | Keys.Enter) }),
                "Ctrl+Enter should match KeyEventArgs(Control|Enter)");
            Check(!(bool)matchesKeyMethod.Invoke(parseArgs[1], new object[] { new KeyEventArgs(Keys.Control | Keys.Shift | Keys.Enter) }),
                "Ctrl+Enter must not match Ctrl+Shift+Enter");

            parseArgs = new object[] { "Ctrl+NumPad1", null };
            Check((bool)tryParseBinding.Invoke(null, parseArgs), "TryParse Ctrl+NumPad1 failed");
            Check((string)toCompactBinding.Invoke(parseArgs[1], null) == "Ctrl+1", "NumPad1 normalization mismatch");

            parseArgs = new object[] { "Alt+A", null };
            Check((bool)tryParseBinding.Invoke(null, parseArgs), "TryParse Alt+A failed");
            Check((bool)matchesHookMethod.Invoke(parseArgs[1], new object[] { Keys.A, false, false, true }), "MatchesHook Alt+A failed");
            Check(!(bool)matchesHookMethod.Invoke(parseArgs[1], new object[] { Keys.A, true, false, false }), "MatchesHook false positive");

            // Invalid & conflicting shortcut rejection.
            object bindEsc = Activator.CreateInstance(bindingType, new object[] { Keys.Escape, false, false, false });
            object bindBareA = Activator.CreateInstance(bindingType, new object[] { Keys.A, false, false, false });
            object bindShiftC = Activator.CreateInstance(bindingType, new object[] { Keys.C, false, true, false });
            object bindF3 = Activator.CreateInstance(bindingType, new object[] { Keys.F3, false, false, false });
            object bindF6 = Activator.CreateInstance(bindingType, new object[] { Keys.F6, false, false, false });
            object bindAltQ = Activator.CreateInstance(bindingType, new object[] { Keys.Q, false, false, true });
            object bindCtrlShiftC = Activator.CreateInstance(bindingType, new object[] { Keys.C, true, true, false });

            object[] setArgs = new object[] { actCapture, bindEsc, null };
            Check(!(bool)trySetShortcutMethod.Invoke(null, setArgs) && ((string)setArgs[2]).Length > 0, "Esc must be rejected");
            setArgs = new object[] { actCapture, bindBareA, null };
            Check(!(bool)trySetShortcutMethod.Invoke(null, setArgs), "Bare A for Capture must be rejected");
            setArgs = new object[] { actCopyColor, bindShiftC, null };
            Check(!(bool)trySetShortcutMethod.Invoke(null, setArgs), "Shift+C for CopyColor must be rejected");
            setArgs = new object[] { actCapture, bindF3, null };
            Check(!(bool)trySetShortcutMethod.Invoke(null, setArgs), "Conflicting F3 for Capture must be rejected");
            object conflict = findConflictMethod.Invoke(null, new object[] { actCapture, bindF3 });
            Check(conflict != null && conflict.Equals(actPaste), "FindConflict expected Paste");

            // Live change + toolbar tip refresh.
            setArgs = new object[] { actCapture, bindF6, null };
            Check((bool)trySetShortcutMethod.Invoke(null, setArgs), "Valid F6 for Capture rejected");
            setArgs = new object[] { actPaste, bindAltQ, null };
            Check((bool)trySetShortcutMethod.Invoke(null, setArgs), "Valid Alt+Q for Paste rejected");
            setArgs = new object[] { actCopy, bindCtrlShiftC, null };
            Check((bool)trySetShortcutMethod.Invoke(null, setArgs), "Valid Ctrl+Shift+C for Copy rejected");

            using (var customTb = (Form)Activator.CreateInstance(toolbarType, new object[] { null }))
            {
                MethodInfo tipFor = toolbarType.GetMethod("TipFor", Any);
                Check((string)tipFor.Invoke(customTb, new object[] { 0 }) == "复制 · Ctrl+Shift+C", "Toolbar copy tip did not reflect custom shortcut");
                Check((string)tipFor.Invoke(customTb, new object[] { 5 }) == "贴图 · Alt+Q", "Toolbar paste tip did not reflect custom shortcut");
            }

            // JSON roundtrip & partial corrupt fallback.
            object[] saveArgs = new object[] { null };
            Check((bool)savePrefsMethod.Invoke(null, saveArgs), "Save custom shortcuts failed: " + saveArgs[0]);
            string settingsJsonPath = (string)scPrefsType.GetProperty("FilePath", Any).GetValue(null, null);
            string savedJson = File.ReadAllText(settingsJsonPath, Encoding.UTF8);
            Check(savedJson.IndexOf("\"capture\":\"F6\"", StringComparison.Ordinal) >= 0 &&
                  savedJson.IndexOf("\"paste\":\"Alt+Q\"", StringComparison.Ordinal) >= 0,
                "Saved JSON missing custom shortcuts");

            resetShortcutsMethod.Invoke(null, null);
            loadPrefsMethod.Invoke(null, null);
            Check((string)formatCompactMethod.Invoke(null, new object[] { actCapture }) == "F6", "Reloaded Capture mismatch");
            Check((string)formatCompactMethod.Invoke(null, new object[] { actPaste }) == "Alt+Q", "Reloaded Paste mismatch");

            File.WriteAllText(settingsJsonPath, "{\"shortcuts\":{\"capture\":\"F7\",\"paste\":\"Ctrl\",\"save\":\"Esc\",\"selectAll\":\"F7\"}}", Encoding.UTF8);
            loadPrefsMethod.Invoke(null, null);
            Check(loadNoticeProp.GetValue(null, null) != null, "Expected LoadNotice for corrupt shortcuts");
            Check((string)formatCompactMethod.Invoke(null, new object[] { actCapture }) == "F7", "Valid custom shortcut F7 should survive partial fallback");
            Check((string)formatCompactMethod.Invoke(null, new object[] { actPaste }) == "F3", "Corrupt Paste should fallback to F3");
            Check((string)formatCompactMethod.Invoke(null, new object[] { actSave }) == "Ctrl+S", "Reserved Save=Esc should fallback to Ctrl+S");
            Check((string)formatCompactMethod.Invoke(null, new object[] { actSelectAll }) == "Ctrl+A", "Duplicate SelectAll=F7 should fallback to Ctrl+A");

            File.WriteAllText(settingsJsonPath, "{\"shortcuts\":\"not-an-object\"}", Encoding.UTF8);
            loadPrefsMethod.Invoke(null, null);
            Check(loadNoticeProp.GetValue(null, null) != null &&
                  (string)formatCompactMethod.Invoke(null, new object[] { actCapture }) == "F1",
                "Non-object shortcuts should reset to defaults cleanly");

            // HotkeyWindow UpdateBindings & ShortcutCaptureDepth suspension.
            int capHits = 0, pasteHits = 0;
            Action onCapHit = () => capHits++;
            Action onPasteHit = () => pasteHits++;
            using (var hw = (IDisposable)Activator.CreateInstance(scHotkeyType, new object[] { onCapHit, onPasteHit }))
            {
                object bindF7 = Activator.CreateInstance(bindingType, new object[] { Keys.F7, false, false, false });
                object bindCtrlF6 = Activator.CreateInstance(bindingType, new object[] { Keys.F6, true, false, false });
                MethodInfo updateBindingsMethod = scHotkeyType.GetMethod("UpdateBindings", Any);
                updateBindingsMethod.Invoke(hw, new object[] { bindF6, bindF7 });
                MethodInfo onKb = scHotkeyType.GetMethod("OnKeyboard", Any);
                IntPtr mem = Marshal.AllocHGlobal(16);
                try
                {
                    Marshal.WriteInt32(mem, (int)Keys.F1);
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x100, mem });
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x101, mem });
                    Application.DoEvents();
                    Check(capHits == 0, "Old F1 fired after UpdateBindings(F6, F7)");

                    Marshal.WriteInt32(mem, (int)Keys.F6);
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x100, mem });
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x101, mem });
                    Application.DoEvents();
                    Check(capHits == 1, "New F6 did not fire capture callback");

                    captureDepthField.SetValue(null, 1);
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x100, mem });
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x101, mem });
                    captureDepthField.SetValue(null, 0);
                    Application.DoEvents();
                    Check(capHits == 1, "HotkeyWindow should suppress capture during ShortcutCaptureDepth > 0");

                    Marshal.WriteInt32(mem, (int)Keys.F7);
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x100, mem });
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x101, mem });
                    Application.DoEvents();
                    Check(pasteHits == 1, "New F7 did not fire paste callback");

                    // Same base key with different modifiers (Capture = Ctrl+F6, Paste = F6): F6 must not be shadowed.
                    updateBindingsMethod.Invoke(hw, new object[] { bindCtrlF6, bindF6 });
                    Marshal.WriteInt32(mem, (int)Keys.F6);
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x100, mem });
                    onKb.Invoke(hw, new object[] { 0, (IntPtr)0x101, mem });
                    Application.DoEvents();
                    Check(capHits == 1 && pasteHits == 2, "Bare F6 Paste should not be shadowed when Capture is Ctrl+F6");
                }
                finally
                {
                    captureDepthField.SetValue(null, 0);
                    Marshal.FreeHGlobal(mem);
                }
            }

            // SettingsForm interactive ShortcutList recorder & Esc/Conflict/Reset.
            resetShortcutsMethod.Invoke(null, null);
            using (var settingsForm = (Form)Activator.CreateInstance(settingsType))
            {
                settingsForm.Show();
                settingsType.GetMethod("SelectPage", Any).Invoke(settingsForm, new object[] { true });
                Application.DoEvents();

                var scPage = (Control)settingsType.GetField("shortcutPage", Any).GetValue(settingsForm);
                Control scList = scPage.Controls[0];
                Type scListType = scList.GetType();
                var resetBtn = (Control)settingsType.GetField("resetShortcutsButton", Any).GetValue(settingsForm);
                var scHint = (Label)settingsType.GetField("shortcutHint", Any).GetValue(settingsForm);
                Check(!resetBtn.Enabled, "Reset button should be disabled when all shortcuts are default");

                MethodInfo beginRec = scListType.GetMethod("BeginRecording", Any);
                PropertyInfo isRecProp = scListType.GetProperty("IsRecording", Any);
                MethodInfo procCmdKey = scListType.GetMethod("ProcessCmdKey", Any);

                beginRec.Invoke(scList, new object[] { 0, 0 });
                Check((bool)isRecProp.GetValue(scList, null) && (int)captureDepthField.GetValue(null) > 0,
                    "ShortcutList failed to enter recording mode");

                Message escMsg = Message.Create(scList.Handle, 0x0100, (IntPtr)(int)Keys.Escape, IntPtr.Zero);
                procCmdKey.Invoke(scList, new object[] { escMsg, Keys.Escape });
                Application.DoEvents();
                Check(!(bool)isRecProp.GetValue(scList, null) && !settingsForm.IsDisposed && (int)captureDepthField.GetValue(null) == 0,
                    "Esc during recording should cancel recording without closing SettingsForm");

                beginRec.Invoke(scList, new object[] { 0, 0 });
                Message f3Msg = Message.Create(scList.Handle, 0x0100, (IntPtr)(int)Keys.F3, IntPtr.Zero);
                procCmdKey.Invoke(scList, new object[] { f3Msg, Keys.F3 });
                Check((bool)isRecProp.GetValue(scList, null) && scHint.Text.IndexOf("冲突", StringComparison.Ordinal) >= 0,
                    "Conflicting F3 should stay in recording mode and display conflict message");

                Message f8Msg = Message.Create(scList.Handle, 0x0100, (IntPtr)(int)Keys.F8, IntPtr.Zero);
                procCmdKey.Invoke(scList, new object[] { f8Msg, Keys.F8 });
                Check(!(bool)isRecProp.GetValue(scList, null) && (int)captureDepthField.GetValue(null) == 0 &&
                      (string)formatCompactMethod.Invoke(null, new object[] { actCapture }) == "F8" &&
                      resetBtn.Enabled,
                    "Recording valid F8 failed to update Capture or enable Reset");

                beginRec.Invoke(scList, new object[] { 0, 1 });
                settingsType.GetMethod("SelectPage", Any).Invoke(settingsForm, new object[] { false });
                Check(!(bool)isRecProp.GetValue(scList, null) && (int)captureDepthField.GetValue(null) == 0,
                    "Switching away from Shortcut tab must cancel recording and clear hook depth");

                settingsType.GetMethod("SelectPage", Any).Invoke(settingsForm, new object[] { true });
                var performClick = resetBtn.GetType().GetMethod("OnClick", Any);
                performClick.Invoke(resetBtn, new object[] { EventArgs.Empty });
                Check((string)formatCompactMethod.Invoke(null, new object[] { actCapture }) == "F1" && !resetBtn.Enabled,
                    "Reset button failed to restore F1 and disable itself");

                settingsForm.Close();
            }
        }
        finally
        {
            captureDepthField.SetValue(null, 0);
            resetShortcutsMethod.Invoke(null, null);
            savePrefsMethod.Invoke(null, new object[] { null });
        }

        Console.WriteLine("audit_fix_regression_checks=" + checks + " ok");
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
