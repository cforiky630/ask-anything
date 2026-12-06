using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

// The toolbar appears on the first pick and follows every editable selection change.
internal static class AdjustSmoke
{
    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type type = app.GetType("AskEverywhere.SelectionForm", true);
        MethodInfo down = typeof(Control).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo move = typeof(Control).GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo up = typeof(Control).GetMethod("OnMouseUp", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo key = typeof(Control).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo crop = type.GetMethod("CropSelection", BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo selectTool = type.GetMethod("SelectTool", BindingFlags.NonPublic | BindingFlags.Instance);
        Type toolType = type.GetNestedType("AnnoTool", BindingFlags.NonPublic);
        FieldInfo selection = type.GetField("selection", BindingFlags.NonPublic | BindingFlags.Instance);

        var screen = new Rectangle(0, 0, 1200, 900);
        var card = new Rectangle(100, 100, 800, 500);
        using (var image = new Bitmap(screen.Width, screen.Height))
        using (var mosaic = new Bitmap(screen.Width, screen.Height))
        {
            using (Graphics graphics = Graphics.FromImage(image))
            {
                graphics.Clear(Color.White);
                for (int x = 250; x < 400; x += 2) graphics.DrawLine(Pens.Black, x, 215, x, 275);
            }
            var form = (Form)Activator.CreateInstance(type, new object[] {
                screen, (Bitmap)image.Clone(), new List<Rectangle> { card }, new Point(300, 300), card });
            form.Show();
            Application.DoEvents();

            // A plain click picks the card and leaves it editable.
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 300, 300, 0) });
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 300, 300, 0) });
            Application.DoEvents();
            Rectangle picked = (Rectangle)selection.GetValue(form);
            Console.WriteLine("picked=" + picked);
            if (picked != card) return 1;
            if (form.OwnedForms.Length != 1 || !form.OwnedForms[0].Visible) return 2;
            Form toolbar = form.OwnedForms[0];

            selectTool.Invoke(form, new[] { Enum.Parse(toolType, "Mosaic") });
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 260, 245, 0) });
            move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 0, 390, 245, 0) });
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 390, 245, 0) });
            selectTool.Invoke(form, new[] { Enum.Parse(toolType, "None") });
            using (var exported = (Bitmap)crop.Invoke(form, new object[] { null }))
            using (Graphics graphics = Graphics.FromImage(mosaic))
                graphics.DrawImageUnscaled(exported, picked.Location);

            // Drag the right edge outwards.
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, card.Right, 350, 0) });
            move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 0, card.Right + 60, 350, 0) });
            if (!toolbar.Visible || toolbar.Right != card.Right + 60) return 10;
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, card.Right + 60, 350, 0) });
            Application.DoEvents();
            Rectangle widened = (Rectangle)selection.GetValue(form);
            Console.WriteLine("after right edge=" + widened);
            if (widened.Width != card.Width + 60 || widened.Height != card.Height) return 3;

            // Drag the bottom-right corner.
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, widened.Right, widened.Bottom, 0) });
            move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 0, widened.Right + 40, widened.Bottom + 30, 0) });
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, widened.Right + 40, widened.Bottom + 30, 0) });
            Application.DoEvents();
            Rectangle cornered = (Rectangle)selection.GetValue(form);
            Console.WriteLine("after corner=" + cornered);
            if (cornered.Width != widened.Width + 40 || cornered.Height != widened.Height + 30) return 4;

            // Move the whole rectangle.
            Point inside = new Point(cornered.Left + 20, cornered.Top + 20);
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, inside.X, inside.Y, 0) });
            move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 0, inside.X + 25, inside.Y + 15, 0) });
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, inside.X + 25, inside.Y + 15, 0) });
            Application.DoEvents();
            Rectangle moved = (Rectangle)selection.GetValue(form);
            Console.WriteLine("after move=" + moved);
            if (moved.Left != cornered.Left + 25 || moved.Top != cornered.Top + 15) return 5;
            if (moved.Size != cornered.Size) { Console.WriteLine("move changed the size"); return 6; }
            CheckMosaic(crop, form, moved, image, mosaic, true);

            // Arrows nudge by one pixel, Shift by ten.
            key.Invoke(form, new object[] { new KeyEventArgs(Keys.Right) });
            key.Invoke(form, new object[] { new KeyEventArgs(Keys.Shift | Keys.Down) });
            Application.DoEvents();
            Rectangle nudged = (Rectangle)selection.GetValue(form);
            Console.WriteLine("after arrows=" + nudged);
            if (nudged.Left != moved.Left + 1 || nudged.Top != moved.Top + 10) return 7;
            if (toolbar.Right != nudged.Right || toolbar.Top != nudged.Bottom + 8) return 11;
            CheckMosaic(crop, form, nudged, image, mosaic, true);

            // Drag beyond the monitor without moving the opposite edge. The mouse-up
            // position is authoritative even when the last move was coalesced.
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, nudged.Right, 350, 0) });
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, screen.Right + 40, 350, 0) });
            Rectangle clipped = (Rectangle)selection.GetValue(form);
            if (clipped.Left != nudged.Left || clipped.Right != screen.Right || toolbar.Right != screen.Right) return 12;

            using (var imageToExport = (Bitmap)crop.Invoke(form, new object[] { null }))
                if (imageToExport.Size != clipped.Size) return 8;

            // Resize the top-left corner and nudge against the right edge of the screen.
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, clipped.Left, clipped.Top, 0) });
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, clipped.Left + 8, clipped.Top + 5, 0) });
            Rectangle resized = (Rectangle)selection.GetValue(form);
            if (resized.Left != clipped.Left + 8 || resized.Top != clipped.Top + 5) return 13;
            key.Invoke(form, new object[] { new KeyEventArgs(Keys.Right) });
            if ((Rectangle)selection.GetValue(form) != resized) return 14;
            CheckMosaic(crop, form, resized, image, mosaic, true);
            key.Invoke(form, new object[] { new KeyEventArgs(Keys.Control | Keys.Z) });
            CheckMosaic(crop, form, resized, image, mosaic, false);

            key.Invoke(toolbar, new object[] { new KeyEventArgs(Keys.Escape) });
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while ((!form.IsDisposed || !toolbar.IsDisposed) && wait.ElapsedMilliseconds < 400)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(15);
            }
            if (!form.IsDisposed || !toolbar.IsDisposed) return 9;
            form.Dispose();
        }
        Console.WriteLine("adjust ok");
        return 0;
    }

    private static void CheckMosaic(MethodInfo crop, Form form, Rectangle bounds, Bitmap original, Bitmap mosaic, bool applied)
    {
        int changed = 0;
        using (var image = (Bitmap)crop.Invoke(form, new object[] { null }))
        {
            for (int y = 241; y <= 249; y++)
            {
                for (int x = 265; x <= 385; x++)
                {
                    Color before = original.GetPixel(x, y);
                    Color masked = mosaic.GetPixel(x, y);
                    if (before != masked) changed++;
                    if (image.GetPixel(x - bounds.Left, y - bounds.Top) != (applied ? masked : before))
                        throw new InvalidOperationException("selection adjustment changed which pixels the mosaic covers");
                }
            }
        }
        if (changed == 0) throw new InvalidOperationException("test stroke did not cover any original pixels");
    }
}
