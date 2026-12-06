using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// Screen level: after zooming, the whole preview must be painted at the new scale.
// The old failure left the previous zoom in the part of the client that did not move,
// so the centre of the window showed 1x bars inside a 2x frame.
internal static class RepaintSmoke
{
    private const int BarWidth = 10;
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    [STAThread]
    private static int Main(string[] args)
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom(args.Length > 0 ? args[0] : "AskAnywhere.exe");
        Type type = app.GetType("AskEverywhere.CapturePreviewForm", true);
        MethodInfo setZoom = type.GetMethod("SetZoom", BindingFlags.NonPublic | BindingFlags.Instance);

        using (var image = new Bitmap(300, 60))
        {
            using (Graphics g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                using (var black = new SolidBrush(Color.Black))
                    for (int x = 0; x < image.Width; x += BarWidth * 2)
                        g.FillRectangle(black, x, 0, BarWidth, image.Height);
            }
            var form = (Form)Activator.CreateInstance(type, new object[] {
                image, new Rectangle(200, 200, 300, 60), new Action(() => { }) });
            form.Show();
            Application.DoEvents();
            Thread.Sleep(120);
            Application.DoEvents();

            int atOne = MeasureTransitions(form, 200);
            Console.WriteLine("zoom=1.00 window=" + form.Bounds + " transitions_in_200px=" + atOne);
            if (atOne < 16 || atOne > 24) { Console.WriteLine("unexpected 1x pattern"); return 1; }

            // The sequence that produced the nesting: several steps, no refresh.
            double[] steps = { 1.5, 2.0, 2.5, 3.0 };
            int previous = atOne;
            foreach (double z in steps)
            {
                setZoom.Invoke(form, new object[] { z, form.PointToScreen(new Point(form.Width / 2, form.Height / 2)) });
                Application.DoEvents();
                Thread.Sleep(120);
                Application.DoEvents();
                int transitions = MeasureTransitions(form, 200);
                double expected = 200.0 / (BarWidth * z);
                Console.WriteLine("zoom=" + z.ToString("0.00") + " window=" + form.Bounds +
                    " transitions_in_200px=" + transitions + " expected≈" + Math.Round(expected, 1));
                // Stale paint shows the previous scale, so the count barely moves.
                if (Math.Abs(transitions - expected) > Math.Max(3.0, expected * 0.35))
                {
                    Console.WriteLine("scale on screen is not the requested one (stale paint)");
                    return 2;
                }
                previous = transitions;
            }
            if (previous >= atOne) { Console.WriteLine("the pattern never scaled up"); return 3; }
            form.Close();
            form.Dispose();
        }

