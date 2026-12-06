using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class TranslateSmoke
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static bool selectionPreviewRequested;
    private static string selectionReceivedAction;

    private static void OnSelectionPreview<TAction>(Bitmap bmp, Rectangle rect, TAction action)
    {
        if (bmp != null)
        {
            selectionPreviewRequested = true;
            selectionReceivedAction = action.ToString();
            bmp.Dispose();
        }
    }

    private static void Pump(int ms)
    {
        var watch = Stopwatch.StartNew();
        do { Application.DoEvents(); Thread.Sleep(15); } while (watch.ElapsedMilliseconds < ms);
    }

    private static bool VerifyTextOnlyBlur(Type previewType, Form preview, Size size)
    {
        FieldInfo blurField = previewType.GetField("blurOriginal", Any);
        FieldInfo blocksField = previewType.GetField("translationBlocks", Any);
        var previousBlur = blurField.GetValue(preview);
        var blocks = (System.Collections.IList)blocksField.GetValue(preview);
        var line = (Rectangle)blocks[0].GetType().GetField("Bounds", Any).GetValue(blocks[0]);
        var textPoint = new Point(line.Left + line.Width / 2, line.Top + line.Height / 2);
        var content = new Rectangle(Point.Empty, size);
        MethodInfo draw = previewType.GetMethod("DrawBlurLoading", Any);
        using (var blur = new Bitmap(size.Width, size.Height))
        using (var frame = new Bitmap(size.Width, size.Height))
        {
            using (Graphics g = Graphics.FromImage(blur)) g.Clear(Color.Black);
            using (Graphics g = Graphics.FromImage(frame)) g.Clear(Color.White);
            try
            {
                blurField.SetValue(preview, blur);
                using (Graphics g = Graphics.FromImage(frame))
                {
                    // Before OCR provides bounds the effect must leave every pixel alone.
                    blocksField.SetValue(preview, null);
                    draw.Invoke(preview, new object[] { g, content, content });
                }
                if (frame.GetPixel(textPoint.X, textPoint.Y).ToArgb() != Color.White.ToArgb()) return false;

                blocksField.SetValue(preview, blocks);
                using (Graphics g = Graphics.FromImage(frame))
                    draw.Invoke(preview, new object[] { g, content, content });
                return frame.GetPixel(textPoint.X, textPoint.Y).R < 128 &&
                    frame.GetPixel(size.Width - 2, size.Height - 2).ToArgb() == Color.White.ToArgb();
            }
            finally
            {
                blurField.SetValue(preview, previousBlur);
                blocksField.SetValue(preview, blocks);
            }
        }
    }

    private static bool VerifyMixedOverlay(Assembly app, Type translatorType)
    {
        var chinese = new Rectangle(20, 38, 245, 24);
        var english = new Rectangle(20, 12, 245, 24);
        using (var image = new Bitmap(330, 100))
        {
            using (Graphics g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                g.DrawString("Click the button to save the selected area.", SystemFonts.DefaultFont, Brushes.Black, english.Location);
                g.DrawString("请检查当前配置和文件权限。", SystemFonts.DefaultFont, Brushes.Black, chinese.Location);
            }

            Type readType = app.GetType("AskEverywhere.OcrRead", true);
            Type blockType = app.GetType("AskEverywhere.OcrBlock", true);
            FieldInfo blocksField = readType.GetField("Blocks", Any);
            var read = Activator.CreateInstance(readType);
            var blocks = (System.Collections.IList)Activator.CreateInstance(blocksField.FieldType);
            blocksField.SetValue(read, blocks);
            var zh = Activator.CreateInstance(blockType);
            blockType.GetField("Text", Any).SetValue(zh, "请检查当前配置和文件权限。");
            blockType.GetField("Bounds", Any).SetValue(zh, chinese);
            blocks.Add(zh);
            MethodInfo translate = translatorType.GetMethod("TranslateImageAsync", Any);
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                try
                {
                    translate.Invoke(null, new object[] { image, read, cancellation.Token });
                    return false;
                }
                catch (TargetInvocationException ex)
                {
                    if (!(ex.InnerException is OperationCanceledException)) throw;
                }
            }
            var unsupported = (Task<Bitmap>)translate.Invoke(null, new object[] { image, read, CancellationToken.None });
            using (Bitmap result = unsupported.GetAwaiter().GetResult())
                if (result != null) return false;

            var en = Activator.CreateInstance(blockType);
            blockType.GetField("Text", Any).SetValue(en, "Click the button to save the selected area.");
            blockType.GetField("Bounds", Any).SetValue(en, english);
            blocks.Add(en);
            var mixed = (Task<Bitmap>)translate.Invoke(null, new object[] { image, read, CancellationToken.None });
            using (Bitmap result = mixed.GetAwaiter().GetResult())
            {
                if (result == null) return false;
                for (int y = chinese.Top; y < chinese.Bottom; y++)
                    for (int x = chinese.Left; x < chinese.Right; x++)
                        if (result.GetPixel(x, y) != image.GetPixel(x, y)) return false;
            }
            return true;
        }
    }

    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        int result = 1;
        using (var context = new ApplicationContext())
        {
            EventHandler run = null;
            run = (sender, args) =>
            {
                Application.Idle -= run;
                try { result = RunChecks(); }
                catch (Exception error) { Console.Error.WriteLine(error); }
                finally { context.ExitThread(); }
            };
            Application.Idle += run;
            Application.Run(context);
        }
        return result;
    }

    private static int RunChecks()
    {
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");

        // 1. Settings stay in user data, or the runner's isolated data directory.
        Type prefType = app.GetType("AskEverywhere.AppPreferences", true);
        string settingsPath = (string)prefType.GetProperty("FilePath", Any).GetValue(null, null);
        string dataDir = Environment.GetEnvironmentVariable("ASK_EVERYWHERE_DATA_DIR");
        if (string.IsNullOrEmpty(dataDir)) dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AskEverywhere");
        string expectedDir = Path.GetFullPath(dataDir).TrimEnd('\\', '/');
        string actualDir = Path.GetFullPath(Path.GetDirectoryName(settingsPath)).TrimEnd('\\', '/');
        Console.WriteLine("user_settings_path=" + settingsPath);
        if (!string.Equals(expectedDir, actualDir, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Settings file is not in the data directory: " + actualDir + " vs " + expectedDir);
            return 1;
        }

        // 2. Prewarm and verify batched offline translation speed & accuracy.
        Type translatorType = app.GetType("AskEverywhere.LocalTranslator", true);
        MethodInfo translate = translatorType.GetMethod("Translate", Any);
        object zhRes = translate.Invoke(null, new object[] { "将配置文件保存到软件目录下，保持软件的绿色与可移植性。", CancellationToken.None });
        if ((bool)zhRes.GetType().GetProperty("HasEnglish", Any).GetValue(zhRes, null) ||
            translatorType.GetField("engine", Any).GetValue(null) != null) return 3;
        translatorType.GetMethod("Prewarm", Any).Invoke(null, null);

        var sw = Stopwatch.StartNew();
        object enRes = translate.Invoke(null, new object[] {
            "Click the button on the toolbar to extract text or translate offline.\nCopy the selected region to clipboard.",
            CancellationToken.None
        });
        sw.Stop();
        string enText = (string)enRes.GetType().GetProperty("Text", Any).GetValue(enRes, null);
        Console.WriteLine("en->zh (" + sw.ElapsedMilliseconds + " ms):\n" + enText);
        if (string.IsNullOrWhiteSpace(enText) || !(bool)enRes.GetType().GetProperty("HasEnglish", Any).GetValue(enRes, null)) return 2;

        object mixed = translate.Invoke(null, new object[] {
            "保存当前设置。 Click the button on the toolbar to extract text.\n2026-11-09\n请检查 CPU 温度。",
            CancellationToken.None
        });
        string mixedText = (string)mixed.GetType().GetProperty("Text", Any).GetValue(mixed, null);
        if (!mixedText.StartsWith("保存当前设置。") || mixedText.Contains("Click the button") ||
            !mixedText.Contains("2026-11-09") || !mixedText.EndsWith("请检查 CPU 温度。")) return 17;
        if (!VerifyMixedOverlay(app, translatorType)) return 20;

        // 3. Verify ResultCard in-place translation and 1-click toggle back to original.
        Type kindType = app.GetType("AskEverywhere.ResultKind", true);
        Type cardType = app.GetType("AskEverywhere.ResultCard", true);
        using (var card = (Form)Activator.CreateInstance(cardType, new object[] { Enum.Parse(kindType, "Extraction"), "识别文字", null, new Action(() => { }) }))
        {
            card.Show();
            cardType.GetMethod("SetExtractedText", Any).Invoke(card, new object[] { "Artificial intelligence is transforming software development." });
            Pump(60);
            var status = (Label)cardType.GetField("status", Any).GetValue(card);
            var translateButton = (Control)cardType.GetField("translate", Any).GetValue(card);
            var task = (Task)cardType.GetMethod("ToggleTranslateAsync", Any).Invoke(card, null);
            if (status.Text.Length != 0 || translateButton.Enabled) return 14;
            while (!task.IsCompleted) Pump(25);
            task.GetAwaiter().GetResult();
            if (!translateButton.Enabled) return 15;
            Pump(60);
            string translatedCardText = (string)cardType.GetProperty("ResultText", Any).GetValue(card, null);
            Console.WriteLine("card_translated=" + translatedCardText);
            if (string.IsNullOrWhiteSpace(translatedCardText) || translatedCardText.Contains("Artificial")) return 4;

            // Toggle back to original text
            var translatedView = (RichTextBox)cardType.GetField("view", Any).GetValue(card);
            translatedView.Select(0, Math.Min(4, translatedView.TextLength));
            var restoreTask = (Task)cardType.GetMethod("ToggleTranslateAsync", Any).Invoke(card, null);
            while (!restoreTask.IsCompleted) Pump(25);
            Pump(40);
            string restoredText = (string)cardType.GetProperty("ResultText", Any).GetValue(card, null);
            Console.WriteLine("card_restored=" + restoredText);
            if (restoredText != "Artificial intelligence is transforming software development.") return 5;
            cardType.GetMethod("SetExtractedText", Any).Invoke(card, new object[] { "只含中文的识别结果" });
            var unsupported = (Task)cardType.GetMethod("ToggleTranslateAsync", Any).Invoke(card, null);
            while (!unsupported.IsCompleted) Pump(25);
            unsupported.GetAwaiter().GetResult();
            if (status.Text != "未找到可翻译的英文" ||
                (string)cardType.GetProperty("ResultText", Any).GetValue(card, null) != "只含中文的识别结果") return 18;
            card.Close();
        }

        // 4. Verify in-image translation on CapturePreviewForm (toolbar Translate button) + toggle back to original image.
        Type previewType = app.GetType("AskEverywhere.CapturePreviewForm", true);
        var sampleBmp = new Bitmap(520, 140);
        using (Graphics g = Graphics.FromImage(sampleBmp))
        {
            g.Clear(Color.White);
            using (var font = new Font("Segoe UI", 16f, FontStyle.Regular))
            {
                g.DrawString("Artificial intelligence transforms", font, Brushes.Black, new PointF(20, 24));
                g.DrawString("software development and productivity.", font, Brushes.Black, new PointF(20, 68));
            }
        }
        using (var preview = (Form)Activator.CreateInstance(previewType, new object[] {
            sampleBmp, new Rectangle(120, 120, 520, 140), new Action(() => { })
        }))
        {
            preview.Show();
            Pump(80);
            var extractTask = (Task)previewType.GetMethod("ExtractAsync", Any).Invoke(preview, null);
            FieldInfo pendingOcr = previewType.GetField("pendingOcr", Any);
            object pending = pendingOcr.GetValue(preview);
            var imgTask = (Task)previewType.GetMethod("TranslateAsync", Any).Invoke(preview, null);
            if (pending == null || !ReferenceEquals(pending, pendingOcr.GetValue(preview))) return 19;
            if (previewType.GetField("animTimer", Any) != null) return 9;
            while (!imgTask.IsCompleted || !extractTask.IsCompleted) Pump(25);
            imgTask.GetAwaiter().GetResult();
            extractTask.GetAwaiter().GetResult();
            if (previewType.GetField("blurOriginal", Any).GetValue(preview) != null) return 10;
            bool showingTranslated = (bool)previewType.GetField("showingTranslatedImage", Any).GetValue(preview);
            var toolbar = previewType.GetField("toolbar", Any).GetValue(preview);
            bool toolbarActive = (bool)toolbar.GetType().GetProperty("TranslateActive", Any).GetValue(toolbar, null);
            var translatedBmp = (Bitmap)previewType.GetField("translatedImage", Any).GetValue(preview);
            Console.WriteLine("in_image_translated=" + showingTranslated + " toolbar_active=" + toolbarActive + " has_bmp=" + (translatedBmp != null));
            if (!showingTranslated || !toolbarActive || translatedBmp == null) return 6;
            if (!VerifyTextOnlyBlur(previewType, preview, sampleBmp.Size)) return 16;

            // Toggling between the original and cached translation completes synchronously.
            var toggleBackTask = (Task)previewType.GetMethod("TranslateAsync", Any).Invoke(preview, null);
            if (!toggleBackTask.IsCompleted) return 11;
            toggleBackTask.GetAwaiter().GetResult();
            bool afterToggle = (bool)previewType.GetField("showingTranslatedImage", Any).GetValue(preview);
            bool toolbarAfter = (bool)toolbar.GetType().GetProperty("TranslateActive", Any).GetValue(toolbar, null);
            Console.WriteLine("in_image_restored=" + (!afterToggle) + " toolbar_active=" + toolbarAfter);
            if (afterToggle || toolbarAfter) return 7;

            var toggleTranslatedTask = (Task)previewType.GetMethod("TranslateAsync", Any).Invoke(preview, null);
            if (!toggleTranslatedTask.IsCompleted) return 12;
            toggleTranslatedTask.GetAwaiter().GetResult();
            if (!(bool)previewType.GetField("showingTranslatedImage", Any).GetValue(preview) ||
                !ReferenceEquals(translatedBmp, previewType.GetField("translatedImage", Any).GetValue(preview))) return 13;
            preview.Close();
        }

        // 5. Pasted text uses the same English-only rules and never needs screenshot OCR.
        foreach (string pasted in new[] { "请检查文件权限。", "Please verify the file permissions." })
        {
            using (var preview = (Form)Activator.CreateInstance(previewType, new object[] {
                new Bitmap(420, 140), new Rectangle(120, 120, 420, 140), new Action(() => { }), null, pasted
            }))
            {
                preview.Show();
                var task = (Task)previewType.GetMethod("TranslateAsync", Any).Invoke(preview, null);
                while (!task.IsCompleted) Pump(25);
                task.GetAwaiter().GetResult();
                bool translated = (bool)previewType.GetField("showingTranslatedImage", Any).GetValue(preview);
                if (translated != pasted.StartsWith("Please", StringComparison.Ordinal) ||
                    previewType.GetField("cachedOcrRead", Any).GetValue(preview) != null) return 21;
                preview.Close();
            }
        }

        // 6. Verify clicking Translate in SelectionForm hands off CaptureAction.Translate.
        Type selType = app.GetType("AskEverywhere.SelectionForm", true);
        Type actionType = app.GetType("AskEverywhere.CaptureAction", true);
        object translateAction = Enum.Parse(actionType, "Translate");
        selectionPreviewRequested = false;
        selectionReceivedAction = "";
        var screenRect = new Rectangle(0, 0, 800, 600);
        var pickRect = new Rectangle(100, 100, 300, 150);
        using (var screenBmp = new Bitmap(800, 600))
        using (var selForm = (Form)Activator.CreateInstance(selType, new object[] {
            screenRect, (Bitmap)screenBmp.Clone(), new System.Collections.Generic.List<Rectangle> { pickRect }, new Point(200, 200), pickRect
        }))
        {
            EventInfo evt = selType.GetEvent("PreviewRequested", Any);
            MethodInfo genericMethod = typeof(TranslateSmoke).GetMethod("OnSelectionPreview", Any).MakeGenericMethod(actionType);
            Delegate handler = Delegate.CreateDelegate(evt.EventHandlerType, genericMethod);
            evt.AddEventHandler(selForm, handler);
            selForm.Show();
            Pump(40);
            typeof(Control).GetMethod("OnMouseDown", Any).Invoke(selForm, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 200, 200, 0) });
            typeof(Control).GetMethod("OnMouseUp", Any).Invoke(selForm, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 200, 200, 0) });
            Pump(40);
            selType.GetMethod("PerformAction", Any).Invoke(selForm, new object[] { translateAction });
            Pump(40);
            Console.WriteLine("selection_translate_handoff=" + selectionPreviewRequested + " action=" + selectionReceivedAction);
            if (!selectionPreviewRequested || selectionReceivedAction != "Translate") return 8;
        }

        Console.WriteLine("translate smoke ok");
        return 0;
    }
}
