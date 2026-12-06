using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Screen level ghost checks for hover transitions and editable selections.
internal static class OverlayGhostSmoke
{
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type type = app.GetType("AskEverywhere.SelectionForm", true);
        MethodInfo down = typeof(Control).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo move = typeof(Control).GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo up = typeof(Control).GetMethod("OnMouseUp", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo leave = typeof(Control).GetMethod("OnMouseLeave", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo hover = type.GetField("hover", BindingFlags.NonPublic | BindingFlags.Instance);
        FieldInfo selection = type.GetField("selection", BindingFlags.NonPublic | BindingFlags.Instance);

        var area = new Rectangle(120, 120, 640, 420);
        var card = new Rectangle(200, 200, 400, 250);
        var left = new Rectangle(160, 180, 160, 120);
        var right = new Rectangle(440, 240, 200, 140);
        using (var image = new Bitmap(area.Width, area.Height))
        {
            using (Graphics g = Graphics.FromImage(image)) g.Clear(Color.Gray);
            using (var form = (Form)Activator.CreateInstance(type, new object[] {
                area, (Bitmap)image.Clone(), new List<Rectangle> { left, right }, new Point(200, 220), left }))
            {
                form.Show();
                Application.DoEvents();
                move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.None, 0, 80, 100, 0) });
                form.Update();

                move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.None, 0, 360, 160, 0) });
                bool switched = MatchesFullRepaint(form, "hover switch");
                leave.Invoke(form, new object[] { EventArgs.Empty });
                bool cleared = (Rectangle)hover.GetValue(form) == Rectangle.Empty;
                Console.WriteLine("hover cleared on leave=" + cleared);
                bool leftClean = MatchesFullRepaint(form, "hover leave");

                move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.None, 0, 80, 100, 0) });
                down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 80, 100, 0) });
                form.Update();
                move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 0, 116, 128, 0) });
                bool dragged = MatchesFullRepaint(form, "hover to custom drag");
                up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 116, 128, 0) });
                bool picked = MatchesFullRepaint(form, "custom drag to editable selection");

                // Click elsewhere without an intervening mouse move. The old selection must
                // disappear and the candidate at the click position must be the one selected.
                down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 360, 160, 0) });
                up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 360, 160, 0) });
                var expected = new Rectangle(right.X - area.X, right.Y - area.Y, right.Width, right.Height);
                bool repicked = (Rectangle)selection.GetValue(form) == expected;
                Console.WriteLine("repicked candidate at click=" + repicked);
                bool repickClean = MatchesFullRepaint(form, "editable selection to another candidate");

                if (!switched || !cleared || !leftClean || !dragged || !picked || !repicked || !repickClean) return 3;
            }
        }

        using (var image = new Bitmap(area.Width, area.Height))
        {
            using (Graphics g = Graphics.FromImage(image)) g.Clear(Color.FromArgb(128, 128, 128));
            var form = (Form)Activator.CreateInstance(type, new object[] {
                area, (Bitmap)image.Clone(), new List<Rectangle> { card }, new Point(300, 300), card });
            form.Show();
            Application.DoEvents();
            System.Threading.Thread.Sleep(150);
            Application.DoEvents();

            // Pick the card, then drag its bottom edge up by 90 px.
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 200, 150, 0) });
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 200, 150, 0) });
            Application.DoEvents();
            Rectangle picked = (Rectangle)selection.GetValue(form);
            Console.WriteLine("picked=" + picked);

            Point edge = new Point(picked.Left + picked.Width / 2, picked.Bottom);
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, edge.X, edge.Y, 0) });
            move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 0, edge.X, edge.Y - 90, 0) });
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, edge.X, edge.Y - 90, 0) });
            Application.DoEvents();
            System.Threading.Thread.Sleep(150);
            Application.DoEvents();
            Rectangle resized = (Rectangle)selection.GetValue(form);
            Console.WriteLine("resized=" + resized);

            if (!MatchesFullRepaint(form, "resize editable selection")) return 1;

            // Move the rectangle away and check the old caption position.
            Point inside = new Point(resized.Left + 30, resized.Top + 30);
            down.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, inside.X, inside.Y, 0) });
            move.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 0, inside.X + 140, inside.Y + 40, 0) });
            up.Invoke(form, new object[] { new MouseEventArgs(MouseButtons.Left, 1, inside.X + 140, inside.Y + 40, 0) });
            Application.DoEvents();
            System.Threading.Thread.Sleep(150);
            Application.DoEvents();
            Console.WriteLine("moved=" + selection.GetValue(form));

            if (!MatchesFullRepaint(form, "move editable selection")) return 2;

            form.Close();
            form.Dispose();
        }
        Console.WriteLine("ghosts ok");
        return 0;
    }

    private static bool MatchesFullRepaint(Form form, string transition)
    {
        using (Bitmap incremental = ReadScreen(form))
        {
            form.Invalidate();
            using (Bitmap complete = ReadScreen(form))
            {
                int differences = 0;
                for (int y = 0; y < incremental.Height; y++)
                    for (int x = 0; x < incremental.Width; x++)
                        if (incremental.GetPixel(x, y) != complete.GetPixel(x, y)) differences++;
                Console.WriteLine(transition + " differing_pixels=" + differences);
                return differences == 0;
            }
        }
    }

    private static Bitmap ReadScreen(Form form)
    {
        form.Update();
        foreach (Form owned in form.OwnedForms) owned.Update();
        DwmFlush();
        var shot = new Bitmap(form.ClientSize.Width, form.ClientSize.Height);
        using (Graphics g = Graphics.FromImage(shot))
            g.CopyFromScreen(form.PointToScreen(Point.Empty), Point.Empty, shot.Size, CopyPixelOperation.SourceCopy);
        return shot;
    }

}
