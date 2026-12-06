using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class OverlaySmoke
{
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    private const int MouseMove = 0x200;
    private const int LeftDown = 0x201;
    private const int LeftUp = 0x202;

    private static void Mouse(Form form, int message, int x, int y)
    {
        SendMessage(form.Handle, message, new IntPtr(message == LeftUp ? 0 : 1), new IntPtr((y << 16) | (x & 0xffff)));
    }

    [STAThread]
    private static int Main()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        Application.EnableVisualStyles();
        var type = Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.SelectionForm", true);
        int count = 0;
        foreach (Screen screen in Screen.AllScreens)
        {
            using (var image = new Bitmap(screen.Bounds.Width, screen.Bounds.Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(image))
                    g.CopyFromScreen(screen.Bounds.Location, Point.Empty, screen.Bounds.Size);
                int half = screen.Bounds.Width / 2;
                var left = new Rectangle(screen.Bounds.Left, screen.Bounds.Top, half, screen.Bounds.Height);
                var right = new Rectangle(screen.Bounds.Left + half, screen.Bounds.Top, screen.Bounds.Width - half, screen.Bounds.Height);
                var regions = new List<Rectangle> { left, right };
                var initial = new Point(screen.Bounds.Left + 100, screen.Bounds.Top + 100);
                var overlay = (Form)Activator.CreateInstance(type, new object[] { screen.Bounds, (Bitmap)image.Clone(), regions, initial, Rectangle.Empty });
                var hoverField = type.GetField("hover", BindingFlags.Instance | BindingFlags.NonPublic);
                if ((Rectangle)hoverField.GetValue(overlay) != new Rectangle(0, 0, half, screen.Bounds.Height)) return 6;
                overlay.Show();
                Application.DoEvents();
                Console.WriteLine(screen.DeviceName + " expected=" + screen.Bounds + " actual=" + overlay.Bounds);
                bool match = overlay.Bounds == screen.Bounds;
                typeof(Control).GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(overlay, new object[] { new MouseEventArgs(MouseButtons.None, 0, half + 100, 100, 0) });
                if ((Rectangle)hoverField.GetValue(overlay) != new Rectangle(half, 0, screen.Bounds.Width - half, screen.Bounds.Height)) return 7;
                Mouse(overlay, LeftDown, half + 100, 100);
                Mouse(overlay, LeftUp, half + 100, 100);
                if (overlay.OwnedForms.Length != 1 || !overlay.OwnedForms[0].Visible) return 8;
                using (var crop = (Bitmap)type.GetMethod("CropSelection", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(overlay, new object[] { null }))
                    if (crop.Width != screen.Bounds.Width - half) return 9;
                overlay.Close();
                overlay.Dispose();
                if (!match) return 1;
                count++;
            }
        }
        Console.WriteLine("monitor_count=" + count);
        if (count < 2) return 2;

        // Pick on both monitors, then open the question panel directly from the
        // adjusted selection's toolbar on the second monitor.
        var contextType = Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.TrayContext", true);
        var context = (ApplicationContext)Activator.CreateInstance(contextType);
        contextType.GetMethod("StartSelection", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(context, null);
        Application.DoEvents();
        var overlays = (IList)contextType.GetField("selections", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
        if (overlays.Count != count) return 3;
        Screen secondary = null;
        foreach (Screen screen in Screen.AllScreens) if (!screen.Primary) { secondary = screen; break; }
        Form selectedOverlay = null;
        Form primaryOverlay = null;
        foreach (Form overlay in overlays)
        {
            if (overlay.Bounds == secondary.Bounds) selectedOverlay = overlay;
            if (overlay.Bounds == Screen.PrimaryScreen.Bounds) primaryOverlay = overlay;
        }
        if (selectedOverlay == null || primaryOverlay == null) return 4;
        Mouse(primaryOverlay, LeftDown, 100, 100);
        Mouse(primaryOverlay, MouseMove, 420, 300);
        Mouse(primaryOverlay, LeftUp, 420, 300);
        if (primaryOverlay.OwnedForms.Length != 1 || !primaryOverlay.OwnedForms[0].Visible) return 10;
        Form primaryToolbar = primaryOverlay.OwnedForms[0];

        Mouse(selectedOverlay, LeftDown, 100, 100);
        if (primaryToolbar.Visible || selectedOverlay.OwnedForms.Length != 0) return 11;
        Mouse(selectedOverlay, MouseMove, 500, 350);
        Mouse(selectedOverlay, LeftUp, 500, 350);
        if (selectedOverlay.OwnedForms.Length != 1 || !selectedOverlay.OwnedForms[0].Visible) return 12;
        Form toolbar = selectedOverlay.OwnedForms[0];
        if (!secondary.WorkingArea.Contains(toolbar.Bounds)) return 13;
        Point toolbarOrigin = toolbar.Location;
        Mouse(selectedOverlay, LeftDown, 500, 350);
        Mouse(selectedOverlay, MouseMove, 555, 395);
        if (!toolbar.Visible || toolbar.Location == toolbarOrigin) return 14;
        Mouse(selectedOverlay, LeftUp, 560, 400);

        // Click the question icon through the actual WinForms mouse path.
        Type actionType = type.Assembly.GetType("AskEverywhere.CaptureAction", true);
        int askSlot = (int)Enum.Parse(actionType, "Ask");
        var ask = (Rectangle)toolbar.GetType().GetMethod("SlotBounds", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(toolbar, new object[] { askSlot });
        int askX = ask.Left + ask.Width / 2;
        int askY = ask.Top + ask.Height / 2;
        Mouse(toolbar, LeftDown, askX, askY);
        Mouse(toolbar, LeftUp, askX, askY);
        Application.DoEvents();
        Form result = null;
        Type previewType = type.Assembly.GetType("AskEverywhere.CapturePreviewForm", true);
        foreach (Form form in Application.OpenForms) if (form.GetType() == previewType) result = form;
        var expected = new Rectangle(secondary.Bounds.Left + 100, secondary.Bounds.Top + 100, 460, 300);
        if (result == null || result.Bounds != expected || overlays.Count != 0 || toolbar.Owner != result) return 5;
        var previewImage = (Bitmap)previewType.GetField("image", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(result);
        var detail = (Form)previewType.GetField("questionBar", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(result);
        if (previewImage.Size != expected.Size || detail == null || !detail.Visible) return 15;
        Console.WriteLine("secondary_selection_result=" + result.Bounds);
        result.Close();
        context.ExitThread();
        return 0;
    }
}
