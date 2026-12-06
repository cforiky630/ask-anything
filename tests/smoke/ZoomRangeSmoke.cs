using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal static class ZoomRangeSmoke
{
    const BindingFlags Any=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    static void Pump(){Application.DoEvents();Thread.Sleep(25);Application.DoEvents();}
    [STAThread]
    static int Main()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));Application.EnableVisualStyles();
        Type type=Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.CapturePreviewForm",true);
        using(var image=new Bitmap(3840,2160))
        {
            using(var g=Graphics.FromImage(image))
            {
                g.Clear(Color.SteelBlue);
                g.FillRectangle(Brushes.Coral,image.Width/2,0,image.Width/2,image.Height/2);
                g.FillRectangle(Brushes.SeaGreen,0,image.Height/2,image.Width/2,image.Height/2);
                g.FillRectangle(Brushes.Gold,image.Width/2,image.Height/2,image.Width/2,image.Height/2);
            }
            using(var form=(Form)Activator.CreateInstance(type,new object[]{image,new Rectangle(100,100,image.Width,image.Height),new Action(()=>{})}))
            {
                form.Show();Pump();
                var logical=type.GetProperty("ImageBounds");
                if(((Rectangle)logical.GetValue(form,null)).Size!=image.Size)throw new Exception("initial pasted image clipped");
                var set=type.GetMethod("SetZoom",Any);var content=type.GetMethod("ContentRect",Any);var zoom=type.GetField("zoom",Any);
                object toolbar=type.GetField("toolbar",Any).GetValue(form);
                double[] requests={10.0,6.0,0.01,0.1,1.37,6.0};
                foreach(double value in requests)
                {
                    Point anchor=new Point(Screen.PrimaryScreen.WorkingArea.Width/2,Screen.PrimaryScreen.WorkingArea.Height/2);
                    set.Invoke(form,new object[]{value,anchor});Pump();
                    double expected=Math.Max(.1,Math.Min(6,value));
                    Size size=new Size((int)Math.Round(image.Width*expected),(int)Math.Round(image.Height*expected));
                    var rect=(Rectangle)content.Invoke(form,null);
                    Rectangle full=(Rectangle)logical.GetValue(form,null);
                    Console.WriteLine("requested="+value+" zoom="+zoom.GetValue(form)+" image="+full.Size+" native_tile="+form.ClientSize+" content="+rect);
                    if((double)zoom.GetValue(form)!=expected||full.Size!=size||rect!=new Rectangle(Point.Empty,size))throw new Exception("zoom clipped or wrong range");
                    int percent=(int)toolbar.GetType().GetProperty("ZoomPercent").GetValue(toolbar,null);
                    if(percent!=(int)Math.Round(expected*100))throw new Exception("wrong percentage");
                    var badgeArea=(Rectangle)toolbar.GetType().GetProperty("ZoomBounds",Any).GetValue(toolbar,null);
                    object layer=toolbar.GetType().GetField("layer",Any).GetValue(toolbar);
                    IntPtr bits=(IntPtr)layer.GetType().GetProperty("Bits").GetValue(layer,null);
                    int stride=(int)layer.GetType().GetProperty("Stride").GetValue(layer,null), ink=0;
                    for(int y=badgeArea.Top+3;y<badgeArea.Bottom-3;y++)
                        for(int x=badgeArea.Left+5;x<badgeArea.Right-5;x++)
                            if(Marshal.ReadByte(bits,y*stride+x*4+3)>240 && Marshal.ReadByte(bits,y*stride+x*4+2)<180)ink++;
                    if(ink<15)throw new Exception("percentage text absent from alpha surface");
                    object buffer=type.GetField("frame",Any).GetValue(form);
                    long pixels=(int)buffer.GetType().GetProperty("Width").GetValue(buffer,null)*(long)(int)buffer.GetType().GetProperty("Height").GetValue(buffer,null);
                    Size desktop=SystemInformation.VirtualScreen.Size;
                    if(pixels>(long)desktop.Width*desktop.Height)throw new Exception("zoom allocated an off-screen full-size buffer");
                }
                Rectangle beforeDrag=(Rectangle)logical.GetValue(form,null);
                var down=typeof(Control).GetMethod("OnMouseDown",BindingFlags.Instance|BindingFlags.NonPublic);
                var move=typeof(Control).GetMethod("OnMouseMove",BindingFlags.Instance|BindingFlags.NonPublic);
                var up=typeof(Control).GetMethod("OnMouseUp",BindingFlags.Instance|BindingFlags.NonPublic);
                down.Invoke(form,new object[]{new MouseEventArgs(MouseButtons.Left,1,100,100,0)});
                move.Invoke(form,new object[]{new MouseEventArgs(MouseButtons.Left,0,180,140,0)});
                up.Invoke(form,new object[]{new MouseEventArgs(MouseButtons.Left,1,180,140,0)});Pump();
                Rectangle afterDrag=(Rectangle)logical.GetValue(form,null);
                if(afterDrag.Size!=beforeDrag.Size||afterDrag.Location!=new Point(beforeDrag.Left+80,beforeDrag.Top+40))throw new Exception("drag lost full image geometry");
                Point[] corners={new Point(64,64),new Point(image.Width-64,64),new Point(64,image.Height-64),new Point(image.Width-64,image.Height-64)};
                Color[] colors={Color.SteelBlue,Color.Coral,Color.SeaGreen,Color.Gold};
                for(int i=0;i<corners.Length;i++)
                {
                    Point screen=new Point(Screen.PrimaryScreen.WorkingArea.Left+150,Screen.PrimaryScreen.WorkingArea.Top+150);
                    Rectangle full=new Rectangle(new Point(screen.X-corners[i].X*6,screen.Y-corners[i].Y*6),afterDrag.Size);
                    type.GetMethod("ApplyZoomViewport",Any).Invoke(form,new object[]{full});Pump();
                    var area=(Rectangle)type.GetField("frameArea",Any).GetValue(form);
                    object buffer=type.GetField("frame",Any).GetValue(form);
                    IntPtr bits=(IntPtr)buffer.GetType().GetProperty("Bits").GetValue(buffer,null);
                    int stride=(int)buffer.GetType().GetProperty("Stride").GetValue(buffer,null);
                    int offset=(screen.Y-full.Top-area.Y)*stride+(screen.X-full.Left-area.X)*4;
                    Color actual=Color.FromArgb(Marshal.ReadByte(bits,offset+2),Marshal.ReadByte(bits,offset+1),Marshal.ReadByte(bits,offset));
                    if(actual.ToArgb()!=colors[i].ToArgb())throw new Exception("moved corner "+i+" unavailable: "+actual);
                }
                Console.WriteLine("moved_image_corners=4");
                var badge=(Rectangle)toolbar.GetType().GetProperty("ZoomBounds",Any).GetValue(toolbar,null);
                toolbar.GetType().GetMethod("OnMouseClick",Any).Invoke(toolbar,new object[]{new MouseEventArgs(MouseButtons.Left,1,badge.Left+badge.Width/2,badge.Top+badge.Height/2,0)});Pump();
                if(((Rectangle)logical.GetValue(form,null)).Size!=image.Size||(double)zoom.GetValue(form)!=1)throw new Exception("ratio button failed to restore original pixels");
                var wheel=typeof(Control).GetMethod("OnMouseWheel",BindingFlags.Instance|BindingFlags.NonPublic);
                wheel.Invoke(form,new object[]{new MouseEventArgs(MouseButtons.None,0,100,100,12000)});
                type.GetMethod("ApplyPending",Any).Invoke(form,null);Pump();
                wheel.Invoke(form,new object[]{new MouseEventArgs(MouseButtons.None,0,100,100,-120)});
                type.GetMethod("ApplyPending",Any).Invoke(form,null);Pump();
                if((double)zoom.GetValue(form)>=6)throw new Exception("zoom sticks at maximum after reverse wheel");
                form.Close();
            }
        }
        Console.WriteLine("zoom_range_unclipped=ok");return 0;
    }
}
