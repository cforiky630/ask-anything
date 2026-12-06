using System;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal static class PreviewLayoutSmoke
{
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type previewType = app.GetType("AskEverywhere.CapturePreviewForm", true);
        Rectangle work = Screen.PrimaryScreen.WorkingArea;
        Rectangle selection = new Rectangle(work.Left + 100, work.Top + 100, 300, 200);
        Bitmap image = new Bitmap(300, 200);
        using (Graphics g = Graphics.FromImage(image)) g.Clear(Color.SteelBlue);
        Form preview = (Form)Activator.CreateInstance(previewType, new object[] { image, selection, new Action(() => { }) });
        preview.Show();
        Application.DoEvents();
        Form toolbar = (Form)previewType.GetField("toolbar", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(preview);
        if (preview.Bounds != selection || toolbar == null || !toolbar.Visible || !work.Contains(toolbar.Bounds))
        {
            Console.WriteLine("initial preview=" + preview.Bounds + " expected=" + selection +
                " toolbar=" + (toolbar == null ? "missing" : toolbar.Bounds + " visible=" + toolbar.Visible));
            return 1;
        }
        object surface = toolbar.GetType().GetField("layer", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(toolbar);
        if (surface == null || toolbar.Region != null) return 9;
        var bits = (IntPtr)surface.GetType().GetProperty("Bits").GetValue(surface, null);
        int stride = (int)surface.GetType().GetProperty("Stride").GetValue(surface, null);
        int partial = 0;
        for (int y = 0; y < 24; y++)
            for (int x = 0; x < 24; x++)
            {
                byte alpha = Marshal.ReadByte(bits, y * stride + x * 4 + 3);
                if (alpha > 50 && alpha < 245) partial++;
            }
        byte cornerAlpha = Marshal.ReadByte(bits, 3);
        byte bodyAlpha = Marshal.ReadByte(bits, toolbar.Height / 2 * stride + toolbar.Width / 2 * 4 + 3);
        Console.WriteLine("toolbar_partial_alpha_pixels=" + partial + " corner=" + cornerAlpha + " body=" + bodyAlpha);
        if (partial < 10 || cornerAlpha != 0 || bodyAlpha != 255) return 10;
        if (HitTest(toolbar, new Point(6, 6)) != -1 || HitTest(toolbar, new Point(toolbar.Width / 2, toolbar.Height / 2)) != 1) return 11;
        // The lower half of the strip is interactive, while the soft shadow is transparent.
        if (HitTest(toolbar, new Point(23, toolbar.Height - 12)) != 1 ||
            HitTest(toolbar, new Point(toolbar.Width / 2, toolbar.Height - 2)) != -1) return 13;

        Rectangle backdropBounds = Rectangle.FromLTRB(toolbar.Left - 12, toolbar.Top - 6, toolbar.Right + 12, toolbar.Bottom + 12);
        using (var backdrop = new Form { StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false, Bounds = backdropBounds, BackColor = Color.FromArgb(210, 210, 208) })
        using (var shot = new Bitmap(backdropBounds.Width, backdropBounds.Height))
        {
            backdrop.Show();
            Application.DoEvents();
            Thread.Sleep(80);
            DwmFlush();
            using (Graphics graphics = Graphics.FromImage(shot))
                graphics.CopyFromScreen(backdropBounds.Location, Point.Empty, shot.Size, CopyPixelOperation.SourceCopy);
            // Sample clear sheet below the icons; icon shape/size must not decide
            // whether the layered toolbar is correctly composited over its backdrop.
            Color sheet = shot.GetPixel(12 + toolbar.Width / 2, 6 + toolbar.Height - 10);
            if (shot.GetPixel(12, 6).ToArgb() != backdrop.BackColor.ToArgb() || sheet.R < 235)
            { Console.WriteLine("toolbar composition sheet=" + sheet + " corner=" + shot.GetPixel(12,6) + " backdrop=" + backdrop.BackColor); shot.Save("../visuals/toolbar-composition-failure.png"); return 12; }
        }
        previewType.GetMethod("OpenQuestion").Invoke(preview, null);
        Application.DoEvents();
        Form detail = (Form)previewType.GetField("questionBar", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(preview);
        if (detail == null || !detail.Visible) return 2;
        if (HitTest(detail, new Point(2, detail.Height / 2)) != 10 ||
            HitTest(detail, new Point(detail.Width - 2, detail.Height / 2)) != 11) return 14;
        var input = (TextBox)detail.GetType().GetField("question", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(detail);
        int detailWidth = detail.Width;
        input.Text = "The question box wraps a long question and grows to fit as its width changes.";
        detail.Width = 245;
        int narrowHeight = detail.Height;
        detail.Width = 560;
        if (detail.Height >= narrowHeight) return 15;
        input.Clear();
        detail.Width = detailWidth;
        Point originalDetail = detail.Location;
        using (var shot = new Bitmap(detail.Width, detail.Height))
            detail.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
        MethodInfo down = typeof(Control).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo move = typeof(Control).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo up = typeof(Control).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
        down.Invoke(preview, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 40, 40, 0) });
        move.Invoke(preview, new object[] { new MouseEventArgs(MouseButtons.Left, 0, 125, 75, 0) });
        up.Invoke(preview, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 125, 75, 0) });
        if (preview.Left != selection.Left + 85 || preview.Top != selection.Top + 35)
        { Console.WriteLine("drag preview=" + preview.Location + " expected=" + new Point(selection.Left + 85, selection.Top + 35)); return 3; }
        if (toolbar.Top < preview.Bottom - 10) { Console.WriteLine("toolbar did not follow: " + toolbar.Bounds); return 4; }
        if (detail.Location == originalDetail) { Console.WriteLine("detail did not follow preview"); return 8; }
        Point anchor = preview.PointToScreen(new Point(150, 100));
        MethodInfo wheelStep = typeof(Control).GetMethod("OnMouseWheel", BindingFlags.NonPublic | BindingFlags.Instance);
        FieldInfo zoomField = previewType.GetField("zoom", BindingFlags.NonPublic | BindingFlags.Instance);
        Size frameBefore = preview.Size;
        var timer = Stopwatch.StartNew();
        wheelStep.Invoke(preview, new object[] { new MouseEventArgs(MouseButtons.None, 0, 150, 100, 120) });
        // The wheel only queues a zoom; the timer applies it on the next tick.
        for (int i = 0; i < 60 && (double)zoomField.GetValue(preview) <= 1.0001; i++) { Thread.Sleep(5); Application.DoEvents(); }
        preview.Refresh();
        timer.Stop();
        // Snipaste model: the window itself grows with the zoom.
        if (preview.Width <= frameBefore.Width || preview.Width <= image.Width)
        { Console.WriteLine("window did not grow: " + preview.Size); return 5; }
        Point afterZoom = preview.PointToScreen(new Point((int)Math.Round(150.0 * preview.Width / image.Width),
            (int)Math.Round(100.0 * preview.Height / image.Height)));
        if (Math.Abs(afterZoom.X - anchor.X) > 3 || Math.Abs(afterZoom.Y - anchor.Y) > 3)
        { Console.WriteLine("zoom anchor=" + anchor + " after=" + afterZoom); return 6; }
        Console.WriteLine("wheel_step_latency_ms=" + Math.Round(timer.Elapsed.TotalMilliseconds, 1));        previewType.GetMethod("ResetZoom").Invoke(preview, null);
        if (preview.Size != image.Size) { Console.WriteLine("reset size=" + preview.Size); return 7; }
        Console.WriteLine("wheel_step_latency_ms=" + Math.Round(timer.Elapsed.TotalMilliseconds, 1));
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var kind = app.GetType("AskEverywhere.ResultKind", true);
        var card = (Form)previewType.GetMethod("CreateCard", instance).Invoke(preview,
            new object[] { Enum.Parse(kind, "Extraction"), "OCR" });
        var cardType = card.GetType();
        if (HitTest(card, new Point(2, 2)) != 13 ||
            HitTest(card, new Point(card.Width - 2, card.Height - 2)) != 17) return 16;
        cardType.GetMethod("OnUserSizing", instance).Invoke(card, null);
        card.Size = new Size(470, 170);
        cardType.GetMethod("SetExtractedText", instance).Invoke(card, new object[] { "Recognized text that wraps in the resized result." });
        Application.DoEvents();
        var view = (RichTextBox)cardType.GetField("view", instance).GetValue(card);
        var close = (Control)cardType.GetField("close", instance).GetValue(card);
        if (card.Size != new Size(470, 170) || view.Width <= 400 || close.Right != card.ClientSize.Width - 8) return 17;
        Thread.Sleep(180);
        Application.DoEvents();
        preview.Close();
        Type settingsType = app.GetType("AskEverywhere.SettingsForm", true);
        using (Form settings = (Form)Activator.CreateInstance(settingsType))
        {
            settings.Show();
            Application.DoEvents();
            using (var shot = new Bitmap(settings.Width, settings.Height))
                settings.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
            settingsType.GetMethod("SelectPage", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(settings, new object[] { true });
            Application.DoEvents();
            using (var shot = new Bitmap(settings.Width, settings.Height))
                settings.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
            settings.Close();
        }
        Console.WriteLine("preview=" + selection + " toolbar=" + toolbar.Bounds);
        return 0;
    }

    private static int HitTest(Form window, Point local)
    {
        Point screen = window.PointToScreen(local);
        var packed = new IntPtr((screen.Y << 16) | (screen.X & 0xffff));
        return SendMessage(window.Handle, 0x0084, IntPtr.Zero, packed).ToInt32();
    }
}
