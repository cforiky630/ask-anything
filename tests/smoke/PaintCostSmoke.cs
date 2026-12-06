using System;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Measure fresh zoom work separately from repeated paints that should hit the cache.
internal static class PaintCostSmoke
{
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [STAThread]
    private static int Main()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type type = app.GetType("AskEverywhere.CapturePreviewForm", true);
        MethodInfo setZoom = type.GetMethod("SetZoom", BindingFlags.NonPublic | BindingFlags.Instance);

        using (var image = new Bitmap(3000, 2000))
        {
            using (Graphics g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new Rectangle(0, 0, 3000, 2000), Color.SteelBlue, Color.White, 45f))
                    g.FillRectangle(brush, 0, 0, 3000, 2000);
                using (var font = new Font("Segoe UI", 48))
                {
                    for (int i = 0; i < 20; i++)
                        g.DrawString("line " + i, font, Brushes.Black, 60, 40 + i * 90);
                }
            }
            var form = (Form)Activator.CreateInstance(type, new object[] {
                image, new Rectangle(100, 100, 3000, 2000), new Action(() => { }) });
            form.Show();
            Application.DoEvents();
            System.Threading.Thread.Sleep(200);
            Application.DoEvents();

            foreach (double z in new[] { 1.0, 1.5, 2.0, 0.6 })
            {
                var resize=Stopwatch.StartNew();
                setZoom.Invoke(form, new object[] { z, form.PointToScreen(new Point(form.Width / 2, form.Height / 2)) });
                resize.Stop();
                Application.DoEvents();
                // Straight after the step: this is what the wheel feels.
                form.Refresh();
                var during = Stopwatch.StartNew();
                const int frames = 12;
                for (int i = 0; i < frames; i++) form.Refresh();
                during.Stop();
                // After the settle pass: the sharp frame the user ends up looking at.
                System.Threading.Thread.Sleep(320);
                Application.DoEvents();
                form.Refresh();
                var settled = Stopwatch.StartNew();
                for (int i = 0; i < frames; i++) form.Refresh();
                settled.Stop();
                Console.WriteLine("zoom=" + z.ToString("0.0") + " window=" + form.Size +
                    " zoom_ms=" + Math.Round(resize.Elapsed.TotalMilliseconds, 2) +
                    " cached_refresh_ms=" + Math.Round(during.Elapsed.TotalMilliseconds / frames, 3) +
                    " settled_refresh_ms=" + Math.Round(settled.Elapsed.TotalMilliseconds / frames, 3));
            }
            form.Close();
            form.Dispose();
        }

        // The wheel handler must only queue work: twenty notches should cost far less
        // than twenty full repaints.
        using (var image = new Bitmap(3000, 2000))
        {
            using (Graphics g = Graphics.FromImage(image)) g.Clear(Color.SteelBlue);
            var form = (Form)Activator.CreateInstance(type, new object[] {
                image, new Rectangle(100, 100, 900, 600), new Action(() => { }) });
            form.Show();
            Application.DoEvents();
            System.Threading.Thread.Sleep(120);
            Application.DoEvents();
            MethodInfo wheel = typeof(Control).GetMethod("OnMouseWheel", BindingFlags.Instance | BindingFlags.NonPublic);
            Point at = new Point(form.Width / 2, form.Height / 2);
            var burst = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
                wheel.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.None, 0, at.X, at.Y, 120) });
            burst.Stop();
            Console.WriteLine("wheel_burst_20_notches_ms=" + Math.Round(burst.Elapsed.TotalMilliseconds, 2));
            form.Close();
            form.Dispose();
        }
        return 0;
    }
}
