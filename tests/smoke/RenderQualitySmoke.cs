using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class RenderQualitySmoke
{
    const BindingFlags Any=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    static int checks;
    static void Check(bool ok,string message){checks++;if(!ok)throw new Exception(message);}
    static int Compositions(Type type,Form form){return (int)type.GetField("composedFrames",Any).GetValue(form);}
    [STAThread]
    static int Main()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));Application.EnableVisualStyles();
        var app=Assembly.LoadFrom("AskAnywhere.exe");
        var scaler=app.GetType("AskEverywhere.Scaler",true);
        using(var source=new Bitmap(8,8,PixelFormat.Format32bppArgb))
        using(var output=new Bitmap(2,2,PixelFormat.Format32bppArgb))
        {
            for(int y=0;y<8;y++)for(int x=0;x<8;x++)source.SetPixel(x,y,(x+y)%2==0?Color.Black:Color.White);
            var input=source.LockBits(new Rectangle(0,0,8,8),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            var target=output.LockBits(new Rectangle(0,0,2,2),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
            try{scaler.GetMethod("ComposeArea").Invoke(null,new object[]{input.Scan0,input.Stride,new Rectangle(0,0,8,8),target.Scan0,target.Stride,new Rectangle(0,0,2,2),new Rectangle(-1,-1,3,3)});}
            finally{output.UnlockBits(target);source.UnlockBits(input);}
            for(int y=0;y<2;y++)for(int x=0;x<2;x++)Check(Math.Abs(output.GetPixel(x,y).R-128)<=8,"checkerboard downsample aliases instead of averaging");
        }
        Type type=app.GetType("AskEverywhere.CapturePreviewForm",true);
        Rectangle work=Screen.PrimaryScreen.WorkingArea;
        using(var bitmap=new Bitmap(120,80))
        {
            for(int y=0;y<80;y++)for(int x=0;x<120;x++)bitmap.SetPixel(x,y,x%2==0?Color.Black:Color.White);
            using(var form=(Form)Activator.CreateInstance(type,new object[]{bitmap,new Rectangle(work.Left+50,work.Top+50,120,80),new Action(()=>{})}))
            {
                form.Show();Application.DoEvents();
                type.GetMethod("SetZoom",Any).Invoke(form,new object[]{1.37,new Point(work.Left+100,work.Top+90)});
                object frame=type.GetField("frame",Any).GetValue(form);
                IntPtr bits=(IntPtr)frame.GetType().GetProperty("Bits").GetValue(frame,null);
                int stride=(int)frame.GetType().GetProperty("Stride").GetValue(frame,null);
                for(int x=3;x<form.ClientSize.Width-3;x++)
                {
                    int pixel=Marshal.ReadByte(bits,10*stride+x*4);
                    Check(pixel==0||pixel==255,"fractional enlargement blended text edges");
                }
                int before=Compositions(type,form);
                for(int i=0;i<12;i++)form.Refresh();
                Check(Compositions(type,form)==before,"unchanged paints resample the image");
                Rectangle full=(Rectangle)type.GetProperty("ImageBounds").GetValue(form,null);
                full.Offset(20,20);type.GetMethod("ApplyZoomViewport",Any).Invoke(form,new object[]{full});
                Check(Compositions(type,form)==before,"on-screen drag resamples identical pixels");
                Check(type.GetField("animTimer",Any)==null,"full-frame animation timer remains");
                var snap=type.GetMethod("SnapZoom",Any);
                Check((double)snap.Invoke(null,new object[]{1.9,2.2})==2,"missing integer snap");
                Check((double)snap.Invoke(null,new object[]{2.0,2.32})==2.32,"zoom stuck at snap");
                Check((double)snap.Invoke(null,new object[]{.55,.47})==.5,"missing half-size snap");
                var translated=new Bitmap(340,650);
                using(var g=Graphics.FromImage(translated)){g.Clear(Color.White);g.FillRectangle(Brushes.Magenta,0,620,340,30);}
                type.GetMethod("ApplyTranslatedBitmap",Any).Invoke(form,new object[]{translated});
                type.GetMethod("ResetZoom").Invoke(form,null);
                full=(Rectangle)type.GetProperty("ImageBounds").GetValue(form,null);
                Check(full.Size==new Size(340,650),"expanded translation clipped to original bitmap");
                frame=type.GetField("frame",Any).GetValue(form);
                bits=(IntPtr)frame.GetType().GetProperty("Bits").GetValue(frame,null);
                stride=(int)frame.GetType().GetProperty("Stride").GetValue(frame,null);
                var area=(Rectangle)type.GetField("frameArea",Any).GetValue(form);
                int offset=(635-area.Y)*stride+(50-area.X)*4;
                Check(Marshal.ReadByte(bits,offset)==255&&Marshal.ReadByte(bits,offset+1)==0&&Marshal.ReadByte(bits,offset+2)==255,"translation bottom marker missing");
                var toggle=(System.Threading.Tasks.Task)type.GetMethod("TranslateAsync").Invoke(form,null);
                Check(toggle.IsCompleted&&((Rectangle)type.GetProperty("ImageBounds").GetValue(form,null)).Size==bitmap.Size,"restore failed to recover original dimensions");
                form.Close();
            }
        }
        Console.WriteLine("render_quality_assertions="+checks);return 0;
    }
}
