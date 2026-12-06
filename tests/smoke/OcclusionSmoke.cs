using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

// The highlight must follow the window the pointer actually reaches. A window that
// EnumWindows lists above it is transparent to clicks and must never win.
internal static class OcclusionSmoke
{
    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type type = app.GetType("AskEverywhere.SelectionForm", true);
        Type preselector = app.GetType("AskEverywhere.RegionPreselector", true);
        MethodInfo visibleParts = preselector.GetMethod("VisibleParts", BindingFlags.Public | BindingFlags.Static);
        FieldInfo hoverField = type.GetField("hover", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo move = typeof(Control).GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic);

        var screen = new Rectangle(0, 0, 1200, 900);
        var big = new Rectangle(0, 0, 1000, 800);          // behind, covers everything
        var small = new Rectangle(200, 200, 400, 300);     // in front, overlapping

        // Geometry: what the big window can still own after the small one is cut out.
        var parts = (List<Rectangle>)visibleParts.Invoke(null, new object[] { big, new List<Rectangle> { small }, 6 });
        bool coversCorner = false, coversOverlap = false;
        foreach (Rectangle part in parts)
        {
            if (part.Contains(900, 700)) coversCorner = true;
            if (part.Contains(300, 300)) coversOverlap = true;
        }
        Console.WriteLine("parts=" + parts.Count + " corner=" + coversCorner + " overlap=" + coversOverlap);
        if (!coversCorner || coversOverlap) return 1;

        // The pointer reaches the big window even though a smaller one is listed above.
        using (var image = new Bitmap(screen.Width, screen.Height))
        {
            var overlay = (Form)Activator.CreateInstance(type, new object[] {
                screen, (Bitmap)image.Clone(), new List<Rectangle> { small, big }, new Point(300, 300), big });
            Application.DoEvents();
            Rectangle hover = (Rectangle)hoverField.GetValue(overlay);
            Console.WriteLine("phantom-above -> hover=" + hover);
            if (hover != big) { Console.WriteLine("selected a window that is not under the pointer"); return 2; }

            // Hover still walks the surviving z-order.
            move.Invoke(overlay, new object[] { new MouseEventArgs(MouseButtons.None, 0, 900, 700, 0) });
            hover = (Rectangle)hoverField.GetValue(overlay);
            if (hover != big) { Console.WriteLine("lost the big window on move: " + hover); return 3; }
            overlay.Close();
            overlay.Dispose();
        }

        // Normal stacking: the pointer reaches the small window, both stay selectable.
        using (var image = new Bitmap(screen.Width, screen.Height))
        {
            var overlay = (Form)Activator.CreateInstance(type, new object[] {
                screen, (Bitmap)image.Clone(), new List<Rectangle> { small, big }, new Point(250, 250), small });
            Application.DoEvents();
            if ((Rectangle)hoverField.GetValue(overlay) != small) { Console.WriteLine("top window lost"); return 4; }
            move.Invoke(overlay, new object[] { new MouseEventArgs(MouseButtons.None, 0, 900, 700, 0) });
            if ((Rectangle)hoverField.GetValue(overlay) != big) { Console.WriteLine("cannot reach the window behind"); return 5; }
            overlay.Close();
            overlay.Dispose();
        }

        Console.WriteLine("occlusion ok");
        return 0;
    }
}
