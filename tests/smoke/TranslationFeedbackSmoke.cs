using System;
using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// Observes the real effect timer and memory frame on an invisible test desktop.
// No cloud request, screen capture or global input.
internal static class TranslationFeedbackSmoke
{
    const BindingFlags Any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    static object Field(object target,string name){return target.GetType().GetField(name,Any).GetValue(target);}
    static void Set(object target,string name,object value){target.GetType().GetField(name,Any).SetValue(target,value);}
    static object Call(object target,string name,params object[] args){return target.GetType().GetMethod(name,Any).Invoke(target,args);}
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    static byte[] Pixels(object frame)
    {
        Type t=frame.GetType();var pixels=new byte[(int)t.GetProperty("Stride").GetValue(frame,null)*(int)t.GetProperty("Height").GetValue(frame,null)];
        Marshal.Copy((IntPtr)t.GetProperty("Bits").GetValue(frame,null),pixels,0,pixels.Length);return pixels;
    }
    static void Pump(int ms){var watch=Stopwatch.StartNew();while(watch.ElapsedMilliseconds<ms){Application.DoEvents();Thread.Sleep(5);}}
    [STAThread] static int Main()
    {
        Application.EnableVisualStyles();var app=Assembly.LoadFrom("AskAnywhere.exe");var previewType=app.GetType("AskEverywhere.CapturePreviewForm",true);
        Type blockType=app.GetType("AskEverywhere.OcrBlock",true);
        Rectangle[] bounds={new Rectangle(30,40,580,35),new Rectangle(40,160,560,35)};
        using(var image=new Bitmap(700,420))
        using(var request=new CancellationTokenSource())
        {
            using(var g=Graphics.FromImage(image))
            {
                g.Clear(Color.White);using(var font=new Font("Segoe UI",20))foreach(Rectangle box in bounds)g.DrawString("please translate this English sentence.",font,Brushes.Black,box);
            }
            using(var preview=(Form)Activator.CreateInstance(previewType,new object[]{image,new Rectangle(30,30,700,420),new Action(()=>{})}))
            {
                preview.Show();Application.DoEvents();
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                var blocks=(IList)Activator.CreateInstance(previewType.GetField("translationBlocks",Any).FieldType);
                foreach(Rectangle box in bounds){object block=Activator.CreateInstance(blockType);Set(block,"Text","please translate this English sentence.");Set(block,"Bounds",box);blocks.Add(block);}
                Set(preview,"translationBlocks",blocks);Set(preview,"translationRequest",request);Set(preview,"translatingImage",true);
                Call(preview,"StartTextEffect",request);
                var timeout=Stopwatch.StartNew();while(Field(preview,"blurOriginal")==null&&timeout.ElapsedMilliseconds<3000)Pump(10);
                Check(Field(preview,"blurOriginal")!=null,"blur failed to initialize");
                var timer=(System.Windows.Forms.Timer)Field(preview,"textEffectTimer");timer.Stop();
                int composed=(int)Field(preview,"composedFrames");
                Set(preview,"textEffectStartedAt",Environment.TickCount-400);Call(preview,"AnimateTextEffect");byte[] a=Pixels(Field(preview,"frame"));
                Set(preview,"textEffectStartedAt",Environment.TickCount-1000);Call(preview,"AnimateTextEffect");byte[] b=Pixels(Field(preview,"frame"));
                int width=preview.Width,changed=0,outside=0;
                for(int i=0;i<a.Length;i+=4)
                {
                    if(a[i]==b[i]&&a[i+1]==b[i+1]&&a[i+2]==b[i+2])continue;
                    changed++;Point at=new Point((i/4)%width,(i/4)/width);bool inside=false;
                    foreach(Rectangle box in bounds){Rectangle padded=Rectangle.Inflate(box,box.Height/4,box.Height/4);inside|=padded.Contains(at);}
                    if(!inside)outside++;
                }
                Check(changed>10&&outside==0,"breathing blur did not change or modified non-text pixels");
                foreach(uint elapsed in new uint[]{0,190,380,750,1200})
                {
                    double inverse=1-Math.Min(1.0,elapsed/380.0);
                    double expected=(1-inverse*inverse*inverse)*(.92+.08*Math.Sin(elapsed/1000.0*Math.PI*1.8));
                    double actual=(double)Call(preview,"TextEffectOpacity",elapsed);
                    Check(Math.Abs(actual-expected)<0.000001,"original breathing/focus curve changed");
                }
                var cost=Stopwatch.StartNew();
                for(int i=0;i<60;i++){Set(preview,"textEffectStartedAt",Environment.TickCount-500-i*33);Call(preview,"AnimateTextEffect");}
                cost.Stop();Console.WriteLine("cached_animation_average_ms="+(cost.Elapsed.TotalMilliseconds/60).ToString("0.000"));
                int rawTicks=0;timer.Tick+=(s,e)=>rawTicks++;
                int before=(int)Field(preview,"animatedTextFrames");timer.Start();bool enabled=timer.Enabled;Pump(350);timer.Stop();
                int animated=(int)Field(preview,"animatedTextFrames")-before;
                Console.WriteLine("observed_timer_ticks="+animated+" raw_ticks="+rawTicks+" enabled="+enabled+" translating="+Field(preview,"translatingImage")+" visible="+preview.Visible+" elapsed_ms="+timeout.ElapsedMilliseconds);
                Check(animated>=2,"blur effect timer is static");Check((int)Field(preview,"composedFrames")==composed,"animation re-scaled the whole image each frame");
                Call(preview,"SetZoom",1.5,new Point(350,210));Call(preview,"AnimateTextEffect");
                Check((int)Field(preview,"textEffectVersion")== (int)Field(preview,"composedFrames"),"effect cache did not follow zoom");
                Call(preview,"ApplyZoomViewport",new Rectangle(-80,-50,1050,630));Call(preview,"AnimateTextEffect");
                Check((int)Field(preview,"textEffectVersion")== (int)Field(preview,"composedFrames"),"effect cache did not follow clipping");
                Call(preview,"DisposeTextEffect");Check(!timer.Enabled&&Field(preview,"textEffectBase")==null&&Field(preview,"blurOriginal")==null,"completion retained loading timer or images");
                Set(preview,"translatingImage",false);Set(preview,"translationRequest",null);preview.Refresh();
                Check(!(bool)app.GetType("AskEverywhere.LocalTranslator",true).GetProperty("IsLoaded").GetValue(null,null),"loading effect loaded local model");
                Console.WriteLine("changed_text_pixels="+changed+" outside_pixels="+outside+" timer_ticks="+animated+" full_image_compositions_per_animation=0 real_requests=0");
                preview.Close();
            }
        }
        // A page-sized text area, rather than only the two-line visual fixture.
        using(var image=new Bitmap(2200,1200))
        using(var request=new CancellationTokenSource())
        {
            using(var g=Graphics.FromImage(image))
            {
                g.Clear(Color.White);for(int i=0;i<30;i++)g.FillRectangle(Brushes.Black,30,20+i*36,2100,14);
            }
            using(var preview=(Form)Activator.CreateInstance(previewType,new object[]{image,new Rectangle(30,30,2200,1200),new Action(()=>{})}))
            {
            preview.Show();Application.DoEvents();SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            var blocks=(IList)Activator.CreateInstance(previewType.GetField("translationBlocks",Any).FieldType);
            for(int i=0;i<30;i++){object block=Activator.CreateInstance(blockType);Set(block,"Text","please translate this line.");Set(block,"Bounds",new Rectangle(30,20+i*36,2100,24));blocks.Add(block);}
            Set(preview,"translationBlocks",blocks);Set(preview,"translationRequest",request);Set(preview,"translatingImage",true);
            Call(preview,"StartTextEffect",request);var wait=Stopwatch.StartNew();
            while(Field(preview,"blurOriginal")==null&&wait.ElapsedMilliseconds<4000)Pump(10);
            Check(Field(preview,"blurOriginal")!=null,"large-page blur did not initialize");
            ((System.Windows.Forms.Timer)Field(preview,"textEffectTimer")).Stop();int composed=(int)Field(preview,"composedFrames");
            var cost=Stopwatch.StartNew();
            for(int i=0;i<30;i++){Set(preview,"textEffectStartedAt",Environment.TickCount-500-i*33);Call(preview,"AnimateTextEffect");}
            cost.Stop();Check((int)Field(preview,"composedFrames")==composed,"large-page animation re-scaled entire image");
            Console.WriteLine("large_page=2200x1200 lines=30 cached_animation_average_ms="+(cost.Elapsed.TotalMilliseconds/30).ToString("0.000"));
            Set(preview,"translationRequest",null);preview.Close();
            }
        }
        return 0;
    }
}
