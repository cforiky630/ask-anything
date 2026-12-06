using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Product zoom grows the full image window. An external resize must preserve its
// pixel scale, and resetting zoom must restore the complete original dimensions.
internal static class ZoomSmoke
{
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type type = app.GetType("AskEverywhere.CapturePreviewForm", true);
        MethodInfo setZoom = type.GetMethod("SetZoom", BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo contentRect = type.GetMethod("ContentRect", BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo reset = type.GetMethod("ResetZoom", BindingFlags.Public | BindingFlags.Instance);

        var cases = new[] {
            new Size(3000, 9), new Size(7, 1600), new Size(900, 600),
            new Size(120, 3000), new Size(64, 20), new Size(8, 8),
            new Size(8, 70), new Size(70, 8)
        };
        int frames = 0;
        foreach (Size source in cases)
        {
            using (var image = new Bitmap(source.Width, source.Height))
            {
                using (Graphics g = Graphics.FromImage(image)) g.Clear(Color.SteelBlue);
                var form = (Form)Activator.CreateInstance(type, new object[] {
                    image, new Rectangle(200, 200, source.Width, source.Height), new Action(() => { }) });
                form.Show();
                Application.DoEvents();
                bool narrow = source.Width <= 100 && source.Height <= 100;
                if (narrow)
                {
                    var initial = (Rectangle)contentRect.Invoke(form, null);
                    Console.WriteLine("initial source=" + source + " client=" + form.ClientSize + " content=" + initial);
                    if (form.ClientSize != source || initial != new Rectangle(Point.Empty, source)) return 7;
                    if (form.OwnedForms.Length != 1) return 9;
                    Form toolbar = form.OwnedForms[0];
                    if (Math.Abs(form.Left + form.Width / 2 - (toolbar.Left + toolbar.Width / 2)) > 1) return 10;
                    if (!ImageFillsClient(form)) return 8;
                }
                double expected = source.Width / (double)source.Height;
                double[] zooms = { 2.0, 0.5, 4.0, 0.15, 1.0, 1.16, 3.3 };
                foreach (double z in zooms)
                {
                    setZoom.Invoke(form, new object[] { z, new Point(form.Left + form.Width / 2, form.Top + form.Height / 2) });
                    Application.DoEvents();
                    Rectangle content = (Rectangle)contentRect.Invoke(form, null);
                    if (content.Width <= 0 || content.Height <= 0) { Console.WriteLine("empty content"); return 1; }
                    if (narrow && (content.Location != Point.Empty || form.ClientSize != content.Size)) return 11;
                    double ideal = content.Width / expected;
                    double errorPixels = Math.Min(Math.Abs(content.Width - content.Height * expected),
                        Math.Abs(content.Height - ideal));
                    frames++;
                    if (errorPixels > 1.5)
                    {
                        Console.WriteLine("source=" + source + " zoom=" + z + " content=" + content +
                            " ideal_height=" + Math.Round(ideal, 2));
                        return 2;
                    }
                }
                // A size change from outside clips the view, it does not rescale the image.
                Rectangle before = (Rectangle)contentRect.Invoke(form, null);
                form.Size = new Size(520, 520);
                Application.DoEvents();
                Rectangle after = (Rectangle)contentRect.Invoke(form, null);
                Console.WriteLine("source=" + source + " 520x520 content=" + after + " before=" + before.Size);
                if (after.Size != before.Size) { Console.WriteLine("content was rescaled by the window"); return 3; }
                reset.Invoke(form, null);
                Application.DoEvents();
                Rectangle resetContent = (Rectangle)contentRect.Invoke(form, null);
                if (resetContent.Width != source.Width || resetContent.Height != source.Height) return 4;
                if (narrow && (resetContent.Location != Point.Empty || form.ClientSize != source || !ImageFillsClient(form))) return 12;
                form.Close();
                form.Dispose();
            }
        }

        // Anchored zoom: the image pixel under the pointer must stay under it even when
        // the window is clamped by the desktop.
        using (var image = new Bitmap(900, 600))
        {
            using (Graphics g = Graphics.FromImage(image)) g.Clear(Color.SteelBlue);
            var form = (Form)Activator.CreateInstance(type, new object[] {
                image, new Rectangle(300, 300, 900, 600), new Action(() => { }) });
            form.Show();
            Application.DoEvents();
            Point anchor = form.PointToScreen(new Point(450, 300));
            setZoom.Invoke(form, new object[] { 2.0, anchor });
            Application.DoEvents();
            Rectangle content = (Rectangle)contentRect.Invoke(form, null);
            Console.WriteLine("zoom2 content=" + content + " window=" + form.Bounds);
            if (content.Width != 1800 || content.Height != 1200) { Console.WriteLine("capture was scaled down to the window"); return 5; }
            double u = (anchor.X - (form.Left + content.X)) / 2.0;
            double v = (anchor.Y - (form.Top + content.Y)) / 2.0;
            Console.WriteLine("anchor_image_point=" + Math.Round(u, 1) + "," + Math.Round(v, 1));
            if (Math.Abs(u - 450) > 2 || Math.Abs(v - 300) > 2) return 6;
            form.Close();
            form.Dispose();
        }

        Console.WriteLine("frames_checked=" + frames);
        return 0;
    }

    private static bool ImageFillsClient(Form form)
    {
        form.Update();
        DwmFlush();
        Size size = form.ClientSize;
        using (var frame = new Bitmap(size.Width, size.Height))
        {
            using (Graphics graphics = Graphics.FromImage(frame))
                graphics.CopyFromScreen(form.PointToScreen(Point.Empty), Point.Empty, size);
            for (int y = 1; y < size.Height - 1; y++)
                for (int x = 1; x < size.Width - 1; x++)
                    if (frame.GetPixel(x, y).ToArgb() != Color.SteelBlue.ToArgb()) return false;
            return true;
        }
    }
}
