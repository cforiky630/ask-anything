using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.Versioning;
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
