using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Run only on the runner's invisible desktop. Inspects the real presentation HWND
// and final pixel buffer without screen capture or input simulation.
internal static class LayeredViewportSmoke
{
    const BindingFlags Any=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")] static extern IntPtr Style(IntPtr window,int index);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    static int checks;
    static void Check(bool ok,string message){checks++;if(!ok)throw new Exception(message);}
    [STAThread]
    static int Main()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));Application.EnableVisualStyles();
        Type type=Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.CapturePreviewForm",true);
        Rectangle desktop=SystemInformation.VirtualScreen,work=Screen.PrimaryScreen.WorkingArea;
        Size size=new Size(Math.Max(1000,desktop.Width/4+80),Math.Max(600,desktop.Height/4+80));
        using(var image=new Bitmap(size.Width,size.Height))
        {
            Color[] colors={Color.SteelBlue,Color.Coral,Color.SeaGreen,Color.Gold};
            using(var g=Graphics.FromImage(image))
                for(int i=0;i<4;i++)using(var brush=new SolidBrush(colors[i]))
                    g.FillRectangle(brush,i%2*size.Width/2,i/2*size.Height/2,(size.Width+1)/2,(size.Height+1)/2);
            using(var form=(Form)Activator.CreateInstance(type,new object[]{image,new Rectangle(work.Left+40,work.Top+40,size.Width,size.Height),new Action(()=>{})}))
            {
                form.Show();Application.DoEvents();
                IntPtr handle=form.Handle;int styles=0,recreated=0,pixels=0,frames=0;
                form.StyleChanged+=(s,e)=>styles++;
                form.HandleCreated+=(s,e)=>recreated++;
                var set=type.GetMethod("SetZoom",Any);var place=type.GetMethod("ApplyZoomViewport",Any);
                var logical=type.GetProperty("ImageBounds");
                Point anchor=new Point(work.Left+work.Width/2,work.Top+work.Height/2);
                for(int cycle=0;cycle<3;cycle++)
                foreach(double z in new[]{1.0,2.0,6.0,1.5,0.5,1.0,6.0,0.1,1.2})
                {
                    set.Invoke(form,new object[]{z,anchor});
                    Rectangle full=(Rectangle)logical.GetValue(form,null);
                    // Include partial visibility on all four desktop edges, then back inside.
                    Point[] origins={full.Location,new Point(desktop.Left-full.Width/2,desktop.Top-full.Height/2),
                        new Point(desktop.Right-full.Width/2,desktop.Bottom-full.Height/2),new Point(work.Left+20,work.Top+20)};
                    foreach(Point origin in origins)
                    {
                        place.Invoke(form,new object[]{new Rectangle(origin,full.Size)});
                        Application.DoEvents();frames++;
                        full=(Rectangle)logical.GetValue(form,null);
                        Rectangle visible=Rectangle.Intersect(full,desktop);
                        Check(form.Handle==handle,"presentation HWND recreated");
                        Check((Style(handle,-20).ToInt64()&0x80000)!=0,"layered presentation lost after crossing screen");
                        Check(form.Bounds==visible,"native tile geometry differs from visible image: "+form.Bounds+" expected="+visible);
                        Check(full.Size==new Size((int)Math.Round(size.Width*z),(int)Math.Round(size.Height*z)),"logical image capped");
                        object buffer=type.GetField("frame",Any).GetValue(form);
                        IntPtr bits=(IntPtr)buffer.GetType().GetProperty("Bits").GetValue(buffer,null);
                        int stride=(int)buffer.GetType().GetProperty("Stride").GetValue(buffer,null);
                        int width=(int)buffer.GetType().GetProperty("Width").GetValue(buffer,null),height=(int)buffer.GetType().GetProperty("Height").GetValue(buffer,null);
                        Check(width==visible.Width&&height==visible.Height,"buffer does not match compositor tile");
                        for(int iy=1;iy<=4;iy++)for(int ix=1;ix<=4;ix++)
                        {
                            int x=width*ix/5,y=height*iy/5;
                            double sx=(visible.Left-full.Left+x+.5)*size.Width/(double)full.Width;
                            double sy=(visible.Top-full.Top+y+.5)*size.Height/(double)full.Height;
                            if(Math.Abs(sx-size.Width/2)<2||Math.Abs(sy-size.Height/2)<2)continue;
                            Color expected=colors[(sx>=size.Width/2?1:0)+(sy>=size.Height/2?2:0)];
                            int offset=y*stride+x*4;
                            Color actual=Color.FromArgb(Marshal.ReadByte(bits,offset+2),Marshal.ReadByte(bits,offset+1),Marshal.ReadByte(bits,offset));
                            Check(actual.ToArgb()==expected.ToArgb(),"wrong source pixels after crossing desktop");pixels++;
                        }
                    }
                }
                Rectangle saved=(Rectangle)logical.GetValue(form,null);
                place.Invoke(form,new object[]{new Rectangle(desktop.Right+100,desktop.Bottom+100,saved.Width,saved.Height)});
                Check(form.ClientSize==new Size(1,1),"fully off-screen image kept a large native buffer");
                place.Invoke(form,new object[]{saved});
                Check(form.Bounds==Rectangle.Intersect(saved,desktop),"off-screen image failed to return");
                Check((Style(handle,-20).ToInt64()&0x80000)!=0,"off-screen round trip lost layered presentation");
                Check(styles==0&&recreated==0,"zoom changed presentation styles or handle");
                Console.WriteLine("layered_viewport_frames="+frames+" pixel_samples="+pixels+" assertions="+checks+" style_changes="+styles+" recreated_handles="+recreated);
                form.Close();
            }
        }
        return 0;
    }
}
