using System;
using System.Drawing;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

// The preview must not hold a lock on the capture: recognition and the question path
// clone that bitmap, and GDI+ fails if it is still locked by the renderer.
internal static class PreviewLifecycleSmoke
{
    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type type = app.GetType("AskEverywhere.CapturePreviewForm", true);
        MethodInfo extract = type.GetMethod("ExtractAsync");
        Type cardType = app.GetType("AskEverywhere.ResultCard", true);

        using (var image = new Bitmap(420, 140))
        {
            using (Graphics g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                using (var font = new Font("Arial", 34, FontStyle.Bold))
                    g.DrawString("HELLO 42", font, Brushes.Black, 10, 40);
            }
            var form = (Form)Activator.CreateInstance(type, new object[] {
                image, new Rectangle(200, 200, 420, 140), new Action(() => { }) });
            form.Show();
            Application.DoEvents();
            System.Threading.Thread.Sleep(120);
            Application.DoEvents();

            // The capture must stay cloneable while the preview is alive.
            try
            {
                using (Bitmap probe = (Bitmap)image.Clone()) { }
                image.Save("preview-save-probe.png", System.Drawing.Imaging.ImageFormat.Png);
                Console.WriteLine("clone_and_save=ok");
            }
            catch (Exception ex)
            {
                Console.WriteLine("capture is locked: " + ex.GetBaseException().Message);
                return 1;
            }

            // Recognition clones the bitmap on the way in, so this exercises the same path.
            var task = (System.Threading.Tasks.Task)extract.Invoke(form, null);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!task.IsCompleted && watch.ElapsedMilliseconds < 30000)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }
            if (task.IsFaulted)
            {
                Console.WriteLine("extract failed: " + task.Exception.GetBaseException().Message);
                return 2;
            }
            object card = type.GetField("attachedCard", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(form);
            string text = (string)cardType.GetProperty("ResultText").GetValue(card, null);
            Console.WriteLine("extracted=" + text.Replace("\r", " ").Replace("\n", " "));
            if (!text.Contains("HELLO")) return 3;

            const string literal = "    # Hello  world\n北京 上海  广州\n\tconst name  = value;";
            cardType.GetMethod("SetExtractedText").Invoke(card, new object[] { literal });
            var plain = (RichTextBox)cardType.GetField("view", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(card);
            if (!plain.Visible || plain.Text.Replace("\r\n", "\n") != literal ||
                (string)cardType.GetProperty("ResultText").GetValue(card, null) != literal) return 4;
            type.GetMethod("OpenQuestion").Invoke(form, null);
            var bar = (Form)type.GetField("questionBar", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            if (bar == null || !bar.Visible || !plain.Visible) return 5;
            if ((string)cardType.GetProperty("ResultText").GetValue(card, null) != literal) return 6;

            form.Close();
            form.Dispose();
        }
        Console.WriteLine("preview lifecycle ok");
        return 0;
    }
}
