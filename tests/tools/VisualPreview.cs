using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

internal static class VisualPreview
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type toolbarType = app.GetType("AskEverywhere.CaptureToolbar", true);
        Type paletteType = app.GetType("AskEverywhere.ColorPalette", true);
        string path = args.Length > 0 ? args[0] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "visuals", "toolbar-palette.png");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        using (var toolbar = (Form)Activator.CreateInstance(toolbarType, new object[] { null }))
        using (var result = new Bitmap(1250, 560, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(result))
        using (var font = new Font("Segoe UI", 10f))
        {
            toolbarType.GetProperty("ShowTools").SetValue(toolbar, true, null);
            g.Clear(Color.FromArgb(244, 245, 247));
            float[] scales = { 1f, 1.5f, 2f };
            int y = 28;
            foreach (float scale in scales)
            {
                g.DrawString((scale * 100) + "%", font, Brushes.DimGray, 24, y + 10);
                var state = g.Save(); g.TranslateTransform(100, y); g.ScaleTransform(scale, scale);
                toolbarType.GetMethod("DrawBar", Any).Invoke(toolbar, new object[] { g, true });
                g.Restore(state);
                y += (int)(toolbar.Height * scale) + 20;
            }
            toolbarType.GetProperty("ShowTools").SetValue(toolbar,false,null);
            toolbarType.GetMethod("SetZoom").Invoke(toolbar,new object[]{1.37});
            var zoomState=g.Save();g.TranslateTransform(100,300);
            toolbarType.GetMethod("DrawBar",Any).Invoke(toolbar,new object[]{g,true});g.Restore(zoomState);
            g.DrawString("Zoom",font,Brushes.DimGray,24,315);
            g.DrawString("Preset / light custom / dark custom / hover", font, Brushes.DimGray, 24, 390);
            Color[] colors = { Color.FromArgb(232, 61, 48), Color.FromArgb(245, 230, 170), Color.FromArgb(30, 42, 60) };
            int x = 30;
            foreach (Color color in colors)
            using (var palette = (Form)Activator.CreateInstance(paletteType, new object[] { color, new Action<Color>(c => {}) }))
            {
                var state = g.Save(); g.TranslateTransform(x, 420);
                paletteType.GetMethod("DrawStrip", Any).Invoke(palette, new object[] { g, true });
                g.Restore(state); x += palette.Width + 24;
            }
            using (var palette = (Form)Activator.CreateInstance(paletteType, new object[] { colors[0], new Action<Color>(c => {}) }))
            {
                paletteType.GetField("hovered", Any).SetValue(palette, 7);
                var state = g.Save(); g.TranslateTransform(30, 484);
                paletteType.GetMethod("DrawStrip", Any).Invoke(palette, new object[] { g, true });
                g.Restore(state);
            }
            result.Save(path, ImageFormat.Png);
        }
        using (var settings = (Form)Activator.CreateInstance(app.GetType("AskEverywhere.SettingsForm", true)))
        {
            settings.Show(); Application.DoEvents();
            using (var shot = new Bitmap(settings.Width, settings.Height))
            {
                settings.DrawToBitmap(shot, settings.ClientRectangle);
                shot.Save(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), "settings.png"), ImageFormat.Png);
            }
            settings.Close();
        }
        Console.WriteLine("visual_preview=" + Path.GetFullPath(path));
        return 0;
    }
}
