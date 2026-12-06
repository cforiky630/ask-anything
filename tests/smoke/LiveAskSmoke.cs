using System;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

// End to end: real request, streamed deltas, markdown view updated on the UI thread.
// Needs the API key that the app already stored, so it is not part of the default run.
internal static class LiveAskSmoke
{
    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type prefs = app.GetType("AskEverywhere.AppPreferences", true);
        prefs.GetMethod("Load").Invoke(null, null);
        string key = (string)prefs.GetProperty("ApiKey").GetValue(null, null);
        if (string.IsNullOrEmpty(key)) { Console.WriteLine("no stored api key, skipping"); return 0; }

        Type formType = app.GetType("AskEverywhere.CapturePreviewForm", true);
        using (var image = new Bitmap(600, 200))
        {
            using (Graphics g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                using (var font = new Font("Segoe UI", 34, FontStyle.Bold))
                    g.DrawString("2 + 2 = ?", font, Brushes.Black, 20, 70);
            }
            var form = (Form)Activator.CreateInstance(formType, new object[] {
                (Bitmap)image.Clone(), new Rectangle(200, 200, 600, 200), new Action(() => { }) });
            form.Show();
            Application.DoEvents();

            var watch = Stopwatch.StartNew();
            var task = (System.Threading.Tasks.Task)formType.GetMethod("AskAsync").Invoke(form, null);
            while (!task.IsCompleted && watch.ElapsedMilliseconds < 60000)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }
            Application.DoEvents();
            Console.WriteLine("completed=" + task.IsCompleted + " elapsed_ms=" + watch.ElapsedMilliseconds);
            if (task.IsFaulted) { Console.WriteLine("fault: " + task.Exception.GetBaseException().Message); return 1; }
            if (!task.IsCompleted) { Console.WriteLine("timeout"); return 2; }

            object detail = formType.GetField("attachedCard", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(form);
            if (detail == null) { Console.WriteLine("no answer card"); return 3; }
            string text = (string)detail.GetType().GetProperty("ResultText").GetValue(detail, null);
            string status = (string)detail.GetType().GetProperty("Status").GetValue(detail, null);
            Console.WriteLine("status=" + status);
            Console.WriteLine("--- result ---");
            Console.WriteLine(text);
            form.Close();
            form.Dispose();
            if (string.IsNullOrWhiteSpace(text)) return 4;
            if (!text.Contains("4")) { Console.WriteLine("unexpected answer"); return 5; }
        }
        return 0;
    }
}