        // The case that used to leave trails: once the window hits the desktop limit its
        // size stops changing, so only the scale and the pan move. Without an explicit
        // repaint the client keeps the previous zoom.
        using (var wide = new Bitmap(1500, 600))
        {
            using (Graphics g = Graphics.FromImage(wide))
            {
                g.Clear(Color.White);
                using (var black = new SolidBrush(Color.Black))
                    for (int x = 0; x < wide.Width; x += BarWidth * 2)
                        g.FillRectangle(black, x, 0, BarWidth, wide.Height);
            }
            var form = (Form)Activator.CreateInstance(type, new object[] {
                wide, new Rectangle(100, 300, 1500, 600), new Action(() => { }) });
            form.Show();
            Application.DoEvents();
            Thread.Sleep(120);
            Application.DoEvents();
            int previousSize = 0, previousCount = 0;
            foreach (double z in new[] { 2.0, 3.0, 4.0 })
            {
                setZoom.Invoke(form, new object[] { z, form.PointToScreen(new Point(form.Width / 2, form.Height / 2)) });
                Application.DoEvents();
                Thread.Sleep(120);
                Application.DoEvents();
                int transitions = MeasureTransitions(form, 200);
                double expected = 200.0 / (BarWidth * z);
                Console.WriteLine("clamped zoom=" + z.ToString("0.0") + " window=" + form.Size +
                    " transitions=" + transitions + " expected≈" + Math.Round(expected, 1) +
                    " same_size_as_before=" + (form.Width == previousSize));
                if (Math.Abs(transitions - expected) > Math.Max(3.0, expected * 0.4))
                {
                    Console.WriteLine("clamped zoom did not repaint at the new scale");
                    return 4;
                }
                if (previousCount > 0 && transitions >= previousCount)
                {
                    Console.WriteLine("bar pattern did not get wider");
                    return 5;
                }
                previousSize = form.Width;
                previousCount = transitions;
            }
            form.Close();
            form.Dispose();
        }
        foreach (Screen screen in Screen.AllScreens)
        {
            Rectangle work = screen.WorkingArea;
            if (work.Width >= 920 && work.Height >= 640 && !CheckResizeTransition(type, setZoom, work))
                return 6;
        }
        if (!CheckLargeResizeTransition(type, setZoom, true) || !CheckLargeResizeTransition(type, setZoom, false)) return 7;
        Console.WriteLine("repaint ok");
        return 0;
    }

    private static bool CheckLargeResizeTransition(Type type, MethodInfo setZoom, bool startsLarge)
    {
        Rectangle work=Screen.PrimaryScreen.WorkingArea;
        Size size=new Size(SystemInformation.VirtualScreen.Width+300,SystemInformation.VirtualScreen.Height+300);
        using(var image=new Bitmap(size.Width,size.Height))
        using(var backdrop=new Form {StartPosition=FormStartPosition.Manual,FormBorderStyle=FormBorderStyle.None,TopMost=true,Bounds=work,BackColor=Color.Magenta})
        {
            using(var g=Graphics.FromImage(image))g.Clear(Color.SteelBlue);
            Size initial=startsLarge?size:new Size(470,300);
            using(var preview=(Form)Activator.CreateInstance(type,new object[]{image,new Rectangle(work.Left+40,work.Top+40,initial.Width,initial.Height),new Action(()=>{})}))
            {
                backdrop.Show();preview.Show();Application.DoEvents();preview.Refresh();
                int frames=0,mixed=0;
                preview.SizeChanged+=(s,e)=>{
                    DwmFlush();frames++;
                    Rectangle visible=Rectangle.Intersect(preview.Bounds,work);
                    visible.Inflate(-20,-20);
                    if(visible.Width<=0||visible.Height<=0)return;
                    using(var shot=new Bitmap(visible.Width,visible.Height))
                    {
                        using(var g=Graphics.FromImage(shot))g.CopyFromScreen(visible.Location,Point.Empty,shot.Size);
                        for(int y=0;y<shot.Height;y+=Math.Max(1,shot.Height/6))
                            for(int x=0;x<shot.Width;x+=Math.Max(1,shot.Width/6))
                            {
                                Form toolbar=(Form)type.GetField("toolbar",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(preview);
                                if(toolbar.Visible&&toolbar.Bounds.Contains(visible.Left+x,visible.Top+y))continue;
                                if(shot.GetPixel(x,y).ToArgb()!=Color.SteelBlue.ToArgb()){
                                    Console.WriteLine("mixed bounds="+preview.Bounds+" at="+x+","+y+" color="+shot.GetPixel(x,y));
                                    shot.Save("../visuals/large-resize-failure.png");mixed++;return;}
                            }
                    }
                };
                Point anchor=new Point(work.Left+work.Width/2,work.Top+work.Height/2);
                for(int cycle=0;cycle<3;cycle++)
                    foreach(double z in new[]{.4,1.2,.6,2.0,.3,1.0})setZoom.Invoke(preview,new object[]{z,anchor});
                Console.WriteLine("large_resize_starts_large="+startsLarge+" frames="+frames+" mixed="+mixed);
                return frames==18&&mixed==0;
            }
        }
    }

    private static bool CheckResizeTransition(Type type, MethodInfo setZoom, Rectangle work)
    {
        var initial = new Rectangle(work.Left + 230, work.Top + 170, 470, 300);
        var image = new Bitmap(initial.Width, initial.Height);
        // The pasted image can carry alpha. The preview itself still fills its whole window.
        using (Graphics graphics = Graphics.FromImage(image))
            graphics.Clear(Color.FromArgb(128, Color.SteelBlue));
        int expectedPixel = Color.FromArgb(255, image.GetPixel(0, 0)).ToArgb();
        using (var backdrop = new Form { StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.None,
            TopMost = true, Bounds = work, BackColor = Color.Magenta })
        using (var preview = (Form)Activator.CreateInstance(type, new object[] { image, initial, new Action(() => { }) }))
        {
            backdrop.Show();
            preview.Show();
            Application.DoEvents();
            Point anchor = new Point(initial.Left + initial.Width / 2, initial.Top + initial.Height / 2);
            int frames = 0, mixed = 0;
            preview.SizeChanged += (sender, args) =>
            {
                // Force a compositor frame during the resize, before the wheel handler returns.
                DwmFlush();
                frames++;
                Rectangle interior = Rectangle.Inflate(preview.Bounds, -10, -10);
                using (var shot = new Bitmap(interior.Width, interior.Height))
                {
                    using (Graphics g = Graphics.FromImage(shot))
                        g.CopyFromScreen(interior.Location, Point.Empty, interior.Size);
                    for (int y = 0; y < shot.Height; y += shot.Height / 4)
                        for (int x = 0; x < shot.Width; x += shot.Width / 4)
                            if (shot.GetPixel(x, y).ToArgb() != expectedPixel) { mixed++; return; }
                }
            };
            for (int i = 0; i < 8; i++)
                setZoom.Invoke(preview, new object[] { i % 2 == 0 ? 1.72 : 1.0, anchor });
            Console.WriteLine("resize screen=" + work.Location + " frames=" + frames + " mixed=" + mixed);
            return frames == 8 && mixed == 0;
        }
    }

    // Counts light/dark flips along the middle row of the preview, 100 px either side
    // of the centre, which sits inside the window whatever the zoom.
    private static int MeasureTransitions(Form form, int span)
    {
        Rectangle bounds = form.Bounds;
        int y = bounds.Top + bounds.Height / 2;
        int startX = bounds.Left + bounds.Width / 2 - span / 2;
        using (var strip = new Bitmap(span, 1))
        {
            using (Graphics g = Graphics.FromImage(strip))
                g.CopyFromScreen(startX, y, 0, 0, new Size(span, 1), CopyPixelOperation.SourceCopy);
            bool? dark = null;
            int transitions = 0;
            for (int x = 0; x < span; x++)
            {
                Color c = strip.GetPixel(x, 0);
                bool isDark = (c.R + c.G + c.B) < 384;
                if (dark.HasValue && isDark != dark.Value) transitions++;
                dark = isDark;
            }
            return transitions;
        }
    }
}
