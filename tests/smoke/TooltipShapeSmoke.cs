using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal static class TooltipShapeSmoke
{
    delegate bool Visitor(IntPtr window,IntPtr data);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread,Visitor visitor,IntPtr data);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window,StringBuilder name,int length);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")] static extern IntPtr Style(IntPtr window,int index);
    [DllImport("user32.dll",EntryPoint="GetClassLongPtrW")] static extern IntPtr ClassStyle(IntPtr window,int index);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int l,int t,int r,int b);
    [DllImport("gdi32.dll")] static extern bool PtInRegion(IntPtr region,int x,int y);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);
    [DllImport("user32.dll")] static extern int GetWindowRgn(IntPtr window,IntPtr region);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window,out Rect rect);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    [StructLayout(LayoutKind.Sequential)] struct Rect {public int Left,Top,Right,Bottom;}
    static void Pump(int ms) {var watch=System.Diagnostics.Stopwatch.StartNew();do{Application.DoEvents();Thread.Sleep(5);}while(watch.ElapsedMilliseconds<ms);}
    [STAThread]
    static int Main()
    {
        try{return Run();}
        catch(Exception ex){Console.Error.WriteLine("ERROR_TYPE "+ex.GetType().FullName);Console.Error.WriteLine(ex.Message);Console.Error.WriteLine(ex.StackTrace);return 1;}
    }
    static int Run()
    {
        Console.OutputEncoding=new UTF8Encoding(false);Application.EnableVisualStyles();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        var app=Assembly.LoadFrom("AskAnywhere.exe");
        using(var form=new Form{StartPosition=FormStartPosition.Manual,Bounds=new Rectangle(350,180,430,200),BackColor=Color.SteelBlue,TopMost=true})
        using(var tip=new ToolTip())
        {
            app.GetType("AskEverywhere.VisualTheme",true).GetMethod("StyleToolTip").Invoke(null,new object[]{tip});
            int draws=0;tip.Draw+=(s,e)=>draws++;
            tip.Popup+=(s,e)=>Console.WriteLine("popup="+e.ToolTipSize);
            tip.ShowAlways=true;
            form.Show();form.Activate();Pump(80);
            foreach(string text in new[]{"翻译","撤销 · Ctrl+Z","自定义颜色"})
            {
                tip.SetToolTip(form,text);tip.Show(text,form,40,50,1800);Pump(180);
                IntPtr window=IntPtr.Zero;
                EnumThreadWindows(GetCurrentThreadId(),(w,d)=>{var n=new StringBuilder(128);GetClassName(w,n,128);if(n.ToString().IndexOf("tooltips_class32",StringComparison.OrdinalIgnoreCase)>=0){Console.WriteLine("tip_hwnd="+w+" visible="+IsWindowVisible(w));if(IsWindowVisible(w))window=w;}return true;},IntPtr.Zero);
                if(window==IntPtr.Zero)throw new Exception("tooltip not visible; draws="+draws);
                IntPtr region=CreateRectRgn(0,0,0,0);
                try
                {
                    Rect bounds;GetWindowRect(window,out bounds);
                    bool clipped=GetWindowRgn(window,region)!=0&&!PtInRegion(region,0,0)&&PtInRegion(region,(bounds.Right-bounds.Left)/2,(bounds.Bottom-bounds.Top)/2);
                    bool flat=(Style(window,-16).ToInt64()&0x800000)==0&&(ClassStyle(window,-26).ToInt64()&0x20000)==0;
                    Console.WriteLine("tooltip="+text+" clipped="+clipped+" flat="+flat+" size="+(bounds.Right-bounds.Left)+"x"+(bounds.Bottom-bounds.Top));
                    if(!clipped||!flat)throw new Exception("native tooltip rectangle or shadow remains");
                    DwmFlush();
                    string output=Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"..","visuals","tooltip-live.png"));
                    Directory.CreateDirectory(Path.GetDirectoryName(output));
                    using(var shot=new Bitmap(bounds.Right-bounds.Left+12,bounds.Bottom-bounds.Top+12))
                    {
                        using(var g=Graphics.FromImage(shot))g.CopyFromScreen(new Point(bounds.Left-6,bounds.Top-6),Point.Empty,shot.Size);
                        shot.Save(output,ImageFormat.Png);
                    }
                }
                finally{DeleteObject(region);}
                tip.Hide(form);Pump(30);
            }
            Console.WriteLine("tooltip_paints="+draws);if(draws>50)throw new Exception("tooltip repaint loop");form.Close();
        }
        return 0;
    }
}
